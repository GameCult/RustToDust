using System;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Industrial Imperial Settings overlay with left-rail submenu navigation
/// (<b>GAME</b>, <b>GRAPHICS</b>, and <b>CONTROLS</b> active; Audio placeholder for a future pass).
/// Decoupled from <see cref="GameSettings"/> and <see cref="GraphicsSettings"/> persistence:
/// receives values via <see cref="SetGameValues"/>, <see cref="SetGraphicsValues"/>, and
/// <see cref="BindInputBindings"/> and emits change/reset/back events.
/// </summary>
public sealed partial class SettingsOverlay : CanvasLayer
{
    public enum SettingsCategory
    {
        Game = 0,
        Graphics = 1,
        Controls = 2
    }

    private Control _root = null!;
    private ImperialChromePanel _panel = null!;
    private Button _gameTabBtn = null!;
    private Button _graphicsTabBtn = null!;
    private Button _controlsTabBtn = null!;
    private Control _gamePane = null!;
    private Control _graphicsPane = null!;
    private ControlsInputPane _controlsPane = null!;
    private SettingsCategory _activeCategory = SettingsCategory.Game;
    private InputBindings _inputBindings = new();
    private bool _persistInputBindings = true;

    private LineEdit _callsignEdit = null!;
    private readonly Button[] _radarModeButtons = new Button[2];
    private readonly Button[] _dropBracketsButtons = new Button[2];
    private readonly Button[] _killCamButtons = new Button[2];
    private readonly Button[] _weatherModeButtons = new Button[6];
    private Label _weatherTelemetryLabel = null!;

    private readonly Button[] _vfxResButtons = new Button[3];
    private readonly Button[] _volSampleButtons = new Button[4];
    private readonly Button[] _sdfgiButtons = new Button[3];
    private readonly Button[] _terrainQualityButtons = new Button[3];
    private readonly Button[] _cloudsButtons = new Button[2];
    private readonly Button[] _displayModeButtons = new Button[2];

    private string _callsign = GameSettings.DefaultCallsign;
    private TacticalRadarMode _radarMode = TacticalRadarMode.PlayerRelative;
    private bool _showDropBrackets = true;
    private bool _killShotCamEnabled = true;
    private WeatherMode _weatherMode = WeatherMode.LiveSion;
    private string _weatherSummary = "SION (SIO): --\u00b0C \u2022 --% CLOUD \u2022 -- m/s \u2022 Data: Open-Meteo / MeteoSwiss";
    private bool _suppressCallsignSignal;
    private bool _suppressCallsignCommit;
    private Button _resetBtn = null!;

    private VfxResolutionScale _vfxRes = VfxResolutionScale.Half;
    private VolumetricSamples _volSamples = VolumetricSamples.Medium;
    private SdfgiQuality _sdfgi = SdfgiQuality.Balanced;
    private bool _borderlessFullscreen = true;
    private bool _volumetricCloudsEnabled = true;
    private TerrainQuality _terrainQuality = TerrainQuality.High;
    private bool _built;

    public SettingsOverlay()
    {
        Layer = 22;
    }

    public event Action<string, TacticalRadarMode, bool, bool, WeatherMode>? GameChanged;
    public event Action<VfxResolutionScale, VolumetricSamples, SdfgiQuality, bool, bool, TerrainQuality>? GraphicsChanged;
    public event Action<SettingsCategory>? ResetDefaultsRequested;
    public event Action? BackRequested;

    public bool IsOpen => Visible;
    public SettingsCategory ActiveCategory => _activeCategory;
    public ControlsInputPane? ControlsPane => _controlsPane;
    public bool IsCapturingInput => Visible && _activeCategory == SettingsCategory.Controls && _controlsPane is { IsListeningForCapture: true };
    public bool IsTextInputFocused => Visible && (
        (_activeCategory == SettingsCategory.Game && _callsignEdit is not null && _callsignEdit.HasFocus()) ||
        (_activeCategory == SettingsCategory.Controls && _controlsPane is { IsSearchFocused: true }));
    internal Rect2 PanelRect => _panel is not null ? _panel.GetRect() : default;
    internal LineEdit? CallsignEdit => _callsignEdit;
    internal Button? ResetButton => _resetBtn;
    internal Control? GamePane => _gamePane;
    internal Control? GraphicsPane => _graphicsPane;

