using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Godot;
using GameCult.Hamr;
using GameCult.Networking.Quic;
using RustToDust.Core;
using RustToDust.Core.Fireworks;
using RustToDust.Net;
using RustToDust.Net.Renderer;
using RustToDust.Ymir;
using RustToDust.Ymir.Hamr;

namespace RustToDust.Client;

public enum ClientScreenMode
{
    MainMenu,
    ServerBrowser,
    Lobby,
    InMatch,
    PauseOverlay,
    Settings
}

/// <summary>
/// Root Godot node for Rust to Dust.
/// Godot physics is Dummy; <see cref="IClientArenaSession"/> drives Solo (<see cref="LocalArenaSession"/>),
/// Listen-Host (<see cref="ListenHostArenaSession"/>), or Remote (<see cref="RemoteArenaSession"/>) play.
/// </summary>
public partial class Main : Node3D
{
    private const ulong ContenderStableIdBase = TargetStableIds.ContenderBase;
    internal const int DefaultNetPort = 3076;

    private readonly WorldRenderRig _rig = new();
    private bool _rendererDaemonMode;
    private RendererDaemonHost? _rendererDaemonHost;
    private TerrainRenderer _terrain => _rig.Terrain;
    private WorldCityRenderer _worldCity => _rig.WorldCity;
    private SionTileOccluderRenderer _sionOccluders => _rig.SionOccluders;
    private FortressBreachRenderer _fortressBreach => _rig.FortressBreach;
    private StreetRenderer _streets => _rig.Streets;
    private SionWaterRenderer _sionWater => _rig.SionWater;
    private FoliageRenderer _foliage => _rig.Foliage;
    private WorldPropRenderer _props => _rig.Props;
    private GroundCoverRenderer _groundCover => _rig.GroundCover;
    private ArenaRenderer _arena => _rig.Arena;
    private ArenaAudioSystem _audio = null!;
    private GpuWeatherPrecipitation _precip => _rig.Precipitation;
    private Camera3D _camera => _rig.Camera;
    private ThingUiLayer _thingUi = null!;
    private Hud _hud = null!;
    private FireworksShowRenderer _fireworks = null!;
    private double _lastNyeClockCheckRealSec = -10.0;
    private bool _userStoppedNyeShow;
    private bool _showcaseFireworksActive;
    private string? _showcaseFireworksCaptureDir;
    private DebugConsoleOverlay _debugConsole = null!;
    private IFireworksConsoleBridge? _fireworksConsoleBridge;
    private WeatherState? _consoleWeatherOverride;
    private bool _consoleWeatherOverrideActive;
    private bool _freeCamActive;
    private Vector3 _freeCamPos;
    private float _freeCamYaw;
    private float _freeCamPitch;
    private float _freeCamSpeed = 28f;
    private bool _freeCamRmbLook;
    private AtmosphereSystem _atmosphere => _rig.Atmosphere;

    public DebugConsoleOverlay DebugConsole => _debugConsole;

    public void RegisterFireworksConsoleBridge(IFireworksConsoleBridge bridge)
    {
        _fireworksConsoleBridge = bridge;
    }
    private MainMenu _mainMenu = null!;
    private CosmeticPreviewRig _cosmeticPreview = null!;
    private SettingsOverlay _settingsOverlay = null!;
    private ServerBrowser _serverBrowser = null!;
    private LobbyScreen _lobbyScreen = null!;
    private GraphicsSettings _graphicsSettings = new();
    private GameSettings _gameSettings = new();
    private CosmeticEntitlementStore _cosmeticEntitlementStore = new();
    private CosmeticEntitlementService? _cosmeticEntitlementService;
    private string _bifrostUrl = BifrostCosmeticsClient.DefaultBaseUrl;
    private int _lastCosmeticUiVersion = -1;
    private KnownHostsStore _knownHostsStore = new();
    private InputBindings _inputBindings = new();
    private IClientArenaSession? _session;
    private MatchState? _boundViewState;
    private bool _wasNetConnected;
    private enum BootStage
    {
        WaitingBackgroundAssets,
        MountingRenderers,
        PreloadingVehicles,
        WarmingWorldBackdrop,
        FadingSplash,
        Ready
    }

    private enum TransitionStage
    {
        None,
        WaitingFramePaint,
        RunningBackgroundTask
    }

    private ClientScreenMode _screenMode = ClientScreenMode.MainMenu;
    private ClientScreenMode _settingsReturnMode = ClientScreenMode.MainMenu;
    private bool _hasWindowOverride;
    private BootStage _bootStage = BootStage.Ready;
    private SplashScreen? _splashScreen;
    private Task<(SionMapData Map, TerrainField Terrain)>? _menuSionLoadTask;
    private TransitionStage _transitionStage = TransitionStage.None;
    private Task? _pendingTransitionTask;
    private Func<Task>? _pendingTransitionLauncher;
    private Action<Task?>? _pendingTransitionComplete;
    private Action<Exception>? _pendingTransitionOnError;
    private long _pendingTransitionStartTick;
    private string _pendingTransitionLabel = string.Empty;
    private int _vehiclePreloadCursor;
    private int _backdropWarmStep;
    private float _splashFadeRemaining;
    private float _bootPhaseElapsed;
    private bool _launchCliSolo;
    private bool _launchCliLobby;
    private string? _launchConnectTarget;
    private string? _launchHostTarget;
    private bool _launchAutoBypassMenu;
    private bool _launchPerfCombat;
    private bool _launchSkipInitialDrop;
    private DirectoryReporter? _directoryReporter;
    private string _directoryUrl = ServerBrowser.DefaultDirectoryUrl;
    private string _publicHostOverride = "auto";
    private string _serverName = "Rust to Dust";
    private DirectoryHeartbeatSnapshot _cachedDirectorySnapshot;
    private readonly object _dirSnapGate = new();
    private int _lastDirHumans = -1;
    private MatchPhase _lastDirPhase = (MatchPhase)(-1);
    private ArenaMapKind _lastDirMap = (ArenaMapKind)(-1);
    private int _lastDirSeed;
    private SionMapData? _menuSionData;
    private TerrainField? _menuSionTerrain;
    private bool _menuBackdropAtmoApplied;
    private SionLiveWeatherProvider? _liveWeatherProvider;
    private double _lastSolarClockSyncRealSec = -10.0;
    private int _menuPreviewTargetFrames;
    private int _menuPreviewFrames;
    private string? _menuPreviewOut;
    private readonly WalkerFootstepTracker _footsteps = new();
    private readonly CameraJuiceState _camJuice = new();
    private readonly KillShotCamController _killShotCam = new();
    private readonly List<ISimEvent> _frameEvents = new(128);
    private readonly List<ISimEvent> _hamrPhysicsEvents = new(64);
    private readonly List<ISimEvent> _pendingRenderSimEvents = new(128);
    private readonly List<FootstepPulse> _frameFootsteps = new(32);
    private ArenaMapKind _mapKind = ArenaMapKind.Sion;
    private byte _squadSize = 1;
    private string _callsign = GameSettings.DefaultCallsign;
    private bool _hasCallsignOverride;
    private string _lastSyncedGameCallsign = GameSettings.DefaultCallsign;
    private string _lastEndpoint = $"127.0.0.1:{DefaultNetPort}";
    private string? _pendingRemoteEndpoint;
    private string _pendingRemoteCallsign = GameSettings.DefaultCallsign;
    private bool _pendingRemoteFromBrowser;
    private string? _lastRemoteEndpoint;
    private string _lastRemoteCallsign = GameSettings.DefaultCallsign;
    private Guid _lastReconnectToken;
    private bool _lastOutcomeVisibleForMouse;
    private bool _lastOutcomeCollapsedForMouse;
    private bool _lastReconnectBtnVisibleForMouse;
    private bool _reportedRpkMismatchForSession;

    private PlayerInput? _scriptedInput;
    private float _cameraYaw;
    private float _cameraPitch = Mathf.DegToRad(5f);
    private float _cameraZoom = 1.0f;
    private OpticalZoomState _opticalZoom;
    private FollowCameraRigState _camRigState;
    private float _cachedCamGearTopOffsetY;
    private float _cachedCamGearTopRefreshTimer;
    private string? _cachedCamGearChassisId;
    private ContenderLifecycle _prevLocalLifecycle = ContenderLifecycle.Active;
    private float _pausedRenderAlpha = 1f;
    internal bool IsSoloSimulationPaused =>
        (_session is LocalArenaSession &&
         (_screenMode == ClientScreenMode.PauseOverlay ||
          (_screenMode == ClientScreenMode.Settings && _settingsReturnMode == ClientScreenMode.PauseOverlay)))
        || (_hamrSession?.IsSimulationPaused ?? false);
    private MeshInstance3D _dropReticleMesh = null!;
    private Vector3 _baseCamPos;
    private Vector3 _baseLookDir = Vector3.Forward;
    private bool _hasBaseCamPose;
    private (float AimX, float AimY, float AimZ) _lastNormalAim;
    private bool _hasLastNormalAim;
    private float _elapsedSeconds;
    private float _realElapsedSeconds;
    private long _lastRealFrameTick;
    private bool _interactQueued;
    private bool _useRepairPatchQueued;
    private bool _useNanokitQueued;
    private byte _clientUseRepairSeq;
    private byte _lastRepairFailToastSeq;
    private TargetSelectionOp _pendingTargetOp;
    private ushort _pendingExplicitTargetStableId;
    private byte _clientTargetOpSeq;
    private readonly ObserverDetectionState _reticleDetectionScratch = new();
    private readonly GamepadControllerState _gamepadState = new();
    private GamepadGodotDriver _gamepadDriver = null!;
    private bool _wasCapturingControls;
    private GamepadRawSnapshot _latestPadRaw;
    private GamepadCombatSnapshot _latestPadCombat;
    private int _seed = 42;
    private int? _pinnedSeed;

    // Temporary Step 1/Step 3 perf probe (enabled only when RTD_PERF_FRAMES is set)
    private int _perfTargetFrames;
    private int _perfFrameCount;
    private string? _showcaseShot;
    private Vector3 _showcaseCamPos;
    private Vector3 _showcaseLookPt;
    private bool _showcaseConfigured;
    private int _showcaseFrameCount;
    private int _showcaseTargetFrames;
    private readonly List<SionCameraPoseSpec> _tourPoses = new();
    private readonly List<TourCaptureRecord> _tourCaptures = new();
    private int _tourPoseIndex;
    private int _tourPoseFrameCount;
    private string _tourOutDir = string.Empty;
    private const int TourSettleFramesPerPose = 18;
    private const int TourPerfSettleFramesPerPose = 36;
    private bool _tourPerfEnabled;
    private long _tourLastTick;
    private readonly List<double> _tourFrameMs = new();
    private readonly List<double> _tourGpuMs = new();
    private readonly List<double> _tourCpuMs = new();
    private int? _tourQuitCode;
    private bool HasTourRun => _tourPoses.Count > 0;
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
    private readonly List<double> _perfViewportGpuMs = new();
    private CleanFeedMirror? _cleanFeed;
    private RustToDustHamrHost? _hamrHost;
    private HamrSession? _hamrSession;
    private bool _hudHiddenForCapture;
    private bool _cleanCaptureMode;
    private bool _roundaboutConeStrippedForCapture;
    private double _perfPendingStepMs;
    private double _perfPendingTerrainMs;
    private double _perfPendingArenaMs;
    private double _perfCamMsSum;

    public IClientArenaSession Session => _session ?? throw new InvalidOperationException($"No active IClientArenaSession ({Failure ?? "uninitialized"})");
    public bool HasActiveSession => _session is not null;
    public ClientScreenMode ScreenMode => _screenMode;
    public WorldRenderRig RenderRig => _rig;
    public TerrainRenderer Terrain => _rig.Terrain;
    public WorldCityRenderer WorldCity => _rig.WorldCity;
    public SionTileOccluderRenderer SionOccluders => _rig.SionOccluders;
    public FortressBreachRenderer FortressBreach => _rig.FortressBreach;
    public StreetRenderer Streets => _rig.Streets;
    public SionWaterRenderer SionWater => _rig.SionWater;
    public FoliageRenderer Foliage => _rig.Foliage;
    public WorldPropRenderer Props => _rig.Props;
    public GroundCoverRenderer GroundCover => _rig.GroundCover;
    public ArenaRenderer Arena => _rig.Arena;
    public ArenaAudioSystem Audio => _audio;
    public GpuWeatherPrecipitation Precipitation => _rig.Precipitation;
    public WalkerFootstepTracker Footsteps => _footsteps;
    public CameraJuiceState CameraJuice => _camJuice;
    public KillShotCamController KillShotCam => _killShotCam;
    public Camera3D Camera => _rig.Camera;
    public Hud Hud => _hud;
    public ThingUiLayer ThingUi => _thingUi;
    public AtmosphereSystem Atmosphere => _rig.Atmosphere;
    public MainMenu MainMenuOverlay => _mainMenu;
    public CosmeticPreviewRig CosmeticPreview => _cosmeticPreview;
    public SettingsOverlay SettingsOverlay => _settingsOverlay;
    public GraphicsSettings GraphicsSettings => _graphicsSettings;
    public GameSettings GameSettings => _gameSettings;
    public CosmeticEntitlementStore CosmeticEntitlementStore => _cosmeticEntitlementStore;
    public string Callsign => _callsign;
    public InputBindings InputBindings => _inputBindings;
    public ServerBrowser ServerBrowserOverlay => _serverBrowser;
    public LobbyScreen LobbyOverlay => _lobbyScreen;
    public ArenaMapKind MapKind => _mapKind;
    public ArenaMapKind? InitialMapKindOverride { get; set; }
    public bool InitialSkipDropOverride { get; set; }
    public bool InitialSkipMenuOverride { get; set; }
    public string? Failure { get; private set; }
    public int Seed => _seed;
    public float CameraYaw => _cameraYaw;
    internal float CameraPitch => _cameraPitch;
    internal float OrbitalPodCamBlend => _camRigState.OrbitalPodCamBlend;
    internal float ElapsedSeconds => _elapsedSeconds;
    internal bool IsDropReticleVisible => _dropReticleMesh?.Visible ?? false;
    internal Vector3 BaseCameraPosition => _baseCamPos;
    internal Vector3 BaseCameraLookDir => _baseLookDir;
    internal (float AimX, float AimY, float AimZ) ProbeCenterScreenAim() => ComputeCenterScreenAim();
    internal (bool Valid, bool InFront, Vector2 ScreenPos, System.Numerics.Vector3 CamLocal) ProbeProjectWorldToHud(System.Numerics.Vector3 worldPos) => ProjectWorldToHud(worldPos);
    internal CleanFeedMirror? CleanFeed => _cleanFeed;
    internal bool IsHudHiddenForCapture => _hudHiddenForCapture;
    private Node WorldParent => (Node?)_cleanFeed?.WorldViewport ?? this;
    private Rid PerfViewportRid => _cleanFeed?.WorldViewport.GetViewportRid() ?? GetViewport().GetViewportRid();

    public override void _Ready()
    {
        if (!InitializeSettingsAndCli())
        {
            return;
        }

        bool canCompressBc = OS.HasFeature("editor");
        GroundCoverAtlasLibrary.StartWarmInBackground(canCompressBc);

        if (IsAutomatedRun)
        {
            MountCoreAndWorldRenderers(preloadVehicles: true);
            MountUiAndArenaNodes();
            LaunchInitialDestination(backdropAlreadyWarmed: false);
            GroundCoverAtlasLibrary.WaitWarmComplete();
            ResetPerfCounters();
            _bootStage = BootStage.Ready;
            return;
        }

        TerrainPbrLibrary.StartWarmInBackground(canCompressBc);
        BuildingPbrLibrary.StartWarmInBackground(canCompressBc);
        _menuSionLoadTask = Task.Run(() =>
        {
            SionMapData data = SionMapLoader.Load();
            TerrainField terrain = BuildMenuSionTerrain(data);
            string? kitsDir = SionCuratedPropCatalog.TryLocateKitsDirectory();
            if (!string.IsNullOrWhiteSpace(kitsDir))
            {
                _ = SionCuratedPropCatalog.LoadOrCreateForSion(data, kitsDir);
            }
            _ = RustToDust.Core.Navigation.StaticOccupancy.PrewarmSionPristineAsync(data);
            return (data, terrain);
        });

        _splashScreen = new SplashScreen { Name = "SplashScreen" };
        AddChild(_splashScreen);

        _lastRealFrameTick = Stopwatch.GetTimestamp();
        _bootPhaseElapsed = 0f;
        _bootStage = BootStage.WaitingBackgroundAssets;
    }

    private bool InitializeSettingsAndCli()
    {
        ClientAssets.EnsureAssetsRootRegistered();

        if (GetCliArg("--renderer-daemon", allowBareFlag: true) is not null)
        {
            InitializeRendererDaemonMode();
            return false;
        }

        GetViewport().UseTaa = true;

        if (!TryInitializeCleanFeed())
        {
            GetTree().Quit(1);
            return false;
        }

        string? cliConnect = GetCliArg("--connect");
        string? cliHost = GetCliArg("--host", allowBareFlag: true);
        string? cliName = GetCliArg("--name");
        string? cliMap = GetCliArg("--map");
        string? cliSeed = GetCliArg("--seed");
        string? cliSquadSize = GetCliArg("--squad-size");
        _launchCliSolo = GetCliArg("--solo", allowBareFlag: true) is not null
            || System.Environment.GetEnvironmentVariable("RTD_SOLO") == "1";
        _launchCliLobby = GetCliArg("--lobby", allowBareFlag: true) is not null
            || System.Environment.GetEnvironmentVariable("RTD_LOBBY") == "1";

        string? cliShowcase = GetCliArg("--showcase");
        string? cliRefPose = GetCliArg("--ref-pose");
        string? cliMapTour = GetCliArg("--map-tour", allowBareFlag: true);
        string? cliGeotagPose = GetCliArg("--geotag-pose", allowBareFlag: true);
        string? cliTourOut = GetCliArg("--tour-out");
        string? cliHamrDir = GetCliArg("--hamr") ?? GetCliArg("--agent-playtest");
        if (!string.IsNullOrWhiteSpace(cliHamrDir))
        {
            string? cliHull = GetCliArg("--hull");
            float? spawnX = TryGetCliFloatArg("--spawn-x");
            float? spawnZ = TryGetCliFloatArg("--spawn-z");
            bool headlessTelemetryFlag = GetCliArg("--headless-telemetry", allowBareFlag: true) is not null;
            string? cliHamrCapture = GetCliArg("--hamr-capture");
            HamrCaptureMode captureMode;
            if (headlessTelemetryFlag)
            {
                captureMode = HamrCaptureMode.None;
            }
            else if (TryParseHamrCaptureMode(cliHamrCapture, out HamrCaptureMode parsedCapture))
            {
                captureMode = parsedCapture;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(cliHamrCapture))
                {
                    GD.PrintErr($"[Hamr] Unknown --hamr-capture '{cliHamrCapture}'; falling back to default.");
                }
                captureMode = DisplayServer.GetName() == "headless"
                    ? HamrCaptureMode.None
                    : HamrCaptureMode.VideoAndFrame;
            }

            bool headlessTelemetry = captureMode == HamrCaptureMode.None;
            _hamrHost = new RustToDustHamrHost(new GodotHamrHostBackend(this, headlessTelemetry), cliHamrDir, cliHull, spawnX, spawnZ, headlessTelemetry);
            var hamrOptions = new HamrSessionOptions(_hamrHost.SessionDir)
            {
                DefaultCaptureMode = captureMode,
                LeftHandedCoordinates = false
            };
            if (headlessTelemetry)
            {
                hamrOptions.InitialSettleFrames = 0;
                hamrOptions.WindowEndSettleFrames = 0;
            }
            _hamrSession = new HamrSession(_hamrHost, hamrOptions);
        }
        _showcaseShot = (cliShowcase
            ?? cliRefPose
            ?? System.Environment.GetEnvironmentVariable("RTD_SHOWCASE_SHOT")
            ?? System.Environment.GetEnvironmentVariable("RTD_REF_POSE"))?.Trim().ToLowerInvariant();

        if (cliMapTour is not null || cliGeotagPose is not null)
        {
            if (!InitializeTourConfig(cliMapTour, cliGeotagPose, cliTourOut))
            {
                _tourQuitCode = 1;
                GetTree().Quit(1);
                return false;
            }
            if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_TOUR_PERF"), "1", StringComparison.Ordinal))
            {
                _tourPerfEnabled = true;
                RenderingServer.ViewportSetMeasureRenderTime(PerfViewportRid, true);
            }
        }
        bool cliCleanCapture = GetCliArg("--clean-capture", allowBareFlag: true) is not null
            || string.Equals(System.Environment.GetEnvironmentVariable("RTD_CLEAN_CAPTURE"), "1", StringComparison.Ordinal);
        bool cliNoCleanCapture = GetCliArg("--no-clean-capture", allowBareFlag: true) is not null
            || string.Equals(System.Environment.GetEnvironmentVariable("RTD_CLEAN_CAPTURE"), "0", StringComparison.Ordinal);
        _cleanCaptureMode = cliCleanCapture || (HasTourRun && !cliNoCleanCapture);

        if (int.TryParse(System.Environment.GetEnvironmentVariable("RTD_PERF_FRAMES"), out int perfFrames) && perfFrames > 0)
        {
            _perfTargetFrames = perfFrames;
            ArenaSession.PerfEnabled = true;
            RenderingServer.ViewportSetMeasureRenderTime(PerfViewportRid, true);
        }
        else if (int.TryParse(System.Environment.GetEnvironmentVariable("RTD_AUTO_EXIT_FRAMES"), out int autoExitFrames) && autoExitFrames > 0)
        {
            _perfTargetFrames = autoExitFrames;
        }

        if (int.TryParse(System.Environment.GetEnvironmentVariable("RTD_MENU_EXIT_FRAMES"), out int menuExitFrames) && menuExitFrames > 0)
        {
            _menuPreviewTargetFrames = menuExitFrames;
            RenderingServer.ViewportSetMeasureRenderTime(PerfViewportRid, true);
        }
        _menuPreviewOut = System.Environment.GetEnvironmentVariable("RTD_MENU_PREVIEW_OUT");

        if (!string.IsNullOrEmpty(_showcaseShot) && _perfTargetFrames == 0)
        {
            if (_showcaseShot is "nye_fireworks" or "fireworks_night")
            {
                _showcaseTargetFrames = 140;
                _showcaseFireworksCaptureDir = GetCliArg("--fireworks-capture-dir");
                RenderingServer.ViewportSetMeasureRenderTime(PerfViewportRid, true);
                if (int.TryParse(GetCliArg("--fireworks-frames"), out int fwFrames) && fwFrames > 0)
                {
                    _showcaseTargetFrames = fwFrames;
                }
            }
            else
            {
                _showcaseTargetFrames = 20;
            }
        }

