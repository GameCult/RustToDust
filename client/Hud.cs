using System;
using System.Collections.Generic;
using System.Globalization;
using GameCult.Thing.Contract;
using Godot;
using RustToDust.Core;
using RustToDust.HbGpu;
using RustToDust.Net;
using RustToDust.ThingBridge;
using ThingNode = GameCult.Thing.Contract.Node;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Client;

public enum HitMarkerKind
{
    None = 0,
    Armor = 1,
    Core = 2,
    Kill = 3
}

/// <summary>
/// Rust to Dust industrial HUD rendered in a single Vulkan draw call via <see cref="HbGpuCanvas"/>:
/// - Top-Left: Chassis badge (DORSAL/CORONAL), Core HP bar, Speed/Alt/Alive/Kills, Safe Circle, Detection, Wave, Net, Prompt.
/// - Top-Right: Tactical Radar (Safe Circle, RadarSignature-scaled Spectator Wall, lock lines, contenders, salvage).
/// - Bottom-Left: Live clickable Aetheria Hardpoint & Heat Schematic + Cargo Salvage Rack (Tab expands Garage details).
/// - Bottom-Right: Imperial Broadcast Chyron (Weksa commentary).
/// - Center & 3D World: Crosshair + heat arc + incoming/outgoing hit feedback + squad chevrons + target boxes + offscreen arrows.
/// </summary>
public partial class Hud : CanvasLayer
{
    private static readonly Color BgDark = new(0.075f, 0.086f, 0.075f, 0.88f);
    private static readonly Color BgInner = Color.FromHtml("#1b1f1b");
    private static readonly Color BgRowHover = new(0.16f, 0.20f, 0.16f, 0.92f);
    private static readonly Color BorderCol = Color.FromHtml("#3e4638");
    private static readonly Color OliveCol = Color.FromHtml("#9bb06a");
    private static readonly Color OrangeCol = Color.FromHtml("#e08a4a");
    private static readonly Color TextLight = Color.FromHtml("#e4dfd2");
    private static readonly Color TextMuted = Color.FromHtml("#989487");
    private static readonly Color CyanCol = Color.FromHtml("#44d9e8");
    private static readonly Color AlliedCol = Color.FromHtml("#52e3a8");
    private static readonly Color GoldCol = Color.FromHtml("#e6b838");
    private static readonly Color RedCol = Color.FromHtml("#d93829");
    private static readonly Color PatronColor = Color.FromHtml("#4ba8a5");
    private static readonly Color ShadowCol = new(0.04f, 0.05f, 0.04f, 0.88f);
    private static readonly Color DropWeaponAmberCol = Color.FromHtml("#f0b840");
    private static readonly Color DropModuleSageCol = Color.FromHtml("#7de0b6");
    private static readonly Color RepairPatchCol = new(0.24f, 0.88f, 0.56f);
    private static readonly Color RepairNanokitCol = new(0.32f, 1.00f, 0.82f);
    private static readonly Color DropModuleSteelCol = new(0.68f, 0.78f, 0.86f, 1.0f);
    private const float OrbitalDropHoverRadiusPx = 42f;

    private const float HitArcDuration = 0.65f;
    private const float BorderPad = 36f;
    private const float PanelAvoidPad = 18f;
    private const float OffscreenHostileMaxDistance = 220f;
    private const int MaxOffscreenHostileArrows = 6;
    private const int MaxCargoHitRects = 16;
    private const int MaxWeaponGroupRows = 6;
    private static readonly string[] GroupDigitLabels = { "1", "2", "3", "4", "5", "6" };

    private struct IncomingHitArc
    {
        public float SourceX;
        public float SourceZ;
        public WeaponVisualClass WeaponClass;
        public float Age;
    }

    private readonly struct OffscreenMarker
    {
        public readonly System.Numerics.Vector3 CamLocal;
        public readonly float Distance;
        public readonly Color Color;
        public readonly bool IsLockedOnLocal;

        public OffscreenMarker(System.Numerics.Vector3 camLocal, float distance, Color color, bool isLockedOnLocal)
        {
            CamLocal = camLocal;
            Distance = distance;
            Color = color;
            IsLockedOnLocal = isLockedOnLocal;
        }
    }

    private readonly Func<IClientArenaSession?> _getSession;
    private readonly Action<int, string> _onEquipCargo;
    private readonly Func<float> _getCameraYaw;
    private readonly Func<System.Numerics.Vector3, (bool Valid, bool InFront, Vector2 ScreenPos, System.Numerics.Vector3 CamLocal)>? _projectWorld;
    private readonly Func<System.Numerics.Vector3>? _getCameraWorldPos;
    private readonly Func<float>? _getOpticalZoomMag;

    private ColorRect _vignetteRect = null!;
    private ShaderMaterial _vignetteMat = null!;
    private ColorRect _bottomLeftBg = null!;
    private ColorRect _radarMapRect = null!;
    private ShaderMaterial _radarMapMat = null!;
    private ImageTexture? _sionRadarTex;
    private bool _sionRadarLoadAttempted;
    private InventoryGridControl _schematic = null!;
    private HbGpuCanvas _hbCanvas = null!;

    // [F9] Interactive multiplayer link panel (Thing 2 declarative surface hosted on ThingUiLayer)
    public static readonly string NetPanelSurfaceKey = ThingKeys.SurfaceKey(ThingUiLayer.DefaultProviderId, "net_panel");
    private const string NetPanelStateSchema = "rtd.net_panel.state.v1";
    private const string NetPanelStateKey = "rtd:state:net_panel";

    private ThingUiLayer? _thingUi;
    private string _netTitleText = "MULTIPLAYER LINK  [F9]";
    private string _netModeBadgeText = "SOLO";
    private bool _netModeIsSolo = true;
    private string _netStatusText = "LOCAL SOLO SESSION";
    private int _netStatusKind; // 0=muted, 1=cyan, 2=olive, 3=orange, 4=red
    private string _netCallsign = GameSettings.DefaultCallsign;
    private string _netEndpoint = "127.0.0.1:3076";
    private string? _uiNetError;
    private string? _rpkMismatchHostKey;

    // Layout rects (logical pixels)
    private Rect2 _topLeftRect;
    private Rect2 _topRightRect;
    private Rect2 _targetPanelRect;
    private bool _targetPanelVisible;
    private Rect2 _bottomLeftRect;
    private Rect2 _schematicRect;
    private Rect2 _chyronRect;
    private Rect2 _weaponGroupsRect;
    private Rect2 _outcomeRect;
    private Rect2 _deathRecapToggleRect;
    private Rect2 _outcomePlayAgainRect;
    private Rect2 _reconnectBtnRect;
    private bool _reconnectBtnVisible;
    private bool _reconnectAvailable;
    private bool _outcomeVisible;
    private bool _deathRecapCollapsed;
    private bool _wasVictoryOutcome;
    private int _lastDeathRecapVersion = -1;
    private MatchState? _lastOutcomeState;
    private Vector2 _lastViewportSize = new(1280f, 720f);

    public bool OutcomeVisible => _outcomeVisible;
    public bool DeathRecapCollapsed => _deathRecapCollapsed;
    public Rect2 OutcomeRect => _outcomeRect;
    public Rect2 DeathRecapToggleRect => _deathRecapToggleRect;
    public Rect2 OutcomePlayAgainRect => _outcomePlayAgainRect;
    public Rect2 ReconnectBtnRect => _reconnectBtnRect;
    public bool ReconnectButtonVisible => _reconnectBtnVisible;
    internal string CachedPromptTextForTest => _cachedPromptText;

    public void ToggleDeathRecapCollapsed()
    {
        _deathRecapCollapsed = !_deathRecapCollapsed;
        _dirtyEmit = true;
    }

    // Ballistic lead pip scratch (zero GC allocs)
    private readonly Vector2[] _leadPipScreenScratch = new Vector2[WeaponGroupRules.GroupCount];
    private readonly byte[] _leadPipGroupMaskScratch = new byte[WeaponGroupRules.GroupCount];
    private string? _cachedTargetNameRaw;
    private string _cachedTargetNameUpper = string.Empty;
    private ulong _cachedTargetProfileStableId;
    private bool _cachedTargetProfileIsHuman;
    private ContenderProfile? _cachedTargetProfile;
    private string _cachedTargetBadgeLine = string.Empty;
    private string? _cachedTargetChassisRaw;
    private string _cachedTargetChassisUpper = string.Empty;

    // Pre-allocated contender label/dossier caches (0 B steady-state GC)
    private readonly string?[] _cachedContenderRawNames = new string?[MatchState.ContenderCount];
    private readonly bool[] _cachedContenderIsHuman = new bool[MatchState.ContenderCount];
    private readonly ContenderProfile?[] _cachedContenderProfiles = new ContenderProfile?[MatchState.ContenderCount];
    private readonly string[] _cachedPodLabels = new string[MatchState.ContenderCount];
    private readonly string[] _cachedTargetBadges = new string[MatchState.ContenderCount];
    private readonly string[] _cachedScoreboardNames = new string[MatchState.ContenderCount];
    private readonly string[] _cachedScoreboardTags = new string[MatchState.ContenderCount];
    private bool _contenderCachesInit;
    private bool _scoreboardOpen;

    // Weapon Groups matrix hitboxes (zero dynamic Control allocations)
    private Rect2 _wgAutoRect;
    private readonly Rect2[] _wgChainRects = new Rect2[WeaponGroupRules.GroupCount];
    private readonly Rect2[] _wgCellRects = new Rect2[MaxWeaponGroupRows * WeaponGroupRules.GroupCount];
    private readonly Rect2[] _wgRowRects = new Rect2[MaxWeaponGroupRows];
    private readonly string[] _wgRowHardpointIds = new string[MaxWeaponGroupRows];
    private readonly byte[] _wgRowMasks = new byte[MaxWeaponGroupRows];
    private int _wgRowCount;
    private string _cachedWgFooter = "LMB/RMB/MMB  4-6  G:ALPHA  •  HDR:CHAIN";

    // Cargo click hitboxes (zero Button allocations)
    private const float CargoColumnWidth = 174f;
    private readonly Rect2[] _cargoRowRects = new Rect2[MaxCargoHitRects];
    private readonly Rect2[] _cargoFitRects = new Rect2[MaxCargoHitRects];
    private int _cargoHitCount;
    private ChassisGrid? _lastCargoGrid;
    private int _selectedCargoIndex = -1;
    private int _hoveredCargoIndex = -1;
    private Vector2 _lastViewportMousePos = new(-9999f, -9999f);
    private bool _garageExpanded;

    private enum DragSourceKind : byte
    {
        None = 0,
        Cargo = 1,
        Mounted = 2,
        SchematicClickOnly = 3
    }

    private const float DragThresholdPx = 6f;
    private const string CueBoltToSlot = "BOLT TO SLOT";
    private const string CueIncompatible = "INCOMPATIBLE";
    private const string CueHardpointDestroyed = "SLOT DESTROYED — REPAIR ARMOR";
    private const string CueDropToJettison = "DROP TO JETTISON";
    private const string CueLastEngineLocked = "LAST ENGINE LOCKED";
    private const string CueKeepInRack = "KEEP IN RACK";
    private const string CueKeepMounted = "KEEP MOUNTED";

    private const float GarageDetailsFixedH = 260f;
    private const float ChyronToastHoldSec = 6.0f;
    private const float ChyronToastFadeSec = 0.8f;

    private DragSourceKind _dragKind;
    private bool _dragActive;
    private int _dragCargoIndex = -1;
    private string _dragHardpointId = string.Empty;
    private ModuleSpec? _dragModule;
    private Vector2 _dragPressPos;
    private Vector2 _dragCurrentPos;
    private string _lastDragCue = string.Empty;
    private bool _suppressFireUntilRmbRelease;
    private bool _dragStartedWithOsLmb;
    private bool _rmbSuppressStartedWithOsRmb;

    internal bool IsDraggingModule => _dragActive;
    internal string LastDragActionCue => _lastDragCue;
    internal bool ShouldSuppressWorldFire => _dragActive || _suppressFireUntilRmbRelease;
    internal Rect2 GetCargoRowRectForTest(int index) => (uint)index < (uint)_cargoHitCount ? _cargoRowRects[index] : default;

    internal Vector2 GetHardpointScreenCenterForTest(string hardpointId)
    {
        if (_schematic.TryGetHardpointLocalRect(hardpointId, out var localRect))
        {
            return _schematicRect.Position + localRect.Position + localRect.Size * 0.5f;
        }
        return default;
    }

    // Vignette & combat feedback
    private float _damagePulse;
    private float _lowCoreRatio;
    private float _overheatPulse;
    private float _vignetteTime;
    private int _vignetteWarmupFrames;
    private bool _hasPrewarmedVignette;
    private readonly IncomingHitArc[] _incomingArcs = new IncomingHitArc[8];
    private int _incomingArcCount;
    private HitMarkerKind _hitMarkerKind;
    private float _hitMarkerRemaining;
    private float _hitMarkerDuration;
    private MatchState? _lastCrosshairState;

    // Zero-GC scratch & change-detected text caches
    private readonly char[] _scratch = new char[512];
    private readonly char[] _patchChipScratch = new char[32];
    private readonly char[] _nanoChipScratch = new char[32];
    private readonly char[] _badgeScratch = new char[16];
    private readonly char[] _dropLabelScratch = new char[128];
    private readonly char[] _podTooltipLine1Scratch = new char[128];
    private readonly char[] _podTooltipLine2Scratch = new char[64];
    private readonly int[] _dropBracketIndices = new int[TacticalRadarMath.MaxDropBrackets];
    private readonly float[] _dropBracketDistSq = new float[TacticalRadarMath.MaxDropBrackets];
    private readonly List<OffscreenMarker> _offscreenHostiles = new(16);
    private static readonly Comparison<OffscreenMarker> OffscreenSortComparison = static (a, b) =>
    {
        int lockCmp = b.IsLockedOnLocal.CompareTo(a.IsLockedOnLocal);
        return lockCmp != 0 ? lockCmp : a.Distance.CompareTo(b.Distance);
    };

    private readonly List<string> _promptLines = new(3);
    private string _cachedPromptText = string.Empty;
    private int _lastPromptKey = int.MinValue;
    private bool _lastPromptPod;
    private bool _lastPromptAwaitingBarrier;

    private enum InspectorCardMode : byte
    {
        ChassisOverview = 0,
        FocusedModule = 1,
        EmptyHardpoint = 2
    }

    private struct InspectorStatRow
    {
        public string Label;
        public string Value;
        public Color ValueColor;
    }

    private struct InspectorOverviewRow
    {
        public string SlotText;
        public string NameText;
        public string StateText;
        public Color SlotColor;
        public Color NameColor;
        public Color StateColor;
    }

    private const int MaxInspectorStatRows = 8;
    private const int MaxInspectorAffixLines = 2;
    private const int MaxInspectorOverviewRows = 12;

    private InspectorCardMode _cardMode = InspectorCardMode.ChassisOverview;
    private string _cardTitle = string.Empty;
    private Color _cardTitleColor = TextLight;
    private string _cardBadge = string.Empty;
    private Color _cardBadgeColor = OliveCol;
    private string _cardSubtitle = string.Empty;
    private Color _cardSubtitleColor = TextMuted;
    private readonly InspectorStatRow[] _cardStatRows = new InspectorStatRow[MaxInspectorStatRows];
    private int _cardStatRowCount;
    private readonly string[] _cardAffixLines = new string[MaxInspectorAffixLines];
    private int _cardAffixCount;
    private readonly InspectorOverviewRow[] _cardOverviewRows = new InspectorOverviewRow[MaxInspectorOverviewRows];
    private int _cardOverviewCount;
    private readonly List<string> _cardAffixScratch = new(4);
    private readonly System.Text.StringBuilder _garageDetailsSb = new(512);
    private string _cachedGarageDetails = string.Empty;
    private string? _hoveredHardpointId;
    private int _lastGarageHash = int.MinValue;

    private BroadcastFeed? _lastBroadcastFeed;
    private long _lastChyronVersion = -1;
    private readonly string[] _chyronDisplayLines = new string[3];
    private readonly bool[] _chyronIsLatest = new bool[3];
    private readonly List<string> _chyronWrapScratch = new(8);
    private int _chyronLineCount;
    private float _chyronToastRemaining;
    private bool _chyronVisible;

    private bool _usingGamepadPrompts;
    private InputBindings? _inputBindings;
    private GameSettings? _gameSettings;
    private string _cachedMoveLabel = "WASD";
    private string _cachedInteractLabel = "E";
    private string _cachedPatchLabel = "Q";
    private string _cachedNanokitLabel = "H";
    private string _cachedGarageKeyLabel = "TAB";
    public int HoveredInteractableDropId { get; private set; }
    private string _cachedScramblePrompt = "WEDGED? HOLD [SPC] + W TO SCRAMBLE";
    private float _scrambleStallSec;
    private string _cachedOutcomeNewDrop = "[F5] New Drop";
    private string _cachedOutcomeRedeploy = "[F5] Redeploy";
    private string _cachedPlayAgainLabel = "PLAY AGAIN [F5]";

    private const string GamepadMoveLabel = "LS";
    private const string GamepadInteractLabel = "X";
    private const string GamepadGarageKeyLabel = "BACK";
    private const string GamepadWgFooter = "RT/LT/RB/UP  ALPHA:LB  •  X:CHAIN";
    private const string GamepadOutcomeNewDrop = "[X] New Drop";
    private const string GamepadOutcomeRedeploy = "[X] Redeploy";
    private const string GamepadScramblePrompt = "WEDGED? HOLD [A] + LS TO SCRAMBLE";

    private IClientArenaSession? _latestSession;
    private string? _cachedChassisName;
    private string _cachedChassisUpper = "CHASSIS";
    private bool _inputBlocked;
    private bool _killCamActive;
    private bool _dirtyEmit;
    private bool _emittedThisFrame;
    private float _repairToastRemaining;
    private float _repairShimmerRemaining;
    private string _repairToastText = string.Empty;
    private Color _repairToastColor = RepairPatchCol;
    private readonly HardpointLossTracker _hardpointLossTracker = new();
    private readonly char[] _hardpointLostToastBuf = new char[96];
    private int _hardpointLostToastLen;
    private float _hardpointLostToastRemaining;

    public event Action<string, string>? JoinRequested;
    public event Action<string>? ReplaceSavedKeyRequested;
    public event Action<int, string>? HostRequested;
    public event Action? SoloRequested;
    public event Action<bool>? NetworkPanelToggled;
    public event Action<string>? CallsignChanged;
    public event Action? PlayAgainRequested;
    public event Action? ReconnectRequested;

    public void SetReconnectAvailable(bool available)
    {
        if (_reconnectAvailable != available)
        {
            _reconnectAvailable = available;
            _dirtyEmit = true;
        }
    }

    public Hud(
        Func<IClientArenaSession?> getSession,
        Action<int, string> onEquipCargo,
        Func<float>? getCameraYaw = null,
        Func<System.Numerics.Vector3, (bool Valid, bool InFront, Vector2 ScreenPos, System.Numerics.Vector3 CamLocal)>? projectWorld = null,
        InputBindings? inputBindings = null,
        Func<System.Numerics.Vector3>? getCameraWorldPos = null,
        Func<float>? getOpticalZoomMag = null)
    {
        _getSession = getSession;
        _onEquipCargo = onEquipCargo;
        _getCameraYaw = getCameraYaw ?? (() => 0f);
        _projectWorld = projectWorld;
        _getCameraWorldPos = getCameraWorldPos;
        _getOpticalZoomMag = getOpticalZoomMag;
        Layer = 10;
        if (inputBindings is not null)
        {
            BindInputBindings(inputBindings);
        }
    }

    public void BindGameSettings(GameSettings settings)
    {
        if (ReferenceEquals(_gameSettings, settings))
        {
            return;
        }
        if (_gameSettings is not null)
        {
            _gameSettings.Changed -= OnGameSettingsChanged;
        }
        _gameSettings = settings;
        _gameSettings.Changed += OnGameSettingsChanged;
        _dirtyEmit = true;
    }

    private void OnGameSettingsChanged(GameSettings _)
    {
        _dirtyEmit = true;
    }

    public void BindInputBindings(InputBindings bindings)
    {
        if (ReferenceEquals(_inputBindings, bindings))
        {
            return;
        }
        if (_inputBindings is not null)
        {
            _inputBindings.Changed -= OnInputBindingsChanged;
        }
        _inputBindings = bindings;
        _inputBindings.Changed += OnInputBindingsChanged;
        OnInputBindingsChanged(_inputBindings);
    }

    public void SetUsingGamepadPrompts(bool usingGamepad)
    {
        if (_usingGamepadPrompts == usingGamepad)
        {
            return;
        }
        _usingGamepadPrompts = usingGamepad;
        RefreshInputLabels();
    }

    private void OnInputBindingsChanged(InputBindings bindings) => RefreshInputLabels();

    private void RefreshInputLabels()
    {
        string netKey = _inputBindings?.FormatShortLabel(InputActionId.NetworkOverlay) ?? "F9";
        if (_usingGamepadPrompts)
        {
            _cachedMoveLabel = GamepadMoveLabel;
            if (_inputBindings is { } gpBindings)
            {
                string gpInteract = gpBindings.FormatGamepadLabel(InputActionId.Interact);
                string gpPatch = gpBindings.FormatGamepadLabel(InputActionId.UseRepairPatch);
                string gpNano = gpBindings.FormatGamepadLabel(InputActionId.UseNanokit);
                string gpGarage = gpBindings.FormatGamepadLabel(InputActionId.ToggleGarage);
                string gpG1 = gpBindings.FormatGamepadLabel(InputActionId.FireGroup1);
                string gpG2 = gpBindings.FormatGamepadLabel(InputActionId.FireGroup2);
                string gpG3 = gpBindings.FormatGamepadLabel(InputActionId.FireGroup3);
                string gpAlpha = gpBindings.FormatGamepadLabel(InputActionId.AlphaStrike);
                string gpAscend = gpBindings.FormatGamepadLabel(InputActionId.VtolAscend);
                _cachedInteractLabel = gpInteract;
                _cachedPatchLabel = gpPatch;
                _cachedNanokitLabel = gpNano;
                _cachedGarageKeyLabel = gpGarage;
                _cachedWgFooter = $"{gpG1}/{gpG2}/{gpG3}  ALPHA:{gpAlpha}  •  {gpInteract}:CHAIN";
                _cachedOutcomeNewDrop = $"[{gpInteract}] New Drop";
                _cachedOutcomeRedeploy = $"[{gpInteract}] Redeploy";
                _cachedPlayAgainLabel = $"PLAY AGAIN [{gpInteract}]";
                _cachedScramblePrompt = $"WEDGED? HOLD [{gpAscend}] + LS TO SCRAMBLE";
            }
            else
            {
                _cachedInteractLabel = GamepadInteractLabel;
                _cachedPatchLabel = "GP D-UP";
                _cachedNanokitLabel = "---";
                _cachedGarageKeyLabel = GamepadGarageKeyLabel;
                _cachedWgFooter = GamepadWgFooter;
                _cachedOutcomeNewDrop = GamepadOutcomeNewDrop;
                _cachedOutcomeRedeploy = GamepadOutcomeRedeploy;
                _cachedPlayAgainLabel = "PLAY AGAIN [X]";
                _cachedScramblePrompt = GamepadScramblePrompt;
            }
        }
        else if (_inputBindings is { } bindings)
        {
            _cachedMoveLabel = FormatMoveCluster(bindings);
            _cachedInteractLabel = bindings.FormatShortLabel(InputActionId.Interact);
            _cachedPatchLabel = bindings.FormatShortLabel(InputActionId.UseRepairPatch);
            _cachedNanokitLabel = bindings.FormatShortLabel(InputActionId.UseNanokit);
            _cachedGarageKeyLabel = bindings.FormatShortLabel(InputActionId.ToggleGarage);
            string g1 = bindings.FormatShortLabel(InputActionId.FireGroup1);
            string g2 = bindings.FormatShortLabel(InputActionId.FireGroup2);
            string g3 = bindings.FormatShortLabel(InputActionId.FireGroup3);
            string g4 = bindings.FormatShortLabel(InputActionId.FireGroup4);
            string g5 = bindings.FormatShortLabel(InputActionId.FireGroup5);
            string g6 = bindings.FormatShortLabel(InputActionId.FireGroup6);
            string alpha = bindings.FormatShortLabel(InputActionId.AlphaStrike);
            string g46 = (g4 == "4" && g5 == "5" && g6 == "6") ? "4-6" : $"{g4}/{g5}/{g6}";
            _cachedWgFooter = $"{g1}/{g2}/{g3} {g46}  {alpha}:ALPHA  •  HDR:CHAIN";
            string newMatchKey = bindings.FormatShortLabel(InputActionId.NewMatch);
            _cachedOutcomeNewDrop = $"[{newMatchKey}] New Drop";
            _cachedOutcomeRedeploy = $"[{newMatchKey}] Redeploy";
            _cachedPlayAgainLabel = $"PLAY AGAIN [{newMatchKey}]";
            string scrambleKey = bindings.FormatShortLabel(InputActionId.VtolAscend);
            string fwdKey = bindings.FormatShortLabel(InputActionId.MoveForward);
            _cachedScramblePrompt = $"WEDGED? HOLD [{scrambleKey}] + {fwdKey} TO SCRAMBLE";
        }
        else
        {
            _cachedMoveLabel = "WASD";
            _cachedInteractLabel = "E";
            _cachedPatchLabel = "Q";
            _cachedNanokitLabel = "H";
            _cachedGarageKeyLabel = "TAB";
            _cachedWgFooter = "LMB/RMB/MMB  4-6  G:ALPHA  •  HDR:CHAIN";
            _cachedOutcomeNewDrop = "[F5] New Drop";
            _cachedOutcomeRedeploy = "[F5] Redeploy";
            _cachedPlayAgainLabel = "PLAY AGAIN [F5]";
            _cachedScramblePrompt = "WEDGED? HOLD [SPC] + W TO SCRAMBLE";
        }

        string nextTitle = $"MULTIPLAYER LINK  [{netKey}]";
        if (!string.Equals(_netTitleText, nextTitle, StringComparison.Ordinal))
        {
            _netTitleText = nextTitle;
            PushNetworkPanelState();
        }
        _lastPromptKey = int.MinValue;
        _lastPromptPod = false;
        _lastPromptAwaitingBarrier = false;
        _dirtyEmit = true;
    }

    public HbGpuCanvas HbCanvas => _hbCanvas;
    public bool GarageExpanded => _garageExpanded;
    public bool ScoreboardOpen => _scoreboardOpen;
    public bool NetworkPanelOpen => _thingUi?.IsSurfaceActive(NetPanelSurfaceKey) ?? false;
    public bool IsKillCamActive => _killCamActive;
    public bool IsUiTextInputFocused => _thingUi?.IsSurfaceTextInputFocused(NetPanelSurfaceKey) ?? false;
    public InventoryGridControl Schematic => _schematic;
    internal int ActiveHitArcCount => _incomingArcCount;
    internal bool HasActiveHitMarker => _hitMarkerRemaining > 0f && _hitMarkerKind != HitMarkerKind.None;
    internal HitMarkerKind ActiveHitMarkerKind => HasActiveHitMarker ? _hitMarkerKind : HitMarkerKind.None;
    internal bool IsVignetteVisible => _vignetteRect is not null && _vignetteRect.Visible;
    internal Rect2 TopLeftPanelRect => _topLeftRect;
    internal Rect2 BottomLeftPanelRect => _bottomLeftRect;
    internal Rect2 ChyronPanelRect => _chyronRect;
    internal Rect2 WeaponGroupsPanelRect => _weaponGroupsRect;
    internal int WeaponGroupRowCount => _wgRowCount;
    internal Rect2 TargetPanelRect => _targetPanelRect;
    internal bool IsTargetPanelVisible => _targetPanelVisible;
    internal Rect2 LastEngTagRect { get; private set; }
    internal float LastEngRowLeftEndX { get; private set; }
    internal Rect2 LastScrambleTagRect { get; private set; }
    internal bool LastScrambleHintEmitted { get; private set; }
    internal float LastStatsLineWidth { get; private set; }
    internal bool LastThermalLockBannerEmitted { get; private set; }
    internal int LastLeadPipCount { get; private set; }
    internal int LastDropBracketCount { get; private set; }
    internal int LastDropRadarCount { get; private set; }
    internal bool LastHoveredDropInspectVisible { get; private set; }
    internal bool LastOrbitalHoverTooltipVisible { get; private set; }
    internal TacticalRadarMode ActiveRadarMode => _gameSettings?.RadarMode ?? TacticalRadarMode.PlayerRelative;
    internal bool ShowDropBrackets => _gameSettings?.ShowDropBrackets ?? true;
    internal bool IsChyronVisible => _chyronVisible;
    internal string PromptLabelText => _cachedPromptText;
    internal string GarageDetailsText => _cachedGarageDetails;

    internal void PushTestHitArc(float sourceX, float sourceZ, WeaponVisualClass weaponClass)
    {
        if (_incomingArcCount >= _incomingArcs.Length)
        {
            for (int i = 1; i < _incomingArcs.Length; i++)
            {
                _incomingArcs[i - 1] = _incomingArcs[i];
            }
            _incomingArcCount = _incomingArcs.Length - 1;
        }
        _incomingArcs[_incomingArcCount++] = new IncomingHitArc
        {
            SourceX = sourceX,
            SourceZ = sourceZ,
            WeaponClass = weaponClass,
            Age = 0f
        };
        _dirtyEmit = true;
    }

    /// <summary>
    /// Pre-warms <c>hud_vignette.gdshader</c> for 2 cold frames with zeroed pulse parameters
    /// (fully transparent alpha=0) before combat begins.
    /// </summary>
    public void PrewarmVignette()
    {
        if (_hasPrewarmedVignette || _vignetteRect is null)
        {
            return;
        }
        _hasPrewarmedVignette = true;
        _vignetteWarmupFrames = 2;
        _vignetteMat.SetShaderParameter("damage_pulse", 0f);
        _vignetteMat.SetShaderParameter("low_core_ratio", 0f);
        _vignetteMat.SetShaderParameter("overheat_pulse", 0f);
        _vignetteMat.SetShaderParameter("time_sec", _vignetteTime);
        _vignetteRect.Visible = true;
    }

    internal void ResetFeedback()
    {
        _damagePulse = 0f;
        _lowCoreRatio = 0f;
        _overheatPulse = 0f;
        _vignetteTime = 0f;
        _vignetteWarmupFrames = 0;
        _incomingArcCount = 0;
        _hitMarkerKind = HitMarkerKind.None;
        _hitMarkerRemaining = 0f;
        _hitMarkerDuration = 0f;
        _repairToastRemaining = 0f;
        _repairShimmerRemaining = 0f;
        _repairToastText = string.Empty;
        _hardpointLostToastRemaining = 0f;
        _hardpointLostToastLen = 0;
        _hardpointLossTracker.Reset();
        _chyronToastRemaining = 0f;
        _chyronVisible = false;
        _hoveredCargoIndex = -1;
        _hoveredHardpointId = null;
        _selectedCargoIndex = -1;
        _lastViewportMousePos = new(-9999f, -9999f);
        _lastGarageHash = int.MinValue;
        CancelDrag(clearFireSuppression: true);
        if (_vignetteRect is not null)
        {
            _vignetteRect.Visible = false;
        }
        _dirtyEmit = true;
    }

    internal void SimulateCellHover(Vector2I? cell, HardpointSpec? hp) => OnSchematicHoverChanged(cell, hp);

    public override void _Notification(int what)
    {
        if (what == NotificationApplicationFocusOut || what == NotificationWMWindowFocusOut)
        {
            CancelDrag(clearFireSuppression: true);
        }
    }

    public override void _ExitTree()
    {
        if (_inputBindings is not null)
        {
            _inputBindings.Changed -= OnInputBindingsChanged;
        }
        if (_gameSettings is not null)
        {
            _gameSettings.Changed -= OnGameSettingsChanged;
        }
    }

    public override void _Ready()
    {
        Shader vigShader = GD.Load<Shader>("res://hud_vignette.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://hud_vignette.gdshader");
        _vignetteMat = new ShaderMaterial { Shader = vigShader };
        _vignetteRect = new ColorRect
        {
            Name = "HudVignette",
            Material = _vignetteMat,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false
        };
        _vignetteRect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_vignetteRect);

        // Dark backdrop under _schematic so inactive holes (e.g. Raptor) show panel BgDark instead of 3D world
        _bottomLeftBg = new ColorRect
        {
            Name = "BottomLeftBackdrop",
            Color = BgDark,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        AddChild(_bottomLeftBg);

        _schematic = new InventoryGridControl
        {
            Name = "SchematicGrid",
            ExternalHbGpuOwner = true,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(140f, 148f)
        };
        _schematic.HardpointClicked += OnHardpointClicked;
        _schematic.HoverChanged += OnSchematicHoverChanged;
        AddChild(_schematic);

        // Tactical top-down Sion minimap disc sits directly behind _hbCanvas inside _topRightRect
        Shader radarShader = GD.Load<Shader>("res://tactical_minimap.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://tactical_minimap.gdshader");
        _radarMapMat = new ShaderMaterial { Shader = radarShader };
        _radarMapMat.SetShaderParameter("bg_dark", BgDark);
        _radarMapMat.SetShaderParameter("bg_inner", BgInner);
        _radarMapMat.SetShaderParameter("border_col", BorderCol);
        _radarMapMat.SetShaderParameter("accent_col", CyanCol);
        _radarMapRect = new ColorRect
        {
            Name = "RadarMapBackdrop",
            Material = _radarMapMat,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false
        };
        AddChild(_radarMapRect);

        // Single-draw-call HarfBuzz hb-gpu overlay sits strictly ABOVE _schematic's bilinear thermal backdrop
        _hbCanvas = new HbGpuCanvas
        {
            Name = "HbGpuCanvas",
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _hbCanvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_hbCanvas);

        _lastViewportSize = GetViewportSizeSafe();
        RecomputeLayoutRects(_lastViewportSize, _latestSession);
    }

    public void BindThingUi(ThingUiLayer thingUi)
    {
        _thingUi = thingUi ?? throw new ArgumentNullException(nameof(thingUi));
        _netTitleText = $"MULTIPLAYER LINK  [{(_inputBindings?.FormatShortLabel(InputActionId.NetworkOverlay) ?? "F9")}]";

        _thingUi.RegisterSchema(
            NetPanelStateSchema,
            "title",
            "mode_badge",
            "is_solo_badge",
            "is_net_badge",
            "status_text",
            "status_muted",
            "status_cyan",
            "status_olive",
            "status_orange",
            "status_red",
            "callsign",
            "endpoint",
            "can_replace_key");

        _thingUi.RegisterSurface(BuildNetworkPanelSurface(), HandleNetworkPanelCommand, OnNetworkPanelInputBlurred);
        PushNetworkPanelState();
    }

    public void ToggleNetworkPanel() => SetNetworkPanelOpen(!NetworkPanelOpen);

    public void SetNetworkPanelOpen(bool open)
    {
        if (NetworkPanelOpen == open) return;
        if (open)
        {
            if (_thingUi is null) return;
            if (_latestSession is not null)
            {
                SyncNetworkPanelState(_latestSession.ConnectionStatus, forcePush: true);
            }
            else
            {
                PushNetworkPanelState();
            }
            _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, NetPanelSurfaceKey, isModal: false);
            _thingUi.PumpNow();
        }
        else
        {
            _thingUi?.ClearSurface(NetPanelSurfaceKey);
        }
        NetworkPanelToggled?.Invoke(open);
    }

    public void SetNetworkDefaults(string endpoint, string callsign)
    {
        bool changed = false;
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            string trimmed = endpoint.Trim();
            if (!string.Equals(_netEndpoint, trimmed, StringComparison.Ordinal))
            {
                _netEndpoint = trimmed;
                changed = true;
            }
        }
        bool editingCallsign = _thingUi is not null &&
            _thingUi.IsSurfaceTextInputFocused(NetPanelSurfaceKey) &&
            string.Equals(_thingUi.FocusedInputNodeId, "net_callsign", StringComparison.Ordinal);
        if (!editingCallsign)
        {
            string sanitized = GameSettings.SanitizeCallsign(callsign);
            if (!string.Equals(_netCallsign, sanitized, StringComparison.Ordinal))
            {
                _netCallsign = sanitized;
                changed = true;
            }
        }
        if (changed)
        {
            PushNetworkPanelState();
        }
    }

    public void SetNetworkError(string? err)
    {
        string? next = string.IsNullOrWhiteSpace(err) ? null : err;
        bool changed = !string.Equals(_uiNetError, next, StringComparison.Ordinal);
        if (next is null && _rpkMismatchHostKey is not null)
        {
            _rpkMismatchHostKey = null;
            changed = true;
        }
        if (changed)
        {
            _uiNetError = next;
            if (NetworkPanelOpen && _latestSession is not null)
            {
                SyncNetworkPanelState(_latestSession.ConnectionStatus, forcePush: true);
            }
            else
            {
                PushNetworkPanelState();
            }
        }
    }

    public void SetRpkMismatch(string? hostKey, string? message)
    {
        _rpkMismatchHostKey = string.IsNullOrWhiteSpace(hostKey) ? null : hostKey.Trim();
        _uiNetError = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        if (_latestSession is not null)
        {
            SyncNetworkPanelState(_latestSession.ConnectionStatus, forcePush: true);
        }
        else
        {
            PushNetworkPanelState();
        }
    }

    public void ToggleGarage()
    {
        CancelDrag();
        _garageExpanded = !_garageExpanded;
        if (!_garageExpanded)
        {
            _hoveredHardpointId = null;
            _hoveredCargoIndex = -1;
            _selectedCargoIndex = -1;
            _lastViewportMousePos = new(-9999f, -9999f);
        }
        _lastGarageHash = int.MinValue;
        _schematic.MouseFilter = _garageExpanded ? Control.MouseFilterEnum.Stop : Control.MouseFilterEnum.Ignore;
        _schematic.CustomMinimumSize = _garageExpanded ? new Vector2(198f, 208f) : new Vector2(140f, 148f);
        RecomputeLayoutRects(GetViewportSizeSafe(), _latestSession);
        _dirtyEmit = true;
    }

    public void ToggleScoreboard()
    {
        _scoreboardOpen = !_scoreboardOpen;
        if (_scoreboardOpen)
        {
            CancelDrag();
        }
        _dirtyEmit = true;
    }

    public void SetScoreboardOpen(bool open)
    {
        if (_scoreboardOpen == open)
        {
            return;
        }
        _scoreboardOpen = open;
        if (open)
        {
            CancelDrag();
        }
        _dirtyEmit = true;
    }

    public void SetInputBlocked(bool blocked)
    {
        _inputBlocked = blocked;
    }

    public void SetKillCamActive(bool active)
    {
        if (_killCamActive == active)
        {
            return;
        }
        _killCamActive = active;
        if (active)
        {
            CancelDrag();
        }
        if (_bottomLeftBg is not null)
        {
            _bottomLeftBg.Visible = !active;
        }
        if (_radarMapRect is not null)
        {
            _radarMapRect.Visible = !active;
        }
        if (_schematic is not null)
        {
            _schematic.Visible = !active;
        }
        _dirtyEmit = true;
    }

    public void SetMatchHudActive(bool active)
    {
        Visible = active;
        if (!active)
        {
            SetKillCamActive(false);
            SetScoreboardOpen(false);
            _inputBlocked = false;
            if (NetworkPanelOpen)
            {
                _thingUi?.ClearSurface(NetPanelSurfaceKey);
            }
            if (_garageExpanded)
            {
                ToggleGarage();
            }
            ResetFeedback();
        }
    }

    private bool IsAwaitingInitialRemoteJoin =>
        _latestSession is RemoteArenaSession { HasEverJoined: false };

    public override void _Input(InputEvent @event)
    {
        if (!Visible || _inputBlocked || NetworkPanelOpen || _scoreboardOpen || _killCamActive)
        {
            CancelDrag();
            _suppressFireUntilRmbRelease = false;
            return;
        }

        if (@event is InputEventMouseButton mbReconnect &&
            mbReconnect.Pressed &&
            mbReconnect.ButtonIndex == MouseButton.Left &&
            Input.MouseMode == Input.MouseModeEnum.Visible &&
            _reconnectBtnVisible &&
            _reconnectBtnRect.HasPoint(mbReconnect.Position))
        {
            ReconnectRequested?.Invoke();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (IsAwaitingInitialRemoteJoin)
        {
            CancelDrag();
            _suppressFireUntilRmbRelease = false;
            return;
        }

        if (@event is InputEventMouseButton rmbRel && !rmbRel.Pressed && rmbRel.ButtonIndex == MouseButton.Right)
        {
            _suppressFireUntilRmbRelease = false;
            _rmbSuppressStartedWithOsRmb = false;
        }

        if (@event is InputEventKey escEv && escEv.Pressed && !escEv.Echo && escEv.Keycode == Key.Escape &&
            _dragKind != DragSourceKind.None)
        {
            CancelDrag();
            GetViewport()?.SetInputAsHandled();
            _dirtyEmit = true;
            return;
        }

        if (@event is InputEventMouseButton mb)
        {
            if (mb.Pressed && mb.ButtonIndex == MouseButton.Left && Input.MouseMode == Input.MouseModeEnum.Visible &&
                _outcomeVisible && _deathRecapToggleRect.HasPoint(mb.Position))
            {
                ToggleDeathRecapCollapsed();
                GetViewport()?.SetInputAsHandled();
                return;
            }
            if (mb.Pressed && mb.ButtonIndex == MouseButton.Left && Input.MouseMode == Input.MouseModeEnum.Visible &&
                _outcomeVisible && !_deathRecapCollapsed && _outcomePlayAgainRect.Size.X > 0f && _outcomePlayAgainRect.HasPoint(mb.Position))
            {
                PlayAgainRequested?.Invoke();
                GetViewport()?.SetInputAsHandled();
                return;
            }
            if (mb.Pressed && mb.ButtonIndex == MouseButton.Left && Input.MouseMode == Input.MouseModeEnum.Visible && _garageExpanded)
            {
                if (TryHandleWeaponGroupsClick(mb.Position))
                {
                    GetViewport()?.SetInputAsHandled();
                    _dirtyEmit = true;
                    return;
                }

                if (_lastCargoGrid is not null &&
                    _bottomLeftRect.HasPoint(mb.Position) &&
                    !_schematic.GetGlobalRect().HasPoint(mb.Position))
                {
                    for (int i = 0; i < _cargoHitCount; i++)
                    {
                        if (_cargoFitRects[i].HasPoint(mb.Position))
                        {
                            if (i < _lastCargoGrid.Cargo.Count && CanFitAnyHardpoint(_lastCargoGrid, _lastCargoGrid.Cargo[i]))
                            {
                                AutoFitCargo(_lastCargoGrid, i);
                            }
                            GetViewport()?.SetInputAsHandled();
                            _dirtyEmit = true;
                            return;
                        }
                        if (_cargoRowRects[i].HasPoint(mb.Position) && i < _lastCargoGrid.Cargo.Count)
                        {
                            _dragKind = DragSourceKind.Cargo;
                            _dragActive = false;
                            _dragCargoIndex = i;
                            _dragHardpointId = string.Empty;
                            _dragModule = _lastCargoGrid.Cargo[i];
                            _dragPressPos = mb.Position;
                            _dragCurrentPos = mb.Position;
                            _lastDragCue = string.Empty;
                            _dragStartedWithOsLmb = Input.IsMouseButtonPressed(MouseButton.Left);
                            GetViewport()?.SetInputAsHandled();
                            return;
                        }
                    }
                }

                if (_lastCargoGrid is not null && _schematic.GetGlobalRect().HasPoint(mb.Position))
                {
                    Vector2 localPos = mb.Position - _schematic.GetGlobalRect().Position;
                    _schematic.SetHoverFromLocalPos(localPos);
                    if (_schematic.TryGetCellAt(localPos, out var cell) &&
                        _lastCargoGrid.Spec.IsActive(cell.X, cell.Y) &&
                        _schematic.GetHardpointAt(cell.X, cell.Y) is { } hp &&
                        _lastCargoGrid.GetMountedOn(hp.Id) is { } mounted)
                    {
                        _dragKind = DragSourceKind.Mounted;
                        _dragActive = false;
                        _dragCargoIndex = -1;
                        _dragHardpointId = hp.Id;
                        _dragModule = mounted.Spec;
                        _dragPressPos = mb.Position;
                        _dragCurrentPos = mb.Position;
                        _lastDragCue = string.Empty;
                        _dragStartedWithOsLmb = Input.IsMouseButtonPressed(MouseButton.Left);
                    }
                    else
                    {
                        _dragKind = DragSourceKind.SchematicClickOnly;
                        _dragActive = false;
                        _dragCargoIndex = -1;
                        _dragHardpointId = string.Empty;
                        _dragModule = null;
                        _dragPressPos = mb.Position;
                        _dragCurrentPos = mb.Position;
                        _lastDragCue = string.Empty;
                        _dragStartedWithOsLmb = Input.IsMouseButtonPressed(MouseButton.Left);
                    }
                    GetViewport()?.SetInputAsHandled();
                    return;
                }
            }
            else if (!mb.Pressed && mb.ButtonIndex == MouseButton.Left && _dragKind != DragSourceKind.None)
            {
                if (Input.MouseMode == Input.MouseModeEnum.Visible &&
                    _garageExpanded &&
                    _latestSession is { } relSession &&
                    _lastCargoGrid is not null &&
                    ReferenceEquals(_lastCargoGrid, relSession.LocalContender.Grid))
                {
                    if (_dragKind == DragSourceKind.SchematicClickOnly)
                    {
                        if (mb.Position.DistanceTo(_dragPressPos) < DragThresholdPx &&
                            _schematic.GetGlobalRect().HasPoint(mb.Position))
                        {
                            _schematic.NotifyClickAtLocalPos(mb.Position - _schematic.GetGlobalRect().Position);
                        }
                    }
                    else if (_dragKind == DragSourceKind.Cargo)
                    {
                        int idx = ResolveCargoDragIndex(_lastCargoGrid);
                        if (idx >= 0)
                        {
                            if (!_dragActive)
                            {
                                _selectedCargoIndex = (_selectedCargoIndex == idx) ? -1 : idx;
                                int effIdx = GetEffectiveSchematicCargoIndex(_lastCargoGrid);
                                _schematic.SetGrid(_lastCargoGrid, effIdx);
                                _lastGarageHash = int.MinValue;
                            }
                            else if (_schematic.GetGlobalRect().HasPoint(mb.Position))
                            {
                                Vector2 localPos = mb.Position - _schematic.GetGlobalRect().Position;
                                if (_schematic.TryGetCellAt(localPos, out var cell) &&
                                    _lastCargoGrid.Spec.IsActive(cell.X, cell.Y) &&
                                    _schematic.GetHardpointAt(cell.X, cell.Y) is { } hp &&
                                    _dragModule is not null &&
                                    _lastCargoGrid.IsHardpointOperational(hp) &&
                                    ChassisGrid.CanFit(hp, _dragModule) &&
                                    relSession.LocalContender.IsGroundedActive)
                                {
                                    _onEquipCargo(idx, hp.Id);
                                    AdjustSelectedCargoAfterRemoval(idx);
                                    _lastGarageHash = int.MinValue;
                                }
                            }
                            else if (!_bottomLeftRect.HasPoint(mb.Position))
                            {
                                TryRequestJettisonCargo(relSession, _lastCargoGrid, idx);
                            }
                        }
                    }
                    else if (_dragKind == DragSourceKind.Mounted)
                    {
                        if (!_dragActive)
                        {
                            if (_schematic.GetGlobalRect().HasPoint(mb.Position))
                            {
                                _schematic.NotifyClickAtLocalPos(mb.Position - _schematic.GetGlobalRect().Position);
                            }
                        }
                        else if (!_bottomLeftRect.HasPoint(mb.Position) &&
                                 relSession.LocalContender.IsGroundedActive &&
                                 _lastCargoGrid.CanJettisonMounted(_dragHardpointId))
                        {
                            if (relSession.RequestJettisonMounted(_dragHardpointId))
                            {
                                _lastGarageHash = int.MinValue;
                            }
                        }
                    }
                }
                CancelDrag();
                GetViewport()?.SetInputAsHandled();
                _dirtyEmit = true;
                return;
            }
            else if (mb.Pressed && mb.ButtonIndex == MouseButton.Right && Input.MouseMode == Input.MouseModeEnum.Visible)
            {
                if (_dragKind != DragSourceKind.None)
                {
                    CancelDrag();
                    _suppressFireUntilRmbRelease = true;
                    _rmbSuppressStartedWithOsRmb = Input.IsMouseButtonPressed(MouseButton.Right);
                    GetViewport()?.SetInputAsHandled();
                    _dirtyEmit = true;
                    return;
                }

                if (_garageExpanded && _latestSession is { } session && _weaponGroupsRect.HasPoint(mb.Position))
                {
                    for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
                    {
                        if (_wgChainRects[g].HasPoint(mb.Position))
                        {
                            session.RequestToggleChainFireGroup(g);
                            GetViewport()?.SetInputAsHandled();
                            _dirtyEmit = true;
                            return;
                        }
                    }
                }

                if (_garageExpanded &&
                    _latestSession is { } cargoSession &&
                    _lastCargoGrid is not null &&
                    _bottomLeftRect.HasPoint(mb.Position) &&
                    !_schematic.GetGlobalRect().HasPoint(mb.Position))
                {
                    int hitLimit = Math.Min(_cargoHitCount, _lastCargoGrid.Cargo.Count);
                    for (int i = 0; i < hitLimit; i++)
                    {
                        if (_cargoRowRects[i].HasPoint(mb.Position))
                        {
                            TryRequestJettisonCargo(cargoSession, _lastCargoGrid, i);
                            _suppressFireUntilRmbRelease = true;
                            _rmbSuppressStartedWithOsRmb = Input.IsMouseButtonPressed(MouseButton.Right);
                            GetViewport()?.SetInputAsHandled();
                            _dirtyEmit = true;
                            return;
                        }
                    }
                }
            }
        }
        else if (@event is InputEventMouseMotion mm)
        {
            if (_dragKind != DragSourceKind.None)
            {
                if (Input.MouseMode != Input.MouseModeEnum.Visible)
                {
                    CancelDrag();
                    return;
                }
                _dragCurrentPos = mm.Position;
                if (!_dragActive &&
                    (_dragKind == DragSourceKind.Cargo || _dragKind == DragSourceKind.Mounted) &&
                    mm.Position.DistanceTo(_dragPressPos) >= DragThresholdPx)
                {
                    _dragActive = true;
                    if (_lastCargoGrid is not null)
                    {
                        _schematic.SetGrid(_lastCargoGrid, GetEffectiveSchematicCargoIndex(_lastCargoGrid));
                    }
                }
                if (_dragActive)
                {
                    if (_schematic.GetGlobalRect().HasPoint(mm.Position))
                    {
                        _schematic.SetHoverFromLocalPos(mm.Position - _schematic.GetGlobalRect().Position);
                    }
                    else
                    {
                        _schematic.SetHoverFromLocalPos(new Vector2(-1f, -1f));
                    }
                    _dirtyEmit = true;
                }
            }
            else
            {
                int nextHover = (_garageExpanded && Input.MouseMode == Input.MouseModeEnum.Visible)
                    ? GetCargoHoverIndex(mm.Position)
                    : -1;
                if (GetViewport() is { } motionVp)
                {
                    _lastViewportMousePos = motionVp.GetMousePosition();
                }
                if (nextHover != _hoveredCargoIndex)
                {
                    _hoveredCargoIndex = nextHover;
                    _lastGarageHash = int.MinValue;
                    if (_lastCargoGrid is not null)
                    {
                        int effIdx = GetEffectiveSchematicCargoIndex(_lastCargoGrid);
                        _schematic.SetGrid(_lastCargoGrid, effIdx);
                    }
                    _dirtyEmit = true;
                }
            }
        }
        else if (@event is InputEventKey keyEv && keyEv.Pressed && !keyEv.Echo && _garageExpanded && _latestSession is { } wgSession)
        {
            Viewport? vp = GetViewport();
            if (vp is not null && Input.MouseMode == Input.MouseModeEnum.Visible)
            {
                Vector2 mousePos = vp.GetMousePosition();
                if (_weaponGroupsRect.HasPoint(mousePos))
                {
                    int groupIdx = keyEv.Keycode switch
                    {
                        Key.Key1 => 0,
                        Key.Key2 => 1,
                        Key.Key3 => 2,
                        Key.Key4 => 3,
                        Key.Key5 => 4,
                        Key.Key6 => 5,
                        _ => -1
                    };
                    if (groupIdx >= 0)
                    {
                        for (int r = 0; r < _wgRowCount; r++)
                        {
                            if (_wgRowRects[r].HasPoint(mousePos))
                            {
                                byte nextMask = (byte)(_wgRowMasks[r] ^ (1 << groupIdx));
                                _wgRowMasks[r] = nextMask;
                                wgSession.RequestSetWeaponGroupMask(_wgRowHardpointIds[r], nextMask);
                                GetViewport().SetInputAsHandled();
                                _dirtyEmit = true;
                                return;
                            }
                        }
                    }
                    else if (keyEv.Keycode == Key.C)
                    {
                        for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
                        {
                            if (_wgChainRects[g].HasPoint(mousePos))
                            {
                                wgSession.RequestToggleChainFireGroup(g);
                                GetViewport().SetInputAsHandled();
                                _dirtyEmit = true;
                                return;
                            }
                            for (int r = 0; r < _wgRowCount; r++)
                            {
                                if (_wgCellRects[r * WeaponGroupRules.GroupCount + g].HasPoint(mousePos))
                                {
                                    wgSession.RequestToggleChainFireGroup(g);
                                    GetViewport().SetInputAsHandled();
                                    _dirtyEmit = true;
                                    return;
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    internal bool TryHandleWeaponGroupsClick(Vector2 screenPos)
    {
        if (!_garageExpanded || _latestSession is not { } session || !_weaponGroupsRect.HasPoint(screenPos))
        {
            return false;
        }

        if (_wgAutoRect.HasPoint(screenPos))
        {
            session.RequestAutoAssignWeaponGroups();
            _dirtyEmit = true;
            return true;
        }

        for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
        {
            if (_wgChainRects[g].HasPoint(screenPos))
            {
                session.RequestToggleChainFireGroup(g);
                _dirtyEmit = true;
                return true;
            }
        }

        for (int r = 0; r < _wgRowCount; r++)
        {
            for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
            {
                if (_wgCellRects[r * WeaponGroupRules.GroupCount + g].HasPoint(screenPos))
                {
                    byte nextMask = (byte)(_wgRowMasks[r] ^ (1 << g));
                    _wgRowMasks[r] = nextMask;
                    session.RequestSetWeaponGroupMask(_wgRowHardpointIds[r], nextMask);
                    _dirtyEmit = true;
                    return true;
                }
            }
        }

        return false;
    }

    internal bool SimulateWeaponGroupCellClick(int row, int group)
    {
        if ((uint)row >= (uint)_wgRowCount || (uint)group >= WeaponGroupRules.GroupCount)
        {
            return false;
        }
        return TryHandleWeaponGroupsClick(_wgCellRects[row * WeaponGroupRules.GroupCount + group].GetCenter());
    }

    internal bool SimulateChainFireHeaderClick(int group)
    {
        if ((uint)group >= WeaponGroupRules.GroupCount)
        {
            return false;
        }
        return TryHandleWeaponGroupsClick(_wgChainRects[group].GetCenter());
    }

    internal bool SimulateAutoAssignClick() => TryHandleWeaponGroupsClick(_wgAutoRect.GetCenter());

    private bool _simulationPaused;

    public bool IsSimulationPaused => _simulationPaused;

    public void SetSimulationPaused(bool paused)
    {
        _simulationPaused = paused;
    }

    public override void _Process(double delta)
    {
        if (!Visible)
        {
            _emittedThisFrame = false;
            return;
        }

        float dt = _simulationPaused ? 0f : (float)delta;
        bool timerAdvanced = AdvanceTimers(dt);

        if (_vignetteRect is not null)
        {
            if (_damagePulse > 0f && dt > 0f)
            {
                _damagePulse = MathF.Max(0f, _damagePulse - dt * 2.4f);
                if (_damagePulse < 0.005f) _damagePulse = 0f;
            }
            bool warming = _vignetteWarmupFrames > 0;
            bool active = warming || _damagePulse >= 0.01f || _lowCoreRatio >= 0.01f || _overheatPulse >= 0.01f;
            _vignetteRect.Visible = active;
            if (active)
            {
                _vignetteTime += MathF.Max(0f, dt);
                _vignetteMat.SetShaderParameter("damage_pulse", _damagePulse);
                _vignetteMat.SetShaderParameter("low_core_ratio", _lowCoreRatio);
                _vignetteMat.SetShaderParameter("overheat_pulse", _overheatPulse);
                _vignetteMat.SetShaderParameter("time_sec", _vignetteTime);
            }
            if (warming)
            {
                _vignetteWarmupFrames--;
            }
        }
        else if (dt > 0f)
        {
            _vignetteTime += dt;
        }

        if ((_dirtyEmit || timerAdvanced) && !_emittedThisFrame && _latestSession is not null)
        {
            EmitHudFrame(_latestSession);
        }

        _emittedThisFrame = false;
        _dirtyEmit = false;
    }

    private bool AdvanceTimers(float dt)
    {
        bool dirty = false;
        if (dt > 0f && _latestSession is not null)
        {
            var player = _latestSession.LocalContender;
            bool stalling = player.IsGroundedActive &&
                            !player.Grid.Spec.IsVtol &&
                            !player.IsScrambling &&
                            MathF.Abs(player.ThrottleCmd) >= ContenderScramble.StallThrottleThreshold &&
                            player.Speed <= ContenderScramble.StallSpeedThresholdMps;
            bool wasHint = _scrambleStallSec >= ContenderScramble.StallPromptDelaySec;
            if (stalling)
            {
                _scrambleStallSec = MathF.Min(10f, _scrambleStallSec + dt);
                if (!wasHint && _scrambleStallSec >= ContenderScramble.StallPromptDelaySec)
                {
                    dirty = true;
                }
            }
            else if (_scrambleStallSec > 0f)
            {
                _scrambleStallSec = 0f;
                if (wasHint)
                {
                    dirty = true;
                }
            }
        }
        if (_incomingArcCount > 0 && dt > 0f)
        {
            int write = 0;
            for (int i = 0; i < _incomingArcCount; i++)
            {
                _incomingArcs[i].Age += dt;
                if (_incomingArcs[i].Age < HitArcDuration)
                {
                    _incomingArcs[write++] = _incomingArcs[i];
                }
            }
            _incomingArcCount = write;
            dirty = true;
        }

        if (_hitMarkerRemaining > 0f && dt > 0f)
        {
            _hitMarkerRemaining = MathF.Max(0f, _hitMarkerRemaining - dt);
            if (_hitMarkerRemaining <= 0.001f)
            {
                _hitMarkerRemaining = 0f;
                _hitMarkerKind = HitMarkerKind.None;
            }
            dirty = true;
        }

        if (_repairToastRemaining > 0f && dt > 0f)
        {
            _repairToastRemaining = MathF.Max(0f, _repairToastRemaining - dt);
            dirty = true;
        }

        if (_hardpointLostToastRemaining > 0f && dt > 0f)
        {
            _hardpointLostToastRemaining = MathF.Max(0f, _hardpointLostToastRemaining - dt);
            dirty = true;
        }

        if (_repairShimmerRemaining > 0f && dt > 0f)
        {
            _repairShimmerRemaining = MathF.Max(0f, _repairShimmerRemaining - dt);
            dirty = true;
        }

        if (_chyronToastRemaining > 0f && dt > 0f)
        {
            _chyronToastRemaining = MathF.Max(0f, _chyronToastRemaining - dt);
            bool nextVisible = _chyronToastRemaining > 0.001f && _chyronLineCount > 0;
            if (_chyronToastRemaining <= ChyronToastFadeSec || nextVisible != _chyronVisible)
            {
                dirty = true;
            }
            _chyronVisible = nextVisible;
            if (!nextVisible)
            {
                _chyronToastRemaining = 0f;
            }
        }
        else if (_chyronVisible && (_chyronToastRemaining <= 0.001f || _chyronLineCount == 0))
        {
            _chyronVisible = false;
            _chyronToastRemaining = 0f;
            dirty = true;
        }

        return dirty;
    }

    public void ShowRepairToast(string text, Color color, float durationSec = 1.4f)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        _repairToastText = text;
        _repairToastColor = color;
        _repairToastRemaining = MathF.Max(0.1f, durationSec);
        _dirtyEmit = true;
    }

    public void ConsumeEvents(
        IReadOnlyList<ISimEvent> events,
        int localContenderId,
        float localCoreHpRatio,
        float localMaxThermalRatio)
    {
        for (int i = 0; i < events.Count; i++)
        {
            switch (events[i])
            {
                case MatchResetEvent:
                    ResetFeedback();
                    break;

                case HitImpactEvent hit:
                    if (hit.TargetKind == (byte)HitTargetKind.Contender && hit.TargetId == localContenderId)
                    {
                        var wc = (WeaponVisualClass)hit.WeaponClass;
                        PushTestHitArc(hit.SourceX, hit.SourceZ, wc);
                        float pulse = wc is WeaponVisualClass.Explosive or WeaponVisualClass.RocketSalvo or WeaponVisualClass.GaussRail
                            ? 0.95f
                            : 0.62f;
                        _damagePulse = MathF.Max(_damagePulse, pulse);
                    }
                    bool targetIsVehicle = hit.TargetKind == (byte)HitTargetKind.Contender
                        || hit.TargetKind == (byte)HitTargetKind.Spectator;
                    if (targetIsVehicle && hit.IsContenderShooter && hit.ShooterId == localContenderId)
                    {
                        TriggerHitMarker(hit.CoreDamage > 0.001f, hit.Killed);
                    }
                    break;

                case ContenderRepairEvent rep:
                    if (rep.ContenderId == localContenderId)
                    {
                        var kind = (FieldRepairKind)rep.RepairKind;
                        if (kind == FieldRepairKind.InstantCoreKit && rep.HoTRemainingSec >= MatchState.InstantCoreKitDurationSec - 0.05f)
                        {
                            _repairToastText = "APEX NANOKIT ACTIVE • 12s FULL RESTORE / -25C FLUSH";
                            _repairToastColor = RepairNanokitCol;
                            _repairToastRemaining = 2.0f;
                            _repairShimmerRemaining = 0.40f;
                            _dirtyEmit = true;
                        }
                        else if (kind == FieldRepairKind.SlowPatch && rep.HoTRemainingSec >= MatchState.SlowPatchDurationSec - 0.05f)
                        {
                            _repairToastText = "FIELD REPAIR PATCH ACTIVE • 4s RESTORE";
                            _repairToastColor = RepairPatchCol;
                            _repairToastRemaining = 1.8f;
                            _repairShimmerRemaining = 0.35f;
                            _dirtyEmit = true;
                        }
                    }
                    break;
            }
        }

        _lowCoreRatio = localCoreHpRatio < 0.35f
            ? Math.Clamp((0.35f - localCoreHpRatio) / 0.35f, 0f, 1f)
            : 0f;
        _overheatPulse = localMaxThermalRatio >= 0.75f
            ? Math.Clamp((localMaxThermalRatio - 0.75f) / 0.28f, 0.30f, 1.0f)
            : 0f;

        if (_vignetteRect is not null)
        {
            bool active = _vignetteWarmupFrames > 0 || _damagePulse >= 0.01f || _lowCoreRatio >= 0.01f || _overheatPulse >= 0.01f;
            _vignetteRect.Visible = active;
            if (active)
            {
                _vignetteMat.SetShaderParameter("damage_pulse", _damagePulse);
                _vignetteMat.SetShaderParameter("low_core_ratio", _lowCoreRatio);
                _vignetteMat.SetShaderParameter("overheat_pulse", _overheatPulse);
                _vignetteMat.SetShaderParameter("time_sec", _vignetteTime);
            }
        }
    }

    private void TriggerHitMarker(bool coreHit, bool killed)
    {
        HitMarkerKind nextKind = killed
            ? HitMarkerKind.Kill
            : (coreHit ? HitMarkerKind.Core : HitMarkerKind.Armor);
        if (_hitMarkerRemaining > 0f && (int)nextKind < (int)_hitMarkerKind)
        {
            nextKind = _hitMarkerKind;
        }
        _hitMarkerKind = nextKind;
        _hitMarkerDuration = nextKind switch
        {
            HitMarkerKind.Kill => 0.38f,
            HitMarkerKind.Core => 0.26f,
            _ => 0.18f
        };
        _hitMarkerRemaining = _hitMarkerDuration;
        _dirtyEmit = true;
    }

    public bool IsPointerOverInteractiveHud(Vector2 screenPos)
    {
        if (IsAwaitingInitialRemoteJoin)
        {
            return NetworkPanelOpen && GetNetPanelBounds(GetViewportSizeSafe()).HasPoint(screenPos);
        }
        return (Visible && _topLeftRect.HasPoint(screenPos))
            || (Visible && _topRightRect.HasPoint(screenPos))
            || (Visible && _targetPanelVisible && _targetPanelRect.HasPoint(screenPos))
            || (Visible && _bottomLeftRect.HasPoint(screenPos))
            || (Visible && _chyronVisible && _chyronRect.HasPoint(screenPos))
            || (Visible && _weaponGroupsRect.HasPoint(screenPos))
            || (Visible && _outcomeVisible && _outcomeRect.HasPoint(screenPos))
            || (Visible && _reconnectBtnVisible && _reconnectBtnRect.HasPoint(screenPos))
            || (NetworkPanelOpen && GetNetPanelBounds(GetViewportSizeSafe()).HasPoint(screenPos));
    }

    public bool HasPanelOverlapOrClip(Vector2 viewportSize)
    {
        RecomputeLayoutRects(viewportSize, _latestSession);
        Span<Rect2> rects = stackalloc Rect2[8];
        int count = 0;
        rects[count++] = _topLeftRect;
        rects[count++] = _topRightRect;
        if (_targetPanelVisible)
        {
            rects[count++] = _targetPanelRect;
        }
        rects[count++] = _bottomLeftRect;
        if (_chyronVisible)
        {
            rects[count++] = _chyronRect;
        }
        rects[count++] = _weaponGroupsRect;
        if (_outcomeVisible)
        {
            rects[count++] = _outcomeRect;
        }
        if (NetworkPanelOpen)
        {
            _thingUi?.PumpNow();
            rects[count++] = GetNetPanelBounds(viewportSize);
        }

        var bounds = new Rect2(Vector2.Zero, viewportSize + new Vector2(1f, 1f));
        for (int i = 0; i < count; i++)
        {
            if (!bounds.Encloses(rects[i]))
            {
                return true;
            }
            for (int j = i + 1; j < count; j++)
            {
                if (rects[i].Intersects(rects[j]))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private float _syncAlpha = 1f;

    public void Sync(IClientArenaSession session, float alpha = 1f)
    {
        _latestSession = session;
        _syncAlpha = Math.Clamp(alpha, 0f, 1f);
        var state = session.ViewState;
        if (!ReferenceEquals(_lastCrosshairState, state))
        {
            _lastCrosshairState = state;
            _incomingArcCount = 0;
            _hitMarkerKind = HitMarkerKind.None;
            _hitMarkerRemaining = 0f;
            _hitMarkerDuration = 0f;
            _hardpointLossTracker.Reset();
        }

        var player = session.LocalContender;
        var net = session.ConnectionStatus;

        if (_hardpointLossTracker.Poll(player, out string? lostModName, out _) && lostModName is not null)
        {
            SpanWriter toastSw = new(_hardpointLostToastBuf);
            toastSw.Append("HARDPOINT LOST — ");
            toastSw.Append(lostModName);
            toastSw.Append(" DESTROYED");
            _hardpointLostToastLen = toastSw.Span.Length;
            _hardpointLostToastRemaining = 2.5f;
            _dirtyEmit = true;
        }

        if (session is RemoteArenaSession { HasEverJoined: false })
        {
            if (_bottomLeftBg is not null && _bottomLeftBg.Visible)
            {
                _bottomLeftBg.Visible = false;
            }
            if (_radarMapRect is not null && _radarMapRect.Visible)
            {
                _radarMapRect.Visible = false;
            }
            if (_schematic is not null && _schematic.Visible)
            {
                _schematic.Visible = false;
            }
            if (NetworkPanelOpen)
            {
                SyncNetworkPanelState(net, forcePush: false);
            }
            EmitHudFrame(session);
            _emittedThisFrame = true;
            _dirtyEmit = false;
            return;
        }

        bool showVehicleHud = !_killCamActive && (player.Alive || player.IsInDropPod);
        if (_bottomLeftBg.Visible != showVehicleHud)
        {
            _bottomLeftBg.Visible = showVehicleHud;
        }
        if (_radarMapRect.Visible != !_killCamActive)
        {
            _radarMapRect.Visible = !_killCamActive;
        }
        if (_schematic.Visible != showVehicleHud)
        {
            _schematic.Visible = showVehicleHud;
        }

        OrbitalPod? localPod = FindLocalContenderPod(session, player);

        if (NetworkPanelOpen)
        {
            SyncNetworkPanelState(net, forcePush: false);
        }

        UpdatePromptCache(state, player, localPod, session.IsAwaitingLoadBarrier);
        SyncContenderCaches(state);

        if (_selectedCargoIndex >= player.Grid.Cargo.Count)
        {
            _selectedCargoIndex = -1;
        }
        if (_suppressFireUntilRmbRelease &&
            _rmbSuppressStartedWithOsRmb &&
            !Input.IsMouseButtonPressed(MouseButton.Right))
        {
            _suppressFireUntilRmbRelease = false;
            _rmbSuppressStartedWithOsRmb = false;
        }
        if (_dragKind != DragSourceKind.None)
        {
            bool valid = Input.MouseMode == Input.MouseModeEnum.Visible &&
                         player.IsGroundedActive &&
                         ReferenceEquals(_lastCargoGrid, player.Grid) &&
                         (!_dragStartedWithOsLmb || Input.IsMouseButtonPressed(MouseButton.Left));
            if (valid && _dragKind == DragSourceKind.Cargo)
            {
                int resolved = ResolveCargoDragIndex(player.Grid);
                if (resolved >= 0)
                {
                    _dragCargoIndex = resolved;
                }
                else
                {
                    valid = false;
                }
            }
            else if (valid && _dragKind == DragSourceKind.Mounted)
            {
                var mounted = player.Grid.GetMountedOn(_dragHardpointId);
                if (mounted is null ||
                    (_dragModule is not null &&
                     !ReferenceEquals(mounted.Spec, _dragModule) &&
                     !string.Equals(mounted.Spec.Id, _dragModule.Id, StringComparison.Ordinal)))
                {
                    valid = false;
                }
            }
            if (!valid)
            {
                CancelDrag();
            }
        }
        if (_garageExpanded)
        {
            UpdateHoveredCargoIndexFromViewport();
        }
        else
        {
            _hoveredCargoIndex = -1;
            _hoveredHardpointId = null;
        }
        int schematicCargoIndex = GetEffectiveSchematicCargoIndex(player.Grid);
        _schematic.SetGrid(player.Grid, schematicCargoIndex);
        _lastCargoGrid = player.Grid;

        if (_garageExpanded)
        {
            UpdateGarageDetailsCache(player.Grid);
        }

        SyncBroadcastChyron(state.Broadcast);

        RecomputeLayoutRects(GetViewportSizeSafe(), session);
        EmitHudFrame(session);
        _emittedThisFrame = true;
        _dirtyEmit = false;
    }

    private Vector2 GetViewportSizeSafe()
    {
        Viewport? vp = GetViewport();
        if (vp is not null)
        {
            Vector2 vis = vp.GetVisibleRect().Size;
            if (vis.X >= 64f && vis.Y >= 64f)
            {
                _lastViewportSize = vis;
                return vis;
            }
        }
        return _lastViewportSize;
    }

    private static OrbitalPod? FindLocalContenderPod(IClientArenaSession session, ContenderState player)
    {
        if (!player.IsInDropPod) return null;
        var pods = session.ActivePods;
        for (int i = 0; i < pods.Count; i++)
        {
            if (pods[i].PodKind == OrbitalPodKind.Contender && pods[i].ContenderId == player.Id)
            {
                return pods[i];
            }
        }
        return null;
    }

    private void RecomputeLayoutRects(Vector2 vpSize, IClientArenaSession? session)
    {
        float vw = MathF.Max(320f, vpSize.X);
        float vh = MathF.Max(240f, vpSize.Y);

        // Top-Left panel (combat essentials + strictly urgent conditional rows)
        const float tlW = 356f;
        float tlH = 78f;
        if (session is not null)
        {
            var state = session.ViewState;
            var lp = session.LocalContender;
            if (!lp.Alive && !lp.IsInDropPod)
            {
                tlH = 56f;
                var waveSpec = session.DropWaveState;
                if (waveSpec.RespawnCutoffReached ||
                    (waveSpec.NextWaveAtSec is float nextSpecWaveAt && (nextSpecWaveAt - state.Time) <= 10f))
                {
                    tlH += 17f;
                }
                var netSpec = session.ConnectionStatus;
                if (netSpec.Mode != NetworkMode.Solo &&
                    (!netSpec.Connected || !string.IsNullOrWhiteSpace(netSpec.LastError) || netSpec.PingMs > 120))
                {
                    tlH += 17f;
                }
            }
            else
            {
                float outside = state.Spectators.SignedOutsideDistance(lp.X, lp.Z);
                int cleared = state.Spectators.CountClearedFor(lp.Id);
                int provoked = state.Spectators.CountProvokedFor(lp.Id);
                float clearanceRatio = state.Spectators.GetContenderClearanceRatio(lp.Id);
                if (outside > 0f || -outside <= 150f || cleared > 0 || provoked > 0 || clearanceRatio > 0.05f)
                {
                    tlH += 17f;
                }

                bool engHot = !lp.IsInDropPod && lp.Grid.IsEngineOverheating(0.70f);
                if (session.LocalDetectedByCount > 0 || engHot)
                {
                    tlH += 17f;
                }

                if (!lp.IsInDropPod && !lp.Grid.Spec.IsVtol &&
                    (lp.IsScrambling || _scrambleStallSec >= ContenderScramble.StallPromptDelaySec))
                {
                    tlH += 17f;
                }

                var wave = session.DropWaveState;
                if (wave.RespawnCutoffReached ||
                    (wave.NextWaveAtSec is float nextWaveAt && (nextWaveAt - state.Time) <= 10f))
                {
                    tlH += 17f;
                }

                var net = session.ConnectionStatus;
                if (net.Mode != NetworkMode.Solo &&
                    (!net.Connected || !string.IsNullOrWhiteSpace(net.LastError) || net.PingMs > 120))
                {
                    tlH += 17f;
                }
                if (!lp.IsInDropPod && lp.RepairChannelKind != FieldRepairKind.None)
                {
                    tlH += 20f;
                }
                if (!lp.IsInDropPod && lp.ChassisSwapChannelSec > 0f)
                {
                    tlH += 20f;
                }
            }
        }
        if (_promptLines.Count > 0)
        {
            tlH += 4f + _promptLines.Count * 16f;
        }
        _topLeftRect = new Rect2(14f, 14f, tlW, tlH);

        // Top-Right Radar panel (tight 224x224 frame)
        const float trW = 224f;
        const float trH = 224f;
        _topRightRect = new Rect2(vw - 14f - trW, 14f, trW, trH);
        if (_radarMapRect is not null)
        {
            if (_radarMapRect.Position != _topRightRect.Position) _radarMapRect.Position = _topRightRect.Position;
            if (_radarMapRect.Size != _topRightRect.Size) _radarMapRect.Size = _topRightRect.Size;
        }

        // Top-Center Target Paperdoll & Telemetry panel (x=455..825, y=14..146 at 1280x720)
        const float tpW = 370f;
        const float tpH = 132f;
        _targetPanelRect = new Rect2(MathF.Round((vw - tpW) * 0.5f), 14f, tpW, tpH);
        _targetPanelVisible = session is not null
            && (session.LocalContender.Alive || session.LocalContender.IsInDropPod)
            && session.LocalContender.TargetLock.LockedStableId != 0;

        // Bottom-Left compact paperdoll (combat) vs expanded TAB Garage (Schematic + Cargo + fixed-height Details)
        int cargoCount = session?.LocalContender.Grid.Cargo.Count ?? 0;
        if (_garageExpanded)
        {
            const float gridW = 198f;
            const float gridH = 208f;
            const float cargoW = CargoColumnWidth;
            const float garageW = 208f;
            float blW = 10f + gridW + 8f + cargoW + 8f + garageW + 10f;

            float leftColH = 18f + gridH;
            float cargoColH = 18f + (cargoCount > 0 ? cargoCount * 21f : 22f);
            float blH = 8f + MathF.Max(leftColH, MathF.Max(cargoColH, GarageDetailsFixedH)) + 8f;

            _bottomLeftRect = new Rect2(14f, vh - 14f - blH, blW, blH);
            _schematicRect = new Rect2(_bottomLeftRect.Position.X + 10f, _bottomLeftRect.Position.Y + 8f + 18f, gridW, gridH);
        }
        else
        {
            const float gridW = 140f;
            const float gridH = 148f;
            const float blW = 156f;
            float blH = 8f + gridH + (cargoCount > 0 ? 16f : 0f) + 8f;

            _bottomLeftRect = new Rect2(14f, vh - 14f - blH, blW, blH);
            _schematicRect = new Rect2(_bottomLeftRect.Position.X + 8f, _bottomLeftRect.Position.Y + 8f, gridW, gridH);
        }

        if (_bottomLeftBg is not null)
        {
            if (_bottomLeftBg.Position != _bottomLeftRect.Position) _bottomLeftBg.Position = _bottomLeftRect.Position;
            if (_bottomLeftBg.Size != _bottomLeftRect.Size) _bottomLeftBg.Size = _bottomLeftRect.Size;
        }
        if (_schematic is not null)
        {
            if (_schematic.Position != _schematicRect.Position) _schematic.Position = _schematicRect.Position;
            if (_schematic.Size != _schematicRect.Size) _schematic.Size = _schematicRect.Size;
        }

        // Bottom-Right transient Broadcast Toast (0px when idle)
        if (_chyronVisible && _chyronLineCount > 0)
        {
            const float chW = 570f;
            float chH = 16f + _chyronLineCount * 19f;
            _chyronRect = new Rect2(vw - 14f - chW, vh - 14f - chH, chW, chH);
        }
        else
        {
            _chyronRect = new Rect2(vw - 14f, vh - 14f, 0f, 0f);
        }

        // Right-Rail Weapon Groups: compact combat strip (156px) vs full TAB Garage matrix (282px)
        int weaponCount = 0;
        if (session is not null)
        {
            var mounted = session.LocalContender.Grid.Mounted;
            for (int i = 0; i < mounted.Count; i++)
            {
                if (mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    weaponCount++;
                    if (weaponCount >= MaxWeaponGroupRows) break;
                }
            }
        }
        int wgRows = Math.Max(1, weaponCount);
        float wgW = _garageExpanded ? 306f : 212f;
        float wgH = _garageExpanded ? (26f + 16f + wgRows * 20f + 18f) : (22f + wgRows * 18f + 4f);
        float wgX = vw - 14f - wgW;
        float wgY = _chyronVisible ? (_chyronRect.Position.Y - 10f - wgH) : (vh - 14f - wgH);
        _weaponGroupsRect = new Rect2(wgX, wgY, wgW, wgH);

        // After-Action / Death Recap Card (zero live combat footprint while alive)
        _outcomeVisible = false;
        if (session is not null)
        {
            var state = session.ViewState;
            var outcome = session.LocalOutcome;
            var lp = session.LocalContender;
            _outcomeVisible = outcome == ClientMatchOutcome.Victory
                || outcome == ClientMatchOutcome.Defeat
                || lp.WaitingForRespawn;

            bool isVictory = outcome == ClientMatchOutcome.Victory;
            if (!ReferenceEquals(_lastOutcomeState, state))
            {
                _lastOutcomeState = state;
                _lastDeathRecapVersion = lp.DeathRecapVersion;
                _wasVictoryOutcome = isVictory;
                _deathRecapCollapsed = false;
            }
            else if (lp.DeathRecapVersion != _lastDeathRecapVersion
                || (isVictory && !_wasVictoryOutcome)
                || !_outcomeVisible)
            {
                _lastDeathRecapVersion = lp.DeathRecapVersion;
                _wasVictoryOutcome = isVictory;
                _deathRecapCollapsed = false;
            }
            else
            {
                _wasVictoryOutcome = isVictory;
            }

            if (_outcomeVisible)
            {
                bool canPlayAgain = !_deathRecapCollapsed &&
                    (outcome == ClientMatchOutcome.Victory || outcome == ClientMatchOutcome.Defeat) &&
                    session.ConnectionStatus.Mode != NetworkMode.RemoteClient;
                float cardW = MathF.Min(560f, vw - 28f);
                float cardH;
                if (_deathRecapCollapsed)
                {
                    cardH = 42f;
                }
                else if (outcome == ClientMatchOutcome.Victory)
                {
                    cardH = canPlayAgain ? 162f : 152f;
                }
                else
                {
                    var recap = session.LocalDeathRecap;
                    float rowsH = 0f;
                    if (recap is not null)
                    {
                        if (recap.Rows.Count > 0)
                        {
                            int shownRows = Math.Min(IncomingDamageLedger.MaxReportRows, recap.Rows.Count);
                            rowsH = 20f + shownRows * 20f + (recap.OverflowHitCount > 0 ? 18f : 0f) + 6f;
                        }
                        else
                        {
                            rowsH = 22f;
                        }
                    }
                    // Header (34) + Killer Header (48) + Rows + Stats Strip (84) + Footer (34 button or 24 text) + Pad (8)
                    cardH = 34f + 48f + rowsH + 84f + (canPlayAgain ? 34f : 24f) + 8f;
                }

                float cardX = MathF.Round((vw - cardW) * 0.5f);
                float minTopY = MathF.Max(_topLeftRect.End.Y + 8f, _targetPanelVisible ? _targetPanelRect.End.Y + 8f : 14f);
                float maxBottomY = _chyronVisible ? (_chyronRect.Position.Y - 8f) : (vh - 14f);
                float cardY = MathF.Round((vh - cardH) * 0.42f);
                if (cardY + cardH > maxBottomY)
                {
                    cardY = maxBottomY - cardH;
                }
                if (cardY < minTopY)
                {
                    cardY = minTopY;
                }
                cardY = Math.Clamp(cardY, 14f, MathF.Max(14f, vh - 14f - cardH));
                _outcomeRect = new Rect2(cardX, cardY, cardW, cardH);
                float toggleY = _deathRecapCollapsed ? (cardY + 11f) : (cardY + 7f);
                _deathRecapToggleRect = new Rect2(cardX + cardW - 92f, toggleY, 80f, 20f);
                _outcomePlayAgainRect = canPlayAgain
                    ? new Rect2(MathF.Round(cardX + (cardW - 220f) * 0.5f), MathF.Round(cardY + cardH - 36f), 220f, 26f)
                    : default;
            }
            else
            {
                _outcomeRect = new Rect2(vw * 0.5f - 280f, vh * 0.28f - 40f, 560f, 80f);
                _deathRecapToggleRect = default;
                _outcomePlayAgainRect = default;
            }
        }
        else
        {
            _wasVictoryOutcome = false;
            _deathRecapCollapsed = false;
            _outcomeRect = new Rect2(vw * 0.5f - 280f, vh * 0.28f - 40f, 560f, 80f);
            _deathRecapToggleRect = default;
            _outcomePlayAgainRect = default;
        }
    }

    private void EmitHudFrame(IClientArenaSession session)
    {
        if (_hbCanvas is null || !Visible)
        {
            return;
        }

        Vector2 vpSize = GetViewportSizeSafe();
        var state = session.ViewState;
        var player = session.LocalContender;
        var net = session.ConnectionStatus;

        if (_hardpointLossTracker.Poll(player, out string? lostModName, out _) && lostModName is not null)
        {
            SpanWriter toastSw = new(_hardpointLostToastBuf);
            toastSw.Append("HARDPOINT LOST — ");
            toastSw.Append(lostModName);
            toastSw.Append(" DESTROYED");
            _hardpointLostToastLen = toastSw.Span.Length;
            _hardpointLostToastRemaining = 2.5f;
            _dirtyEmit = true;
        }
        OrbitalPod? localPod = FindLocalContenderPod(session, player);

        _hbCanvas.BeginFrame();

        if (session is RemoteArenaSession { HasEverJoined: false })
        {
            if (!_inputBlocked)
            {
                bool showReconn = _reconnectAvailable && !net.Connected && !string.IsNullOrWhiteSpace(net.LastError);
                EmitConnectingBanner(vpSize, net, showReconn);
            }
            else
            {
                _reconnectBtnVisible = false;
                _reconnectBtnRect = default;
            }
            _hbCanvas.EndFrameAndSubmit();
            return;
        }

        _reconnectBtnVisible = false;
        _reconnectBtnRect = default;

        if (_killCamActive)
        {
            EmitKillCamBanner(vpSize);
            _hbCanvas.EndFrameAndSubmit();
            return;
        }

        bool showVehicleHud = player.Alive || player.IsInDropPod;

        // 1. 3D Projected World Markers (behind panels, above scene)
        EmitWorldMarkers(session, state, player, vpSize);

        // 2. Center Crosshair, Thermal Heat Arc, Incoming Hit Arcs, Hit-Marker X, Pod Altimeter
        if (showVehicleHud)
        {
            EmitCrosshairAndCombatFeedback(state, player, localPod, vpSize * 0.5f);
        }

        // 3. Top-Left Telemetry Panel
        EmitTopLeftPanel(session, state, player, net, localPod);

        // 4. Top-Right Radar Panel
        EmitTopRightRadarPanel(session, state);

        // 4b. Top-Center Locked Target Telemetry & Mini Armor Paperdoll
        if (showVehicleHud && _targetPanelVisible)
        {
            EmitTargetPanel(state, player);
        }

        // 5. Bottom-Left Schematic Panel Frame + Hardpoint Overlay + Hover + Cargo Rack + Garage
        if (showVehicleHud)
        {
            EmitBottomLeftPanel(player.Grid);
        }

        // 6. Bottom-Right Broadcast Chyron
        EmitChyronPanel();

        // 7. Right-Rail Weapon Groups Matrix (1..6 + Chain Fire + AUTO)
        if (showVehicleHud)
        {
            EmitWeaponGroupsPanel(player);
        }

        // 8. Outcome / Awaiting Wave Banner
        if (_outcomeVisible)
        {
            EmitOutcomeBanner(session, state, player, net);
        }

        // 8b. Mid-match remote disconnect banner with one-click RECONNECT
        if (session is RemoteArenaSession { HasEverJoined: true } && !net.Connected && !_inputBlocked)
        {
            EmitConnectingBanner(vpSize, net, _reconnectAvailable);
        }

        // 9. [F8] Contender Roster & RPG Dossier Scoreboard Overlay
        if (_scoreboardOpen)
        {
            EmitScoreboardOverlay(session, state, vpSize);
        }

        EmitDragGhost(player, vpSize);

        _hbCanvas.EndFrameAndSubmit();
    }

    // -------------------------------------------------------------------------
    // Kill-Shot Cam Minimal Overlay (0 B GC, single HbGpuCanvas draw call)
    // -------------------------------------------------------------------------
    private void EmitKillCamBanner(Vector2 vpSize)
    {
        const float boxW = 300f;
        const float boxH = 44f;
        var rect = new Rect2(
            MathF.Round((vpSize.X - boxW) * 0.5f),
            MathF.Round(vpSize.Y - 72f),
            boxW,
            boxH);
        _hbCanvas.DrawPanelFrame(rect, BgDark, BorderCol, OrangeCol, cornerLen: 10f, borderPx: 1.5f);

        float cx = rect.Position.X + rect.Size.X * 0.5f;
        ReadOnlySpan<char> title = "KILL CONFIRM";
        float titleW = _hbCanvas.MeasureTextWidth(title, 14f, wght: 700f);
        _hbCanvas.DrawText(title, cx - titleW * 0.5f, rect.Position.Y + 19f, 14f, GoldCol, wght: 700f);

        ReadOnlySpan<char> hint = "ANY INPUT TO CANCEL";
        float hintW = _hbCanvas.MeasureTextWidth(hint, 10.5f, wght: 450f);
        _hbCanvas.DrawText(hint, cx - hintW * 0.5f, rect.Position.Y + 35f, 10.5f, TextMuted, wght: 450f);
    }

    private void EmitConnectingBanner(Vector2 vpSize, NetworkStatusSnapshot net, bool showReconnect)
    {
        bool hasError = !string.IsNullOrWhiteSpace(net.LastError);
        Color accent = hasError ? RedCol : CyanCol;
        ReadOnlySpan<char> title = hasError ? "CONNECTION FAILED" : (showReconnect ? "CONNECTION LOST" : "CONNECTING TO SERVER...");
        string subText = hasError ? net.LastError! : "F9: NETWORK  •  ESC: MENU";
        ReadOnlySpan<char> sub = subText.AsSpan();

        float tw1 = _hbCanvas.MeasureTextWidth(title, 20f, wght: 700f);
        float tw2 = _hbCanvas.MeasureTextWidth(sub, 13f, wght: 500f);
        float boxW = MathF.Max(440f, MathF.Min(MathF.Max(440f, vpSize.X - 48f), MathF.Max(tw1, tw2) + 48f));
        float boxH = showReconnect ? 114f : 80f;
        var rect = new Rect2(
            MathF.Round((vpSize.X - boxW) * 0.5f),
            MathF.Round(vpSize.Y * 0.28f - boxH * 0.5f),
            boxW,
            boxH);
        _hbCanvas.DrawPanelFrame(rect, BgDark, BorderCol, accent, cornerLen: 16f, borderPx: 2.0f);

        float cx = rect.Position.X + rect.Size.X * 0.5f;
        _hbCanvas.DrawText(title, cx - tw1 * 0.5f, rect.Position.Y + 34f, 20f, accent, wght: 700f);
        _hbCanvas.DrawText(sub, cx - tw2 * 0.5f, rect.Position.Y + 58f, 13f, hasError ? TextLight : TextMuted, wght: 500f);

        if (showReconnect)
        {
            _reconnectBtnVisible = true;
            _reconnectBtnRect = new Rect2(MathF.Round(cx - 88f), MathF.Round(rect.Position.Y + 72f), 176f, 28f);
            _hbCanvas.DrawRectFilled(_reconnectBtnRect.Position.X, _reconnectBtnRect.Position.Y, _reconnectBtnRect.Size.X, _reconnectBtnRect.Size.Y, BgInner);
            _hbCanvas.DrawRectOutline(_reconnectBtnRect.Position.X, _reconnectBtnRect.Position.Y, _reconnectBtnRect.Size.X, _reconnectBtnRect.Size.Y, 1.5f, OliveCol);
            ReadOnlySpan<char> btnLbl = "RECONNECT";
            float bw = _hbCanvas.MeasureTextWidth(btnLbl, 12.5f, wght: 700f);
            _hbCanvas.DrawText(btnLbl, _reconnectBtnRect.Position.X + (_reconnectBtnRect.Size.X - bw) * 0.5f, _reconnectBtnRect.Position.Y + 18.5f, 12.5f, OliveCol, wght: 700f);
        }
        else
        {
            _reconnectBtnVisible = false;
            _reconnectBtnRect = default;
        }
    }

    // -------------------------------------------------------------------------
    // 1. Top-Left Panel (0 GC allocs)
    // -------------------------------------------------------------------------
    private void EmitTopLeftPanel(
        IClientArenaSession session,
        MatchState state,
        ContenderState player,
        NetworkStatusSnapshot net,
        OrbitalPod? localPod)
    {
        _hbCanvas.DrawPanelFrame(_topLeftRect, BgDark, BorderCol, OliveCol, cornerLen: 12f, borderPx: 1.5f);

        float x = _topLeftRect.Position.X + 10f;
        float rightX = _topLeftRect.End.X - 10f;
        float y = _topLeftRect.Position.Y + 8f;

        int aliveCount = state.CountAliveContenders();
        int totalContenders = Math.Max(aliveCount, state.Contenders.Count);

        if (!player.Alive && !player.IsInDropPod)
        {
            LastStatsLineWidth = 0f;
            LastEngRowLeftEndX = x;
            LastEngTagRect = default;
            LastScrambleTagRect = default;
            LastScrambleHintEmitted = false;

            ReadOnlySpan<char> specHeader = player.WaitingForRespawn ? "SPECTATING  •  AWAITING DROP" : "SPECTATING";
            _hbCanvas.DrawText(specHeader, x, y + 14f, 14.5f, TextLight, wght: 700f);
            y += 22f;

            SpanWriter ssw = new(_scratch);
            ssw.Append("ALIVE ");
            ssw.AppendInt(aliveCount);
            ssw.Append(" / ");
            ssw.AppendInt(totalContenders);
            ssw.Append("  |  KILLS ");
            ssw.AppendInt(player.Kills);
            _hbCanvas.DrawText(ssw.Span, x, y + 11f, 11.5f, TextMuted, wght: 500f);
            y += 18f;

            var specWave = session.DropWaveState;
            if (specWave.RespawnCutoffReached)
            {
                _hbCanvas.DrawText("FINAL RING — RESPAWNS CLOSED", x, y + 11f, 11.8f, RedCol, wght: 550f);
                y += 17f;
            }
            else if (specWave.NextWaveAtSec is float nextSpecWaveAt && (nextSpecWaveAt - state.Time) <= 10f)
            {
                float eta = MathF.Max(0f, nextSpecWaveAt - state.Time);
                ssw = new SpanWriter(_scratch);
                ssw.Append("PATRON WAVE "); ssw.AppendInt(specWave.NextWaveIndex);
                ssw.Append(" IN "); ssw.AppendFloat(eta, "F0");
                ssw.Append("s  •  RESP "); ssw.AppendInt(player.RespawnsRemaining);
                _hbCanvas.DrawText(ssw.Span, x, y + 11f, 11.8f, GoldCol, wght: 550f);
                y += 17f;
            }

            if (net.Mode != NetworkMode.Solo &&
                (!net.Connected || !string.IsNullOrWhiteSpace(net.LastError) || net.PingMs > 120))
            {
                float maxNetW = MathF.Max(80f, rightX - x);
                if (!net.Connected || !string.IsNullOrWhiteSpace(net.LastError))
                {
                    string errText = !string.IsNullOrWhiteSpace(net.LastError) ? net.LastError : net.StateLabel;
                    ReadOnlySpan<char> errSpan = TruncateWithEllipsis(errText, maxNetW, 11.5f, 550f, _scratch);
                    _hbCanvas.DrawText(errSpan, x, y + 11f, 11.5f, !string.IsNullOrWhiteSpace(net.LastError) ? RedCol : OrangeCol, wght: 550f);
                }
                else
                {
                    ssw = new SpanWriter(_scratch);
                    ssw.Append("HIGH PING "); ssw.AppendInt(net.PingMs); ssw.Append(" ms");
                    _hbCanvas.DrawText(ssw.Span, x, y + 11f, 11.5f, OrangeCol, wght: 550f);
                }
            }
            return;
        }

        // Header (Chassis Name or Orbital Drop Pod + burn badge)
        if (player.IsInDropPod)
        {
            bool awaitingBarrier = session.IsAwaitingLoadBarrier;
            bool burning = !awaitingBarrier && localPod?.Phase == OrbitalPodPhase.RetroBurn;
            _hbCanvas.DrawText("ORBITAL DROP POD", x, y + 14f, 16f, TextLight, wght: 700f);
            ReadOnlySpan<char> badge = awaitingBarrier
                ? "ORBITAL STAGING"
                : (burning ? "RETRO BURN" : "FREEFALL");
            Color bCol = awaitingBarrier ? GoldCol : (burning ? OrangeCol : CyanCol);
            float bw = _hbCanvas.MeasureTextWidth(badge, 12.5f, wght: 600f);
            _hbCanvas.DrawText(badge, rightX - bw, y + 13f, 12.5f, bCol, wght: 600f);
        }
        else
        {
            string rawName = player.Grid.Spec.Name;
            if (!ReferenceEquals(_cachedChassisName, rawName))
            {
                _cachedChassisName = rawName;
                _cachedChassisUpper = rawName.ToUpperInvariant();
            }
            _hbCanvas.DrawText(_cachedChassisUpper, x, y + 14f, 16f, TextLight, wght: 700f);
        }
        y += 22f;

        // Core HP vector bar + label
        float maxCore = MathF.Max(1f, player.Grid.MaxCoreHp);
        float coreHp = MathF.Max(0f, player.Grid.CoreHp);
        float hpFrac = Math.Clamp(coreHp / maxCore, 0f, 1f);
        float hotRem = MathF.Max(0f, player.ActiveHoTRemainingSec);
        float hotPause = MathF.Max(0f, player.ActiveHoTPauseSec);
        bool hotActive = hotRem > 0.05f;
        FieldRepairKind hotKind = !hotActive
            ? FieldRepairKind.None
            : (player.ActiveHoTKind == FieldRepairKind.None ? FieldRepairKind.SlowPatch : player.ActiveHoTKind);
        bool hotIsNano = hotKind == FieldRepairKind.InstantCoreKit;
        bool hotPaused = hotIsNano && hotPause > 0.05f;
        Color hotCol = hotPaused
            ? GoldCol
            : (hotIsNano ? RepairNanokitCol : RepairPatchCol);

        SpanWriter sw = new(_scratch);
        sw.Append("CORE ");
        sw.AppendFloat(coreHp, "F0");
        sw.Append(" / ");
        sw.AppendFloat(maxCore, "F0");
        if (hotPaused)
        {
            sw.Append("  PAUSED ");
            sw.AppendFloat(hotPause, "F1");
            sw.Append("s");
        }
        else if (hotActive)
        {
            sw.Append("  +");
            sw.AppendFloat(hotRem, "F1");
            sw.Append("s");
        }
        ReadOnlySpan<char> hpSpan = sw.Span;
        float hpLabelW = _hbCanvas.MeasureTextWidth(hpSpan, 12.5f, wght: 550f);

        bool showPatchChip = !player.IsInDropPod && player.StoredRepairPatches > 0;
        bool showNanoChip = !player.IsInDropPod && player.StoredNanokits > 0;
        ReadOnlySpan<char> patchChipSpan = ReadOnlySpan<char>.Empty;
        ReadOnlySpan<char> nanoChipSpan = ReadOnlySpan<char>.Empty;
        float patchChipW = 0f;
        float nanoChipW = 0f;
        if (showPatchChip)
        {
            var psw = new SpanWriter(_patchChipScratch);
            psw.Append("[");
            psw.Append(_cachedPatchLabel);
            psw.Append("] ");
            psw.AppendInt(player.StoredRepairPatches);
            patchChipSpan = psw.Span;
            patchChipW = _hbCanvas.MeasureTextWidth(patchChipSpan, 12.0f, wght: 650f) + 8f;
        }
        if (showNanoChip)
        {
            var nsw = new SpanWriter(_nanoChipScratch);
            nsw.Append("[");
            nsw.Append(_cachedNanokitLabel);
            nsw.Append("] ");
            nsw.AppendInt(player.StoredNanokits);
            nanoChipSpan = nsw.Span;
            nanoChipW = _hbCanvas.MeasureTextWidth(nanoChipSpan, 12.0f, wght: 650f) + 8f;
        }
        float chipsTotalW = patchChipW + nanoChipW;
        float barW = MathF.Max(80f, rightX - x - hpLabelW - chipsTotalW - 10f);

        _hbCanvas.DrawRectFilled(x, y, barW, 15f, BgInner);
        _hbCanvas.DrawRectOutline(x, y, barW, 15f, 1.0f, hotActive ? hotCol : BorderCol);
        if (hotActive && hpFrac < 0.999f)
        {
            float coreRate = MatchState.GetHoTCoreRatePerSec(hotKind);
            float projectedFrac = Math.Clamp(hpFrac + coreRate * hotRem, 0f, 1f);
            float hotPulse = hotPaused
                ? (0.20f + 0.14f * MathF.Sin(_vignetteTime * 10.0f))
                : (0.35f + 0.25f * MathF.Sin(_vignetteTime * 6.5f));
            _hbCanvas.DrawRectFilled(
                x + 1f,
                y + 1f,
                MathF.Max(1f, (barW - 2f) * projectedFrac),
                13f,
                new Color(hotCol.R, hotCol.G, hotCol.B, hotPulse));
        }
        if (hpFrac > 0.001f)
        {
            Color fillCol = hpFrac < 0.35f ? RedCol : (hotActive ? hotCol : OliveCol);
            _hbCanvas.DrawRectFilled(x + 1f, y + 1f, MathF.Max(1f, (barW - 2f) * hpFrac), 13f, fillCol);
        }
        float labelX = x + barW + 8f;
        _hbCanvas.DrawText(hpSpan, labelX, y + 12f, 12.5f, hotActive ? hotCol : TextLight, wght: 550f);
        labelX += hpLabelW;
        if (showPatchChip)
        {
            Color patchChipCol = hotIsNano ? new Color(RepairPatchCol.R, RepairPatchCol.G, RepairPatchCol.B, 0.45f) : RepairPatchCol;
            _hbCanvas.DrawText(patchChipSpan, labelX + 8f, y + 12f, 12.0f, patchChipCol, wght: 650f);
            labelX += patchChipW;
        }
        if (showNanoChip)
        {
            _hbCanvas.DrawText(nanoChipSpan, labelX + 8f, y + 12f, 12.0f, RepairNanokitCol, wght: 650f);
        }
        y += 21f;

        // Stats line
        sw = new SpanWriter(_scratch);
        if (player.IsInDropPod)
        {
            float agl = localPod is not null
                ? MathF.Max(0f, localPod.LastAgl)
                : MathF.Max(0f, player.Y - state.Terrain.SampleHeight(player.X, player.Z));
            float velDown = localPod is not null ? MathF.Max(0f, -localPod.VelY) : MathF.Max(0f, -player.VelY);
            float horizSpeed = localPod is not null
                ? MathF.Sqrt(localPod.VelX * localPod.VelX + localPod.VelZ * localPod.VelZ)
                : player.Speed;
            sw.Append("ALT "); sw.AppendFloat(agl, "F0"); sw.Append("m  |  HORIZ ");
            sw.AppendFloat(horizSpeed, "F0"); sw.Append(" m/s  |  VERT ");
            sw.AppendFloat(velDown, "F0"); sw.Append(" m/s  |  ALIVE ");
            sw.AppendInt(aliveCount); sw.Append(" / "); sw.AppendInt(totalContenders);
        }
        else if (player.Grid.Spec.IsVtol)
        {
            float agl = MathF.Max(0f, player.Y - player.Grid.Spec.HalfHeight - state.Terrain.SampleHeight(player.X, player.Z));
            sw.Append("SPD "); sw.AppendFloat(player.Speed, "F1"); sw.Append(" m/s | ALT ");
            sw.AppendFloat(agl, "F1"); sw.Append("m | ALIVE ");
            sw.AppendInt(aliveCount); sw.Append("/"); sw.AppendInt(totalContenders);
            sw.Append(" | KILLS "); sw.AppendInt(player.Kills);
        }
        else
        {
            sw.Append("SPD "); sw.AppendFloat(player.Speed, "F1"); sw.Append(" m/s  |  ALIVE ");
            sw.AppendInt(aliveCount); sw.Append(" / "); sw.AppendInt(totalContenders);
            sw.Append("  |  KILLS "); sw.AppendInt(player.Kills);
        }
        LastStatsLineWidth = _hbCanvas.MeasureTextWidth(sw.Span, 11f, wght: 400f);
        _hbCanvas.DrawText(sw.Span, x, y + 11f, 11f, TextMuted, wght: 400f);
        y += 18f;

        // Urgent Ring / Aggro status (shown only when outside, <=150m edge, or aggro/provoked/cleared)
        float outside = state.Spectators.SignedOutsideDistance(player.X, player.Z);
        int cleared = state.Spectators.CountClearedFor(player.Id);
        int provoked = state.Spectators.CountProvokedFor(player.Id);
        float clearanceRatio = state.Spectators.GetContenderClearanceRatio(player.Id);
        bool ringUrgent = outside > 0f || -outside <= 150f || cleared > 0 || provoked > 0 || clearanceRatio > 0.05f;
        if (ringUrgent)
        {
            int aggroPct = Math.Clamp((int)MathF.Round(clearanceRatio * 100f), 0, 100);
            sw = new SpanWriter(_scratch);
            Color safeCol;
            if (outside <= 0f)
            {
                if (cleared > 0)
                {
                    sw.Append("RING EDGE ("); sw.AppendFloat(-outside, "F0"); sw.Append("m)  •  ");
                    sw.AppendInt(cleared); sw.Append(" CLEARED");
                    if (provoked > 0)
                    {
                        sw.Append(" / "); sw.AppendInt(provoked); sw.Append(" PROVOKED!");
                    }
                    else
                    {
                        sw.Append("!");
                    }
                    safeCol = RedCol;
                }
                else if (clearanceRatio > 0.05f)
                {
                    sw.Append("RING ("); sw.AppendFloat(-outside, "F0"); sw.Append("m)  •  AGGRO ");
                    sw.AppendInt(aggroPct); sw.Append("%");
                    if (provoked > 0)
                    {
                        sw.Append("  •  "); sw.AppendInt(provoked); sw.Append(" PROVOKED!");
                    }
                    safeCol = clearanceRatio >= 0.65f ? RedCol : OrangeCol;
                }
                else if (provoked > 0)
                {
                    sw.Append("RING ("); sw.AppendFloat(-outside, "F0"); sw.Append("m)  •  ");
                    sw.AppendInt(provoked); sw.Append(" PROVOKED!");
                    safeCol = OrangeCol;
                }
                else
                {
                    sw.Append("RING EDGE ("); sw.AppendFloat(-outside, "F0"); sw.Append("m)");
                    safeCol = GoldCol;
                }
            }
            else
            {
                sw.Append("OUTSIDE +"); sw.AppendFloat(outside, "F0"); sw.Append("m — ");
                sw.AppendInt(cleared); sw.Append(" CLEARED");
                if (cleared == 0 && clearanceRatio > 0.05f)
                {
                    sw.Append(" (AGGRO "); sw.AppendInt(aggroPct); sw.Append("%)");
                }
                if (provoked > 0)
                {
                    sw.Append(" / "); sw.AppendInt(provoked); sw.Append(" PROVOKED!");
                }
                else
                {
                    sw.Append("!");
                }
                safeCol = RedCol;
            }
            _hbCanvas.DrawText(sw.Span, x, y + 11f, 12.2f, safeCol, wght: 550f);
            y += 17f;
        }

        // Urgent Detection / Engine Thermal status (shown only when detected or ENG HOT/ENG SAG!)
        int detectedBy = session.LocalDetectedByCount;
        float engPerf = player.IsInDropPod ? 1.0f : player.Grid.ComputeEngineThermalPerformance();
        bool engHot = !player.IsInDropPod && player.Grid.IsEngineOverheating(0.70f);
        LastEngRowLeftEndX = x;
        LastEngTagRect = default;
        if (detectedBy > 0 || engHot)
        {
            if (detectedBy > 0)
            {
                sw = new SpanWriter(_scratch);
                sw.Append("DETECTED BY "); sw.AppendInt(detectedBy);
                float detW = _hbCanvas.MeasureTextWidth(sw.Span, 12.2f, wght: 550f);
                _hbCanvas.DrawText(sw.Span, x, y + 11f, 12.2f, RedCol, wght: 550f);
                LastEngRowLeftEndX = x + detW;
            }
            if (engHot)
            {
                ReadOnlySpan<char> engTag = engPerf <= 0.15f ? "ENG SAG!" : "ENG HOT";
                Color engCol = engPerf <= 0.15f ? RedCol : OrangeCol;
                float engW = _hbCanvas.MeasureTextWidth(engTag, 11f, wght: 700f);
                float tagX = rightX - engW;
                _hbCanvas.DrawText(engTag, tagX, y + 11f, 11f, engCol, wght: 700f);
                LastEngTagRect = new Rect2(tagX, y, engW, 14f);
            }
            y += 17f;
        }

        // Low-Gear Mechanical Scramble badge or Option A stall prompt
        LastScrambleTagRect = default;
        LastScrambleHintEmitted = false;
        if (!player.IsInDropPod && !player.Grid.Spec.IsVtol)
        {
            if (player.IsScrambling)
            {
                ReadOnlySpan<char> scrambleBadge = "LOW-GEAR SCRAMBLE";
                bool hotFlash = player.MaxThermalRatio >= 0.80f && ((int)(_vignetteTime * 6f) & 1) == 0;
                Color sCol = hotFlash ? RedCol : OrangeCol;
                float swW = _hbCanvas.MeasureTextWidth(scrambleBadge, 11.8f, wght: 700f);
                _hbCanvas.DrawText(scrambleBadge, x, y + 11f, 11.8f, sCol, wght: 700f);
                LastScrambleTagRect = new Rect2(x, y, swW, 15f);
                y += 17f;
            }
            else if (_scrambleStallSec >= ContenderScramble.StallPromptDelaySec)
            {
                float swW = _hbCanvas.MeasureTextWidth(_cachedScramblePrompt, 11.5f, wght: 650f);
                _hbCanvas.DrawText(_cachedScramblePrompt, x, y + 11f, 11.5f, GoldCol, wght: 650f);
                LastScrambleTagRect = new Rect2(x, y, swW, 15f);
                LastScrambleHintEmitted = true;
                y += 17f;
            }
        }

        // Urgent Wave / Respawn cutoff (FINAL RING or imminent <=10s)
        var wave = session.DropWaveState;
        if (wave.RespawnCutoffReached)
        {
            _hbCanvas.DrawText("FINAL RING — RESPAWNS CLOSED", x, y + 11f, 11.8f, RedCol, wght: 550f);
            y += 17f;
        }
        else if (wave.NextWaveAtSec is float nextWaveAt && (nextWaveAt - state.Time) <= 10f)
        {
            float eta = MathF.Max(0f, nextWaveAt - state.Time);
            sw = new SpanWriter(_scratch);
            sw.Append("PATRON WAVE "); sw.AppendInt(wave.NextWaveIndex);
            sw.Append(" IN "); sw.AppendFloat(eta, "F0");
            sw.Append("s  •  RESP "); sw.AppendInt(player.RespawnsRemaining);
            _hbCanvas.DrawText(sw.Span, x, y + 11f, 11.8f, GoldCol, wght: 550f);
            y += 17f;
        }

        // Degraded MP status only (!Connected, LastError, or PingMs > 120)
        if (net.Mode != NetworkMode.Solo &&
            (!net.Connected || !string.IsNullOrWhiteSpace(net.LastError) || net.PingMs > 120))
        {
            float maxNetW = MathF.Max(80f, rightX - x);
            if (!net.Connected || !string.IsNullOrWhiteSpace(net.LastError))
            {
                string errText = !string.IsNullOrWhiteSpace(net.LastError) ? net.LastError : net.StateLabel;
                ReadOnlySpan<char> errSpan = TruncateWithEllipsis(errText, maxNetW, 11.5f, 550f, _scratch);
                _hbCanvas.DrawText(errSpan, x, y + 11f, 11.5f, !string.IsNullOrWhiteSpace(net.LastError) ? RedCol : OrangeCol, wght: 550f);
            }
            else
            {
                sw = new SpanWriter(_scratch);
                sw.Append("HIGH PING "); sw.AppendInt(net.PingMs); sw.Append(" ms");
                _hbCanvas.DrawText(sw.Span, x, y + 11f, 11.5f, OrangeCol, wght: 550f);
            }
            y += 17f;
        }

        // Active stationary repair channel progress bar (only while channeling)
        if (!player.IsInDropPod && player.RepairChannelKind != FieldRepairKind.None)
        {
            float chDur = MathF.Max(0.1f, MatchState.GetRepairChannelDurationSec(player.RepairChannelKind));
            float chFrac = Math.Clamp(player.RepairChannelElapsedSec / chDur, 0f, 1f);
            float remSec = MathF.Max(0f, chDur - player.RepairChannelElapsedSec);
            Color chCol = player.RepairChannelKind == FieldRepairKind.InstantCoreKit ? RepairNanokitCol : RepairPatchCol;

            sw = new SpanWriter(_scratch);
            sw.Append(player.RepairChannelKind == FieldRepairKind.InstantCoreKit ? "NANOKIT " : "PATCH ");
            sw.AppendFloat(remSec, "F1");
            sw.Append("s");
            ReadOnlySpan<char> chSpan = sw.Span;
            float chLabelW = _hbCanvas.MeasureTextWidth(chSpan, 11.5f, wght: 650f);
            float chBarW = MathF.Max(80f, rightX - x - chLabelW - 10f);
            _hbCanvas.DrawRectFilled(x, y + 2f, chBarW, 13f, BgInner);
            _hbCanvas.DrawRectOutline(x, y + 2f, chBarW, 13f, 1.0f, chCol);
            if (chFrac > 0.001f)
            {
                _hbCanvas.DrawRectFilled(x + 1f, y + 3f, MathF.Max(1f, (chBarW - 2f) * chFrac), 11f, chCol);
            }
            _hbCanvas.DrawText(chSpan, x + chBarW + 8f, y + 13f, 11.5f, chCol, wght: 650f);
            y += 20f;
        }

        // Active Hold [E] chassis-swap channel progress bar (only while holding)
        if (!player.IsInDropPod && player.ChassisSwapChannelSec > 0f)
        {
            float swFrac = Math.Clamp(player.ChassisSwapChannelSec / MatchState.ChassisSwapChannelDurationSec, 0f, 1f);
            sw = new SpanWriter(_scratch);
            sw.Append("[HOLD ");
            sw.Append(_cachedInteractLabel);
            sw.Append("] SWAP ");
            sw.AppendInt(Math.Clamp((int)MathF.Round(swFrac * 100f), 0, 100));
            sw.Append("%");
            ReadOnlySpan<char> swSpan = sw.Span;
            float swLabelW = _hbCanvas.MeasureTextWidth(swSpan, 11.5f, wght: 650f);
            float swBarW = MathF.Max(80f, rightX - x - swLabelW - 10f);
            _hbCanvas.DrawRectFilled(x, y + 2f, swBarW, 13f, BgInner);
            _hbCanvas.DrawRectOutline(x, y + 2f, swBarW, 13f, 1.0f, CyanCol);
            if (swFrac > 0.001f)
            {
                _hbCanvas.DrawRectFilled(x + 1f, y + 3f, MathF.Max(1f, (swBarW - 2f) * swFrac), 11f, CyanCol);
            }
            _hbCanvas.DrawText(swSpan, x + swBarW + 8f, y + 13f, 11.5f, CyanCol, wght: 650f);
            y += 20f;
        }

        // Active interaction or Drop Pod steer prompt
        if (_promptLines.Count > 0)
        {
            y += 4f;
            for (int i = 0; i < _promptLines.Count; i++)
            {
                _hbCanvas.DrawText(_promptLines[i], x, y + 11f, 12f, CyanCol, wght: 550f);
                y += 16f;
            }
        }
    }

    // -------------------------------------------------------------------------
    // 2. Top-Right Radar Panel (0 GC allocs)
    // -------------------------------------------------------------------------
    private void EnsureSionRadarTextureLoaded()
    {
        if (_sionRadarLoadAttempted)
        {
            return;
        }
        _sionRadarLoadAttempted = true;
        try
        {
            string sionDir = SionMapLoader.LocateSionDirectory();
            string mapPath = System.IO.Path.Combine(sionDir, "sion_tactical_map.png");
            if (!System.IO.File.Exists(mapPath))
            {
                GD.Print($"Hud: Sion tactical minimap texture not found at {mapPath}; using fallback radar disc.");
                return;
            }
            var img = Image.LoadFromFile(mapPath);
            if (img is null || img.IsEmpty())
            {
                GD.PushWarning($"Hud: failed to decode Sion tactical minimap from {mapPath}");
                return;
            }
            img.GenerateMipmaps();
            _sionRadarTex = ImageTexture.CreateFromImage(img);
            _radarMapMat.SetShaderParameter("map_tex", _sionRadarTex);
            GD.Print($"Hud: loaded Sion tactical minimap ({img.GetWidth()}x{img.GetHeight()}) from {mapPath}");
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Hud: exception loading Sion tactical minimap: {ex.Message}");
        }
    }

    private void EmitTopRightRadarPanel(IClientArenaSession session, MatchState state)
    {
        TacticalRadarMode radarMode = _gameSettings?.RadarMode ?? TacticalRadarMode.PlayerRelative;
        bool playerRelative = radarMode == TacticalRadarMode.PlayerRelative;

        Vector2 center = new(_topRightRect.Position.X + _topRightRect.Size.X * 0.5f, _topRightRect.Position.Y + _topRightRect.Size.Y * 0.5f);
        const float radius = 100f;
        float arenaHalf = MathF.Max(1f, state.Terrain.MapHalfExtent);
        float scale = playerRelative
            ? (radius / TacticalRadarMath.TacticalRadiusMeters)
            : (radius / arenaHalf);
        float cameraYaw = _getCameraYaw();
        int localId = session.LocalContenderId;
        float playerX = 0f;
        float playerZ = 0f;
        if (localId >= 0 && localId < state.Contenders.Count)
        {
            var (lPos, _, _) = session.GetInterpolatedContenderPose(localId, _syncAlpha);
            playerX = lPos.X;
            playerZ = lPos.Z;
        }

        bool isSion = state.MapKind == ArenaMapKind.Sion;
        if (isSion)
        {
            EnsureSionRadarTextureLoaded();
        }
        bool hasMap = isSion && _sionRadarTex is not null;

        if (_radarMapRect is not null && _radarMapMat is not null)
        {
            if (_radarMapRect.Position != _topRightRect.Position) _radarMapRect.Position = _topRightRect.Position;
            if (_radarMapRect.Size != _topRightRect.Size) _radarMapRect.Size = _topRightRect.Size;
            _radarMapRect.Visible = Visible && !_killCamActive;
            _radarMapMat.SetShaderParameter("has_map", hasMap);
            _radarMapMat.SetShaderParameter("world_center", playerRelative ? new Vector2(playerX, playerZ) : Vector2.Zero);
            _radarMapMat.SetShaderParameter("world_radius", playerRelative ? TacticalRadarMath.TacticalRadiusMeters : arenaHalf);
            _radarMapMat.SetShaderParameter("map_half_extent", arenaHalf);
            _radarMapMat.SetShaderParameter("cam_sin", MathF.Sin(cameraYaw));
            _radarMapMat.SetShaderParameter("cam_cos", MathF.Cos(cameraYaw));
            _radarMapMat.SetShaderParameter("north_up", !playerRelative);
            _radarMapMat.SetShaderParameter("panel_size_px", _topRightRect.Size.X);
            _radarMapMat.SetShaderParameter("disc_radius_px", radius);
            _radarMapMat.SetShaderParameter("time_sec", _vignetteTime);

            _hbCanvas.DrawPanelFrame(_topRightRect, BgDark, BorderCol, OrangeCol, cornerLen: 12f, borderPx: 1.5f, drawBg: false);
        }
        else
        {
            _hbCanvas.DrawPanelFrame(_topRightRect, BgDark, BorderCol, OrangeCol, cornerLen: 12f, borderPx: 1.5f);
            _hbCanvas.DrawCircleFilled(center.X, center.Y, radius, BgInner);
        }
        _hbCanvas.DrawCircleRing(center.X, center.Y, radius, 1.5f, hasMap ? new Color(BorderCol.R, BorderCol.G, BorderCol.B, 0.92f) : BorderCol);

        if (playerRelative)
        {
            // Faint 200 m inner range ring
            float innerRingR = TacticalRadarMath.InnerRangeRingMeters * scale;
            _hbCanvas.DrawCircleRing(center.X, center.Y, innerRingR, 1.0f, new Color(BorderCol.R, BorderCol.G, BorderCol.B, hasMap ? 0.34f : 0.48f));

            // Subtle forward camera FOV wedge pointing strictly UP (-Y)
            const float halfFovRad = 29f * MathF.PI / 180f;
            float wedgeLen = radius * 0.62f;
            float wx = MathF.Sin(halfFovRad) * wedgeLen;
            float wy = MathF.Cos(halfFovRad) * wedgeLen;
            Color wedgeCol = new(CyanCol.R, CyanCol.G, CyanCol.B, 0.24f);
            _hbCanvas.DrawLineSegment(center.X, center.Y, center.X - wx, center.Y - wy, 1.0f, wedgeCol);
            _hbCanvas.DrawLineSegment(center.X, center.Y, center.X + wx, center.Y - wy, 1.0f, wedgeCol);
            _hbCanvas.DrawLineSegment(center.X, center.Y - radius, center.X, center.Y - radius + 5f, 1.6f, new Color(CyanCol.R, CyanCol.G, CyanCol.B, 0.72f));
        }

        // Safe Circle clipped strictly to radar disc
        Vector2 safeCenter = ToRadarPoint(center, scale, state.Spectators.SafeCenterX, state.Spectators.SafeCenterZ, cameraYaw, playerX, playerZ, radarMode);
        float safePx = state.Spectators.SafeRadius * scale;
        var clipKind = TacticalRadarMath.TryClipCircleToDisc(
            new System.Numerics.Vector2(center.X, center.Y),
            radius - 1.5f,
            new System.Numerics.Vector2(safeCenter.X, safeCenter.Y),
            safePx,
            out float safeStartRad,
            out float safeEndRad);
        if (clipKind == CircleDiscClipKind.FullCircle)
        {
            _hbCanvas.DrawCircleRing(safeCenter.X, safeCenter.Y, safePx, 1.6f, OrangeCol);
        }
        else if (clipKind == CircleDiscClipKind.Arc)
        {
            const int arcSegs = 24;
            float prevX = safeCenter.X + MathF.Cos(safeStartRad) * safePx;
            float prevY = safeCenter.Y + MathF.Sin(safeStartRad) * safePx;
            for (int s = 1; s <= arcSegs; s++)
            {
                float ang = safeStartRad + (safeEndRad - safeStartRad) * (s / (float)arcSegs);
                float nextX = safeCenter.X + MathF.Cos(ang) * safePx;
                float nextY = safeCenter.Y + MathF.Sin(ang) * safePx;
                _hbCanvas.DrawLineSegment(prevX, prevY, nextX, nextY, 1.6f, OrangeCol);
                prevX = nextX;
                prevY = nextY;
            }
        }

        // ALL Ground drops (Chassis = cyan square 4.5px, Repair = emerald square / aqua diamond, Imperial = gold diamond, Standard = amber/olive pip)
        int dropRadarCount = 0;
        float contestedPulse = 0.55f + 0.45f * MathF.Sin(_vignetteTime * 6.5f);
        for (int i = 0; i < state.GroundDrops.Count; i++)
        {
            var d = state.GroundDrops[i];
            if (d.PickedUp || !d.HasPayload) continue;
            var p = ClampToRadarDisc(
                center,
                MathF.Max(4f, radius - 4.5f),
                ToRadarPoint(center, scale, d.X, d.Z, cameraYaw, playerX, playerZ, radarMode));
            if (d.IsContested)
            {
                Color ringCol = new(GoldCol.R, GoldCol.G, GoldCol.B, 0.55f + 0.40f * contestedPulse);
                _hbCanvas.DrawCircleRing(p.X, p.Y, 6.2f + 1.2f * contestedPulse, 1.3f, ringCol);
            }
            if (d.Chassis is not null)
            {
                _hbCanvas.DrawRectFilled(p.X - 2.25f, p.Y - 2.25f, 4.5f, 4.5f, CyanCol);
            }
            else if (d.RepairKind == FieldRepairKind.InstantCoreKit)
            {
                _hbCanvas.DrawDiamond(p.X, p.Y, 5.2f, RepairNanokitCol);
                _hbCanvas.DrawCircleFilled(p.X, p.Y, 1.6f, Colors.White);
            }
            else if (d.RepairKind == FieldRepairKind.SlowPatch)
            {
                _hbCanvas.DrawRectFilled(p.X - 2.4f, p.Y - 2.4f, 4.8f, 4.8f, RepairPatchCol);
                _hbCanvas.DrawLineSegment(p.X - 1.8f, p.Y, p.X + 1.8f, p.Y, 1.1f, BgDark);
                _hbCanvas.DrawLineSegment(p.X, p.Y - 1.8f, p.X, p.Y + 1.8f, 1.1f, BgDark);
            }
            else if (d.Module is { IsImperial: true })
            {
                _hbCanvas.DrawDiamond(p.X, p.Y, 4.5f, GoldCol);
            }
            else if (d.Module is not null)
            {
                Color dropCol = d.Module.Kind == HardpointKind.Weapon ? DropWeaponAmberCol : OliveCol;
                _hbCanvas.DrawCircleFilled(p.X, p.Y, 3.5f, BgDark);
                _hbCanvas.DrawCircleFilled(p.X, p.Y, 2.3f, dropCol);
            }
            dropRadarCount++;
        }
        LastDropRadarCount = dropRadarCount;

        // Active descending Orbital Pods
        var pods = session.ActivePods;
        for (int i = 0; i < pods.Count; i++)
        {
            var pod = pods[i];
            if (pod.Phase == OrbitalPodPhase.Popped) continue;
            float podX = pod.X;
            float podZ = pod.Z;
            if (session.TryGetInterpolatedPodPose(pod.PodId, _syncAlpha, out var podPos, out _, out _))
            {
                podX = podPos.X;
                podZ = podPos.Z;
            }
            var pp = ClampToRadarDisc(
                center,
                MathF.Max(4f, radius - 5f),
                ToRadarPoint(center, scale, podX, podZ, cameraYaw, playerX, playerZ, radarMode));
            if (pod.PodKind == OrbitalPodKind.Contender)
            {
                bool isLocalPod = pod.ContenderId == localId;
                bool isAllyPod = !isLocalPod && state.AreAllies(localId, pod.ContenderId);
                if (isAllyPod)
                {
                    _hbCanvas.DrawDiamond(pp.X, pp.Y, 4.6f, AlliedCol);
                }
                else
                {
                    Color pCol = isLocalPod ? OliveCol : OrangeCol;
                    float sz = isLocalPod ? 10.5f : 7.0f;
                    float podAng = -MathF.PI * 0.5f;
                    _hbCanvas.DrawChevron(pp.X, pp.Y, sz, podAng, pCol);
                }
            }
            else
            {
                bool isImp = pod.WaveIndex > 0 || pod.Module?.IsImperial == true;
                _hbCanvas.DrawDiamond(pp.X, pp.Y, 3.2f, isImp ? GoldCol : CyanCol);
            }
        }

        // Spectator Wall (LOS / Tourist horizon rule / 5s ghost memory)
        var specs = state.Spectators.Spectators;
        for (int i = 0; i < specs.Count; i++)
        {
            var s = specs[i];
            if (!s.Alive) continue;

            if (!session.TryGetLocalSpectatorContact(s.Id, out var mem) || !MatchState.IsContactOnRadar(in mem)) continue;

            bool live = mem.VisibleToPlayer;
            bool hasLivePos = session.IsSpectatorVisible(s.Id) && (live || mem.FaintHorizonPing);
            if (!hasLivePos && !mem.HasEverBeenSeen) continue;

            float drawX = hasLivePos ? s.X : mem.LastSeenX;
            float drawZ = hasLivePos ? s.Z : mem.LastSeenZ;
            float blipR = 1.6f + s.RadarSignature * 3.1f;
            float specClampR = MathF.Max(4f, radius - blipR - 1f);
            var p = ClampToRadarDisc(
                center,
                specClampR,
                ToRadarPoint(center, scale, drawX, drawZ, cameraYaw, playerX, playerZ, radarMode));

            Color col = s.Tier switch
            {
                SpectatorTier.Tourist => GoldCol,
                SpectatorTier.Patron => PatronColor,
                _ => RedCol
            };

            if (live && s.Stance != SpectatorStance.Neutral && s.HasTargetLos && s.TargetContenderId.HasValue)
            {
                int tid = s.TargetContenderId.Value;
                if (tid >= 0 && tid < state.Contenders.Count && state.Contenders[tid].Alive)
                {
                    var tgt = state.Contenders[tid];
                    bool targetVisible = tgt.Id == localId ||
                        (session.IsContenderVisible(tgt.Id) && session.TryGetLocalContenderContact(tgt.Id, out var tgtMem) && tgtMem.VisibleToPlayer);
                    if (targetVisible)
                    {
                        float tgtClampR = MathF.Max(4f, radius - (tgt.Id == localId ? 7.5f : 4.3f));
                        var tp = ClampToRadarDisc(
                            center,
                            tgtClampR,
                            ToRadarPoint(center, scale, tgt.X, tgt.Z, cameraYaw, playerX, playerZ, radarMode));
                        _hbCanvas.DrawLineSegment(p.X, p.Y, tp.X, tp.Y, 1.3f, new Color(RedCol.R, RedCol.G, RedCol.B, 0.65f));
                    }
                }
                col = RedCol;
            }

            if (!live)
            {
                float alpha = mem.FaintHorizonPing
                    ? 0.42f
                    : Math.Clamp((1f - mem.LastSeenAge / MatchState.ContactGhostDuration) * 0.48f, 0.08f, 0.48f);
                Color ghostCol = mem.FaintHorizonPing ? GoldCol : col;
                _hbCanvas.DrawCircleFilled(p.X, p.Y, blipR, new Color(ghostCol.R, ghostCol.G, ghostCol.B, alpha));
            }
            else
            {
                _hbCanvas.DrawCircleFilled(p.X, p.Y, blipR, col);
            }
        }

        // Contenders (player live chevron; allies diamond; rivals LOS + 5s ghost memory)
        for (int i = 0; i < state.Contenders.Count; i++)
        {
            var c = state.Contenders[i];
            if (!c.IsGroundedActive) continue;

            if (c.Id == localId)
            {
                Vector2 p;
                if (playerRelative)
                {
                    p = center;
                }
                else
                {
                    float playerClampR = MathF.Max(4f, radius - 6.5f - 1f);
                    p = ClampToRadarDisc(
                        center,
                        playerClampR,
                        ToRadarPoint(center, scale, playerX, playerZ, cameraYaw, playerX, playerZ, radarMode));
                }
                var dir = TacticalRadarMath.WorldDirectionToRadarScreen(
                    MathF.Sin(c.Yaw),
                    MathF.Cos(c.Yaw),
                    cameraYaw,
                    radarMode);
                float ang = MathF.Atan2(dir.Y, dir.X);
                _hbCanvas.DrawChevron(p.X, p.Y, 12.5f, ang, OliveCol);
                continue;
            }

            if (state.AreAllies(localId, c.Id))
            {
                float allyClampR = MathF.Max(4f, radius - 4.6f - 1f);
                var (aPos, _, _) = session.GetInterpolatedContenderPose(c.Id, _syncAlpha);
                var p = ClampToRadarDisc(
                    center,
                    allyClampR,
                    ToRadarPoint(center, scale, aPos.X, aPos.Z, cameraYaw, playerX, playerZ, radarMode));
                _hbCanvas.DrawDiamond(p.X, p.Y, 4.6f, AlliedCol);
                continue;
            }

            if (!session.TryGetLocalContenderContact(c.Id, out var mem) || !MatchState.IsContactOnRadar(in mem)) continue;

            if (mem.VisibleToPlayer)
            {
                float rivalClampR = MathF.Max(4f, radius - 3.3f - 1f);
                float rx = session.IsContenderVisible(c.Id) ? c.X : mem.LastSeenX;
                float rz = session.IsContenderVisible(c.Id) ? c.Z : mem.LastSeenZ;
                var p = ClampToRadarDisc(
                    center,
                    rivalClampR,
                    ToRadarPoint(center, scale, rx, rz, cameraYaw, playerX, playerZ, radarMode));
                _hbCanvas.DrawCircleFilled(p.X, p.Y, 3.3f, OrangeCol);
            }
            else
            {
                float ghostClampR = MathF.Max(4f, radius - 2.8f - 1f);
                var p = ClampToRadarDisc(
                    center,
                    ghostClampR,
                    ToRadarPoint(center, scale, mem.LastSeenX, mem.LastSeenZ, cameraYaw, playerX, playerZ, radarMode));
                float alpha = Math.Clamp((1f - mem.LastSeenAge / MatchState.ContactGhostDuration) * 0.48f, 0.08f, 0.48f);
                _hbCanvas.DrawCircleFilled(p.X, p.Y, 2.8f, new Color(OrangeCol.R, OrangeCol.G, OrangeCol.B, alpha));
            }
        }

        // Orbiting (PlayerRelative) or fixed (NorthUp) North compass pip on perimeter ring
        var northDir = TacticalRadarMath.ComputeNorthCompassDir(cameraYaw, radarMode);
        float compassR = radius - 1f;
        float nx = center.X + northDir.X * compassR;
        float ny = center.Y + northDir.Y * compassR;
        _hbCanvas.DrawCircleFilled(nx, ny, 7.5f, BgDark);
        _hbCanvas.DrawCircleRing(nx, ny, 7.5f, 1.1f, CyanCol);
        float nw = _hbCanvas.MeasureTextWidth("N", 9f, wght: 700f);
        _hbCanvas.DrawText("N", nx - nw * 0.5f, ny + 3.2f, 9f, CyanCol, wght: 700f);
    }

    private static Vector2 ToRadarPoint(
        Vector2 center,
        float scale,
        float wx,
        float wz,
        float camYaw,
        float playerX,
        float playerZ,
        TacticalRadarMode mode)
    {
        var pt = TacticalRadarMath.WorldPointToRadar(
            new System.Numerics.Vector2(center.X, center.Y),
            scale,
            wx,
            wz,
            camYaw,
            playerX,
            playerZ,
            mode);
        return new Vector2(pt.X, pt.Y);
    }

    private static Vector2 ClampToRadarDisc(Vector2 center, float maxRadius, Vector2 pt)
    {
        var clamped = TacticalRadarMath.ClampToRadarDisc(
            new System.Numerics.Vector2(center.X, center.Y),
            maxRadius,
            new System.Numerics.Vector2(pt.X, pt.Y));
        return new Vector2(clamped.X, clamped.Y);
    }

    // -------------------------------------------------------------------------
    // 3. Crosshair, Heat Arc, Incoming Hit Arcs, Hit-Marker X, Pod Altimeter
    // -------------------------------------------------------------------------
    private void EmitCrosshairAndCombatFeedback(
        MatchState state,
        ContenderState player,
        OrbitalPod? localPod,
        Vector2 center)
    {
        const float gap = 6f;
        const float tick = 10f;
        bool allDisabled = player.Alive &&
            player.InArcWeaponCount == 0 && player.OutOfArcWeaponCount == 0 && player.DisabledWeaponCount > 0;
        bool outOfArc = player.Alive && player.AllWeaponsOutOfArc;
        Color retCol = (outOfArc || allDisabled)
            ? new Color(RedCol.R, RedCol.G, RedCol.B, 0.95f)
            : new Color(TextLight.R, TextLight.G, TextLight.B, 0.88f);

        _hbCanvas.DrawCircleFilled(center.X, center.Y, 1.8f, retCol);
        _hbCanvas.DrawLineSegment(center.X - gap - tick, center.Y, center.X - gap, center.Y, 1.6f, retCol);
        _hbCanvas.DrawLineSegment(center.X + gap, center.Y, center.X + gap + tick, center.Y, 1.6f, retCol);
        _hbCanvas.DrawLineSegment(center.X, center.Y - gap - tick, center.X, center.Y - gap, 1.6f, retCol);
        _hbCanvas.DrawLineSegment(center.X, center.Y + gap, center.X, center.Y + gap + tick, 1.6f, retCol);

        // Subtle zero-GC optical magnification readout & scope bracket ticks when optically zoomed (2x / 4x)
        float optMag = _getOpticalZoomMag?.Invoke() ?? 1f;
        if (optMag > 1.04f && player.Alive && !player.IsInDropPod)
        {
            Color optCol = new(CyanCol.R, CyanCol.G, CyanCol.B, 0.72f);
            Color optTickCol = new(CyanCol.R, CyanCol.G, CyanCol.B, 0.34f);
            const float bracketR = 38f;
            const float bracketLen = 7f;
            _hbCanvas.DrawLineSegment(center.X - bracketR, center.Y - bracketLen, center.X - bracketR, center.Y + bracketLen, 1.4f, optTickCol);
            _hbCanvas.DrawLineSegment(center.X + bracketR, center.Y - bracketLen, center.X + bracketR, center.Y + bracketLen, 1.4f, optTickCol);
            _hbCanvas.DrawLineSegment(center.X - bracketR, center.Y - bracketLen, center.X - bracketR + 4f, center.Y - bracketLen, 1.4f, optTickCol);
            _hbCanvas.DrawLineSegment(center.X - bracketR, center.Y + bracketLen, center.X - bracketR + 4f, center.Y + bracketLen, 1.4f, optTickCol);
            _hbCanvas.DrawLineSegment(center.X + bracketR - 4f, center.Y - bracketLen, center.X + bracketR, center.Y - bracketLen, 1.4f, optTickCol);
            _hbCanvas.DrawLineSegment(center.X + bracketR - 4f, center.Y + bracketLen, center.X + bracketR, center.Y + bracketLen, 1.4f, optTickCol);

            SpanWriter optSw = new(_scratch);
            optSw.Append("OPT ");
            optSw.AppendInt((int)MathF.Round(optMag));
            optSw.Append("X");
            _hbCanvas.DrawText(optSw.Span, center.X + 49f, center.Y + 5f, 10.5f, ShadowCol, wght: 650f);
            _hbCanvas.DrawText(optSw.Span, center.X + 48f, center.Y + 4f, 10.5f, optCol, wght: 650f);
        }

        // Outgoing hit-marker X-flash
        if (_hitMarkerRemaining > 0f && _hitMarkerDuration > 0.001f && _hitMarkerKind != HitMarkerKind.None)
        {
            float frac = Math.Clamp(_hitMarkerRemaining / _hitMarkerDuration, 0f, 1f);
            float pop = 1.0f + (1.0f - frac) * 0.25f;
            Color xCol = _hitMarkerKind switch
            {
                HitMarkerKind.Kill => new Color(RedCol.R, RedCol.G, RedCol.B, frac * 0.98f),
                HitMarkerKind.Core => new Color(1.0f, 0.28f, 0.16f, frac * 0.95f),
                _ => new Color(1.0f, 0.95f, 0.78f, frac * 0.92f)
            };
            float xWidth = _hitMarkerKind == HitMarkerKind.Armor ? 2.0f : 2.8f;
            float rIn = 6.5f * pop;
            float rOut = (_hitMarkerKind == HitMarkerKind.Armor ? 13.5f : 15.5f) * pop;
            const float diag = 0.70710678f;
            for (int q = 0; q < 4; q++)
            {
                float sx = (q & 1) == 0 ? 1f : -1f;
                float sy = (q & 2) == 0 ? 1f : -1f;
                Vector2 dir = new(sx * diag, sy * diag);
                _hbCanvas.DrawLineSegment(
                    center.X + dir.X * rIn, center.Y + dir.Y * rIn,
                    center.X + dir.X * rOut, center.Y + dir.Y * rOut,
                    xWidth, xCol);
                if (_hitMarkerKind == HitMarkerKind.Kill)
                {
                    _hbCanvas.DrawLineSegment(
                        center.X + dir.X * (rOut + 4f), center.Y + dir.Y * (rOut + 4f),
                        center.X + dir.X * (rOut + 10.5f), center.Y + dir.Y * (rOut + 10.5f),
                        2.2f, new Color(GoldCol.R, GoldCol.G, GoldCol.B, frac * 0.95f));
                }
            }
        }

        if (allDisabled)
        {
            ReadOnlySpan<char> msg = "WEAPONS STRIPPED";
            float mw = _hbCanvas.MeasureTextWidth(msg, 11.5f, wght: 600f);
            _hbCanvas.DrawText(msg, center.X - mw * 0.5f, center.Y + 38f, 11.5f, RedCol, wght: 600f);
        }
        else if (outOfArc)
        {
            ReadOnlySpan<char> msg = "OUT OF ARC";
            float mw = _hbCanvas.MeasureTextWidth(msg, 11.5f, wght: 600f);
            _hbCanvas.DrawText(msg, center.X - mw * 0.5f, center.Y + 38f, 11.5f, RedCol, wght: 600f);
        }

        if (player.TargetLock.IncomingMissileLock)
        {
            float pulse = 0.65f + 0.35f * MathF.Sin(_vignetteTime * 10f);
            ReadOnlySpan<char> warnTxt = "INCOMING LOCK";
            float ww = _hbCanvas.MeasureTextWidth(warnTxt, 11.5f, wght: 700f);
            Color warnCol = new(RedCol.R, RedCol.G, RedCol.B, pulse);
            _hbCanvas.DrawText(warnTxt, center.X - ww * 0.5f + 1f, center.Y - 61f, 11.5f, ShadowCol, wght: 700f);
            _hbCanvas.DrawText(warnTxt, center.X - ww * 0.5f, center.Y - 62f, 11.5f, warnCol, wght: 700f);
        }

        if (_repairShimmerRemaining > 0.005f)
        {
            float alpha = Math.Clamp(_repairShimmerRemaining / 0.40f, 0f, 1f) * 0.22f;
            Color edgeCol = new(_repairToastColor.R, _repairToastColor.G, _repairToastColor.B, alpha);
            const float edgeW = 10f;
            float vpW = center.X * 2f;
            float vpH = center.Y * 2f;
            _hbCanvas.DrawRectFilled(0f, 0f, vpW, edgeW, edgeCol);
            _hbCanvas.DrawRectFilled(0f, vpH - edgeW, vpW, edgeW, edgeCol);
            _hbCanvas.DrawRectFilled(0f, edgeW, edgeW, MathF.Max(0f, vpH - edgeW * 2f), edgeCol);
            _hbCanvas.DrawRectFilled(vpW - edgeW, edgeW, edgeW, MathF.Max(0f, vpH - edgeW * 2f), edgeCol);
        }

        if (_repairToastRemaining > 0.01f && !string.IsNullOrEmpty(_repairToastText))
        {
            float toastAlpha = Math.Clamp(_repairToastRemaining / 0.45f, 0f, 1f);
            ReadOnlySpan<char> toastSpan = _repairToastText.AsSpan();
            float tw = _hbCanvas.MeasureTextWidth(toastSpan, 11.5f, wght: 700f);
            Color tCol = new(_repairToastColor.R, _repairToastColor.G, _repairToastColor.B, toastAlpha);
            Color tShadow = new(ShadowCol.R, ShadowCol.G, ShadowCol.B, ShadowCol.A * toastAlpha);
            float ty = center.Y + 62f;
            _hbCanvas.DrawText(toastSpan, center.X - tw * 0.5f + 1f, ty + 1f, 11.5f, tShadow, wght: 700f);
            _hbCanvas.DrawText(toastSpan, center.X - tw * 0.5f, ty, 11.5f, tCol, wght: 700f);
        }

        if (_hardpointLostToastRemaining > 0.01f && _hardpointLostToastLen > 0)
        {
            float lostAlpha = Math.Clamp(_hardpointLostToastRemaining / 0.45f, 0f, 1f);
            ReadOnlySpan<char> lostSpan = _hardpointLostToastBuf.AsSpan(0, _hardpointLostToastLen);
            float lw = _hbCanvas.MeasureTextWidth(lostSpan, 12.0f, wght: 750f);
            float lx = center.X - lw * 0.5f;
            float ly = center.Y - 96f;
            Color bgCol = new(BgDark.R, BgDark.G, BgDark.B, 0.84f * lostAlpha);
            Color borderCol = new(RedCol.R, RedCol.G, RedCol.B, 0.86f * lostAlpha);
            Color lostCol = new(
                MathF.Min(1f, RedCol.R * 0.55f + OrangeCol.R * 0.45f),
                MathF.Min(1f, RedCol.G * 0.55f + OrangeCol.G * 0.45f),
                MathF.Min(1f, RedCol.B * 0.55f + OrangeCol.B * 0.45f),
                lostAlpha);
            Color lShadow = new(ShadowCol.R, ShadowCol.G, ShadowCol.B, ShadowCol.A * lostAlpha);
            _hbCanvas.DrawRectFilled(lx - 10f, ly - 15f, lw + 20f, 22f, bgCol);
            _hbCanvas.DrawRectOutline(lx - 10f, ly - 15f, lw + 20f, 22f, 1.4f, borderCol);
            _hbCanvas.DrawText(lostSpan, lx + 1f, ly + 1f, 12.0f, lShadow, wght: 750f);
            _hbCanvas.DrawText(lostSpan, lx, ly, 12.0f, lostCol, wght: 750f);
        }

        if (!player.Alive)
        {
            return;
        }

        if (player.IsInDropPod)
        {
            float agl = localPod is not null ? MathF.Max(0f, localPod.LastAgl) : 0f;
            float vel = localPod is not null ? MathF.Max(0f, -localPod.VelY) : 0f;
            float horizSpeed = localPod is not null
                ? MathF.Sqrt(localPod.VelX * localPod.VelX + localPod.VelZ * localPod.VelZ)
                : player.Speed;
            bool burning = localPod?.Phase == OrbitalPodPhase.RetroBurn;
            Color bracketCol = burning ? OrangeCol : CyanCol;

            float startAlt = OrbitalPodPreset.GetStartAltAgl(OrbitalPodKind.Contender, state.MapKind);
            float altFrac = Math.Clamp(agl / MathF.Max(1f, startAlt), 0f, 1f);
            const float barX = 72f;
            const float barH = 76f;
            float topY = center.Y - barH * 0.5f;
            Color trackCol = new(BorderCol.R, BorderCol.G, BorderCol.B, 0.55f);
            _hbCanvas.DrawLineSegment(center.X - barX, topY, center.X - barX, topY + barH, 2.0f, trackCol);
            _hbCanvas.DrawLineSegment(center.X + barX, topY, center.X + barX, topY + barH, 2.0f, trackCol);

            float fillH = barH * altFrac;
            if (fillH > 0.5f)
            {
                _hbCanvas.DrawLineSegment(center.X - barX, topY + barH - fillH, center.X - barX, topY + barH, 3.0f, bracketCol);
                _hbCanvas.DrawLineSegment(center.X + barX, topY + barH - fillH, center.X + barX, topY + barH, 3.0f, bracketCol);
            }

            SpanWriter sw = new(_scratch);
            sw.Append("ALT "); sw.AppendFloat(agl, "F0"); sw.Append("m | HORIZ ");
            sw.AppendFloat(horizSpeed, "F0"); sw.Append(" m/s | VERT ");
            sw.AppendFloat(vel, "F0"); sw.Append(" m/s");
            float tw = _hbCanvas.MeasureTextWidth(sw.Span, 11.5f, wght: 500f);
            _hbCanvas.DrawText(sw.Span, center.X - tw * 0.5f, center.Y + 56f, 11.5f, bracketCol, wght: 500f);

            if (burning)
            {
                ReadOnlySpan<char> burnTxt = "RETRO BURN ACTIVE";
                float bw = _hbCanvas.MeasureTextWidth(burnTxt, 11.5f, wght: 650f);
                _hbCanvas.DrawText(burnTxt, center.X - bw * 0.5f, center.Y - 50f, 11.5f, OrangeCol, wght: 650f);
            }
            return;
        }

        // Thermal heat-arc indicator around crosshair
        float heatRatio = 0f;
        float bestWeaponRatio = -1f;
        float plateauLowR = 0f;
        float plateauHighR = 0f;
        bool hasWeaponPlateau = false;
        bool overPlateau = false;
        bool anyWeaponLocked = false;
        bool anyModuleOverheat = false;
        var mounted = player.Grid.Mounted;
        for (int i = 0; i < mounted.Count; i++)
        {
            var m = mounted[i];
            if (m.ThermalLocked)
            {
                anyWeaponLocked = true;
                anyModuleOverheat = true;
            }
            if (m.CurrentTemp > m.Spec.OptimalTemp + m.Spec.PlateauWidth * 0.6f)
            {
                anyModuleOverheat = true;
            }
            if (m.Spec.Kind == HardpointKind.Weapon)
            {
                float denom = MathF.Max(1f, m.Spec.MaxTemp - ChassisGrid.AmbientTemp);
                float r = Math.Clamp(
                    (m.CurrentTemp - ChassisGrid.AmbientTemp) / denom,
                    0f, 1f);
                if (r > heatRatio) heatRatio = r;
                if (r > bestWeaponRatio)
                {
                    bestWeaponRatio = r;
                    float halfP = m.Spec.PlateauWidth * 0.5f;
                    plateauLowR = Math.Clamp((m.Spec.OptimalTemp - halfP - ChassisGrid.AmbientTemp) / denom, 0f, 1f);
                    plateauHighR = Math.Clamp((m.Spec.OptimalTemp + halfP - ChassisGrid.AmbientTemp) / denom, 0f, 1f);
                    hasWeaponPlateau = plateauHighR > plateauLowR + 0.01f;
                }
                if (m.CurrentTemp > m.Spec.OptimalTemp + m.Spec.PlateauWidth * 0.5f)
                {
                    overPlateau = true;
                }
            }
        }

        const float arcRadius = 21f;
        const float startAngle = -MathF.PI * 0.75f;
        const float maxSweep = MathF.PI * 1.5f;
        const int heatSteps = 135; // 2-degree increments across 270 deg
        _hbCanvas.DrawArcStrokeStatic(
            center.X, center.Y, arcRadius, 2.0f,
            startAngle, startAngle + maxSweep,
            rotationRadScreen: 0f,
            new VectorBlobKey(VectorShapeKind.ThermalHeatArc, 0, 0),
            new Color(BorderCol.R, BorderCol.G, BorderCol.B, 0.40f));

        if (hasWeaponPlateau)
        {
            int lowStep = Math.Clamp((int)MathF.Floor(plateauLowR * heatSteps), 0, heatSteps - 1);
            int highStep = Math.Clamp((int)MathF.Ceiling(plateauHighR * heatSteps), lowStep + 1, heatSteps);
            int spanStep = highStep - lowStep;
            float lowAngle = startAngle + maxSweep * (lowStep / (float)heatSteps);
            float spanSweep = maxSweep * (spanStep / (float)heatSteps);
            _hbCanvas.DrawArcStrokeStatic(
                center.X, center.Y, arcRadius, 4.6f,
                0f, spanSweep,
                rotationRadScreen: lowAngle,
                new VectorBlobKey(VectorShapeKind.ThermalHeatArc, (ushort)spanStep, 2),
                new Color(OliveCol.R, OliveCol.G, OliveCol.B, 0.34f));
        }

        if (heatRatio > 0.01f)
        {
            int step = Math.Clamp((int)MathF.Round(heatRatio * heatSteps), 1, heatSteps);
            float sweep = maxSweep * (step / (float)heatSteps);
            Color heatCol;
            float strokeW = 2.5f;
            if (anyWeaponLocked)
            {
                float lockFlash = 0.55f + 0.45f * MathF.Sin(_vignetteTime * 14f);
                heatCol = new Color(1.0f, 0.14f + 0.14f * lockFlash, 0.12f, 0.68f + 0.32f * lockFlash);
                strokeW = 3.2f;
            }
            else if (overPlateau)
            {
                heatCol = heatRatio > 0.85f ? RedCol : OrangeCol;
            }
            else if (hasWeaponPlateau && heatRatio >= plateauLowR && heatRatio <= plateauHighR)
            {
                heatCol = OliveCol;
            }
            else
            {
                heatCol = (hasWeaponPlateau && heatRatio < plateauLowR)
                    ? CyanCol
                    : (heatRatio > 0.65f ? OrangeCol : OliveCol);
            }
            _hbCanvas.DrawArcStrokeStatic(
                center.X, center.Y, arcRadius, strokeW,
                startAngle, startAngle + sweep,
                rotationRadScreen: 0f,
                new VectorBlobKey(VectorShapeKind.ThermalHeatArc, (ushort)step, 1),
                heatCol);
        }

        LastThermalLockBannerEmitted = anyWeaponLocked;
        if (anyWeaponLocked)
        {
            float lockPulse = 0.60f + 0.40f * MathF.Sin(_vignetteTime * 13f);
            ReadOnlySpan<char> lockTxt = "WEAPONS THERMALLY LOCKED — HOLD FIRE";
            float lw = _hbCanvas.MeasureTextWidth(lockTxt, 11.5f, wght: 700f);
            Color lockCol = new(RedCol.R, RedCol.G, RedCol.B, lockPulse);
            _hbCanvas.DrawText(lockTxt, center.X - lw * 0.5f + 1f, center.Y - 45f, 11.5f, ShadowCol, wght: 700f);
            _hbCanvas.DrawText(lockTxt, center.X - lw * 0.5f, center.Y - 46f, 11.5f, lockCol, wght: 700f);
        }
        else if (anyModuleOverheat || player.MaxThermalRatio >= 0.75f)
        {
            float warnPulse = 0.65f + 0.35f * MathF.Sin(_vignetteTime * 8.5f);
            ReadOnlySpan<char> warnTxt = "OVERHEAT WARNING";
            float ww = _hbCanvas.MeasureTextWidth(warnTxt, 11f, wght: 700f);
            Color warnCol = new(OrangeCol.R, OrangeCol.G, OrangeCol.B, warnPulse);
            _hbCanvas.DrawText(warnTxt, center.X - ww * 0.5f + 1f, center.Y - 45f, 11f, ShadowCol, wght: 700f);
            _hbCanvas.DrawText(warnTxt, center.X - ww * 0.5f, center.Y - 46f, 11f, warnCol, wght: 700f);
        }

        // Directional incoming-hit indicator arcs (single cached static arc rotated per angle -> 0 dynamic atlas uploads)
        if (_incomingArcCount > 0)
        {
            float cameraYaw = _getCameraYaw();
            float sinY = MathF.Sin(cameraYaw);
            float cosY = MathF.Cos(cameraYaw);
            for (int i = 0; i < _incomingArcCount; i++)
            {
                var arc = _incomingArcs[i];
                float alpha = Math.Clamp(1f - arc.Age / HitArcDuration, 0f, 1f);
                if (alpha <= 0.01f) continue;

                float dx = arc.SourceX - player.X;
                float dz = arc.SourceZ - player.Z;
                float rx = -dx * cosY + dz * sinY;
                float fy = dx * sinY + dz * cosY;
                float angle = (rx * rx + fy * fy) > 1e-4f ? MathF.Atan2(-fy, rx) : 0f;

                Color arcCol = arc.WeaponClass switch
                {
                    WeaponVisualClass.Explosive => new Color(1.0f, 0.36f, 0.12f, alpha * 0.96f),
                    WeaponVisualClass.RocketSalvo => new Color(1.0f, 0.56f, 0.14f, alpha * 0.96f),
                    WeaponVisualClass.ThermalBeam => new Color(0.30f, 0.90f, 1.0f, alpha * 0.96f),
                    WeaponVisualClass.GaussRail => new Color(0.24f, 0.78f, 1.0f, alpha * 0.98f),
                    WeaponVisualClass.PlasmaPpc => new Color(0.18f, 0.92f, 0.96f, alpha * 0.96f),
                    WeaponVisualClass.SwarmSmart => new Color(0.56f, 0.96f, 0.28f, alpha * 0.96f),
                    _ => new Color(0.96f, 0.72f, 0.22f, alpha * 0.94f)
                };

                const float hitR = 39f;
                const float halfSpan = 0.34f;
                _hbCanvas.DrawArcStrokeStatic(
                    center.X, center.Y, hitR, 4.2f,
                    -halfSpan, halfSpan,
                    rotationRadScreen: angle,
                    new VectorBlobKey(VectorShapeKind.IncomingHitArc, 0, 0),
                    arcCol);
                if (arc.WeaponClass is WeaponVisualClass.ThermalBeam or WeaponVisualClass.GaussRail or WeaponVisualClass.PlasmaPpc)
                {
                    _hbCanvas.DrawArcStrokeStatic(
                        center.X, center.Y, hitR - 3.5f, 2.0f,
                        -halfSpan * 0.75f, halfSpan * 0.75f,
                        rotationRadScreen: angle,
                        new VectorBlobKey(VectorShapeKind.IncomingHitArc, 1, 0),
                        new Color(GoldCol.R, GoldCol.G, GoldCol.B, alpha * 0.90f));
                }

                float cosA = MathF.Cos(angle);
                float sinA = MathF.Sin(angle);
                _hbCanvas.DrawDirectionalArrow(center.X + cosA * (hitR + 4.5f), center.Y + sinA * (hitR + 4.5f), 11f, angle, arcCol);
            }

            var latest = _incomingArcs[_incomingArcCount - 1];
            float tagAlpha = Math.Clamp(1f - latest.Age / HitArcDuration, 0f, 1f);
            (string tagText, Color tagCol) = latest.WeaponClass switch
            {
                WeaponVisualClass.Autocannon => ("20MM IMPACT", new Color(0.98f, 0.70f, 0.20f, tagAlpha)),
                WeaponVisualClass.Explosive => ("BLAST IMPACT", new Color(1.0f, 0.38f, 0.14f, tagAlpha)),
                WeaponVisualClass.RocketSalvo => ("ROCKET HIT", new Color(1.0f, 0.58f, 0.18f, tagAlpha)),
                WeaponVisualClass.ThermalBeam => ("THERMAL HIT", new Color(0.36f, 0.92f, 1.0f, tagAlpha)),
                WeaponVisualClass.GaussRail => ("GAUSS RAIL", new Color(0.28f, 0.84f, 1.0f, tagAlpha)),
                WeaponVisualClass.PlasmaPpc => ("PLASMA BURN", new Color(0.24f, 0.94f, 0.98f, tagAlpha)),
                WeaponVisualClass.SwarmSmart => ("SWARM HIT", new Color(0.58f, 0.96f, 0.30f, tagAlpha)),
                _ => ("KINETIC HIT", new Color(0.96f, 0.78f, 0.28f, tagAlpha))
            };
            float tagW = _hbCanvas.MeasureTextWidth(tagText, 10.5f, wght: 600f);
            _hbCanvas.DrawText(tagText, center.X - tagW * 0.5f, center.Y + 56f, 10.5f, tagCol, wght: 600f);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Bottom-Left Panel: Schematic + Hover + Cargo + Garage
    // -------------------------------------------------------------------------
    private void EmitBottomLeftPanel(ChassisGrid grid)
    {
        if (!_garageExpanded)
        {
            _hbCanvas.DrawPanelFrame(_bottomLeftRect, BgDark, BorderCol, BorderCol, cornerLen: 6f, borderPx: 1.0f, drawBg: false);
            _schematic.EmitHbGpuOverlay(_hbCanvas, _schematicRect.Position, _vignetteTime);
            _cargoHitCount = 0;

            if (grid.Cargo.Count > 0)
            {
                SpanWriter csw = new(_scratch);
                csw.Append("CARGO ");
                csw.AppendInt(grid.Cargo.Count);
                csw.Append("/");
                csw.AppendInt(grid.Spec.CargoCapacity);
                csw.Append(" [");
                csw.Append(_cachedGarageKeyLabel);
                csw.Append("]");
                _hbCanvas.DrawText(csw.Span, _schematicRect.Position.X, _schematicRect.End.Y + 13f, 9.5f, OliveCol, wght: 550f);
            }
            return;
        }

        // Draw frame & borders ONLY (backdrop is _bottomLeftBg behind _schematic so inactive holes stay BgDark)
        _hbCanvas.DrawPanelFrame(_bottomLeftRect, BgDark, BorderCol, OrangeCol, cornerLen: 12f, borderPx: 1.5f, drawBg: false);

        float leftX = _bottomLeftRect.Position.X + 10f;
        float topY = _bottomLeftRect.Position.Y + 8f;

        _hbCanvas.DrawText("HARDPOINTS & HEAT", leftX, topY + 12f, 12f, OrangeCol, wght: 650f);

        // Hardpoint L-brackets, hull outlines, stripped X-marks, compatibility pulses, Krypton labels
        _schematic.EmitHbGpuOverlay(_hbCanvas, _schematicRect.Position, _vignetteTime);

        // Middle column: Salvage Cargo Rack (0 dynamic Button nodes)
        float cargoX = _schematicRect.End.X + 8f;
        const float cargoW = CargoColumnWidth;
        SpanWriter sw = new(_scratch);
        sw.Append("SALVAGE CARGO (");
        sw.AppendInt(grid.Cargo.Count);
        sw.Append("/");
        sw.AppendInt(grid.Spec.CargoCapacity);
        sw.Append(")");
        _hbCanvas.DrawText(sw.Span, cargoX, topY + 11f, 11f, OliveCol, wght: 600f);

        float rowY = topY + 18f;
        _cargoHitCount = 0;
        if (grid.Cargo.Count == 0)
        {
            _hbCanvas.DrawText("CARGO RACK EMPTY", cargoX, rowY + 11f, 10.5f, TextMuted, wght: 350f);
        }
        else
        {
            Viewport? vp = GetViewport();
            Vector2 mousePos = (vp is not null && Input.MouseMode == Input.MouseModeEnum.Visible)
                ? vp.GetMousePosition()
                : new Vector2(-9999f, -9999f);

            int count = Math.Min(grid.Cargo.Count, MaxCargoHitRects);
            for (int i = 0; i < count; i++)
            {
                var mod = grid.Cargo[i];
                const float rowH = 19f;
                const float fitW = 32f;
                const float badgeColW = 30f;
                Rect2 rowRect = new(cargoX, rowY, cargoW - fitW - 3f, rowH);
                Rect2 fitRect = new(cargoX + cargoW - fitW, rowY, fitW, rowH);
                _cargoRowRects[i] = rowRect;
                _cargoFitRects[i] = fitRect;
                _cargoHitCount = i + 1;

                bool canFitAnywhere = CanFitAnyHardpoint(grid, mod);
                bool isDragSource = _dragActive && _dragKind == DragSourceKind.Cargo && i == _dragCargoIndex;
                bool rowHovered = !isDragSource && (rowRect.HasPoint(mousePos) || fitRect.HasPoint(mousePos));
                bool fitHovered = !isDragSource && canFitAnywhere && fitRect.HasPoint(mousePos);
                bool selected = _selectedCargoIndex == i;

                Color rowBg = selected ? new Color(0.24f, 0.18f, 0.10f, 0.92f) : (rowHovered ? BgRowHover : BgInner);
                Color rowBorder = isDragSource ? OrangeCol : (selected ? OrangeCol : (mod.IsImperial ? GoldCol : BorderCol));
                if (isDragSource)
                {
                    rowBg = new Color(rowBg.R, rowBg.G, rowBg.B, 0.45f);
                }
                _hbCanvas.DrawRectFilled(rowRect.Position.X, rowRect.Position.Y, rowRect.Size.X, rowRect.Size.Y, rowBg);
                _hbCanvas.DrawRectOutline(rowRect.Position.X, rowRect.Position.Y, rowRect.Size.X, rowRect.Size.Y, 1.0f, rowBorder);

                Color kindCol = InventoryGridControl.GetKindColor(mod.Kind);
                Color badgeBg = new(kindCol.R, kindCol.G, kindCol.B, isDragSource ? 0.08f : (selected ? 0.22f : 0.12f));
                _hbCanvas.DrawRectFilled(rowRect.Position.X + 1f, rowRect.Position.Y + 1f, badgeColW - 1f, rowH - 2f, badgeBg);
                _hbCanvas.DrawLineSegment(
                    rowRect.Position.X + badgeColW, rowRect.Position.Y + 1f,
                    rowRect.Position.X + badgeColW, rowRect.Position.Y + rowH - 1f,
                    1.0f, new Color(BorderCol.R, BorderCol.G, BorderCol.B, isDragSource ? 0.35f : 0.75f));

                ReadOnlySpan<char> badge = InventoryGridControl.FormatCompactKindSizeBadge(mod.Kind, mod.Width, mod.Height, _badgeScratch);
                float badgeW = _hbCanvas.MeasureTextWidth(badge, 9.2f, wght: 650f);
                Color badgeCol = isDragSource
                    ? new Color(kindCol.R, kindCol.G, kindCol.B, 0.45f)
                    : (canFitAnywhere ? kindCol : new Color(kindCol.R, kindCol.G, kindCol.B, 0.72f));
                _hbCanvas.DrawText(badge, rowRect.Position.X + (badgeColW - badgeW) * 0.5f, rowRect.Position.Y + 13f, 9.2f, badgeCol, wght: 650f);

                Color txtCol = selected
                    ? OrangeCol
                    : (mod.IsImperial ? GoldCol : (canFitAnywhere ? TextLight : TextMuted));
                if (isDragSource)
                {
                    txtCol = new Color(txtCol.R, txtCol.G, txtCol.B, 0.45f);
                }
                float nameX = rowRect.Position.X + badgeColW + 4f;
                float maxTextW = rowRect.Size.X - badgeColW - 8f;
                if (mod.IsImperial)
                {
                    float starW = _hbCanvas.DrawText("* ", nameX, rowRect.Position.Y + 13f, 10f, GoldCol, wght: 700f);
                    nameX += starW;
                    maxTextW = MathF.Max(8f, maxTextW - starW);
                }
                ReadOnlySpan<char> displayName = TruncateWithEllipsis(mod.Name, maxTextW, 10f, 450f, _scratch);
                _hbCanvas.DrawText(displayName, nameX, rowRect.Position.Y + 13f, 10f, txtCol, wght: 450f);

                Color fitBg = !canFitAnywhere
                    ? new Color(0.08f, 0.09f, 0.08f, 0.72f)
                    : (fitHovered ? new Color(0.22f, 0.28f, 0.20f, 0.96f) : BgInner);
                Color fitBorder = !canFitAnywhere
                    ? new Color(BorderCol.R, BorderCol.G, BorderCol.B, 0.35f)
                    : (fitHovered ? OliveCol : BorderCol);
                Color fitTextCol = !canFitAnywhere
                    ? new Color(TextMuted.R, TextMuted.G, TextMuted.B, 0.50f)
                    : (fitHovered ? Colors.White : TextLight);
                _hbCanvas.DrawRectFilled(fitRect.Position.X, fitRect.Position.Y, fitRect.Size.X, fitRect.Size.Y, fitBg);
                _hbCanvas.DrawRectOutline(fitRect.Position.X, fitRect.Position.Y, fitRect.Size.X, fitRect.Size.Y, 1.0f, fitBorder);
                float fw = _hbCanvas.MeasureTextWidth("FIT", 9.5f, wght: 650f);
                _hbCanvas.DrawText("FIT", fitRect.Position.X + (fitW - fw) * 0.5f, fitRect.Position.Y + 13f, 9.5f, fitTextCol, wght: 650f);

                rowY += 21f;
            }
        }

        // Fixed-height right-hand Garage Inspector Card column (single owner of hover-preview & selection cards, clipped strictly to _bottomLeftRect)
        float garageX = cargoX + cargoW + 8f;
        const float garageW = 208f;
        UpdateGarageDetailsCache(grid);
        EmitGarageInspectorCard(garageX, topY, garageW, _bottomLeftRect.Size.Y - 16f);
    }

    private void EmitGarageInspectorCard(float x, float topY, float w, float h)
    {
        HbGpuCommandWriter.PackClipRect(
            x - 1f,
            _bottomLeftRect.Position.Y + 6f,
            w + 2f,
            _bottomLeftRect.Size.Y - 12f,
            out uint clipMin,
            out uint clipMax);

        float cardH = MathF.Min(h, _bottomLeftRect.End.Y - 6f - topY);
        if (cardH > 8f)
        {
            _hbCanvas.DrawRectFilled(x, topY, w, cardH, new Color(BgInner.R, BgInner.G, BgInner.B, 0.84f), clipMin, clipMax);
            _hbCanvas.DrawRectOutline(x, topY, w, cardH, 1.0f, new Color(BorderCol.R, BorderCol.G, BorderCol.B, 0.85f), clipMin, clipMax);
        }

        const float padX = 7f;
        float innerX = x + padX;
        float innerW = w - padX * 2f;
        float rightEdgeX = x + w - padX;
        float maxY = _bottomLeftRect.End.Y - 8f;
        float curY = topY + 5f;

        float pillW = 0f;
        if (!string.IsNullOrEmpty(_cardBadge))
        {
            float badgeTextW = _hbCanvas.MeasureTextWidth(_cardBadge, 8.8f, wght: 650f);
            pillW = badgeTextW + 10f;
            float pillX = rightEdgeX - pillW;
            _hbCanvas.DrawRectFilled(pillX, curY, pillW, 14f, new Color(_cardBadgeColor.R, _cardBadgeColor.G, _cardBadgeColor.B, 0.16f), clipMin, clipMax);
            _hbCanvas.DrawRectOutline(pillX, curY, pillW, 14f, 1.0f, new Color(_cardBadgeColor.R, _cardBadgeColor.G, _cardBadgeColor.B, 0.72f), clipMin, clipMax);
            _hbCanvas.DrawText(_cardBadge, pillX + 5f, curY + 10.5f, 8.8f, _cardBadgeColor, wght: 650f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
        }

        float maxTitleW = MathF.Max(24f, innerW - (pillW > 0f ? pillW + 6f : 0f));
        ReadOnlySpan<char> titleSpan = TruncateWithEllipsis(_cardTitle, maxTitleW, 11f, 700f, _scratch);
        _hbCanvas.DrawText(titleSpan, innerX, curY + 11f, 11f, _cardTitleColor, wght: 700f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
        curY += 16f;

        if (!string.IsNullOrEmpty(_cardSubtitle))
        {
            ReadOnlySpan<char> subSpan = TruncateWithEllipsis(_cardSubtitle, innerW, 9.2f, 500f, _scratch);
            _hbCanvas.DrawText(subSpan, innerX, curY + 9f, 9.2f, _cardSubtitleColor, wght: 500f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
        }
        curY += 13f;

        _hbCanvas.DrawLineSegment(innerX, curY, rightEdgeX, curY, 1.0f, new Color(BorderCol.R, BorderCol.G, BorderCol.B, 0.85f), clipMin, clipMax);
        curY += 5f;

        float statRowStep = _cardMode == InspectorCardMode.ChassisOverview ? 15f : 17f;
        for (int i = 0; i < _cardStatRowCount; i++)
        {
            if (curY + 12f > maxY)
            {
                break;
            }
            ref readonly var row = ref _cardStatRows[i];
            float labelW = _hbCanvas.DrawText(row.Label, innerX, curY + 10.5f, 9.5f, TextMuted, wght: 500f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
            float maxValW = MathF.Max(24f, innerW - labelW - 6f);
            ReadOnlySpan<char> valSpan = TruncateWithEllipsis(row.Value, maxValW, 10f, 600f, _scratch);
            float valW = _hbCanvas.MeasureTextWidth(valSpan, 10f, wght: 600f);
            _hbCanvas.DrawText(valSpan, rightEdgeX - valW, curY + 10.5f, 10f, row.ValueColor, wght: 600f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
            curY += statRowStep;
        }

        if (_cardMode == InspectorCardMode.FocusedModule && _cardAffixCount > 0)
        {
            curY += 2f;
            if (curY + 14f <= maxY)
            {
                _hbCanvas.DrawLineSegment(innerX, curY, rightEdgeX, curY, 1.0f, new Color(BorderCol.R, BorderCol.G, BorderCol.B, 0.70f), clipMin, clipMax);
                curY += 5f;
                for (int i = 0; i < _cardAffixCount; i++)
                {
                    if (curY + 11f > maxY)
                    {
                        break;
                    }
                    _hbCanvas.DrawText(_cardAffixLines[i], innerX, curY + 9.5f, 9.2f, TextLight, wght: 400f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
                    curY += 13f;
                }
            }
        }
        else if (_cardMode == InspectorCardMode.ChassisOverview && _cardOverviewCount > 0)
        {
            curY += 2f;
            if (curY + 14f <= maxY)
            {
                _hbCanvas.DrawLineSegment(innerX, curY, rightEdgeX, curY, 1.0f, new Color(BorderCol.R, BorderCol.G, BorderCol.B, 0.70f), clipMin, clipMax);
                curY += 5f;
                for (int i = 0; i < _cardOverviewCount; i++)
                {
                    if (curY + 12f > maxY)
                    {
                        break;
                    }
                    ref readonly var ov = ref _cardOverviewRows[i];
                    float slotW = _hbCanvas.DrawText(ov.SlotText, innerX, curY + 9.5f, 8.8f, ov.SlotColor, wght: 650f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
                    float stateW = _hbCanvas.MeasureTextWidth(ov.StateText, 8.8f, wght: 600f);
                    _hbCanvas.DrawText(ov.StateText, rightEdgeX - stateW, curY + 9.5f, 8.8f, ov.StateColor, wght: 600f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
                    float nameX = innerX + slotW + 5f;
                    float maxNameW = MathF.Max(16f, rightEdgeX - stateW - 5f - nameX);
                    ReadOnlySpan<char> nameSpan = TruncateWithEllipsis(ov.NameText, maxNameW, 9f, 450f, _scratch);
                    _hbCanvas.DrawText(nameSpan, nameX, curY + 9.5f, 9f, ov.NameColor, wght: 450f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
                    curY += 15f;
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 5. Broadcast Chyron & Outcome Banner
    // -------------------------------------------------------------------------
    private void EmitWeaponGroupsPanel(ContenderState player)
    {
        float wgX = _weaponGroupsRect.Position.X;
        float wgY = _weaponGroupsRect.Position.Y;
        float wgW = _weaponGroupsRect.Size.X;
        float wgH = _weaponGroupsRect.Size.Y;
        var grid = player.Grid;
        byte activeTrigger = player.FireGroupMaskCmd;
        bool alphaActive = (activeTrigger & WeaponGroupRules.AlphaStrikeBit) != 0;

        if (!_garageExpanded)
        {
            _hbCanvas.DrawPanelFrame(_weaponGroupsRect, BgDark, BorderCol, OrangeCol, cornerLen: 8f, borderPx: 1.2f);
            _hbCanvas.DrawText("WEAPONS", wgX + 8f, wgY + 15f, 10f, OrangeCol, wght: 650f);

            _wgAutoRect = default;
            Array.Clear(_wgChainRects);
            Array.Clear(_wgCellRects);

            float compactY = wgY + 22f;
            _wgRowCount = 0;

            for (int m = 0; m < grid.Mounted.Count; m++)
            {
                var mod = grid.Mounted[m];
                if (mod.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }
                if (_wgRowCount >= MaxWeaponGroupRows)
                {
                    break;
                }

                int r = _wgRowCount++;
                _wgRowHardpointIds[r] = mod.HardpointId;
                _wgRowMasks[r] = mod.FireGroupMask;
                _wgRowRects[r] = new Rect2(wgX + 6f, compactY, wgW - 12f, 17f);

                bool operational = grid.IsHardpointOperational(mod.HardpointId);
                bool overheated = mod.ThermalLocked || mod.CurrentPerformance <= 0.05f;
                bool hotWarn = !overheated && mod.CurrentTemp > mod.Spec.OptimalTemp + mod.Spec.PlateauWidth * 0.5f;
                bool cooling = mod.Cooldown > 0.05f;
                bool triggered = operational && !overheated && (alphaActive || (activeTrigger & mod.FireGroupMask) != 0);

                Color statusCol = (!operational || overheated)
                    ? RedCol
                    : (hotWarn ? OrangeCol : (cooling ? GoldCol : OliveCol));
                _hbCanvas.DrawRectFilled(wgX + 8f, compactY + 2f, 3f, 11f, statusCol);

                Color nameCol = (!operational || overheated) ? TextMuted : TextLight;
                ReadOnlySpan<char> wName = TruncateWithEllipsis(mod.Spec.Name, 124f, 9f, 450f, _scratch);
                _hbCanvas.DrawText(wName, wgX + 14f, compactY + 11f, 9f, nameCol, wght: 450f);

                float wHeatFrac = Math.Clamp(
                    (mod.CurrentTemp - ChassisGrid.AmbientTemp) / MathF.Max(1f, mod.Spec.MaxTemp - ChassisGrid.AmbientTemp),
                    0f, 1f);
                if (wHeatFrac > 0.02f)
                {
                    Color barCol = overheated ? RedCol : (hotWarn ? OrangeCol : (wHeatFrac > 0.55f ? GoldCol : OliveCol));
                    _hbCanvas.DrawRectFilled(wgX + 14f, compactY + 14f, 124f * wHeatFrac, 1.8f, barCol);
                }

                // Assigned group digits (read-only)
                SpanWriter gSw = new(_scratch);
                for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
                {
                    if ((mod.FireGroupMask & (1 << g)) != 0)
                    {
                        gSw.Append(GroupDigitLabels[g]);
                    }
                }
                if (gSw.Span.Length > 0)
                {
                    Color grpCol = (!operational || overheated)
                        ? TextMuted
                        : (triggered ? OrangeCol : OliveCol);
                    _hbCanvas.DrawText(gSw.Span, wgX + 144f, compactY + 11f, 8.5f, grpCol, wght: 650f);
                }

                // Compact status tag right-aligned
                float tagRightX = wgX + wgW - 8f;
                if (!operational)
                {
                    float tw = _hbCanvas.MeasureTextWidth("OFF", 8.5f, wght: 650f);
                    _hbCanvas.DrawText("OFF", tagRightX - tw, compactY + 11f, 8.5f, RedCol, wght: 650f);
                }
                else if (overheated)
                {
                    float lockAlpha = 0.60f + 0.40f * MathF.Sin(_vignetteTime * 12f);
                    float tw = _hbCanvas.MeasureTextWidth("LOCK", 8.5f, wght: 700f);
                    _hbCanvas.DrawText("LOCK", tagRightX - tw, compactY + 11f, 8.5f, new Color(RedCol.R, RedCol.G, RedCol.B, lockAlpha), wght: 700f);
                }
                else if (cooling)
                {
                    SpanWriter cdSw = new(_scratch);
                    cdSw.AppendFloat(mod.Cooldown, "F1");
                    float tw = _hbCanvas.MeasureTextWidth(cdSw.Span, 8.5f, wght: 600f);
                    _hbCanvas.DrawText(cdSw.Span, tagRightX - tw, compactY + 11f, 8.5f, GoldCol, wght: 600f);
                }
                else if (hotWarn)
                {
                    float tw = _hbCanvas.MeasureTextWidth("HOT", 8.5f, wght: 650f);
                    _hbCanvas.DrawText("HOT", tagRightX - tw, compactY + 11f, 8.5f, OrangeCol, wght: 650f);
                }
                else if (mod.Spec.IsWideArc)
                {
                    float tw = _hbCanvas.MeasureTextWidth("PD", 8.5f, wght: 650f);
                    _hbCanvas.DrawText("PD", tagRightX - tw, compactY + 11f, 8.5f, CyanCol, wght: 650f);
                }

                compactY += 18f;
            }

            if (_wgRowCount == 0)
            {
                _hbCanvas.DrawText("NO WEAPONS", wgX + 10f, compactY + 11f, 9f, TextMuted, wght: 400f);
            }
            return;
        }

        _hbCanvas.DrawPanelFrame(_weaponGroupsRect, BgDark, BorderCol, OrangeCol, cornerLen: 12f, borderPx: 1.5f);

        Viewport? vp = GetViewport();
        Vector2 mousePos = (vp is not null && Input.MouseMode == Input.MouseModeEnum.Visible)
            ? vp.GetMousePosition()
            : new Vector2(-9999f, -9999f);

        // Title + [AUTO] reset button
        _hbCanvas.DrawText("WEAPONS  [G1-G6]", wgX + 10f, wgY + 18f, 11f, OrangeCol, wght: 650f);

        const float autoW = 46f;
        const float autoH = 16f;
        _wgAutoRect = new Rect2(wgX + wgW - 10f - autoW, wgY + 6f, autoW, autoH);
        bool autoHover = _wgAutoRect.HasPoint(mousePos);
        _hbCanvas.DrawRectFilled(_wgAutoRect.Position.X, _wgAutoRect.Position.Y, autoW, autoH,
            autoHover ? new Color(0.22f, 0.28f, 0.20f, 0.96f) : BgInner);
        _hbCanvas.DrawRectOutline(_wgAutoRect.Position.X, _wgAutoRect.Position.Y, autoW, autoH, 1.0f,
            autoHover ? OliveCol : BorderCol);
        float autoTw = _hbCanvas.MeasureTextWidth("AUTO", 9f, wght: 650f);
        _hbCanvas.DrawText("AUTO", _wgAutoRect.Position.X + (autoW - autoTw) * 0.5f, _wgAutoRect.Position.Y + 11.5f, 9f,
            autoHover ? Colors.White : OliveCol, wght: 650f);

        // Column headers: WEAPON + 1..6 (with live trigger & Chain Fire [C] indicator)
        float colHeadY = wgY + 25f;
        _hbCanvas.DrawText("WEAPON", wgX + 10f, colHeadY + 11f, 9f, TextMuted, wght: 600f);

        float colStartX = wgX + 176f;

        for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
        {
            float cx = colStartX + g * 20f;
            Rect2 hdrRect = new(cx - 1f, colHeadY - 1f, 18f, 16f);
            _wgChainRects[g] = hdrRect;

            bool chainOn = (player.ChainFireGroupMask & (1 << g)) != 0;
            bool trigOn = alphaActive || (activeTrigger & (1 << g)) != 0;
            bool hdrHover = hdrRect.HasPoint(mousePos);

            if (trigOn || chainOn || hdrHover)
            {
                Color hdrBg = trigOn
                    ? new Color(0.88f, 0.54f, 0.29f, 0.28f)
                    : (chainOn ? new Color(0.27f, 0.85f, 0.91f, 0.20f) : BgRowHover);
                _hbCanvas.DrawRectFilled(hdrRect.Position.X, hdrRect.Position.Y, hdrRect.Size.X, hdrRect.Size.Y, hdrBg);
            }
            if (chainOn || hdrHover)
            {
                _hbCanvas.DrawRectOutline(hdrRect.Position.X, hdrRect.Position.Y, hdrRect.Size.X, hdrRect.Size.Y, 1.0f,
                    chainOn ? CyanCol : BorderCol);
            }

            Color colLabelColor = trigOn ? OrangeCol : (chainOn ? CyanCol : TextLight);
            string digit = GroupDigitLabels[g];
            float dw = _hbCanvas.MeasureTextWidth(digit, 9.5f, wght: 700f);
            _hbCanvas.DrawText(digit, cx + (16f - dw) * 0.5f, colHeadY + 10.5f, 9.5f, colLabelColor, wght: 700f);
            if (chainOn)
            {
                _hbCanvas.DrawRectFilled(cx + 2f, colHeadY + 12.5f, 12f, 2f, CyanCol);
            }
        }

        // Mounted weapon rows
        float rowY = wgY + 43f;
        _wgRowCount = 0;

        for (int m = 0; m < grid.Mounted.Count; m++)
        {
            var mod = grid.Mounted[m];
            if (mod.Spec.Kind != HardpointKind.Weapon)
            {
                continue;
            }
            if (_wgRowCount >= MaxWeaponGroupRows)
            {
                break;
            }

            int r = _wgRowCount++;
            _wgRowHardpointIds[r] = mod.HardpointId;
            _wgRowMasks[r] = mod.FireGroupMask;
            _wgRowRects[r] = new Rect2(wgX + 8f, rowY, wgW - 16f, 18f);

            bool rowHover = _wgRowRects[r].HasPoint(mousePos);
            if (rowHover)
            {
                _hbCanvas.DrawRectFilled(_wgRowRects[r].Position.X, _wgRowRects[r].Position.Y, _wgRowRects[r].Size.X, _wgRowRects[r].Size.Y, new Color(0.14f, 0.17f, 0.14f, 0.72f));
            }

            bool operational = grid.IsHardpointOperational(mod.HardpointId);
            bool overheated = mod.ThermalLocked || mod.CurrentPerformance <= 0.05f;
            bool hotWarn = !overheated && mod.CurrentTemp > mod.Spec.OptimalTemp + mod.Spec.PlateauWidth * 0.5f;
            bool cooling = mod.Cooldown > 0.05f;

            Color statusCol = (!operational || overheated)
                ? RedCol
                : (hotWarn ? OrangeCol : (cooling ? GoldCol : OliveCol));
            _hbCanvas.DrawRectFilled(wgX + 10f, rowY + 3f, 3f, 12f, statusCol);

            Color nameCol = (!operational || overheated) ? TextMuted : TextLight;
            ReadOnlySpan<char> wName = TruncateWithEllipsis(mod.Spec.Name, 126f, 9.5f, 450f, _scratch);
            _hbCanvas.DrawText(wName, wgX + 16f, rowY + 12.5f, 9.5f, nameCol, wght: 450f);

            // Per-hardpoint heat ramp micro-bar under weapon name
            float wHeatFrac = Math.Clamp(
                (mod.CurrentTemp - ChassisGrid.AmbientTemp) / MathF.Max(1f, mod.Spec.MaxTemp - ChassisGrid.AmbientTemp),
                0f, 1f);
            if (wHeatFrac > 0.02f)
            {
                Color barCol = overheated ? RedCol : (hotWarn ? OrangeCol : (wHeatFrac > 0.55f ? GoldCol : OliveCol));
                _hbCanvas.DrawRectFilled(wgX + 16f, rowY + 15.5f, 126f * wHeatFrac, 1.8f, barCol);
            }

            // Micro status tag right of name
            if (!operational)
            {
                _hbCanvas.DrawText("OFF", wgX + 147f, rowY + 12f, 8.5f, RedCol, wght: 650f);
            }
            else if (overheated)
            {
                float lockAlpha = 0.60f + 0.40f * MathF.Sin(_vignetteTime * 12f);
                _hbCanvas.DrawText("LOCK", wgX + 146f, rowY + 12f, 8.5f, new Color(RedCol.R, RedCol.G, RedCol.B, lockAlpha), wght: 700f);
            }
            else if (cooling)
            {
                SpanWriter sw = new(_scratch);
                sw.AppendFloat(mod.Cooldown, "F1");
                _hbCanvas.DrawText(sw.Span, wgX + 149f, rowY + 12f, 8.5f, GoldCol, wght: 600f);
            }
            else if (hotWarn)
            {
                _hbCanvas.DrawText("HOT", wgX + 148f, rowY + 12f, 8.5f, OrangeCol, wght: 650f);
            }
            else if (mod.Spec.IsWideArc)
            {
                _hbCanvas.DrawText("PD", wgX + 151f, rowY + 12f, 8.5f, CyanCol, wght: 650f);
            }

            for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
            {
                Rect2 cell = new(colStartX + g * 20f, rowY + 1f, 16f, 16f);
                _wgCellRects[r * WeaponGroupRules.GroupCount + g] = cell;

                bool assigned = (mod.FireGroupMask & (1 << g)) != 0;
                bool chainOn = (player.ChainFireGroupMask & (1 << g)) != 0;
                bool triggered = assigned && (alphaActive || (activeTrigger & (1 << g)) != 0);
                bool cellHover = cell.HasPoint(mousePos);

                Color fill;
                Color border;
                if (!operational || overheated)
                {
                    fill = assigned ? new Color(0.32f, 0.12f, 0.10f, 0.85f) : BgInner;
                    border = cellHover ? Colors.White : (assigned ? RedCol : BorderCol);
                }
                else if (triggered)
                {
                    fill = chainOn ? CyanCol : OrangeCol;
                    border = Colors.White;
                }
                else if (assigned)
                {
                    fill = chainOn ? new Color(0.24f, 0.62f, 0.68f, 0.92f) : new Color(0.46f, 0.56f, 0.30f, 0.92f);
                    border = cellHover ? Colors.White : (chainOn ? CyanCol : OliveCol);
                }
                else
                {
                    fill = cellHover ? BgRowHover : BgInner;
                    border = cellHover ? OliveCol : BorderCol;
                }

                _hbCanvas.DrawRectFilled(cell.Position.X, cell.Position.Y, cell.Size.X, cell.Size.Y, fill);
                _hbCanvas.DrawRectOutline(cell.Position.X, cell.Position.Y, cell.Size.X, cell.Size.Y, 1.0f, border);

                if (assigned)
                {
                    string d = GroupDigitLabels[g];
                    float dw = _hbCanvas.MeasureTextWidth(d, 9f, wght: 700f);
                    Color numCol = (!operational || overheated) ? TextMuted : (triggered ? BgInner : TextLight);
                    _hbCanvas.DrawText(d, cell.Position.X + (16f - dw) * 0.5f, cell.Position.Y + 11.5f, 9f, numCol, wght: 700f);
                }
            }

            rowY += 20f;
        }

        if (_wgRowCount == 0)
        {
            _hbCanvas.DrawText("NO WEAPONS MOUNTED", wgX + 12f, rowY + 12f, 9.5f, TextMuted, wght: 400f);
        }

        ReadOnlySpan<char> footerSpan = TruncateWithEllipsis(_cachedWgFooter, wgW - 20f, 8.5f, 450f, _scratch);
        _hbCanvas.DrawText(footerSpan, wgX + 10f, wgY + wgH - 6f, 8.5f, TextMuted, wght: 450f);
    }

    private void SyncContenderCaches(MatchState state)
    {
        var contenders = state.Contenders;
        int count = Math.Min(MatchState.ContenderCount, contenders.Count);
        for (int i = 0; i < count; i++)
        {
            var c = contenders[i];
            if (_contenderCachesInit &&
                ReferenceEquals(_cachedContenderRawNames[i], c.Name) &&
                _cachedContenderIsHuman[i] == c.IsHuman)
            {
                continue;
            }

            _cachedContenderRawNames[i] = c.Name;
            _cachedContenderIsHuman[i] = c.IsHuman;

            ContenderProfile? profile = !c.IsHuman && ContenderRoster.TryGetByCallsign(c.Name, out var found)
                ? found
                : null;
            _cachedContenderProfiles[i] = profile;

            string upperName = string.IsNullOrWhiteSpace(c.Name)
                ? $"CONTENDER {i + 1:00}"
                : c.Name.ToUpperInvariant();
            _cachedScoreboardNames[i] = upperName;
            if (profile is not null)
            {
                _cachedPodLabels[i] = $"{upperName} [{profile.RoleShortTag}]";
                _cachedTargetBadges[i] = $"{upperName} [{profile.RoleShortTag}]";
                _cachedScoreboardTags[i] = $"{profile.RoleShortTag} · {profile.WeaponShortTag}";
            }
            else
            {
                _cachedPodLabels[i] = upperName;
                _cachedTargetBadges[i] = upperName;
                _cachedScoreboardTags[i] = c.IsHuman ? "PILOT" : "BOT";
            }
        }
        _contenderCachesInit = true;
    }

    private void EmitTargetPanel(MatchState state, ContenderState player)
    {
        var tl = player.TargetLock;
        if (tl.LockedStableId == 0)
        {
            return;
        }

        Color accentCol = !tl.HasLiveLos
            ? OrangeCol
            : (tl.IsHardLocked ? RedCol : GoldCol);
        _hbCanvas.DrawPanelFrame(_targetPanelRect, BgDark, BorderCol, accentCol, cornerLen: 11f, borderPx: 1.5f);

        float px = _targetPanelRect.Position.X + 10f;
        float py = _targetPanelRect.Position.Y + 10f;
        const float dollBoxW = 104f;
        const float dollBoxH = 112f;

        _hbCanvas.DrawRectFilled(px, py, dollBoxW, dollBoxH, BgInner);
        _hbCanvas.DrawRectOutline(px, py, dollBoxW, dollBoxH, 1.0f, BorderCol);

        // Mini Armor Paperdoll (ChassisSpec.Mask + LastKnownArmorBytes, 0 GC allocs)
        if (!string.IsNullOrEmpty(tl.LastKnownChassisId) &&
            Catalog.TryGetChassisSpecOrExemplar(tl.LastKnownChassisId, out var targetSpec))
        {
            float pad = 6f;
            float cellPx = MathF.Min((dollBoxW - pad * 2f) / Math.Max(1, targetSpec.Width), (dollBoxH - pad * 2f) / Math.Max(1, targetSpec.Height));
            float gridDrawW = cellPx * targetSpec.Width;
            float gridDrawH = cellPx * targetSpec.Height;
            float gx0 = px + (dollBoxW - gridDrawW) * 0.5f;
            float gy0 = py + (dollBoxH - gridDrawH) * 0.5f;
            float dim = tl.HasLiveLos ? 1.0f : 0.65f;

            int cellIdx = 0;
            for (int cy = 0; cy < targetSpec.Height; cy++)
            {
                for (int cx = 0; cx < targetSpec.Width; cx++)
                {
                    if (!targetSpec.IsActive(cx, cy))
                    {
                        continue;
                    }
                    byte armorByte = cellIdx < tl.LastKnownArmorLen ? tl.LastKnownArmorBytes[cellIdx] : (byte)255;
                    cellIdx++;

                    Color cellCol;
                    if (armorByte == 0)
                    {
                        cellCol = new Color(0.24f * dim, 0.08f * dim, 0.07f * dim, 0.96f);
                    }
                    else
                    {
                        float frac = armorByte / 255f;
                        if (frac < 0.5f)
                        {
                            float t = frac * 2f;
                            cellCol = new Color(
                                (0.68f + 0.20f * t) * dim,
                                (0.20f + 0.36f * t) * dim,
                                (0.12f + 0.06f * t) * dim,
                                0.96f);
                        }
                        else
                        {
                            float t = (frac - 0.5f) * 2f;
                            cellCol = new Color(
                                (0.88f - 0.54f * t) * dim,
                                (0.56f + 0.06f * t) * dim,
                                (0.18f + 0.06f * t) * dim,
                                0.96f);
                        }
                    }

                    float cellX = gx0 + cx * cellPx;
                    float cellY = gy0 + cy * cellPx;
                    _hbCanvas.DrawRectFilled(cellX + 0.5f, cellY + 0.5f, MathF.Max(1f, cellPx - 1f), MathF.Max(1f, cellPx - 1f), cellCol);
                }
            }
        }
        else
        {
            ReadOnlySpan<char> noSchem = "NO SCAN";
            float nsw = _hbCanvas.MeasureTextWidth(noSchem, 9.5f, wght: 500f);
            _hbCanvas.DrawText(noSchem, px + (dollBoxW - nsw) * 0.5f, py + dollBoxH * 0.5f + 4f, 9.5f, TextMuted, wght: 500f);
        }

        // Right telemetry column
        float rx = px + dollBoxW + 10f;
        float rightX = _targetPanelRect.End.X - 10f;
        float colW = rightX - rx;
        float ry = py;

        string rawName = string.IsNullOrEmpty(tl.LastKnownName) ? "TARGET" : tl.LastKnownName;
        bool isHumanTarget = TargetStableIds.TryDecode(tl.LockedStableId, out var tKind, out int tEntityId) &&
                             tKind == TargetKind.Contender &&
                             (uint)tEntityId < (uint)state.Contenders.Count &&
                             state.Contenders[tEntityId].IsHuman;
        if (!ReferenceEquals(_cachedTargetNameRaw, rawName) ||
            _cachedTargetProfileStableId != tl.LockedStableId ||
            _cachedTargetProfileIsHuman != isHumanTarget)
        {
            _cachedTargetNameRaw = rawName;
            _cachedTargetNameUpper = rawName.ToUpperInvariant();
            _cachedTargetProfileStableId = tl.LockedStableId;
            _cachedTargetProfileIsHuman = isHumanTarget;
            if (!isHumanTarget &&
                tKind == TargetKind.Contender &&
                ContenderRoster.TryGetByCallsign(rawName, out var foundProf))
            {
                _cachedTargetProfile = foundProf;
                _cachedTargetBadgeLine = $"{foundProf.RoleShortTag} · {foundProf.WeaponShortTag}  •  {foundProf.SignatureTag}";
            }
            else
            {
                _cachedTargetProfile = null;
                _cachedTargetBadgeLine = string.Empty;
            }
        }

        // Status badge right-aligned
        SpanWriter badgeSw = new(_scratch);
        Color badgeCol;
        if (!tl.HasLiveLos)
        {
            badgeSw.Append("GHOST ");
            badgeSw.AppendFloat(MathF.Max(0f, tl.LosLostGraceRemaining), "F1");
            badgeSw.Append("s");
            badgeCol = OrangeCol;
        }
        else if (tl.IsHardLocked)
        {
            badgeSw.Append("LOCKED");
            badgeCol = RedCol;
        }
        else
        {
            badgeSw.Append("LOCK ");
            badgeSw.AppendInt(Math.Clamp((int)MathF.Round(tl.LockProgress * 100f), 0, 100));
            badgeSw.Append("%");
            badgeCol = GoldCol;
        }
        float badgeW = _hbCanvas.MeasureTextWidth(badgeSw.Span, 10.5f, wght: 700f);
        _hbCanvas.DrawText(badgeSw.Span, rightX - badgeW, ry + 11f, 10.5f, badgeCol, wght: 700f);

        // Target name (truncated cleanly before badge; avoid overwriting _scratch while badgeSw is drawn first)
        ReadOnlySpan<char> nameSpan = TruncateWithEllipsis(_cachedTargetNameUpper, MathF.Max(40f, colW - badgeW - 8f), 12.5f, 700f, _scratch);
        _hbCanvas.DrawText(nameSpan, rx, ry + 11.5f, 12.5f, TextLight, wght: 700f);
        ry += 17f;

        // Chassis + Range + Speed
        string rawCh = string.IsNullOrEmpty(tl.LastKnownChassisId) ? "UNKNOWN" : tl.LastKnownChassisId;
        if (!ReferenceEquals(_cachedTargetChassisRaw, rawCh))
        {
            _cachedTargetChassisRaw = rawCh;
            _cachedTargetChassisUpper = Catalog.TryGetChassisSpecOrExemplar(rawCh, out var chSpec)
                ? chSpec.Name.ToUpperInvariant()
                : rawCh.ToUpperInvariant();
        }
        float dx = tl.LastKnownX - player.X;
        float dy = tl.LastKnownY - player.Y;
        float dz = tl.LastKnownZ - player.Z;
        float rangeM = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        float speedMs = MathF.Sqrt(tl.LastKnownVelX * tl.LastKnownVelX + tl.LastKnownVelY * tl.LastKnownVelY + tl.LastKnownVelZ * tl.LastKnownVelZ);

        SpanWriter sw = new(_scratch);
        sw.Append(_cachedTargetChassisUpper);
        sw.Append("  •  ");
        sw.AppendFloat(rangeM, "F0");
        sw.Append("m  •  ");
        sw.AppendFloat(speedMs, "F1");
        sw.Append(" m/s");
        _hbCanvas.DrawText(sw.Span, rx, ry + 10f, 10f, tl.HasLiveLos ? CyanCol : TextMuted, wght: 500f);
        ry += 14f;

        // Lock Progress Bar
        _hbCanvas.DrawRectFilled(rx, ry, colW, 4f, BgInner);
        _hbCanvas.DrawRectOutline(rx, ry, colW, 4f, 1.0f, BorderCol);
        if (tl.LockProgress > 0.01f)
        {
            _hbCanvas.DrawRectFilled(rx + 1f, ry + 1f, MathF.Max(1f, (colW - 2f) * Math.Clamp(tl.LockProgress, 0f, 1f)), 2f, accentCol);
        }
        ry += 8f;

        // Core HP Bar
        float maxCore = MathF.Max(1f, tl.LastKnownMaxCoreHp);
        float coreHp = MathF.Max(0f, tl.LastKnownCoreHp);
        float coreFrac = Math.Clamp(coreHp / maxCore, 0f, 1f);
        sw = new SpanWriter(_scratch);
        sw.Append("CORE ");
        sw.AppendFloat(coreHp, "F0");
        sw.Append("/");
        sw.AppendFloat(maxCore, "F0");
        float coreLblW = _hbCanvas.MeasureTextWidth(sw.Span, 10f, wght: 550f);
        float coreBarW = MathF.Max(48f, colW - coreLblW - 8f);
        _hbCanvas.DrawRectFilled(rx, ry, coreBarW, 10f, BgInner);
        _hbCanvas.DrawRectOutline(rx, ry, coreBarW, 10f, 1.0f, BorderCol);
        if (coreFrac > 0.001f)
        {
            Color cFill = !tl.HasLiveLos ? TextMuted : (coreFrac < 0.35f ? RedCol : OliveCol);
            _hbCanvas.DrawRectFilled(rx + 1f, ry + 1f, MathF.Max(1f, (coreBarW - 2f) * coreFrac), 8f, cFill);
        }
        _hbCanvas.DrawText(sw.Span, rx + coreBarW + 6f, ry + 8.5f, 10f, TextLight, wght: 550f);
        ry += 14f;

        // Thermal Bar
        float thermFrac = Math.Clamp(tl.LastKnownMaxThermalRatio / 1.5f, 0f, 1f);
        sw = new SpanWriter(_scratch);
        sw.Append("THERM ");
        sw.AppendInt(Math.Clamp((int)MathF.Round(tl.LastKnownMaxThermalRatio * 100f), 0, 999));
        sw.Append("%");
        float thermLblW = _hbCanvas.MeasureTextWidth(sw.Span, 9.5f, wght: 500f);
        float thermBarW = MathF.Max(48f, colW - thermLblW - 8f);
        _hbCanvas.DrawRectFilled(rx, ry, thermBarW, 8f, BgInner);
        _hbCanvas.DrawRectOutline(rx, ry, thermBarW, 8f, 1.0f, BorderCol);
        if (thermFrac > 0.001f)
        {
            Color tFill = !tl.HasLiveLos ? TextMuted : (tl.LastKnownMaxThermalRatio >= 0.85f ? RedCol : (tl.LastKnownMaxThermalRatio >= 0.55f ? OrangeCol : CyanCol));
            _hbCanvas.DrawRectFilled(rx + 1f, ry + 1f, MathF.Max(1f, (thermBarW - 2f) * thermFrac), 6f, tFill);
        }
        _hbCanvas.DrawText(sw.Span, rx + thermBarW + 6f, ry + 7f, 9.5f, TextMuted, wght: 500f);
        ry += 13f;

        if (_cachedTargetProfile is { } prof)
        {
            ReadOnlySpan<char> roleLine = TruncateWithEllipsis(_cachedTargetBadgeLine, colW, 9f, 650f, _scratch);
            _hbCanvas.DrawText(roleLine, rx, ry + 8f, 9f, GoldCol, wght: 650f);
            ry += 13f;

            float cellW = colW / 3f;
            EmitTargetMicroStat(rx, ry, "AIM", prof.Stats.Aim, CyanCol);
            EmitTargetMicroStat(rx + cellW, ry, "AGG", prof.Stats.Aggro, OrangeCol);
            EmitTargetMicroStat(rx + cellW * 2f, ry, "COL", prof.Stats.Cool, OliveCol);
            ry += 11f;

            EmitTargetMicroStat(rx, ry, "GRD", prof.Stats.Greed, GoldCol);
            EmitTargetMicroStat(rx + cellW, ry, "CRF", prof.Stats.Craft, TextLight);

            ReadOnlySpan<char> lockTxt = !tl.HasLiveLos ? "LOS LOST" : (tl.IsHardLocked ? "HARD LOCK" : "TRACKING");
            Color lockCol = !tl.HasLiveLos ? OrangeCol : (tl.IsHardLocked ? RedCol : GoldCol);
            float lw = _hbCanvas.MeasureTextWidth(lockTxt, 8.5f, wght: 600f);
            _hbCanvas.DrawText(lockTxt, rightX - lw, ry + 7f, 8.5f, lockCol, wght: 600f);
        }
        else if (!tl.HasLiveLos)
        {
            _hbCanvas.DrawText("LOS LOST", rx, ry + 10f, 9.5f, OrangeCol, wght: 600f);
        }
        else if (tl.IsHardLocked)
        {
            _hbCanvas.DrawText("HARD LOCK  •  GUIDED READY", rx, ry + 10f, 9.5f, RedCol, wght: 600f);
        }
        else
        {
            _hbCanvas.DrawText("TRACKING", rx, ry + 10f, 9.5f, GoldCol, wght: 500f);
        }
    }

    private void EmitTargetMicroStat(float x, float y, ReadOnlySpan<char> label, int statValue, Color fillCol)
    {
        _hbCanvas.DrawText(label, x, y + 7f, 8.5f, TextMuted, wght: 600f);
        float barX = x + 24f;
        const float barW = 42f;
        const float barH = 5f;
        _hbCanvas.DrawRectFilled(barX, y + 2f, barW, barH, BgInner);
        _hbCanvas.DrawRectOutline(barX, y + 2f, barW, barH, 1.0f, BorderCol);
        float frac = Math.Clamp(statValue / 99f, 0f, 1f);
        if (frac > 0.01f)
        {
            _hbCanvas.DrawRectFilled(barX + 1f, y + 3f, MathF.Max(1f, (barW - 2f) * frac), barH - 2f, fillCol);
        }
    }

    private void EmitScoreboardOverlay(IClientArenaSession session, MatchState state, Vector2 vpSize)
    {
        float panelW = MathF.Min(860f, vpSize.X - 40f);
        float panelH = MathF.Min(432f, vpSize.Y - 40f);
        var rect = new Rect2(
            MathF.Round((vpSize.X - panelW) * 0.5f),
            MathF.Round((vpSize.Y - panelH) * 0.5f),
            panelW,
            panelH);
        _hbCanvas.DrawPanelFrame(rect, new Color(BgDark.R, BgDark.G, BgDark.B, 0.96f), BorderCol, CyanCol, cornerLen: 14f, borderPx: 2.0f);

        float x = rect.Position.X + 16f;
        float rightX = rect.End.X - 16f;
        float y = rect.Position.Y + 24f;

        _hbCanvas.DrawText("CONTENDER ROSTER & DOSSIER  [F8 / ESC]", x, y, 14f, CyanCol, wght: 700f);

        SpanWriter hdrSw = new(_scratch);
        hdrSw.Append("SEED ");
        hdrSw.AppendInt(state.Seed);
        hdrSw.Append("  •  ");
        if (state.SquadSize > 1)
        {
            hdrSw.Append("SQUAD ");
            hdrSw.AppendInt(state.SquadSize);
        }
        else
        {
            hdrSw.Append("FFA");
        }
        float hdrW = _hbCanvas.MeasureTextWidth(hdrSw.Span, 11f, wght: 600f);
        _hbCanvas.DrawText(hdrSw.Span, rightX - hdrW, y, 11f, GoldCol, wght: 600f);
        y += 14f;

        _hbCanvas.DrawRectFilled(x, y, rightX - x, 1f, BorderCol);
        y += 16f;

        float colSlot = x;
        float colName = x + 52f;
        float colRole = x + 216f;
        float colKd = x + 332f;
        float colStatus = x + 432f;
        float colStats = x + 526f;

        _hbCanvas.DrawText("SLOT", colSlot, y, 9.5f, TextMuted, wght: 650f);
        _hbCanvas.DrawText("CONTENDER", colName, y, 9.5f, TextMuted, wght: 650f);
        _hbCanvas.DrawText("ROLE / WPN", colRole, y, 9.5f, TextMuted, wght: 650f);
        _hbCanvas.DrawText("K / DMG", colKd, y, 9.5f, TextMuted, wght: 650f);
        _hbCanvas.DrawText("STATUS", colStatus, y, 9.5f, TextMuted, wght: 650f);
        _hbCanvas.DrawText("AIM    AGG    COL    GRD    CRF", colStats, y, 9.5f, TextMuted, wght: 650f);
        y += 10f;

        int localId = session.LocalContenderId;
        int count = Math.Min(MatchState.ContenderCount, state.Contenders.Count);
        const float rowH = 29f;

        for (int i = 0; i < count; i++)
        {
            var c = state.Contenders[i];
            float rowTop = y + i * rowH;
            bool isLocal = c.Id == localId;
            bool isAlly = !isLocal && state.SquadSize > 1 && state.AreAllies(localId, c.Id);

            Color rowBg = isLocal
                ? new Color(CyanCol.R, CyanCol.G, CyanCol.B, 0.14f)
                : (isAlly ? new Color(AlliedCol.R, AlliedCol.G, AlliedCol.B, 0.08f) : BgInner);
            _hbCanvas.DrawRectFilled(x, rowTop, rightX - x, rowH - 3f, rowBg);
            _hbCanvas.DrawRectOutline(x, rowTop, rightX - x, rowH - 3f, 1.0f, isLocal ? CyanCol : BorderCol);

            float textY = rowTop + 16.5f;
            SpanWriter sw = new(_scratch);
            sw.AppendInt(i + 1);
            if (state.SquadSize > 1)
            {
                sw.Append(" S");
                sw.AppendInt(c.SquadId + 1);
            }
            _hbCanvas.DrawText(sw.Span, colSlot + 6f, textY, 10f, isAlly ? AlliedCol : TextMuted, wght: 600f);

            Color nameCol = !c.Alive ? TextMuted : (isLocal ? CyanCol : (isAlly ? AlliedCol : TextLight));
            ReadOnlySpan<char> sbName = TruncateWithEllipsis(_cachedScoreboardNames[i], 154f, 11f, 650f, _scratch);
            _hbCanvas.DrawText(sbName, colName, textY, 11f, nameCol, wght: 650f);

            Color tagCol = c.IsHuman ? CyanCol : GoldCol;
            _hbCanvas.DrawText(_cachedScoreboardTags[i], colRole, textY, 10f, tagCol, wght: 600f);

            sw = new SpanWriter(_scratch);
            sw.AppendInt(c.Kills);
            sw.Append(" / ");
            sw.AppendFloat(c.DamageDealt, "F0");
            _hbCanvas.DrawText(sw.Span, colKd, textY, 10f, TextLight, wght: 550f);

            ReadOnlySpan<char> statusText = !c.Alive
                ? (c.WaitingForRespawn ? "REDEPLOY" : "ELIM")
                : (c.IsInDropPod ? "IN POD" : "ACTIVE");
            Color statusCol = !c.Alive ? RedCol : (c.IsInDropPod ? GoldCol : OliveCol);
            _hbCanvas.DrawText(statusText, colStatus, textY, 10f, statusCol, wght: 650f);

            if (!c.IsHuman && _cachedContenderProfiles[i] is { } prof)
            {
                const float sbBarW = 46f;
                const float sbStep = 56f;
                float by = rowTop + 10f;
                DrawScoreboardStatBar(colStats + sbStep * 0f, by, sbBarW, prof.Stats.Aim, CyanCol);
                DrawScoreboardStatBar(colStats + sbStep * 1f, by, sbBarW, prof.Stats.Aggro, OrangeCol);
                DrawScoreboardStatBar(colStats + sbStep * 2f, by, sbBarW, prof.Stats.Cool, OliveCol);
                DrawScoreboardStatBar(colStats + sbStep * 3f, by, sbBarW, prof.Stats.Greed, GoldCol);
                DrawScoreboardStatBar(colStats + sbStep * 4f, by, sbBarW, prof.Stats.Craft, TextLight);
            }
            else
            {
                ReadOnlySpan<char> humanTag = isLocal ? "[YOU · HUMAN PILOT]" : "[HUMAN PILOT]";
                _hbCanvas.DrawText(humanTag, colStats, textY, 10f, CyanCol, wght: 600f);
            }
        }
    }

    private void DrawScoreboardStatBar(float x, float y, float w, int statValue, Color col)
    {
        _hbCanvas.DrawRectFilled(x, y, w, 6f, BgDark);
        _hbCanvas.DrawRectOutline(x, y, w, 6f, 1.0f, BorderCol);
        float frac = Math.Clamp(statValue / 99f, 0f, 1f);
        if (frac > 0.01f)
        {
            _hbCanvas.DrawRectFilled(x + 1f, y + 1f, MathF.Max(1f, (w - 2f) * frac), 4f, col);
        }
    }

    private void EmitChyronPanel()
    {
        if (!_chyronVisible || _chyronLineCount == 0)
        {
            return;
        }

        float fade = _chyronToastRemaining < ChyronToastFadeSec
            ? Math.Clamp(_chyronToastRemaining / ChyronToastFadeSec, 0f, 1f)
            : 1f;
        Color bgCol = new(BgDark.R, BgDark.G, BgDark.B, BgDark.A * fade);
        Color bdrCol = new(BorderCol.R, BorderCol.G, BorderCol.B, BorderCol.A * fade);
        Color goldCol = new(GoldCol.R, GoldCol.G, GoldCol.B, GoldCol.A * fade);
        Color lightCol = new(TextLight.R, TextLight.G, TextLight.B, TextLight.A * fade);
        Color mutedCol = new(TextMuted.R, TextMuted.G, TextMuted.B, TextMuted.A * fade);

        _hbCanvas.DrawPanelFrame(_chyronRect, bgCol, bdrCol, goldCol, cornerLen: 10f, borderPx: 1.2f);
        _hbCanvas.DrawRectFilled(_chyronRect.Position.X + 2f, _chyronRect.Position.Y + 4f, 3f, _chyronRect.Size.Y - 8f, goldCol);

        float x = _chyronRect.Position.X + 12f;
        float y = _chyronRect.Position.Y + 8f;

        HbGpuCommandWriter.PackClipRect(
            _chyronRect.Position.X + 10f, _chyronRect.Position.Y + 6f,
            _chyronRect.Size.X - 18f, _chyronRect.Size.Y - 12f,
            out uint cMin, out uint cMax);

        for (int i = 0; i < _chyronLineCount; i++)
        {
            bool latest = _chyronIsLatest[i];
            _hbCanvas.DrawText(
                _chyronDisplayLines[i],
                x, y + 12f,
                latest ? 11.5f : 10.8f,
                latest ? lightCol : mutedCol,
                wght: latest ? 500f : 380f,
                clipMinPacked: cMin,
                clipMaxPacked: cMax);
            y += 19f;
        }
    }

    private void EmitOutcomeBanner(
        IClientArenaSession session,
        MatchState state,
        ContenderState player,
        NetworkStatusSnapshot net)
    {
        var outcome = session.LocalOutcome;
        var recap = session.LocalDeathRecap;
        var stats = session.LocalMatchStats;

        Color accent;
        if (outcome == ClientMatchOutcome.Victory)
        {
            accent = OliveCol;
        }
        else if (outcome == ClientMatchOutcome.Defeat)
        {
            accent = RedCol;
        }
        else
        {
            accent = CyanCol;
        }

        float x = _outcomeRect.Position.X;
        float y = _outcomeRect.Position.Y;
        float w = _outcomeRect.Size.X;
        float h = _outcomeRect.Size.Y;
        float innerX = x + 14f;
        float innerW = w - 28f;

        _hbCanvas.DrawPanelFrame(_outcomeRect, BgDark, BorderCol, accent, cornerLen: 14f, borderPx: 2.0f);

        // Header status + [H] HIDE / SHOW chip
        {
            SpanWriter hdr = new(_scratch);
            if (outcome == ClientMatchOutcome.Victory)
            {
                hdr.Append("VICTORY — LAST RIG STANDING");
            }
            else if (outcome == ClientMatchOutcome.Defeat)
            {
                hdr.Append(!player.Alive ? "CHASSIS DESTROYED — AFTER-ACTION REPORT" : "MATCH COMPLETED — DEFEAT");
            }
            else
            {
                var wave = session.DropWaveState;
                float eta = wave.NextWaveAtSec is float nxt ? MathF.Max(0f, nxt - state.Time) : 0f;
                hdr.Append("AWAITING PATRON WAVE ");
                hdr.AppendInt(wave.NextWaveIndex);
                hdr.Append("  ·  ");
                hdr.AppendFloat(eta, "F1");
                hdr.Append("s (");
                hdr.AppendInt(player.RespawnsRemaining);
                hdr.Append(" LEFT)");
            }

            float maxHdrW = MathF.Max(80f, _deathRecapToggleRect.Position.X - innerX - 8f);
            float hdrY = _deathRecapCollapsed ? (y + 25f) : (y + 22f);
            float hdrSize = _deathRecapCollapsed ? 13f : 14f;
            float measuredHdrW = _hbCanvas.MeasureTextWidth(hdr.Span, hdrSize, wght: 700f);
            if (measuredHdrW <= maxHdrW)
            {
                _hbCanvas.DrawText(hdr.Span, innerX, hdrY, hdrSize, accent, wght: 700f);
            }
            else
            {
                _hbCanvas.DrawText(hdr.Span, innerX, hdrY, 12f, accent, wght: 700f);
            }
        }

        // Toggle chip ([H] HIDE / [H] SHOW)
        {
            _hbCanvas.DrawRectFilled(_deathRecapToggleRect.Position.X, _deathRecapToggleRect.Position.Y, _deathRecapToggleRect.Size.X, _deathRecapToggleRect.Size.Y, BgInner);
            _hbCanvas.DrawRectOutline(_deathRecapToggleRect.Position.X, _deathRecapToggleRect.Position.Y, _deathRecapToggleRect.Size.X, _deathRecapToggleRect.Size.Y, 1.0f, accent);
            ReadOnlySpan<char> chipLabel = _deathRecapCollapsed ? "[H] SHOW" : "[H] HIDE";
            float cw = _hbCanvas.MeasureTextWidth(chipLabel, 10f, wght: 650f);
            _hbCanvas.DrawText(chipLabel,
                _deathRecapToggleRect.Position.X + (_deathRecapToggleRect.Size.X - cw) * 0.5f,
                _deathRecapToggleRect.Position.Y + 13.5f,
                10f,
                TextLight,
                wght: 650f);
        }

        if (_deathRecapCollapsed)
        {
            return;
        }

        float curY = y + 34f;
        _hbCanvas.DrawLineSegment(x + 8f, curY, x + w - 8f, curY, 1.0f, BorderCol);

        // Killer Header + Cause Badge + Combat Log (Defeat or Respawn-Wait)
        if (outcome != ClientMatchOutcome.Victory)
        {
            float killerBlockTop = curY;
            if (recap is not null)
            {
                (ReadOnlySpan<char> badgeText, Color badgeCol) = recap.Cause switch
                {
                    DeathCauseKind.CoreBreach => ("CORE BREACH", RedCol),
                    DeathCauseKind.RingEnforcement => ("RING ENFORCEMENT", GoldCol),
                    DeathCauseKind.PatronExecution => ("PATRON EXECUTION", PatronColor),
                    DeathCauseKind.SelfDestruct => ("SELF-DESTRUCT", OrangeCol),
                    DeathCauseKind.ThermalMeltdown => ("MELTDOWN", OrangeCol),
                    DeathCauseKind.TerrainImpact => ("IMPACT", TextMuted),
                    _ => ("SYSTEM", TextMuted)
                };

                float badgeW = _hbCanvas.MeasureTextWidth(badgeText, 9.5f, wght: 700f) + 14f;
                float badgeX = innerX + innerW - badgeW;
                float badgeY = killerBlockTop + 6f;
                _hbCanvas.DrawRectFilled(badgeX, badgeY, badgeW, 18f, new Color(badgeCol.R, badgeCol.G, badgeCol.B, 0.16f));
                _hbCanvas.DrawRectOutline(badgeX, badgeY, badgeW, 18f, 1.0f, badgeCol);
                _hbCanvas.DrawText(badgeText, badgeX + 7f, badgeY + 12.5f, 9.5f, badgeCol, wght: 700f);

                float killerLineMaxW = MathF.Max(80f, badgeX - innerX - 10f);
                SpanWriter ksw = new(_scratch);
                ksw.Append("BY ");
                ksw.Append(string.IsNullOrEmpty(recap.KillerName) ? "Unknown" : recap.KillerName);
                if (!string.IsNullOrEmpty(recap.KillerChassisName))
                {
                    ksw.Append(" (");
                    ksw.Append(recap.KillerChassisName);
                    ksw.Append(")");
                }
                _hbCanvas.DrawText(ksw.Span, innerX, killerBlockTop + 19f, 12.5f, TextLight, wght: 650f);

                SpanWriter wsw = new(_scratch);
                wsw.Append(string.IsNullOrEmpty(recap.KillingWeaponName) ? "Unknown" : recap.KillingWeaponName);
                if (recap.KillingDistanceMeters > 0.5f)
                {
                    wsw.Append("  ·  ");
                    wsw.AppendInt((int)MathF.Round(recap.KillingDistanceMeters));
                    wsw.Append(" m");
                }
                if (recap.Rows.Count > 0)
                {
                    wsw.Append("  ·  LAST ");
                    wsw.AppendInt((int)MathF.Round(recap.LookbackWindowSec));
                    wsw.Append("s");
                }
                _hbCanvas.DrawText(wsw.Span, innerX, killerBlockTop + 36f, 10.5f, OrangeCol, wght: 500f);
                _ = killerLineMaxW;
            }
            else
            {
                _hbCanvas.DrawText(
                    outcome == ClientMatchOutcome.Defeat && player.Alive ? "MATCH CONCLUDED" : "ELIMINATED IN ACTION",
                    innerX, killerBlockTop + 21f, 12f, TextLight, wght: 600f);
                _hbCanvas.DrawText("Combat log telemetry unavailable for this termination", innerX, killerBlockTop + 37f, 10f, TextMuted, wght: 400f);
            }

            curY = killerBlockTop + 48f;
            _hbCanvas.DrawLineSegment(x + 8f, curY, x + w - 8f, curY, 1.0f, BorderCol);

            // Tabular Combat Log Breakdown
            if (recap is not null)
            {
                if (recap.Rows.Count > 0)
                {
                    float colSource = innerX + 6f;
                    float colWeapon = innerX + 178f;
                    float colHits = innerX + 344f;
                    float colDmg = innerX + 394f;

                    _hbCanvas.DrawText("SOURCE", colSource, curY + 13.5f, 9.5f, TextMuted, wght: 600f);
                    _hbCanvas.DrawText("WEAPON", colWeapon, curY + 13.5f, 9.5f, TextMuted, wght: 600f);
                    _hbCanvas.DrawText("HITS", colHits, curY + 13.5f, 9.5f, TextMuted, wght: 600f);
                    _hbCanvas.DrawText("ARM / CORE DMG", colDmg, curY + 13.5f, 9.5f, TextMuted, wght: 600f);
                    curY += 20f;

                    int shown = Math.Min(IncomingDamageLedger.MaxReportRows, recap.Rows.Count);
                    for (int i = 0; i < shown; i++)
                    {
                        var row = recap.Rows[i];
                        bool lethal = row.IsKillingBlow;
                        if (lethal)
                        {
                            _hbCanvas.DrawRectFilled(innerX, curY, innerW, 19f, new Color(0.32f, 0.09f, 0.08f, 0.72f));
                            _hbCanvas.DrawRectFilled(innerX, curY, 2.5f, 19f, RedCol);
                        }
                        else if ((i & 1) == 1)
                        {
                            _hbCanvas.DrawRectFilled(innerX, curY, innerW, 19f, new Color(1f, 1f, 1f, 0.03f));
                        }

                        Color srcCol = row.SourceKind switch
                        {
                            DamageSourceKind.PatronSpectator => PatronColor,
                            DamageSourceKind.RingEnforcement => GoldCol,
                            DamageSourceKind.SelfSplash => OrangeCol,
                            _ => lethal ? Colors.White : TextLight
                        };

                        float textY = curY + 13f;
                        ReadOnlySpan<char> srcSpan = TruncateWithEllipsis(
                            string.IsNullOrEmpty(row.SourceName) ? "System" : row.SourceName,
                            164f, 10.5f, lethal ? 650f : 480f, _scratch);
                        _hbCanvas.DrawText(srcSpan, colSource, textY, 10.5f, srcCol, wght: lethal ? 650f : 480f);

                        ReadOnlySpan<char> weapSpan = TruncateWithEllipsis(
                            string.IsNullOrEmpty(row.WeaponName) ? "Unknown" : row.WeaponName,
                            158f, 10.5f, 450f, _scratch);
                        _hbCanvas.DrawText(weapSpan, colWeapon, textY, 10.5f, lethal ? TextLight : TextMuted, wght: 450f);

                        SpanWriter hsw = new(_scratch);
                        hsw.Append("x");
                        hsw.AppendInt(row.HitCount);
                        _hbCanvas.DrawText(hsw.Span, colHits, textY, 10.5f, lethal ? GoldCol : TextLight, wght: 550f);

                        SpanWriter dsw = new(_scratch);
                        dsw.AppendInt((int)MathF.Round(row.ArmorDamage));
                        dsw.Append(" / ");
                        dsw.AppendInt((int)MathF.Round(row.CoreDamage));
                        if (lethal)
                        {
                            dsw.Append("  LETHAL");
                        }
                        _hbCanvas.DrawText(dsw.Span, colDmg, textY, 10.5f, lethal ? GoldCol : TextLight, wght: lethal ? 700f : 500f);

                        curY += 20f;
                    }

                    if (recap.OverflowHitCount > 0)
                    {
                        SpanWriter ovw = new(_scratch);
                        ovw.Append("+");
                        ovw.AppendInt(recap.OverflowHitCount);
                        ovw.Append(" earlier hits in last ");
                        ovw.AppendInt((int)MathF.Round(recap.LookbackWindowSec));
                        ovw.Append("s");
                        _hbCanvas.DrawText(ovw.Span, colSource, curY + 12.5f, 9.5f, TextMuted, wght: 450f);
                        curY += 18f;
                    }
                    curY += 6f;
                }
                else
                {
                    _hbCanvas.DrawText("No prior incoming hits recorded in lookback window", innerX + 6f, curY + 14.5f, 10f, TextMuted, wght: 450f);
                    curY += 22f;
                }
            }
        }

        // 2-Row Match Summary & Player Stats Strip
        float statsTop = curY + 4f;
        const float row1H = 42f;
        const float row2H = 34f;
        float statsH = row1H + row2H;
        _hbCanvas.DrawRectFilled(innerX, statsTop, innerW, statsH, BgInner);
        _hbCanvas.DrawRectOutline(innerX, statsTop, innerW, statsH, 1.0f, BorderCol);
        _hbCanvas.DrawLineSegment(innerX, statsTop + row1H, innerX + innerW, statsTop + row1H, 1.0f, BorderCol);

        // Row 1: PLACE | KILLS | SURVIVED | DAMAGE (ARM / CORE)
        float colW4 = innerW * 0.25f;
        for (int c = 1; c < 4; c++)
        {
            float dx = innerX + colW4 * c;
            _hbCanvas.DrawLineSegment(dx, statsTop + 4f, dx, statsTop + row1H - 4f, 1.0f, BorderCol);
        }

        // Place
        _hbCanvas.DrawText("PLACE", innerX + 8f, statsTop + 12f, 9f, TextMuted, wght: 600f);
        {
            SpanWriter psw = new(_scratch);
            psw.Append("#");
            psw.AppendInt(stats.Placement);
            psw.Append(" / ");
            psw.AppendInt(Math.Max(1, stats.TotalContenders));
            _hbCanvas.DrawText(psw.Span, innerX + 8f, statsTop + 29f, 13.5f, stats.Placement == 1 ? GoldCol : TextLight, wght: 700f);
        }

        // Kills
        float kColX = innerX + colW4 + 8f;
        _hbCanvas.DrawText("KILLS", kColX, statsTop + 12f, 9f, TextMuted, wght: 600f);
        {
            SpanWriter ksw = new(_scratch);
            ksw.AppendInt(stats.Kills);
            if (stats.SpectatorKills > 0)
            {
                ksw.Append(" (");
                ksw.AppendInt(stats.ContenderKills);
                ksw.Append("C/");
                ksw.AppendInt(stats.SpectatorKills);
                ksw.Append("P)");
            }
            _hbCanvas.DrawText(ksw.Span, kColX, statsTop + 29f, 13.5f, stats.Kills > 0 ? OliveCol : TextLight, wght: 700f);
        }

        // Survived
        float sColX = innerX + colW4 * 2f + 8f;
        _hbCanvas.DrawText("SURVIVED", sColX, statsTop + 12f, 9f, TextMuted, wght: 600f);
        {
            int totalSec = Math.Max(0, (int)MathF.Floor(stats.SurvivalTimeSec));
            int mins = totalSec / 60;
            int secs = totalSec % 60;
            SpanWriter ssw = new(_scratch);
            ssw.AppendInt(mins);
            ssw.Append(":");
            if (secs < 10) ssw.Append("0");
            ssw.AppendInt(secs);
            _hbCanvas.DrawText(ssw.Span, sColX, statsTop + 29f, 13.5f, TextLight, wght: 700f);
        }

        // Damage Dealt (with ARM / CORE sub-line)
        float dColX = innerX + colW4 * 3f + 8f;
        _hbCanvas.DrawText("DAMAGE", dColX, statsTop + 12f, 9f, TextMuted, wght: 600f);
        {
            SpanWriter dsw = new(_scratch);
            dsw.AppendInt((int)MathF.Round(stats.DamageDealt));
            _hbCanvas.DrawText(dsw.Span, dColX, statsTop + 26.5f, 12.5f, OrangeCol, wght: 700f);

            SpanWriter subDmg = new(_scratch);
            subDmg.Append("A ");
            subDmg.AppendInt((int)MathF.Round(stats.ArmorDamageDealt));
            subDmg.Append(" · C ");
            subDmg.AppendInt((int)MathF.Round(stats.CoreDamageDealt));
            _hbCanvas.DrawText(subDmg.Span, dColX, statsTop + 38.5f, 8.8f, TextMuted, wght: 500f);
        }

        // Row 2: COMPONENTS | CORE HITS | CORE BREACHES
        float row2Top = statsTop + row1H;
        float colW3 = innerW / 3f;
        for (int c = 1; c < 3; c++)
        {
            float dx = innerX + colW3 * c;
            _hbCanvas.DrawLineSegment(dx, row2Top + 4f, dx, row2Top + row2H - 4f, 1.0f, BorderCol);
        }

        _hbCanvas.DrawText("COMPONENTS", innerX + 8f, row2Top + 12f, 9f, TextMuted, wght: 600f);
        {
            SpanWriter csw = new(_scratch);
            csw.AppendInt(stats.ComponentsDestroyed);
            _hbCanvas.DrawText(csw.Span, innerX + 8f, row2Top + 27f, 12f, stats.ComponentsDestroyed > 0 ? CyanCol : TextLight, wght: 650f);
        }

        float chColX = innerX + colW3 + 8f;
        _hbCanvas.DrawText("CORE HITS", chColX, row2Top + 12f, 9f, TextMuted, wght: 600f);
        {
            SpanWriter chsw = new(_scratch);
            chsw.AppendInt(stats.CoreHits);
            _hbCanvas.DrawText(chsw.Span, chColX, row2Top + 27f, 12f, TextLight, wght: 650f);
        }

        float cbColX = innerX + colW3 * 2f + 8f;
        _hbCanvas.DrawText("CORE BREACHES", cbColX, row2Top + 12f, 9f, TextMuted, wght: 600f);
        {
            SpanWriter cbsw = new(_scratch);
            cbsw.AppendInt(stats.CoreBreaches);
            _hbCanvas.DrawText(cbsw.Span, cbColX, row2Top + 27f, 12f, stats.CoreBreaches > 0 ? OliveCol : TextLight, wght: 650f);
        }

        // Action Footer (clickable PLAY AGAIN button on final Solo/ListenHost Victory/Defeat)
        if (_outcomePlayAgainRect.Size.X > 0f &&
            (outcome == ClientMatchOutcome.Victory || outcome == ClientMatchOutcome.Defeat) &&
            net.Mode != NetworkMode.RemoteClient)
        {
            _hbCanvas.DrawRectFilled(_outcomePlayAgainRect.Position.X, _outcomePlayAgainRect.Position.Y, _outcomePlayAgainRect.Size.X, _outcomePlayAgainRect.Size.Y, BgInner);
            _hbCanvas.DrawRectOutline(_outcomePlayAgainRect.Position.X, _outcomePlayAgainRect.Position.Y, _outcomePlayAgainRect.Size.X, _outcomePlayAgainRect.Size.Y, 1.5f, accent);
            ReadOnlySpan<char> btnText = net.Mode == NetworkMode.ListenHost
                ? "RETURN TO LOBBY"
                : _cachedPlayAgainLabel.AsSpan();
            float bw = _hbCanvas.MeasureTextWidth(btnText, 12f, wght: 700f);
            _hbCanvas.DrawText(
                btnText,
                _outcomePlayAgainRect.Position.X + (_outcomePlayAgainRect.Size.X - bw) * 0.5f,
                _outcomePlayAgainRect.Position.Y + 17.5f,
                12f,
                accent,
                wght: 700f);
        }
        else
        {
            ReadOnlySpan<char> footer;
            if (outcome == ClientMatchOutcome.Victory)
            {
                footer = net.Mode == NetworkMode.RemoteClient ? "Returning to lobby soon..." : _cachedOutcomeNewDrop;
            }
            else if (outcome == ClientMatchOutcome.Defeat)
            {
                footer = net.Mode == NetworkMode.RemoteClient
                    ? (state.Phase == MatchPhase.Completed ? "Returning to lobby soon..." : "Spectating live match...")
                    : _cachedOutcomeRedeploy;
            }
            else
            {
                footer = "Waiting for next Patron Drop Wave...";
            }
            float fw = _hbCanvas.MeasureTextWidth(footer, 11.5f, wght: 550f);
            _hbCanvas.DrawText(footer, x + (w - fw) * 0.5f, y + h - 10f, 11.5f, accent, wght: 550f);
        }
    }

    // -------------------------------------------------------------------------
    // 6. 3D World Markers: Squad Chevrons + Target Boxes + Offscreen Arrows
    // Preserves ALL Soul-verified invariants from 8310246 (0 GC allocs on hot path)
    // -------------------------------------------------------------------------
    private void EmitWorldMarkers(
        IClientArenaSession session,
        MatchState state,
        ContenderState localPlayer,
        Vector2 viewSize)
    {
        if (_projectWorld is null || viewSize.X < 64f || viewSize.Y < 64f)
        {
            return;
        }

        int localId = session.LocalContenderId;
        if (localId < 0 || localId >= state.Contenders.Count || !localPlayer.Alive)
        {
            return;
        }

        var (localPos, _, _) = session.GetInterpolatedContenderPose(localId, _syncAlpha);
        Vector2 center = viewSize * 0.5f;
        float halfW = MathF.Max(16f, center.X - BorderPad);
        float halfH = MathF.Max(16f, center.Y - BorderPad);
        Span<Rect2> placedBadges = stackalloc Rect2[8];
        int placedBadgeCount = 0;

        // 0. Drop / Salvage brackets (inspection-only <= 12m or reticle hover <= 160m with static LOS, 0 B GC)
        EmitDropBrackets(session, state, localPlayer, localPos, viewSize, center);

        // 0b. Mid-air & landed orbital-drop mouseover/reticle hover tooltip pill (0 B GC)
        EmitDropAndPodHoverTooltip(session, state, localPlayer, localPos, viewSize, center);

        // 1. Allied squad chevrons (only when SquadSize > 1: Solo vs Trio mutual exclusion)
        if (state.SquadSize > 1)
        {
            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (c.Id == localId || !c.Alive || !state.AreAllies(localId, c.Id)) continue;

                var (allyPos, _, _) = session.GetInterpolatedContenderPose(c.Id, _syncAlpha);
                float dist = (allyPos - localPos).Length();
                float headOffset = c.IsInDropPod ? 3.4f : (c.Grid.Spec.HalfHeight + 1.9f);
                var worldHead = new System.Numerics.Vector3(allyPos.X, allyPos.Y + headOffset, allyPos.Z);
                var (valid, inFront, sp, camLocal) = _projectWorld(worldHead);
                if (!valid) continue;

                bool inFrame = inFront &&
                    sp.X >= BorderPad && sp.X <= viewSize.X - BorderPad &&
                    sp.Y >= BorderPad && sp.Y <= viewSize.Y - BorderPad;

                SpanWriter sw = new(_scratch);
                sw.Append(c.Name);
                sw.Append(" ");
                sw.AppendFloat(dist, "F0");
                sw.Append("m");
                ReadOnlySpan<char> label = sw.Span;

                if (inFrame)
                {
                    // Pointing down chevron above ally head (+PI/2 in screen coords)
                    _hbCanvas.DrawChevron(sp.X, sp.Y, 12f, MathF.PI * 0.5f, AlliedCol);
                    float lw = _hbCanvas.MeasureTextWidth(label, 10.5f, wght: 550f);
                    float lx = Math.Clamp(sp.X - lw * 0.5f, 6f, MathF.Max(6f, viewSize.X - lw - 6f));
                    float ly = sp.Y - 10f;
                    var aboveBox = new Rect2(lx - 1f, ly - 11f, lw + 2f, 13f);
                    if (IntersectsStaticHudPanel(aboveBox) || aboveBox.Position.Y < 2f)
                    {
                        ly = sp.Y + 19f;
                    }
                    var finalBox = new Rect2(lx - 1f, ly - 11f, lw + 2f, 13f);
                    if (!IntersectsStaticHudPanel(finalBox))
                    {
                        _hbCanvas.DrawText(label, lx, ly, 10.5f, AlliedCol, wght: 550f);
                    }
                }
                else
                {
                    Vector2 dir = ComputeOffscreenDirection(camLocal);
                    Vector2 edge = ComputeSafeEdgePos(center, halfW, halfH, dir);
                    float angle = MathF.Atan2(dir.Y, dir.X);
                    float labelW = _hbCanvas.MeasureTextWidth(label, 10.5f, wght: 550f);
                    Vector2 textPos = ComputeInwardLabelPos(edge, dir, viewSize, label);
                    ResolveOffscreenBadgeOverlap(ref edge, ref textPos, labelW, dir, viewSize, placedBadges, ref placedBadgeCount);
                    _hbCanvas.DrawDirectionalArrow(edge.X, edge.Y, 13f, angle, new Color(AlliedCol.R, AlliedCol.G, AlliedCol.B, 0.88f));
                    _hbCanvas.DrawText(label, textPos.X, textPos.Y, 10.5f, new Color(AlliedCol.R, AlliedCol.G, AlliedCol.B, 0.90f), wght: 550f);
                }
            }
        }

        // 1b. Descending enemy contender drop-pod markers (ONLY when IsContenderVisible && dist<=450m && !occluded)
        var activePods = session.ActivePods;
        if (activePods.Count > 0)
        {
            System.Numerics.Vector3 podRayOrigin = _getCameraWorldPos is not null
                ? _getCameraWorldPos()
                : localPos + new System.Numerics.Vector3(0f, 2.0f, 0f);
            for (int i = 0; i < activePods.Count; i++)
            {
                var pod = activePods[i];
                if (pod.PodKind != OrbitalPodKind.Contender || pod.Phase == OrbitalPodPhase.Popped)
                {
                    continue;
                }
                int cid = pod.ContenderId;
                if (cid < 0 || cid >= state.Contenders.Count || cid == localId || state.AreAllies(localId, cid))
                {
                    continue;
                }
                if (!session.IsContenderVisible(cid))
                {
                    continue;
                }

                System.Numerics.Vector3 podPos = session.TryGetInterpolatedPodPose(pod.PodId, _syncAlpha, out var ipos, out _, out _)
                    ? ipos
                    : new System.Numerics.Vector3(pod.X, pod.Y, pod.Z);
                float dist = (podPos - localPos).Length();
                if (dist > 450f)
                {
                    continue;
                }
                if (IsDropOccludedByStaticWorld(session, state.Terrain, podRayOrigin, podPos))
                {
                    continue;
                }

                var worldAnchor = new System.Numerics.Vector3(podPos.X, podPos.Y + 2.4f, podPos.Z);
                var (valid, inFront, sp, _) = _projectWorld(worldAnchor);
                if (!valid || !inFront ||
                    sp.X < BorderPad || sp.X > viewSize.X - BorderPad ||
                    sp.Y < BorderPad || sp.Y > viewSize.Y - BorderPad)
                {
                    continue;
                }

                ReadOnlySpan<char> podName = _cachedPodLabels[cid];
                float nameW = _hbCanvas.MeasureTextWidth(podName, 10f, wght: 650f);
                SpanWriter podSw = new(_scratch);
                podSw.Append("POD ");
                podSw.AppendFloat(dist, "F0");
                podSw.Append("m");
                ReadOnlySpan<char> distSpan = podSw.Span;
                float distW = _hbCanvas.MeasureTextWidth(distSpan, 9.5f, wght: 600f);

                float maxW = MathF.Max(nameW, distW);
                float nx = Math.Clamp(sp.X - nameW * 0.5f, 6f, MathF.Max(6f, viewSize.X - nameW - 6f));
                float dxText = Math.Clamp(sp.X - distW * 0.5f, 6f, MathF.Max(6f, viewSize.X - distW - 6f));
                float boxX = MathF.Min(nx, dxText) - 2f;
                float ny = sp.Y - 18f;
                var podBox = new Rect2(boxX, ny - 10f, maxW + 4f, 24f);
                if (!IntersectsStaticHudPanel(podBox) && podBox.Position.Y >= 2f)
                {
                    _hbCanvas.DrawText(podName, nx + 1f, ny + 1f, 10f, ShadowCol, wght: 650f);
                    _hbCanvas.DrawText(podName, nx, ny, 10f, GoldCol, wght: 650f);
                    _hbCanvas.DrawText(distSpan, dxText + 1f, ny + 12f, 9.5f, ShadowCol, wght: 600f);
                    _hbCanvas.DrawText(distSpan, dxText, ny + 11f, 9.5f, OrangeCol, wght: 600f);
                }
            }
        }

        // 2. Visible enemy contenders (strictly obeying fog-of-war / LOS)
        _offscreenHostiles.Clear();
        ulong playerLockedStableId = localPlayer.TargetLock.LockedStableId;
        float playerLockProgress = localPlayer.TargetLock.LockProgress;
        bool playerLockLiveLos = localPlayer.TargetLock.HasLiveLos;
        LastLeadPipCount = 0;

        for (int i = 0; i < state.Contenders.Count; i++)
        {
            var c = state.Contenders[i];
            if (c.Id == localId || !c.Alive || state.AreAllies(localId, c.Id)) continue;
            if (!session.IsContenderVisible(c.Id)) continue;
            if (!session.TryGetLocalContenderContact(c.Id, out var mem) || !mem.VisibleToPlayer) continue;

            var (pos, rot, vel) = session.GetInterpolatedContenderPose(c.Id, _syncAlpha);
            float dist = (pos - localPos).Length();
            bool targetingLocal = c.AiTargetContenderId == localId;
            ulong cStableId = TargetStableIds.ForContender(c.Id);
            bool isPlayerLocked = playerLockedStableId == cStableId;
            Color col = targetingLocal ? RedCol : (isPlayerLocked ? GoldCol : OrangeCol);
            float hpRatio = c.Grid.MaxCoreHp > 0f ? c.Grid.CoreHp / c.Grid.MaxCoreHp : 1f;

            float halfBoundW = c.IsInDropPod ? 1.4f : c.Grid.Spec.HalfWidth;
            float halfBoundH = c.IsInDropPod ? 1.8f : c.Grid.Spec.HalfHeight;
            float halfBoundL = c.IsInDropPod ? 1.4f : c.Grid.Spec.HalfLength;

            ProcessHostileTarget(
                pos, rot, halfBoundW, halfBoundH, halfBoundL,
                dist, hpRatio, col, targetingLocal,
                isPlayerLocked, playerLockProgress, playerLockLiveLos, viewSize, c.Id);

            if (isPlayerLocked && playerLockLiveLos)
            {
                System.Numerics.Vector3 tgtAim = new(pos.X, MatchRules.GetTargetAimY(pos.Y, c.Grid.Spec), pos.Z);
                EmitBallisticLeadPips(localPlayer, localPos, tgtAim, vel, viewSize);
            }
        }

        // 3. Visible hostile/provoked spectators (neutral tourists do NOT get hostile target boxes)
        var specs = state.Spectators.Spectators;
        for (int i = 0; i < specs.Count; i++)
        {
            var s = specs[i];
            if (!s.Alive || s.Stance == SpectatorStance.Neutral) continue;
            if (!session.IsSpectatorVisible(s.Id)) continue;
            if (!session.TryGetLocalSpectatorContact(s.Id, out var mem) || !mem.VisibleToPlayer) continue;

            var (pos, rot, vel) = session.GetInterpolatedSpectatorPose(s.Id, _syncAlpha);
            float dist = (pos - localPos).Length();
            bool lockedOnLocal = s.TargetContenderId == localId;
            ulong sStableId = TargetStableIds.ForSpectator(s.Id);
            bool isPlayerLocked = playerLockedStableId == sStableId;
            Color col = (lockedOnLocal || isPlayerLocked) ? RedCol : OrangeCol;
            float hpRatio = s.Grid.MaxCoreHp > 0f ? s.Grid.CoreHp / s.Grid.MaxCoreHp : 1f;

            ProcessHostileTarget(
                pos, rot, s.Grid.Spec.HalfWidth, s.Grid.Spec.HalfHeight, s.Grid.Spec.HalfLength,
                dist, hpRatio, col, lockedOnLocal,
                isPlayerLocked, playerLockProgress, playerLockLiveLos, viewSize);

            if (isPlayerLocked && playerLockLiveLos)
            {
                System.Numerics.Vector3 tgtAim = new(pos.X, MatchRules.GetTargetAimY(pos.Y, s.Grid.Spec), pos.Z);
                EmitBallisticLeadPips(localPlayer, localPos, tgtAim, vel, viewSize);
            }
        }

        // 3b. Frozen ghost bracket during 1.5s LOS-loss grace (strictly uses LastKnown* — NEVER live occluded target state!)
        if (playerLockedStableId != 0 && !playerLockLiveLos)
        {
            var tl = localPlayer.TargetLock;
            var ghostPos = new System.Numerics.Vector3(tl.LastKnownX, tl.LastKnownY, tl.LastKnownZ);
            float halfWBox = 1.6f, halfHBox = 1.8f, halfLBox = 1.6f;
            if (!string.IsNullOrEmpty(tl.LastKnownChassisId) && Catalog.TryGetChassisSpecOrExemplar(tl.LastKnownChassisId, out var gSpec))
            {
                halfWBox = gSpec.HalfWidth;
                halfHBox = gSpec.HalfHeight;
                halfLBox = gSpec.HalfLength;
            }
            float ghostDist = (ghostPos - localPos).Length();
            ProcessHostileTarget(
                ghostPos, System.Numerics.Quaternion.Identity, halfWBox, halfHBox, halfLBox,
                ghostDist, tl.LastKnownCoreHpRatio, new Color(OrangeCol.R, OrangeCol.G, OrangeCol.B, 0.55f),
                isLockedOnLocal: false, isPlayerLockedTarget: true, lockProgress: playerLockProgress, hasLiveLos: false, viewSize);
        }

        // 4. Off-screen hostile arrows (locked-on threats first, then nearest visible hostiles)
        if (_offscreenHostiles.Count > 0)
        {
            _offscreenHostiles.Sort(OffscreenSortComparison);
            int count = Math.Min(_offscreenHostiles.Count, MaxOffscreenHostileArrows);
            for (int i = 0; i < count; i++)
            {
                EmitOffscreenArrow(_offscreenHostiles[i], viewSize, center, halfW, halfH, placedBadges, ref placedBadgeCount);
            }
        }
    }

    private static bool IsDropOccludedByStaticWorld(
        IClientArenaSession? session,
        TerrainField terrain,
        System.Numerics.Vector3 rayOrigin,
        System.Numerics.Vector3 targetPos)
    {
        System.Numerics.Vector3 delta = targetPos - rayOrigin;
        float rayLen = delta.Length();
        if (rayLen <= 0.75f)
        {
            return false;
        }

        float maxAllowedDist = rayLen - 0.75f;
        if (session is not null)
        {
            var hit = session.CastStaticWorldRayClosest(rayOrigin, delta);
            if (hit.Hit && hit.Fraction * rayLen < maxAllowedDist)
            {
                return true;
            }
        }

        float invLen = 1f / rayLen;
        if (terrain.Raycast(
                rayOrigin.X, rayOrigin.Y, rayOrigin.Z,
                delta.X * invLen, delta.Y * invLen, delta.Z * invLen,
                maxAllowedDist,
                out _, out _, out _, out float terrainDist) &&
            terrainDist < maxAllowedDist)
        {
            return true;
        }

        return false;
    }

    private void EmitDropBrackets(
        IClientArenaSession? session,
        MatchState state,
        ContenderState localPlayer,
        System.Numerics.Vector3 localPos,
        Vector2 viewSize,
        Vector2 screenCenter)
    {
        bool show = _gameSettings?.ShowDropBrackets ?? true;
        if (!show || localPlayer.IsInDropPod || _projectWorld is null)
        {
            LastDropBracketCount = 0;
            LastHoveredDropInspectVisible = false;
            HoveredInteractableDropId = 0;
            return;
        }

        const float maxDistSq = TacticalRadarMath.DropBracketMaxDistanceMeters * TacticalRadarMath.DropBracketMaxDistanceMeters;
        const float reticleHoverSq = TacticalRadarMath.DropReticleHoverPx * TacticalRadarMath.DropReticleHoverPx;
        const float pickupDistSq = MatchState.PickupRadius * MatchState.PickupRadius;
        System.Numerics.Vector3 rayOrigin = _getCameraWorldPos is not null
            ? _getCameraWorldPos()
            : localPos + new System.Numerics.Vector3(0f, 2.0f, 0f);

        int count = 0;
        var drops = state.GroundDrops;
        for (int i = 0; i < drops.Count; i++)
        {
            var d = drops[i];
            if (d.PickedUp || !d.HasPayload)
            {
                continue;
            }

            float dx = d.X - localPos.X;
            float dz = d.Z - localPos.Z;
            float xzSq = dx * dx + dz * dz;
            if (xzSq > maxDistSq)
            {
                continue;
            }

            float groundY = state.Terrain.SampleHeight(d.X, d.Z);
            float anchorY = d.Chassis is { } ch
                ? groundY + ch.HalfHeight * 0.72f
                : groundY + 0.65f;
            float dy = anchorY - localPos.Y;
            float distSq = xzSq + dy * dy;
            if (distSq > maxDistSq)
            {
                continue;
            }

            var worldTarget = new System.Numerics.Vector3(d.X, anchorY, d.Z);
            var (valid, inFront, sp, camLocal) = _projectWorld(worldTarget);
            if (!valid || !inFront ||
                sp.X < 12f || sp.X > viewSize.X - 12f ||
                sp.Y < 12f || sp.Y > viewSize.Y - 12f)
            {
                continue;
            }

            float reticleDistSq = (sp - screenCenter).LengthSquared();
            if (!TacticalRadarMath.IsDropInspectEligible(distSq, reticleDistSq))
            {
                continue;
            }

            float boxSize = d.Chassis is not null
                ? Math.Clamp(1.55f * 640f / MathF.Max(4f, camLocal.Z), 22f, 62f)
                : Math.Clamp(0.95f * 640f / MathF.Max(4f, camLocal.Z), 16f, 40f);
            float half = boxSize * 0.5f;
            if (IntersectsStaticHudPanel(new Rect2(sp.X - half, sp.Y - half, boxSize, boxSize)))
            {
                continue;
            }

            if (IsDropOccludedByStaticWorld(session, state.Terrain, rayOrigin, worldTarget))
            {
                continue;
            }

            TacticalRadarMath.InsertClosestDropCandidate(i, distSq, _dropBracketIndices, _dropBracketDistSq, ref count);
        }

        if (count == 0)
        {
            LastDropBracketCount = 0;
            LastHoveredDropInspectVisible = false;
            HoveredInteractableDropId = 0;
            return;
        }

        int hoveredIdx = -1;
        float bestRetSq = reticleHoverSq;
        for (int k = 0; k < count; k++)
        {
            var d = drops[_dropBracketIndices[k]];
            float groundY = state.Terrain.SampleHeight(d.X, d.Z);
            float anchorY = d.Chassis is { } ch ? groundY + ch.HalfHeight * 0.72f : groundY + 0.65f;
            var (valid, inFront, sp, _) = _projectWorld(new System.Numerics.Vector3(d.X, anchorY, d.Z));
            if (!valid || !inFront) continue;
            float rSq = (sp - screenCenter).LengthSquared();
            if (rSq <= bestRetSq)
            {
                bestRetSq = rSq;
                hoveredIdx = k;
            }
        }
        LastHoveredDropInspectVisible = hoveredIdx >= 0;
        if (hoveredIdx >= 0)
        {
            var hoveredDrop = drops[_dropBracketIndices[hoveredIdx]];
            float hdx = hoveredDrop.X - localPlayer.X;
            float hdz = hoveredDrop.Z - localPlayer.Z;
            HoveredInteractableDropId = hdx * hdx + hdz * hdz <= pickupDistSq ? hoveredDrop.Id : 0;
        }
        else
        {
            HoveredInteractableDropId = 0;
        }

        int drawnCount = 0;
        for (int k = 0; k < count; k++)
        {
            var d = drops[_dropBracketIndices[k]];
            float groundY = state.Terrain.SampleHeight(d.X, d.Z);
            float anchorY = d.Chassis is { } ch ? groundY + ch.HalfHeight * 0.72f : groundY + 0.65f;
            var (valid, inFront, sp, camLocal) = _projectWorld(new System.Numerics.Vector3(d.X, anchorY, d.Z));
            if (!valid || !inFront) continue;

            bool isHovered = k == hoveredIdx;
            float distM = MathF.Sqrt(MathF.Max(0f, _dropBracketDistSq[k]));
            float boxSize = d.Chassis is not null
                ? Math.Clamp(1.55f * 640f / MathF.Max(4f, camLocal.Z), 22f, 62f)
                : Math.Clamp(0.95f * 640f / MathF.Max(4f, camLocal.Z), 16f, 40f);

            float half = boxSize * 0.5f;
            var boxRect = new Rect2(sp.X - half, sp.Y - half, boxSize, boxSize);
            if (IntersectsStaticHudPanel(boxRect))
            {
                continue;
            }
            drawnCount++;

            Color baseCol = d.Chassis is not null
                ? CyanCol
                : d.RepairKind == FieldRepairKind.InstantCoreKit
                    ? RepairNanokitCol
                    : d.RepairKind == FieldRepairKind.SlowPatch
                        ? RepairPatchCol
                        : (d.Module is { IsImperial: true }
                            ? GoldCol
                            : (d.Module is { Kind: HardpointKind.Weapon } ? DropWeaponAmberCol : DropModuleSageCol));

            float strokeAlpha = isHovered ? 0.98f : 0.80f;
            float thickness = isHovered ? 2.0f : 1.45f;
            float arm = Math.Clamp(boxSize * 0.22f, 4f, 9.5f);
            Color strokeCol = new(baseCol.R, baseCol.G, baseCol.B, strokeAlpha);
            Color shadowCol = new(0.04f, 0.05f, 0.04f, isHovered ? 0.75f : 0.52f);

            float x0 = boxRect.Position.X;
            float y0 = boxRect.Position.Y;
            float x1 = x0 + boxSize;
            float y1 = y0 + boxSize;

            _hbCanvas.DrawTargetBracketCorner(x0 - 0.6f, y0 - 0.6f, arm + 1.1f, thickness + 1.2f, 0, shadowCol);
            _hbCanvas.DrawTargetBracketCorner(x1 + 0.6f, y0 - 0.6f, arm + 1.1f, thickness + 1.2f, 1, shadowCol);
            _hbCanvas.DrawTargetBracketCorner(x1 + 0.6f, y1 + 0.6f, arm + 1.1f, thickness + 1.2f, 2, shadowCol);
            _hbCanvas.DrawTargetBracketCorner(x0 - 0.6f, y1 + 0.6f, arm + 1.1f, thickness + 1.2f, 3, shadowCol);

            _hbCanvas.DrawTargetBracketCorner(x0, y0, arm, thickness, 0, strokeCol);
            _hbCanvas.DrawTargetBracketCorner(x1, y0, arm, thickness, 1, strokeCol);
            _hbCanvas.DrawTargetBracketCorner(x1, y1, arm, thickness, 2, strokeCol);
            _hbCanvas.DrawTargetBracketCorner(x0, y1, arm, thickness, 3, strokeCol);
            _hbCanvas.DrawDiamond(sp.X, sp.Y, isHovered ? 3.2f : 2.2f, strokeCol);

            SpanWriter sw = new(_dropLabelScratch);
            if (d.IsContested)
            {
                sw.Append("CONTESTED • ");
            }
            sw.AppendInt(Mathf.RoundToInt(distM));
            sw.Append("m ");
            if (d.Chassis is { } chSpec)
            {
                if (isHovered)
                {
                    sw.Append("CHASSIS • ");
                }
                sw.Append(chSpec.Name);
            }
            else if (d.RepairKind == FieldRepairKind.SlowPatch)
            {
                sw.Append(isHovered ? "PATCH • QUICK HEAL (4s HoT)" : "PATCH");
            }
            else if (d.RepairKind == FieldRepairKind.InstantCoreKit)
            {
                sw.Append(isHovered ? "NANOKIT • LONG HEAL (12s FULL)" : "NANOKIT");
            }
            else if (d.Module is { } modSpec)
            {
                if (isHovered)
                {
                    if (modSpec.Procedural is { } proc)
                    {
                        sw.Append("[");
                        sw.Append(proc.ManufacturerLabel);
                        sw.Append("] ");
                    }
                    else if (modSpec.IsImperial)
                    {
                        sw.Append("IMP ");
                    }
                    else
                    {
                        sw.Append(modSpec.Kind == HardpointKind.Weapon ? "WEP • " : "MOD • ");
                    }
                }
                sw.Append(modSpec.Name);
            }

            ReadOnlySpan<char> tagSpan = sw.Span;
            float fontSize = isHovered ? 11f : 9.8f;
            float fontWght = isHovered ? 650f : 550f;
            float tagW = _hbCanvas.MeasureTextWidth(tagSpan, fontSize, wght: fontWght);
            float tx = Math.Clamp(sp.X - tagW * 0.5f, 6f, MathF.Max(6f, viewSize.X - tagW - 6f));
            float ty = y0 - 6f;
            var aboveRect = new Rect2(tx - 2f, ty - 12f, tagW + 4f, 14f);
            if (IntersectsStaticHudPanel(aboveRect) || aboveRect.Position.Y < 4f)
            {
                ty = y1 + 14f;
            }
            var finalRect = new Rect2(tx - 2f, ty - 12f, tagW + 4f, 14f);
            if (!IntersectsStaticHudPanel(finalRect))
            {
                _hbCanvas.DrawText(tagSpan, tx + 1f, ty + 1f, fontSize, ShadowCol, wght: fontWght);
                _hbCanvas.DrawText(tagSpan, tx, ty, fontSize, strokeCol, wght: fontWght);
            }

            if (isHovered)
            {
                float dx = d.X - localPlayer.X;
                float dz = d.Z - localPlayer.Z;
                if (dx * dx + dz * dz <= pickupDistSq)
                {
                    SpanWriter cueSw = new(_dropLabelScratch);
                    Color cueCol = Colors.White;
                    if (d.RepairKind == FieldRepairKind.InstantCoreKit)
                    {
                        if (localPlayer.StoredNanokits < MatchState.MaxStoredNanokits)
                        {
                            cueSw.Append("DRIVE OVER: STORE NANOKIT");
                            cueCol = RepairNanokitCol;
                        }
                        else if (MatchState.CanConsumeFieldRepair(localPlayer.Grid))
                        {
                            cueSw.Append("DRIVE OVER: ACTIVATE NANOKIT");
                            cueCol = RepairNanokitCol;
                        }
                        else
                        {
                            cueSw.Append("NANOKITS FULL (3/3)");
                            cueCol = TextMuted;
                        }
                    }
                    else if (d.RepairKind == FieldRepairKind.SlowPatch)
                    {
                        if (localPlayer.StoredRepairPatches < MatchState.MaxStoredRepairPatches)
                        {
                            cueSw.Append("DRIVE OVER: STORE PATCH");
                            cueCol = RepairPatchCol;
                        }
                        else if (MatchState.CanConsumeFieldRepair(localPlayer.Grid) && localPlayer.ActiveHoTRemainingSec <= 0f)
                        {
                            cueSw.Append("DRIVE OVER: APPLY PATCH");
                            cueCol = RepairPatchCol;
                        }
                        else
                        {
                            cueSw.Append("PATCHES FULL (6/6)");
                            cueCol = TextMuted;
                        }
                    }
                    else if (d.Chassis is not null)
                    {
                        cueSw.Append("[HOLD ");
                        cueSw.Append(_cachedInteractLabel);
                        cueSw.Append("] SWAP CHASSIS");
                    }
                    else
                    {
                        cueSw.Append("[");
                        cueSw.Append(_cachedInteractLabel);
                        cueSw.Append("] ");
                        if (d.Module is { } mod && localPlayer.Grid.FindFirstEmptyCompatibleHardpoint(mod) is { } hp)
                        {
                            cueSw.Append("BOLT -> ");
                            cueSw.Append(hp.Id);
                        }
                        else
                        {
                            cueSw.Append("LOOT SALVAGE");
                        }
                    }
                    ReadOnlySpan<char> cueSpan = cueSw.Span;
                    float cueW = _hbCanvas.MeasureTextWidth(cueSpan, 10.5f, wght: 700f);
                    float cx = Math.Clamp(sp.X - cueW * 0.5f, 6f, MathF.Max(6f, viewSize.X - cueW - 6f));
                    float cy = ty <= y0 ? (y1 + 15f) : (ty + 15f);
                    var cueRect = new Rect2(cx - 2f, cy - 12f, cueW + 4f, 14f);
                    if (!IntersectsStaticHudPanel(cueRect) && cueRect.End.Y <= viewSize.Y - 4f)
                    {
                        _hbCanvas.DrawText(cueSpan, cx + 1f, cy + 1f, 10.5f, ShadowCol, wght: 700f);
                        _hbCanvas.DrawText(cueSpan, cx, cy, 10.5f, cueCol, wght: 700f);
                    }
                }
            }
        }
        LastDropBracketCount = drawnCount;
    }

    private void EmitDropAndPodHoverTooltip(
        IClientArenaSession session,
        MatchState state,
        ContenderState localPlayer,
        System.Numerics.Vector3 localPos,
        Vector2 viewSize,
        Vector2 screenCenter)
    {
        LastOrbitalHoverTooltipVisible = false;
        if (_projectWorld is null || !localPlayer.Alive)
        {
            return;
        }

        bool inDropPod = localPlayer.IsInDropPod;
        Viewport? vp = GetViewport();
        Vector2 hoverPos = (vp is not null && Input.MouseMode == Input.MouseModeEnum.Visible)
            ? vp.GetMousePosition()
            : screenCenter;

        const float hoverRadiusSq = OrbitalDropHoverRadiusPx * OrbitalDropHoverRadiusPx;
        System.Numerics.Vector3 rayOrigin = _getCameraWorldPos is not null
            ? _getCameraWorldPos()
            : localPos + new System.Numerics.Vector3(0f, 2.0f, 0f);

        float bestHoverSq = hoverRadiusSq;
        bool foundPod = false;
        OrbitalPod? bestPod = null;
        GroundDrop? bestDrop = null;
        Vector2 bestSp = default;
        float bestDistM = 0f;

        // 1. Active falling gear pods (both while descending in our pod and in-world for Wave 1+ drops)
        var pods = session.ActivePods;
        for (int i = 0; i < pods.Count; i++)
        {
            var pod = pods[i];
            if (pod.PodKind == OrbitalPodKind.Contender || pod.Phase == OrbitalPodPhase.Popped)
            {
                continue;
            }
            if (pod.Chassis is null && pod.Module is null && pod.RepairKind == FieldRepairKind.None)
            {
                continue;
            }

            System.Numerics.Vector3 podPos = session.TryGetInterpolatedPodPose(pod.PodId, _syncAlpha, out var ipos, out _, out _)
                ? ipos
                : new System.Numerics.Vector3(pod.X, pod.Y, pod.Z);
            var anchor = new System.Numerics.Vector3(podPos.X, podPos.Y + 1.4f, podPos.Z);
            var (valid, inFront, sp, _) = _projectWorld(anchor);
            if (!valid || !inFront ||
                sp.X < 8f || sp.X > viewSize.X - 8f ||
                sp.Y < 8f || sp.Y > viewSize.Y - 8f)
            {
                continue;
            }

            float hSq = (sp - hoverPos).LengthSquared();
            if (hSq > bestHoverSq)
            {
                continue;
            }

            if (IntersectsStaticHudPanel(new Rect2(sp.X - 4f, sp.Y - 4f, 8f, 8f)))
            {
                continue;
            }

            if (IsDropOccludedByStaticWorld(session, state.Terrain, rayOrigin, anchor))
            {
                continue;
            }

            bestHoverSq = hSq;
            foundPod = true;
            bestPod = pod;
            bestDrop = null;
            bestSp = sp;
            bestDistM = (anchor - localPos).Length();
        }

        // 2. Landed ground drops while the local player is descending in an orbital drop pod
        if (inDropPod)
        {
            var drops = state.GroundDrops;
            for (int i = 0; i < drops.Count; i++)
            {
                var d = drops[i];
                if (d.PickedUp || !d.HasPayload)
                {
                    continue;
                }

                float groundY = state.Terrain.SampleHeight(d.X, d.Z);
                float anchorY = d.Chassis is { } ch
                    ? groundY + ch.HalfHeight * 0.72f
                    : groundY + 0.85f;
                var anchor = new System.Numerics.Vector3(d.X, anchorY, d.Z);
                var (valid, inFront, sp, _) = _projectWorld(anchor);
                if (!valid || !inFront ||
                    sp.X < 8f || sp.X > viewSize.X - 8f ||
                    sp.Y < 8f || sp.Y > viewSize.Y - 8f)
                {
                    continue;
                }

                float hSq = (sp - hoverPos).LengthSquared();
                if (hSq > bestHoverSq)
                {
                    continue;
                }

                if (IntersectsStaticHudPanel(new Rect2(sp.X - 4f, sp.Y - 4f, 8f, 8f)))
                {
                    continue;
                }

                if (IsDropOccludedByStaticWorld(session, state.Terrain, rayOrigin, anchor))
                {
                    continue;
                }

                bestHoverSq = hSq;
                foundPod = false;
                bestPod = null;
                bestDrop = d;
                bestSp = sp;
                bestDistM = (anchor - localPos).Length();
            }
        }

        if (bestPod is null && bestDrop is null)
        {
            return;
        }

        ChassisSpec? itemChassis = foundPod ? bestPod!.Chassis : bestDrop!.Chassis;
        ModuleSpec? itemModule = foundPod ? bestPod!.Module : bestDrop!.Module;
        FieldRepairKind itemRepair = foundPod ? bestPod!.RepairKind : bestDrop!.RepairKind;
        bool isContested = foundPod ? bestPod!.IsContested : bestDrop!.IsContested;

        Color categoryCol;
        SpanWriter sw1 = new(_podTooltipLine1Scratch);
        if (itemChassis is { } chSpec)
        {
            categoryCol = GoldCol;
            sw1.AppendUpper(chSpec.Name);
            sw1.Append(" [CHASSIS]");
        }
        else if (itemRepair == FieldRepairKind.InstantCoreKit)
        {
            categoryCol = RepairNanokitCol;
            sw1.Append("APEX NANOKIT [LONG HEAL]");
        }
        else if (itemRepair == FieldRepairKind.SlowPatch)
        {
            categoryCol = RepairPatchCol;
            sw1.Append("FIELD REPAIR PATCH [QUICK HEAL]");
        }
        else if (itemModule is { } modSpec)
        {
            sw1.AppendUpper(modSpec.Name);
            switch (modSpec.Kind)
            {
                case HardpointKind.Weapon:
                    categoryCol = CyanCol;
                    sw1.Append(" [WEAPON]");
                    break;
                case HardpointKind.Engine:
                    categoryCol = DropModuleSteelCol;
                    sw1.Append(" [ENGINE]");
                    break;
                case HardpointKind.Radiator:
                    categoryCol = DropModuleSteelCol;
                    sw1.Append(" [RADIATOR]");
                    break;
                case HardpointKind.Armor:
                    categoryCol = DropModuleSteelCol;
                    sw1.Append(" [ARMOR]");
                    break;
                default:
                    categoryCol = DropModuleSteelCol;
                    sw1.Append(" [UTILITY]");
                    break;
            }
        }
        else
        {
            return;
        }

        SpanWriter sw2 = new(_podTooltipLine2Scratch);
        sw2.Append(foundPod ? "IN AIR · " : "GROUND · ");
        sw2.AppendInt(Mathf.RoundToInt(bestDistM));
        sw2.Append("m");

        ReadOnlySpan<char> line1 = sw1.Span;
        ReadOnlySpan<char> line2 = sw2.Span;
        const float font1 = 11.5f;
        const float font2 = 10.0f;
        float w1 = _hbCanvas.MeasureTextWidth(line1, font1, wght: 700f);
        float w2 = _hbCanvas.MeasureTextWidth(line2, font2, wght: 550f);

        const float padX = 9f;
        const float accentW = 3f;
        const float pillH = 34f;
        float pillW = MathF.Max(w1, w2) + padX * 2f + accentW + 2f;

        float pillX = bestSp.X + 14f;
        if (pillX + pillW > viewSize.X - 10f)
        {
            pillX = bestSp.X - 14f - pillW;
        }
        pillX = Math.Clamp(pillX, 10f, MathF.Max(10f, viewSize.X - pillW - 10f));
        float pillY = Math.Clamp(bestSp.Y - pillH * 0.5f, 10f, MathF.Max(10f, viewSize.Y - pillH - 10f));

        // Flip horizontally if the pill would collide with a corner HUD panel (e.g., Top-Right radar)
        var pillRect = new Rect2(pillX, pillY, pillW, pillH);
        if (IntersectsStaticHudPanel(pillRect))
        {
            float altX = bestSp.X > viewSize.X * 0.5f
                ? Math.Clamp(bestSp.X - 14f - pillW, 10f, MathF.Max(10f, viewSize.X - pillW - 10f))
                : Math.Clamp(bestSp.X + 14f, 10f, MathF.Max(10f, viewSize.X - pillW - 10f));
            var altRect = new Rect2(altX, pillY, pillW, pillH);
            if (!IntersectsStaticHudPanel(altRect))
            {
                pillX = altX;
                pillRect = altRect;
            }
        }

        // Subtle focus reticle ring on the hovered pod / drop
        Color ringCol = new(categoryCol.R, categoryCol.G, categoryCol.B, 0.94f);
        _hbCanvas.DrawCircleRing(bestSp.X, bestSp.Y, 9.5f, 2.6f, ShadowCol);
        _hbCanvas.DrawCircleRing(bestSp.X, bestSp.Y, 9.5f, 1.7f, ringCol);
        _hbCanvas.DrawDiamond(bestSp.X, bestSp.Y, 2.8f, ringCol);

        // High-contrast tooltip pill
        Color pillBg = new(0.055f, 0.065f, 0.055f, 0.94f);
        Color pillBorder = isContested
            ? new Color(GoldCol.R, GoldCol.G, GoldCol.B, 0.92f)
            : new Color(categoryCol.R, categoryCol.G, categoryCol.B, 0.80f);
        _hbCanvas.DrawRectFilled(pillRect.Position.X, pillRect.Position.Y, pillW, pillH, pillBg);
        _hbCanvas.DrawRectFilled(pillRect.Position.X, pillRect.Position.Y, accentW, pillH, categoryCol);
        _hbCanvas.DrawRectOutline(pillRect.Position.X, pillRect.Position.Y, pillW, pillH, 1.25f, pillBorder);

        float textX = pillRect.Position.X + accentW + padX;
        float y1 = pillRect.Position.Y + 14.5f;
        float y2 = pillRect.Position.Y + 28.0f;
        _hbCanvas.DrawText(line1, textX + 1f, y1 + 1f, font1, ShadowCol, wght: 700f);
        _hbCanvas.DrawText(line1, textX, y1, font1, categoryCol, wght: 700f);
        _hbCanvas.DrawText(line2, textX + 1f, y2 + 1f, font2, ShadowCol, wght: 550f);
        _hbCanvas.DrawText(line2, textX, y2, font2, TextLight, wght: 550f);
        LastOrbitalHoverTooltipVisible = true;
    }

    private void ProcessHostileTarget(
        System.Numerics.Vector3 worldCenter,
        System.Numerics.Quaternion rot,
        float halfBoundW,
        float halfBoundH,
        float halfBoundL,
        float dist,
        float hpRatio,
        Color col,
        bool isLockedOnLocal,
        bool isPlayerLockedTarget,
        float lockProgress,
        bool hasLiveLos,
        Vector2 viewSize,
        int contenderId = -1)
    {
        var (cValid, cInFront, cSp, cCamLocal) = _projectWorld!(worldCenter);
        if (!cValid) return;

        bool inFrame = cInFront &&
            cSp.X >= BorderPad && cSp.X <= viewSize.X - BorderPad &&
            cSp.Y >= BorderPad && cSp.Y <= viewSize.Y - BorderPad;

        if (!inFrame)
        {
            if (isLockedOnLocal || isPlayerLockedTarget || dist <= OffscreenHostileMaxDistance)
            {
                _offscreenHostiles.Add(new OffscreenMarker(cCamLocal, dist, col, isLockedOnLocal || isPlayerLockedTarget));
            }
            return;
        }

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        bool allCornersInFront = true;

        for (int sx = -1; sx <= 1; sx += 2)
        {
            for (int sy = -1; sy <= 1; sy += 2)
            {
                for (int sz = -1; sz <= 1; sz += 2)
                {
                    var localCorner = new System.Numerics.Vector3(sx * halfBoundW, sy * halfBoundH, sz * halfBoundL);
                    var worldCorner = worldCenter + System.Numerics.Vector3.Transform(localCorner, rot);
                    var (valid, inFront, sp, _) = _projectWorld(worldCorner);
                    if (!valid || !inFront)
                    {
                        allCornersInFront = false;
                        break;
                    }
                    if (sp.X < minX) minX = sp.X;
                    if (sp.X > maxX) maxX = sp.X;
                    if (sp.Y < minY) minY = sp.Y;
                    if (sp.Y > maxY) maxY = sp.Y;
                }
                if (!allCornersInFront) break;
            }
            if (!allCornersInFront) break;
        }

        if (!allCornersInFront)
        {
            var (topValid, topFront, topSp, _) = _projectWorld(worldCenter + new System.Numerics.Vector3(0f, halfBoundH, 0f));
            var (botValid, botFront, botSp, _) = _projectWorld(worldCenter - new System.Numerics.Vector3(0f, halfBoundH, 0f));
            float rawH = (topValid && topFront && botValid && botFront)
                ? MathF.Abs(botSp.Y - topSp.Y) + 8f
                : 44f;
            float horizRadius = MathF.Max(halfBoundW, halfBoundL);
            float rawW = rawH * (horizRadius / MathF.Max(0.4f, halfBoundH));
            minX = cSp.X - rawW * 0.5f;
            maxX = cSp.X + rawW * 0.5f;
            minY = cSp.Y - rawH * 0.5f;
            maxY = cSp.Y + rawH * 0.5f;
        }
        else
        {
            minX -= 3f;
            maxX += 3f;
            minY -= 3f;
            maxY += 3f;
        }

        float boxW = Math.Clamp(maxX - minX, 22f, 220f);
        float boxH = Math.Clamp(maxY - minY, 22f, 220f);
        Vector2 boxCenter = new((minX + maxX) * 0.5f, (minY + maxY) * 0.5f);
        var rect = new Rect2(boxCenter.X - boxW * 0.5f, boxCenter.Y - boxH * 0.5f, boxW, boxH);

        EmitTargetBox(rect, col, dist, hpRatio, isLockedOnLocal, isPlayerLockedTarget, lockProgress, hasLiveLos, viewSize, contenderId);
    }

    private void EmitTargetBox(
        Rect2 rect,
        Color col,
        float dist,
        float hpRatio,
        bool isLockedOnLocal,
        bool isPlayerLockedTarget,
        float lockProgress,
        bool hasLiveLos,
        Vector2 viewSize,
        int contenderId = -1)
    {
        float x0 = rect.Position.X;
        float y0 = rect.Position.Y;
        float x1 = x0 + rect.Size.X;
        float y1 = y0 + rect.Size.Y;
        float arm = Math.Clamp(MathF.Min(rect.Size.X, rect.Size.Y) * 0.22f, 5f, 26f);

        Color shadowCol = new(0.04f, 0.05f, 0.04f, 0.78f);
        Color strokeCol = new(col.R, col.G, col.B, 0.95f);

        // Dark shadow pass then crisp target brackets across all 4 quadrants
        _hbCanvas.DrawTargetBracketCorner(x0 - 0.8f, y0 - 0.8f, arm + 1.5f, 3.6f, 0, shadowCol);
        _hbCanvas.DrawTargetBracketCorner(x1 + 0.8f, y0 - 0.8f, arm + 1.5f, 3.6f, 1, shadowCol);
        _hbCanvas.DrawTargetBracketCorner(x1 + 0.8f, y1 + 0.8f, arm + 1.5f, 3.6f, 2, shadowCol);
        _hbCanvas.DrawTargetBracketCorner(x0 - 0.8f, y1 + 0.8f, arm + 1.5f, 3.6f, 3, shadowCol);

        _hbCanvas.DrawTargetBracketCorner(x0, y0, arm, 2.0f, 0, strokeCol);
        _hbCanvas.DrawTargetBracketCorner(x1, y0, arm, 2.0f, 1, strokeCol);
        _hbCanvas.DrawTargetBracketCorner(x1, y1, arm, 2.0f, 2, strokeCol);
        _hbCanvas.DrawTargetBracketCorner(x0, y1, arm, 2.0f, 3, strokeCol);

        if (isPlayerLockedTarget)
        {
            Color lockAccent = !hasLiveLos
                ? new Color(OrangeCol.R, OrangeCol.G, OrangeCol.B, 0.65f)
                : (lockProgress >= TargetLockState.HardLockThreshold ? RedCol : GoldCol);
            float outerPad = 4.5f;
            float outerArm = MathF.Min(arm + 4f, 30f);
            _hbCanvas.DrawTargetBracketCorner(x0 - outerPad, y0 - outerPad, outerArm, 2.2f, 0, lockAccent);
            _hbCanvas.DrawTargetBracketCorner(x1 + outerPad, y0 - outerPad, outerArm, 2.2f, 1, lockAccent);
            _hbCanvas.DrawTargetBracketCorner(x1 + outerPad, y1 + outerPad, outerArm, 2.2f, 2, lockAccent);
            _hbCanvas.DrawTargetBracketCorner(x0 - outerPad, y1 + outerPad, outerArm, 2.2f, 3, lockAccent);

            float cx = (x0 + x1) * 0.5f;
            float cy = (y0 + y1) * 0.5f;
            float ringR = Math.Clamp(MathF.Min(rect.Size.X, rect.Size.Y) * 0.34f, 12f, 34f);
            _hbCanvas.DrawCircleRing(cx, cy, ringR, 1.4f, new Color(BorderCol.R, BorderCol.G, BorderCol.B, 0.38f));
            if (lockProgress >= TargetLockState.HardLockThreshold)
            {
                _hbCanvas.DrawCircleRing(cx, cy, ringR, 2.4f, lockAccent);
            }
            else if (lockProgress > 0.02f)
            {
                float startRad = -MathF.PI * 0.5f;
                float endRad = startRad + MathF.PI * 2f * Math.Clamp(lockProgress, 0.02f, 0.995f);
                _hbCanvas.DrawArcStrokeDynamic(cx, cy, ringR, 2.4f, startRad, endRad, lockAccent);
            }
        }

        // Format distance + LOCK tag
        SpanWriter sw = new(_scratch);
        sw.AppendFloat(dist, "F0");
        sw.Append("m");
        if (isLockedOnLocal)
        {
            sw.Append(" LOCK");
        }
        ReadOnlySpan<char> label = sw.Span;
        float textW = _hbCanvas.MeasureTextWidth(label, 10.5f, wght: 600f);

        float barW = Math.Clamp(rect.Size.X, 22f, 64f);
        float centerX = (x0 + x1) * 0.5f;
        float barX = Math.Clamp(centerX - barW * 0.5f, 6f, MathF.Max(6f, viewSize.X - barW - 6f));
        float tx = Math.Clamp(centerX - textW * 0.5f, 6f, MathF.Max(6f, viewSize.X - textW - 6f));

        // Prefer above-box; flip below-box if obstructed by static HUD panels (e.g. TopLeft/TopRight) or top edge
        float aboveBarY = y0 - 7f;
        float aboveTextY = aboveBarY - 3f;
        Rect2 aboveBounds = MakeTagBounds(barX, aboveBarY, barW, tx, aboveTextY, textW, above: true);

        float belowBarY = y1 + 5f;
        float belowTextY = belowBarY + 14f;
        Rect2 belowBounds = MakeTagBounds(barX, belowBarY, barW, tx, belowTextY, textW, above: false);

        float chosenBarY;
        float chosenTextY;
        if (!IntersectsStaticHudPanel(aboveBounds) && aboveBounds.Position.Y >= 2f)
        {
            chosenBarY = aboveBarY;
            chosenTextY = aboveTextY;
        }
        else if (!IntersectsStaticHudPanel(belowBounds) && belowBounds.End.Y <= viewSize.Y - 2f)
        {
            chosenBarY = belowBarY;
            chosenTextY = belowTextY;
        }
        else
        {
            // Both top and bottom overlap static HUD panels: nudge horizontally out of top corner panels if possible, else omit unobstructed tag
            float nudgedTx = tx;
            float nudgedBarX = barX;
            if (aboveBounds.Intersects(_topLeftRect))
            {
                float shift = _topLeftRect.End.X + 8f - MathF.Min(tx, barX);
                if (shift > 0f && MathF.Max(tx + textW, barX + barW) + shift < _topRightRect.Position.X - 8f)
                {
                    nudgedTx += shift;
                    nudgedBarX += shift;
                }
            }
            else if (aboveBounds.Intersects(_topRightRect))
            {
                float shift = MathF.Max(tx + textW, barX + barW) - (_topRightRect.Position.X - 8f);
                if (shift > 0f && MathF.Min(tx, barX) - shift > _topLeftRect.End.X + 8f)
                {
                    nudgedTx -= shift;
                    nudgedBarX -= shift;
                }
            }

            Rect2 nudgedBounds = MakeTagBounds(nudgedBarX, aboveBarY, barW, nudgedTx, aboveTextY, textW, above: true);
            if (!IntersectsStaticHudPanel(nudgedBounds) && nudgedBounds.Position.Y >= 2f)
            {
                barX = nudgedBarX;
                tx = nudgedTx;
                chosenBarY = aboveBarY;
                chosenTextY = aboveTextY;
            }
            else
            {
                return;
            }
        }

        _hbCanvas.DrawRectFilled(barX - 1f, chosenBarY - 1f, barW + 2f, 4f, shadowCol);
        _hbCanvas.DrawRectFilled(barX, chosenBarY, barW * Math.Clamp(hpRatio, 0f, 1f), 2f, strokeCol);

        _hbCanvas.DrawText(label, tx + 1f, chosenTextY + 1f, 10.5f, ShadowCol, wght: 600f);
        _hbCanvas.DrawText(label, tx, chosenTextY, 10.5f, strokeCol, wght: 600f);

        if (isPlayerLockedTarget &&
            (uint)contenderId < (uint)_cachedTargetBadges.Length &&
            !string.IsNullOrEmpty(_cachedTargetBadges[contenderId]))
        {
            ReadOnlySpan<char> badge = _cachedTargetBadges[contenderId];
            float bw = _hbCanvas.MeasureTextWidth(badge, 10f, wght: 650f);
            float bx = Math.Clamp(centerX - bw * 0.5f, 6f, MathF.Max(6f, viewSize.X - bw - 6f));
            float by = chosenTextY > y1 ? chosenTextY + 13f : chosenTextY - 13f;
            var badgeRect = new Rect2(bx - 1f, by - 10f, bw + 2f, 12f);
            if (!IntersectsStaticHudPanel(badgeRect) &&
                badgeRect.Position.Y >= 2f &&
                badgeRect.End.Y <= viewSize.Y - 2f)
            {
                _hbCanvas.DrawText(badge, bx + 1f, by + 1f, 10f, ShadowCol, wght: 650f);
                _hbCanvas.DrawText(badge, bx, by, 10f, GoldCol, wght: 650f);
            }
        }
    }

    private static Rect2 MakeTagBounds(float barX, float barY, float barW, float tx, float ty, float textW, bool above)
    {
        float left = MathF.Min(barX - 1f, tx - 1f);
        float right = MathF.Max(barX + barW + 1f, tx + textW + 1f);
        if (above)
        {
            float top = ty - 11f;
            float bottom = barY + 3f;
            return new Rect2(left, top, right - left, bottom - top);
        }
        else
        {
            float top = barY - 1f;
            float bottom = ty + 3f;
            return new Rect2(left, top, right - left, bottom - top);
        }
    }

    private void EmitBallisticLeadPips(
        ContenderState localPlayer,
        System.Numerics.Vector3 shooterPos,
        System.Numerics.Vector3 targetAimPos,
        System.Numerics.Vector3 targetVel,
        Vector2 viewSize)
    {
        if (_projectWorld is null)
        {
            return;
        }

        var (tgtValid, tgtInFront, tgtSp, _) = _projectWorld(targetAimPos);
        if (!tgtValid)
        {
            return;
        }

        var grid = localPlayer.Grid;
        int pipCount = 0;

        for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
        {
            byte gBit = (byte)(1 << g);
            for (int m = 0; m < grid.Mounted.Count; m++)
            {
                var mod = grid.Mounted[m];
                if (mod.Spec.Kind != HardpointKind.Weapon ||
                    (mod.FireGroupMask & gBit) == 0 ||
                    mod.CurrentPerformance <= 0.05f ||
                    !grid.IsHardpointOperational(mod.HardpointId))
                {
                    continue;
                }

                OrdnanceNodeDef root = OrdnanceCatalogMapper.ResolveRoot(mod.Spec);
                if (root.Motion is not (OrdnanceMotion.Ballistic or OrdnanceMotion.RocketBoosted))
                {
                    continue;
                }

                if (!BallisticsMath.TryComputeIntercept(
                    root.Motion,
                    shooterPos,
                    System.Numerics.Vector3.Zero,
                    root.InitialSpeed,
                    mod.Spec.WeaponRange,
                    targetAimPos,
                    targetVel,
                    out var interceptPos,
                    out _))
                {
                    continue;
                }

                var (pValid, pInFront, pSp, _) = _projectWorld(interceptPos);
                if (!pValid || !pInFront ||
                    pSp.X < 10f || pSp.X > viewSize.X - 10f ||
                    pSp.Y < 10f || pSp.Y > viewSize.Y - 10f)
                {
                    continue;
                }

                var pipRect = new Rect2(pSp.X - 9f, pSp.Y - 9f, 18f, 18f);
                if (IntersectsStaticHudPanel(pipRect))
                {
                    continue;
                }

                int matchedIdx = -1;
                for (int p = 0; p < pipCount; p++)
                {
                    if ((_leadPipScreenScratch[p] - pSp).LengthSquared() <= 100f)
                    {
                        matchedIdx = p;
                        break;
                    }
                }

                if (matchedIdx >= 0)
                {
                    _leadPipGroupMaskScratch[matchedIdx] |= gBit;
                }
                else if (pipCount < _leadPipScreenScratch.Length)
                {
                    _leadPipScreenScratch[pipCount] = pSp;
                    _leadPipGroupMaskScratch[pipCount] = gBit;
                    pipCount++;
                }
            }
        }

        LastLeadPipCount = pipCount;
        Color tetherCol = new(GoldCol.R, GoldCol.G, GoldCol.B, 0.55f);
        for (int p = 0; p < pipCount; p++)
        {
            Vector2 sp = _leadPipScreenScratch[p];
            if (tgtInFront)
            {
                _hbCanvas.DrawLineSegment(tgtSp.X, tgtSp.Y, sp.X, sp.Y, 1.1f, tetherCol);
            }
            _hbCanvas.DrawCircleRing(sp.X, sp.Y, 7.5f, 1.6f, GoldCol);

            byte mask = _leadPipGroupMaskScratch[p];
            SpanWriter sw = new(_scratch);
            for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
            {
                if ((mask & (1 << g)) == 0) continue;
                if (!sw.Span.IsEmpty) sw.Append("/");
                sw.AppendInt(g + 1);
            }
            _hbCanvas.DrawText(sw.Span, sp.X + 10f, sp.Y + 4f, 10f, GoldCol, wght: 700f);
        }
    }

    private bool IntersectsStaticHudPanel(Rect2 rect)
    {
        return rect.Intersects(_topLeftRect)
            || rect.Intersects(_topRightRect)
            || (_targetPanelVisible && rect.Intersects(_targetPanelRect))
            || rect.Intersects(_bottomLeftRect)
            || (_chyronVisible && rect.Intersects(_chyronRect))
            || rect.Intersects(_weaponGroupsRect);
    }

    private void EmitOffscreenArrow(
        OffscreenMarker m,
        Vector2 viewSize,
        Vector2 center,
        float halfW,
        float halfH,
        Span<Rect2> placedBadges,
        ref int placedBadgeCount)
    {
        Vector2 dir = ComputeOffscreenDirection(m.CamLocal);
        Vector2 edge = ComputeSafeEdgePos(center, halfW, halfH, dir);
        float angle = MathF.Atan2(dir.Y, dir.X);

        SpanWriter sw = new(_scratch);
        sw.AppendFloat(m.Distance, "F0");
        sw.Append("m");
        if (m.IsLockedOnLocal)
        {
            sw.Append(" !");
        }
        ReadOnlySpan<char> label = sw.Span;
        float labelW = _hbCanvas.MeasureTextWidth(label, 10.5f, wght: 600f);
        Vector2 textPos = ComputeInwardLabelPos(edge, dir, viewSize, label);
        ResolveOffscreenBadgeOverlap(ref edge, ref textPos, labelW, dir, viewSize, placedBadges, ref placedBadgeCount);

        _hbCanvas.DrawDirectionalArrow(edge.X, edge.Y, 18f, angle, new Color(0.04f, 0.05f, 0.04f, 0.74f));
        Color arrowCol = new(m.Color.R, m.Color.G, m.Color.B, 0.94f);
        _hbCanvas.DrawDirectionalArrow(edge.X, edge.Y, 14.5f, angle, arrowCol);
        _hbCanvas.DrawText(label, textPos.X + 1f, textPos.Y + 1f, 10.5f, ShadowCol, wght: 600f);
        _hbCanvas.DrawText(label, textPos.X, textPos.Y, 10.5f, arrowCol, wght: 600f);
    }

    private void ResolveOffscreenBadgeOverlap(
        ref Vector2 edge,
        ref Vector2 textPos,
        float labelW,
        Vector2 dir,
        Vector2 viewSize,
        Span<Rect2> placed,
        ref int placedCount)
    {
        Vector2 origEdge = edge;
        Vector2 origText = textPos;
        Rect2 bestBounds = MakeOffscreenBadgeBounds(edge, textPos, labelW);

        if (HasOffscreenBadgeConflict(bestBounds, placed, placedCount))
        {
            Vector2 tangent = new(-dir.Y, dir.X);
            if (tangent.LengthSquared() < 1e-4f) tangent = Vector2.Right;
            else tangent = tangent.Normalized();
            Vector2 inward = dir.LengthSquared() < 1e-4f ? Vector2.Up : -dir.Normalized();

            float hStep = MathF.Max(labelW + 16f, 84f);
            float vStep = 24f;
            const int tangCount = 7;

            bool resolved = false;
            for (int r = 0; r <= 3 && !resolved; r++)
            {
                for (int s = 0; s < tangCount; s++)
                {
                    if (r == 0 && s == 0) continue;
                    Vector2 offset = tangent * (GetOffscreenTangentMult(s) * hStep) + inward * (r * vStep);
                    Vector2 candEdge = origEdge + offset;
                    Vector2 candText = origText + offset;
                    if (candEdge.X < 18f || candEdge.X > viewSize.X - 18f ||
                        candEdge.Y < 18f || candEdge.Y > viewSize.Y - 18f ||
                        candText.X < 8f || candText.X + labelW > viewSize.X - 8f ||
                        candText.Y < 16f || candText.Y > viewSize.Y - 8f)
                    {
                        continue;
                    }
                    Rect2 candBounds = MakeOffscreenBadgeBounds(candEdge, candText, labelW);
                    if (!HasOffscreenBadgeConflict(candBounds, placed, placedCount))
                    {
                        edge = candEdge;
                        textPos = candText;
                        bestBounds = candBounds;
                        resolved = true;
                        break;
                    }
                }
            }
        }

        if (placedCount < placed.Length)
        {
            placed[placedCount++] = bestBounds;
        }
    }

    private static float GetOffscreenTangentMult(int idx) => idx switch
    {
        1 => -1f,
        2 => 1f,
        3 => -2f,
        4 => 2f,
        5 => -0.5f,
        6 => 0.5f,
        _ => 0f
    };

    private bool HasOffscreenBadgeConflict(Rect2 bounds, Span<Rect2> placed, int placedCount)
    {
        if (IntersectsStaticHudPanel(bounds) || (_chyronVisible && bounds.Intersects(_chyronRect.Grow(8f))))
        {
            return true;
        }
        for (int i = 0; i < placedCount; i++)
        {
            if (bounds.Intersects(placed[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static Rect2 MakeOffscreenBadgeBounds(Vector2 edge, Vector2 textPos, float labelW)
    {
        Rect2 arrowBox = new(edge.X - 16f, edge.Y - 16f, 32f, 32f);
        Rect2 labelBox = new(textPos.X - 4f, textPos.Y - 13f, labelW + 8f, 18f);
        return arrowBox.Merge(labelBox);
    }

    private static Vector2 ComputeOffscreenDirection(System.Numerics.Vector3 camLocal)
    {
        if (!float.IsFinite(camLocal.X) || !float.IsFinite(camLocal.Y) || !float.IsFinite(camLocal.Z))
        {
            return Vector2.Down;
        }

        Vector2 dir;
        if (camLocal.Z >= 0f)
        {
            dir = new Vector2(camLocal.X, -camLocal.Y);
        }
        else
        {
            float horiz = MathF.Sqrt(camLocal.X * camLocal.X + camLocal.Z * camLocal.Z);
            float t = Math.Clamp(-camLocal.Z / MathF.Max(1e-4f, horiz * 0.35f), 0f, 1f);
            Vector2 sideDir = new(camLocal.X, -camLocal.Y);
            Vector2 behindArcDir = new(camLocal.X, MathF.Max(-camLocal.Z, 0.35f * horiz));
            dir = sideDir.Lerp(behindArcDir, t);
            if (MathF.Abs(camLocal.X) < 0.35f * horiz)
            {
                float minDown = 0.25f * dir.Length();
                if (dir.Y < minDown)
                {
                    dir.Y = MathF.Max(minDown, 0.25f);
                }
            }
        }

        float lenSq = dir.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-6f)
        {
            return camLocal.Z < 0f ? Vector2.Down : Vector2.Up;
        }
        return dir / MathF.Sqrt(lenSq);
    }

    private Vector2 ComputeSafeEdgePos(Vector2 center, float halfW, float halfH, Vector2 dir)
    {
        float tx = MathF.Abs(dir.X) > 1e-4f ? halfW / MathF.Abs(dir.X) : float.PositiveInfinity;
        float ty = MathF.Abs(dir.Y) > 1e-4f ? halfH / MathF.Abs(dir.Y) : float.PositiveInfinity;
        float tBest = MathF.Min(tx, ty);

        Span<Rect2> avoid = stackalloc Rect2[6]
        {
            _topLeftRect,
            _topRightRect,
            _bottomLeftRect,
            _chyronRect.Grow(8f),
            _weaponGroupsRect,
            _targetPanelRect
        };
        for (int i = 0; i < avoid.Length; i++)
        {
            if ((i == 3 && !_chyronVisible) || (i == 5 && !_targetPanelVisible)) continue;
            Rect2 r = avoid[i].Grow(PanelAvoidPad);
            if (r.HasPoint(center)) continue;
            if (TryRayEnterRect(center, dir, r, out float tEnter) && tEnter > 24f && tEnter < tBest)
            {
                tBest = tEnter;
            }
        }

        tBest = MathF.Max(24f, tBest);
        return center + dir * tBest;
    }

    private static bool TryRayEnterRect(Vector2 origin, Vector2 dir, Rect2 r, out float tEnter)
    {
        float tMin = 0f;
        float tMax = float.PositiveInfinity;

        if (MathF.Abs(dir.X) < 1e-5f)
        {
            if (origin.X < r.Position.X || origin.X > r.End.X)
            {
                tEnter = 0f;
                return false;
            }
        }
        else
        {
            float invX = 1f / dir.X;
            float t1 = (r.Position.X - origin.X) * invX;
            float t2 = (r.End.X - origin.X) * invX;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = MathF.Max(tMin, t1);
            tMax = MathF.Min(tMax, t2);
            if (tMin > tMax)
            {
                tEnter = 0f;
                return false;
            }
        }

        if (MathF.Abs(dir.Y) < 1e-5f)
        {
            if (origin.Y < r.Position.Y || origin.Y > r.End.Y)
            {
                tEnter = 0f;
                return false;
            }
        }
        else
        {
            float invY = 1f / dir.Y;
            float t1 = (r.Position.Y - origin.Y) * invY;
            float t2 = (r.End.Y - origin.Y) * invY;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = MathF.Max(tMin, t1);
            tMax = MathF.Min(tMax, t2);
            if (tMin > tMax)
            {
                tEnter = 0f;
                return false;
            }
        }

        tEnter = tMin;
        return true;
    }

    private Vector2 ComputeInwardLabelPos(Vector2 edge, Vector2 dir, Vector2 viewSize, ReadOnlySpan<char> label)
    {
        float w = _hbCanvas.MeasureTextWidth(label, 10.5f, wght: 600f);
        const float h = 11f;
        Vector2 inward = edge - dir * 14f;
        float textX;
        float textY;

        if (MathF.Abs(dir.X) >= MathF.Abs(dir.Y))
        {
            textX = dir.X > 0f ? (inward.X - w - 4f) : (inward.X + 6f);
            textY = inward.Y + h * 0.3f;
        }
        else
        {
            textX = inward.X - w * 0.5f;
            textY = dir.Y > 0f ? (inward.Y - 4f) : (inward.Y + h + 4f);
        }

        return new Vector2(
            Math.Clamp(textX, 10f, MathF.Max(10f, viewSize.X - w - 10f)),
            Math.Clamp(textY, 16f, MathF.Max(16f, viewSize.Y - 10f)));
    }

    // -------------------------------------------------------------------------
    // Cached Text Helpers (Rebuild ONLY on state delta -> 0 B/frame steady state)
    // -------------------------------------------------------------------------
    private void UpdatePromptCache(MatchState state, ContenderState player, OrbitalPod? localPod, bool awaitingLoadBarrier)
    {
        if (player.IsInDropPod)
        {
            if (_lastPromptPod && _lastPromptAwaitingBarrier == awaitingLoadBarrier)
            {
                return;
            }
            _lastPromptPod = true;
            _lastPromptAwaitingBarrier = awaitingLoadBarrier;
            _lastPromptKey = int.MinValue;
            _cachedPromptText = awaitingLoadBarrier
                ? "WAITING FOR PLAYERS TO LOAD..."
                : $"[{_cachedMoveLabel}] STEER POD";
            WrapTextInto(_cachedPromptText, 336f, 12f, 550f, _promptLines);
            return;
        }

        _lastPromptPod = false;
        _lastPromptAwaitingBarrier = false;
        GroundDrop? nearest = null;
        if (HoveredInteractableDropId > 0)
        {
            var hovered = state.FindDropById(HoveredInteractableDropId);
            if (hovered is not null && !hovered.PickedUp && hovered.HasPayload)
            {
                float dx = hovered.X - player.X;
                float dz = hovered.Z - player.Z;
                if (dx * dx + dz * dz <= MatchState.PickupRadius * MatchState.PickupRadius)
                {
                    nearest = hovered;
                }
            }
        }
        nearest ??= state.FindNearestInteractableDrop(player.Id, includeBlockedRepair: true);
        int repairFlags = nearest is null
            ? 0
            : (byte)nearest.RepairKind
              | (nearest.RepairKind != FieldRepairKind.None && MatchState.CanConsumeFieldRepair(player.Grid) ? 0x10 : 0)
              | (player.ActiveHoTRemainingSec > 0f ? 0x20 : 0)
              | (((int)player.ActiveHoTKind & 0x03) << 6)
              | (player.ActiveHoTPauseSec > 0.05f ? 0x100 : 0);
        int promptKey = nearest is null
            ? -1
            : HashCode.Combine(
                nearest.Id,
                nearest.Module?.Id ?? string.Empty,
                nearest.Chassis?.Id ?? string.Empty,
                repairFlags,
                player.StoredNanokits,
                player.StoredRepairPatches,
                nearest.Module is { } m ? (player.Grid.FindFirstEmptyCompatibleHardpoint(m)?.Id ?? string.Empty) : string.Empty);

        if (promptKey == _lastPromptKey)
        {
            return;
        }
        _lastPromptKey = promptKey;

        _cachedPromptText = BuildInteractionPrompt(player, nearest, _cachedInteractLabel);
        if (string.IsNullOrEmpty(_cachedPromptText))
        {
            _promptLines.Clear();
        }
        else
        {
            WrapTextInto(_cachedPromptText, 336f, 12f, 550f, _promptLines);
        }
    }

    private static string BuildInteractionPrompt(ContenderState player, GroundDrop? nearest, string interactKey)
    {
        if (nearest is null) return string.Empty;
        if (nearest.Module is { } mod)
        {
            var freeHp = player.Grid.FindFirstEmptyCompatibleHardpoint(mod);
            if (mod.Procedural is { } proc)
            {
                string action = freeHp is not null
                    ? $"[{interactKey}] Bolt [{proc.ManufacturerLabel}] {mod.Name} -> {freeHp.Id}"
                    : $"[{interactKey}] Loot [{proc.ManufacturerLabel}] {mod.Name}";
                return $"{action}\n{proc.SummaryLine1} | {proc.SummaryLine2}";
            }
            return freeHp is not null
                ? $"[{interactKey}] Bolt {(mod.IsImperial ? "IMPERIAL " : "")}{mod.Name} -> {freeHp.Id}"
                : $"[{interactKey}] Loot {(mod.IsImperial ? "IMPERIAL " : "")}{mod.Name}";
        }
        if (nearest.Chassis is { } ch)
        {
            return $"[Hold {interactKey}] Swap to {ch.Name} ({ch.Plane})";
        }
        if (nearest.RepairKind == FieldRepairKind.InstantCoreKit)
        {
            if (player.StoredNanokits < MatchState.MaxStoredNanokits)
            {
                return $"Drive over to store Apex Nanokit ({player.StoredNanokits}/{MatchState.MaxStoredNanokits})";
            }
            if (MatchState.CanConsumeFieldRepair(player.Grid))
            {
                return "Drive over to activate Apex Nanokit (full Core/Armor over 12s, -25C cooling)";
            }
            return $"NANOKITS FULL ({MatchState.MaxStoredNanokits}/{MatchState.MaxStoredNanokits}) - HULL AT 100%";
        }
        if (nearest.RepairKind == FieldRepairKind.SlowPatch)
        {
            if (player.StoredRepairPatches < MatchState.MaxStoredRepairPatches)
            {
                return $"Drive over to store Field Repair Patch ({player.StoredRepairPatches}/{MatchState.MaxStoredRepairPatches})";
            }
            if (MatchState.CanConsumeFieldRepair(player.Grid) && player.ActiveHoTRemainingSec <= 0f)
            {
                return "Drive over to apply Field Repair Patch (+30% Core / +40% Armor over 4s)";
            }
            return $"PATCHES FULL ({MatchState.MaxStoredRepairPatches}/{MatchState.MaxStoredRepairPatches}) - SAVE KIT";
        }
        return string.Empty;
    }

    private static string FormatMoveCluster(InputBindings b)
    {
        string f = b.FormatShortLabel(InputActionId.MoveForward);
        string l = b.FormatShortLabel(InputActionId.SteerLeft);
        string bk = b.FormatShortLabel(InputActionId.MoveBack);
        string r = b.FormatShortLabel(InputActionId.SteerRight);
        if (f == "W" && l == "A" && bk == "S" && r == "D")
        {
            return "WASD";
        }
        return $"{f}/{l}/{bk}/{r}";
    }

    private ReadOnlySpan<char> TruncateWithEllipsis(string text, float maxWidthPx, float fontSizePx, float wght, char[] scratch)
    {
        if (string.IsNullOrEmpty(text) || _hbCanvas is null || _hbCanvas.MeasureTextWidth(text, fontSizePx, wght: wght) <= maxWidthPx)
        {
            return text;
        }

        const string ellipsis = "...";
        int maxCopy = Math.Min(text.Length, scratch.Length - ellipsis.Length);
        int bestLen = 0;
        for (int len = 1; len <= maxCopy; len++)
        {
            scratch[len - 1] = text[len - 1];
            scratch[len] = '.';
            scratch[len + 1] = '.';
            scratch[len + 2] = '.';
            if (_hbCanvas.MeasureTextWidth(scratch.AsSpan(0, len + 3), fontSizePx, wght: wght) > maxWidthPx)
            {
                break;
            }
            bestLen = len;
        }
        for (int i = 0; i < bestLen; i++)
        {
            scratch[i] = text[i];
        }
        scratch[bestLen] = '.';
        scratch[bestLen + 1] = '.';
        scratch[bestLen + 2] = '.';
        return scratch.AsSpan(0, bestLen + 3);
    }

    private void SyncBroadcastChyron(BroadcastFeed broadcast)
    {
        var lines = broadcast.Lines;
        if (ReferenceEquals(_lastBroadcastFeed, broadcast) && broadcast.Version == _lastChyronVersion)
        {
            return;
        }

        _lastBroadcastFeed = broadcast;
        _lastChyronVersion = broadcast.Version;

        // Evict by whole message from newest backwards so partial tail fragments of evicted messages never appear
        int capacity = _chyronDisplayLines.Length;
        int remaining = capacity;
        int writeBack = capacity;
        for (int m = lines.Count - 1; m >= 0 && remaining > 0; m--)
        {
            var line = lines[m];
            bool isLatestMsg = m == lines.Count - 1;
            string formatted = $"[{line.Timestamp:00.0}s] {line.Text}";
            WrapTextInto(formatted, 548f, isLatestMsg ? 11.5f : 10.8f, isLatestMsg ? 500f : 380f, _chyronWrapScratch);

            int msgLineCount = _chyronWrapScratch.Count;
            if (msgLineCount == 0)
            {
                continue;
            }

            if (isLatestMsg && msgLineCount > remaining)
            {
                int skip = msgLineCount - remaining;
                for (int w = msgLineCount - 1; w >= skip; w--)
                {
                    writeBack--;
                    _chyronDisplayLines[writeBack] = _chyronWrapScratch[w];
                    _chyronIsLatest[writeBack] = true;
                }
                remaining = 0;
                break;
            }

            if (msgLineCount > remaining)
            {
                // Whole-message eviction: stop before emitting a partial tail of an older message
                break;
            }

            for (int w = msgLineCount - 1; w >= 0; w--)
            {
                writeBack--;
                _chyronDisplayLines[writeBack] = _chyronWrapScratch[w];
                _chyronIsLatest[writeBack] = isLatestMsg;
            }
            remaining -= msgLineCount;
        }

        int total = capacity - writeBack;
        if (writeBack > 0 && total > 0)
        {
            for (int i = 0; i < total; i++)
            {
                _chyronDisplayLines[i] = _chyronDisplayLines[writeBack + i];
                _chyronIsLatest[i] = _chyronIsLatest[writeBack + i];
            }
        }
        _chyronLineCount = total;
        if (total > 0)
        {
            _chyronToastRemaining = ChyronToastHoldSec;
            _chyronVisible = true;
        }
        else
        {
            _chyronToastRemaining = 0f;
            _chyronVisible = false;
        }
    }

    private void OnHardpointClicked(string hardpointId)
    {
        if (!_garageExpanded) return;
        var session = _getSession();
        if (session is null) return;
        if (!session.LocalContender.Grid.IsHardpointOperational(hardpointId)) return;
        var cargo = session.LocalContender.Grid.Cargo;
        if (_selectedCargoIndex >= 0 && _selectedCargoIndex < cargo.Count)
        {
            _onEquipCargo(_selectedCargoIndex, hardpointId);
            _selectedCargoIndex = -1;
            _lastGarageHash = int.MinValue;
            _dirtyEmit = true;
        }
    }

    private void AutoFitCargo(ChassisGrid grid, int cargoIndex)
    {
        if (cargoIndex < 0 || cargoIndex >= grid.Cargo.Count) return;
        var mod = grid.Cargo[cargoIndex];
        for (int i = 0; i < grid.Spec.Hardpoints.Length; i++)
        {
            var hp = grid.Spec.Hardpoints[i];
            if (grid.IsHardpointOperational(hp) && ChassisGrid.CanFit(hp, mod))
            {
                _onEquipCargo(cargoIndex, hp.Id);
                _selectedCargoIndex = -1;
                _lastGarageHash = int.MinValue;
                _dirtyEmit = true;
                return;
            }
        }
    }

    private void OnSchematicHoverChanged(Vector2I? cell, HardpointSpec? hp)
    {
        string? nextHpId = (cell is not null && hp is not null) ? hp.Id : null;
        if (!string.Equals(_hoveredHardpointId, nextHpId, StringComparison.Ordinal))
        {
            _hoveredHardpointId = nextHpId;
            _lastGarageHash = int.MinValue;
            _dirtyEmit = true;
        }
    }

    private static bool CanFitAnyHardpoint(ChassisGrid grid, ModuleSpec mod)
    {
        var hardpoints = grid.Spec.Hardpoints;
        for (int i = 0; i < hardpoints.Length; i++)
        {
            if (grid.IsHardpointOperational(hardpoints[i]) && ChassisGrid.CanFit(hardpoints[i], mod))
            {
                return true;
            }
        }
        return false;
    }

    private int GetEffectiveSchematicCargoIndex(ChassisGrid? grid)
    {
        if (grid is null)
        {
            return -1;
        }
        if (_dragActive && _dragKind == DragSourceKind.Cargo && (uint)_dragCargoIndex < (uint)grid.Cargo.Count)
        {
            return _dragCargoIndex;
        }
        if (_selectedCargoIndex >= 0 && _selectedCargoIndex < grid.Cargo.Count)
        {
            return _selectedCargoIndex;
        }
        if (_hoveredCargoIndex >= 0 && _hoveredCargoIndex < grid.Cargo.Count)
        {
            return _hoveredCargoIndex;
        }
        return -1;
    }

    internal void CancelDrag(bool clearFireSuppression = false)
    {
        if (clearFireSuppression)
        {
            _suppressFireUntilRmbRelease = false;
            _rmbSuppressStartedWithOsRmb = false;
        }
        if (_dragKind == DragSourceKind.None && !_dragActive)
        {
            _dragStartedWithOsLmb = false;
            return;
        }
        _dragKind = DragSourceKind.None;
        _dragActive = false;
        _dragCargoIndex = -1;
        _dragHardpointId = string.Empty;
        _dragModule = null;
        _lastDragCue = string.Empty;
        _dragStartedWithOsLmb = false;
        if (_lastCargoGrid is not null)
        {
            _schematic.SetGrid(_lastCargoGrid, GetEffectiveSchematicCargoIndex(_lastCargoGrid));
        }
        _dirtyEmit = true;
    }

    private int ResolveCargoDragIndex(ChassisGrid grid)
    {
        if (_dragModule is null) return -1;
        if ((uint)_dragCargoIndex < (uint)grid.Cargo.Count && ReferenceEquals(grid.Cargo[_dragCargoIndex], _dragModule))
        {
            return _dragCargoIndex;
        }
        for (int i = 0; i < grid.Cargo.Count; i++)
        {
            if (ReferenceEquals(grid.Cargo[i], _dragModule))
            {
                return i;
            }
        }
        for (int i = 0; i < grid.Cargo.Count; i++)
        {
            if (string.Equals(grid.Cargo[i].Id, _dragModule.Id, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private bool TryRequestJettisonCargo(IClientArenaSession session, ChassisGrid grid, int cargoIndex)
    {
        if (!session.LocalContender.IsGroundedActive || (uint)cargoIndex >= (uint)grid.Cargo.Count)
        {
            return false;
        }
        if (!session.RequestJettisonCargo(cargoIndex))
        {
            return false;
        }
        AdjustSelectedCargoAfterRemoval(cargoIndex);
        _lastGarageHash = int.MinValue;
        _dirtyEmit = true;
        return true;
    }

    private void AdjustSelectedCargoAfterRemoval(int removedIndex)
    {
        if (_selectedCargoIndex == removedIndex)
        {
            _selectedCargoIndex = -1;
        }
        else if (_selectedCargoIndex > removedIndex)
        {
            _selectedCargoIndex--;
        }
    }

    private void EmitDragGhost(ContenderState player, Vector2 vpSize)
    {
        if (!_dragActive || _dragModule is null)
        {
            _lastDragCue = string.Empty;
            return;
        }

        var grid = player.Grid;
        if (_dragKind == DragSourceKind.Mounted && _schematic.TryGetHardpointLocalRect(_dragHardpointId, out var srcLocal))
        {
            Rect2 srcScreen = new(_schematicRect.Position + srcLocal.Position, srcLocal.Size);
            Color srcCol = grid.CanJettisonMounted(_dragHardpointId) ? OrangeCol : RedCol;
            _hbCanvas!.DrawRectOutline(
                srcScreen.Position.X + 1f,
                srcScreen.Position.Y + 1f,
                MathF.Max(2f, srcScreen.Size.X - 2f),
                MathF.Max(2f, srcScreen.Size.Y - 2f),
                2.0f,
                srcCol);
        }

        string cueText;
        Color cueCol;

        if (_dragKind == DragSourceKind.Cargo)
        {
            if (_schematic.GetGlobalRect().HasPoint(_dragCurrentPos))
            {
                Vector2 localPos = _dragCurrentPos - _schematic.GetGlobalRect().Position;
                if (_schematic.TryGetCellAt(localPos, out var cell) &&
                    grid.Spec.IsActive(cell.X, cell.Y) &&
                    _schematic.GetHardpointAt(cell.X, cell.Y) is { } hp)
                {
                    if (!grid.IsHardpointOperational(hp))
                    {
                        cueText = CueHardpointDestroyed;
                        cueCol = RedCol;
                    }
                    else if (ChassisGrid.CanFit(hp, _dragModule))
                    {
                        cueText = CueBoltToSlot;
                        cueCol = GoldCol;
                    }
                    else
                    {
                        cueText = CueIncompatible;
                        cueCol = RedCol;
                    }
                    if (_schematic.TryGetHardpointLocalRect(hp.Id, out var hpLocal))
                    {
                        Rect2 hpScreen = new(_schematicRect.Position + hpLocal.Position, hpLocal.Size);
                        _hbCanvas!.DrawRectOutline(
                            hpScreen.Position.X + 1f,
                            hpScreen.Position.Y + 1f,
                            MathF.Max(2f, hpScreen.Size.X - 2f),
                            MathF.Max(2f, hpScreen.Size.Y - 2f),
                            2.2f,
                            cueCol);
                        if ((cueText == CueIncompatible || cueText == CueHardpointDestroyed) && hpScreen.Size.X > 10f && hpScreen.Size.Y > 10f)
                        {
                            _hbCanvas.DrawLineSegment(
                                hpScreen.Position.X + 3f,
                                hpScreen.End.Y - 3f,
                                hpScreen.End.X - 3f,
                                hpScreen.Position.Y + 3f,
                                1.5f,
                                RedCol);
                        }
                    }
                }
                else
                {
                    cueText = CueKeepInRack;
                    cueCol = BorderCol;
                }
            }
            else if (!_bottomLeftRect.HasPoint(_dragCurrentPos))
            {
                cueText = CueDropToJettison;
                cueCol = OrangeCol;
            }
            else
            {
                cueText = CueKeepInRack;
                cueCol = BorderCol;
            }
        }
        else
        {
            if (!grid.CanJettisonMounted(_dragHardpointId))
            {
                cueText = CueLastEngineLocked;
                cueCol = RedCol;
            }
            else if (!_bottomLeftRect.HasPoint(_dragCurrentPos))
            {
                cueText = CueDropToJettison;
                cueCol = OrangeCol;
            }
            else if (_schematic.GetGlobalRect().HasPoint(_dragCurrentPos))
            {
                Vector2 localPos = _dragCurrentPos - _schematic.GetGlobalRect().Position;
                if (_schematic.TryGetCellAt(localPos, out var cell) &&
                    grid.Spec.IsActive(cell.X, cell.Y) &&
                    _schematic.GetHardpointAt(cell.X, cell.Y) is { } hp &&
                    !string.Equals(hp.Id, _dragHardpointId, StringComparison.Ordinal))
                {
                    cueText = CueIncompatible;
                    cueCol = RedCol;
                }
                else
                {
                    cueText = CueKeepMounted;
                    cueCol = BorderCol;
                }
            }
            else
            {
                cueText = CueKeepMounted;
                cueCol = BorderCol;
            }
        }

        _lastDragCue = cueText;

        const float ghostH = 36f;
        const float badgeColW = 30f;
        float cueW = _hbCanvas!.MeasureTextWidth(cueText, 9f, wght: 700f);
        float ghostW = MathF.Max(164f, badgeColW + 10f + cueW + 6f);
        float gx = Math.Clamp(_dragCurrentPos.X + 12f, 8f, MathF.Max(8f, vpSize.X - ghostW - 8f));
        float gy = Math.Clamp(_dragCurrentPos.Y - ghostH * 0.5f, 8f, MathF.Max(8f, vpSize.Y - ghostH - 8f));

        _hbCanvas!.DrawRectFilled(gx, gy, ghostW, ghostH, new Color(BgDark.R, BgDark.G, BgDark.B, 0.94f));
        _hbCanvas.DrawRectOutline(gx, gy, ghostW, ghostH, 1.4f, cueCol);

        Color kindCol = InventoryGridControl.GetKindColor(_dragModule.Kind);
        _hbCanvas.DrawRectFilled(gx + 1f, gy + 1f, badgeColW - 1f, ghostH - 2f, new Color(kindCol.R, kindCol.G, kindCol.B, 0.18f));
        _hbCanvas.DrawLineSegment(gx + badgeColW, gy + 1f, gx + badgeColW, gy + ghostH - 1f, 1.0f, new Color(cueCol.R, cueCol.G, cueCol.B, 0.65f));

        ReadOnlySpan<char> badge = InventoryGridControl.FormatCompactKindSizeBadge(_dragModule.Kind, _dragModule.Width, _dragModule.Height, _badgeScratch);
        float badgeW = _hbCanvas.MeasureTextWidth(badge, 9.2f, wght: 650f);
        _hbCanvas.DrawText(badge, gx + (badgeColW - badgeW) * 0.5f, gy + 21f, 9.2f, kindCol, wght: 650f);

        float textX = gx + badgeColW + 6f;
        float maxTextW = ghostW - badgeColW - 10f;
        ReadOnlySpan<char> nameSpan = TruncateWithEllipsis(_dragModule.Name, maxTextW, 10f, 550f, _scratch);
        _hbCanvas.DrawText(nameSpan, textX, gy + 14f, 10f, _dragModule.IsImperial ? GoldCol : TextLight, wght: 550f);
        _hbCanvas.DrawText(cueText, textX, gy + 28f, 9f, cueCol, wght: 700f);
    }

    private int GetCargoHoverIndex(Vector2 mousePos)
    {
        if (_lastCargoGrid is null ||
            _cargoHitCount <= 0 ||
            !_bottomLeftRect.HasPoint(mousePos) ||
            _schematic.GetGlobalRect().HasPoint(mousePos))
        {
            return -1;
        }

        int count = Math.Min(_cargoHitCount, _lastCargoGrid.Cargo.Count);
        for (int i = 0; i < count; i++)
        {
            if (_cargoRowRects[i].HasPoint(mousePos) || _cargoFitRects[i].HasPoint(mousePos))
            {
                return i;
            }
        }
        return -1;
    }

    private void UpdateHoveredCargoIndexFromViewport()
    {
        if (Input.MouseMode != Input.MouseModeEnum.Visible)
        {
            _hoveredCargoIndex = -1;
            return;
        }
        Viewport? vp = GetViewport();
        if (vp is null)
        {
            _hoveredCargoIndex = -1;
            return;
        }
        Vector2 vpPos = vp.GetMousePosition();
        if (vpPos != _lastViewportMousePos)
        {
            _lastViewportMousePos = vpPos;
            _hoveredCargoIndex = GetCargoHoverIndex(vpPos);
        }
        else if (_lastCargoGrid is null || (uint)_hoveredCargoIndex >= (uint)_lastCargoGrid.Cargo.Count)
        {
            _hoveredCargoIndex = -1;
        }
    }

    private static string ResolveKindBadgePrefix(HardpointKind kind) => kind switch
    {
        HardpointKind.Weapon => "WPN",
        HardpointKind.Engine => "ENG",
        HardpointKind.Radiator => "RAD",
        HardpointKind.Armor => "ARM",
        HardpointKind.Utility => "UTL",
        _ => "MOD"
    };

    private static string FormatSlotShort(string hardpointId)
    {
        int dot = hardpointId.LastIndexOf('.');
        string tail = (dot >= 0 && dot + 1 < hardpointId.Length) ? hardpointId[(dot + 1)..] : hardpointId;
        return tail.ToUpperInvariant();
    }

    private static string FormatPitchArc(float minDeg, float maxDeg, bool isWideArc)
    {
        string range = string.Create(CultureInfo.InvariantCulture, $"{minDeg:+0;-0;0}°..{maxDeg:+0;-0;0}°");
        return isWideArc ? $"WIDE {range}" : range;
    }

    private void AddInspectorStatRow(string label, string value, Color valueColor)
    {
        if (_cardStatRowCount >= MaxInspectorStatRows)
        {
            return;
        }
        _cardStatRows[_cardStatRowCount++] = new InspectorStatRow
        {
            Label = label,
            Value = value,
            ValueColor = valueColor
        };
    }

    private void PopulateFocusedModuleCard(ModuleSpec mod, MountedModule? mounted, bool isOperational, string contextLabel)
    {
        _cardMode = InspectorCardMode.FocusedModule;
        _cardStatRowCount = 0;
        _cardAffixCount = 0;
        _cardOverviewCount = 0;

        Color kindCol = InventoryGridControl.GetKindColor(mod.Kind);
        _cardBadge = $"{ResolveKindBadgePrefix(mod.Kind)}•{mod.Width}x{mod.Height}";
        _cardBadgeColor = kindCol;
        _cardTitle = mod.Name;

        if (mounted is not null && !isOperational)
        {
            _cardTitleColor = RedCol;
        }
        else if (mod.Procedural is { } procTitle)
        {
            _cardTitleColor = ResolveManufacturerHudColor(procTitle.Manufacturer);
        }
        else if (mod.IsImperial)
        {
            _cardTitleColor = GoldCol;
        }
        else
        {
            _cardTitleColor = kindCol;
        }

        if (mod.Procedural is { } proc)
        {
            _cardSubtitle = proc.ManufacturerLabel;
            _cardSubtitleColor = (mounted is not null && !isOperational)
                ? RedCol
                : ResolveManufacturerHudColor(proc.Manufacturer);
        }
        else if (mod.IsImperial)
        {
            _cardSubtitle = $"IMPERIAL • {contextLabel}";
            _cardSubtitleColor = GoldCol;
        }
        else
        {
            _cardSubtitle = $"{mod.Kind.ToString().ToUpperInvariant()} • {contextLabel}";
            _cardSubtitleColor = TextMuted;
        }

        switch (mod.Kind)
        {
            case HardpointKind.Weapon:
            {
                string dmgVal = mod.BurstCount > 1
                    ? string.Create(CultureInfo.InvariantCulture, $"{mod.WeaponDamage:F0}x{mod.BurstCount}")
                    : string.Create(CultureInfo.InvariantCulture, $"{mod.WeaponDamage:F0}");
                AddInspectorStatRow("DAMAGE", dmgVal, TextLight);

                string rateVal = mod.FireCooldown > 0.001f
                    ? string.Create(CultureInfo.InvariantCulture, $"{1f / mod.FireCooldown:F1} /s")
                    : "CONT";
                AddInspectorStatRow("FIRE RATE", rateVal, TextLight);
                AddInspectorStatRow("RANGE", string.Create(CultureInfo.InvariantCulture, $"{mod.WeaponRange:F0} m"), TextLight);
                AddInspectorStatRow("HEAT/OPT", string.Create(CultureInfo.InvariantCulture, $"{mod.HeatOutput:F0} / {mod.OptimalTemp:F0}°C"), OrangeCol);
                AddInspectorStatRow("ARC", FormatPitchArc(mod.MinPitchDeg, mod.MaxPitchDeg, mod.IsWideArc), mod.IsWideArc ? CyanCol : TextLight);
                break;
            }
            case HardpointKind.Engine:
                AddInspectorStatRow("THRUST", string.Create(CultureInfo.InvariantCulture, $"{mod.ThrustBonus:F0} N"), OliveCol);
                AddInspectorStatRow("TURN", string.Create(CultureInfo.InvariantCulture, $"{mod.TurnBonus:F2} rad/s"), TextLight);
                AddInspectorStatRow("HEAT/OPT", string.Create(CultureInfo.InvariantCulture, $"{mod.HeatOutput:F0} / {mod.OptimalTemp:F0}°C"), OrangeCol);
                AddInspectorStatRow("MAX TEMP", string.Create(CultureInfo.InvariantCulture, $"{mod.MaxTemp:F0}°C"), TextLight);
                break;
            case HardpointKind.Radiator:
                AddInspectorStatRow("COOLING", string.Create(CultureInfo.InvariantCulture, $"{mod.CoolingPower:F0} W"), CyanCol);
                AddInspectorStatRow("CONDUCT", string.Create(CultureInfo.InvariantCulture, $"{mod.Conductivity:F1}"), TextLight);
                AddInspectorStatRow("OPT TEMP", string.Create(CultureInfo.InvariantCulture, $"{mod.OptimalTemp:F0}°C"), OliveCol);
                AddInspectorStatRow("MAX TEMP", string.Create(CultureInfo.InvariantCulture, $"{mod.MaxTemp:F0}°C"), TextLight);
                break;
            case HardpointKind.Armor:
                AddInspectorStatRow("ARMOR", string.Create(CultureInfo.InvariantCulture, $"+{mod.ArmorBonus:F0}"), OliveCol);
                AddInspectorStatRow("THERM MASS", string.Create(CultureInfo.InvariantCulture, $"{mod.ThermalMass:F1}"), TextLight);
                AddInspectorStatRow("CONDUCT", string.Create(CultureInfo.InvariantCulture, $"{mod.Conductivity:F1}"), TextLight);
                break;
            default:
                if (mod.CoolingPower > 0.01f)
                    AddInspectorStatRow("COOLING", string.Create(CultureInfo.InvariantCulture, $"{mod.CoolingPower:F0} W"), CyanCol);
                if (mod.ThrustBonus > 0.01f)
                    AddInspectorStatRow("THRUST", string.Create(CultureInfo.InvariantCulture, $"{mod.ThrustBonus:F0} N"), OliveCol);
                if (mod.ArmorBonus > 0.01f)
                    AddInspectorStatRow("ARMOR", string.Create(CultureInfo.InvariantCulture, $"+{mod.ArmorBonus:F0}"), OliveCol);
                if (mod.WeaponDamage > 0.01f)
                    AddInspectorStatRow("DAMAGE", string.Create(CultureInfo.InvariantCulture, $"{mod.WeaponDamage:F0}"), TextLight);
                if (mod.Conductivity > 0.01f)
                    AddInspectorStatRow("CONDUCT", string.Create(CultureInfo.InvariantCulture, $"{mod.Conductivity:F1}"), TextLight);
                AddInspectorStatRow("HEAT/OPT", string.Create(CultureInfo.InvariantCulture, $"{mod.HeatOutput:F0} / {mod.OptimalTemp:F0}°C"), OrangeCol);
                AddInspectorStatRow("MAX TEMP", string.Create(CultureInfo.InvariantCulture, $"{mod.MaxTemp:F0}°C"), TextLight);
                break;
        }

        if (mounted is not null)
        {
            string statusVal;
            Color statusCol;
            if (!isOperational)
            {
                statusVal = "DESTROYED";
                statusCol = RedCol;
            }
            else if (mounted.ThermalLocked)
            {
                statusVal = string.Create(CultureInfo.InvariantCulture, $"{mounted.CurrentTemp:F0}°C LOCKED");
                statusCol = RedCol;
            }
            else
            {
                statusVal = string.Create(CultureInfo.InvariantCulture, $"{mounted.CurrentTemp:F0}°C ({mounted.CurrentPerformance * 100f:F0}%)");
                statusCol = mounted.CurrentPerformance >= 0.85f ? OliveCol : (mounted.CurrentPerformance >= 0.45f ? OrangeCol : RedCol);
            }
            AddInspectorStatRow("STATUS", statusVal, statusCol);
        }

        string? affix = mod.Procedural?.SummaryLine2;
        if (!string.IsNullOrWhiteSpace(affix))
        {
            WrapTextInto(affix, 194f, 9.2f, 400f, _cardAffixScratch);
            int lines = Math.Min(_cardAffixScratch.Count, MaxInspectorAffixLines);
            for (int i = 0; i < lines; i++)
            {
                string line = _cardAffixScratch[i];
                if (i == MaxInspectorAffixLines - 1 && _cardAffixScratch.Count > MaxInspectorAffixLines)
                {
                    ReadOnlySpan<char> trunc = TruncateWithEllipsis(line, 194f, 9.2f, 400f, _scratch);
                    line = new string(trunc);
                }
                _cardAffixLines[_cardAffixCount++] = line;
            }
        }

        _garageDetailsSb.Clear();
        _garageDetailsSb.Append(_cardTitle).Append(" [").Append(_cardBadge).Append(']').Append('\n');
        _garageDetailsSb.Append(_cardSubtitle).Append('\n');
        for (int i = 0; i < _cardStatRowCount; i++)
        {
            _garageDetailsSb.Append(_cardStatRows[i].Label).Append(": ").Append(_cardStatRows[i].Value).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(affix))
        {
            _garageDetailsSb.Append(affix).Append('\n');
        }
        _cachedGarageDetails = _garageDetailsSb.ToString();
    }

    private void UpdateGarageDetailsCache(ChassisGrid grid)
    {
        int effHoveredCargo = (_hoveredCargoIndex >= 0 && _hoveredCargoIndex < grid.Cargo.Count) ? _hoveredCargoIndex : -1;
        int effSelectedCargo = (_selectedCargoIndex >= 0 && _selectedCargoIndex < grid.Cargo.Count) ? _selectedCargoIndex : -1;
        string effHoveredHp = _hoveredHardpointId ?? string.Empty;

        var hc = new HashCode();
        hc.Add(grid.Spec.Id);
        hc.Add(grid.Spec.HullConductivity);
        hc.Add(Mathf.RoundToInt(grid.ComputeDriveThrust()));
        hc.Add(grid.Mounted.Count);
        hc.Add(effHoveredCargo);
        if (effHoveredCargo >= 0)
        {
            hc.Add(grid.Cargo[effHoveredCargo].Id);
        }
        hc.Add(effHoveredHp);
        if (!string.IsNullOrEmpty(effHoveredHp) && grid.FindHardpoint(effHoveredHp) is { } hoveredHp)
        {
            hc.Add(grid.IsHardpointOperational(hoveredHp));
        }
        hc.Add(effSelectedCargo);
        if (effSelectedCargo >= 0)
        {
            hc.Add(grid.Cargo[effSelectedCargo].Id);
        }
        for (int i = 0; i < grid.Spec.Hardpoints.Length; i++)
        {
            hc.Add(grid.IsHardpointOperational(grid.Spec.Hardpoints[i]));
        }
        for (int i = 0; i < grid.Mounted.Count; i++)
        {
            var m = grid.Mounted[i];
            hc.Add(m.HardpointId);
            hc.Add(m.Spec.Id);
            hc.Add(Mathf.RoundToInt(m.CurrentTemp));
            hc.Add(Mathf.RoundToInt(m.CurrentPerformance * 100f));
            hc.Add(m.ThermalLocked);
            hc.Add(grid.IsHardpointOperational(m.HardpointId));
        }
        int sig = hc.ToHashCode();
        if (sig == _lastGarageHash)
        {
            return;
        }
        _lastGarageHash = sig;

        // Single owner of hover-preview & selection cards in the fixed-height right column:
        // hovered cargo -> hovered hardpoint -> selected cargo -> Chassis Overview fallback
        if (effHoveredCargo >= 0)
        {
            PopulateFocusedModuleCard(grid.Cargo[effHoveredCargo], mounted: null, isOperational: true, "CARGO PREVIEW");
            return;
        }

        if (!string.IsNullOrEmpty(effHoveredHp) && grid.FindHardpoint(effHoveredHp) is { } hp)
        {
            var mounted = grid.GetMountedOn(hp.Id);
            bool isOp = grid.IsHardpointOperational(hp);
            if (mounted is not null)
            {
                PopulateFocusedModuleCard(mounted.Spec, mounted, isOp, FormatSlotShort(hp.Id));
                return;
            }

            _cardMode = InspectorCardMode.EmptyHardpoint;
            _cardStatRowCount = 0;
            _cardAffixCount = 0;
            _cardOverviewCount = 0;
            Color kindCol = InventoryGridControl.GetKindColor(hp.Kind);
            _cardTitle = isOp ? $"EMPTY {hp.Kind.ToString().ToUpperInvariant()}" : $"DESTROYED {hp.Kind.ToString().ToUpperInvariant()}";
            _cardTitleColor = isOp ? kindCol : RedCol;
            _cardBadge = $"{ResolveKindBadgePrefix(hp.Kind)}•{hp.Width}x{hp.Height}";
            _cardBadgeColor = isOp ? kindCol : RedCol;
            _cardSubtitle = isOp ? "EMPTY HARDPOINT" : "DESTROYED — REPAIR ARMOR TO RESTORE";
            _cardSubtitleColor = isOp ? TextMuted : RedCol;

            AddInspectorStatRow("SLOT ID", hp.Id, TextLight);
            AddInspectorStatRow("FIT SIZE", string.Create(CultureInfo.InvariantCulture, $"{hp.Width}x{hp.Height}"), TextLight);
            AddInspectorStatRow("ARMOR BONUS", string.Create(CultureInfo.InvariantCulture, $"+{hp.ArmorBonus:F0}"), OliveCol);
            AddInspectorStatRow("ARC", FormatPitchArc(hp.MinPitchDeg, hp.MaxPitchDeg, hp.IsWideArc), hp.IsWideArc ? CyanCol : TextLight);
            if (!isOp)
            {
                AddInspectorStatRow("STATUS", "DESTROYED", RedCol);
            }

            _garageDetailsSb.Clear();
            _garageDetailsSb.Append(_cardTitle).Append(" [").Append(_cardBadge).Append(']').Append('\n');
            _garageDetailsSb.Append(_cardSubtitle).Append('\n');
            for (int i = 0; i < _cardStatRowCount; i++)
            {
                _garageDetailsSb.Append(_cardStatRows[i].Label).Append(": ").Append(_cardStatRows[i].Value).Append('\n');
            }
            _cachedGarageDetails = _garageDetailsSb.ToString();
            return;
        }

        if (effSelectedCargo >= 0)
        {
            PopulateFocusedModuleCard(grid.Cargo[effSelectedCargo], mounted: null, isOperational: true, "SELECTED CARGO");
            return;
        }

        // Chassis Overview Card
        _cardMode = InspectorCardMode.ChassisOverview;
        _cardStatRowCount = 0;
        _cardAffixCount = 0;
        _cardOverviewCount = 0;

        _cardTitle = grid.Spec.Name.ToUpperInvariant();
        _cardTitleColor = TextLight;
        _cardBadge = grid.Spec.Mobility.ToString().ToUpperInvariant();
        _cardBadgeColor = OliveCol;
        _cardSubtitle = "CHASSIS OVERVIEW";
        _cardSubtitleColor = TextMuted;

        AddInspectorStatRow("COND", string.Create(CultureInfo.InvariantCulture, $"{grid.Spec.HullConductivity:F1}"), TextLight);
        AddInspectorStatRow("THRUST", string.Create(CultureInfo.InvariantCulture, $"{grid.ComputeDriveThrust():F0} N"), OliveCol);
        AddInspectorStatRow("MOUNTED", string.Create(CultureInfo.InvariantCulture, $"{grid.Mounted.Count}/{grid.Spec.Hardpoints.Length}"), TextLight);

        _garageDetailsSb.Clear();
        _garageDetailsSb.Append(_cardTitle).Append(" [").Append(_cardBadge).Append(']').Append('\n');
        _garageDetailsSb.Append(_cardSubtitle).Append('\n');
        for (int i = 0; i < _cardStatRowCount; i++)
        {
            _garageDetailsSb.Append(_cardStatRows[i].Label).Append(": ").Append(_cardStatRows[i].Value).Append('\n');
        }

        var hps = grid.Spec.Hardpoints;
        int ovLimit = Math.Min(hps.Length, MaxInspectorOverviewRows);
        for (int i = 0; i < ovLimit; i++)
        {
            var slotHp = hps[i];
            var m = grid.GetMountedOn(slotHp.Id);
            bool op = grid.IsHardpointOperational(slotHp);
            string slotTag = FormatSlotShort(slotHp.Id);
            Color slotCol = op ? InventoryGridControl.GetKindColor(slotHp.Kind) : RedCol;

            string nameText;
            string stateText;
            Color nameCol;
            Color stateCol;

            if (m is not null)
            {
                nameText = m.Spec.Name;
                nameCol = !op ? RedCol : (m.Spec.IsImperial ? GoldCol : TextLight);
                if (!op)
                {
                    stateText = "DESTROYED";
                    stateCol = RedCol;
                }
                else if (m.ThermalLocked)
                {
                    stateText = string.Create(CultureInfo.InvariantCulture, $"{m.CurrentTemp:F0}°C!");
                    stateCol = RedCol;
                }
                else
                {
                    stateText = string.Create(CultureInfo.InvariantCulture, $"{m.CurrentTemp:F0}°C");
                    stateCol = m.CurrentPerformance >= 0.85f ? OliveCol : (m.CurrentPerformance >= 0.45f ? OrangeCol : RedCol);
                }
            }
            else
            {
                nameText = op ? "[EMPTY]" : "DESTROYED";
                nameCol = op ? TextMuted : RedCol;
                stateText = op ? $"{slotHp.Width}x{slotHp.Height}" : "OFF";
                stateCol = op ? TextMuted : RedCol;
            }

            _cardOverviewRows[_cardOverviewCount++] = new InspectorOverviewRow
            {
                SlotText = slotTag,
                NameText = nameText,
                StateText = stateText,
                SlotColor = slotCol,
                NameColor = nameCol,
                StateColor = stateCol
            };
            _garageDetailsSb.Append(slotTag).Append(" • ").Append(nameText).Append(" • ").Append(stateText).Append('\n');
        }
        _cachedGarageDetails = _garageDetailsSb.ToString();
    }

    private void WrapTextInto(string text, float maxWidthPx, float fontSizePx, float wght, List<string> dest, bool clearDest = true)
    {
        if (clearDest)
        {
            dest.Clear();
        }
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        int lineStart = 0;
        for (int idx = 0; idx <= text.Length; idx++)
        {
            if (idx == text.Length || text[idx] == '\n')
            {
                WrapParagraph(text.AsSpan(lineStart, idx - lineStart), maxWidthPx, fontSizePx, wght, dest);
                lineStart = idx + 1;
            }
        }
    }

    private void WrapParagraph(ReadOnlySpan<char> para, float maxWidthPx, float fontSizePx, float wght, List<string> dest)
    {
        if (para.IsEmpty)
        {
            dest.Add(string.Empty);
            return;
        }

        if (_hbCanvas is null || _hbCanvas.MeasureTextWidth(para, fontSizePx, wght: wght) <= maxWidthPx)
        {
            dest.Add(new string(para));
            return;
        }

        int pos = 0;
        while (pos < para.Length)
        {
            int bestEnd = pos + 1;
            int lastSpace = -1;
            for (int end = pos + 1; end <= para.Length; end++)
            {
                if (end < para.Length && para[end] == ' ')
                {
                    lastSpace = end;
                }
                float w = _hbCanvas.MeasureTextWidth(para.Slice(pos, end - pos), fontSizePx, wght: wght);
                if (w > maxWidthPx)
                {
                    break;
                }
                bestEnd = end;
            }

            int cut = (bestEnd < para.Length && lastSpace > pos) ? lastSpace : bestEnd;
            dest.Add(new string(para.Slice(pos, cut - pos)));
            pos = cut;
            while (pos < para.Length && para[pos] == ' ')
            {
                pos++;
            }
        }
    }

    private static Color ResolveManufacturerHudColor(ManufacturerId mfg) => mfg switch
    {
        ManufacturerId.ScrapFrontier => Color.FromHtml("#ffaa33"),
        ManufacturerId.KorrathiIronworks => Color.FromHtml("#f2c422"),
        ManufacturerId.AuralianOptics => Color.FromHtml("#38e8ff"),
        ManufacturerId.VexNineCollective => Color.FromHtml("#7cf230"),
        ManufacturerId.ThalassanForge => Color.FromHtml("#2cb8ff"),
        _ => GoldCol
    };

    // -------------------------------------------------------------------------
    // [F9] Interactive Multiplayer Link Panel (Thing 2 declarative surface)
    // -------------------------------------------------------------------------
    private Rect2 GetNetPanelBounds(Vector2 viewportSize)
    {
        var fallback = new Rect2(
            MathF.Round((viewportSize.X - 376f) * 0.5f),
            MathF.Round(viewportSize.Y * 0.32f),
            376f,
            196f);
        return _thingUi?.GetPanelBoundsHint(NetPanelSurfaceKey, fallback) ?? fallback;
    }

    private static SurfaceDocument BuildNetworkPanelSurface()
    {
        var st = new StateRef(ThingUiLayer.DefaultProviderId, NetPanelStateSchema, NetPanelStateKey);

        var panel = ImperialPanel(
            "net_panel",
            ImperialThingPalette.CyanCol,
            new ThingNode[]
            {
                Row("net_hdr_row", new ThingNode[]
                {
                    BoundLabel("net_title", st, "title", "heading_cyan"),
                    BoundLabel("net_badge_solo", st, "mode_badge", "badge_olive", visible: StateBindBool(st, "is_solo_badge")),
                    BoundLabel("net_badge_net", st, "mode_badge", "badge_cyan", visible: StateBindBool(st, "is_net_badge"))
                }, gap: 8.0, justifyContent: new ContentAlignSpaceBetween()),

                BoundLabel("net_status_muted", st, "status_text", "caption", wrap: true, visible: StateBindBool(st, "status_muted")),
                BoundLabel("net_status_cyan", st, "status_text", "caption_cyan", wrap: true, visible: StateBindBool(st, "status_cyan")),
                BoundLabel("net_status_olive", st, "status_text", "caption_olive", wrap: true, visible: StateBindBool(st, "status_olive")),
                BoundLabel("net_status_orange", st, "status_text", "caption_orange", wrap: true, visible: StateBindBool(st, "status_orange")),
                BoundLabel("net_status_red", st, "status_text", "caption_red", wrap: true, visible: StateBindBool(st, "status_red")),

                Row("net_call_row", new ThingNode[]
                {
                    FixedLabel("net_call_lbl", "CALLSIGN", 74.0, "caption"),
                    TextInputField("net_callsign", GameSettings.DefaultCallsign, StateBindText(st, "callsign"), "net_submit_callsign", minHeight: 26.0)
                }, gap: 6.0),

                Row("net_ep_row", new ThingNode[]
                {
                    FixedLabel("net_ep_lbl", "HOST:PORT", 74.0, "caption"),
                    TextInputField("net_endpoint", "127.0.0.1:3076", StateBindText(st, "endpoint"), "net_submit_endpoint", minHeight: 26.0)
                }, gap: 6.0),

                Row("net_btn_row", new ThingNode[]
                {
                    ImperialButton("net_btn_host", "HOST", "net_host", ImperialThingPalette.CyanCol, minHeight: 28.0, textStyle: "button_sm", grow: 1.0),
                    ImperialButton("net_btn_join", "JOIN", "net_join", ImperialThingPalette.OliveCol, minHeight: 28.0, textStyle: "button_sm", grow: 1.0),
                    ImperialButton("net_btn_solo", "SOLO", "net_solo", ImperialThingPalette.GoldCol, minHeight: 28.0, textStyle: "button_sm", grow: 1.0),
                    ImperialButton("net_btn_close", "CLOSE", "net_close", ImperialThingPalette.BorderCol, minHeight: 28.0, textStyle: "button_sm")
                }, gap: 6.0),

                ImperialButton("net_btn_replace_key", "REPLACE SAVED KEY", "net_replace_key", ImperialThingPalette.RedCol, minHeight: 28.0, textStyle: "button_sm", visible: StateBindBool(st, "can_replace_key"))
            },
            gap: 8.0,
            padH: 14.0,
            padV: 12.0,
            bgAlpha: 235,
            borderWidth: 1.5,
            cornerLen: 14.0,
            width: Px(376.0));

        // Anchor top of panel at 32% viewport height, horizontally centered (matching legacy AnchorTop=0.32, width=376)
        var topSpacer = new BoxNode(
            Common("net_top_spacer"),
            MakeStyle(height: Pct(32.0), shrink: 0.0),
            EmptyPaint,
            new RoleGroup(),
            Array.Empty<ThingNode>());

        var root = Col(
            "net_root",
            new ThingNode[] { topSpacer, panel },
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignCenter(),
            justifyContent: new ContentAlignStart());

        return new SurfaceDocument(
            ThingUiLayer.DefaultProviderId,
            "net_panel",
            version: 1,
            title: "Multiplayer Link",
            root: root,
            commands: new[]
            {
                Cmd("net_submit_callsign", "net_callsign"),
                Cmd("net_submit_endpoint", "net_endpoint"),
                Cmd("net_host", "net_callsign", "net_endpoint"),
                Cmd("net_join", "net_callsign", "net_endpoint"),
                Cmd("net_replace_key", "net_callsign", "net_endpoint"),
                Cmd("net_solo"),
                Cmd("net_close")
            });
    }

    private void OnNetworkPanelInputBlurred(string nodeId, string text)
    {
        if (string.Equals(nodeId, "net_callsign", StringComparison.Ordinal))
        {
            string sanitized = GameSettings.SanitizeCallsign(text);
            bool stateChanged = !string.Equals(_netCallsign, sanitized, StringComparison.Ordinal);
            bool draftDiverged = !string.Equals(text ?? string.Empty, sanitized, StringComparison.Ordinal);
            if (stateChanged)
            {
                _netCallsign = sanitized;
                PushNetworkPanelState();
            }
            if (draftDiverged)
            {
                _thingUi?.ResetActiveSurfaceDrafts();
            }
            CallsignChanged?.Invoke(sanitized);
        }
        else if (string.Equals(nodeId, "net_endpoint", StringComparison.Ordinal))
        {
            string raw = text ?? string.Empty;
            string trimmed = raw.Trim();
            if (trimmed.Length > 256) trimmed = trimmed[..256];
            bool stateChanged = !string.Equals(_netEndpoint, trimmed, StringComparison.Ordinal);
            bool draftDiverged = !string.Equals(raw, trimmed, StringComparison.Ordinal);
            if (stateChanged)
            {
                _netEndpoint = trimmed;
                PushNetworkPanelState();
            }
            if (draftDiverged)
            {
                _thingUi?.ResetActiveSurfaceDrafts();
            }
        }
    }

    private CommandResult HandleNetworkPanelCommand(CommandInvocation inv)
    {
        if (TryGetCapturedText(inv, "net_callsign", out string? rawCall))
        {
            string sanitized = GameSettings.SanitizeCallsign(rawCall);
            bool changed = !string.Equals(_netCallsign, sanitized, StringComparison.Ordinal);
            _netCallsign = sanitized;
            if (changed || inv.Command == "net_submit_callsign")
            {
                CallsignChanged?.Invoke(sanitized);
            }
        }

        if (TryGetCapturedText(inv, "net_endpoint", out string? rawEp))
        {
            string trimmed = (rawEp ?? string.Empty).Trim();
            if (trimmed.Length > 256) trimmed = trimmed[..256];
            _netEndpoint = trimmed;
        }

        switch (inv.Command)
        {
            case "net_submit_callsign":
            case "net_submit_endpoint":
                PushNetworkPanelState();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "net_host":
                _uiNetError = null;
                _rpkMismatchHostKey = null;
                PushNetworkPanelState();
                HostRequested?.Invoke(ParsePort(_netEndpoint, 3076), _netCallsign);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "net_join":
                _uiNetError = null;
                _rpkMismatchHostKey = null;
                PushNetworkPanelState();
                JoinRequested?.Invoke(_netEndpoint, _netCallsign);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "net_replace_key":
                if (!string.IsNullOrWhiteSpace(_rpkMismatchHostKey))
                {
                    string hostKey = _rpkMismatchHostKey;
                    _rpkMismatchHostKey = null;
                    _uiNetError = null;
                    PushNetworkPanelState();
                    ReplaceSavedKeyRequested?.Invoke(hostKey);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "net_solo":
                _uiNetError = null;
                _rpkMismatchHostKey = null;
                PushNetworkPanelState();
                SoloRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "net_close":
                SetNetworkPanelOpen(false);
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            default:
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);
        }
    }

    private static bool TryGetCapturedText(CommandInvocation inv, string nodeId, out string? value)
    {
        for (int i = 0; i < inv.Captured.Length; i++)
        {
            if (string.Equals(inv.Captured[i].Node, nodeId, StringComparison.Ordinal) &&
                inv.Captured[i].Value is TextValue tv)
            {
                value = tv.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private void SyncNetworkPanelState(NetworkStatusSnapshot net, bool forcePush)
    {
        string nextBadge = net.Mode switch
        {
            NetworkMode.ListenHost => "HOST",
            NetworkMode.RemoteClient => "CLIENT",
            _ => "SOLO"
        };
        bool nextIsSolo = net.Mode == NetworkMode.Solo;

        string nextStatus;
        int nextKind;
        string? err = _uiNetError ?? net.LastError;
        if (!string.IsNullOrWhiteSpace(err))
        {
            nextStatus = $"ERROR: {err}";
            nextKind = 4; // red
        }
        else if (net.Mode == NetworkMode.Solo)
        {
            nextStatus = "Solo (offline)";
            nextKind = 0; // muted
        }
        else if (net.Mode == NetworkMode.ListenHost)
        {
            nextStatus = $"{net.StateLabel}  •  {net.ConnectedHumans}/{net.MaxHumans} HUMANS";
            nextKind = 1; // cyan
        }
        else if (net.Connected)
        {
            nextStatus = $"CONNECTED  •  PING {net.PingMs} ms  •  {net.ConnectedHumans}/{net.MaxHumans} HUMANS";
            nextKind = 2; // olive
        }
        else
        {
            nextStatus = $"{net.StateLabel}...";
            nextKind = 3; // orange
        }

        if (!forcePush &&
            string.Equals(_netModeBadgeText, nextBadge, StringComparison.Ordinal) &&
            _netModeIsSolo == nextIsSolo &&
            string.Equals(_netStatusText, nextStatus, StringComparison.Ordinal) &&
            _netStatusKind == nextKind)
        {
            return;
        }

        _netModeBadgeText = nextBadge;
        _netModeIsSolo = nextIsSolo;
        _netStatusText = nextStatus;
        _netStatusKind = nextKind;
        PushNetworkPanelState();
    }

    private void PushNetworkPanelState()
    {
        if (_thingUi is null)
        {
            return;
        }

        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, NetPanelStateSchema, NetPanelStateKey, (ref MessagePack.MessagePackWriter w) =>
        {
            w.WriteArrayHeader(13);
            w.Write(_netTitleText);
            w.Write(_netModeBadgeText);
            w.Write(_netModeIsSolo);
            w.Write(!_netModeIsSolo);
            w.Write(_netStatusText);
            w.Write(_netStatusKind == 0);
            w.Write(_netStatusKind == 1);
            w.Write(_netStatusKind == 2);
            w.Write(_netStatusKind == 3);
            w.Write(_netStatusKind == 4);
            w.Write(_netCallsign);
            w.Write(_netEndpoint);
            w.Write(!string.IsNullOrEmpty(_rpkMismatchHostKey));
        });
    }

    private static int ParsePort(string text, int fallback)
    {
        string trimmed = (text ?? string.Empty).Trim();
        int at = trimmed.IndexOf('@');
        if (at >= 0)
        {
            trimmed = trimmed[..at].Trim();
        }
        int colon = trimmed.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < trimmed.Length &&
            int.TryParse(trimmed[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) &&
            p is > 0 and <= 65535)
        {
            return p;
        }
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int direct) &&
            direct is > 0 and <= 65535)
        {
            return direct;
        }
        return fallback;
    }

    private ref struct SpanWriter
    {
        private readonly char[] _buf;
        private int _pos;

        public SpanWriter(char[] buf)
        {
            _buf = buf;
            _pos = 0;
        }

        public readonly ReadOnlySpan<char> Span => _buf.AsSpan(0, _pos);

        public void Append(ReadOnlySpan<char> s)
        {
            int copy = Math.Min(s.Length, _buf.Length - _pos);
            if (copy > 0)
            {
                s[..copy].CopyTo(_buf.AsSpan(_pos));
                _pos += copy;
            }
        }

        public void AppendUpper(ReadOnlySpan<char> s)
        {
            int copy = Math.Min(s.Length, _buf.Length - _pos);
            if (copy > 0)
            {
                int written = s[..copy].ToUpperInvariant(_buf.AsSpan(_pos));
                if (written > 0)
                {
                    _pos += written;
                }
            }
        }

        public void AppendInt(int val)
        {
            if (val.TryFormat(_buf.AsSpan(_pos), out int written, default, CultureInfo.InvariantCulture))
            {
                _pos += written;
            }
        }

        public void AppendFloat(float val, ReadOnlySpan<char> fmt)
        {
            if (val.TryFormat(_buf.AsSpan(_pos), out int written, fmt, CultureInfo.InvariantCulture))
            {
                _pos += written;
            }
        }
    }
}