    public void BindInputBindings(InputBindings bindings, bool persistChanges)
    {
        _inputBindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
        _persistInputBindings = persistChanges;
        if (_built)
        {
            RebuildControlsPane();
        }
    }

    public bool TryHandleOverlayInput(InputEvent @event)
    {
        if (!Visible || !_built || _activeCategory != SettingsCategory.Controls)
        {
            return false;
        }
        return _controlsPane.HandleOverlayInput(@event);
    }

    public void ReleaseTextFocus()
    {
        _callsignEdit?.ReleaseFocus();
        _controlsPane?.ReleaseSearchFocus();
    }

    public override void _Ready()
    {
        BuildUi();
        SetSettingsVisible(false);
    }

    public void SetSettingsVisible(bool visible)
    {
        Visible = visible;
        if (_root is not null)
        {
            _root.Visible = visible;
        }
        if (!visible)
        {
            ReleaseTextFocus();
        }
    }

    public void SetGameValues(
        string callsign,
        TacticalRadarMode radarMode,
        bool showDropBrackets,
        bool killShotCamEnabled,
        WeatherMode weatherMode = WeatherMode.LiveSion)
    {
        _callsign = GameSettings.SanitizeCallsign(callsign);
        _radarMode = Enum.IsDefined(radarMode) ? radarMode : TacticalRadarMode.PlayerRelative;
        _showDropBrackets = showDropBrackets;
        _killShotCamEnabled = killShotCamEnabled;
        _weatherMode = Enum.IsDefined(weatherMode) ? weatherMode : WeatherMode.LiveSion;
        if (_built)
        {
            if (_callsignEdit is not null && !_callsignEdit.HasFocus() && !string.Equals(_callsignEdit.Text, _callsign, StringComparison.Ordinal))
            {
                _suppressCallsignSignal = true;
                _callsignEdit.Text = _callsign;
                _suppressCallsignSignal = false;
            }
            RefreshSelectionVisuals();
        }
    }

    public void SetWeatherTelemetrySummary(string summary)
    {
        _weatherSummary = string.IsNullOrWhiteSpace(summary)
            ? "SION (SIO): --\u00b0C \u2022 --% CLOUD \u2022 -- m/s \u2022 Data: Open-Meteo / MeteoSwiss"
            : summary;
        if (_weatherTelemetryLabel is not null)
        {
            _weatherTelemetryLabel.Text = _weatherSummary;
        }
    }

    public void SetGraphicsValues(
        VfxResolutionScale vfxRes,
        VolumetricSamples volSamples,
        SdfgiQuality sdfgi,
        bool borderlessFullscreen,
        bool volumetricCloudsEnabled = true,
        TerrainQuality terrainQuality = TerrainQuality.High)
    {
        _vfxRes = vfxRes;
        _volSamples = volSamples;
        _sdfgi = sdfgi;
        _borderlessFullscreen = borderlessFullscreen;
        _volumetricCloudsEnabled = volumetricCloudsEnabled;
        _terrainQuality = Enum.IsDefined(terrainQuality) ? terrainQuality : TerrainQuality.High;
        if (_built)
        {
            RefreshSelectionVisuals();
        }
    }