        string? gfxPath = ResolveGraphicsSettingsPath();
        _graphicsSettings = GraphicsSettings.Load(gfxPath);
        ApplyGraphicsEnvOverrides(_graphicsSettings);
        if (HasTourRun &&
            string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("RTD_VOLUMETRIC_CLOUDS")))
        {
            _graphicsSettings.SetVolumetricCloudsEnabled(true, persist: false);
        }
        _graphicsSettings.Changed += OnGraphicsSettingsChanged;
        _gameSettings = GameSettings.Load(ResolveGameSettingsPath(), gfxPath, persistMigrated: !IsAutomatedRun);
        _gameSettings.Changed += OnGameSettingsChanged;
        _cosmeticEntitlementStore = new CosmeticEntitlementStore(IsAutomatedRun ? null : ResolveCosmeticAuthPath());
        string? cliBifrostUrl = GetCliArg("--bifrost-url");
        string? envBifrostUrl = System.Environment.GetEnvironmentVariable("RTD_BIFROST_URL");
        string rawBifrostUrl = cliBifrostUrl ?? envBifrostUrl ?? BifrostCosmeticsClient.DefaultBaseUrl;
        _bifrostUrl = BifrostCosmeticsClient.NormalizeBaseUrl(rawBifrostUrl);
        bool bifrostOffline = string.Equals(System.Environment.GetEnvironmentVariable("RTD_BIFROST_OFFLINE"), "1", StringComparison.Ordinal);
        bool enableCosmeticNetwork = !IsAutomatedRun &&
            DisplayServer.GetName() != "headless" &&
            !bifrostOffline &&
            !string.IsNullOrEmpty(_bifrostUrl);
        _cosmeticEntitlementService = new CosmeticEntitlementService(
            _cosmeticEntitlementStore,
            _bifrostUrl,
            enableNetwork: enableCosmeticNetwork);
        _knownHostsStore = new KnownHostsStore(IsAutomatedRun ? null : ResolveKnownHostsPath());
        _callsign = _gameSettings.Callsign;
        _lastSyncedGameCallsign = _gameSettings.Callsign;
        _inputBindings = InputBindings.Load(ResolveInputBindingsPath());

        if (int.TryParse(cliSquadSize ?? System.Environment.GetEnvironmentVariable("RTD_SQUAD_SIZE"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSquad))
        {
            _squadSize = (byte)Math.Clamp(parsedSquad, 1, 4);
        }

        string? cliDirUrl = GetCliArg("--directory-url");
        string? envDirUrl = System.Environment.GetEnvironmentVariable("RTD_DIRECTORY_URL");
        _directoryUrl = cliDirUrl ?? envDirUrl ?? ServerBrowser.DefaultDirectoryUrl;
        string? cliPublicHost = GetCliArg("--public-host");
        string? envPublicHost = System.Environment.GetEnvironmentVariable("RTD_PUBLIC_HOST");
        if ((cliPublicHost ?? envPublicHost) is { Length: > 0 } ph)
        {
            _publicHostOverride = ph.Trim();
        }
        string? cliServerName = GetCliArg("--server-name");
        string? envServerName = System.Environment.GetEnvironmentVariable("RTD_SERVER_NAME");
        if ((cliServerName ?? envServerName) is { Length: > 0 } sn)
        {
            _serverName = sn.Trim();
        }

        if (!string.IsNullOrWhiteSpace(cliName))
        {
            _callsign = GameSettings.SanitizeCallsign(cliName);
            _hasCallsignOverride = true;
        }
        else if (System.Environment.GetEnvironmentVariable("RTD_NAME") is { Length: > 0 } envName && !string.IsNullOrWhiteSpace(envName))
        {
            _callsign = GameSettings.SanitizeCallsign(envName);
            _hasCallsignOverride = true;
        }

        if (int.TryParse(cliSeed ?? System.Environment.GetEnvironmentVariable("RTD_SEED"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSeed))
        {
            _pinnedSeed = parsedSeed;
            _seed = parsedSeed;
        }

        if (!string.IsNullOrEmpty(_showcaseShot))
        {
            _mapKind = _showcaseShot.StartsWith("desert", StringComparison.Ordinal)
                ? ArenaMapKind.Desert
                : ArenaMapKind.Sion;
        }
        else if (HasTourRun)
        {
            string? mapVal = cliMap ?? System.Environment.GetEnvironmentVariable("RTD_MAP");
            if (!string.IsNullOrWhiteSpace(mapVal))
            {
                _mapKind = string.Equals(mapVal, "desert", StringComparison.OrdinalIgnoreCase)
                    ? ArenaMapKind.Desert
                    : ArenaMapKind.Sion;
            }
            else if (cliGeotagPose is not null)
            {
                _mapKind = ArenaMapKind.Sion;
            }
            else
            {
                _mapKind = GeotagPoseParser.IsDesertTourManifest(cliMapTour, _tourPoses)
                    ? ArenaMapKind.Desert
                    : ArenaMapKind.Sion;
            }
        }
        else if (InitialMapKindOverride.HasValue)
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

        _launchConnectTarget = !string.IsNullOrWhiteSpace(cliConnect)
            ? cliConnect
            : System.Environment.GetEnvironmentVariable("RTD_CONNECT");

        _launchHostTarget = cliHost is not null
            ? cliHost
            : (System.Environment.GetEnvironmentVariable("RTD_HOST_PORT") ?? System.Environment.GetEnvironmentVariable("RTD_HOST"));

        if (!string.IsNullOrWhiteSpace(_launchConnectTarget))
        {
            _lastEndpoint = _launchConnectTarget.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(_launchHostTarget))
        {
            _lastEndpoint = _launchHostTarget.Contains(':', StringComparison.Ordinal)
                ? _launchHostTarget.Trim()
                : $"127.0.0.1:{_launchHostTarget.Trim()}";
        }

        _hasWindowOverride = GetCliArg("--windowed", allowBareFlag: true) is not null
            || GetCliArg("--resolution", allowBareFlag: true) is not null
            || GetCliArg("-w", allowBareFlag: true) is not null;
        if (!IsAutomatedRun && !_hasWindowOverride)
        {
            ApplyWindowMode(_graphicsSettings.BorderlessFullscreen);
        }
        else
        {
            if (IsAutomatedRun && DisplayServer.GetName() != "headless")
            {
                DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.NoFocus, true);
            }
            if (_hasWindowOverride && DisplayServer.GetName() != "headless")
            {
                var winMode = DisplayServer.WindowGetMode();
                bool actualFullscreen = winMode == DisplayServer.WindowMode.Fullscreen
                    || winMode == DisplayServer.WindowMode.ExclusiveFullscreen;
                _graphicsSettings.SetBorderlessFullscreen(actualFullscreen, persist: false);
            }
        }

        _launchPerfCombat = _perfTargetFrames > 0 && System.Environment.GetEnvironmentVariable("RTD_PERF_COMBAT") == "1" && string.IsNullOrEmpty(_showcaseShot) && !HasTourRun;
        _launchSkipInitialDrop = InitialSkipDropOverride || _launchPerfCombat || !string.IsNullOrEmpty(_showcaseShot) || HasTourRun || _hamrSession is not null;
        _launchAutoBypassMenu = InitialMapKindOverride.HasValue
            || InitialSkipDropOverride
            || InitialSkipMenuOverride
            || _perfTargetFrames > 0
            || !string.IsNullOrEmpty(_showcaseShot)
            || HasTourRun
            || _hamrSession is not null
            || !string.IsNullOrWhiteSpace(_launchConnectTarget)
            || _launchHostTarget is not null
            || _launchCliSolo;

        return true;
    }

    private void MountCoreAndWorldRenderers(bool preloadVehicles)
    {
        Node worldParent = WorldParent;
        _rig.Mount(worldParent, _graphicsSettings, preloadVehicles);

        _audio = new ArenaAudioSystem { Name = "ArenaAudio" };
        if (IsAutomatedRun && !HasCmdlineFlag("--enable-audio"))
        {
            int masterBus = AudioServer.GetBusIndex("Master");
            if (masterBus >= 0)
            {
                AudioServer.SetBusMute(masterBus, true);
            }
        }
        worldParent.AddChild(_audio);
        _rig.Arena.BindAudioSystem(_audio);

        _fireworks = new FireworksShowRenderer { Name = "FireworksShow" };
        _fireworks.BindDependencies(_audio, _rig.Arena.Volumetrics, onManualStop: () => _userStoppedNyeShow = true);
        _rig.Arena.Particles.BindSupplementaryFlashLightProvider(_fireworks.FillVolumetricFlashLights);
        worldParent.AddChild(_fireworks);
        RegisterFireworksConsoleBridge(_fireworks);
        _rig.Arena.BindCameraJuice(_camJuice, () =>
        {
            if (_session is not null)
            {
                var c = _session.LocalContender;
                return new System.Numerics.Vector3(c.X, c.Y, c.Z);
            }
            if (_rig.Camera is not null && _rig.Camera.IsInsideTree())
            {
                var p = _rig.Camera.GlobalPosition;
                return new System.Numerics.Vector3(p.X, p.Y, p.Z);
            }
            return System.Numerics.Vector3.Zero;
        });
    }

    private void MountUiAndArenaNodes()
    {
        _thingUi = new ThingUiLayer { Name = "ThingUiLayer" };
        AddChild(_thingUi);

        _hud = new Hud(
            () => _session,
            OnEquipCargo,
            () => _cameraYaw,
            ProjectWorldToHud,
            _inputBindings,
            () =>
            {
                var p = _camera.GlobalPosition;
                return new System.Numerics.Vector3(p.X, p.Y, p.Z);
            },
            () => _opticalZoom.CurrentMagnification) { Name = "Hud" };
        _hud.BindGameSettings(_gameSettings);
        _hud.JoinRequested += OnJoinRequested;
        _hud.ReplaceSavedKeyRequested += OnReplaceSavedKeyRequested;
        _hud.HostRequested += OnHostRequested;
        _hud.SoloRequested += OnSoloRequested;
        _hud.CallsignChanged += OnInteractiveCallsignChanged;
        _hud.NetworkPanelToggled += _ => SyncMouseMode();
        _hud.PlayAgainRequested += RequestRematchOrResetForHamr;
        _hud.ReconnectRequested += OnHudReconnectRequested;
        AddChild(_hud);
        _hud.BindThingUi(_thingUi);

        _mainMenu = new MainMenu { Name = "MainMenu" };
        _mainMenu.SoloMenuRequested += OnMainMenuSoloMenu;
        _mainMenu.ServerBrowserRequested += OnMainMenuServerBrowser;
        _mainMenu.HostLobbyRequested += OnMainMenuHostLobby;
        _mainMenu.CallsignChanged += OnInteractiveCallsignChanged;
        _mainMenu.CosmeticsChanged += OnInteractiveCosmeticsChanged;
        _mainMenu.CustomizePanelOpened += () => _cosmeticEntitlementService?.EnsureCatalogLoaded();
        _mainMenu.LinkBifrostRequested += () => _cosmeticEntitlementService?.StartDeviceClaim();
        _mainMenu.CancelBifrostLinkRequested += () => _cosmeticEntitlementService?.CancelDeviceClaim();
        _mainMenu.RefreshBifrostRequested += () => _cosmeticEntitlementService?.StartRefreshEntitlement();
        _mainMenu.UnlinkBifrostRequested += () => _cosmeticEntitlementService?.Unlink();
        _mainMenu.OpenClaimVerificationUrlRequested += OpenClaimVerificationUrl;
        _mainMenu.CopyClaimCodeRequested += CopyClaimCodeToClipboard;
        _mainMenu.QuitRequested += () => GetTree().Quit(0);
        _mainMenu.ResumeRequested += () =>
        {
            if (_screenMode == ClientScreenMode.PauseOverlay)
            {
                SetScreenMode(ClientScreenMode.InMatch);
            }
        };
        _mainMenu.ReturnToMainMenuRequested += ReturnToMainMenu;
        _mainMenu.SettingsRequested += OpenSettingsFromCurrentScreen;
        _mainMenu.BindInputBindings(_inputBindings, persistChanges: !IsAutomatedRun);
        AddChild(_mainMenu);
        _mainMenu.BindThingUi(_thingUi);

        _debugConsole = new DebugConsoleOverlay { Name = "DebugConsoleOverlay" };
        _debugConsole.OpenChanged += _ =>
        {
            _freeCamRmbLook = false;
            SyncMouseMode();
        };
        AddChild(_debugConsole);
        RegisterDebugConsoleCommands();
        _mainMenu.SetCosmetics(_gameSettings.Cosmetics);
        if (_cosmeticEntitlementService is not null)
        {
            CosmeticEntitlementSnapshot initialCosSnap = _cosmeticEntitlementService.GetSnapshot();
            _lastCosmeticUiVersion = initialCosSnap.Version;
            _mainMenu.SetEntitlementSnapshot(initialCosSnap);
        }

        _cosmeticPreview = new CosmeticPreviewRig { Name = "CosmeticPreviewRig" };
        WorldParent.AddChild(_cosmeticPreview);
        _cosmeticPreview.BindAssetCache(_arena.AssetCache);

        _settingsOverlay = new SettingsOverlay { Name = "SettingsOverlay" };
        _settingsOverlay.BindInputBindings(_inputBindings, persistChanges: !IsAutomatedRun);
        _settingsOverlay.SetGameValues(
            _gameSettings.Callsign,
            _gameSettings.RadarMode,
            _gameSettings.ShowDropBrackets,
            _gameSettings.KillShotCamEnabled,
            _gameSettings.DefaultWeatherMode);
        _settingsOverlay.SetGraphicsValues(
            _graphicsSettings.VfxResolution,
            _graphicsSettings.VolumetricSamples,
            _graphicsSettings.BorderlessFullscreen,
            _graphicsSettings.VolumetricCloudsEnabled,
            _graphicsSettings.TerrainQuality,
            _graphicsSettings.GeometryDetail,
            _graphicsSettings.PhysicsDebrisGarnish);
        _settingsOverlay.GameChanged += (callsign, radarMode, showDropBrackets, killCam, weatherMode) =>
            _gameSettings.Apply(callsign, killCam, radarMode, showDropBrackets, weatherMode, persist: !IsAutomatedRun);
        _settingsOverlay.GraphicsChanged += (res, samples, fullscreen, cloudsEnabled, terrainQuality, geometryDetail, physicsDebris) =>
            _graphicsSettings.Apply(res, samples, fullscreen, cloudsEnabled, terrainQuality, geometryDetail, physicsDebris, persist: !IsAutomatedRun);
        _settingsOverlay.ResetDefaultsRequested += category =>
        {
            if (category == SettingsOverlay.SettingsCategory.Game)
            {
                _gameSettings.ResetToDefaults(persist: !IsAutomatedRun);
            }
            else if (category == SettingsOverlay.SettingsCategory.Graphics)
            {
                _graphicsSettings.ResetToDefaults(persist: !IsAutomatedRun);
            }
        };
        _settingsOverlay.BackRequested += CloseSettings;
        AddChild(_settingsOverlay);
        _settingsOverlay.BindThingUi(_thingUi);

        _serverBrowser = new ServerBrowser { Name = "ServerBrowser" };
        _serverBrowser.JoinRequested += OnBrowserJoinRequested;
        _serverBrowser.ReconnectRequested += OnBrowserReconnectRequested;
        _serverBrowser.ReplaceSavedKeyRequested += OnReplaceSavedKeyRequested;
        _serverBrowser.CallsignChanged += OnInteractiveCallsignChanged;
        _serverBrowser.HostRequested += () =>
        {
            SetScreenMode(ClientScreenMode.MainMenu);
            _mainMenu.SetHostPanelOpen(true);
        };
        _serverBrowser.BackRequested += () => SetScreenMode(ClientScreenMode.MainMenu);
        AddChild(_serverBrowser);
        _serverBrowser.BindThingUi(_thingUi);

        _lobbyScreen = new LobbyScreen { Name = "LobbyScreen" };
        _lobbyScreen.LeaveRequested += ReturnToMainMenu;
        _lobbyScreen.LaunchRequested += OnLobbyLaunchRequested;
        _lobbyScreen.ConfigRequested += OnLobbyConfigRequested;
        AddChild(_lobbyScreen);
        _lobbyScreen.BindThingUi(_thingUi);

        _gamepadDriver = new GamepadGodotDriver { Name = "GamepadGodotDriver" };
        AddChild(_gamepadDriver);

        var reticleShader = new Shader
        {
            Code = """
                   shader_type spatial;
                   render_mode unshaded, cull_disabled, depth_draw_never, blend_add;
                   uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;
                   varying vec3 v_world_pos;
                   void vertex() {
                       v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
                   }
                   void fragment() {
                       float raw_depth = texture(depth_tex, SCREEN_UV).r;
                       float scene_dist = 1e6;
                       if (raw_depth > 0.0) {
                           vec4 view_pos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
                           scene_dist = length(view_pos.xyz / view_pos.w);
                       }
                       float ground_fade = smoothstep(0.0, 0.9, scene_dist - length(VERTEX));
                       float cam_dist = length(v_world_pos - CAMERA_POSITION_WORLD);
                       float dist_fade = 1.0 - smoothstep(220.0, 620.0, cam_dist);
                       float tick = 0.65 + 0.35 * sin(UV.x * 50.2655 + TIME * 4.0);
                       ALBEDO = vec3(0.32, 0.78, 0.95) * (0.45 + 0.35 * tick);
                       ALPHA = clamp(ground_fade * dist_fade * (0.38 + 0.25 * tick), 0.0, 0.85);
                   }
                   """
        };
        var reticleMat = new ShaderMaterial { Shader = reticleShader };
        _dropReticleMesh = new MeshInstance3D
        {
            Name = "DropLandingReticle",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Mesh = new TorusMesh { InnerRadius = 2.65f, OuterRadius = 2.95f, Rings = 32, RingSegments = 6 },
            MaterialOverride = reticleMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        WorldParent.AddChild(_dropReticleMesh);

        _hud.SetNetworkDefaults(_lastEndpoint, _callsign);
        _mainMenu.SetDefaults(_callsign, _directoryUrl, _mapKind, DefaultNetPort, _squadSize);
        _serverBrowser.Configure(_directoryUrl, _callsign, _lastEndpoint);

        if ((_perfTargetFrames > 0 && ArenaSession.PerfEnabled) || _tourPerfEnabled || HasTourRun)
        {
            if (_atmosphere.VolumetricEffect is not null)
            {
                _atmosphere.VolumetricEffect.ProfilingEnabled = true;
            }
            if (_atmosphere.GroundCoverEffect is not null)
            {
                _atmosphere.GroundCoverEffect.ProfilingEnabled = true;
            }
            if (_atmosphere.ContactShadowsEffect is not null)
            {
                _atmosphere.ContactShadowsEffect.ProfilingEnabled = true;
            }
            if (_hud?.HbCanvas is not null)
            {
                _hud.HbCanvas.ProfilingEnabled = true;
            }
        }

        // Smoke.tscn and --showcase/--ref-pose/--map-tour/--geotag-pose flush Sion tiles synchronously for deterministic captures;
        // live play and RTD_PERF_FRAMES without --showcase exercise budgeted async streaming.
        bool useSyncStreaming = IsAutomatedRun
            && !string.Equals(System.Environment.GetEnvironmentVariable("RTD_MENU_ASYNC"), "1", StringComparison.Ordinal)
            && (_perfTargetFrames == 0 || !string.IsNullOrEmpty(_showcaseShot) || HasTourRun);
        _worldCity.SynchronousStreaming = useSyncStreaming;
        _streets.SynchronousStreaming = useSyncStreaming;
        _rig.ClusterLod.SynchronousStreaming = useSyncStreaming;
    }

    private void LaunchInitialDestination(bool backdropAlreadyWarmed)
    {
        bool hasLiveWeatherEnv =
            (TryParseWeatherEnv(out WeatherMode envWeatherMode) && envWeatherMode == WeatherMode.LiveSion) ||
            (TryParseTimeOfDayEnv(out TimeOfDayMode envTodMode) && envTodMode == TimeOfDayMode.Live);
        if ((!IsAutomatedRun || hasLiveWeatherEnv) &&
            DisplayServer.GetName() != "headless" &&
            !string.Equals(System.Environment.GetEnvironmentVariable("RTD_WEATHER_OFFLINE"), "1", StringComparison.Ordinal))
        {
            _liveWeatherProvider = new SionLiveWeatherProvider(ResolveLiveWeatherCachePath(), enableNetwork: true);
            _liveWeatherProvider.Start();
            string summary = _liveWeatherProvider.CurrentSummaryText;
            _settingsOverlay.SetWeatherTelemetrySummary(summary);
            _lobbyScreen.SetWeatherTelemetrySummary(summary);
        }
        _cosmeticEntitlementService?.StartStartupSyncIfLinked();

        if (!string.IsNullOrWhiteSpace(_launchConnectTarget))
        {
            StartRemoteSession(_launchConnectTarget, _callsign, fromBrowser: false);
        }
        else if (_launchHostTarget is not null)
        {
            _seed = ResolveSeedForSessionLaunch();
            StartListenHostSession(
                _launchHostTarget,
                _callsign,
                _mapKind,
                _serverName,
                startInLobby: _launchCliLobby,
                listOnPublicDirectory: false,
                fallbackToLocalOnFailure: true);
        }
        else if (_launchAutoBypassMenu)
        {
            _seed = ResolveSeedForSessionLaunch();
            Reset(_seed, _mapKind, _launchSkipInitialDrop);
        }
        else
        {
            EnterMainMenuBackdrop(backdropAlreadyWarmed);
        }

        if (_launchPerfCombat && _session is not null)
        {
            SetupPerfCombatScenario(_session);
        }
        if (!string.IsNullOrEmpty(_showcaseShot) && _session is not null)
        {
            SetupShowcaseShot(_session, _showcaseShot);
        }
        else if (HasTourRun && _session is not null)
        {
            SetupTourRun(_session);
        }
        else if (_hamrHost is not null && _hamrSession is not null && _session is not null)
        {
            if (_hamrHost.SetupSession())
            {
                _hamrSession.BeginSession();
            }
        }
    }

    private void ResetPerfCounters()
    {
        _lastRealFrameTick = Stopwatch.GetTimestamp();
        _perfLastFrameTick = _lastRealFrameTick;
        _perfLastDirtyRebakes = _terrain.DirtyRebakes;
        TerrainRenderer.PerfBakeTileMs = 0;
        TerrainRenderer.PerfBakeTileCalls = 0;
        VehicleVisualInstance.PerfDamageHeatMs = 0;
        VehicleVisualInstance.PerfMaterialDupCount = 0;
    }

    private void StepStartupBoot(float realDt)
    {
        switch (_bootStage)
        {
            case BootStage.WaitingBackgroundAssets:
            {
                _bootPhaseElapsed += realDt;
                int readyCount = 0;
                if (GroundCoverAtlasLibrary.IsWarmed) readyCount++;
                if (TerrainPbrLibrary.IsWarmed) readyCount++;
                if (BuildingPbrLibrary.IsWarmed) readyCount++;
                if (_menuSionLoadTask is null || _menuSionLoadTask.IsCompleted) readyCount++;

                float smoothFrac = MathF.Min(0.24f, _bootPhaseElapsed * 0.14f);
                float stageFrac = MathF.Max(smoothFrac, 0.04f + 0.24f * (readyCount / 4f));
                _splashScreen?.SetState(stageFrac, "DECODING TERRAIN & CITY TEXTURES...", realDt);

                if (readyCount == 4)
                {
                    if (_menuSionLoadTask is not null)
                    {
                        (_menuSionData, _menuSionTerrain) = _menuSionLoadTask.GetAwaiter().GetResult();
                        _menuSionLoadTask = null;
                    }
                    _bootStage = BootStage.MountingRenderers;
                }
                break;
            }

            case BootStage.MountingRenderers:
            {
                MountCoreAndWorldRenderers(preloadVehicles: false);
                MountUiAndArenaNodes();
                _vehiclePreloadCursor = 0;
                _splashScreen?.SetState(0.34f, "MOUNTING RENDER PIPELINES...", realDt);
                _bootStage = BootStage.PreloadingVehicles;
                break;
            }

            case BootStage.PreloadingVehicles:
            {
                bool finished = _arena.AssetCache.PreloadNextStep(ref _vehiclePreloadCursor, budgetMs: 12.0, out int done, out int total);
                float frac = 0.35f + 0.35f * (done / (float)Math.Max(1, total));
                if (finished)
                {
                    _backdropWarmStep = 0;
                    _bootStage = BootStage.WarmingWorldBackdrop;
                    _splashScreen?.SetState(
                        0.72f,
                        _launchAutoBypassMenu ? "DEPLOYING..." : "WARMING SION TERRAIN & SKY...",
                        realDt);
                }
                else
                {
                    _splashScreen?.SetState(frac, $"LOADING CHASSIS & ORDNANCE ({done}/{total})...", realDt);
                }
                break;
            }

            case BootStage.WarmingWorldBackdrop:
            {
                if (_launchAutoBypassMenu)
                {
                    GroundCoverAtlasLibrary.WaitWarmComplete();
                    LaunchInitialDestination(backdropAlreadyWarmed: false);
                    ResetPerfCounters();
                    _splashFadeRemaining = 0.25f;
                    _splashScreen?.SetState(1.0f, "DEPLOYING...", realDt);
                    _bootStage = BootStage.FadingSplash;
                    break;
                }

                if (_backdropWarmStep == 0)
                {
                    EnsureMenuSionBackdropTerrainAndAtmo();
                    _splashScreen?.SetState(0.84f, "STREAMING SION CITY & STREETS...", realDt);
                    _backdropWarmStep = 1;
                }
                else if (_backdropWarmStep == 1)
                {
                    EnsureMenuSionBackdropCityAndStreets();
                    _splashScreen?.SetState(0.93f, "WARMING SION PROPS & FOLIAGE...", realDt);
                    _backdropWarmStep = 2;
                }
                else
                {
                    EnsureMenuSionBackdropFoliageAndCover();
                    GroundCoverAtlasLibrary.WaitWarmComplete();
                    LaunchInitialDestination(backdropAlreadyWarmed: true);
                    ResetPerfCounters();
                    _splashFadeRemaining = 0.25f;
                    _splashScreen?.SetState(1.0f, "READY FOR DROP", realDt);
                    _bootStage = BootStage.FadingSplash;
                }
                break;
            }

            case BootStage.FadingSplash:
            {
                if (_transitionStage != TransitionStage.None)
                {
                    _bootStage = BootStage.Ready;
                    break;
                }
                _splashFadeRemaining -= realDt;
                float fadeAlpha = Math.Clamp(_splashFadeRemaining / 0.25f, 0f, 1f);
                if (_splashFadeRemaining <= 0f)
                {
                    _splashScreen?.HideImmediate();
                    _bootStage = BootStage.Ready;
                }
                else
                {
                    _splashScreen?.SetState(1.0f, "READY FOR DROP", realDt, fadeAlpha);
                }
                break;
            }
        }
    }

    private void SetupPerfCombatScenario(IClientArenaSession session)
    {
        if (session is LocalArenaSession local)
        {
            var inner = local.Inner;
            var p = inner.State.Contenders[0];
            bool perfRockets = System.Environment.GetEnvironmentVariable("RTD_PERF_ROCKETS") == "1";
            if (perfRockets)
            {
                var rocketSpec = ProceduralWeaponGenerator.Generate(
                    new ProceduralWeaponKey(42, (byte)ManufacturerId.KorrathiIronworks, (byte)WeaponArchetypeKind.DumbRocketPod, 2, 1)).Module;
                static void MountAllRockets(ContenderState cs, ModuleSpec rSpec)
                {
                    for (int m = cs.Grid.Mounted.Count - 1; m >= 0; m--)
                    {
                        if (cs.Grid.Mounted[m].Spec.Kind == HardpointKind.Weapon)
                        {
                            cs.Grid.TryJettisonMounted(cs.Grid.Mounted[m].HardpointId, out _);
                        }
                    }
                    foreach (var hp in cs.Grid.Spec.Hardpoints)
                    {
                        if (hp.Kind == HardpointKind.Weapon)
                        {
                            cs.Grid.TryMount(rSpec, hp.Id);
                        }
                    }
                    WeaponGroupRules.GenerateWeaponGroups(cs.Grid);
                }

                p.Grid.SwapChassis(Catalog.Paladin);
                p.Grid.TryMount(Catalog.NobleCore, "hp.engine.chest");
                p.Grid.TryMount(Catalog.GoldRadiator, "hp.radiator.back_l");
                p.Grid.TryMount(Catalog.GoldRadiator, "hp.radiator.back_r");
                p.Grid.TryMount(Catalog.GildedPlate, "hp.armor.torso");
                p.Grid.TryMount(Catalog.GildedPlate, "hp.armor.legs");
                MountAllRockets(p, rocketSpec);

                if (_mapKind == ArenaMapKind.Desert)
                {
                    var terrain = inner.State.Terrain;
                    float bestScore = float.MaxValue;
                    float bestX = p.X, bestZ = p.Z, bestYaw = p.Yaw;
                    for (int gx = -240; gx <= 240; gx += 60)
                    {
                        for (int gz = -240; gz <= 240; gz += 60)
                        {
                            float h0 = terrain.SampleHeight(gx, gz);
                            for (int a = 0; a < 8; a++)
                            {
                                float yaw = a * (MathF.PI * 0.25f);
                                float fx = MathF.Sin(yaw), fz = MathF.Cos(yaw);
                                float rx = -fz, rz = fx;
                                float minH = h0, maxH = h0, maxSpike = 0f;
                                for (float d = 10f; d <= 155f; d += 15f)
                                {
                                    for (float lat = -28f; lat <= 28f; lat += 28f)
                                    {
                                        float h = terrain.SampleHeight(gx + fx * d + rx * lat, gz + fz * d + rz * lat);
                                        if (h < minH) minH = h;
                                        if (h > maxH) maxH = h;
                                        float spike = h - h0;
                                        if (spike > maxSpike) maxSpike = spike;
                                    }
                                }
                                // Reject immediate cliff walls on right/left OTS shoulder
                                float nearSideSpike = MathF.Max(
                                    terrain.SampleHeight(gx + rx * 12f + fx * 10f, gz + rz * 12f + fz * 10f) - h0,
                                    terrain.SampleHeight(gx - rx * 12f + fx * 10f, gz - rz * 12f + fz * 10f) - h0);
                                float score = MathF.Max(0f, maxSpike - 2.5f) * 20f
                                    + MathF.Max(0f, nearSideSpike - 1.5f) * 30f
                                    + (maxH - minH);
                                if (score < bestScore)
                                {
                                    bestScore = score;
                                    bestX = gx; bestZ = gz; bestYaw = yaw;
                                }
                            }
                        }
                    }
                    inner.SetContenderPose(p.Id, bestX, bestZ, bestYaw);
                    _cameraYaw = p.Yaw;
                    _cameraPitch = Mathf.DegToRad(8f);
                    _camRigState.Reset(_cameraPitch, initialPodBlend: 0f);
                }

                for (int i = 1; i <= 4 && i < inner.State.Contenders.Count; i++)
                {
                    MountAllRockets(inner.State.Contenders[i], rocketSpec);
                }
            }
            float fwdX = MathF.Sin(p.Yaw);
            float fwdZ = MathF.Cos(p.Yaw);
            float rightX = -fwdZ;
            float rightZ = fwdX;

            for (int i = 1; i <= 8 && i < inner.State.Contenders.Count; i++)
            {
                float dist = (perfRockets ? 92f : 65f) + (i % 4) * (perfRockets ? 18f : 11f);
                float lat = perfRockets
                    ? (i == 1 ? 0f : (i - 4.5f) * 7.5f)
                    : (i - 4.5f) * 11f;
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
            float aimY = perfRockets
                ? inner.State.Terrain.SampleHeight(aimTarget.X, aimTarget.Z) + 2.6f
                : float.NaN;
            _scriptedInput = new PlayerInput(
                Throttle: perfRockets ? 0f : 0.4f,
                Steer: 0f,
                AimWorldX: aimTarget.X,
                AimWorldZ: aimTarget.Z,
                Fire: true,
                InteractPickup: false,
                Brake: false,
                AimWorldY: aimY);

            _arena.Sync(session, _elapsedSeconds, 0f, 1f);
            UpdateCamera(1f, 1f);
            if (_mapKind == ArenaMapKind.Sion)
            {
                _atmosphere.SyncSkyVisibility(session.ViewState);
                _worldCity.Sync(session.ViewState, _camera.GlobalPosition);
                _sionOccluders.Sync(session.ViewState, _camera.GlobalPosition);
                _fortressBreach.Sync(session.ViewState, 0f);
                _streets.Sync(session.ViewState, _terrain, _camera.GlobalPosition);
                _sionWater.Sync(session.ViewState, _camera.GlobalPosition);
                _foliage.Sync(session.ViewState, _camera.GlobalPosition);
                _props.Sync(session.ViewState, _camera.GlobalPosition);
            }
            else
            {
                _sionOccluders.Unload();
                _sionWater.HideWater();
            }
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

    private void SetupShowcaseShot(IClientArenaSession session, string shotName)
    {
        if (session is not LocalArenaSession local)
        {
            return;
        }
        var inner = local.Inner;
        var state = inner.State;
        var terrain = state.Terrain;

        // Park contenders and spectators well out of frame to eliminate dogpile clutter
        ParkAutomatedEntities(inner, state);

        _hud.Visible = false;
        _dropReticleMesh.Visible = false;
        _showcaseConfigured = true;
        _camera.Fov = 56f;

        if (shotName is "guerite_brulefer" or "valley_plaza")
        {
            // Isolated Clavau guerite (min_neighbor > 68m) overlooking Tourbillon & Stade de Tourbillon
            float gx = 752.7f, gz = -1237.5f;
            if (state.SionCity is { } city)
            {
                float bestScore = -1e9f;
                foreach (var b in city.Catalog.Buildings)
                {
                    if (b.MicroZone == CgaMicroZone.Clavau && b.GroundY >= 145f)
                    {
                        float area = (b.BoundsMax.X - b.BoundsMin.X) * (b.BoundsMax.Z - b.BoundsMin.Z);
                        if (area > 25f && area < 140f && !b.Name.StartsWith("Mur en pierres", StringComparison.OrdinalIgnoreCase))
                        {
                            float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                            float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                            // Prefer the open south-facing slope around (752, -1237)
                            float score = -MathF.Abs(cx - 752.7f) - MathF.Abs(cz + 1237.5f);
                            if (score > bestScore)
                            {
                                bestScore = score;
                                gx = cx;
                                gz = cz;
                            }
                        }
                    }
                }
            }
            // Stand on the sunlit West/South-West side of the guerite looking South-East/South over Tourbillon & Stade
            float camX = gx - 16.5f;
            float camZ = gz - 12.5f;
            float camY = terrain.SampleHeight(camX, camZ) + 5.8f;
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(gx + 36f, terrain.SampleHeight(gx, gz) - 12f, gz + 110f);
        }
        else if (shotName is "oldtown_breach")
        {
            if (state.SionCity is { } sionCity)
            {
                CgaBuildingMeta breachBldg = default;
                CgaZoneMeta targetBay = default;
                CgaZoneMeta? neighborBay = null;
                int targetIdx = -1;
                int neighborIdx = -1;
                Vector3 bestCam = Vector3.Zero;
                Vector3 bestLook = Vector3.Zero;
                bool found = false;
                float[] tryDists = { 24.0f, 27.5f, 21.0f, 30.0f };

                // Pass 1 prefers windowed OldTown facades; Pass 2 accepts any sunlit OldTown multi-bay facade
                for (int pass = 0; pass < 2 && !found; pass++)
                {
                    bool requireWindows = pass == 0;
                    foreach (var b in sionCity.Catalog.Buildings)
                    {
                        if (b.MicroZone != CgaMicroZone.OldTown || b.ZoneCount < 8 ||
                            MathF.Abs(b.BoundsMin.X) > 450f || MathF.Abs(b.BoundsMin.Z) > 450f)
                        {
                            continue;
                        }
                        var bZones = sionCity.Catalog.GetZonesForBuilding(b.BuildingId);
                        bool hasFloorSlab = false;
                        for (int zk = 0; zk < bZones.Length; zk++)
                        {
                            if (bZones[zk].Kind == CgaZoneKind.FloorSlab) { hasFloorSlab = true; break; }
                        }
                        if (!hasFloorSlab) continue;

                        float bCx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                        float bCz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                        for (int zi = 0; zi < bZones.Length; zi++)
                        {
                            ref readonly var zm = ref bZones[zi];
                            if (zm.Kind != CgaZoneKind.WallBay || zm.BoundsMin.Y > b.GroundY + 9.0f)
                            {
                                continue;
                            }
                            if (requireWindows && !zm.HasWindowOpenings) continue;
                            float wCx = 0.5f * (zm.BoundsMin.X + zm.BoundsMax.X);
                            float wCz = 0.5f * (zm.BoundsMin.Z + zm.BoundsMax.Z);
                            float wCy = 0.5f * (zm.BoundsMin.Y + zm.BoundsMax.Y);
                            float dx = wCx - bCx;
                            float dz = wCz - bCz;
                            float len = MathF.Sqrt(dx * dx + dz * dz);
                            if (len < 1.0f) continue;
                            float ox = dx / len;
                            float oz = dz / len;
                            // Sunlit South/East exterior facade (+X, +Z)
                            if (ox + oz < 0.15f) continue;

                            int bestNb = -1;
                            float bestNbDist = 484f; // <= 22m
                            for (int zj = 0; zj < bZones.Length; zj++)
                            {
                                if (zj == zi || bZones[zj].Kind != CgaZoneKind.WallBay) continue;
                                if (bZones[zj].BoundsMin.Y > b.GroundY + 9.0f) continue;
                                if (requireWindows && !bZones[zj].HasWindowOpenings) continue;
                                if ((bZones[zj].SupportMask & (1UL << zi)) != 0UL) continue;
                                float nCx = 0.5f * (bZones[zj].BoundsMin.X + bZones[zj].BoundsMax.X);
                                float nCz = 0.5f * (bZones[zj].BoundsMin.Z + bZones[zj].BoundsMax.Z);
                                float ndx = nCx - bCx;
                                float ndz = nCz - bCz;
                                float nlen = MathF.Sqrt(ndx * ndx + ndz * ndz);
                                if (nlen < 1.0f) continue;
                                // Must face the same sunlit facade side
                                float sameSide = (ndx / nlen) * ox + (ndz / nlen) * oz;
                                if (sameSide < 0.45f) continue;
                                float dSq = (nCx - wCx) * (nCx - wCx) + (nCz - wCz) * (nCz - wCz);
                                if (dSq > 25f && dSq < bestNbDist)
                                {
                                    bestNbDist = dSq;
                                    bestNb = zj;
                                }
                            }
                            if (bestNb < 0) continue;

                            for (int di = 0; di < tryDists.Length; di++)
                            {
                                float dist = tryDists[di];
                                float cx = wCx + ox * dist - oz * 4.5f;
                                float cz = wCz + oz * dist + ox * 4.5f;
                                float cy = MathF.Max(terrain.SampleHeight(cx, cz), b.GroundY) + 4.2f;
                                float midX = wCx + ox * (dist * 0.5f);
                                float midZ = wCz + oz * (dist * 0.5f);
                                if (!sionCity.IsSolidBuildingAtXz(cx, cz, 1.5f) &&
                                    !sionCity.IsSolidBuildingAtXz(midX, midZ, 0.8f))
                                {
                                    breachBldg = b;
                                    targetBay = zm;
                                    targetIdx = zi;
                                    neighborBay = bZones[bestNb];
                                    neighborIdx = bestNb;
                                    float nCx = 0.5f * (bZones[bestNb].BoundsMin.X + bZones[bestNb].BoundsMax.X);
                                    float nCz = 0.5f * (bZones[bestNb].BoundsMin.Z + bZones[bestNb].BoundsMax.Z);
                                    bestCam = new Vector3(cx, cy, cz);
                                    bestLook = new Vector3(0.5f * (wCx + nCx), wCy + 2.6f, 0.5f * (wCz + nCz));
                                    found = true;
                                    break;
                                }
                            }
                            if (found) break;
                        }
                        if (found) break;
                    }
                }

                if (found)
                {
                    float wCx = 0.5f * (targetBay.BoundsMin.X + targetBay.BoundsMax.X);
                    float wCz = 0.5f * (targetBay.BoundsMin.Z + targetBay.BoundsMax.Z);
                    float wCy = 0.5f * (targetBay.BoundsMin.Y + targetBay.BoundsMax.Y);
                    var bFracs = new List<BuildingFractureEvent>();
                    var bRub = new List<TerrainStampEvent>();
                    var bPt = new System.Numerics.Vector3(wCx, wCy, wCz);
                    for (int k = 0; k < 10 && !sionCity.IsZoneCollapsed(breachBldg.BuildingId, targetIdx); k++)
                    {
                        sionCity.ApplyBlastDamage(bPt, 2.4f, 950f, bFracs, bRub);
                    }
                    if (neighborBay is { } nb && neighborIdx >= 0)
                    {
                        float nCx = 0.5f * (nb.BoundsMin.X + nb.BoundsMax.X);
                        float nCz = 0.5f * (nb.BoundsMin.Z + nb.BoundsMax.Z);
                        float nCy = 0.5f * (nb.BoundsMin.Y + nb.BoundsMax.Y);
                        var nPt = new System.Numerics.Vector3(nCx, nCy, nCz);
                        for (int k = 0; k < 4 && sionCity.GetZoneDamageByte(breachBldg.BuildingId, neighborIdx) < 95; k++)
                        {
                            sionCity.ApplyBlastDamage(nPt, 3.2f, 45f, bFracs, bRub);
                        }
                    }
                    foreach (var r in bRub)
                    {
                        state.ApplyTerrainStamp(r, recordInLedger: true);
                    }
                    _showcaseCamPos = bestCam;
                    _showcaseLookPt = bestLook;
                    GD.Print($"SHOWCASE_OLDTOWN: bldg={breachBldg.BuildingId} targetCollapsed={sionCity.IsZoneCollapsed(breachBldg.BuildingId, targetIdx)} nbDmg={sionCity.GetZoneDamageByte(breachBldg.BuildingId, neighborIdx)} cam={_showcaseCamPos} look={_showcaseLookPt}");
                }
                else
                {
                    _showcaseCamPos = new Vector3(87.1f, terrain.SampleHeight(87.1f, -31f) + 4.5f, -31f);
                    _showcaseLookPt = new Vector3(87.1f, terrain.SampleHeight(87.1f, -69.4f) + 6.5f, -69.4f);
                    GD.Print($"SHOWCASE_OLDTOWN_FALLBACK: cam={_showcaseCamPos} look={_showcaseLookPt}");
                }
            }
        }
        else if (shotName is "pont_chandoline" or "rhone_river")
        {
            // Directly over the Rhone water channel looking upstream NE into Pont de Chandoline (180, 818)
            float camX = 52f;
            float camZ = 958f;
            float camY = terrain.SampleHeight(camX, camZ) + 13.5f;
            float lookY = terrain.SampleHeight(192f, 800f) + 9.5f;
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(192f, lookY, 800f);
        }
        else if (shotName == "desert_outer")
        {
            float camX = 540f;
            float camZ = 540f;
            float camY = MathF.Max(terrain.SampleHeight(camX, camZ) + 46f, 65f);
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(1400f, 12f, 1400f);
        }
        else if (shotName is "valere_horizon" or "alpine_skyline")
        {
            // Elevated East/SE Valere drone vantage looking W/SW over Valere Basilica, downtown Sion, Mont d'Orge, Rhone valley & 49.152 km Alps
            float camX = 310f;
            float camZ = -135f;
            float camY = MathF.Max(terrain.SampleHeight(camX, camZ) + 75f, 208f);
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(-420f, 62f, -95f);
        }
        else if (shotName is "valere_wall_intact")
        {
            // Close-up on BID=451 z[11] exposed East/NE Valere curtain wall (183.55, 115.50, -257.60)
            _showcaseCamPos = new Vector3(194.3f, 116.0f, -261.4f);
            _showcaseLookPt = new Vector3(182.8f, 115.0f, -257.2f);
        }
        else if (shotName is "valere_wall_breach" or "valere_breach")
        {
            // Fire live 105mm Recoilless shells at Valere BID=451 z[11] (183.55, 115.50, -257.60) and let rubble settle.
            var prevPhase = state.Phase;
            if (state.Phase == MatchPhase.Lobby)
            {
                state.Phase = MatchPhase.Active;
            }
            var shooterPos = new System.Numerics.Vector3(196.8f, 115.8f, -259.6f);
            var recoilMod = new MountedModule(Catalog.Recoilless, "hardpoint_right_arm", Catalog.Recoilless.OptimalTemp);
            var recoilRoot = OrdnanceCatalogMapper.ResolveRoot(Catalog.Recoilless);
            var impactTargets = new System.Numerics.Vector3[]
            {
                new(183.55f, 115.50f, -257.60f),
                new(183.62f, 115.20f, -256.20f),
                new(183.48f, 116.50f, -258.40f),
                new(183.55f, 114.10f, -257.10f),
            };
            var stepEvents = new List<ISimEvent>(32);
            for (int tick = 0; tick < 180; tick++)
            {
                if (tick < impactTargets.Length * 10 && tick % 10 == 0)
                {
                    var tgt = impactTargets[tick / 10];
                    var dir = System.Numerics.Vector3.Normalize(tgt - shooterPos);
                    inner.Ordnance.FireWeapon(new OrdnanceFireRequest(
                        Module: recoilMod,
                        ShooterStableId: 1UL,
                        ShooterContender: null,
                        ShooterLabel: "ShowcaseRecoilless",
                        IsSpectatorShooter: false,
                        ShooterEntityId: -1,
                        ShooterPos: shooterPos,
                        MuzzlePos: shooterPos,
                        AimDir: dir,
                        AimDist: (tgt - shooterPos).Length(),
                        SpreadRad: 0f,
                        TargetEntityStableId: 0UL,
                        RootDef: recoilRoot,
                        WeaponKey: Catalog.Recoilless.Procedural?.Key));
                }
                inner.Step();
                stepEvents.Clear();
                inner.DrainStepEvents(stepEvents);
                _fortressBreach.ConsumeEvents(state, stepEvents, null, new Vector3(192.4f, 114.6f, -264.0f), hasCam: true);
                _fortressBreach.Sync(state, 1f / 60f);
            }
            for (int settle = 0; settle < 75; settle++)
            {
                _fortressBreach.Sync(state, 0.04f);
            }
            state.Phase = prevPhase;
            _showcaseCamPos = new Vector3(192.4f, 114.6f, -264.0f);
            _showcaseLookPt = new Vector3(182.8f, 114.5f, -256.8f);
            GD.Print($"SHOWCASE_VALERE_BREACH: cells={state.SionCity?.ActiveDecomposedCellCount ?? 0} staticStones={_fortressBreach.StaticStoneCount} talusHeroStones={_fortressBreach.TalusHeroStoneCount} mortarFaces={_fortressBreach.TrimmedMortarFaceCount} transient={_fortressBreach.TransientStoneCount} terrainBrushes={state.Terrain.Brushes.Count}");
        }
        else if (shotName is "valere_daylight" or "basilique_de_valere_daylight")
        {
            // Exact EXIF GPS vantage from F:\Projects\sion-reference-photos\landmarks_civic\basilique_de_valere_daylight.jpg
            const float camX = 251.29f;
            const float camZ = -235.13f;
            float camY = terrain.SampleHeight(camX, camZ) + 1.7f;
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(162f, 127f, -234f);
        }
        else if (shotName is "paladin_level" or "paladin_feet")
        {
            // Grounded Paladin close-up on Place de la Planta framing feet + legs + ground contact shadow
            float px = -392f;
            float pz = -86f;
            float py = terrain.SampleHeight(px, pz);
            var player = state.Contenders.Count > 0 ? state.Contenders[0] : null;
            if (player is not null)
            {
                player.Grid.SwapChassis(Catalog.Paladin);
                inner.SetContenderPose(player.Id, px, pz, 0.65f);
            }
            float camX = px + 6.4f;
            float camZ = pz + 5.2f;
            float camY = terrain.SampleHeight(camX, camZ) + 1.55f;
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(px, py + 2.3f, pz);
            _camera.Fov = 46f;
        }
        else if (shotName is "storm_break" or "stormbreak")
        {
            // Guerite Brulefer / Mont d'Orge ridge panoramic framing across Sion + Tourbillon + Valere toward sun & broken thunderheads
            float camX = -320f;
            float camZ = -260f;
            float camY = MathF.Max(terrain.SampleHeight(camX, camZ) + 72f, 195f);
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(280f, 128f, 340f);
            local.ApplyAuthoritativeWeather(WeatherPresets.StormBreak);
            _atmosphere.SnapWeather(WeatherPresets.StormBreak);
        }
        else if (shotName is "night_sion" or "nightsion")
        {
            // Old Town Rue de Lausanne / Imperial Floodlight Tower #6 (-208.48, -114.45, aimYaw=1.401)
            // sweeping across Cut 20b crepi facades, shutters, balconies, canvas stores & Cut 21a pavers
            // while municipal street lanterns remain dark/dead (abandoned-city vision).
            const float baseCamX = -230.5f;
            const float baseCamZ = -108.5f;
            const float targetX = -188.0f;
            const float targetZ = -111.5f;
            float camX = baseCamX;
            float camZ = baseCamZ;
            bool foundOpen = !state.IsSolidBuildingAtXz(camX, camZ, 2.5f);
            if (!foundOpen)
            {
                for (int r = 2; r <= 24 && !foundOpen; r += 2)
                {
                    for (int dx = -r; dx <= r && !foundOpen; dx += 2)
                    {
                        for (int dz = -r; dz <= r && !foundOpen; dz += 2)
                        {
                            if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                            float tx = baseCamX + dx;
                            float tz = baseCamZ + dz;
                            if (!state.IsSolidBuildingAtXz(tx, tz, 2.5f))
                            {
                                camX = tx;
                                camZ = tz;
                                foundOpen = true;
                            }
                        }
                    }
                }
            }

            // Place player mech subtly in the Rue de Lausanne street corridor ahead of Tower #6
            float px = -215.0f;
            float pz = -112.5f;
            if (state.IsSolidBuildingAtXz(px, pz, 2.5f))
            {
                px = camX + 6.0f;
                pz = camZ - 1.0f;
            }
            float fwdX = targetX - px;
            float fwdZ = targetZ - pz;
            float yaw = MathF.Atan2(fwdX, fwdZ);

            var player = state.Contenders[0];
            inner.SetContenderPose(player.Id, px, pz, yaw);
            float camGroundY = terrain.SampleHeight(camX, camZ);
            float targetGroundY = terrain.SampleHeight(targetX, targetZ);
            _showcaseCamPos = new Vector3(camX, camGroundY + 5.8f, camZ);
            _showcaseLookPt = new Vector3(targetX, targetGroundY + 7.2f, targetZ);
            local.ApplyAuthoritativeWeather(WeatherPresets.NightClear);
            _atmosphere.SnapWeather(WeatherPresets.NightClear);
            _arena.SetAtmosphereLighting(_atmosphere.NightFactor, _atmosphere.CurrentVisualWeather);
            GD.Print($"SHOWCASE_NIGHT_SION: open={foundOpen} player=({px:F1},{pz:F1}) cam={_showcaseCamPos} look={_showcaseLookPt} insideCam={state.IsSolidBuildingAtXz(camX, camZ, 0f)}");
        }
        else if (shotName is "nye_fireworks" or "fireworks_night")
        {
            // Place de la Planta vantage looking NE across Sion Old Town rooftops toward Valere & Tourbillon castles
            const float camX = -408f;
            const float camZ = -76.2f;
            float camY = terrain.SampleHeight(camX, camZ) + 2.4f;
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(185f, 188f, -310f);
            _camera.Fov = 62f;

            local.ApplyAuthoritativeWeather(WeatherPresets.NightClear);
            _atmosphere.SnapWeather(WeatherPresets.NightClear);
            _arena.SetAtmosphereLighting(_atmosphere.NightFactor, _atmosphere.CurrentVisualWeather);

            float? overrideStartSec = null;
            if (float.TryParse(GetCliArg("--fireworks-time"), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedT) &&
                float.IsFinite(parsedT) && parsedT >= 0f)
            {
                overrideStartSec = parsedT;
            }
            Vector4 liveWind = _atmosphere.LiveWeatherWind;
            _fireworks.SetValleyWind(new Vector3(liveWind.X, 0f, liveWind.Z));
            float actualStartSec = _fireworks.StartDemoForShowcaseCapture(overrideStartSec);
            _showcaseFireworksActive = true;
            GD.Print($"SHOWCASE_NYE_FIREWORKS: cam={_showcaseCamPos} look={_showcaseLookPt} startSec={actualStartSec:F2} targetFrames={_showcaseTargetFrames}");
        }
        else if (TryResolveReferenceManifestPose(shotName, terrain, out Vector3 refCamPos, out Vector3 refLookPt, out float refFovDeg))
        {
            _showcaseCamPos = refCamPos;
            _showcaseLookPt = refLookPt;
            _camera.Fov = refFovDeg;
        }
        else // "clavau_terraces" or default
        {
            // Open green Clavau hillside terraces + dry-stone wall segment + GPU grass groundcover ring
            float camX = 695f;
            float camZ = -1042f;
            float lookX = 725f;
            float lookZ = -992f;
            if (state.SionCity is { } city)
            {
                foreach (var b in city.Catalog.Buildings)
                {
                    if (b.Name.StartsWith("Mur en pierres", StringComparison.OrdinalIgnoreCase) &&
                        b.BoundsMin.X >= 450f && b.BoundsMax.Z <= -850f)
                    {
                        var zones = city.Catalog.GetZonesForBuilding(b.BuildingId);
                        if (zones.Length > 0)
                        {
                            ref readonly var z0 = ref zones[0];
                            float wx = 0.5f * (z0.BoundsMin.X + z0.BoundsMax.X);
                            float wz = 0.5f * (z0.BoundsMin.Z + z0.BoundsMax.Z);
                            // Camera stands South-West (downhill/open side) looking North-East at the sunlit terrace wall & grass
                            float tryCamX = wx - 11f;
                            float tryCamZ = wz + 14f;
                            if (!city.IsSolidBuildingAtXz(tryCamX, tryCamZ, 2.5f))
                            {
                                camX = tryCamX;
                                camZ = tryCamZ;
                                lookX = wx + 6f;
                                lookZ = wz - 2f;
                                break;
                            }
                        }
                    }
                }
            }
            float camY = terrain.SampleHeight(camX, camZ) + 3.6f;
            float lookY = terrain.SampleHeight(lookX, lookZ) + 2.2f;
            _showcaseCamPos = new Vector3(camX, camY, camZ);
            _showcaseLookPt = new Vector3(lookX, lookY, lookZ);
        }

        FlushSceneForShowcasePose(local, state);
    }

    private static void ParkAutomatedEntities(ArenaSession inner, MatchState state)
    {
        for (int i = 0; i < state.Contenders.Count; i++)
        {
            inner.SetContenderPose(state.Contenders[i].Id, -1420f + i * 8f, 1420f, 0f);
        }
        for (int i = 0; i < state.Spectators.Spectators.Count; i++)
        {
            inner.SetSpectatorPose(state.Spectators.Spectators[i].Id, -1420f + i * 8f, 1400f, 0f);
        }
    }

    private void FlushSceneForShowcasePose(LocalArenaSession local, MatchState state)
    {
        _arena.SetCleanCaptureMode(_cleanCaptureMode);
        _camera.GlobalPosition = _showcaseCamPos;
        _camera.LookAt(_showcaseLookPt, Vector3.Up);
        _rig.SyncFrame(local, _elapsedSeconds, 1f / 60f, 1f, flushTilesSync: true, syncArena: true, syncPrecipitation: false);
        if (_cleanCaptureMode)
        {
            ApplyCleanCaptureCuratedOverrides();
        }
    }

    private void ApplyCleanCaptureCuratedOverrides()
    {
        if (!_cleanCaptureMode || _roundaboutConeStrippedForCapture || _props is null)
        {
            return;
        }
        if (_props.FindChild("Curated_france_roundabout_island", recursive: true, owned: false) is not MultiMeshInstance3D mmi ||
            mmi.Multimesh?.Mesh is not ArrayMesh srcMesh)
        {
            return;
        }
        int surfCount = srcMesh.GetSurfaceCount();
        bool hasWireframeCone = false;
        for (int s = 0; s < surfCount; s++)
        {
            var mat = srcMesh.SurfaceGetMaterial(s);
            if (string.Equals(mat?.ResourceName, "metal_galv", StringComparison.OrdinalIgnoreCase))
            {
                hasWireframeCone = true;
                break;
            }
        }
        if (!hasWireframeCone)
        {
            _roundaboutConeStrippedForCapture = true;
            return;
        }
        var cleanMesh = new ArrayMesh();
        int dstIdx = 0;
        for (int s = 0; s < surfCount; s++)
        {
            var mat = srcMesh.SurfaceGetMaterial(s);
            if (string.Equals(mat?.ResourceName, "metal_galv", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var arrays = srcMesh.SurfaceGetArrays(s);
            var primType = srcMesh.SurfaceGetPrimitiveType(s);
            cleanMesh.AddSurfaceFromArrays(primType, arrays);
            if (mat is not null)
            {
                cleanMesh.SurfaceSetMaterial(dstIdx, mat);
            }
            dstIdx++;
        }
        mmi.Multimesh.Mesh = cleanMesh;
        _roundaboutConeStrippedForCapture = true;
    }

    private bool InitializeTourConfig(string? cliMapTour, string? cliGeotagPose, string? cliTourOut)
    {
        _tourPoses.Clear();
        _tourCaptures.Clear();
        _tourPoseIndex = 0;
        _tourPoseFrameCount = 0;

        string defaultOutName = cliGeotagPose is not null ? "geotag_captures" : "tour_captures";
        _tourOutDir = System.IO.Path.GetFullPath(string.IsNullOrWhiteSpace(cliTourOut)
            ? System.IO.Path.Combine(System.Environment.CurrentDirectory, defaultOutName)
            : cliTourOut);

        try
        {
            SionMetadata? meta = TryLoadSionMetadata();
            if (cliMapTour is not null)
            {
                if (string.IsNullOrWhiteSpace(cliMapTour))
                {
                    GD.PrintErr("TOUR ERROR: --map-tour requires a pose manifest path.");
                    return false;
                }
                _tourPoses.AddRange(GeotagPoseParser.Parse(cliMapTour, meta));
            }
            else if (cliGeotagPose is not null)
            {
                string resolved = (string.IsNullOrWhiteSpace(cliGeotagPose) ||
                                   string.Equals(cliGeotagPose.Trim(), "default", StringComparison.OrdinalIgnoreCase))
                    ? ResolveDefaultSionGeotagPath()
                    : cliGeotagPose;
                _tourPoses.AddRange(GeotagPoseParser.Parse(resolved, meta));
            }
            if (_tourPoses.Count > 0 &&
                int.TryParse(GetCliArg("--max-poses"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxPoses) &&
                maxPoses > 0 &&
                maxPoses < _tourPoses.Count)
            {
                _tourPoses.RemoveRange(maxPoses, _tourPoses.Count - maxPoses);
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"TOUR ERROR: failed loading tour poses: {ex.Message}");
            _tourPoses.Clear();
            return false;
        }

        if (_tourPoses.Count == 0)
        {
            GD.PrintErr("TOUR ERROR: pose manifest is empty (0 poses); exiting cleanly.");
            return false;
        }

        return true;
    }

    private static SionMetadata? TryLoadSionMetadata()
    {
        try
        {
            string sionDir = SionMapLoader.LocateSionDirectory();
            string metaPath = System.IO.Path.Combine(sionDir, "metadata.json");
            if (System.IO.File.Exists(metaPath))
            {
                return SionMapLoader.LoadMetadata(metaPath);
            }
        }
        catch
        {
        }
        return null;
    }

    private static string ResolveDefaultSionGeotagPath()
    {
        string dir = AssetPathResolver.LocateSubdirectory(
            System.IO.Path.Combine("maps", "sion"),
            d => System.IO.Directory.Exists(d) && System.IO.File.Exists(System.IO.Path.Combine(d, "geotag_benchmark_sion.json")),
            "containing geotag_benchmark_sion.json");
        return System.IO.Path.Combine(dir, "geotag_benchmark_sion.json");
    }

    private void SetupTourRun(IClientArenaSession session)
    {
        if (session is not LocalArenaSession local || _tourPoses.Count == 0)
        {
            return;
        }
        var inner = local.Inner;
        var state = inner.State;
        _arena.SetCleanCaptureMode(_cleanCaptureMode);
        ParkAutomatedEntities(inner, state);
        _hud.Visible = false;
        _dropReticleMesh.Visible = false;
        _showcaseConfigured = true;
        _tourPoseIndex = 0;
        _tourPoseFrameCount = 0;
        _tourFrameMs.Clear();
        _tourGpuMs.Clear();
        _tourCpuMs.Clear();
        _tourLastTick = Stopwatch.GetTimestamp();
        if (!_tourPerfEnabled && DisplayServer.GetName() != "headless")
        {
            // Offline verification tour captures combine 2x SSAA with multi-frame static TAA convergence
            // (18 settle frames) strictly on non-benchmark tour runs (never during live play or RTD_TOUR_PERF).
            Viewport vp = GetViewport();
            vp.UseTaa = true;
            vp.ScreenSpaceAA = Viewport.ScreenSpaceAAEnum.Fxaa;
            vp.Scaling3DMode = Viewport.Scaling3DModeEnum.Bilinear;
            vp.Scaling3DScale = 2.0f;
            vp.AnisotropicFilteringLevel = Viewport.AnisotropicFiltering.Anisotropy16X;
            GD.Print($"TOUR AA CONFIG: useTaa={vp.UseTaa} screenSpaceAA={vp.ScreenSpaceAA} msaa3d={vp.Msaa3D} ssaaMode={vp.Scaling3DMode} ssaaScale={vp.Scaling3DScale:F2} aniso={vp.AnisotropicFilteringLevel} settleFrames={TourSettleFramesPerPose}");
        }
        ApplyTourPose(local, _tourPoses[0]);
    }

    private void ApplyTourPose(LocalArenaSession local, SionCameraPoseSpec pose)
    {
        var state = local.Inner.State;
        float groundY = SionFloodlightCatalog.ResolvePadGroundY(pose.ArenaX, pose.ArenaZ, state.Terrain);
        float camY = groundY + pose.HeightM;
        _showcaseCamPos = new Vector3(pose.ArenaX, camY, pose.ArenaZ);
        var dir = SionLv95Transform.CompassHeadingPitchToDirection(pose.YawDeg, pose.PitchDeg);
        _showcaseLookPt = _showcaseCamPos + new Vector3(dir.X, dir.Y, dir.Z) * 80f;
        _camera.Fov = pose.FovDeg;
        _atmosphere.VolumetricEffect?.ResetCloudHistory();
        FlushSceneForShowcasePose(local, state);
    }

    private void StepTourPoseAndCapture()
    {
        if (!HasTourRun || _tourPoseIndex >= _tourPoses.Count)
        {
            return;
        }
        _tourPoseFrameCount++;
        int settleFrames = _tourPerfEnabled ? TourPerfSettleFramesPerPose : TourSettleFramesPerPose;
        if (_tourPerfEnabled)
        {
            long now = Stopwatch.GetTimestamp();
            double fms = (now - _tourLastTick) * 1000.0 / Stopwatch.Frequency;
            _tourLastTick = now;
            if (_tourPoseFrameCount > 12)
            {
                _tourFrameMs.Add(fms);
                _tourGpuMs.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(PerfViewportRid));
                _tourCpuMs.Add(RenderingServer.ViewportGetMeasuredRenderTimeCpu(PerfViewportRid));
            }
        }
        if (_tourPoseFrameCount < settleFrames)
        {
            return;
        }

        var pose = _tourPoses[_tourPoseIndex];
        if (_tourPerfEnabled)
        {
            static double AvgList(List<double> xs)
            {
                if (xs.Count == 0) return 0;
                double s = 0;
                for (int i = 0; i < xs.Count; i++) s += xs[i];
                return s / xs.Count;
            }
            double dc = Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
            double prims = Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame);
            double objs = Performance.GetMonitor(Performance.Monitor.RenderTotalObjectsInFrame);
            var volFx = _atmosphere.VolumetricEffect;
            var gcFx = _atmosphere.GroundCoverEffect;
            var csFx = _atmosphere.ContactShadowsEffect;
            GD.Print(string.Format(
                CultureInfo.InvariantCulture,
                "TOUR_PERF id={0} q={1} pitch={2:F1} frameMs={3:F2} vpGpuMs={4:F2} vpCpuMs={5:F2} dc={6:F0} prims={7:F0} objs={8:F0} rcga={9} kit={10} culled={11} volTot={12:F3} clouds={13:F3} godrays={14:F3} volMarch={15:F3} volComp={16:F3} gcTot={17:F3} csMs={18:F3} cloudSize={19}x{20}",
                pose.Id,
                _graphicsSettings.TerrainQuality,
                pose.PitchDeg,
                AvgList(_tourFrameMs),
                AvgList(_tourGpuMs),
                AvgList(_tourCpuMs),
                dc,
                prims,
                objs,
                _worldCity.ActiveLod1TileCount,
                _worldCity.ActiveKitTileCount,
                _worldCity.CulledTileCount,
                volFx?.LastTotalGpuMs ?? 0.0,
                volFx?.LastCloudGpuMs ?? 0.0,
                volFx?.LastGodrayGpuMs ?? 0.0,
                volFx?.LastMarchGpuMs ?? 0.0,
                volFx?.LastCompGpuMs ?? 0.0,
                gcFx?.LastTotalGpuMs ?? 0.0,
                csFx?.LastGpuMs ?? 0.0,
                volFx?.LastCloudSize.X ?? 0,
                volFx?.LastCloudSize.Y ?? 0));
            _tourFrameMs.Clear();
            _tourGpuMs.Clear();
            _tourCpuMs.Clear();
        }
        System.IO.Directory.CreateDirectory(_tourOutDir);
        string fileName = $"{pose.Id}.png";
        string outPngPath = System.IO.Path.Combine(_tourOutDir, fileName);
        if (System.IO.File.Exists(outPngPath) && _tourCaptures.Exists(c => string.Equals(c.Image, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            fileName = $"{pose.Id}_{_tourPoseIndex + 1:D2}.png";
            outPngPath = System.IO.Path.Combine(_tourOutDir, fileName);
        }

        if (DisplayServer.GetName() != "headless")
        {
            var img = GetViewport().GetTexture()?.GetImage();
            if (img is not null)
            {
                var err = img.SavePng(outPngPath);
                GD.Print($"TOUR POSE SAVED: [{_tourPoseIndex + 1}/{_tourPoses.Count}] {outPngPath} ({img.GetWidth()}x{img.GetHeight()}, err={err})");
            }
        }

        double lv95E = pose.Lv95E;
        double lv95N = pose.Lv95N;
        if (_session is LocalArenaSession localMeta && localMeta.Inner.State.SionMap is { } sionMap)
        {
            (lv95E, lv95N) = SionLv95Transform.ArenaToLv95(pose.ArenaX, pose.ArenaZ, sionMap.Metadata);
        }

        _tourCaptures.Add(new TourCaptureRecord(
            Id: pose.Id,
            Image: fileName,
            ArenaX: _showcaseCamPos.X,
            ArenaY: _showcaseCamPos.Y,
            ArenaZ: _showcaseCamPos.Z,
            Lv95E: lv95E,
            Lv95N: lv95N,
            HeightM: pose.HeightM,
            YawDeg: pose.YawDeg,
            PitchDeg: pose.PitchDeg,
            FovDeg: pose.FovDeg,
            Source: pose.Source,
            Note: pose.Note));

        _tourPoseIndex++;
        if (_tourPoseIndex < _tourPoses.Count && _session is LocalArenaSession localNext)
        {
            _tourPoseFrameCount = 0;
            _tourFrameMs.Clear();
            _tourGpuMs.Clear();
            _tourCpuMs.Clear();
            _tourLastTick = Stopwatch.GetTimestamp();
            ApplyTourPose(localNext, _tourPoses[_tourPoseIndex]);
            return;
        }

        string capturesPath = System.IO.Path.Combine(_tourOutDir, "captures.json");
        var jsonOpts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        };
        System.IO.File.WriteAllText(
            capturesPath,
            System.Text.Json.JsonSerializer.Serialize(_tourCaptures, jsonOpts) + System.Environment.NewLine,
            new System.Text.UTF8Encoding(false));
        GD.Print($"TOUR CAPTURE COMPLETE: {_tourCaptures.Count} poses -> {capturesPath}");
        GetTree().Quit(0);
    }

    private static bool TryResolveReferenceManifestPose(
        string poseId,
        TerrainField terrain,
        out Vector3 camPos,
        out Vector3 lookPt,
        out float fovDeg)
    {
        camPos = Vector3.Zero;
        lookPt = Vector3.Zero;
        fovDeg = 56f;
        if (string.IsNullOrWhiteSpace(poseId))
        {
            return false;
        }

        string manifestPath = System.Environment.GetEnvironmentVariable("RTD_REF_MANIFEST")
            ?? @"F:\Projects\sion-reference-photos\manifest.json";
        if (!System.IO.File.Exists(manifestPath))
        {
            return false;
        }

        try
        {
            using var fs = System.IO.File.OpenRead(manifestPath);
            using var doc = System.Text.Json.JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("items", out var items))
            {
                return false;
            }
            foreach (var item in items.EnumerateArray())
            {
                string fname = item.GetProperty("filename").GetString() ?? string.Empty;
                string stem = System.IO.Path.GetFileNameWithoutExtension(fname);
                if (!string.Equals(stem, poseId, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(fname, poseId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                float wx = item.GetProperty("rtd_wx").GetSingle();
                float wz = item.GetProperty("rtd_wz").GetSingle();
                float wy = terrain.SampleHeight(wx, wz) + 1.7f;
                camPos = new Vector3(wx, wy, wz);

                if (item.TryGetProperty("heading_deg", out var hProp) &&
                    hProp.ValueKind == System.Text.Json.JsonValueKind.Number)
                {
                    var d = SionLv95Transform.CompassHeadingPitchToDirection(hProp.GetSingle(), 0f);
                    var dir = new Vector3(d.X, d.Y, d.Z);
                    lookPt = camPos + dir * 80f;
                }
                else
                {
                    lookPt = new Vector3(0f, terrain.SampleHeight(0f, 0f) + 5f, 0f);
                }

                if (item.TryGetProperty("focal_35mm", out var fProp) &&
                    fProp.ValueKind == System.Text.Json.JsonValueKind.Number)
                {
                    float focal = fProp.GetSingle();
                    if (focal > 8f)
                    {
                        fovDeg = Math.Clamp(2f * MathF.Atan(12f / focal) * (180f / MathF.PI), 18f, 75f);
                    }
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Main: failed parsing reference pose manifest '{manifestPath}': {ex.Message}");
        }
        return false;
    }

    private void SaveShowcasePreviewAndQuit()
    {
        string? previewOut = GetCliArg("--preview-out");
        if (string.IsNullOrWhiteSpace(previewOut))
        {
            previewOut = System.Environment.GetEnvironmentVariable("RTD_PREVIEW_OUT");
        }
        if (string.IsNullOrWhiteSpace(previewOut))
        {
            previewOut = System.Environment.GetEnvironmentVariable("RTD_CAPTURE_PREVIEW");
        }
        if (!string.IsNullOrWhiteSpace(previewOut) && DisplayServer.GetName() != "headless")
        {
            string? dir = System.IO.Path.GetDirectoryName(previewOut);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }
            var img = GetViewport().GetTexture()?.GetImage();
            if (img is not null)
            {
                var err = img.SavePng(previewOut);
                GD.Print($"SHOWCASE PREVIEW SAVED: {previewOut} ({img.GetWidth()}x{img.GetHeight()}, shot={_showcaseShot}, err={err})");
            }
        }
        if (_showcaseFireworksActive && _fireworks is not null)
        {
            double vpGpuMs = RenderingServer.ViewportGetMeasuredRenderTimeGpu(PerfViewportRid);
            double vpCpuMs = RenderingServer.ViewportGetMeasuredRenderTimeCpu(PerfViewportRid);
            GD.Print(
                $"SHOWCASE_NYE_FIREWORKS_STATS: showTime={_fireworks.CurrentShowTimeSec:F2}s " +
                $"gpuMs={vpGpuMs:F2} cpuMs={vpCpuMs:F2} shells={_fireworks.TotalShellsBursted} " +
                $"lasers={_fireworks.ActiveLaserCount} flashes={_fireworks.ActiveFlashCount} " +
                $"particles={_fireworks.TotalEmittedParticles}");
        }
        GetTree().Quit(0);
    }

    public override void _ExitTree()
    {
        _fireworks?.ShutdownAndDispose();
        _killShotCam.Reset();
        Engine.TimeScale = 1.0;
        _hamrHost?.Dispose();
        _hamrHost = null;
        _hamrSession = null;
        DisposeSessionAndDirectory();
        _cosmeticEntitlementService?.Dispose();
        _cosmeticEntitlementService = null;
        _liveWeatherProvider?.Dispose();
        _liveWeatherProvider = null;
    }

    internal void ResetForHamr()
    {
        _pendingRenderSimEvents.Clear();
        Reset(_seed, _mapKind, skipInitialDrop: true);
    }

    private void RequestRematchOrResetForHamr()
    {
        if (_hamrHost is not null)
        {
            Reset(_seed, _mapKind, skipInitialDrop: true);
            _hamrHost.RebindAfterReset();
            return;
        }
        _session?.RequestNewMatch(ResolveSeedForRematch(), _mapKind);
    }

    public void Reset(int seed, ArenaMapKind? mapKind = null, bool skipInitialDrop = false, byte? squadSize = null)
    {
        _seed = seed;
        if (mapKind.HasValue)
        {
            _mapKind = mapKind.Value;
        }
        if (squadSize.HasValue)
        {
            _squadSize = (byte)Math.Clamp((int)squadSize.Value, 1, 4);
        }

        DisposeSessionAndDirectory();
        ClearRetainedReconnect();
        Failure = null;
        _hud.SetNetworkError(null);

        try
        {
            WeatherMode initMode = ResolveStartupWeatherMode(out bool hasEnvWeather);
            TimeOfDayMode initTod = ResolveStartupTimeOfDayMode(initMode, out bool hasEnvTod);
            var localSession = new LocalArenaSession(
                seed,
                _mapKind,
                _callsign,
                skipInitialDrop,
                squadSize: _squadSize,
                localCosmetics: _gameSettings.Cosmetics,
                startInLobby: false,
                weatherMode: initMode,
                timeOfDayMode: initTod);
            if (_liveWeatherProvider?.LatestWeather is { } latestLive)
            {
                localSession.SeedLiveWeatherObservation(latestLive);
            }
            localSession.ApplyAuthoritativeWeather(ResolveEffectiveWeather(initMode, initTod, _mapKind, hasEnvWeather, hasEnvTod));
            _session = localSession;
            SetScreenMode(ClientScreenMode.InMatch);
            BindSessionPresentation(resetCamera: true);
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            GD.PushError("LocalArenaSession startup failed: " + ex);
        }
    }

    private void EnterMainMenuBackdrop(bool backdropAlreadyWarmed = false)
    {
        DisposeSessionAndDirectory();
        _audio?.ResetForSession(null);
        Failure = null;
        _hud.SetNetworkError(null);
        if (!backdropAlreadyWarmed)
        {
            _menuBackdropAtmoApplied = false;
            EnsureMenuSionBackdrop();
        }
        if (_menuSionData is not null)
        {
            _ = RustToDust.Core.Navigation.StaticOccupancy.PrewarmSionPristineAsync(_menuSionData);
        }
        _mainMenu.SetDefaults(_callsign, _directoryUrl, _mapKind, DefaultNetPort, _squadSize);
        _mainMenu.SetCosmetics(_gameSettings.Cosmetics);
        _mainMenu.SetHostPanelOpen(false);
        _mainMenu.SetCustomizePanelOpen(false);
        _cosmeticPreview?.Deactivate();
        SetScreenMode(ClientScreenMode.MainMenu);
    }

    internal void ReturnToMainMenu()
    {
        if (_transitionStage != TransitionStage.None)
        {
            return;
        }
        bool needsVisibleRestore = !IsAutomatedRun &&
            _splashScreen is not null &&
            (_mapKind != ArenaMapKind.Sion ||
             !_terrain.IsSameSionMapBound(_menuSionData) ||
             _atmosphere.SkyVisibility.NeedsPristineRebuildForSion(_menuSionData?.CityCatalog));
        if (needsVisibleRestore)
        {
            BeginNonBlockingTransition(
                heading: "MAIN MENU",
                detail: "RESTORING SION BACKDROP...",
                label: $"ReturnToMainMenu({_mapKind}->Sion)",
                backgroundLauncher: null,
                onComplete: _ => ReturnToMainMenuImmediate());
            return;
        }
        ReturnToMainMenuImmediate();
    }

    private void ReturnToMainMenuImmediate()
    {
        long t0 = Stopwatch.GetTimestamp();
        _mainMenu.SetStatus(null);
        ClearRetainedReconnect();
        EnterMainMenuBackdrop();
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"Transition [ReturnToMainMenuImmediate] completed in {ms:F1} ms");
    }

    private void ClearRetainedReconnect()
    {
        _lastRemoteEndpoint = null;
        _lastReconnectToken = Guid.Empty;
        _hud?.SetReconnectAvailable(false);
        _serverBrowser?.SetReconnectAvailable(null, Guid.Empty);
    }

    private void DisposeSessionAndDirectory()
    {
        _fireworks?.StopForLifecycle();
        _killShotCam.Reset();
        Engine.TimeScale = 1.0;
        _audio?.SetTimeScale(1.0f);
        _hud?.SetKillCamActive(false);

        _hamrHost?.ReleaseAdapter();

        _directoryReporter?.Dispose();
        _directoryReporter = null;
        _lastDirHumans = -1;
        _lastDirPhase = (MatchPhase)(-1);
        _lastDirMap = (ArenaMapKind)(-1);
        _lastDirSeed = 0;

        if (_session is RemoteArenaSession remote)
        {
            remote.DisconnectGracefully("Leave");
        }
        _session?.Dispose();
        _session = null;
        _boundViewState = null;
        _wasNetConnected = false;
    }

    private static TerrainField BuildMenuSionTerrain(SionMapData sionData) =>
        TerrainField.LoadGroundCatalog(
            sionData.Ground,
            sionData.Metadata.SizeMeters,
            sionData.Metadata.MinY,
            sionData.Metadata.MaxY,
            42UL);

    private void EnsureMenuSionBackdropTerrainAndAtmo()
    {
        _menuSionData ??= SionMapLoader.Load();
        _menuSionTerrain ??= BuildMenuSionTerrain(_menuSionData);

        _terrain.Visible = true;
        _worldCity.Visible = true;
        _fortressBreach.ClearVisuals(force: true);
        _streets.Visible = true;
        _props.Visible = true;
        _arena.Visible = false;
        _dropReticleMesh.Visible = false;
        _camera.Near = 0.55f;
        _camera.Far = 42000f;
        if (!_menuBackdropAtmoApplied)
        {
            if (!_atmosphere.HasAppliedMap || _atmosphere.CurrentMapKind != ArenaMapKind.Sion)
            {
                _atmosphere.ApplyMap(ArenaMapKind.Sion);
            }
            WeatherMode menuMode = ResolveStartupWeatherMode(out bool hasEnvWeather);
            TimeOfDayMode menuTod = ResolveStartupTimeOfDayMode(menuMode, out bool hasEnvTod);
            WeatherState targetMenuWeather = ResolveEffectiveWeather(menuMode, menuTod, ArenaMapKind.Sion, hasEnvWeather, hasEnvTod);
            if (!_atmosphere.MatchesVisualWeather(targetMenuWeather))
            {
                _atmosphere.SnapWeather(targetMenuWeather);
            }
            _atmosphere.RebuildSkyVisibility(ArenaMapKind.Sion, _menuSionTerrain, _menuSionData.CityCatalog, null, null);
            _menuBackdropAtmoApplied = true;
        }
        UpdateLobbyOrMenuOrbitCamera(ArenaMapKind.Sion, _menuSionTerrain);
        _terrain.UpdateTileLod(_camera.GlobalPosition);
        _terrain.Sync(_menuSionTerrain, _menuSionData);
        _rig.MarkBoundMapKind(ArenaMapKind.Sion);
        _worldCity.SetDemContext(_terrain.SionDemTex, _terrain.SionDemMinY, _terrain.SionDemScaleSpan, _terrain.SionDemGridRes, _terrain.MapSizeMeters);
    }

    private void EnsureMenuSionBackdropCityAndStreets()
    {
        if (_menuSionData is null)
        {
            return;
        }
        _worldCity.SyncBackdrop(_menuSionData, _camera.GlobalPosition);
        _sionOccluders.SyncBackdrop(_menuSionData, _camera.GlobalPosition);
        _streets.SyncBackdrop(_menuSionData, _terrain, _camera.GlobalPosition);
        _sionWater.SyncBackdrop(_menuSionData, _camera.GlobalPosition);
    }

    private void EnsureMenuSionBackdropFoliageAndCover()
    {
        if (_menuSionData is null)
        {
            return;
        }
        _foliage.SyncBackdrop(_menuSionData, _camera.GlobalPosition);
        _props.SyncBackdrop(_menuSionData, _camera.GlobalPosition);
        _rig.SyncClusterLod(_menuSionData, _elapsedSeconds, flushSync: false);
        _groundCover.Sync(_terrain, _menuSionData, _atmosphere, _camera.GlobalPosition, _elapsedSeconds);
    }

    private void EnsureMenuSionBackdrop()
    {
        EnsureMenuSionBackdropTerrainAndAtmo();
        EnsureMenuSionBackdropCityAndStreets();
        EnsureMenuSionBackdropFoliageAndCover();
    }

    private void UpdateLobbyOrMenuOrbitCamera(ArenaMapKind mapKind, TerrainField terrain)
    {
        if (_freeCamActive)
        {
            UpdateFreeCam((float)GetProcessDeltaTime(), terrain);
            return;
        }
        float orbitRadius = mapKind == ArenaMapKind.Sion ? 460f : 210f;
        float speed = mapKind == ArenaMapKind.Sion ? 0.055f : 0.08f;
        float angle = _elapsedSeconds * speed + 0.65f;
        float ox = MathF.Cos(angle) * orbitRadius;
        float oz = MathF.Sin(angle) * orbitRadius;
        float groundY = terrain.SampleHeight(ox, oz);
        float targetY = terrain.SampleHeight(0f, 0f) + (mapKind == ArenaMapKind.Sion ? 42f : 14f);
        float camY = mapKind == ArenaMapKind.Sion
            ? MathF.Max(groundY + 115f, targetY + 135f)
            : MathF.Max(groundY + 55f, 85f);

        _camera.Fov = 58f;
        _camera.GlobalPosition = new Vector3(ox, camY, oz);
        _camera.LookAt(new Vector3(0f, targetY, 0f), Vector3.Up);
    }

    internal void SetScreenMode(ClientScreenMode mode)
    {
        _screenMode = mode;
        if (mode != ClientScreenMode.InMatch)
        {
            _hudHiddenForCapture = false;
            _killShotCam.Cancel(KillShotCamCancelReason.MenuOrPause, _realElapsedSeconds);
            Engine.TimeScale = 1.0;
            _audio.SetTimeScale(1.0f);
            _hud.SetKillCamActive(false);
        }
        if (mode != ClientScreenMode.MainMenu)
        {
            _mainMenu.SetCustomizePanelOpen(false);
            _cosmeticPreview?.Deactivate();
        }
        if (mode != ClientScreenMode.InMatch)
        {
            _hud.SetScoreboardOpen(false);
        }
        switch (mode)
        {
            case ClientScreenMode.MainMenu:
                _hud.SetInputBlocked(true);
                _hud.SetMatchHudActive(false);
                _settingsOverlay.SetSettingsVisible(false);
                _serverBrowser.SetBrowserVisible(false);
                _lobbyScreen.SetLobbyVisible(false);
                _mainMenu.SetOverlayKind(MainMenu.OverlayKind.MainMenu);
                _arena.Visible = false;
                _dropReticleMesh.Visible = false;
                break;

            case ClientScreenMode.ServerBrowser:
                _hud.SetInputBlocked(true);
                _hud.SetMatchHudActive(false);
                _settingsOverlay.SetSettingsVisible(false);
                _mainMenu.SetOverlayKind(MainMenu.OverlayKind.Hidden);
                _lobbyScreen.SetLobbyVisible(false);
                _serverBrowser.Configure(_directoryUrl, _callsign, _lastEndpoint);
                _serverBrowser.SetBrowserVisible(true, autoRefresh: true);
                _arena.Visible = false;
                _dropReticleMesh.Visible = false;
                break;

            case ClientScreenMode.Lobby:
                _hud.SetInputBlocked(true);
                _hud.SetMatchHudActive(false);
                _settingsOverlay.SetSettingsVisible(false);
                _mainMenu.SetOverlayKind(MainMenu.OverlayKind.Hidden);
                _serverBrowser.SetBrowserVisible(false);
                _lobbyScreen.SetLobbyVisible(true);
                _arena.Visible = false;
                _dropReticleMesh.Visible = false;
                break;

            case ClientScreenMode.InMatch:
                _settingsOverlay.SetSettingsVisible(false);
                _mainMenu.SetOverlayKind(MainMenu.OverlayKind.Hidden);
                _serverBrowser.SetBrowserVisible(false);
                _lobbyScreen.SetLobbyVisible(false);
                _arena.Visible = true;
                _hud.SetMatchHudActive(!_hudHiddenForCapture);
                _hud.SetInputBlocked(false);
                break;

            case ClientScreenMode.PauseOverlay:
                _settingsOverlay.SetSettingsVisible(false);
                _serverBrowser.SetBrowserVisible(false);
                _lobbyScreen.SetLobbyVisible(false);
                _arena.Visible = true;
                _hud.SetMatchHudActive(true);
                _hud.SetInputBlocked(true);
                _mainMenu.SetPauseOverlayData(
                    BuildPauseContextLine(),
                    BuildPauseTelemetryLine(),
                    BuildPauseControlsSummary(),
                    BuildPauseRecentBroadcast(),
                    BuildPauseAttribution());
                _mainMenu.SyncPauseControlsMode(_gamepadState.UsingGamepadPrompts);
                _mainMenu.SetOverlayKind(MainMenu.OverlayKind.PauseOverlay);
                break;

            case ClientScreenMode.Settings:
                _mainMenu.SetOverlayKind(MainMenu.OverlayKind.Hidden);
                _serverBrowser.SetBrowserVisible(false);
                _lobbyScreen.SetLobbyVisible(false);
                bool showMatchBehind = _settingsReturnMode == ClientScreenMode.PauseOverlay;
                _arena.Visible = showMatchBehind;
                _hud.SetMatchHudActive(showMatchBehind);
                if (!showMatchBehind)
                {
                    _dropReticleMesh.Visible = false;
                }
                _settingsOverlay.SetGameValues(
                    _gameSettings.Callsign,
                    _gameSettings.RadarMode,
                    _gameSettings.ShowDropBrackets,
                    _gameSettings.KillShotCamEnabled,
                    _gameSettings.DefaultWeatherMode);
                _settingsOverlay.SetGraphicsValues(
                    _graphicsSettings.VfxResolution,
                    _graphicsSettings.VolumetricSamples,
                    _graphicsSettings.BorderlessFullscreen,
                    _graphicsSettings.VolumetricCloudsEnabled,
                    _graphicsSettings.TerrainQuality,
                    _graphicsSettings.GeometryDetail,
                    _graphicsSettings.PhysicsDebrisGarnish);
                _settingsOverlay.SetSettingsVisible(true);
                break;
        }
        SyncPausePresentationState();
        SyncMouseMode();
    }

    private void SyncPausePresentationState()
    {
        bool paused = IsSoloSimulationPaused;
        _hud?.SetSimulationPaused(paused);
        _audio?.SetWorldPaused(paused);
        _arena?.Volumetrics.SetSimulationPaused(paused);
        double particleSpeed = paused ? 0.0 : 1.0;
        if (_arena?.GpuSparks?.ParticlesNode is { } sparkParticles)
        {
            sparkParticles.SpeedScale = particleSpeed;
        }
        if (_precip?.ParticlesNode is { } precipParticles)
        {
            precipParticles.SpeedScale = particleSpeed;
        }
    }

    internal string BuildPauseContextLine()
    {
        string mapLabel = _mapKind == ArenaMapKind.Sion ? "SION 3KM" : "DESERT RING";
        if (_session is null) return mapLabel;
        var net = _session.ConnectionStatus;
        return net.Mode switch
        {
            NetworkMode.ListenHost => $"{mapLabel}  •  {net.StateLabel}  •  MATCH LIVE",
            NetworkMode.RemoteClient => $"{mapLabel}  •  {net.StateLabel}  •  MATCH LIVE",
            _ => $"SOLO  •  {mapLabel}  •  SEED {_seed}"
        };
    }

    internal string BuildPauseTelemetryLine()
    {
        if (_session is null)
        {
            return string.Empty;
        }
        var state = _session.ViewState;
        var player = _session.LocalContender;
        var net = _session.ConnectionStatus;
        string hullStr = player.IsInDropPod
            ? "ORBITAL DROP POD"
            : $"{player.Grid.Spec.Name.ToUpperInvariant()} ({player.Grid.Spec.Plane.ToString().ToUpperInvariant()})";
        float outside = state.Spectators.SignedOutsideDistance(player.X, player.Z);
        string ringStr = outside <= 0f ? $"RING +{-outside:F0}m" : $"OUTSIDE {outside:F0}m";
        int sensorPct = (int)MathF.Round(state.Weather.GetSensorRangeMultiplier() * 100f);
        var wave = _session.DropWaveState;
        string waveStr = wave.RespawnCutoffReached
            ? "FINAL RING"
            : (wave.NextWaveAtSec is float nw
                ? $"WAVE {wave.NextWaveIndex} ({MathF.Max(0f, nw - state.Time):F0}s)  •  RESP {player.RespawnsRemaining}"
                : $"WAVE {wave.CurrentWaveIndex}  •  RESP {player.RespawnsRemaining}");
        string netKey = _inputBindings.FormatShortLabel(InputActionId.NetworkOverlay);
        if (net.Mode != NetworkMode.Solo)
        {
            string mpStr = net.Connected
                ? $"PING {net.PingMs}ms  •  HUMANS {net.ConnectedHumans}/{net.MaxHumans}  •  [{netKey}] NET"
                : $"{net.StateLabel}  •  [{netKey}] NET";
            return $"{hullStr}  •  {ringStr}  •  SENSOR {sensorPct}%\n{waveStr}  •  {mpStr}";
        }
        return $"{hullStr}  •  {ringStr}  •  SENSOR {sensorPct}%\n{waveStr}  •  [{netKey}] NET";
    }

    internal string BuildPauseControlsSummary()
    {
        var b = _inputBindings;
        string f = b.FormatShortLabel(InputActionId.MoveForward);
        string l = b.FormatShortLabel(InputActionId.SteerLeft);
        string bk = b.FormatShortLabel(InputActionId.MoveBack);
        string r = b.FormatShortLabel(InputActionId.SteerRight);
        string move = (f == "W" && l == "A" && bk == "S" && r == "D") ? "WASD" : $"{f}/{l}/{bk}/{r}";
        string up = b.FormatShortLabel(InputActionId.VtolAscend);
        string dn = b.FormatShortLabel(InputActionId.VtolDescend);
        string fire = b.FormatShortLabel(InputActionId.FireGroup1);
        string interact = b.FormatShortLabel(InputActionId.Interact);
        string optic = b.FormatShortLabel(InputActionId.OpticalZoom);
        string garage = b.FormatShortLabel(InputActionId.ToggleGarage);
        string net = b.FormatShortLabel(InputActionId.NetworkOverlay);
        var zi = b.GetPrimary(InputActionId.CameraZoomIn);
        var zo = b.GetPrimary(InputActionId.CameraZoomOut);
        string zoom = (zi.Kind == InputDeviceKind.MouseWheel && zo.Kind == InputDeviceKind.MouseWheel)
            ? "Wheel"
            : $"{b.FormatShortLabel(InputActionId.CameraZoomIn)}/{b.FormatShortLabel(InputActionId.CameraZoomOut)}";

        return $"{move} Move  •  {up}/{dn} Alt/Scramble  •  {fire} Fire  •  {interact} Bolt  •  {optic} Optic\n" +
               $"{garage} Garage  •  {net} Net  •  {zoom} Zoom";
    }

    internal string BuildPauseRecentBroadcast()
    {
        if (_session is null)
        {
            return string.Empty;
        }
        var lines = _session.ViewState.Broadcast.Lines;
        if (lines.Count == 0)
        {
            return string.Empty;
        }
        int start = Math.Max(0, lines.Count - 2);
        if (lines.Count - start == 1)
        {
            var l = lines[start];
            return $"[{l.Timestamp:00.0}s] {l.Text}";
        }
        var l0 = lines[start];
        var l1 = lines[start + 1];
        return $"[{l0.Timestamp:00.0}s] {l0.Text}\n[{l1.Timestamp:00.0}s] {l1.Text}";
    }

    internal string BuildPauseAttribution() =>
        _mapKind == ArenaMapKind.Sion ? "Data: swisstopo" : string.Empty;

    internal void StartListenHostSession(
        string hostArg,
        string callsign,
        ArenaMapKind mapKind,
        string serverName,
        bool startInLobby,
        bool listOnPublicDirectory,
        bool fallbackToLocalOnFailure,
        byte? squadSize = null)
    {
        string nextCallsign = CommitCallsignForSessionLaunch(callsign, GameSettings.DefaultCallsign);
        string cleanServerName = string.IsNullOrWhiteSpace(serverName) ? "Rust to Dust" : serverName.Trim();
        byte activeSquadSize = (byte)Math.Clamp((int)(squadSize ?? _squadSize), 1, 4);
        _squadSize = activeSquadSize;
        ClearRetainedReconnect();
        Failure = null;
        _hud.SetNetworkError(null);
        _mainMenu.SetHostError(null);

        try
        {
            IPAddress defaultBind = listOnPublicDirectory || !fallbackToLocalOnFailure ? IPAddress.Any : IPAddress.Loopback;
            ParseBindAndPort(hostArg, defaultBind, DefaultNetPort, out IPAddress bindIp, out int port);
            string? hostRpkSeedPath = IsAutomatedRun ? null : ResolveHostRpkSeedPath();
            var hostSession = BuildListenHostSession(
                bindIp, port, _seed, mapKind, startInLobby, cleanServerName, activeSquadSize,
                _gameSettings.Cosmetics, hostRpkSeedPath, nextCallsign);
            FinalizeListenHostSession(
                hostSession, bindIp, mapKind, cleanServerName, startInLobby, listOnPublicDirectory, nextCallsign);
        }
        catch (Exception ex)
        {
            HandleListenHostFailure(ex, fallbackToLocalOnFailure);
        }
    }

    private static ListenHostArenaSession BuildListenHostSession(
        IPAddress bindIp,
        int port,
        int seed,
        ArenaMapKind mapKind,
        bool startInLobby,
        string cleanServerName,
        byte activeSquadSize,
        CosmeticLoadout cosmetics,
        string? hostRpkSeedPath,
        string nextCallsign)
    {
        byte[]? hostRpkSeed = !string.IsNullOrWhiteSpace(hostRpkSeedPath)
            ? ServerRpkKeyStore.LoadOrCreateSeed(hostRpkSeedPath)
            : null;
        var hostSession = new ListenHostArenaSession(
            bindIp,
            port,
            seed,
            mapKind,
            startInLobby: startInLobby,
            serverName: cleanServerName,
            minHumansToStart: 1,
            squadSize: activeSquadSize,
            hostCosmetics: cosmetics,
            rpkSeed: hostRpkSeed);
        hostSession.DeferHostLoadedAck = true;
        hostSession.Host.Session.SetHumanSlot(0, true, nextCallsign);
        return hostSession;
    }

    private void FinalizeListenHostSession(
        ListenHostArenaSession hostSession,
        IPAddress bindIp,
        ArenaMapKind mapKind,
        string cleanServerName,
        bool startInLobby,
        bool listOnPublicDirectory,
        string nextCallsign)
    {
        if (_liveWeatherProvider is not null)
        {
            hostSession.Host.AttachLiveWeatherProvider(_liveWeatherProvider, takeOwnership: false);
        }
        WeatherMode hostWeatherMode = ResolveStartupWeatherMode(out bool hasEnvWeather);
        TimeOfDayMode hostTodMode = ResolveStartupTimeOfDayMode(hostWeatherMode, out bool hasEnvTod);
        hostSession.Host.SetEnvironment(
            hostWeatherMode,
            hostTodMode,
            ResolveEffectiveWeather(hostWeatherMode, hostTodMode, mapKind, hasEnvWeather, hasEnvTod));

        DisposeSessionAndDirectory();
        _session = hostSession;
        _mapKind = mapKind;
        _serverName = cleanServerName;
        _lastEndpoint = $"{(bindIp.Equals(IPAddress.Any) ? IPAddress.Loopback : bindIp)}:{hostSession.Host.BoundPort}";
        GD.Print($"ListenHost QUIC listening on {_lastEndpoint}@{hostSession.Host.LocalPeerId.ToHex()} (pingPort={hostSession.Host.PingPort}/udp)");
        SyncCallsignState(nextCallsign);

        if (listOnPublicDirectory)
        {
            string normDir = DirectoryBrowserClient.NormalizeBaseUrl(_directoryUrl);
            if (!string.IsNullOrEmpty(normDir))
            {
                UpdateCachedDirectorySnapshot(hostSession);
                _directoryReporter = new DirectoryReporter(normDir, ReadCachedDirectorySnapshot);
            }
        }

        SetScreenMode(startInLobby ? ClientScreenMode.Lobby : ClientScreenMode.InMatch);
        BindSessionPresentation(resetCamera: true);
    }

    private void HandleListenHostFailure(Exception ex, bool fallbackToLocalOnFailure)
    {
        Failure = ex.Message;
        if (fallbackToLocalOnFailure && _session is null)
        {
            _session = new LocalArenaSession(_seed, _mapKind, _callsign, squadSize: _squadSize, localCosmetics: _gameSettings.Cosmetics);
            SetScreenMode(ClientScreenMode.InMatch);
            BindSessionPresentation(resetCamera: false);
        }
        _hud.SetNetworkError(ex.Message);
        _mainMenu.SetHostError(ex.Message);
        GD.PushError("ListenHostArenaSession startup failed: " + ex);
    }

    private void StartRemoteSession(string endpointText, string callsign, bool fromBrowser, Guid reconnectToken = default)
    {
        string nextCallsign = CommitCallsignForSessionLaunch(callsign, GameSettings.DefaultCallsign);
        if (reconnectToken == Guid.Empty)
        {
            ClearRetainedReconnect();
        }
        Failure = null;
        _hud.SetRpkMismatch(null, null);
        _hud.SetNetworkError(null);
        _serverBrowser.SetRpkMismatch(null, null);
        _serverBrowser.SetError(null);

        try
        {
            ParsedEndpointPin pin = EndpointPinParser.Parse(endpointText, DefaultNetPort);
            IPEndPoint ep = ResolveHostAndPort(pin.Host, pin.Port);
            KnownHostsStore? tofuStore = pin.PinnedPeerId.HasValue ? null : _knownHostsStore;
            string? tofuHostKey = pin.PinnedPeerId.HasValue ? null : pin.CanonicalHostKey;

            var remote = new RemoteArenaSession(
                ep,
                expectedServerPeerId: pin.PinnedPeerId,
                callsign: nextCallsign,
                reconnectToken: reconnectToken,
                requestedCosmetics: _gameSettings.Cosmetics,
                authCredentials: _cosmeticEntitlementStore.LoadCredentials(createIfMissing: !IsAutomatedRun),
                knownHostsStore: tofuStore,
                knownHostKey: tofuHostKey);
            remote.DeferMapLoadedAck = true;
            remote.PumpNetwork();

            DisposeSessionAndDirectory();
            _session = remote;
            _lastEndpoint = endpointText.Trim();
            _pendingRemoteEndpoint = _lastEndpoint;
            _pendingRemoteCallsign = nextCallsign;
            _pendingRemoteFromBrowser = fromBrowser;
            _reportedRpkMismatchForSession = false;
            SyncCallsignState(nextCallsign);
            SetScreenMode(fromBrowser ? ClientScreenMode.Lobby : ClientScreenMode.InMatch);
            if (!fromBrowser)
            {
                EnsureMenuSionBackdrop();
                if (!_showcaseConfigured)
                {
                    _hud.Sync(_session);
                }
            }
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            if (!fromBrowser && _session is null && _screenMode == ClientScreenMode.InMatch)
            {
                _session = new LocalArenaSession(_seed, _mapKind, _callsign, squadSize: _squadSize, localCosmetics: _gameSettings.Cosmetics);
                SetScreenMode(ClientScreenMode.InMatch);
                BindSessionPresentation(resetCamera: false);
            }
            _hud.SetNetworkError(ex.Message);
            _serverBrowser.SetError(ex.Message);
            GD.PushError("RemoteArenaSession startup failed: " + ex);
        }
    }

    private void OnReplaceSavedKeyRequested(string hostKey)
    {
        _knownHostsStore.ForgetPeer(hostKey);
        string endpointToRetry = string.IsNullOrWhiteSpace(_pendingRemoteEndpoint) ? hostKey : _pendingRemoteEndpoint;
        StartRemoteSession(endpointToRetry, _pendingRemoteCallsign, _pendingRemoteFromBrowser);
    }

    private DirectoryHeartbeatSnapshot ReadCachedDirectorySnapshot()
    {
        lock (_dirSnapGate)
        {
            return _cachedDirectorySnapshot;
        }
    }

    private void UpdateCachedDirectorySnapshot(ListenHostArenaSession hostSession)
    {
        var state = hostSession.ViewState;
        int humans = hostSession.Host.ConnectedHumanCount;
        string phaseStr = state.Phase switch
        {
            MatchPhase.Lobby => "Lobby",
            MatchPhase.Completed => "Completed",
            _ => "Active"
        };
        string mapStr = state.MapKind == ArenaMapKind.Sion ? "sion" : "desert";
        int wave = hostSession.DropWaveState.CurrentWaveIndex;

        bool changed = humans != _lastDirHumans
            || state.Phase != _lastDirPhase
            || state.MapKind != _lastDirMap
            || state.Seed != _lastDirSeed;

        lock (_dirSnapGate)
        {
            _cachedDirectorySnapshot = new DirectoryHeartbeatSnapshot(
                Name: _serverName,
                PublicHost: _publicHostOverride,
                UdpPort: hostSession.Host.BoundPort,
                Map: mapStr,
                Seed: state.Seed,
                Humans: humans,
                MaxHumans: MatchState.ContenderCount,
                Phase: phaseStr,
                Wave: wave,
                ProtocolVersion: ServerMatchHost.ProtocolVersion,
                HasPassword: false,
                ServerPeerId: hostSession.Host.LocalPeerId.ToHex(),
                PingPort: hostSession.Host.PingPort);
        }

        if (changed)
        {
            _lastDirHumans = humans;
            _lastDirPhase = state.Phase;
            _lastDirMap = state.MapKind;
            _lastDirSeed = state.Seed;
            _directoryReporter?.NotifyChanged();
        }
    }

    internal int ResolveSeedForSessionLaunch() =>
        _pinnedSeed ?? (IsAutomatedRun ? 42 : MatchRules.RollFreshRandomSeed());

    internal int ResolveSeedForRematch() =>
        _pinnedSeed ?? MatchRules.RollFreshRandomSeed();

    private void OnMainMenuSoloMenu(string callsign)
    {
        if (_transitionStage != TransitionStage.None)
        {
            return;
        }
        _mainMenu.SetCustomizePanelOpen(false);
        _mainMenu.SetHostPanelOpen(false);
        string nextCallsign = CommitCallsignForSessionLaunch(callsign, GameSettings.DefaultCallsign);
        SyncCallsignState(nextCallsign);
        _seed = ResolveSeedForSessionLaunch();
        if (IsAutomatedRun || _splashScreen is null)
        {
            StartSoloLobby(_seed, _mapKind, _squadSize);
            return;
        }
        StartLocalArenaSessionAsync(
            _seed,
            _mapKind,
            _squadSize,
            startInLobby: true,
            heading: "SOLO LOBBY",
            label: $"Menu->SoloLobby({_mapKind})");
    }

    private void StartLocalArenaSessionAsync(
        int seed,
        ArenaMapKind mapKind,
        byte squadSize,
        bool startInLobby,
        string heading,
        string label)
    {
        byte clampedSquad = (byte)Math.Clamp((int)squadSize, 1, 4);
        _seed = seed;
        _mapKind = mapKind;
        _squadSize = clampedSquad;
        string activeCallsign = _callsign;
        CosmeticLoadout cosmetics = _gameSettings.Cosmetics;
        WeatherMode initWeather = ResolveStartupWeatherMode(out bool hasEnvWeather);
        TimeOfDayMode initTod = ResolveStartupTimeOfDayMode(initWeather, out bool hasEnvTod);
        (WeatherMode normWeather, TimeOfDayMode normTod) = WeatherPresets.NormalizeEnvironment(initWeather, initTod);
        WeatherState effectiveWeather = ResolveEffectiveWeather(normWeather, normTod, mapKind, hasEnvWeather, hasEnvTod);

        DisposeSessionAndDirectory();
        ClearRetainedReconnect();
        Failure = null;
        _hud.SetNetworkError(null);

        Task<LocalArenaSession>? buildTask = null;
        BeginNonBlockingTransition(
            heading: heading,
            detail: mapKind == ArenaMapKind.Sion ? "INITIALIZING SION ARENA..." : "GENERATING DESERT ARENA...",
            label: label,
            backgroundLauncher: () =>
            {
                buildTask = Task.Run(() => new LocalArenaSession(
                    seed,
                    mapKind,
                    activeCallsign,
                    skipInitialDrop: false,
                    squadSize: clampedSquad,
                    localCosmetics: cosmetics,
                    startInLobby: startInLobby,
                    weatherMode: normWeather,
                    timeOfDayMode: normTod));
                return buildTask;
            },
            onComplete: _ =>
            {
                var localSession = buildTask!.GetAwaiter().GetResult();
                if (_liveWeatherProvider?.LatestWeather is { } latestLive)
                {
                    localSession.SeedLiveWeatherObservation(latestLive);
                }
                localSession.ApplyAuthoritativeWeather(effectiveWeather);
                _session = localSession;
                SetScreenMode(startInLobby ? ClientScreenMode.Lobby : ClientScreenMode.InMatch);
                BindSessionPresentation(resetCamera: true);
            });
    }

    internal void StartSoloLobby(int seed, ArenaMapKind mapKind, byte squadSize)
    {
        _seed = seed;
        _mapKind = mapKind;
        _squadSize = (byte)Math.Clamp((int)squadSize, 1, 4);
        DisposeSessionAndDirectory();
        ClearRetainedReconnect();
        Failure = null;
        _hud.SetNetworkError(null);

        try
        {
            WeatherMode initWeather = ResolveStartupWeatherMode(out bool hasEnvWeather);
            TimeOfDayMode initTod = ResolveStartupTimeOfDayMode(initWeather, out bool hasEnvTod);
            (WeatherMode normWeather, TimeOfDayMode normTod) = WeatherPresets.NormalizeEnvironment(initWeather, initTod);

            var localSession = new LocalArenaSession(
                seed,
                mapKind,
                _callsign,
                skipInitialDrop: false,
                squadSize: _squadSize,
                localCosmetics: _gameSettings.Cosmetics,
                startInLobby: true,
                weatherMode: normWeather,
                timeOfDayMode: normTod);
            if (_liveWeatherProvider?.LatestWeather is { } latestLive)
            {
                localSession.SeedLiveWeatherObservation(latestLive);
            }
            localSession.ApplyAuthoritativeWeather(ResolveEffectiveWeather(normWeather, normTod, mapKind, hasEnvWeather, hasEnvTod));
            _session = localSession;
            SetScreenMode(ClientScreenMode.Lobby);
            BindSessionPresentation(resetCamera: true);
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            GD.PushError("Solo lobby startup failed: " + ex);
        }
    }

    private void OnMainMenuServerBrowser(string callsign)
    {
        string nextCallsign = CommitCallsignForSessionLaunch(callsign, GameSettings.DefaultCallsign);
        SyncCallsignState(nextCallsign);
        SetScreenMode(ClientScreenMode.ServerBrowser);
    }

    private void OnMainMenuHostLobby(int port, string serverName, ArenaMapKind mapKind, bool listOnPublicDirectory, string callsign, byte squadSize)
    {
        if (_transitionStage != TransitionStage.None)
        {
            return;
        }
        string? envBind = System.Environment.GetEnvironmentVariable("RTD_BIND");
        string hostArg = !string.IsNullOrWhiteSpace(envBind) ? $"{envBind.Trim()}:{port}" : port.ToString(CultureInfo.InvariantCulture);
        _squadSize = (byte)Math.Clamp((int)squadSize, 1, 4);
        _seed = ResolveSeedForSessionLaunch();
        if (IsAutomatedRun || _splashScreen is null)
        {
            StartListenHostSession(
                hostArg,
                callsign,
                mapKind,
                serverName,
                startInLobby: true,
                listOnPublicDirectory: listOnPublicDirectory,
                fallbackToLocalOnFailure: false,
                squadSize: _squadSize);
            return;
        }

        StartListenHostSessionAsync(
            hostArg,
            callsign,
            mapKind,
            serverName,
            startInLobby: true,
            listOnPublicDirectory: listOnPublicDirectory,
            fallbackToLocalOnFailure: false,
            squadSize: _squadSize);
    }

    private void StartListenHostSessionAsync(
        string hostArg,
        string callsign,
        ArenaMapKind mapKind,
        string serverName,
        bool startInLobby,
        bool listOnPublicDirectory,
        bool fallbackToLocalOnFailure,
        byte? squadSize = null)
    {
        string nextCallsign = CommitCallsignForSessionLaunch(callsign, GameSettings.DefaultCallsign);
        string cleanServerName = string.IsNullOrWhiteSpace(serverName) ? "Rust to Dust" : serverName.Trim();
        byte activeSquadSize = (byte)Math.Clamp((int)(squadSize ?? _squadSize), 1, 4);
        _squadSize = activeSquadSize;
        int seed = _seed;
        ClearRetainedReconnect();
        Failure = null;
        _hud.SetNetworkError(null);
        _mainMenu.SetHostError(null);

        IPAddress defaultBind = listOnPublicDirectory || !fallbackToLocalOnFailure ? IPAddress.Any : IPAddress.Loopback;
        ParseBindAndPort(hostArg, defaultBind, DefaultNetPort, out IPAddress bindIp, out int port);
        string? hostRpkSeedPath = IsAutomatedRun ? null : ResolveHostRpkSeedPath();
        CosmeticLoadout cosmetics = _gameSettings.Cosmetics;

        Task<ListenHostArenaSession>? buildTask = null;
        BeginNonBlockingTransition(
            heading: startInLobby ? "HOSTING LOBBY" : "HOSTING ARENA",
            detail: mapKind == ArenaMapKind.Sion ? "STARTING SION HOST..." : "STARTING DESERT HOST...",
            label: $"HostSession({mapKind},lobby={startInLobby})",
            backgroundLauncher: () =>
            {
                buildTask = Task.Run(() => BuildListenHostSession(
                    bindIp, port, seed, mapKind, startInLobby, cleanServerName, activeSquadSize,
                    cosmetics, hostRpkSeedPath, nextCallsign));
                return buildTask;
            },
            onComplete: _ =>
            {
                var hostSession = buildTask!.GetAwaiter().GetResult();
                FinalizeListenHostSession(
                    hostSession, bindIp, mapKind, cleanServerName, startInLobby, listOnPublicDirectory, nextCallsign);
            },
            onError: ex => HandleListenHostFailure(ex, fallbackToLocalOnFailure));
    }

    private void OnLobbyLaunchRequested()
    {
        if (_transitionStage != TransitionStage.None || _session is null)
        {
            return;
        }
        if (!IsAutomatedRun && _splashScreen is not null)
        {
            if (_session is LocalArenaSession local && !local.ViewState.HasNavigation)
            {
                BeginNonBlockingTransition(
                    heading: "LAUNCHING DROP",
                    detail: "BUILDING SECTOR NAVIGATION...",
                    label: $"LobbyLaunch({local.ViewState.MapKind},Nav)",
                    backgroundLauncher: () => Task.Run(() => local.ViewState.EnsureNavigationBuilt()),
                    onComplete: _ =>
                    {
                        if (ReferenceEquals(_session, local))
                        {
                            local.RequestLobbyStart();
                            if (local.ViewState.Phase != MatchPhase.Lobby)
                            {
                                SetScreenMode(ClientScreenMode.InMatch);
                                BindSessionPresentation(resetCamera: true);
                            }
                        }
                    });
                return;
            }
            if (_session is ListenHostArenaSession host && !host.ViewState.HasNavigation)
            {
                BeginNonBlockingTransition(
                    heading: "LAUNCHING DROP",
                    detail: "BUILDING SECTOR NAVIGATION...",
                    label: $"HostLobbyLaunch({host.ViewState.MapKind},Nav)",
                    backgroundLauncher: () => Task.Run(() => host.ViewState.EnsureNavigationBuilt()),
                    onComplete: _ =>
                    {
                        if (ReferenceEquals(_session, host))
                        {
                            host.RequestLobbyStart();
                        }
                    });
                return;
            }
        }
        _session.RequestLobbyStart();
    }

    private void OnLobbyConfigRequested(int seed, ArenaMapKind mapKind, byte squadSize)
    {
        if (_transitionStage != TransitionStage.None || _session is null)
        {
            return;
        }
        if (!IsAutomatedRun &&
            _splashScreen is not null &&
            (_session is LocalArenaSession || _session is ListenHostArenaSession) &&
            (mapKind != _mapKind || seed != _seed || squadSize != _squadSize))
        {
            var activeSession = _session;
            bool switchingMap = mapKind != _mapKind;
            string detail = switchingMap
                ? (mapKind == ArenaMapKind.Desert ? "SWITCHING TO DESERT ARENA..." : "SWITCHING TO SION SECTOR...")
                : "RECONFIGURING ARENA SECTOR...";
            bool ok = false;
            BeginNonBlockingTransition(
                heading: switchingMap ? "LOADING SECTOR" : "UPDATING LOBBY",
                detail: detail,
                label: $"LobbyConfig({_mapKind}->{mapKind})",
                backgroundLauncher: () => Task.Run(() => { ok = activeSession.RequestLobbyConfig(seed, mapKind, squadSize); }),
                onComplete: _ =>
                {
                    if (ok && ReferenceEquals(_session, activeSession))
                    {
                        BindSessionPresentation(resetCamera: true);
                    }
                });
            return;
        }
        _session.RequestLobbyConfig(seed, mapKind, squadSize);
    }

    private void OnBrowserJoinRequested(string endpointText, string callsign)
    {
        StartRemoteSession(endpointText, callsign, fromBrowser: true);
    }

    private void OnHudReconnectRequested()
    {
        if (!string.IsNullOrWhiteSpace(_lastRemoteEndpoint) && _lastReconnectToken != Guid.Empty)
        {
            StartRemoteSession(_lastRemoteEndpoint, _lastRemoteCallsign, fromBrowser: false, reconnectToken: _lastReconnectToken);
        }
    }

    private void OnBrowserReconnectRequested(string endpointText, string callsign, Guid reconnectToken)
    {
        if (!string.IsNullOrWhiteSpace(endpointText) && reconnectToken != Guid.Empty)
        {
            StartRemoteSession(endpointText, callsign, fromBrowser: true, reconnectToken: reconnectToken);
        }
    }

    private void OnSoloRequested()
    {
        if (_transitionStage != TransitionStage.None)
        {
            return;
        }
        _seed = ResolveSeedForSessionLaunch();
        if (IsAutomatedRun || _splashScreen is null)
        {
            Reset(_seed, _mapKind);
            return;
        }
        StartLocalArenaSessionAsync(
            _seed,
            _mapKind,
            _squadSize,
            startInLobby: false,
            heading: "SOLO ARENA",
            label: $"SoloReset({_mapKind})");
    }

    private void OnHostRequested(int port, string callsign)
    {
        if (_transitionStage != TransitionStage.None)
        {
            return;
        }
        string? envBind = System.Environment.GetEnvironmentVariable("RTD_BIND");
        string hostArg = !string.IsNullOrWhiteSpace(envBind) ? $"{envBind.Trim()}:{port}" : port.ToString(CultureInfo.InvariantCulture);
        _seed = ResolveSeedForSessionLaunch();
        if (IsAutomatedRun || _splashScreen is null)
        {
            StartListenHostSession(
                hostArg,
                callsign,
                _mapKind,
                _serverName,
                startInLobby: false,
                listOnPublicDirectory: false,
                fallbackToLocalOnFailure: true);
            return;
        }
        StartListenHostSessionAsync(
            hostArg,
            callsign,
            _mapKind,
            _serverName,
            startInLobby: false,
            listOnPublicDirectory: false,
            fallbackToLocalOnFailure: true);
    }

    private void OnJoinRequested(string endpointText, string callsign)
    {
        StartRemoteSession(endpointText, callsign, fromBrowser: false);
    }

    private void SyncLocalDropOrMatchResetTransition(ContenderState local, bool forceFullReset)
    {
        bool enteringDeploying = local.Lifecycle == ContenderLifecycle.Deploying &&
                                 _prevLocalLifecycle != ContenderLifecycle.Deploying;
        if (!forceFullReset && !enteringDeploying)
        {
            _prevLocalLifecycle = local.Lifecycle;
            return;
        }

        _cameraYaw = local.Yaw;
        _prevLocalLifecycle = local.Lifecycle;
        if (local.IsInDropPod)
        {
            _cameraPitch = Mathf.DegToRad(34f);
            _camRigState.Reset(_cameraPitch, initialPodBlend: 1.0f);
        }
        else
        {
            _cameraPitch = _mapKind == ArenaMapKind.Sion ? Mathf.DegToRad(5f) : Mathf.DegToRad(12f);
            _camRigState.Reset(_cameraPitch, initialPodBlend: 0f);
        }
        _cameraZoom = 1.0f;
        _opticalZoom.Reset();
        _hasBaseCamPose = false;
        _hasLastNormalAim = false;
        _camJuice.Reset();
        _killShotCam.Reset();
        Engine.TimeScale = 1.0;
        _audio?.SetTimeScale(1.0f);
        _hud?.SetKillCamActive(false);
    }

    private void BindSessionPresentation(bool resetCamera)
    {
        if (_session is null) return;
        var state = _session.ViewState;
        _boundViewState = state;
        _mapKind = state.MapKind;
        _seed = state.Seed;
        _wasNetConnected = _session.ConnectionStatus.Connected;

        if (resetCamera || state.MapKind != ArenaMapKind.Sion)
        {
            _fireworks?.StopForLifecycle();
        }
        if (resetCamera)
        {
            SyncLocalDropOrMatchResetTransition(_session.LocalContender, forceFullReset: true);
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
        SyncPausePresentationState();

        bool inLobby = _screenMode == ClientScreenMode.Lobby || state.Phase == MatchPhase.Lobby;

        if (!inLobby)
        {
            if (_showcaseConfigured)
            {
                _camera.GlobalPosition = _showcaseCamPos;
                _camera.LookAt(_showcaseLookPt, Vector3.Up);
            }
            else
            {
                UpdateCamera(1f, 1f);
            }
        }
        else
        {
            UpdateLobbyOrMenuOrbitCamera(_mapKind, state.Terrain);
        }

        _rig.BindSession(_session, _elapsedSeconds, inLobby, flushTilesSync: _showcaseConfigured);
        _arena.SetCleanCaptureMode(_cleanCaptureMode);
        if (_cleanCaptureMode)
        {
            ApplyCleanCaptureCuratedOverrides();
        }

        if (!inLobby)
        {
            var localStart = _session.LocalContender;
            Vector3 startVec = new(localStart.X, localStart.Y, localStart.Z);
            Vector3 startFwd = new(MathF.Sin(localStart.Yaw), 0f, MathF.Cos(localStart.Yaw));
            _arena.Particles.PrewarmFlashLights(startVec, startFwd);
            _arena.GpuSparks.Prewarm(startVec);
            _arena.PomDecals.PrewarmShader(startVec);
            if (_mapKind == ArenaMapKind.Sion && state.SionMap is not null)
            {
                _fortressBreach.PrewarmShaders(startVec, startFwd);
                _worldCity.PrewarmDamageShader(startVec, startFwd);
            }
            _hud.PrewarmVignette();
            _arena.PrewarmVfxShaders(startVec, startFwd);
            _hud.Sync(_session);
        }
        else
        {
            _lobbyScreen.Sync(_session);
        }
        if (!inLobby && (_session is RemoteArenaSession || _session is ListenHostArenaSession))
        {
            _session.NotifyClientMapLoaded();
        }
        SyncMouseMode();
    }

    private bool IsAutomatedRun =>
        DisplayServer.GetName() == "headless"
        || InitialMapKindOverride.HasValue
        || InitialSkipDropOverride
        || InitialSkipMenuOverride
        || _perfTargetFrames > 0
        || _menuPreviewTargetFrames > 0
        || string.Equals(GetCliArg("--audio-driver"), "Dummy", StringComparison.OrdinalIgnoreCase)
        || GetCliArg("--script", allowBareFlag: true) is not null
        || !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("RTD_NO_CAPTURE"))
        || !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("RTD_PERF_FRAMES"))
        || !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("RTD_AUTO_EXIT_FRAMES"))
        || !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("RTD_MENU_EXIT_FRAMES"))
        || !string.IsNullOrEmpty(_showcaseShot)
        || HasTourRun
        || !string.IsNullOrEmpty(GetCliArg("--showcase"))
        || !string.IsNullOrEmpty(GetCliArg("--ref-pose"))
        || !string.IsNullOrEmpty(GetCliArg("--map-tour"))
        || GetCliArg("--geotag-pose", allowBareFlag: true) is not null
        || _hamrSession is not null
        || !string.IsNullOrEmpty(GetCliArg("--hamr"))
        || !string.IsNullOrEmpty(GetCliArg("--agent-playtest"))
        || !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("RTD_SHOWCASE_SHOT"))
        || !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("RTD_REF_POSE"));

    internal static bool IsCleanFeedRequested()
    {
        var args = CollectCliArgs();
        string? envVal = System.Environment.GetEnvironmentVariable("RTD_CLEAN_FEED");
        return CleanFeedMirrorMath.TryParseCli(args, envVal, out CleanFeedConfig cfg) && cfg.Enabled;
    }

    private static List<string> CollectCliArgs()
    {
        var combined = new List<string>();
        combined.AddRange(OS.GetCmdlineUserArgs());
        combined.AddRange(OS.GetCmdlineArgs());
        string[] procArgs = System.Environment.GetCommandLineArgs();
        for (int i = 1; i < procArgs.Length; i++)
        {
            combined.Add(procArgs[i]);
        }
        return combined;
    }

    private bool TryInitializeCleanFeed()
    {
        var args = CollectCliArgs();
        string? envVal = System.Environment.GetEnvironmentVariable("RTD_CLEAN_FEED");
        if (!CleanFeedMirrorMath.TryParseCli(args, envVal, out CleanFeedConfig cfg))
        {
            GD.PrintErr("[CleanFeed] Invalid --clean-feed / RTD_CLEAN_FEED dimensions (expected WxH in 320x240..7680x4320).");
            return false;
        }
        if (!cfg.Enabled)
        {
            return true;
        }

        _cleanFeed = new CleanFeedMirror { Name = "CleanFeedMirror" };
        _cleanFeed.Attach(GetWindow(), cfg);
        AddChild(_cleanFeed);
        return true;
    }

    internal static bool HasCmdlineFlag(string flag)
    {
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (string arg in OS.GetCmdlineArgs())
        {
            if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public override void _Notification(int what)
    {
        if (_rendererDaemonMode)
        {
            return;
        }
        if (what == NotificationApplicationFocusOut || what == NotificationWMWindowFocusOut)
        {
            _hud?.CancelDrag(clearFireSuppression: true);
            Input.MouseMode = Input.MouseModeEnum.Visible;
        }
        else if (what == NotificationApplicationFocusIn || what == NotificationWMWindowFocusIn)
        {
            if (IsInsideTree())
            {
                SyncMouseMode();
            }
        }
    }

    internal void OpenSettingsFromCurrentScreen()
    {
        if (_screenMode == ClientScreenMode.PauseOverlay || _screenMode == ClientScreenMode.MainMenu)
        {
            _settingsReturnMode = _screenMode;
        }
        SetScreenMode(ClientScreenMode.Settings);
    }

    internal void CloseSettings()
    {
        if (_screenMode == ClientScreenMode.Settings)
        {
            SetScreenMode(_settingsReturnMode);
        }
    }

    private void OnInteractiveCallsignChanged(string callsign)
    {
        string sanitized = GameSettings.SanitizeCallsign(callsign);
        _hasCallsignOverride = false;
        _gameSettings.SetCallsign(sanitized, persist: !IsAutomatedRun);
        SyncCallsignState(sanitized);
    }

    private void OnInteractiveCosmeticsChanged(CosmeticLoadout loadout)
    {
        _gameSettings.SetCosmetics(loadout, persist: !IsAutomatedRun);
    }

    private void OpenClaimVerificationUrl()
    {
        if (IsAutomatedRun || _cosmeticEntitlementService is null)
        {
            return;
        }

        string? url = _cosmeticEntitlementService.GetSnapshot().ActiveClaim?.VerificationUrl;
        if (BifrostCosmeticsClient.IsSameOriginHttpUrl(url, _bifrostUrl))
        {
            OS.ShellOpen(url!);
        }
    }

    private void CopyClaimCodeToClipboard()
    {
        if (IsAutomatedRun || _cosmeticEntitlementService is null)
        {
            return;
        }

        string? code = _cosmeticEntitlementService.GetSnapshot().ActiveClaim?.UserCode;
        if (!string.IsNullOrWhiteSpace(code))
        {
            DisplayServer.ClipboardSet(code);
        }
    }

    private void PollCosmeticEntitlementState()
    {
        if (_cosmeticEntitlementService is null || _mainMenu is null)
        {
            return;
        }

        int ver = _cosmeticEntitlementService.Version;
        if (ver != _lastCosmeticUiVersion)
        {
            _lastCosmeticUiVersion = ver;
            _mainMenu.SetEntitlementSnapshot(_cosmeticEntitlementService.GetSnapshot());
        }
    }

    private string CommitCallsignForSessionLaunch(string callsign, string fallback)
    {
        string sanitized = string.IsNullOrWhiteSpace(callsign)
            ? fallback
            : GameSettings.SanitizeCallsign(callsign);
        if (!_hasCallsignOverride || !string.Equals(sanitized, _callsign, StringComparison.Ordinal))
        {
            _hasCallsignOverride = false;
            _gameSettings.SetCallsign(sanitized, persist: !IsAutomatedRun);
        }
        return sanitized;
    }

    private void SyncCallsignState(string callsign)
    {
        _callsign = GameSettings.SanitizeCallsign(callsign);
        _hud?.SetNetworkDefaults(_lastEndpoint, _callsign);
        _mainMenu?.SetCallsign(_callsign);
        _serverBrowser?.SetCallsign(_callsign);
        if (_session is LocalArenaSession localSession)
        {
            localSession.Inner.SetHumanSlot(localSession.LocalContenderId, true, _callsign);
        }
        else if (_session is ListenHostArenaSession hostSession)
        {
            hostSession.Host.Session.SetHumanSlot(hostSession.LocalContenderId, true, _callsign);
        }
    }

    private void OnGameSettingsChanged(GameSettings settings)
    {
        if (!string.Equals(settings.Callsign, _lastSyncedGameCallsign, StringComparison.Ordinal))
        {
            _lastSyncedGameCallsign = settings.Callsign;
            _hasCallsignOverride = false;
            SyncCallsignState(settings.Callsign);
        }

        _mainMenu?.SetCosmetics(settings.Cosmetics);
        if (_session is LocalArenaSession localForCosmetics)
        {
            localForCosmetics.SetLocalCosmetics(settings.Cosmetics);
        }
        else if (_session is ListenHostArenaSession hostForCosmetics)
        {
            hostForCosmetics.Host.SetHostCosmetics(settings.Cosmetics);
        }
        if (_cosmeticPreview is not null &&
            _mainMenu is not null &&
            _screenMode == ClientScreenMode.MainMenu &&
            _mainMenu.IsCustomizePanelOpen)
        {
            _cosmeticPreview.SetPreviewState(_mainMenu.PreviewChassisId, settings.Cosmetics);
        }

        _settingsOverlay?.SetGameValues(
            settings.Callsign,
            settings.RadarMode,
            settings.ShowDropBrackets,
            settings.KillShotCamEnabled,
            settings.DefaultWeatherMode);

        if (!IsAutomatedRun)
        {
            WeatherState nextW = ResolveEffectiveWeather(settings.DefaultWeatherMode, settings.DefaultTimeOfDayMode, _mapKind);
            if (_session is LocalArenaSession local)
            {
                if (local.ViewState.Phase == MatchPhase.Lobby)
                {
                    local.RequestSetEnvironment(settings.DefaultWeatherMode, settings.DefaultTimeOfDayMode);
                }
                else
                {
                    local.ApplyAuthoritativeWeather(nextW);
                }
            }
            else if (_session is ListenHostArenaSession host)
            {
                host.Host.SetEnvironment(settings.DefaultWeatherMode, settings.DefaultTimeOfDayMode, nextW);
            }
            else if (_session is null)
            {
                _atmosphere.SetTargetWeather(ResolveEffectiveWeather(settings.DefaultWeatherMode, settings.DefaultTimeOfDayMode, ArenaMapKind.Sion));
            }
        }

        if (!settings.KillShotCamEnabled)
        {
            _killShotCam.Cancel(KillShotCamCancelReason.Disabled, _realElapsedSeconds);
            Engine.TimeScale = 1.0;
            _audio.SetTimeScale(1.0f);
            _hud.SetKillCamActive(false);
        }
    }

    private void OnGraphicsSettingsChanged(GraphicsSettings settings)
    {
        _rig.ApplyGraphicsSettings(settings);
        _settingsOverlay?.SetGraphicsValues(
            settings.VfxResolution,
            settings.VolumetricSamples,
            settings.BorderlessFullscreen,
            settings.VolumetricCloudsEnabled,
            settings.TerrainQuality,
            settings.GeometryDetail,
            settings.PhysicsDebrisGarnish);
        if (!IsAutomatedRun && DisplayServer.GetName() != "headless")
        {
            ApplyWindowMode(settings.BorderlessFullscreen);
        }
    }

    internal static bool TryParseWeatherEnv(out WeatherMode mode)
    {
        string? raw = System.Environment.GetEnvironmentVariable("RTD_WEATHER");
        if (string.IsNullOrWhiteSpace(raw))
        {
            mode = default;
            return false;
        }
        switch (raw.Trim().ToLowerInvariant())
        {
            case "clear":
                mode = WeatherMode.Clear;
                return true;
            case "overcast":
            case "fog":
            case "overcast_fog":
                mode = WeatherMode.OvercastFog;
                return true;
            case "rain":
            case "rainstorm":
            case "rain_storm":
                mode = WeatherMode.RainStorm;
                return true;
            case "storm":
            case "stormbreak":
            case "storm_break":
                mode = WeatherMode.StormBreak;
                return true;
            case "snow":
            case "snowsquall":
                mode = WeatherMode.SnowSquall;
                return true;
            case "live":
            case "live_sion":
                mode = WeatherMode.LiveSion;
                return true;
            case "night":
            case "night_clear":
            case "nightclear":
                mode = WeatherMode.NightClear;
                return true;
            case "golden":
            case "golden_hour":
            case "goldenhour":
                mode = WeatherMode.GoldenHour;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    internal static bool TryParseTimeOfDayEnv(out TimeOfDayMode mode)
    {
        string? raw = System.Environment.GetEnvironmentVariable("RTD_TIME_OF_DAY");
        if (string.IsNullOrWhiteSpace(raw))
        {
            mode = default;
            return false;
        }
        switch (raw.Trim().ToLowerInvariant())
        {
            case "live":
                mode = TimeOfDayMode.Live;
                return true;
            case "dawn":
            case "sunrise":
                mode = TimeOfDayMode.Dawn;
                return true;
            case "day":
            case "daylight":
                mode = TimeOfDayMode.Day;
                return true;
            case "golden":
            case "golden_hour":
            case "goldenhour":
                mode = TimeOfDayMode.GoldenHour;
                return true;
            case "dusk":
            case "sunset":
                mode = TimeOfDayMode.Dusk;
                return true;
            case "night":
                mode = TimeOfDayMode.Night;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    internal WeatherMode ResolveStartupWeatherMode(out bool hasEnvOverride)
    {
        if (TryParseWeatherEnv(out WeatherMode envMode))
        {
            hasEnvOverride = true;
            return envMode;
        }
        hasEnvOverride = false;
        return IsAutomatedRun ? WeatherMode.Clear : _gameSettings.DefaultWeatherMode;
    }

    internal TimeOfDayMode ResolveStartupTimeOfDayMode(WeatherMode weatherMode, out bool hasEnvOverride)
    {
        if (TryParseTimeOfDayEnv(out TimeOfDayMode envTod))
        {
            hasEnvOverride = true;
            return envTod;
        }
        hasEnvOverride = false;
        if (weatherMode == WeatherMode.NightClear)
        {
            return TimeOfDayMode.Night;
        }
        if (weatherMode == WeatherMode.GoldenHour)
        {
            return TimeOfDayMode.GoldenHour;
        }
        return IsAutomatedRun ? TimeOfDayMode.Day : _gameSettings.DefaultTimeOfDayMode;
    }

    internal WeatherState ResolveEffectiveWeather(WeatherMode mode, ArenaMapKind mapKind, bool hasEnvOverride = false)
    {
        TimeOfDayMode tod = ResolveStartupTimeOfDayMode(mode, out bool hasTodOverride);
        return ResolveEffectiveWeather(mode, tod, mapKind, hasEnvOverride, hasTodOverride);
    }

    internal WeatherState ResolveEffectiveWeather(
        WeatherMode mode,
        TimeOfDayMode timeOfDayMode,
        ArenaMapKind mapKind,
        bool hasEnvWeatherOverride = false,
        bool hasEnvTodOverride = false)
    {
        WeatherMode effWeather = (IsAutomatedRun && mode == WeatherMode.LiveSion && !hasEnvWeatherOverride)
            ? WeatherMode.Clear
            : mode;
        TimeOfDayMode effTod = (IsAutomatedRun && timeOfDayMode == TimeOfDayMode.Live && !hasEnvTodOverride)
            ? TimeOfDayMode.Day
            : timeOfDayMode;
        return WeatherPresets.Resolve(
            effWeather,
            effTod,
            mapKind,
            _liveWeatherProvider?.LatestWeather);
    }

    private static string? ResolveLiveWeatherCachePath()
    {
        try
        {
            return ProjectSettings.GlobalizePath("user://sion_weather_cache.json");
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveGameSettingsPath()
    {
        try
        {
            return ProjectSettings.GlobalizePath("user://" + GameSettings.DefaultFileName);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveCosmeticAuthPath()
    {
        try
        {
            return ProjectSettings.GlobalizePath("user://" + CosmeticEntitlementStore.DefaultFileName);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveKnownHostsPath()
    {
        try
        {
            return ProjectSettings.GlobalizePath("user://" + KnownHostsStore.DefaultFileName);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveHostRpkSeedPath()
    {
        try
        {
            return ProjectSettings.GlobalizePath("user://" + ServerRpkKeyStore.DefaultListenHostFileName);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveGraphicsSettingsPath()
    {
        try
        {
            return ProjectSettings.GlobalizePath("user://" + GraphicsSettings.DefaultFileName);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveInputBindingsPath()
    {
        try
        {
            return ProjectSettings.GlobalizePath("user://" + InputBindings.DefaultFileName);
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyGraphicsEnvOverrides(GraphicsSettings settings)
    {
        string? resEnv = System.Environment.GetEnvironmentVariable("RTD_VFX_RES");
        if (!string.IsNullOrWhiteSpace(resEnv))
        {
            VfxResolutionScale? parsed = resEnv.Trim().ToLowerInvariant() switch
            {
                "half" or "0.5" or "0.5x" => VfxResolutionScale.Half,
                "threequarter" or "three_quarter" or "high" or "0.75" or "0.75x" => VfxResolutionScale.ThreeQuarter,
                "full" or "1.0" or "1.0x" or "native" => VfxResolutionScale.Full,
                _ => null
            };
            if (parsed.HasValue)
            {
                settings.SetVfxResolution(parsed.Value, persist: false);
            }
        }

        string? samplesEnv = System.Environment.GetEnvironmentVariable("RTD_VFX_SAMPLES");
        if (!string.IsNullOrWhiteSpace(samplesEnv))
        {
            VolumetricSamples? parsed = samplesEnv.Trim().ToLowerInvariant() switch
            {
                "low" or "8" => VolumetricSamples.Low,
                "medium" or "10" => VolumetricSamples.Medium,
                "high" or "16" => VolumetricSamples.High,
                "ultra" or "24" => VolumetricSamples.Ultra,
                _ => null
            };
            if (parsed.HasValue)
            {
                settings.SetVolumetricSamples(parsed.Value, persist: false);
            }
        }

        string? terrainEnv = System.Environment.GetEnvironmentVariable("RTD_TERRAIN_QUALITY");
        if (!string.IsNullOrWhiteSpace(terrainEnv))
        {
            TerrainQuality? parsed = terrainEnv.Trim().ToLowerInvariant() switch
            {
                "medium" or "med" or "0" => TerrainQuality.Medium,
                "high" or "1" => TerrainQuality.High,
                "ultra" or "2" => TerrainQuality.Ultra,
                _ => null
            };
            if (parsed.HasValue)
            {
                settings.SetTerrainQuality(parsed.Value, persist: false);
            }
        }

        string? geomEnv = System.Environment.GetEnvironmentVariable("RTD_GEOMETRY_DETAIL");
        if (!string.IsNullOrWhiteSpace(geomEnv))
        {
            GeometryDetail? parsed = geomEnv.Trim().ToLowerInvariant() switch
            {
                "low" or "0" => GeometryDetail.Low,
                "medium" or "med" or "1" => GeometryDetail.Medium,
                "high" or "2" => GeometryDetail.High,
                "ultra" or "3" => GeometryDetail.Ultra,
                _ => null
            };
            if (parsed.HasValue)
            {
                settings.SetGeometryDetail(parsed.Value, persist: false);
            }
        }

        string? cloudsEnv = System.Environment.GetEnvironmentVariable("RTD_VOLUMETRIC_CLOUDS");
        if (!string.IsNullOrWhiteSpace(cloudsEnv))
        {
            string norm = cloudsEnv.Trim().ToLowerInvariant();
            if (norm is "1" or "true" or "on")
            {
                settings.SetVolumetricCloudsEnabled(true, persist: false);
            }
            else if (norm is "0" or "false" or "off")
            {
                settings.SetVolumetricCloudsEnabled(false, persist: false);
            }
        }
    }

    private static void ApplyWindowMode(bool borderlessFullscreen)
    {
        if (DisplayServer.GetName() == "headless")
        {
            return;
        }
        var current = DisplayServer.WindowGetMode();
        bool isFullscreen = current == DisplayServer.WindowMode.Fullscreen || current == DisplayServer.WindowMode.ExclusiveFullscreen;
        if (isFullscreen != borderlessFullscreen)
        {
            DisplayServer.WindowSetMode(borderlessFullscreen ? DisplayServer.WindowMode.Fullscreen : DisplayServer.WindowMode.Windowed);
        }
    }

    private void ToggleBorderlessFullscreen()
    {
        if (IsAutomatedRun || DisplayServer.GetName() == "headless")
        {
            return;
        }
        var mode = DisplayServer.WindowGetMode();
        bool nextFullscreen = !(mode == DisplayServer.WindowMode.Fullscreen || mode == DisplayServer.WindowMode.ExclusiveFullscreen);
        DisplayServer.WindowSetMode(nextFullscreen ? DisplayServer.WindowMode.Fullscreen : DisplayServer.WindowMode.Windowed);
        _graphicsSettings.SetBorderlessFullscreen(nextFullscreen, persist: !IsAutomatedRun);
    }

    private void SyncMouseMode()
    {
        if (IsAutomatedRun)
        {
            Input.MouseMode = Input.MouseModeEnum.Visible;
            return;
        }
        if (!IsInsideTree() || GetWindow() is not { } win || !win.HasFocus())
        {
            Input.MouseMode = Input.MouseModeEnum.Visible;
            return;
        }
        if (_debugConsole is { IsOpen: true })
        {
            Input.MouseMode = Input.MouseModeEnum.Visible;
            return;
        }
        if (_screenMode != ClientScreenMode.InMatch)
        {
            Input.MouseMode = Input.MouseModeEnum.Visible;
            return;
        }
        bool outcomeCardInteractive = _hud.OutcomeVisible &&
            !_hud.DeathRecapCollapsed &&
            (_session?.LocalOutcome is ClientMatchOutcome.Victory or ClientMatchOutcome.Defeat);
        bool uiOpen = _hud.GarageExpanded ||
            _hud.NetworkPanelOpen ||
            _hud.ScoreboardOpen ||
            outcomeCardInteractive ||
            _hud.ReconnectButtonVisible;
        Input.MouseMode = uiOpen ? Input.MouseModeEnum.Visible : Input.MouseModeEnum.Captured;
    }

    private void SyncOutcomeAndReconnectMouseMode()
    {
        bool ov = _hud.OutcomeVisible;
        bool col = _hud.DeathRecapCollapsed;
        bool rec = _hud.ReconnectButtonVisible;
        if (ov != _lastOutcomeVisibleForMouse ||
            col != _lastOutcomeCollapsedForMouse ||
            rec != _lastReconnectBtnVisibleForMouse)
        {
            _lastOutcomeVisibleForMouse = ov;
            _lastOutcomeCollapsedForMouse = col;
            _lastReconnectBtnVisibleForMouse = rec;
            SyncMouseMode();
        }
    }

    private static bool TryParseHamrCaptureMode(string? raw, out HamrCaptureMode mode)
    {
        mode = HamrCaptureMode.VideoAndFrame;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        switch (raw.Trim().ToLowerInvariant().Replace('-', '_'))
        {
            case "none":
                mode = HamrCaptureMode.None;
                return true;
            case "frame_only":
            case "frameonly":
                mode = HamrCaptureMode.FrameOnly;
                return true;
            case "video_and_frame":
            case "videoandframe":
                mode = HamrCaptureMode.VideoAndFrame;
                return true;
            default:
                return false;
        }
    }

    internal static string? GetCliArg(string flag, bool allowBareFlag = false) =>
        GetCliArgCore(flag, allowBareFlag, allowNegativeNumber: false);

    internal static List<string> GetCliArgs(string flag)
    {
        var results = new List<string>();
        static void Collect(string[] args, string flagName, List<string> dest, int startIndex = 0)
        {
            string prefix = flagName + "=";
            for (int i = startIndex; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    dest.Add(a[prefix.Length..]);
                }
                else if (a.Equals(flagName, StringComparison.OrdinalIgnoreCase) &&
                         i + 1 < args.Length &&
                         !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                {
                    dest.Add(args[i + 1]);
                    i++;
                }
            }
        }

        Collect(OS.GetCmdlineUserArgs(), flag, results);
        if (results.Count == 0)
        {
            Collect(OS.GetCmdlineArgs(), flag, results);
        }
        if (results.Count == 0)
        {
            Collect(System.Environment.GetCommandLineArgs(), flag, results, startIndex: 1);
        }
        return results;
    }

    private void InitializeRendererDaemonMode()
    {
        _rendererDaemonMode = true;
        SetProcess(false);
        SetPhysicsProcess(false);
        SetProcessInput(false);
        SetProcessUnhandledInput(false);

        if (DisplayServer.GetName() == "headless")
        {
            const string msg = "[RendererDaemon] Refusing to start with --headless display server (Vulkan GPU SubViewport required).";
            GD.PrintErr(msg);
            Console.Error.WriteLine(msg);
            Console.Error.Flush();
            GetTree().Quit(1);
            return;
        }

        string listenRaw = GetCliArg("--listen") ?? "127.0.0.1:4090";
        if (!EndpointPinParser.TryParse(listenRaw, 4090, out ParsedEndpointPin listenParsed, out string? listenErr) ||
            !IPAddress.TryParse(listenParsed.Host, out IPAddress? listenIp))
        {
            string msg = $"[RendererDaemon] Invalid --listen '{listenRaw}': {listenErr ?? "expected <ip>:<port>"}.";
            GD.PrintErr(msg);
            Console.Error.WriteLine(msg);
            Console.Error.Flush();
            GetTree().Quit(1);
            return;
        }

        var allowedPeers = new List<QuicPeerId>();
        foreach (string rawPeer in GetCliArgs("--allow-client-rpk"))
        {
            if (!QuicPeerId.TryParse(rawPeer.Trim(), out QuicPeerId peerId) || !peerId.IsValid)
            {
                string msg = $"[RendererDaemon] Invalid --allow-client-rpk '{rawPeer}': expected 64-hex QuicPeerId.";
                GD.PrintErr(msg);
                Console.Error.WriteLine(msg);
                Console.Error.Flush();
                GetTree().Quit(1);
                return;
            }
            allowedPeers.Add(peerId);
        }

        bool allowAnyInsecure = GetCliArg("--allow-any-client-rpk-insecure", allowBareFlag: true) is not null;
        try
        {
            _ = RendererDaemonServerSecurity.BuildServerTrustPolicy(
                listenIp,
                allowedPeers,
                allowAnyInsecure,
                out _);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[RendererDaemon] {ex.Message}");
            Console.Error.WriteLine(ex.Message);
            Console.Error.Flush();
            GetTree().Quit(1);
            return;
        }

        ArenaMapKind? preloadMap = null;
        string? preloadRaw = GetCliArg("--preload-map");
        if (!string.IsNullOrWhiteSpace(preloadRaw))
        {
            if (preloadRaw.Equals("sion", StringComparison.OrdinalIgnoreCase))
            {
                preloadMap = ArenaMapKind.Sion;
            }
            else if (preloadRaw.Equals("desert", StringComparison.OrdinalIgnoreCase))
            {
                preloadMap = ArenaMapKind.Desert;
            }
            else
            {
                string msg = $"[RendererDaemon] Invalid --preload-map '{preloadRaw}': expected 'sion' or 'desert'.";
                GD.PrintErr(msg);
                Console.Error.WriteLine(msg);
                Console.Error.Flush();
                GetTree().Quit(1);
                return;
            }
        }

        int maxStreams = 16;
        if (GetCliArg("--max-streams") is { Length: > 0 } maxStreamsRaw)
        {
            if (!int.TryParse(maxStreamsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxStreams) || maxStreams < 1)
            {
                string msg = $"[RendererDaemon] Invalid --max-streams '{maxStreamsRaw}': expected integer >= 1.";
                GD.PrintErr(msg);
                Console.Error.WriteLine(msg);
                Console.Error.Flush();
                GetTree().Quit(1);
                return;
            }
        }

        int maxQueue = 32;
        if (GetCliArg("--max-queue") is { Length: > 0 } maxQueueRaw)
        {
            if (!int.TryParse(maxQueueRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxQueue) || maxQueue < 1)
            {
                string msg = $"[RendererDaemon] Invalid --max-queue '{maxQueueRaw}': expected integer >= 1.";
                GD.PrintErr(msg);
                Console.Error.WriteLine(msg);
                Console.Error.Flush();
                GetTree().Quit(1);
                return;
            }
        }

        string rpkKeyFile = GetCliArg("--rpk-key-file") ?? "renderer_rpk.seed";
        string? gfxPath = ResolveGraphicsSettingsPath();
        _graphicsSettings = GraphicsSettings.Load(gfxPath);
        ApplyGraphicsEnvOverrides(_graphicsSettings);
        if (HasTourRun &&
            string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("RTD_VOLUMETRIC_CLOUDS")))
        {
            _graphicsSettings.SetVolumetricCloudsEnabled(true, persist: false);
        }
        _gameSettings = GameSettings.Load(ResolveGameSettingsPath(), gfxPath, persistMigrated: false);
        _inputBindings = InputBindings.Load(ResolveInputBindingsPath());

        var daemonConfig = new RendererDaemonConfig
        {
            ListenEndPoint = new IPEndPoint(listenIp, listenParsed.Port),
            RpkKeyFilePath = rpkKeyFile,
            AllowedClientPeers = allowedPeers,
            AllowAnyClientRpkInsecure = allowAnyInsecure,
            PreloadMapKind = preloadMap,
            MaxStreams = maxStreams,
            MaxQueue = maxQueue
        };

        _rendererDaemonHost = new RendererDaemonHost(daemonConfig, _graphicsSettings, _gameSettings, _inputBindings);
        AddChild(_rendererDaemonHost);
        _bootStage = BootStage.Ready;
    }

    internal static float? TryGetCliFloatArg(string flag)
    {
        string? raw = GetCliArgCore(flag, allowBareFlag: false, allowNegativeNumber: true);
        return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v)
            ? v
            : null;
    }

    private static string? GetCliArgCore(string flag, bool allowBareFlag, bool allowNegativeNumber)
    {
        static string? SearchArgs(string[] args, string flagName, bool bare, bool allowNeg, int startIndex = 0)
        {
            string prefix = flagName + "=";
            for (int i = startIndex; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return a[prefix.Length..];
                }
                if (a.Equals(flagName, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length &&
                        (!args[i + 1].StartsWith("-", StringComparison.Ordinal) ||
                         (allowNeg && float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out _))))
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

        return SearchArgs(OS.GetCmdlineUserArgs(), flag, allowBareFlag, allowNegativeNumber)
            ?? SearchArgs(OS.GetCmdlineArgs(), flag, allowBareFlag, allowNegativeNumber)
            ?? SearchArgs(System.Environment.GetCommandLineArgs(), flag, allowBareFlag, allowNegativeNumber, startIndex: 1);
    }

    internal void ApplyHamrCameraState(float yawRad, float pitchRad, bool resetRig)
    {
        _cameraYaw = yawRad;
        _cameraPitch = pitchRad;
        if (resetRig)
        {
            _camRigState.Reset(_cameraPitch, initialPodBlend: 0f);
            _hasBaseCamPose = false;
            _hasLastNormalAim = false;
        }
        if (_session is not null)
        {
            UpdateCamera(0f, 1f);
        }
    }

    internal void SyncHamrPauseState(float pausedRenderAlpha)
    {
        _pausedRenderAlpha = pausedRenderAlpha;
        SyncPausePresentationState();
    }

    internal void FlushHamrWorldAndRender(float alpha)
    {
        if (_session is null)
        {
            return;
        }
        DrainAndFanSimEvents(0f, alpha);
        UpdateCamera(0f, alpha);
        _rig.SyncFrame(_session, _elapsedSeconds, 0f, alpha, flushTilesSync: true, syncArena: true, syncPrecipitation: false);
        _hud.Sync(_session, alpha);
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

    private static IPEndPoint ResolveHostAndPort(string host, int port)
    {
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

    public override void _Input(InputEvent @event)
    {
        if (_rendererDaemonMode || _bootStage < BootStage.Ready)
        {
            return;
        }

        if (_debugConsole is { IsOpen: true })
        {
            if (_debugConsole.TryHandleOverlayInput(@event))
            {
                GetViewport().SetInputAsHandled();
            }
            return;
        }

        if (@event is InputEventKey toggleKey
            && toggleKey.Pressed
            && !toggleKey.Echo
            && (toggleKey.Keycode == Key.Quoteleft || toggleKey.PhysicalKeycode == Key.Quoteleft))
        {
            bool otherTextFocused = _thingUi.IsTextInputFocused
                || _hud.IsUiTextInputFocused
                || _settingsOverlay.IsTextInputFocused
                || _mainMenu.IsTextInputFocused
                || _serverBrowser.IsTextInputFocused
                || _lobbyScreen.IsTextInputFocused;
            if (!otherTextFocused)
            {
                _debugConsole?.Open();
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (_gamepadDriver is not null && !_gamepadDriver.IsSyntheticOrWarpEvent(@event))
        {
            bool realKbmActivity = @event is InputEventKey { Pressed: true, Echo: false }
                || @event is InputEventMouseButton { Pressed: true }
                || (@event is InputEventMouseMotion mm && mm.Relative.LengthSquared() > 0.25f);
            if (realKbmActivity)
            {
                ReleaseGamepadSyntheticMouseButtonsSafe();
                _gamepadState.NotifyKeyboardOrMouseActivity();
                _hud.SetUsingGamepadPrompts(false);
            }
        }

        if (_screenMode == ClientScreenMode.Settings && _settingsOverlay.TryHandleOverlayInput(@event))
        {
            if (@event is InputEventJoypadButton or InputEventJoypadMotion)
            {
                _gamepadState.SyncRawButtonsWithoutEdges(in _latestPadRaw);
            }
            GetViewport().SetInputAsHandled();
            return;
        }
        if (_screenMode == ClientScreenMode.PauseOverlay && _mainMenu.TryHandlePauseControlsInput(@event))
        {
            if (@event is InputEventJoypadButton or InputEventJoypadMotion)
            {
                _gamepadState.SyncRawButtonsWithoutEdges(in _latestPadRaw);
            }
            GetViewport().SetInputAsHandled();
            return;
        }

        bool isTextEditing = _thingUi.IsTextInputFocused
            || _hud.IsUiTextInputFocused
            || _settingsOverlay.IsTextInputFocused
            || _mainMenu.IsTextInputFocused
            || _serverBrowser.IsTextInputFocused
            || _lobbyScreen.IsTextInputFocused;
        bool isDiscretePress = @event is InputEventKey { Pressed: true, Echo: false }
            || @event is InputEventMouseButton { Pressed: true };
        if (!isTextEditing && isDiscretePress && GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.FullscreenToggle, @event))
        {
            ToggleBorderlessFullscreen();
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_rendererDaemonMode || _bootStage < BootStage.Ready)
        {
            return;
        }
        if (_debugConsole is { IsOpen: true })
        {
            return;
        }
        if (_freeCamActive)
        {
            if (@event is InputEventMouseButton fmb)
            {
                if (fmb.ButtonIndex == MouseButton.Right)
                {
                    _freeCamRmbLook = fmb.Pressed;
                }
                else if (fmb.Pressed && fmb.ButtonIndex == MouseButton.WheelUp)
                {
                    _freeCamSpeed = Math.Clamp(_freeCamSpeed * 1.2f, 4f, 240f);
                }
                else if (fmb.Pressed && fmb.ButtonIndex == MouseButton.WheelDown)
                {
                    _freeCamSpeed = Math.Clamp(_freeCamSpeed / 1.2f, 4f, 240f);
                }
            }
            else if (@event is InputEventMouseMotion fmm &&
                     (Input.MouseMode == Input.MouseModeEnum.Captured || _freeCamRmbLook))
            {
                const float sensitivity = 0.0028f;
                _freeCamYaw -= fmm.Relative.X * sensitivity;
                _freeCamPitch = Math.Clamp(_freeCamPitch - fmm.Relative.Y * sensitivity, -1.48f, 1.48f);
                GetViewport()?.SetInputAsHandled();
                return;
            }
        }
        bool isKeyPress = @event is InputEventKey key && key.Pressed && !key.Echo;
        bool isMousePress = @event is InputEventMouseButton mbPress && mbPress.Pressed;
        bool isDiscretePress = isKeyPress || isMousePress;

        if (_screenMode == ClientScreenMode.MainMenu)
        {
            if (@event is InputEventKey mk && mk.Pressed && !mk.Echo && mk.Keycode == Key.Escape)
            {
                if (_mainMenu.IsHostPanelOpen)
                {
                    _mainMenu.SetHostPanelOpen(false);
                }
                else if (_mainMenu.IsCustomizePanelOpen)
                {
                    _mainMenu.SetCustomizePanelOpen(false);
                }
                else if (_mainMenu.IsBriefingPanelOpen)
                {
                    _mainMenu.SetBriefingPanelOpen(false);
                }
            }
            return;
        }
        if (_screenMode == ClientScreenMode.ServerBrowser)
        {
            if (@event is InputEventKey sk && sk.Pressed && !sk.Echo && sk.Keycode == Key.Escape)
            {
                SetScreenMode(ClientScreenMode.MainMenu);
            }
            return;
        }
        if (_screenMode == ClientScreenMode.Lobby)
        {
            return;
        }
        if (_screenMode == ClientScreenMode.PauseOverlay)
        {
            if (@event is InputEventKey pk && pk.Pressed && !pk.Echo && pk.Keycode == Key.Escape && !_mainMenu.IsCapturingInput)
            {
                if (_mainMenu.IsPauseBriefingOpen)
                {
                    _mainMenu.SetPauseBriefingOpen(false);
                }
                else
                {
                    SetScreenMode(ClientScreenMode.InMatch);
                }
            }
            return;
        }
        if (_screenMode == ClientScreenMode.Settings)
        {
            if (@event is InputEventKey st && st.Pressed && !st.Echo && st.Keycode == Key.Escape && !_settingsOverlay.IsCapturingInput)
            {
                if (_settingsOverlay.IsTextInputFocused)
                {
                    _settingsOverlay.ReleaseTextFocus();
                }
                else
                {
                    CloseSettings();
                }
            }
            return;
        }

        if (isDiscretePress &&
            !_thingUi.IsTextInputFocused &&
            !_hud.IsUiTextInputFocused &&
            !_settingsOverlay.IsTextInputFocused &&
            _hud.OutcomeVisible &&
            @event is InputEventKey hKey &&
            hKey.Pressed &&
            !hKey.Echo &&
            hKey.Keycode == Key.H)
        {
            _hud.ToggleDeathRecapCollapsed();
            SyncMouseMode();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (isDiscretePress &&
            !_thingUi.IsTextInputFocused &&
            !_hud.IsUiTextInputFocused &&
            !_settingsOverlay.IsTextInputFocused &&
            GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.NetworkOverlay, @event))
        {
            if (_killShotCam.NotifyPlayerInput(KillCamInputKind.KeyOrButton, 0f, _realElapsedSeconds))
            {
                Engine.TimeScale = 1.0;
                _audio.SetTimeScale(1.0f);
                _hud.SetKillCamActive(false);
            }
            _hud.ToggleNetworkPanel();
            SyncMouseMode();
            return;
        }

        if (isDiscretePress &&
            !_thingUi.IsTextInputFocused &&
            !_hud.IsUiTextInputFocused &&
            !_settingsOverlay.IsTextInputFocused &&
            @event is InputEventKey f8Key &&
            f8Key.Pressed &&
            !f8Key.Echo &&
            f8Key.Keycode == Key.F8)
        {
            if (_killShotCam.NotifyPlayerInput(KillCamInputKind.KeyOrButton, 0f, _realElapsedSeconds))
            {
                Engine.TimeScale = 1.0;
                _audio.SetTimeScale(1.0f);
                _hud.SetKillCamActive(false);
            }
            _hud.ToggleScoreboard();
            SyncMouseMode();
            return;
        }

        if (isDiscretePress &&
            _screenMode == ClientScreenMode.InMatch &&
            !_thingUi.IsTextInputFocused &&
            !_hud.IsUiTextInputFocused &&
            !_settingsOverlay.IsTextInputFocused &&
            @event is InputEventKey hudToggleKey &&
            hudToggleKey.Pressed &&
            !hudToggleKey.Echo &&
            (hudToggleKey.Keycode == Key.F10 || (hudToggleKey.Keycode == Key.H && hudToggleKey.AltPressed)))
        {
            _hudHiddenForCapture = !_hudHiddenForCapture;
            _hud.SetMatchHudActive(!_hudHiddenForCapture);
            SyncMouseMode();
            return;
        }

        if (@event is InputEventKey escKey && escKey.Pressed && !escKey.Echo && escKey.Keycode == Key.Escape)
        {
            if (_killShotCam.NotifyPlayerInput(KillCamInputKind.KeyOrButton, 0f, _realElapsedSeconds))
            {
                Engine.TimeScale = 1.0;
                _audio.SetTimeScale(1.0f);
                _hud.SetKillCamActive(false);
            }
            if (_hud.ScoreboardOpen)
            {
                _hud.SetScoreboardOpen(false);
                SyncMouseMode();
            }
            else if (_hud.NetworkPanelOpen)
            {
                _hud.SetNetworkPanelOpen(false);
                SyncMouseMode();
            }
            else if (_hud.GarageExpanded)
            {
                _hud.ToggleGarage();
                SyncMouseMode();
            }
            else
            {
                SetScreenMode(ClientScreenMode.PauseOverlay);
            }
            return;
        }

        if (_thingUi.IsTextInputFocused || _hud.IsUiTextInputFocused)
        {
            return;
        }

        if (@event is InputEventMouseMotion mm)
        {
            if (_gamepadDriver is not null && _gamepadDriver.IsSyntheticOrWarpEvent(@event))
            {
                return;
            }
            if (_killShotCam.NotifyPlayerInput(KillCamInputKind.MouseMotion, mm.Relative.Length(), _realElapsedSeconds))
            {
                Engine.TimeScale = 1.0;
                _audio.SetTimeScale(1.0f);
                _hud.SetKillCamActive(false);
            }
            if (!_killShotCam.IsActive && Input.MouseMode == Input.MouseModeEnum.Captured)
            {
                float sensScale = _opticalZoom.SensitivityScale;
                _cameraYaw -= mm.Relative.X * 0.0028f * sensScale;
                _cameraPitch = Math.Clamp(
                    _cameraPitch + mm.Relative.Y * 0.0024f * sensScale,
                    Mathf.DegToRad(-78f),
                    Mathf.DegToRad(62f));
            }
            return;
        }

        if (isDiscretePress)
        {
            if (_killShotCam.NotifyPlayerInput(KillCamInputKind.KeyOrButton, 0f, _realElapsedSeconds))
            {
                Engine.TimeScale = 1.0;
                _audio.SetTimeScale(1.0f);
                _hud.SetKillCamActive(false);
            }
            if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.Interact, @event))
            {
                _interactQueued = true;
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.UseRepairPatch, @event))
            {
                _useRepairPatchQueued = true;
                _clientUseRepairSeq = _clientUseRepairSeq == byte.MaxValue ? (byte)1 : (byte)(_clientUseRepairSeq + 1);
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.UseNanokit, @event))
            {
                _useNanokitQueued = true;
                _clientUseRepairSeq = _clientUseRepairSeq == byte.MaxValue ? (byte)1 : (byte)(_clientUseRepairSeq + 1);
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.ToggleGarage, @event))
            {
                _hud.ToggleGarage();
                SyncMouseMode();
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.NewMatch, @event))
            {
                RequestRematchOrResetForHamr();
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.CameraZoomIn, @event))
            {
                _cameraZoom = Math.Clamp(_cameraZoom - 0.08f, 0.75f, 1.6f);
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.CameraZoomOut, @event))
            {
                _cameraZoom = Math.Clamp(_cameraZoom + 0.08f, 0.75f, 1.6f);
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.OpticalZoom, @event))
            {
                var local = _session?.LocalContender;
                if (local is not null &&
                    local.Alive &&
                    !local.IsInDropPod &&
                    !local.WaitingForRespawn &&
                    local.Lifecycle == ContenderLifecycle.Active &&
                    !_killShotCam.IsActive &&
                    !IsSoloSimulationPaused)
                {
                    _opticalZoom.CycleNext();
                }
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.TargetReticle, @event))
            {
                QueueTargetOp(TargetSelectionOp.SelectUnderReticle);
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.TargetNearest, @event))
            {
                QueueTargetOp(TargetSelectionOp.SelectNearest);
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.TargetNext, @event))
            {
                QueueTargetOp(TargetSelectionOp.CycleNext);
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.TargetPrev, @event))
            {
                QueueTargetOp(TargetSelectionOp.CyclePrev);
            }
            else if (GodotInputMapper.MatchesEvent(_inputBindings, InputActionId.ClearTarget, @event))
            {
                QueueTargetOp(TargetSelectionOp.Clear);
            }
        }

        if (@event is InputEventMouseButton mb && mb.Pressed &&
            mb.ButtonIndex == MouseButton.Left &&
            Input.MouseMode == Input.MouseModeEnum.Visible &&
            !_hud.GarageExpanded &&
            !_hud.NetworkPanelOpen &&
            !_hud.IsPointerOverInteractiveHud(mb.Position))
        {
            SyncMouseMode();
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_rendererDaemonMode || _tourQuitCode.HasValue || _session is null || _transitionStage != TransitionStage.None)
        {
            return;
        }
        if (_showcaseConfigured)
        {
            _elapsedSeconds += (float)delta;
            return;
        }
        if (IsSoloSimulationPaused)
        {
            _interactQueued = false;
            _useRepairPatchQueued = false;
            _useNanokitQueued = false;
            _pendingTargetOp = TargetSelectionOp.None;
            _pendingExplicitTargetStableId = 0;
            return;
        }

        _elapsedSeconds += (float)delta;
        PlayerInput input;
        if (_hamrSession is not null && _screenMode == ClientScreenMode.InMatch)
        {
            _hamrSession.StepSimulationTick(delta);
            input = new PlayerInput(0f, 0f, 0f, 0f, false, false, false);
        }
        else if (_screenMode == ClientScreenMode.InMatch)
        {
            input = _scriptedInput ?? GatherPlayerInput();
        }
        else
        {
            input = new PlayerInput(0f, 0f, 0f, 0f, false, false, false);
        }
        _interactQueued = false;
        _useRepairPatchQueued = false;
        _useNanokitQueued = false;
        _pendingTargetOp = TargetSelectionOp.None;
        _pendingExplicitTargetStableId = 0;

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

        if (_hamrHost is not null)
        {
            _hamrPhysicsEvents.Clear();
            _session.DrainSimEvents(_hamrPhysicsEvents);
            if (_hamrPhysicsEvents.Count > 0)
            {
                _hamrHost.RecordSimEvents(_hamrPhysicsEvents);
                _pendingRenderSimEvents.AddRange(_hamrPhysicsEvents);
                if (_pendingRenderSimEvents.Count > 4096)
                {
                    _pendingRenderSimEvents.RemoveRange(0, _pendingRenderSimEvents.Count - 4096);
                }
            }
            _hamrHost.CollectAfterPhysicsStep();
        }
    }

    private void BeginNonBlockingTransition(
        string heading,
        string detail,
        string label,
        Func<Task>? backgroundLauncher,
        Action<Task?> onComplete,
        Action<Exception>? onError = null)
    {
        if (_transitionStage != TransitionStage.None)
        {
            return;
        }
        if (_bootStage == BootStage.FadingSplash)
        {
            _bootStage = BootStage.Ready;
        }
        _pendingTransitionLabel = label;
        _pendingTransitionStartTick = Stopwatch.GetTimestamp();
        _pendingTransitionLauncher = backgroundLauncher;
        _pendingTransitionComplete = onComplete;
        _pendingTransitionOnError = onError;
        _pendingTransitionTask = null;
        _transitionStage = TransitionStage.WaitingFramePaint;
        _splashScreen?.ShowTransition(heading, detail);
    }

    private void StepActiveTransition(float realDt)
    {
        if (_transitionStage == TransitionStage.WaitingFramePaint)
        {
            if (_pendingTransitionLauncher is not null)
            {
                _pendingTransitionTask = _pendingTransitionLauncher();
                _pendingTransitionLauncher = null;
                _transitionStage = TransitionStage.RunningBackgroundTask;
                _splashScreen?.StepAnimation(realDt);
                return;
            }

            FinalizePendingTransition();
            return;
        }

        if (_transitionStage == TransitionStage.RunningBackgroundTask)
        {
            _splashScreen?.StepAnimation(realDt);
            if (_pendingTransitionTask is null || _pendingTransitionTask.IsCompleted)
            {
                FinalizePendingTransition();
            }
        }
    }

    private void FinalizePendingTransition()
    {
        Task? completedTask = _pendingTransitionTask;
        Action<Task?>? onComplete = _pendingTransitionComplete;
        Action<Exception>? onError = _pendingTransitionOnError;
        string label = _pendingTransitionLabel;
        long t0 = _pendingTransitionStartTick;

        _pendingTransitionTask = null;
        _pendingTransitionLauncher = null;
        _pendingTransitionComplete = null;
        _pendingTransitionOnError = null;
        _pendingTransitionLabel = string.Empty;
        _transitionStage = TransitionStage.None;

        try
        {
            completedTask?.GetAwaiter().GetResult();
            onComplete?.Invoke(completedTask);
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            if (onError is not null)
            {
                onError(ex);
            }
            else
            {
                GD.PushError($"Transition '{label}' failed: {ex}");
            }
        }
        finally
        {
            _splashScreen?.BeginFadeOut();
            double elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            GD.Print($"Transition [{label}] completed in {elapsedMs:F1} ms");
        }
    }

    public override void _Process(double delta)
    {
        if (_rendererDaemonMode || _rendererDaemonHost is not null)
        {
            return;
        }
        if (_tourQuitCode.HasValue)
        {
            GetTree().Quit(_tourQuitCode.Value);
            return;
        }
        long nowRealTick = Stopwatch.GetTimestamp();
        float realDt = _lastRealFrameTick > 0
            ? (float)((nowRealTick - _lastRealFrameTick) / (double)Stopwatch.Frequency)
            : 0f;
        _lastRealFrameTick = nowRealTick;
        realDt = float.IsFinite(realDt) ? Math.Clamp(realDt, 0f, 0.25f) : 0f;
        _realElapsedSeconds += realDt;

        if (_bootStage != BootStage.Ready)
        {
            StepStartupBoot(realDt);
            if (_bootStage < BootStage.FadingSplash)
            {
                return;
            }
        }

        if (_transitionStage != TransitionStage.None)
        {
            StepGamepad(realDt);
            StepActiveTransition(realDt);
            return;
        }

        if (_splashScreen is { IsActive: true })
        {
            _splashScreen.StepAnimation(realDt);
        }

        StepGamepad(realDt);

        if (!IsSoloSimulationPaused)
        {
            PollLiveWeatherTelemetry(realDt);
        }

        StepFireworksAndNyeAutoTrigger(realDt);

        if (_session is null)
        {
            if (Engine.TimeScale != 1.0)
            {
                Engine.TimeScale = 1.0;
            }
            _elapsedSeconds += (float)delta;
            PollCosmeticEntitlementState();
            EnsureMenuSionBackdrop();
            if (_screenMode == ClientScreenMode.MainMenu && _mainMenu.IsCustomizePanelOpen)
            {
                _cosmeticPreview.UpdatePreview(_camera, (float)delta, _mainMenu.PreviewChassisId, _gameSettings.Cosmetics);
            }
            else
            {
                _cosmeticPreview.Deactivate();
            }
            _atmosphere.UpdateWeather(realDt);
            _precip.UpdateWeather(
                _atmosphere.CurrentVisualWeather,
                _camera.GlobalPosition,
                -_camera.GlobalTransform.Basis.Z,
                sionCity: null,
                _atmosphere.NightFactor);
            _audio.UpdateWeatherAudio(_atmosphere.CurrentVisualWeather, realDt);
            if (_menuPreviewTargetFrames > 0)
            {
                _menuPreviewFrames++;
                if (_menuPreviewFrames >= _menuPreviewTargetFrames)
                {
                    SaveMenuPreviewAndQuit();
                }
            }
            return;
        }

        bool soloPaused = IsSoloSimulationPaused;
        float rawAlpha = Math.Clamp((float)Engine.GetPhysicsInterpolationFraction(), 0f, 1f);
        if (!soloPaused)
        {
            _pausedRenderAlpha = rawAlpha;
        }
        float alpha = soloPaused ? _pausedRenderAlpha : rawAlpha;
        double simDelta = soloPaused ? 0.0 : delta;
        float simRealDt = soloPaused ? 0f : realDt;
        if (!soloPaused)
        {
            _session.BeginRenderFrame(simDelta, alpha);
        }

        if (_session is ListenHostArenaSession liveHost && _directoryReporter is not null)
        {
            UpdateCachedDirectorySnapshot(liveHost);
        }

        bool nowConnected = _session.ConnectionStatus.Connected;
        if (_session is RemoteArenaSession remoteActive &&
            remoteActive.HasEverJoined &&
            remoteActive.ReconnectToken != Guid.Empty)
        {
            string ep = _pendingRemoteEndpoint ?? _lastEndpoint;
            if (!string.IsNullOrWhiteSpace(ep) &&
                (_lastReconnectToken != remoteActive.ReconnectToken ||
                 !string.Equals(_lastRemoteEndpoint, ep, StringComparison.Ordinal)))
            {
                _lastRemoteEndpoint = ep;
                _lastRemoteCallsign = _pendingRemoteCallsign;
                _lastReconnectToken = remoteActive.ReconnectToken;
                _hud.SetReconnectAvailable(true);
                _serverBrowser.SetReconnectAvailable(_lastRemoteEndpoint, _lastReconnectToken);
            }
        }
        if (_session is RemoteArenaSession { IsRpkPinMismatch: true } rpkMismatchSession && !_reportedRpkMismatchForSession)
        {
            _reportedRpkMismatchForSession = true;
            string mismatchMsg = rpkMismatchSession.ConnectionStatus.LastError ?? "Server identity key mismatch.";
            string? mismatchHostKey = rpkMismatchSession.RpkMismatchHostKey;
            if (_pendingRemoteFromBrowser && !rpkMismatchSession.HasEverJoined)
            {
                DisposeSessionAndDirectory();
                EnsureMenuSionBackdrop();
                SetScreenMode(ClientScreenMode.ServerBrowser);
                _serverBrowser.SetRpkMismatch(mismatchHostKey, mismatchMsg);
                return;
            }

            _hud.SetRpkMismatch(mismatchHostKey, mismatchMsg);
            _hud.SetNetworkPanelOpen(true);
        }

        bool awaitingInitialRemoteJoin = _session is RemoteArenaSession r0 && !r0.HasEverJoined;
        bool sessionReadyForPhaseRouting = !awaitingInitialRemoteJoin;
        bool justConnected = !_wasNetConnected && nowConnected;
        bool boundThisFrame = false;
        if (sessionReadyForPhaseRouting)
        {
            if (_session.ViewState.Phase == MatchPhase.Lobby && _screenMode != ClientScreenMode.Lobby)
            {
                SetScreenMode(ClientScreenMode.Lobby);
                BindSessionPresentation(resetCamera: true);
                boundThisFrame = true;
            }
            else if (_session.ViewState.Phase != MatchPhase.Lobby && _screenMode == ClientScreenMode.Lobby)
            {
                SetScreenMode(ClientScreenMode.InMatch);
                BindSessionPresentation(resetCamera: true);
                boundThisFrame = true;
            }
        }

        if (sessionReadyForPhaseRouting && (!ReferenceEquals(_boundViewState, _session.ViewState) || (!_wasNetConnected && nowConnected)))
        {
            BindSessionPresentation(resetCamera: true);
            boundThisFrame = true;
        }
        if (_perfTargetFrames > 0 && justConnected)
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
            _lastRealFrameTick = Stopwatch.GetTimestamp();
            _perfLastFrameTick = _lastRealFrameTick;
        }
        _wasNetConnected = nowConnected;

        if (!soloPaused)
        {
            if (sessionReadyForPhaseRouting && _session.ViewState.Weather is { } sessionWeather && !_showcaseConfigured && !_consoleWeatherOverrideActive)
            {
                _atmosphere.SetTargetWeather(sessionWeather);
            }
            _atmosphere.UpdateWeather(simRealDt);
            _arena.SetAtmosphereLighting(_atmosphere.NightFactor, _atmosphere.CurrentVisualWeather);
            _audio.UpdateWeatherAudio(_atmosphere.CurrentVisualWeather, simRealDt);
        }

        if (_screenMode == ClientScreenMode.Lobby)
        {
            _killShotCam.Cancel(KillShotCamCancelReason.MenuOrPause, _realElapsedSeconds);
            Engine.TimeScale = 1.0;
            _audio.SetTimeScale(1.0f);
            _hud.SetKillCamActive(false);

            _frameEvents.Clear();
            _session.DrainSimEvents(_frameEvents);

            if (awaitingInitialRemoteJoin)
            {
                EnsureMenuSionBackdrop();
                _precip.UpdateWeather(
                    _atmosphere.CurrentVisualWeather,
                    _camera.GlobalPosition,
                    -_camera.GlobalTransform.Basis.Z,
                    sionCity: null,
                    _atmosphere.NightFactor);
                _lobbyScreen.Sync(_session);
                return;
            }

            _precip.UpdateWeather(
                _atmosphere.CurrentVisualWeather,
                _camera.GlobalPosition,
                -_camera.GlobalTransform.Basis.Z,
                _session.ViewState.SionCity,
                _atmosphere.NightFactor);
            if (!boundThisFrame)
            {
                UpdateLobbyOrMenuOrbitCamera(_mapKind, _session.ViewState.Terrain);
                _rig.SyncFrame(_session, _elapsedSeconds, 0f, 1f, flushTilesSync: false, syncArena: false, syncPrecipitation: false);
                _lobbyScreen.Sync(_session);
            }
            return;
        }

        if (_perfTargetFrames > 0)
        {
            if (_session.ConnectionStatus.Mode == NetworkMode.RemoteClient && awaitingInitialRemoteJoin && _perfWaitConnectFrames < 300)
            {
                _perfWaitConnectFrames++;
                _lastRealFrameTick = Stopwatch.GetTimestamp();
                _perfLastFrameTick = _lastRealFrameTick;
                return;
            }
            double toMs = 1000.0 / Stopwatch.Frequency;
            long tc0 = Stopwatch.GetTimestamp();
            if (_showcaseConfigured)
            {
                _camera.GlobalPosition = _showcaseCamPos;
                _camera.LookAt(_showcaseLookPt, Vector3.Up);
                _hud.Visible = false;
            }
            else
            {
                SyncLocalDropOrMatchResetTransition(_session.LocalContender, forceFullReset: false);
                UpdateCamera((float)simDelta, alpha);
            }
            long tt0 = Stopwatch.GetTimestamp();
            _terrain.UpdateTileLod(_camera.GlobalPosition);
            _terrain.Sync(_session.ViewState.Terrain, _session.ViewState.SionMap);
            long tt1 = Stopwatch.GetTimestamp();
            _arena.Sync(_session, _elapsedSeconds, (float)delta, alpha);
            DrainAndFanSimEvents((float)delta, alpha);
            if (!_showcaseConfigured)
            {
                StepKillShotCam(realDt, alpha);
            }
            long ta1 = Stopwatch.GetTimestamp();
            _perfPendingTerrainMs = (tt1 - tt0) * toMs;
            _perfPendingArenaMs = (ta1 - tt1) * toMs;

            long tc1 = Stopwatch.GetTimestamp();
            _audio.UpdateFrame(_session, _frameEvents, _frameFootsteps, _camera.GlobalPosition, (float)delta, alpha);
            _precip.UpdateWeather(
                _atmosphere.CurrentVisualWeather,
                _camera.GlobalPosition,
                -_camera.GlobalTransform.Basis.Z,
                _session.ViewState.SionCity,
                _atmosphere.NightFactor);
            _rig.SyncWorldEnvironment(_session.ViewState, _elapsedSeconds, (float)delta, flushTilesSync: false);
            long th0 = Stopwatch.GetTimestamp();
            if (!_showcaseConfigured)
            {
                var localP = _session.LocalContender;
                float coreRatio = localP.Grid.MaxCoreHp > 0f ? localP.Grid.CoreHp / localP.Grid.MaxCoreHp : 1f;
                _hud.ConsumeEvents(_frameEvents, _session.LocalContenderId, coreRatio, localP.MaxThermalRatio);
                _hud.SetKillCamActive(_killShotCam.IsActive);
                _hud.Sync(_session, alpha);
                SyncOutcomeAndReconnectMouseMode();
            }
            long th1 = Stopwatch.GetTimestamp();
            _perfCamMsSum += ((tt0 - tc0) + (th0 - tc1)) * toMs;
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
            if (ArenaSession.PerfEnabled)
            {
                _perfViewportGpuMs.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(PerfViewportRid));
            }

            _perfFrameCount++;
            if (_perfFrameCount >= _perfTargetFrames)
            {
                PrintPerfSummaryAndQuit();
            }
        }
        else if (awaitingInitialRemoteJoin)
        {
            EnsureMenuSionBackdrop();
            _precip.UpdateWeather(
                _atmosphere.CurrentVisualWeather,
                _camera.GlobalPosition,
                -_camera.GlobalTransform.Basis.Z,
                sionCity: null,
                _atmosphere.NightFactor);
            if (!_showcaseConfigured)
            {
                _hud.Sync(_session, alpha);
                SyncOutcomeAndReconnectMouseMode();
            }
        }
        else
        {
            if (_showcaseConfigured)
            {
                _camera.GlobalPosition = _showcaseCamPos;
                _camera.LookAt(_showcaseLookPt, Vector3.Up);
                _hud.Visible = false;
            }
            else
            {
                SyncLocalDropOrMatchResetTransition(_session.LocalContender, forceFullReset: false);
                StepKillShotCam(simRealDt, alpha);
                UpdateCamera((float)simDelta, alpha);
            }
            int excludedDroneId = _killShotCam.IsActive && _killShotCam.IsUsingDroneFeed
                ? _killShotCam.ActiveDroneId
                : -1;
            _rig.SyncFrame(
                _session,
                _elapsedSeconds,
                (float)simDelta,
                alpha,
                flushTilesSync: false,
                syncArena: true,
                syncPrecipitation: true,
                afterArenaSync: () =>
                {
                    if (!soloPaused)
                    {
                        DrainAndFanSimEvents((float)simDelta, alpha);
                        _audio.UpdateFrame(_session, _frameEvents, _frameFootsteps, _camera.GlobalPosition, (float)simDelta, alpha);
                    }
                    else if (_hamrSession?.Phase == HamrSessionPhase.SettlingWindowEnd)
                    {
                        DrainAndFanSimEvents(0f, alpha);
                        _audio.UpdateFrame(_session, _frameEvents, _frameFootsteps, _camera.GlobalPosition, realDt, alpha);
                    }
                    else
                    {
                        _frameEvents.Clear();
                        _audio.UpdateFrame(_session, _frameEvents, _frameFootsteps, _camera.GlobalPosition, realDt, alpha);
                    }
                },
                excludedDroneId: excludedDroneId);
            if (!_showcaseConfigured)
            {
                var localP = _session.LocalContender;
                float coreRatio = localP.Grid.MaxCoreHp > 0f ? localP.Grid.CoreHp / localP.Grid.MaxCoreHp : 1f;
                _hud.ConsumeEvents(_frameEvents, _session.LocalContenderId, coreRatio, localP.MaxThermalRatio);
                _hud.SetKillCamActive(_killShotCam.IsActive);
                _hud.Sync(_session, alpha);
                SyncOutcomeAndReconnectMouseMode();
            }
            if (_showcaseTargetFrames > 0)
            {
                _showcaseFrameCount++;
                if (_showcaseFireworksActive && !string.IsNullOrWhiteSpace(_showcaseFireworksCaptureDir))
                {
                    CaptureNyeFireworksMilestoneIfMatched(_showcaseFrameCount);
                }
                if (_showcaseFrameCount >= _showcaseTargetFrames)
                {
                    SaveShowcasePreviewAndQuit();
                }
            }
            else if (HasTourRun)
            {
                StepTourPoseAndCapture();
            }
            else if (_hamrSession is not null)
            {
                _hamrSession.StepProcessFrame(realDt);
            }
        }
    }

    private void StepFireworksAndNyeAutoTrigger(float realDt)
    {
        if (_fireworks is null)
        {
            return;
        }

        Vector3 listenerPos = _camera is not null && _camera.IsInsideTree()
            ? _camera.GlobalPosition
            : Vector3.Zero;

        Vector4 liveWind = _atmosphere.LiveWeatherWind;
        _fireworks.SetValleyWind(new Vector3(liveWind.X, 0f, liveWind.Z));

        if (GetActiveMapKind() != ArenaMapKind.Sion && _fireworks.IsActive)
        {
            _fireworks.StopForLifecycle();
        }

        float stepDt = _showcaseFireworksActive ? (1f / 60f) : realDt;
        _fireworks.Update(stepDt, listenerPos);

        // Poll Live Sion New Year's Eve window (Dec 31 23:55 - Jan 1 00:30 local time) once per second
        if (!IsAutomatedRun && _realElapsedSeconds - _lastNyeClockCheckRealSec >= 1.0)
        {
            _lastNyeClockCheckRealSec = _realElapsedSeconds;
            bool inNyeWindow = NyeScheduleClock.IsNewYearsEveWindow(DateTime.Now);
            if (!inNyeWindow)
            {
                _userStoppedNyeShow = false;
                if (_fireworks.IsNyeAutoShow)
                {
                    _fireworks.StopForLifecycle();
                }
            }
            else if (!_userStoppedNyeShow &&
                     GetActiveMapKind() == ArenaMapKind.Sion &&
                     IsLiveSionClockActive() &&
                     !_fireworks.IsActive)
            {
                _fireworks.StartNyeAutoShow();
            }
        }
    }

    private bool IsLiveSionClockActive()
    {
        if (_consoleWeatherOverrideActive)
        {
            return false;
        }

        if (_session is null)
        {
            return _gameSettings.DefaultWeatherMode == WeatherMode.LiveSion ||
                   _gameSettings.DefaultTimeOfDayMode == TimeOfDayMode.Live;
        }

        WeatherState weather = _session.ViewState.Weather;
        return weather.Mode == WeatherMode.LiveSion || weather.TimeOfDay == TimeOfDayMode.Live;
    }

    private void CaptureNyeFireworksMilestoneIfMatched(int frameCount)
    {
        string? fileName = frameCount switch
        {
            28 => "01_buildup_comets_lasers.png",
            78 => "02_drop_ignition_flash.png",
            106 => "03_peak_blossom_skyline.png",
            135 => "04_willow_cascade_finale.png",
            _ => null
        };
        if (fileName is null || DisplayServer.GetName() == "headless" || string.IsNullOrWhiteSpace(_showcaseFireworksCaptureDir))
        {
            return;
        }

        System.IO.Directory.CreateDirectory(_showcaseFireworksCaptureDir);
        string fullPath = System.IO.Path.Combine(_showcaseFireworksCaptureDir, fileName);
        Image? img = GetViewport().GetTexture()?.GetImage();
        if (img is null)
        {
            return;
        }

        Error err = img.SavePng(fullPath);
        double vpGpuMs = RenderingServer.ViewportGetMeasuredRenderTimeGpu(PerfViewportRid);
        double vpCpuMs = RenderingServer.ViewportGetMeasuredRenderTimeCpu(PerfViewportRid);
        GD.Print(
            $"NYE_SHOWCASE_CAPTURE[{frameCount}]: {fullPath} ({img.GetWidth()}x{img.GetHeight()}, err={err}) " +
            $"t={_fireworks.CurrentShowTimeSec:F2}s gpuMs={vpGpuMs:F2} cpuMs={vpCpuMs:F2} " +
            $"shells={_fireworks.TotalShellsBursted} lasers={_fireworks.ActiveLaserCount} " +
            $"flashes={_fireworks.ActiveFlashCount} particles={_fireworks.TotalEmittedParticles}");
    }

    private void PollLiveWeatherTelemetry(float realDt)
    {
        if (_liveWeatherProvider is null || IsAutomatedRun)
        {
            return;
        }

        string summary = _liveWeatherProvider.CurrentSummaryText;
        _settingsOverlay.SetWeatherTelemetrySummary(summary);
        _lobbyScreen.SetWeatherTelemetrySummary(summary);

        if (_consoleWeatherOverrideActive)
        {
            return;
        }

        // When hosting a ListenHost session, ServerMatchHost.StepOnce exclusively consumes
        // TryTakeUpdatedWeather so it broadcasts WeatherUpdatedEvent to remote clients cleanly.
        if ((_session is null || _session is LocalArenaSession) &&
            _liveWeatherProvider.TryTakeUpdatedWeather(out WeatherState liveUpdated))
        {
            summary = _liveWeatherProvider.CurrentSummaryText;
            _settingsOverlay.SetWeatherTelemetrySummary(summary);
            _lobbyScreen.SetWeatherTelemetrySummary(summary);

            if (_session is LocalArenaSession local)
            {
                local.SeedLiveWeatherObservation(liveUpdated);
                WeatherMode activeMode = local.LobbyState is { } soloLobby
                    ? (WeatherMode)soloLobby.SelectedWeatherMode
                    : local.ViewState.Weather.Mode;
                TimeOfDayMode activeTod = local.LobbyState is { } soloLobby2
                    ? (TimeOfDayMode)soloLobby2.SelectedTimeOfDayMode
                    : local.ViewState.Weather.TimeOfDay;
                if (local.ViewState.MapKind == ArenaMapKind.Sion && activeMode == WeatherMode.LiveSion)
                {
                    local.ApplyAuthoritativeWeather(WeatherPresets.Resolve(
                        WeatherMode.LiveSion,
                        activeTod,
                        ArenaMapKind.Sion,
                        liveUpdated));
                }
            }
            else if (_session is null && _gameSettings.DefaultWeatherMode == WeatherMode.LiveSion)
            {
                _atmosphere.SetTargetWeather(WeatherPresets.Resolve(
                    WeatherMode.LiveSion,
                    _gameSettings.DefaultTimeOfDayMode,
                    ArenaMapKind.Sion,
                    liveUpdated));
            }
        }

        // Keep live Sion solar clock synced whenever TimeOfDayMode == Live (even under preset weather)
        if (_realElapsedSeconds - _lastSolarClockSyncRealSec >= 10.0)
        {
            _lastSolarClockSyncRealSec = _realElapsedSeconds;
            if (_session is LocalArenaSession local &&
                local.ViewState.MapKind == ArenaMapKind.Sion &&
                !_showcaseConfigured)
            {
                WeatherMode activeMode = local.LobbyState is { } soloLobby
                    ? (WeatherMode)soloLobby.SelectedWeatherMode
                    : local.ViewState.Weather.Mode;
                TimeOfDayMode activeTod = local.LobbyState is { } soloLobby2
                    ? (TimeOfDayMode)soloLobby2.SelectedTimeOfDayMode
                    : local.ViewState.Weather.TimeOfDay;
                if (activeTod == TimeOfDayMode.Live)
                {
                    local.ApplyAuthoritativeWeather(WeatherPresets.Resolve(
                        activeMode,
                        TimeOfDayMode.Live,
                        ArenaMapKind.Sion,
                        _liveWeatherProvider.LatestWeather ?? local.ViewState.Weather,
                        DateTimeOffset.UtcNow));
                }
            }
            else if (_session is null && _gameSettings.DefaultTimeOfDayMode == TimeOfDayMode.Live)
            {
                _atmosphere.SetTargetWeather(ResolveEffectiveWeather(
                    _gameSettings.DefaultWeatherMode,
                    TimeOfDayMode.Live,
                    ArenaMapKind.Sion));
            }
        }
    }

    private void StepKillShotCam(float realDt, float alpha)
    {
        if (_screenMode == ClientScreenMode.InMatch && _session is not null)
        {
            _killShotCam.Step(realDt, _session, _realElapsedSeconds, alpha);
            Engine.TimeScale = _killShotCam.TargetTimeScale;
        }
        else
        {
            _killShotCam.Cancel(KillShotCamCancelReason.MenuOrPause, _realElapsedSeconds);
            Engine.TimeScale = 1.0;
        }
        _audio.SetTimeScale((float)Engine.TimeScale);
    }

    private void SaveMenuPreviewAndQuit()
    {
        double vpGpuMs = RenderingServer.ViewportGetMeasuredRenderTimeGpu(PerfViewportRid);
        if (_rig?.ClusterLod is { } clod)
        {
            int freeSlots = clod.MaxAtlasSlots - clod.ResidentPageCount;
            clod.ReadDiagnosticStreamCountsSync(out int rcgaMainCmd, out int kitMainCmd, out int cliffsMainCmd);
            GD.Print(string.Format(
                CultureInfo.InvariantCulture,
                "MENU_CLOD_STATS frames={0} cam={1} vpGpuMs={2:F2} rcgaActive={3} kitActive={4} rcgaMainCmd={5}/{6} kitMainCmd={7} cliffsMainCmd={8} kitBays={9} resident={10} pinned={11} maxSlots={12} freeSlots={13} evictions={14} pendingIo={15}",
                _menuPreviewFrames,
                _camera?.GlobalPosition ?? Vector3.Zero,
                vpGpuMs,
                clod.IsStreamActive(ClusterStreamId.CityRcga),
                clod.IsStreamActive(ClusterStreamId.CityKit),
                rcgaMainCmd,
                ClusterLodRenderer.RcgaMaxMainVisibleClusters,
                kitMainCmd,
                cliffsMainCmd,
                clod.MountedCityKitBayCount,
                clod.ResidentPageCount,
                clod.PinnedPageCount,
                clod.MaxAtlasSlots,
                freeSlots,
                clod.EvictionCount,
                clod.PendingIoCount));
        }
        if (!string.IsNullOrWhiteSpace(_menuPreviewOut) && DisplayServer.GetName() != "headless")
        {
            var img = GetViewport().GetTexture()?.GetImage();
            if (img is not null)
            {
                var err = img.SavePng(_menuPreviewOut);
                GD.Print($"MENU PREVIEW SAVED: {_menuPreviewOut} ({img.GetWidth()}x{img.GetHeight()}, err={err})");
            }
        }
        GetTree().Quit(0);
    }

    private void DrainAndFanSimEvents(float dt, float alpha)
    {
        if (_session is null)
        {
            return;
        }
        _frameEvents.Clear();
        if (_pendingRenderSimEvents.Count > 0)
        {
            _frameEvents.AddRange(_pendingRenderSimEvents);
            _pendingRenderSimEvents.Clear();
        }
        int preDrainCount = _frameEvents.Count;
        _session.DrainSimEvents(_frameEvents);
        if (_hamrHost is not null && _frameEvents.Count > preDrainCount)
        {
            _hamrHost.RecordSimEvents(_frameEvents, preDrainCount);
        }

        _frameFootsteps.Clear();
        _footsteps.StepSession(_session, dt, alpha, _frameFootsteps, ResolveLiveWalkerFootWorld);

        _arena.ConsumeEvents(_session, _frameEvents, _frameFootsteps, dt, SampleCurrentMapGroundTint);
        _fortressBreach.ConsumeEvents(_session.ViewState, _frameEvents, null, _camera.GlobalPosition, hasCam: true);
        _killShotCam.ConsumeEvents(
            _frameEvents,
            _session,
            _realElapsedSeconds,
            _gameSettings.KillShotCamEnabled && _screenMode == ClientScreenMode.InMatch,
            MeasureKillCamRayClearance);

        var local = _session.LocalContender;

        var localPos = new System.Numerics.Vector3(local.X, local.Y, local.Z);
        _camJuice.ConsumeEvents(_frameEvents, _session.LocalContenderId, localPos, _session);
        _camJuice.ConsumeFootsteps(_frameFootsteps, _session.LocalContenderId);
        OrbitalPodPhase localPodPhase = OrbitalPodPhase.Freefall;
        float camHorizSpeed = local.Speed;
        if (local.IsInDropPod)
        {
            var pods = _session.ActivePods;
            for (int i = 0; i < pods.Count; i++)
            {
                if (pods[i].PodKind == OrbitalPodKind.Contender &&
                    pods[i].ContenderId == _session.LocalContenderId)
                {
                    localPodPhase = pods[i].Phase;
                    camHorizSpeed = MathF.Sqrt(pods[i].VelX * pods[i].VelX + pods[i].VelZ * pods[i].VelZ);
                    if (pods[i].Phase == OrbitalPodPhase.RetroBurn)
                    {
                        _camJuice.ApplyOrbitalBurnRumble(1.0f);
                    }
                    break;
                }
            }
        }
        _camJuice.Update(dt, camHorizSpeed, local.Grid.Spec.IsVtol, local.IsInDropPod, localPodPhase);
    }

    private static readonly Color DesertDustTint = new(0.76f, 0.59f, 0.40f, 1.0f);

    internal Color SampleCurrentMapGroundTint(float worldX, float worldZ) =>
        _mapKind == ArenaMapKind.Sion
            ? _terrain.SampleGroundTint(worldX, worldZ)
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
        static double Percentile(List<double> v, double p)
        {
            if (v.Count == 0) return 0;
            var sorted = new List<double>(v);
            sorted.Sort();
            int idx = Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1);
            return sorted[idx];
        }
        static double P95(List<double> v) => Percentile(v, 0.95);
        static double P99(List<double> v) => Percentile(v, 0.99);
        static double MaxVal(List<double> v)
        {
            double m = 0;
            foreach (double x in v) if (x > m) m = x;
            return m;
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
        var steadyFrameMs = new List<double>(steadyCount);
        for (int i = 10; i < _perfFrameMs.Count; i++)
        {
            double fm = _perfFrameMs[i];
            steadyMs += fm;
            steadyFrameMs.Add(fm);
        }
        int steadyPhysCount = Math.Max(0, _perfPhysicsStepMs.Count - 10);
        var steadyPhysMs = new List<double>(steadyPhysCount);
        for (int i = 10; i < _perfPhysicsStepMs.Count; i++)
        {
            steadyPhysMs.Add(_perfPhysicsStepMs[i]);
        }
        double steadyAvgMs = steadyCount > 0 ? steadyMs / steadyCount : 0;
        double steadyFps = steadyAvgMs > 0 ? 1000.0 / steadyAvgMs : 0;
        static double P50(List<double> v) => Percentile(v, 0.50);

        GD.Print("=== PERF BENCHMARK SUMMARY ===");
        double physicsStepsPerFrame = (double)_perfPhysicsTicks / Math.Max(1, _perfFrameMs.Count);
        GD.Print($"Frames={_perfFrameMs.Count} PhysicsTicks={_perfPhysicsTicks} PhysicsSteps/frame={physicsStepsPerFrame:F2} AvgFPS={fps:F2} SteadyFPS(10..{_perfFrameMs.Count - 1})={steadyFps:F2} EngineFPS={Engine.GetFramesPerSecond():F1}");
        GD.Print($"frameMs(cold 0..{_perfFrameMs.Count - 1}): avg={Avg(_perfFrameMs):F2} p50={P50(_perfFrameMs):F2} p95={P95(_perfFrameMs):F2} p99={P99(_perfFrameMs):F2} max={MaxVal(_perfFrameMs):F2}");
        if (steadyFrameMs.Count > 0)
        {
            GD.Print($"frameMs(steady 10..{_perfFrameMs.Count - 1}): avg={steadyAvgMs:F2} p50={P50(steadyFrameMs):F2} p95={P95(steadyFrameMs):F2} p99={P99(steadyFrameMs):F2} max={MaxVal(steadyFrameMs):F2}");
        }
        GD.Print($"physicsStepMs/frame(cold 0..{_perfPhysicsStepMs.Count - 1}): avg={Avg(_perfPhysicsStepMs):F2} p95={P95(_perfPhysicsStepMs):F2} p99={P99(_perfPhysicsStepMs):F2} max={MaxVal(_perfPhysicsStepMs):F2}");
        if (steadyPhysMs.Count > 0)
        {
            GD.Print($"physicsStepMs/frame(steady 10..{_perfPhysicsStepMs.Count - 1}): avg={Avg(steadyPhysMs):F2} p50={P50(steadyPhysMs):F2} p95={P95(steadyPhysMs):F2} p99={P99(steadyPhysMs):F2} max={MaxVal(steadyPhysMs):F2}");
        }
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
        GD.Print($"StepBreakdownMs/tick: ring={ArenaSession.PerfRingMs / ticks:F2} nav={ArenaSession.PerfNavMs / ticks:F2} ai={ArenaSession.PerfAiMs / ticks:F2} drive={ArenaSession.PerfDriveMs / ticks:F2} world={ArenaSession.PerfWorldMs / ticks:F2} sync={ArenaSession.PerfBodySyncMs / ticks:F2} detect={ArenaSession.PerfDetectMs / ticks:F2} weapons={ArenaSession.PerfWeaponsMs / ticks:F2} drones={ArenaSession.PerfDronesMs / ticks:F2}");
        GD.Print($"CombatProbes: syncDamageHeatMsTotal={VehicleVisualInstance.PerfDamageHeatMs:F2} matDups={VehicleVisualInstance.PerfMaterialDupCount} bakeTileMsTotal={TerrainRenderer.PerfBakeTileMs:F2} bakeTileCalls={TerrainRenderer.PerfBakeTileCalls} debrisActive={_arena.Debris.ActiveCount} gpuSparksEmitted={_arena.GpuSparks.TotalEmittedCount} volEmitters={_arena.Volumetrics.ActiveEmitterCount} volImpulses={_arena.Volumetrics.ActiveImpulseCount} flashLightsPeak={_arena.Particles.PeakFlashLightCount} tracers={_session?.ViewState.Tracers.Count ?? 0}");
        if (_atmosphere.GroundCoverEffect is { } gcFx)
        {
            GD.Print($"Cut13f3bGroundCoverGpuMs: total={gcFx.LastTotalGpuMs:F3} cull={gcFx.LastCullGpuMs:F3} draw={gcFx.LastDrawGpuMs:F3} active={gcFx.GroundCoverActive}");
        }
        if (_atmosphere.VolumetricEffect is { } volFx)
        {
            Rid vpRid = PerfViewportRid;
            double vpGpuMs = RenderingServer.ViewportGetMeasuredRenderTimeGpu(vpRid);
            double vpCpuMs = RenderingServer.ViewportGetMeasuredRenderTimeCpu(vpRid);
            GD.Print($"Cut10bGpuMs: total={volFx.LastTotalGpuMs:F3} flow={volFx.LastFlowGpuMs:F3} mboit={volFx.LastMboitGpuMs:F3} cull={volFx.LastCullGpuMs:F3} march={volFx.LastMarchGpuMs:F3} clouds={volFx.LastCloudGpuMs:F3} godrays={volFx.LastGodrayGpuMs:F3} comp={volFx.LastCompGpuMs:F3} marchSize={volFx.LastMarchSize.X}x{volFx.LastMarchSize.Y} cloudSize={volFx.LastCloudSize.X}x{volFx.LastCloudSize.Y} maxSteps={volFx.CurrentMaxSteps} maxIter={volFx.CurrentMaxIter} vfxRes={_graphicsSettings.VfxResolution} volSamples={_graphicsSettings.VolumetricSamples} viewportGpuMs={vpGpuMs:F2} viewportCpuMs={vpCpuMs:F2}");
            if (_perfViewportGpuMs.Count > 10)
            {
                var steadyGpu = new List<double>(_perfViewportGpuMs.Count - 10);
                for (int i = 10; i < _perfViewportGpuMs.Count; i++) steadyGpu.Add(_perfViewportGpuMs[i]);
                steadyGpu.Sort();
                double gpuP50 = steadyGpu[(int)Math.Clamp(Math.Floor(steadyGpu.Count * 0.50), 0, steadyGpu.Count - 1)];
                double gpuP95 = steadyGpu[(int)Math.Clamp(Math.Ceiling(steadyGpu.Count * 0.95) - 1, 0, steadyGpu.Count - 1)];
                double gpuMax = steadyGpu[^1];
                GD.Print($"viewportGpuMsTimeline(10..{_perfViewportGpuMs.Count - 1}): avg={Avg(steadyGpu):F2} p50={gpuP50:F2} p95={gpuP95:F2} max={gpuMax:F2}");
            }
        }
        if (_hud?.HbCanvas is { } hb)
        {
            GD.Print($"HbGpuHud: drawCalls={hb.LastDrawCallCount} quads={hb.LastQuadCount} gpuMs={hb.LastHbGpuMs:F4}");
        }
        if (_session is not null)
        {
            var net = _session.ConnectionStatus;
            uint snapSeq = _session is RemoteArenaSession remote ? remote.LastSnapshotSeq : 0u;
            GD.Print($"NetStatus: mode={net.Mode} connected={net.Connected} localSlot={_session.LocalContenderId} pingMs={net.PingMs} humans={net.ConnectedHumans}/{net.MaxHumans} snapshotSeq={snapSeq} label='{net.StateLabel}'");
        }
        if (_mapKind == ArenaMapKind.Sion)
        {
            GD.Print($"SionMap: terrainTiles={_terrain.BakedTileCount} gpuScarSlots={_terrain.ActiveGpuScarSlots} ({_terrain.DebugBatchSummary}) bldgTiles={_worldCity.BuildingTileCount} rcga={_worldCity.ActiveLod1TileCount} kit={_worldCity.ActiveKitTileCount} culled={_worldCity.CulledTileCount} cityRebuilds={_worldCity.TileRebuilds} cityUploads={_worldCity.StagedUploadCount} cityMaxUploadMs={_worldCity.MaxSingleUploadMs:F2} streetUploads={_streets.StagedUploadCount} waterChunks={_sionWater.ChunkCount} waterTris={_sionWater.TriangleCount} waterWakes={_sionWater.ActiveWakeCount}");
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
        if (_killShotCam.IsActive)
        {
            var (frozenX, frozenY, frozenZ) = _hasLastNormalAim
                ? _lastNormalAim
                : (local.X + MathF.Sin(_cameraYaw) * 40f, local.Y, local.Z + MathF.Cos(_cameraYaw) * 40f);
            return new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: frozenX,
                AimWorldZ: frozenZ,
                Fire: false,
                InteractPickup: false,
                Brake: false,
                AimWorldY: frozenY,
                VerticalThrottle: 0f);
        }

        var (aimX, aimY, aimZ) = inPod
            ? (local.X + MathF.Sin(_cameraYaw) * 120f, local.Y - 40f, local.Z + MathF.Cos(_cameraYaw) * 120f)
            : ComputeCenterScreenAim();

        if (_debugConsole is { IsOpen: true } || _freeCamActive || _thingUi.IsTextInputFocused || _hud.IsUiTextInputFocused || _settingsOverlay.IsTextInputFocused || local.WaitingForRespawn)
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
        if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.MoveForward)) throttle += 1f;
        if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.MoveBack)) throttle -= 1f;

        float steer = 0f;
        if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.SteerRight)) steer += 1f;
        if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.SteerLeft)) steer -= 1f;

        bool isVtol = !inPod && local.Grid.Spec.IsVtol;
        float verticalThrottle = 0f;
        if (!inPod)
        {
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.VtolAscend)) verticalThrottle += 1f;
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.VtolDescend)) verticalThrottle -= 1f;
        }

        bool brake = !inPod && (isVtol
            ? IsVtolSafeBrakePressed()
            : GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.Brake));
        if (!inPod && ContenderScramble.IsScrambleCommanded(local.Grid.Spec, verticalThrottle, throttle, steer))
        {
            brake = false;
        }
        bool pointerOnHud = Input.MouseMode != Input.MouseModeEnum.Captured &&
                            (_hud.NetworkPanelOpen || _hud.ScoreboardOpen || _hud.ShouldSuppressWorldFire || _hud.IsPointerOverInteractiveHud(GetViewport().GetMousePosition()));
        byte fireGroupMask = 0;
        if (!inPod && !pointerOnHud)
        {
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.FireGroup1)) fireGroupMask |= 1 << 0;
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.FireGroup2)) fireGroupMask |= 1 << 1;
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.FireGroup3)) fireGroupMask |= 1 << 2;
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.FireGroup4)) fireGroupMask |= 1 << 3;
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.FireGroup5)) fireGroupMask |= 1 << 4;
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.FireGroup6)) fireGroupMask |= 1 << 5;
            if (GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.AlphaStrike)) fireGroupMask |= WeaponGroupRules.AlphaStrikeBit;
        }
        bool fire = fireGroupMask != 0;

        bool interactHold = !inPod && !pointerOnHud && GodotInputMapper.IsActionPressed(_inputBindings, InputActionId.Interact);
        int hoveredDropId = !inPod ? _hud.HoveredInteractableDropId : 0;
        ushort explicitDropId = hoveredDropId > 0 && hoveredDropId <= ushort.MaxValue
            ? (ushort)hoveredDropId
            : (ushort)0;

        var kbInput = new PlayerInput(
            Throttle: throttle,
            Steer: steer,
            AimWorldX: aimX,
            AimWorldZ: aimZ,
            Fire: fire,
            InteractPickup: !inPod && _interactQueued,
            Brake: brake,
            AimWorldY: aimY,
            VerticalThrottle: verticalThrottle,
            FireGroupMask: fireGroupMask,
            TargetOp: !inPod ? _pendingTargetOp : TargetSelectionOp.None,
            TargetOpSeq: (!inPod && _pendingTargetOp != TargetSelectionOp.None) ? _clientTargetOpSeq : (byte)0,
            ExplicitTargetStableId: !inPod ? _pendingExplicitTargetStableId : (ushort)0,
            InteractHold: interactHold,
            UseRepairPatch: !inPod && _useRepairPatchQueued,
            ExplicitDropId: explicitDropId,
            UseRepairSeq: (!inPod && (_useRepairPatchQueued || _useNanokitQueued)) ? _clientUseRepairSeq : (byte)0,
            UseNanokit: !inPod && _useNanokitQueued);

        var merged = GamepadControllerState.ComputeMergedCombatInput(in kbInput, in _latestPadCombat, local.Grid.Spec, inPod);
        if (!inPod && local.IsGroundedActive && (merged.UseRepairPatch || merged.UseNanokit))
        {
            byte seq = merged.UseRepairSeq != 0 ? merged.UseRepairSeq : _clientUseRepairSeq;
            if (seq != _lastRepairFailToastSeq)
            {
                FieldRepairKind kind = merged.UseNanokit ? FieldRepairKind.InstantCoreKit : FieldRepairKind.SlowPatch;
                if (MatchState.GetRepairAttemptFailureReason(local, kind, merged.Throttle, merged.VerticalThrottle) is { } failReason)
                {
                    _hud?.ShowRepairToast(failReason, new Color(0.95f, 0.72f, 0.25f), 1.4f);
                    _lastRepairFailToastSeq = seq;
                }
            }
        }
        return merged;
    }

    private void ReleaseGamepadSyntheticMouseButtonsSafe()
    {
        if (_gamepadState.IsSyntheticLeftButtonHeld || _gamepadState.IsSyntheticRightButtonHeld)
        {
            _hud?.CancelDrag();
            _gamepadDriver.ReleaseSyntheticMouseButtons(_gamepadState);
        }
    }

    private void StepGamepad(float realDt)
    {
        if (_gamepadDriver is null)
        {
            return;
        }

        _gamepadDriver.TickWarpEcho(realDt);
        _latestPadRaw = _gamepadDriver.PollRawSnapshot();

        bool isUiCursorMode = _session is null
            || _screenMode != ClientScreenMode.InMatch
            || _hud.GarageExpanded
            || _hud.NetworkPanelOpen
            || _hud.ScoreboardOpen;

        if (isUiCursorMode)
        {
            _latestPadCombat = default;
            bool isCapturingControls =
                (_screenMode == ClientScreenMode.Settings && _settingsOverlay.IsCapturingInput) ||
                (_screenMode == ClientScreenMode.PauseOverlay && _mainMenu.IsCapturingInput);
            if (isCapturingControls)
            {
                _wasCapturingControls = true;
                _gamepadState.SyncRawButtonsWithoutEdges(in _latestPadRaw);
                _gamepadDriver.UpdateReticleVisual(false, 0f, 0f, false);
                return;
            }
            if (_wasCapturingControls)
            {
                _wasCapturingControls = false;
                _gamepadState.SyncRawButtonsWithoutEdges(in _latestPadRaw);
            }
            Viewport? vp = GetViewport();
            Vector2 vpSize = vp is not null ? vp.GetVisibleRect().Size : new Vector2(1280f, 720f);
            Vector2 curMouse = vp is not null ? vp.GetMousePosition() : vpSize * 0.5f;
            GamepadUiCursorStep uiStep = _gamepadState.StepUiCursor(
                in _latestPadRaw, realDt, vpSize.X, vpSize.Y, curMouse.X, curMouse.Y, _inputBindings);

            _hud.SetUsingGamepadPrompts(_gamepadState.UsingGamepadPrompts);
            if (vp is not null)
            {
                _gamepadDriver.DispatchUiStep(vp, in uiStep, _gamepadState);
            }

            if (uiStep.EscapeOrBlurPressed)
            {
                if (_screenMode == ClientScreenMode.Settings && _settingsOverlay.IsCapturingInput)
                {
                    _gamepadDriver.DispatchSyntheticEscape();
                }
                else if (_thingUi.IsTextInputFocused ||
                         _hud.IsUiTextInputFocused ||
                         _settingsOverlay.IsTextInputFocused ||
                         _mainMenu.IsTextInputFocused ||
                         _serverBrowser.IsTextInputFocused ||
                         _lobbyScreen.IsTextInputFocused)
                {
                    _thingUi.ClearFocus();
                }
                else
                {
                    _gamepadDriver.DispatchSyntheticEscape();
                }
            }

            if (uiStep.ToggleGaragePressed &&
                _session is not null &&
                _screenMode == ClientScreenMode.InMatch &&
                !_hud.NetworkPanelOpen)
            {
                _hud.ToggleGarage();
                SyncMouseMode();
                ReleaseGamepadSyntheticMouseButtonsSafe();
            }

            if (uiStep.PausePressed)
            {
                if (_screenMode == ClientScreenMode.PauseOverlay)
                {
                    SetScreenMode(ClientScreenMode.InMatch);
                }
                else if (_screenMode == ClientScreenMode.Settings)
                {
                    CloseSettings();
                }
                else if (_screenMode == ClientScreenMode.InMatch)
                {
                    if (_hud.ScoreboardOpen)
                    {
                        _hud.SetScoreboardOpen(false);
                        SyncMouseMode();
                    }
                    else if (_hud.NetworkPanelOpen)
                    {
                        _hud.SetNetworkPanelOpen(false);
                        SyncMouseMode();
                    }
                    else if (_hud.GarageExpanded)
                    {
                        _hud.ToggleGarage();
                        SyncMouseMode();
                    }
                    else
                    {
                        SetScreenMode(ClientScreenMode.PauseOverlay);
                    }
                }
                ReleaseGamepadSyntheticMouseButtonsSafe();
            }

            _gamepadDriver.UpdateReticleVisual(
                _gamepadState.VirtualCursorVisible,
                _gamepadState.CursorX,
                _gamepadState.CursorY,
                _gamepadState.IsSyntheticLeftButtonHeld);
            return;
        }

        ReleaseGamepadSyntheticMouseButtonsSafe();

        _latestPadCombat = _gamepadState.StepCombat(in _latestPadRaw, realDt, _opticalZoom.SensitivityScale, _inputBindings);
        _gamepadDriver.UpdateReticleVisual(false, 0f, 0f, false);
        _hud.SetUsingGamepadPrompts(_gamepadState.UsingGamepadPrompts);

        if (_latestPadCombat.Edges.CancelKillCam &&
            _killShotCam.NotifyPlayerInput(KillCamInputKind.KeyOrButton, 0f, _realElapsedSeconds))
        {
            Engine.TimeScale = 1.0;
            _audio.SetTimeScale(1.0f);
            _hud.SetKillCamActive(false);
        }

        bool combatTextFocused = _thingUi.IsTextInputFocused ||
                                 _hud.IsUiTextInputFocused ||
                                 _settingsOverlay.IsTextInputFocused;
        if (!_killShotCam.IsActive &&
            !combatTextFocused &&
            (_latestPadCombat.AimDeltaYawRad != 0f || _latestPadCombat.AimDeltaPitchRad != 0f))
        {
            _cameraYaw += _latestPadCombat.AimDeltaYawRad;
            _cameraPitch = Math.Clamp(
                _cameraPitch + _latestPadCombat.AimDeltaPitchRad,
                Mathf.DegToRad(-78f),
                Mathf.DegToRad(62f));
        }

        if (!combatTextFocused && _latestPadCombat.Edges.HasAny)
        {
            var local = _session?.LocalContender;
            bool inPod = local is not null && local.IsInDropPod;
            if (_latestPadCombat.Edges.Interact && _session is not null)
            {
                bool isSoloPostMatch = _session.ConnectionStatus.Mode != NetworkMode.RemoteClient &&
                    (_session.LocalOutcome == ClientMatchOutcome.Victory ||
                     _session.LocalOutcome == ClientMatchOutcome.Defeat);
                if (isSoloPostMatch)
                {
                    RequestRematchOrResetForHamr();
                }
                else if (!inPod)
                {
                    _interactQueued = true;
                }
            }

            if ((_latestPadCombat.Edges.UseRepairPatch || _latestPadCombat.Edges.UseNanokit) && !inPod)
            {
                if (_latestPadCombat.Edges.UseRepairPatch) _useRepairPatchQueued = true;
                if (_latestPadCombat.Edges.UseNanokit) _useNanokitQueued = true;
                _clientUseRepairSeq = _clientUseRepairSeq == byte.MaxValue ? (byte)1 : (byte)(_clientUseRepairSeq + 1);
            }

            if (_latestPadCombat.Edges.OpticalZoom &&
                local is not null &&
                local.Alive &&
                !inPod &&
                !local.WaitingForRespawn &&
                local.Lifecycle == ContenderLifecycle.Active &&
                !_killShotCam.IsActive &&
                !IsSoloSimulationPaused)
            {
                _opticalZoom.CycleNext();
            }

            if (_latestPadCombat.Edges.CameraZoomCycle)
            {
                _cameraZoom = GamepadControllerState.NextCameraZoom(_cameraZoom);
            }

            if (_latestPadCombat.Edges.TargetOp != TargetSelectionOp.None && !inPod)
            {
                if (_latestPadCombat.Edges.TargetLockPreferReticle)
                {
                    ushort reticleId = PickVisibleTargetUnderCameraReticle();
                    if (reticleId != 0)
                    {
                        _pendingTargetOp = TargetSelectionOp.SelectUnderReticle;
                        _clientTargetOpSeq = (byte)((_clientTargetOpSeq % 31) + 1);
                        _pendingExplicitTargetStableId = reticleId;
                    }
                    else
                    {
                        QueueTargetOp(TargetSelectionOp.SelectNearest);
                    }
                }
                else
                {
                    QueueTargetOp(_latestPadCombat.Edges.TargetOp);
                }
            }

            if (_latestPadCombat.Edges.ToggleGarage)
            {
                _hud.ToggleGarage();
                SyncMouseMode();
            }

            if (_latestPadCombat.Edges.Pause)
            {
                SetScreenMode(ClientScreenMode.PauseOverlay);
            }
        }
    }

    private void QueueTargetOp(TargetSelectionOp op)
    {
        _pendingTargetOp = op;
        _clientTargetOpSeq = (byte)((_clientTargetOpSeq % 31) + 1);
        _pendingExplicitTargetStableId = op == TargetSelectionOp.SelectUnderReticle
            ? PickVisibleTargetUnderCameraReticle()
            : (ushort)0;
    }

    private ushort PickVisibleTargetUnderCameraReticle()
    {
        if (_session is null || _camera is null)
        {
            return 0;
        }
        var local = _session.LocalContender;
        if (!local.Alive || local.IsInDropPod)
        {
            return 0;
        }

        _reticleDetectionScratch.ClearContenderContacts();
        var contenders = _session.ViewState.Contenders;
        for (int i = 0; i < contenders.Count; i++)
        {
            int cId = contenders[i].Id;
            if (_session.IsContenderVisible(cId) &&
                _session.TryGetLocalContenderContact(cId, out var cMem) &&
                cMem.VisibleToPlayer)
            {
                _reticleDetectionScratch.GetOrCreateContenderContactRef(cId).VisibleToPlayer = true;
            }
        }
        _reticleDetectionScratch.ClearSpectatorContacts();
        var specs = _session.ViewState.Spectators.Spectators;
        for (int i = 0; i < specs.Count; i++)
        {
            int sId = specs[i].Id;
            if (_session.IsSpectatorVisible(sId) &&
                _session.TryGetLocalSpectatorContact(sId, out var sMem) &&
                sMem.VisibleToPlayer)
            {
                _reticleDetectionScratch.GetOrCreateSpectatorContactRef(sId).VisibleToPlayer = true;
            }
        }

        Vector3 camPos = _hasBaseCamPose ? _baseCamPos : _camera.GlobalPosition;
        Vector3 camDir = _hasBaseCamPose ? _baseLookDir : -_camera.GlobalTransform.Basis.Z;
        ulong pick = TargetSelector.SelectUnderReticle(
            _session.ViewState,
            _session.LocalContenderId,
            _reticleDetectionScratch,
            new System.Numerics.Vector3(camPos.X, camPos.Y, camPos.Z),
            new System.Numerics.Vector3(camDir.X, camDir.Y, camDir.Z));
        return pick <= ushort.MaxValue ? (ushort)pick : (ushort)0;
    }

    private bool IsVtolSafeBrakePressed()
    {
        var up0 = _inputBindings.GetPrimary(InputActionId.VtolAscend);
        var up1 = _inputBindings.GetSecondary(InputActionId.VtolAscend);
        var dn0 = _inputBindings.GetPrimary(InputActionId.VtolDescend);
        var dn1 = _inputBindings.GetSecondary(InputActionId.VtolDescend);

        for (int slot = 0; slot < 2; slot++)
        {
            var code = _inputBindings.GetSlot(InputActionId.Brake, slot);
            if (code.IsEmpty || code == up0 || code == up1 || code == dn0 || code == dn1)
            {
                continue;
            }
            if (GodotInputMapper.IsCodePressed(code))
            {
                return true;
            }
        }
        return false;
    }

    private (float AimX, float AimY, float AimZ) ComputeCenterScreenAim()
    {
        var player = Session.LocalContender;
        if (_killShotCam.IsActive && _hasLastNormalAim)
        {
            return _lastNormalAim;
        }

        var spec = player.Grid.Spec;
        Vector2 screenSize = (_camera.GetViewport() ?? GetViewport()).GetVisibleRect().Size;
        if (screenSize.X < 2f || screenSize.Y < 2f)
        {
            var fallback = (
                player.X + MathF.Sin(_cameraYaw) * 40f,
                player.Y,
                player.Z + MathF.Cos(_cameraYaw) * 40f);
            if (!_killShotCam.IsActive)
            {
                _lastNormalAim = fallback;
                _hasLastNormalAim = true;
            }
            return fallback;
        }

        (float AimX, float AimY, float AimZ) RecordAim(float ax, float ay, float az)
        {
            var res = (ax, ay, az);
            if (!_killShotCam.IsActive)
            {
                _lastNormalAim = res;
                _hasLastNormalAim = true;
            }
            return res;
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
        float minForwardDot = spec.IsVtol
            ? MathF.Max(0.25f, spec.HalfLength * 0.25f)
            : -MathF.Max(spec.HalfWidth, spec.HalfLength) * 0.35f;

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
            return RecordAim(tx, ty, tz);
        }

        if (hasBoxHit)
        {
            return RecordAim(boxHitPt.X, boxHitPt.Y, boxHitPt.Z);
        }

        Vector3 farPt = rayOrigin + rayDir * 320f;
        return RecordAim(farPt.X, farPt.Y, farPt.Z);
    }

    private void UpdateCamera(float dt, float alpha)
    {
        if (_freeCamActive)
        {
            UpdateFreeCam(dt, GetActiveTerrainField());
            return;
        }
        var p = Session.LocalContender;
        var spec = p.Grid.Spec;
        var (posInterp, _, _) = Session.GetInterpolatedContenderPose(p.Id, alpha);

        Vector3 camRight = new(-MathF.Cos(_cameraYaw), 0f, MathF.Sin(_cameraYaw));
        Vector3 camFwdHoriz = new(MathF.Sin(_cameraYaw), 0f, MathF.Cos(_cameraYaw));

        bool allowOpticalZoom = !_killShotCam.IsActive &&
            !p.WaitingForRespawn &&
            !p.IsInDropPod &&
            p.Alive &&
            p.Lifecycle == ContenderLifecycle.Active &&
            !IsSoloSimulationPaused;
        if (_killShotCam.IsActive || p.WaitingForRespawn || !p.Alive || p.Lifecycle != ContenderLifecycle.Active)
        {
            _opticalZoom.Reset();
        }
        else
        {
            _opticalZoom.Step(dt, allowOpticalZoom);
        }

        Vector3 camPos;
        Vector3 lookDir;

        if (_killShotCam.IsActive)
        {
            _dropReticleMesh.Visible = false;
            Vector3 pivot = new(_killShotCam.AnchorPos.X, _killShotCam.AnchorPos.Y, _killShotCam.AnchorPos.Z);
            Vector3 aimTarget;
            Vector3 fallbackLookDir;

            if (_killShotCam.IsUsingDroneFeed)
            {
                camPos = new Vector3(_killShotCam.ActiveCamPos.X, _killShotCam.ActiveCamPos.Y, _killShotCam.ActiveCamPos.Z);
                aimTarget = new Vector3(_killShotCam.ActiveLookTarget.X, _killShotCam.ActiveLookTarget.Y, _killShotCam.ActiveLookTarget.Z);
                Vector3 toPivot = pivot - camPos;
                fallbackLookDir = toPivot.LengthSquared() > 1e-4f ? toPivot.Normalized() : camFwdHoriz;
            }
            else
            {
                float az = _killShotCam.OrbitAzimuthRad;
                float pitch = _killShotCam.OrbitPitchRad;
                float cosP = MathF.Cos(pitch);
                float sinP = MathF.Sin(pitch);
                fallbackLookDir = new Vector3(MathF.Sin(az) * cosP, -sinP, MathF.Cos(az) * cosP).Normalized();
                Vector3 backDir = -fallbackLookDir;

                float safeBackDist = _killShotCam.OrbitDistanceMeters;
                if (CastStaticCameraRay(pivot, backDir, safeBackDist, out float backHitDist))
                {
                    safeBackDist = MathF.Min(safeBackDist, SafeCameraPullbackDist(backHitDist));
                }

                camPos = pivot + backDir * safeBackDist;
                aimTarget = pivot + Vector3.Up * 0.65f;
            }

            float minTerrainY = Session.ViewState.Terrain.SampleHeight(camPos.X, camPos.Z) + 1.2f;
            if (camPos.Y < minTerrainY)
            {
                camPos.Y = minTerrainY;
            }

            Vector3 pivotToCam = camPos - pivot;
            float pivotToCamDist = pivotToCam.Length();
            if (pivotToCamDist > 0.05f)
            {
                Vector3 pivotToCamDir = pivotToCam / pivotToCamDist;
                if (CastStaticCameraRay(pivot, pivotToCamDir, pivotToCamDist, out float wallHitDist))
                {
                    camPos = pivot + pivotToCamDir * SafeCameraPullbackDist(wallHitDist);
                }
            }

            Vector3 toTarget = aimTarget - camPos;
            float horizSq = toTarget.X * toTarget.X + toTarget.Z * toTarget.Z;
            lookDir = (horizSq > 0.04f && toTarget.LengthSquared() > 1e-4f)
                ? toTarget.Normalized()
                : fallbackLookDir;
            Vector3 rightCandidate = lookDir.Cross(Vector3.Up);
            if (rightCandidate.LengthSquared() > 1e-4f)
            {
                camRight = rightCandidate.Normalized();
            }
        }
        else if (p.WaitingForRespawn)
        {
            _dropReticleMesh.Visible = false;
            float scx = Session.ViewState.Spectators.SafeCenterX;
            float scz = Session.ViewState.Spectators.SafeCenterZ;
            float orbitRadius = MathF.Min(Session.ViewState.Spectators.SafeRadius * 0.45f, 165f);
            float orbitAngle = _elapsedSeconds * 0.14f + _cameraYaw;
            float ox = scx + MathF.Cos(orbitAngle) * orbitRadius;
            float oz = scz + MathF.Sin(orbitAngle) * orbitRadius;
            float oy = Session.ViewState.Terrain.SampleHeight(ox, oz) + 75f;
            camPos = new Vector3(ox, MathF.Max(oy, 110f), oz);
            float centerY = Session.ViewState.Terrain.SampleHeight(scx, scz) + 12f;
            lookDir = (new Vector3(scx, centerY, scz) - camPos).Normalized();
        }
        else
        {
            if (p.IsInDropPod)
            {
                // Live landing ring reticle directly under the descending pod
                float surfY = Session.ViewState.Terrain.SampleHeight(posInterp.X, posInterp.Z);
                var (nx, ny, nz) = Session.ViewState.Terrain.SampleNormal(posInterp.X, posInterp.Z);
                if (_mapKind == ArenaMapKind.Sion && Session.ViewState.SionMap is { } sm)
                {
                    if (Session.ViewState.SionCity is { } sc &&
                        sc.TryGetActiveRoofAt(posInterp.X, posInterp.Z, 1.6f, out _, out float activeRoofY) &&
                        activeRoofY > surfY && posInterp.Y >= activeRoofY - 1.0f)
                    {
                        surfY = activeRoofY;
                        nx = 0f; ny = 1f; nz = 0f;
                    }
                    else if (Session.ViewState.SionCity is null &&
                             sm.TryGetBuildingAt(posInterp.X, posInterp.Z, 1.6f, out var bldg) &&
                             bldg.RoofY > surfY && posInterp.Y >= bldg.RoofY - 1.0f)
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
            }
            else
            {
                _dropReticleMesh.Visible = false;
            }

            float targetActivePitch = _mapKind == ArenaMapKind.Sion ? Mathf.DegToRad(8f) : Mathf.DegToRad(12f);
            float zoomedBaseFovDeg = _opticalZoom.ComputeFovDeg(CameraJuiceState.BaseFovDeg);
            float fovDeg = zoomedBaseFovDeg + (_camJuice.FovOffsetDeg / _opticalZoom.CurrentMagnification) + _killShotCam.FovOffsetDeg;
            _camRigState.CameraPitchRad = _cameraPitch;
            float gearTopOffsetY = 0f;
            if (!p.IsInDropPod)
            {
                _cachedCamGearTopRefreshTimer -= MathF.Max(0f, dt);
                if (!string.Equals(_cachedCamGearChassisId, spec.Id, StringComparison.Ordinal) ||
                    _cachedCamGearTopRefreshTimer <= 0f)
                {
                    var localVis = _arena.GetContenderVisual(p.Id);
                    if (localVis is not null &&
                        string.Equals(localVis.Package.Id, spec.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        float mountedMaxY = localVis.ComputeMountedMaxY();
                        if (float.IsFinite(mountedMaxY))
                        {
                            _cachedCamGearTopOffsetY = Math.Clamp(
                                mountedMaxY - spec.HalfHeight,
                                0f,
                                MathF.Max(3.5f, spec.HalfHeight));
                        }
                        _cachedCamGearChassisId = spec.Id;
                        _cachedCamGearTopRefreshTimer = 0.25f;
                    }
                    else
                    {
                        _cachedCamGearTopOffsetY = 0f;
                        _cachedCamGearChassisId = null;
                        _cachedCamGearTopRefreshTimer = 0f;
                    }
                }
                gearTopOffsetY = _cachedCamGearTopOffsetY;
            }
            var rigInput = new FollowCameraInput(
                ContenderPos: posInterp,
                IsInDropPod: p.IsInDropPod,
                ChassisId: spec.Id,
                HalfWidth: spec.HalfWidth,
                HalfHeight: spec.HalfHeight,
                HalfLength: spec.HalfLength,
                CameraYawRad: _cameraYaw,
                CameraZoom: _cameraZoom,
                TargetActivePitchRad: targetActivePitch,
                FovDeg: fovDeg,
                Dt: dt,
                GearTopOffsetY: gearTopOffsetY,
                IsVtol: spec.IsVtol,
                IsWalker: spec.IsWalker);

            var rigPose = ClientCameraRigMath.ComputeFollowCameraPose(
                in rigInput,
                ref _camRigState,
                castStaticRay: (orig, dir, maxDist) =>
                {
                    bool hit = CastStaticCameraRay(
                        new Vector3(orig.X, orig.Y, orig.Z),
                        new Vector3(dir.X, dir.Y, dir.Z),
                        maxDist,
                        out float hitDist);
                    return (hit, hitDist);
                },
                sampleTerrainHeight: Session.ViewState.Terrain.SampleHeight);

            _cameraPitch = _camRigState.CameraPitchRad;
            camPos = new Vector3(rigPose.Position.X, rigPose.Position.Y, rigPose.Position.Z);
            lookDir = new Vector3(rigPose.LookDir.X, rigPose.LookDir.Y, rigPose.LookDir.Z);
            camRight = new Vector3(rigPose.CamRight.X, rigPose.CamRight.Y, rigPose.CamRight.Z);
            if (_hamrHost is not null &&
                _hamrHost.TryComputeCameraOverride(
                    p,
                    new System.Numerics.Vector3(posInterp.X, posInterp.Y, posInterp.Z),
                    out System.Numerics.Vector3 hamrCamPos,
                    out System.Numerics.Vector3 hamrLookDir))
            {
                camPos = new Vector3(hamrCamPos.X, hamrCamPos.Y, hamrCamPos.Z);
                lookDir = new Vector3(hamrLookDir.X, hamrLookDir.Y, hamrLookDir.Z);
                Vector3 hamrRight = lookDir.Cross(Vector3.Up);
                if (hamrRight.LengthSquared() > 1e-4f)
                {
                    camRight = hamrRight.Normalized();
                }
            }
        }

        _baseCamPos = camPos;
        _baseLookDir = lookDir;
        _hasBaseCamPose = true;

        float targetFov = _killShotCam.IsActive && _killShotCam.IsUsingDroneFeed
            ? Math.Clamp(_killShotCam.ActiveFovDeg, ClientCameraRigMath.MinFovDeg, ClientCameraRigMath.MaxFovDeg)
            : Math.Clamp(
                _opticalZoom.ComputeFovDeg(CameraJuiceState.BaseFovDeg) +
                (_camJuice.FovOffsetDeg / _opticalZoom.CurrentMagnification) +
                _killShotCam.FovOffsetDeg,
                ClientCameraRigMath.MinFovDeg,
                ClientCameraRigMath.MaxFovDeg);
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

    private float MeasureKillCamRayClearance(
        System.Numerics.Vector3 pivotNum,
        System.Numerics.Vector3 dirNum,
        float maxDist)
    {
        var pivot = new Vector3(pivotNum.X, pivotNum.Y, pivotNum.Z);
        var dir = new Vector3(dirNum.X, dirNum.Y, dirNum.Z);
        if (CastStaticCameraRay(pivot, dir, maxDist, out float hitDist))
        {
            return SafeCameraPullbackDist(hitDist);
        }
        return maxDist;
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
            var hit = Session.CastStaticWorldRayClosest(
                new System.Numerics.Vector3(castOrigin.X, castOrigin.Y, castOrigin.Z),
                new System.Numerics.Vector3(dir.X * remaining, dir.Y * remaining, dir.Z * remaining));
            if (!hit.Hit)
            {
                break;
            }

            var pt = new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z);
            float distFromOrigin = origin.DistanceTo(pt);
            if (ArenaSession.IsStaticWorldStableId(hit.StableId))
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

    private (bool Valid, bool InFront, Vector2 ScreenPos, System.Numerics.Vector3 CamLocal) ProjectWorldToHud(System.Numerics.Vector3 worldPos)
    {
        if (_camera is null || !GodotObject.IsInstanceValid(_camera) || !_camera.IsInsideTree())
        {
            return (false, false, Vector2.Zero, System.Numerics.Vector3.Zero);
        }
        var wp = new Vector3(worldPos.X, worldPos.Y, worldPos.Z);
        Transform3D camXform = _camera.GlobalTransform;
        Vector3 rel = wp - camXform.Origin;
        Basis b = camXform.Basis;
        // Godot Camera3D local axes: +X = right, +Y = up, -Z = forward
        float localRight = rel.Dot(b.X);
        float localUp = rel.Dot(b.Y);
        float localForward = -rel.Dot(b.Z);
        var camLocal = new System.Numerics.Vector3(localRight, localUp, localForward);

        if (localForward <= 0.1f)
        {
            return (true, false, Vector2.Zero, camLocal);
        }

        Vector2 sp = _camera.UnprojectPosition(wp);
        if (!float.IsFinite(sp.X) || !float.IsFinite(sp.Y))
        {
            return (true, false, Vector2.Zero, camLocal);
        }
        if (_cleanFeed is not null)
        {
            sp = _cleanFeed.MapWorldViewportToMainCanvas(sp, GetViewport().GetVisibleRect().Size);
        }
        return (true, true, sp, camLocal);
    }

    private void RegisterDebugConsoleCommands()
    {
        DebugConsoleEngine engine = _debugConsole.Engine;

        engine.Register(new DebugConsoleCommandSpec(
            "time",
            "time <0-24|night|day|dawn|dusk|golden|live>",
            "Override Sion solar time of day, or 'live' to resume clock sync.",
            HandleConsoleTimeCommand,
            ["day", "dawn", "golden", "dusk", "night", "live"]));

        engine.Register(new DebugConsoleCommandSpec(
            "weather",
            "weather <clear|fog|rain|snow|storm|live>",
            "Override weather immediately, or 'live' to resume telemetry.",
            HandleConsoleWeatherCommand,
            ["clear", "fog", "rain", "snow", "storm", "live"]));

        engine.Register(new DebugConsoleCommandSpec(
            "hud",
            "hud <on|off>",
            "Show or hide the match HUD overlay (synced with F10).",
            HandleConsoleHudCommand,
            ["on", "off"]));

        engine.Register(new DebugConsoleCommandSpec(
            "freecam",
            "freecam [on|off]",
            "Toggle free-flying camera (WASD + Space/E + Ctrl/Q, Shift 3x, wheel speed).",
            HandleConsoleFreeCamCommand,
            ["on", "off"]));

        engine.Register(new DebugConsoleCommandSpec(
            "cam",
            "cam <valere|planta|grandpont|overview|reset>",
            "Jump freecam to a curated Sion landmark or 'reset' to follow camera.",
            HandleConsoleCamPresetCommand,
            ["valere", "planta", "grandpont", "overview", "reset"]));

        engine.Register(new DebugConsoleCommandSpec(
            "fireworks",
            "fireworks <play <path>|demo|stop|status>",
            "Control the fireworks/audio bridge if registered.",
            (console, args) => DebugConsoleEngine.DispatchFireworksCommand(console, args, _fireworksConsoleBridge),
            ["play", "demo", "stop", "status"]));
    }

    private TerrainField? GetActiveTerrainField() =>
        _session?.ViewState.Terrain ?? _menuSionTerrain;

    private ArenaMapKind GetActiveMapKind() =>
        _session?.ViewState.MapKind ?? ArenaMapKind.Sion;

    private WeatherState GetBaseWeatherForConsoleOverride()
    {
        if (_consoleWeatherOverride is not null)
        {
            return _consoleWeatherOverride.Clone();
        }
        return _atmosphere.CurrentVisualWeather.Clone();
    }

    private void ApplyConsoleWeatherOverride(WeatherState next, string description)
    {
        next.Sanitize();
        _consoleWeatherOverride = next.Clone();
        _consoleWeatherOverrideActive = true;
        _atmosphere.SnapWeather(next);
        _debugConsole.Engine.Info(description);
    }

    private void ClearConsoleWeatherOverride()
    {
        _consoleWeatherOverride = null;
        _consoleWeatherOverrideActive = false;
        ArenaMapKind mapKind = GetActiveMapKind();
        WeatherState live = ResolveEffectiveWeather(
            _gameSettings.DefaultWeatherMode,
            _gameSettings.DefaultTimeOfDayMode,
            mapKind);
        _atmosphere.SnapWeather(live);
        _debugConsole.Engine.Info("Cleared console weather/time override; resumed live authority.");
    }

    private void HandleConsoleTimeCommand(DebugConsoleEngine console, IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            console.Error("Usage: time <0-24|night|day|dawn|dusk|golden|live>");
            return;
        }

        string token = args[0].Trim().ToLowerInvariant();
        if (token == "live")
        {
            ClearConsoleWeatherOverride();
            return;
        }

        WeatherState next = GetBaseWeatherForConsoleOverride();
        ArenaMapKind mapKind = GetActiveMapKind();

        if (float.TryParse(token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float hour))
        {
            if (!float.IsFinite(hour) || hour < 0f || hour > 24f)
            {
                console.Error("Hour must be between 0 and 24.");
                return;
            }
            float normalizedHour = hour % 24f;
            int wholeHour = (int)MathF.Floor(normalizedHour);
            int minute = (int)MathF.Round((normalizedHour - wholeHour) * 60f);
            if (minute >= 60)
            {
                minute = 0;
                wholeHour = (wholeHour + 1) % 24;
            }
            var now = DateTimeOffset.UtcNow;
            var syntheticUtc = new DateTimeOffset(now.Year, now.Month, now.Day, wholeHour, minute, 0, TimeSpan.Zero);
            WeatherState.ComputeSionSolarAnglesUtc(syntheticUtc, out float elevDeg, out float azDeg);
            next.SolarElevationDeg = elevDeg;
            next.SolarAzimuthDeg = azDeg;
            next.ObservedAtUtc = syntheticUtc;
            next.TimeOfDay = elevDeg < -6f
                ? TimeOfDayMode.Night
                : elevDeg < 8f
                    ? (normalizedHour < 12f ? TimeOfDayMode.Dawn : TimeOfDayMode.Dusk)
                    : TimeOfDayMode.Day;
            ApplyConsoleWeatherOverride(next, $"Time set to {wholeHour:00}:{minute:00} UTC (solar elev {elevDeg:0.0}°, az {azDeg:0.0}°).");
            return;
        }

        TimeOfDayMode tod = token switch
        {
            "day" or "noon" => TimeOfDayMode.Day,
            "dawn" or "morning" => TimeOfDayMode.Dawn,
            "golden" or "goldenhour" => TimeOfDayMode.GoldenHour,
            "dusk" or "evening" => TimeOfDayMode.Dusk,
            "night" or "midnight" => TimeOfDayMode.Night,
            _ => (TimeOfDayMode)255
        };
        if ((byte)tod == 255)
        {
            console.Error($"Unknown time '{token}'. Use 0-24, day, dawn, golden, dusk, night, or live.");
            return;
        }

        WeatherPresets.GetSolarAnglesForTimeOfDay(tod, mapKind, DateTimeOffset.UtcNow, out float presetElev, out float presetAz);
        next.TimeOfDay = tod;
        next.SolarElevationDeg = presetElev;
        next.SolarAzimuthDeg = presetAz;
        ApplyConsoleWeatherOverride(next, $"Time set to {tod} (solar elev {presetElev:0.0}°, az {presetAz:0.0}°).");
    }

    private void HandleConsoleWeatherCommand(DebugConsoleEngine console, IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            console.Error("Usage: weather <clear|fog|rain|snow|storm|live>");
            return;
        }

        string token = args[0].Trim().ToLowerInvariant();
        if (token == "live")
        {
            ClearConsoleWeatherOverride();
            return;
        }

        WeatherMode mode = token switch
        {
            "clear" => WeatherMode.Clear,
            "fog" or "overcast" => WeatherMode.OvercastFog,
            "rain" => WeatherMode.RainStorm,
            "snow" => WeatherMode.SnowSquall,
            "storm" or "stormbreak" => WeatherMode.StormBreak,
            _ => (WeatherMode)255
        };
        if ((byte)mode == 255)
        {
            console.Error($"Unknown weather '{token}'. Use clear, fog, rain, snow, storm, or live.");
            return;
        }

        WeatherState current = GetBaseWeatherForConsoleOverride();
        WeatherState resolved = WeatherPresets.Resolve(
            mode,
            current.TimeOfDay,
            GetActiveMapKind(),
            _liveWeatherProvider?.LatestWeather,
            DateTimeOffset.UtcNow);
        resolved.SolarElevationDeg = current.SolarElevationDeg;
        resolved.SolarAzimuthDeg = current.SolarAzimuthDeg;
        resolved.TimeOfDay = current.TimeOfDay;
        ApplyConsoleWeatherOverride(resolved, $"Weather set to {mode} (override active; 'weather live' to resume).");
    }

    private void HandleConsoleHudCommand(DebugConsoleEngine console, IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            console.Info($"HUD is currently {(_hudHiddenForCapture ? "off" : "on")}.");
            return;
        }

        string token = args[0].Trim().ToLowerInvariant();
        bool show = token switch
        {
            "on" or "show" or "true" or "1" => true,
            "off" or "hide" or "false" or "0" => false,
            _ => !bool.TryParse(token, out bool parsed) ? throw new ArgumentException("Usage: hud <on|off>") : parsed
        };

        _hudHiddenForCapture = !show;
        _hud.SetMatchHudActive(show);
        SyncMouseMode();
        console.Info($"HUD {(show ? "shown" : "hidden")}.");
    }

    private void HandleConsoleFreeCamCommand(DebugConsoleEngine console, IReadOnlyList<string> args)
    {
        bool targetState;
        if (args.Count == 0)
        {
            targetState = !_freeCamActive;
        }
        else
        {
            string token = args[0].Trim().ToLowerInvariant();
            targetState = token switch
            {
                "on" or "1" or "true" => true,
                "off" or "0" or "false" => false,
                _ => throw new ArgumentException("Usage: freecam [on|off]")
            };
        }

        if (targetState && !_freeCamActive)
        {
            _freeCamPos = _camera.GlobalPosition;
            Vector3 fwd = -_camera.GlobalTransform.Basis.Z;
            SetFreeCamLookAt(_freeCamPos, _freeCamPos + fwd);
        }

        _freeCamActive = targetState;
        _freeCamRmbLook = false;
        console.Info($"Freecam {(_freeCamActive ? "enabled (WASD + Space/E + Ctrl/Q, Shift 3x, mouse wheel speed)" : "disabled")}.");
    }

    private void HandleConsoleCamPresetCommand(DebugConsoleEngine console, IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            console.Error("Usage: cam <valere|planta|grandpont|overview|reset>");
            return;
        }

        string preset = args[0].Trim().ToLowerInvariant();
        if (preset == "reset")
        {
            _freeCamActive = false;
            _freeCamRmbLook = false;
            console.Info("Camera reset to normal follow/orbit mode.");
            return;
        }

        TerrainField? terrain = GetActiveTerrainField();
        float SampleY(float x, float z) => terrain is not null ? terrain.SampleHeight(x, z) : 0f;

        Vector3 pos;
        Vector3 lookAt;
        switch (preset)
        {
            case "valere":
                pos = new Vector3(65f, SampleY(65f, -145f) + 28f, -145f);
                lookAt = new Vector3(185f, 130f, -290f);
                break;
            case "planta":
                pos = new Vector3(-408f, SampleY(-408f, -76.2f) + 2.2f, -76.2f);
                lookAt = new Vector3(180f, 145f, -310f);
                break;
            case "grandpont":
                pos = new Vector3(-176.2f, SampleY(-176.2f, -331.5f) + 3.0f, -331.5f);
                lookAt = new Vector3(-190f, SampleY(-190f, -375f) + 12f, -375f);
                break;
            case "overview":
                pos = new Vector3(-440f, MathF.Max(SampleY(-440f, 120f) + 95f, 120f), 120f);
                lookAt = new Vector3(170f, 135f, -310f);
                break;
            default:
                console.Error($"Unknown cam preset '{preset}'. Use valere, planta, grandpont, overview, or reset.");
                return;
        }

        _freeCamActive = true;
        _freeCamRmbLook = false;
        SetFreeCamLookAt(pos, lookAt);
        _camera.GlobalPosition = _freeCamPos;
        _camera.GlobalRotation = new Vector3(_freeCamPitch, _freeCamYaw, 0f);
        console.Info($"Camera moved to preset '{preset}' ({_freeCamPos.X:0.0}, {_freeCamPos.Y:0.0}, {_freeCamPos.Z:0.0}).");
    }

    private void SetFreeCamLookAt(Vector3 from, Vector3 target)
    {
        _freeCamPos = from;
        Vector3 delta = target - from;
        if (delta.LengthSquared() < 1e-6f)
        {
            return;
        }
        Vector3 dir = delta.Normalized();
        _freeCamPitch = Math.Clamp(MathF.Asin(Math.Clamp(dir.Y, -0.999f, 0.999f)), -1.48f, 1.48f);
        _freeCamYaw = MathF.Atan2(-dir.X, -dir.Z);
    }

    private void UpdateFreeCam(float dt, TerrainField? terrain)
    {
        float clampedDt = float.IsFinite(dt) ? Math.Clamp(dt, 0f, 0.1f) : 0f;
        Basis basis = Basis.FromEuler(new Vector3(_freeCamPitch, _freeCamYaw, 0f), EulerOrder.Yxz);
        Vector3 forward = -basis.Z;
        Vector3 right = basis.X;

        if (!_debugConsole.IsOpen && clampedDt > 0f)
        {
            Vector3 move = Vector3.Zero;
            if (Input.IsPhysicalKeyPressed(Key.W)) move += forward;
            if (Input.IsPhysicalKeyPressed(Key.S)) move -= forward;
            if (Input.IsPhysicalKeyPressed(Key.D)) move += right;
            if (Input.IsPhysicalKeyPressed(Key.A)) move -= right;
            if (Input.IsPhysicalKeyPressed(Key.Space) || Input.IsPhysicalKeyPressed(Key.E)) move += Vector3.Up;
            if (Input.IsPhysicalKeyPressed(Key.Ctrl) || Input.IsPhysicalKeyPressed(Key.Q)) move -= Vector3.Up;

            if (move.LengthSquared() > 1e-5f)
            {
                float speed = _freeCamSpeed * (Input.IsPhysicalKeyPressed(Key.Shift) ? 3f : 1f);
                _freeCamPos += move.Normalized() * speed * clampedDt;
            }
        }

        if (terrain is not null)
        {
            float minHeight = terrain.SampleHeight(_freeCamPos.X, _freeCamPos.Z) + 1.2f;
            if (_freeCamPos.Y < minHeight)
            {
                _freeCamPos.Y = minHeight;
            }
        }

        _dropReticleMesh.Visible = false;
        _camera.Fov = 58f;
        _camera.GlobalPosition = _freeCamPos;
        _camera.GlobalBasis = basis;
    }
}