    private void BuildUi()
    {
        _root = new Control
        {
            Name = "SettingsOverlayRoot",
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        var scrim = new ColorRect
        {
            Color = ImperialChrome.ScrimCol,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        scrim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(scrim);

        _panel = ImperialChrome.CreatePanel(
            ImperialChrome.OrangeCol,
            cornerLen: 18f,
            borderPx: 2f,
            bgAlpha: 0.94f,
            padH: 22,
            padV: 20);
        _panel.Name = "SettingsPanel";
        _panel.AnchorLeft = 0.5f;
        _panel.AnchorRight = 0.5f;
        _panel.AnchorTop = 0.5f;
        _panel.AnchorBottom = 0.5f;
        _panel.OffsetLeft = -440f;
        _panel.OffsetRight = 440f;
        _panel.OffsetTop = -280f;
        _panel.OffsetBottom = 280f;
        _root.AddChild(_panel);

        var outerVbox = new VBoxContainer();
        outerVbox.AddThemeConstantOverride("separation", 12);
        _panel.AddChild(outerVbox);

        // Header
        var headerRow = new HBoxContainer();
        headerRow.AddThemeConstantOverride("separation", 12);
        outerVbox.AddChild(headerRow);

        var titleCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        titleCol.AddThemeConstantOverride("separation", 2);
        headerRow.AddChild(titleCol);
        titleCol.AddChild(ImperialChrome.CreateLabel("SYSTEM CONFIGURATION  •  SUBMENU", 11, ImperialChrome.GoldCol));
        titleCol.AddChild(ImperialChrome.CreateLabel("SETTINGS", 24, ImperialChrome.TextLight));

        var liveBadge = ImperialChrome.CreateLabel("LIVE APPLY  •  NO RESTART", 11, ImperialChrome.CyanCol, HorizontalAlignment.Right);
        liveBadge.VerticalAlignment = VerticalAlignment.Bottom;
        headerRow.AddChild(liveBadge);

        outerVbox.AddChild(ImperialChrome.MakeRule());

        // Main Split: Submenu Rail + Content Pane
        var split = new HBoxContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        split.AddThemeConstantOverride("separation", 18);
        outerVbox.AddChild(split);

        var navCol = new VBoxContainer
        {
            CustomMinimumSize = new Vector2(168f, 0f)
        };
        navCol.AddThemeConstantOverride("separation", 8);
        split.AddChild(navCol);

        navCol.AddChild(ImperialChrome.CreateLabel("CATEGORIES", 10, ImperialChrome.TextMuted));

        _gameTabBtn = ImperialChrome.CreateButton("GAME", ImperialChrome.CyanCol, 13, 38f);
        StyleSegmentedButton(_gameTabBtn, selected: true, ImperialChrome.CyanCol);
        _gameTabBtn.Pressed += () => SelectCategory(SettingsCategory.Game);
        navCol.AddChild(_gameTabBtn);

        _graphicsTabBtn = ImperialChrome.CreateButton("GRAPHICS", ImperialChrome.CyanCol, 13, 38f);
        StyleSegmentedButton(_graphicsTabBtn, selected: false, ImperialChrome.CyanCol);
        _graphicsTabBtn.Pressed += () => SelectCategory(SettingsCategory.Graphics);
        navCol.AddChild(_graphicsTabBtn);

        _controlsTabBtn = ImperialChrome.CreateButton("CONTROLS", ImperialChrome.CyanCol, 13, 38f);
        StyleSegmentedButton(_controlsTabBtn, selected: false, ImperialChrome.CyanCol);
        _controlsTabBtn.Pressed += () => SelectCategory(SettingsCategory.Controls);
        navCol.AddChild(_controlsTabBtn);

        var audioTabBtn = ImperialChrome.CreateButton("AUDIO  [SOON]", ImperialChrome.BorderCol, 12, 34f);
        audioTabBtn.Disabled = true;
        audioTabBtn.TooltipText = "Audio controls arrive in a future pass";
        navCol.AddChild(audioTabBtn);

        var vSep = new VSeparator();
        vSep.AddThemeStyleboxOverride("separator", new StyleBoxLine
        {
            Color = new Color(ImperialChrome.BorderCol.R, ImperialChrome.BorderCol.G, ImperialChrome.BorderCol.B, 0.75f),
            Thickness = 1,
            Vertical = true
        });
        split.AddChild(vSep);

        BuildGamePane(split);
        BuildGraphicsPane(split);

        _controlsPane = new ControlsInputPane(_inputBindings, _persistInputBindings)
        {
            Visible = false
        };
        split.AddChild(_controlsPane);

        outerVbox.AddChild(ImperialChrome.MakeRule());

        // Footer
        var footerRow = new HBoxContainer();
        footerRow.AddThemeConstantOverride("separation", 10);
        outerVbox.AddChild(footerRow);

        _resetBtn = ImperialChrome.CreateButton("RESET DEFAULTS", ImperialChrome.GoldCol, 13, 36f);
        _resetBtn.CustomMinimumSize = new Vector2(180f, 36f);
        _resetBtn.Pressed += OnResetDefaultsPressed;
        footerRow.AddChild(_resetBtn);

        footerRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });

        var backBtn = ImperialChrome.CreateButton("BACK  [ESC]", ImperialChrome.OrangeCol, 13, 36f);
        backBtn.CustomMinimumSize = new Vector2(160f, 36f);
        backBtn.Pressed += () =>
        {
            ReleaseTextFocus();
            BackRequested?.Invoke();
        };
        footerRow.AddChild(backBtn);

        _built = true;
        if (_callsignEdit is not null)
        {
            _suppressCallsignSignal = true;
            _callsignEdit.Text = _callsign;
            _suppressCallsignSignal = false;
        }
        RefreshSelectionVisuals();
        SelectCategory(_activeCategory);
    }

    private void BuildGamePane(HBoxContainer split)
    {
        _gamePane = new VBoxContainer
        {
            Name = "GameSettingsPane",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        ((VBoxContainer)_gamePane).AddThemeConstantOverride("separation", 14);
        split.AddChild(_gamePane);

        _gamePane.AddChild(ImperialChrome.CreateLabel("GAME  •  PILOT IDENTITY, HUD & CAMERA", 14, ImperialChrome.CyanCol));

        // 1. Pilot Callsign
        var callBlock = new VBoxContainer();
        callBlock.AddThemeConstantOverride("separation", 4);
        _gamePane.AddChild(callBlock);

        var callRow = new HBoxContainer();
        callRow.AddThemeConstantOverride("separation", 12);
        callBlock.AddChild(callRow);

        var callLbl = ImperialChrome.CreateLabel("PILOT CALLSIGN", 12, ImperialChrome.TextLight);
        callLbl.CustomMinimumSize = new Vector2(228f, 0f);
        callLbl.VerticalAlignment = VerticalAlignment.Center;
        callRow.AddChild(callLbl);

        _callsignEdit = new LineEdit
        {
            Name = "GameCallsignEdit",
            Text = _callsign,
            MaxLength = GameSettings.MaxCallsignLength,
            PlaceholderText = GameSettings.DefaultCallsign,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 32f)
        };
        ImperialChrome.StyleLineEdit(_callsignEdit, ImperialChrome.CyanCol, 13);
        _callsignEdit.TextChanged += OnCallsignTextChanged;
        _callsignEdit.TextSubmitted += txt => CommitCallsignEdit(txt, releaseFocus: true);
        _callsignEdit.FocusExited += () => CommitCallsignEdit(_callsignEdit.Text, releaseFocus: false);
        callRow.AddChild(_callsignEdit);

        callBlock.AddChild(ImperialChrome.CreateLabel(
            "Pilot identity persisted across Solo, Server Browser & Multiplayer (max 24 chars)",
            10,
            ImperialChrome.TextMuted));

        // 2. Tactical Radar Orientation
        AddSettingRow(
            _gamePane,
            "TACTICAL RADAR",
            "Player-Relative centers on your rig (heading-up, 400m); North-Up fixes arena orientation",
            new[]
            {
                ("Player-Relative", (Action)(() => OnGameOptionSelected(radarMode: TacticalRadarMode.PlayerRelative))),
                ("North-Up", (Action)(() => OnGameOptionSelected(radarMode: TacticalRadarMode.NorthUp)))
            },
            _radarModeButtons);

        // 3. Drop / Salvage HUD Brackets
        AddSettingRow(
            _gamePane,
            "DROP / SALVAGE BRACKETS",
            "On-screen 3D salvage brackets & reticle-hover inspect tags within 160m",
            new[]
            {
                ("On", (Action)(() => OnGameOptionSelected(showDropBrackets: true))),
                ("Off", (Action)(() => OnGameOptionSelected(showDropBrackets: false)))
            },
            _dropBracketsButtons);

        // 4. Kill-Shot Cam (Solo)
        AddSettingRow(
            _gamePane,
            "KILL-SHOT CAM (SOLO)",
            "Slow-motion cinematic orbit on safe kills (cancels instantly on input or danger)",
            new[]
            {
                ("On", (Action)(() => OnGameOptionSelected(killShotCamEnabled: true))),
                ("Off", (Action)(() => OnGameOptionSelected(killShotCamEnabled: false)))
            },
            _killCamButtons);

        // 5. Sion Weather Mode (Ruling 3A)
        AddSettingRow(
            _gamePane,
            "SION WEATHER",
            "Live mirrors real Sion (Valais) weather & UTC sun/moon clock; presets force fixed tactical weather",
            new[]
            {
                ("Live", (Action)(() => OnGameOptionSelected(weatherMode: WeatherMode.LiveSion))),
                ("Clear", (Action)(() => OnGameOptionSelected(weatherMode: WeatherMode.Clear))),
                ("Storm Break", (Action)(() => OnGameOptionSelected(weatherMode: WeatherMode.StormBreak))),
                ("Fog", (Action)(() => OnGameOptionSelected(weatherMode: WeatherMode.OvercastFog))),
                ("Rain", (Action)(() => OnGameOptionSelected(weatherMode: WeatherMode.RainStorm))),
                ("Snow", (Action)(() => OnGameOptionSelected(weatherMode: WeatherMode.SnowSquall)))
            },
            _weatherModeButtons);

        _weatherTelemetryLabel = ImperialChrome.CreateLabel(_weatherSummary, 10, ImperialChrome.CyanCol);
        _gamePane.AddChild(_weatherTelemetryLabel);
    }

    private void BuildGraphicsPane(HBoxContainer split)
    {
        _graphicsPane = new VBoxContainer
        {
            Name = "GraphicsSettingsPane",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            Visible = false
        };
        ((VBoxContainer)_graphicsPane).AddThemeConstantOverride("separation", 9);
        split.AddChild(_graphicsPane);

        _graphicsPane.AddChild(ImperialChrome.CreateLabel("GRAPHICS  •  VOLUMETRICS, TERRAIN, GI & DISPLAY", 14, ImperialChrome.CyanCol));

        // 1. VFX / Fog Resolution
        AddSettingRow(
            _graphicsPane,
            "VFX / FOG RESOLUTION",
            "Compute resolution for raymarched smoke, fireballs & plumes (Full = 1:1 native)",
            new[]
            {
                ("Half (0.5x)", (Action)(() => OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.Half))),
                ("High (0.75x)", (Action)(() => OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.ThreeQuarter))),
                ("Full (1.0x)", (Action)(() => OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.Full)))
            },
            _vfxResButtons);

        // 2. Volumetric Sample Count
        AddSettingRow(
            _graphicsPane,
            "VOLUMETRIC SAMPLE COUNT",
            "Raymarch step budget per pixel (higher = smoother volume density & gradients)",
            new[]
            {
                ("Low (8)", (Action)(() => OnGraphicsOptionSelected(volSamples: VolumetricSamples.Low))),
                ("Medium (10)", (Action)(() => OnGraphicsOptionSelected(volSamples: VolumetricSamples.Medium))),
                ("High (16)", (Action)(() => OnGraphicsOptionSelected(volSamples: VolumetricSamples.High))),
                ("Ultra (24)", (Action)(() => OnGraphicsOptionSelected(volSamples: VolumetricSamples.Ultra)))
            },
            _volSampleButtons);

        // 3. Global Illumination (SDFGI)
        AddSettingRow(
            _graphicsPane,
            "GLOBAL ILLUMINATION (SDFGI)",
            "Signed-distance multi-bounce sky & terrain indirect lighting",
            new[]
            {
                ("Off", (Action)(() => OnGraphicsOptionSelected(sdfgi: SdfgiQuality.Off))),
                ("Balanced", (Action)(() => OnGraphicsOptionSelected(sdfgi: SdfgiQuality.Balanced))),
                ("High", (Action)(() => OnGraphicsOptionSelected(sdfgi: SdfgiQuality.High)))
            },
            _sdfgiButtons);

        // 4. Terrain & Foliage Quality
        AddSettingRow(
            _graphicsPane,
            "TERRAIN & FOLIAGE",
            "PBR displacement, parallax crevices, LEADR/SGGX Alps & Valais ground cover density",
            new[]
            {
                ("Medium", (Action)(() => OnGraphicsOptionSelected(terrainQuality: TerrainQuality.Medium))),
                ("High", (Action)(() => OnGraphicsOptionSelected(terrainQuality: TerrainQuality.High))),
                ("Ultra", (Action)(() => OnGraphicsOptionSelected(terrainQuality: TerrainQuality.Ultra)))
            },
            _terrainQualityButtons);

        // 5. 3D Volumetric Clouds
        AddSettingRow(
            _graphicsPane,
            "3D CLOUDS",
            "Planet-curved Nubis volumetric Alpine cloudscape & crepuscular godrays",
            new[]
            {
                ("On", (Action)(() => OnGraphicsOptionSelected(volumetricCloudsEnabled: true))),
                ("Off", (Action)(() => OnGraphicsOptionSelected(volumetricCloudsEnabled: false)))
            },
            _cloudsButtons);

        // 6. Display Mode
        AddSettingRow(
            _graphicsPane,
            "DISPLAY MODE",
            "Window presentation mode (also toggleable anytime via Alt+Enter or F11)",
            new[]
            {
                ("Borderless Fullscreen", (Action)(() => OnGraphicsOptionSelected(borderlessFullscreen: true))),
                ("Windowed", (Action)(() => OnGraphicsOptionSelected(borderlessFullscreen: false)))
            },
            _displayModeButtons);
    }

    private void RebuildControlsPane()
    {
        if (_controlsPane is null) return;
        var parent = _controlsPane.GetParent();
        int idx = _controlsPane.GetIndex();
        parent.RemoveChild(_controlsPane);
        _controlsPane.QueueFree();

        _controlsPane = new ControlsInputPane(_inputBindings, _persistInputBindings)
        {
            Visible = _activeCategory == SettingsCategory.Controls
        };
        parent.AddChild(_controlsPane);
        parent.MoveChild(_controlsPane, idx);
    }

    private static void AddSettingRow(
        Control parent,
        string labelText,
        string hintText,
        (string Text, Action OnSelect)[] options,
        Button[] targetButtons)
    {
        var block = new VBoxContainer();
        block.AddThemeConstantOverride("separation", 4);
        parent.AddChild(block);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        block.AddChild(row);

        var lbl = ImperialChrome.CreateLabel(labelText, 12, ImperialChrome.TextLight);
        lbl.CustomMinimumSize = new Vector2(228f, 0f);
        lbl.VerticalAlignment = VerticalAlignment.Center;
        row.AddChild(lbl);

        var btnGroup = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        btnGroup.AddThemeConstantOverride("separation", 6);
        row.AddChild(btnGroup);

        for (int i = 0; i < options.Length; i++)
        {
            var (text, onSelect) = options[i];
            var btn = ImperialChrome.CreateButton(text, ImperialChrome.CyanCol, 12, 32f);
            btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            btn.Pressed += onSelect;
            btnGroup.AddChild(btn);
            targetButtons[i] = btn;
        }

        var hint = ImperialChrome.CreateLabel(hintText, 10, ImperialChrome.TextMuted);
        block.AddChild(hint);
    }

    public void SelectCategory(SettingsCategory category)
    {
        if (_activeCategory != category)
        {
            ReleaseTextFocus();
        }
        _activeCategory = category;
        if (!_built)
        {
            return;
        }

        _gamePane.Visible = category == SettingsCategory.Game;
        _graphicsPane.Visible = category == SettingsCategory.Graphics;
        _controlsPane.Visible = category == SettingsCategory.Controls;
        StyleSegmentedButton(_gameTabBtn, category == SettingsCategory.Game, ImperialChrome.CyanCol);
        StyleSegmentedButton(_graphicsTabBtn, category == SettingsCategory.Graphics, ImperialChrome.CyanCol);
        StyleSegmentedButton(_controlsTabBtn, category == SettingsCategory.Controls, ImperialChrome.CyanCol);

        if (category == SettingsCategory.Controls)
        {
            _panel.OffsetLeft = -560f;
            _panel.OffsetRight = 560f;
            _panel.OffsetTop = -310f;
            _panel.OffsetBottom = 310f;
        }
        else
        {
            _panel.OffsetLeft = -460f;
            _panel.OffsetRight = 460f;
            _panel.OffsetTop = -342f;
            _panel.OffsetBottom = 342f;
        }
    }

    internal void TriggerResetDefaultsForTest() => OnResetDefaultsPressed();

    private void OnResetDefaultsPressed()
    {
        if (_activeCategory == SettingsCategory.Controls)
        {
            _controlsPane.ResetDefaultsWithStatus();
            return;
        }

        if (_activeCategory == SettingsCategory.Game)
        {
            _suppressCallsignCommit = true;
            try
            {
                ReleaseTextFocus();
            }
            finally
            {
                _suppressCallsignCommit = false;
            }
        }

        ResetDefaultsRequested?.Invoke(_activeCategory);

        if (_activeCategory == SettingsCategory.Game && _callsignEdit is not null && !_callsignEdit.HasFocus() &&
            !string.Equals(_callsignEdit.Text, _callsign, StringComparison.Ordinal))
        {
            _suppressCallsignSignal = true;
            _callsignEdit.Text = _callsign;
            _suppressCallsignSignal = false;
        }
    }

    private void OnCallsignTextChanged(string rawText)
    {
        if (_suppressCallsignSignal || _suppressCallsignCommit)
        {
            return;
        }
        OnGameOptionSelected(callsign: GameSettings.SanitizeCallsign(rawText));
    }

    private void CommitCallsignEdit(string rawText, bool releaseFocus)
    {
        if (_suppressCallsignCommit)
        {
            return;
        }
        string sanitized = GameSettings.SanitizeCallsign(rawText);
        if (_callsignEdit is not null && !string.Equals(_callsignEdit.Text, sanitized, StringComparison.Ordinal))
        {
            _suppressCallsignSignal = true;
            _callsignEdit.Text = sanitized;
            _suppressCallsignSignal = false;
        }
        if (releaseFocus)
        {
            _callsignEdit?.ReleaseFocus();
        }
        OnGameOptionSelected(callsign: sanitized);
    }

    private void OnGameOptionSelected(
        string? callsign = null,
        TacticalRadarMode? radarMode = null,
        bool? showDropBrackets = null,
        bool? killShotCamEnabled = null,
        WeatherMode? weatherMode = null)
    {
        string nextCallsign = callsign is not null ? GameSettings.SanitizeCallsign(callsign) : _callsign;
        TacticalRadarMode nextRadar = radarMode ?? _radarMode;
        bool nextDropBrackets = showDropBrackets ?? _showDropBrackets;
        bool nextKillCam = killShotCamEnabled ?? _killShotCamEnabled;
        WeatherMode nextWeather = weatherMode ?? _weatherMode;

        if (string.Equals(nextCallsign, _callsign, StringComparison.Ordinal)
            && nextRadar == _radarMode
            && nextDropBrackets == _showDropBrackets
            && nextKillCam == _killShotCamEnabled
            && nextWeather == _weatherMode)
        {
            return;
        }

        _callsign = nextCallsign;
        _radarMode = nextRadar;
        _showDropBrackets = nextDropBrackets;
        _killShotCamEnabled = nextKillCam;
        _weatherMode = nextWeather;
        RefreshSelectionVisuals();
        GameChanged?.Invoke(_callsign, _radarMode, _showDropBrackets, _killShotCamEnabled, _weatherMode);
    }

    private void OnGraphicsOptionSelected(
        VfxResolutionScale? vfxRes = null,
        VolumetricSamples? volSamples = null,
        SdfgiQuality? sdfgi = null,
        bool? borderlessFullscreen = null,
        bool? volumetricCloudsEnabled = null,
        TerrainQuality? terrainQuality = null)
    {
        VfxResolutionScale nextRes = vfxRes ?? _vfxRes;
        VolumetricSamples nextSamples = volSamples ?? _volSamples;
        SdfgiQuality nextSdfgi = sdfgi ?? _sdfgi;
        bool nextFullscreen = borderlessFullscreen ?? _borderlessFullscreen;
        bool nextClouds = volumetricCloudsEnabled ?? _volumetricCloudsEnabled;
        TerrainQuality nextTerrain = terrainQuality ?? _terrainQuality;

        if (nextRes == _vfxRes
            && nextSamples == _volSamples
            && nextSdfgi == _sdfgi
            && nextFullscreen == _borderlessFullscreen
            && nextClouds == _volumetricCloudsEnabled
            && nextTerrain == _terrainQuality)
        {
            return;
        }

        _vfxRes = nextRes;
        _volSamples = nextSamples;
        _sdfgi = nextSdfgi;
        _borderlessFullscreen = nextFullscreen;
        _volumetricCloudsEnabled = nextClouds;
        _terrainQuality = nextTerrain;
        RefreshSelectionVisuals();
        GraphicsChanged?.Invoke(_vfxRes, _volSamples, _sdfgi, _borderlessFullscreen, _volumetricCloudsEnabled, _terrainQuality);
    }

    private void RefreshSelectionVisuals()
    {
        StyleSegmentedButton(_radarModeButtons[0], _radarMode == TacticalRadarMode.PlayerRelative, ImperialChrome.CyanCol);
        StyleSegmentedButton(_radarModeButtons[1], _radarMode == TacticalRadarMode.NorthUp, ImperialChrome.OrangeCol);
        StyleSegmentedButton(_dropBracketsButtons[0], _showDropBrackets, ImperialChrome.CyanCol);
        StyleSegmentedButton(_dropBracketsButtons[1], !_showDropBrackets, ImperialChrome.OrangeCol);
        StyleSegmentedButton(_killCamButtons[0], _killShotCamEnabled, ImperialChrome.CyanCol);
        StyleSegmentedButton(_killCamButtons[1], !_killShotCamEnabled, ImperialChrome.OrangeCol);
        StyleSegmentedButton(_weatherModeButtons[0], _weatherMode == WeatherMode.LiveSion, ImperialChrome.CyanCol);
        StyleSegmentedButton(_weatherModeButtons[1], _weatherMode == WeatherMode.Clear, ImperialChrome.GoldCol);
        StyleSegmentedButton(_weatherModeButtons[2], _weatherMode == WeatherMode.StormBreak, ImperialChrome.OrangeCol);
        StyleSegmentedButton(_weatherModeButtons[3], _weatherMode == WeatherMode.OvercastFog, ImperialChrome.OliveCol);
        StyleSegmentedButton(_weatherModeButtons[4], _weatherMode == WeatherMode.RainStorm, ImperialChrome.CyanCol);
        StyleSegmentedButton(_weatherModeButtons[5], _weatherMode == WeatherMode.SnowSquall, ImperialChrome.CyanCol);

        for (int i = 0; i < _vfxResButtons.Length; i++)
        {
            StyleSegmentedButton(_vfxResButtons[i], i == (int)_vfxRes, ImperialChrome.CyanCol);
        }
        for (int i = 0; i < _volSampleButtons.Length; i++)
        {
            StyleSegmentedButton(_volSampleButtons[i], i == (int)_volSamples, ImperialChrome.CyanCol);
        }
        for (int i = 0; i < _sdfgiButtons.Length; i++)
        {
            StyleSegmentedButton(_sdfgiButtons[i], i == (int)_sdfgi, ImperialChrome.OliveCol);
        }
        for (int i = 0; i < _terrainQualityButtons.Length; i++)
        {
            StyleSegmentedButton(_terrainQualityButtons[i], i == (int)_terrainQuality, ImperialChrome.CyanCol);
        }
        StyleSegmentedButton(_cloudsButtons[0], _volumetricCloudsEnabled, ImperialChrome.CyanCol);
        StyleSegmentedButton(_cloudsButtons[1], !_volumetricCloudsEnabled, ImperialChrome.OrangeCol);
        StyleSegmentedButton(_displayModeButtons[0], _borderlessFullscreen, ImperialChrome.OrangeCol);
        StyleSegmentedButton(_displayModeButtons[1], !_borderlessFullscreen, ImperialChrome.OrangeCol);
    }

    private static void StyleSegmentedButton(Button btn, bool selected, Color accentColor)
    {
        if (selected)
        {
            btn.AddThemeFontSizeOverride("font_size", 12);
            btn.AddThemeColorOverride("font_color", Colors.White);
            btn.AddThemeColorOverride("font_hover_color", Colors.White);
            btn.AddThemeColorOverride("font_pressed_color", accentColor);

            var activeBox = MakeSegmentBox(
                new Color(accentColor.R * 0.24f + ImperialChrome.BgPressed.R * 0.76f,
                          accentColor.G * 0.24f + ImperialChrome.BgPressed.G * 0.76f,
                          accentColor.B * 0.24f + ImperialChrome.BgPressed.B * 0.76f,
                          1f),
                accentColor,
                borderW: 2);
            btn.AddThemeStyleboxOverride("normal", activeBox);
            btn.AddThemeStyleboxOverride("hover", activeBox);
            btn.AddThemeStyleboxOverride("pressed", activeBox);
            btn.AddThemeStyleboxOverride("focus", activeBox);
        }
        else
        {
            btn.AddThemeFontSizeOverride("font_size", 12);
            btn.AddThemeColorOverride("font_color", ImperialChrome.TextMuted);
            btn.AddThemeColorOverride("font_hover_color", ImperialChrome.TextLight);
            btn.AddThemeColorOverride("font_pressed_color", accentColor);

            var normal = MakeSegmentBox(ImperialChrome.BgInner, ImperialChrome.BorderCol, borderW: 1);
            var hover = MakeSegmentBox(ImperialChrome.BgHover, new Color(accentColor.R, accentColor.G, accentColor.B, 0.75f), borderW: 1);
            var pressed = MakeSegmentBox(ImperialChrome.BgPressed, accentColor, borderW: 2);
            btn.AddThemeStyleboxOverride("normal", normal);
            btn.AddThemeStyleboxOverride("hover", hover);
            btn.AddThemeStyleboxOverride("pressed", pressed);
            btn.AddThemeStyleboxOverride("focus", hover);
        }
    }

    private static StyleBoxFlat MakeSegmentBox(Color bg, Color border, int borderW)
    {
        var box = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 5,
            ContentMarginBottom = 5
        };
        box.SetBorderWidthAll(borderW);
        return box;
    }
}
