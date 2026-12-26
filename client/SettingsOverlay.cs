using System;
using GameCult.Thing.Contract;
using Godot;
using MessagePack;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.ThingBridge;

namespace RustToDust.Client;

/// <summary>
/// Industrial Imperial Settings overlay with left-rail submenu navigation
/// (<b>GAME</b>, <b>GRAPHICS</b>, and <b>CONTROLS</b> active; Audio placeholder for a future pass) —
/// rendered via Thing 2 (<c>thing-ffi</c>) on the shared <see cref="ThingUiLayer"/> <see cref="HbGpuCanvas"/>.
/// </summary>
public sealed partial class SettingsOverlay : Godot.Node
{
    public enum SettingsCategory
    {
        Game = 0,
        Graphics = 1,
        Controls = 2
    }

    public static readonly string SettingsSurfaceKey = ThingKeys.SurfaceKey(ThingUiLayer.DefaultProviderId, "settings");

    private ThingUiLayer? _thingUi;
    private bool _visible;
    private SettingsCategory _activeCategory = SettingsCategory.Game;
    private InputBindings _inputBindings = new();
    private bool _persistInputBindings = true;
    private ControlsInputPane _controlsPane = null!;
    private Rect2 _lastEmbedRect;

    private string _callsign = GameSettings.DefaultCallsign;
    private TacticalRadarMode _radarMode = TacticalRadarMode.PlayerRelative;
    private bool _showDropBrackets = true;
    private bool _killShotCamEnabled = true;
    private WeatherMode _weatherMode = WeatherMode.LiveSion;
    private string _weatherSummary = SionLiveWeatherProvider.DefaultSummaryText;
    private bool _suppressCallsignCommit;

    private VfxResolutionScale _vfxRes = VfxResolutionScale.Half;
    private VolumetricSamples _volSamples = VolumetricSamples.Medium;
    private bool _borderlessFullscreen = true;
    private bool _volumetricCloudsEnabled = true;
    private TerrainQuality _terrainQuality = TerrainQuality.High;
    private GeometryDetail _geometryDetail = GeometryDetail.High;
    private bool _physicsDebrisGarnish = GraphicsSettings.DefaultPhysicsDebrisGarnish;

    public event Action<string, TacticalRadarMode, bool, bool, WeatherMode>? GameChanged;
    public event Action<VfxResolutionScale, VolumetricSamples, bool, bool, TerrainQuality, GeometryDetail, bool>? GraphicsChanged;
    public event Action<SettingsCategory>? ResetDefaultsRequested;
    public event Action? BackRequested;

    public bool IsOpen => _visible;
    public SettingsCategory ActiveCategory => _activeCategory;
    public ControlsInputPane? ControlsPane => _controlsPane;
    public bool IsCapturingInput => _visible && _activeCategory == SettingsCategory.Controls && _controlsPane is { IsListeningForCapture: true };
    public bool IsTextInputFocused => _visible && (_thingUi?.IsSurfaceTextInputFocused(SettingsSurfaceKey) ?? false);

    public string Callsign
    {
        get
        {
            if (_thingUi is not null &&
                _thingUi.IsSurfaceTextInputFocused(SettingsSurfaceKey) &&
                string.Equals(_thingUi.FocusedInputNodeId, "settings_callsign", StringComparison.Ordinal))
            {
                return GameSettings.SanitizeCallsign(_thingUi.LiveImeText);
            }
            return GameSettings.SanitizeCallsign(_callsign);
        }
    }

    internal Rect2 PanelRect => _thingUi?.GetPanelBoundsHint(SettingsSurfaceKey) ?? default;

    public override void _Ready()
    {
        if (_controlsPane is null)
        {
            MountControlsPane();
        }
    }

    public override void _ExitTree()
    {
        if (_controlsPane is not null)
        {
            _controlsPane.StateChanged -= OnControlsPaneStateChanged;
            _controlsPane.Dispose();
        }
    }

    public override void _Process(double delta)
    {
        if (!_visible || _activeCategory != SettingsCategory.Controls || _controlsPane is null)
        {
            return;
        }

        _controlsPane.Tick((float)delta);

        // Live incremental search filter while typing inside ctrl_search
        if (_thingUi is not null &&
            _thingUi.IsSurfaceTextInputFocused(SettingsSurfaceKey) &&
            string.Equals(_thingUi.FocusedInputNodeId, "ctrl_search", StringComparison.Ordinal))
        {
            string liveSearch = _thingUi.LiveImeText.Trim();
            if (!string.Equals(liveSearch, _controlsPane.SearchQuery, StringComparison.Ordinal))
            {
                _controlsPane.SetSearchText(liveSearch);
            }
        }
    }

    public void BindThingUi(ThingUiLayer thingUi)
    {
        _thingUi = thingUi ?? throw new ArgumentNullException(nameof(thingUi));
        if (_controlsPane is null)
        {
            MountControlsPane();
        }

        _thingUi.RegisterSchema(SettingsSurfaceBuilder.StateSchema, SettingsSurfaceBuilder.StateMembers);
        _thingUi.RegisterSurface(
            SettingsSurfaceBuilder.BuildSurface(ThingUiLayer.DefaultProviderId),
            HandleSettingsCommand,
            OnSettingsTextBlurred,
            OnSettingsEmbed,
            OnSettingsEmbedPointerInput);

        PushSettingsState();
        if (_visible)
        {
            _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, SettingsSurfaceKey, isModal: true);
        }
    }

    public void BindInputBindings(InputBindings bindings, bool persistChanges)
    {
        _inputBindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
        _persistInputBindings = persistChanges;
        MountControlsPane();
        PushSettingsState();
    }

    private void MountControlsPane()
    {
        if (_controlsPane is not null)
        {
            _controlsPane.StateChanged -= OnControlsPaneStateChanged;
            _controlsPane.Dispose();
        }
        _controlsPane = new ControlsInputPane(_inputBindings, _persistInputBindings);
        _controlsPane.StateChanged += OnControlsPaneStateChanged;
    }

    private void OnControlsPaneStateChanged()
    {
        PushSettingsState();
        _thingUi?.MarkDirty();
    }

    public bool TryHandleOverlayInput(InputEvent @event)
    {
        if (!_visible || _activeCategory != SettingsCategory.Controls || _controlsPane is null)
        {
            return false;
        }

        FindCaptureActionButtonRects(out Rect2 cancelRect, out Rect2 unbindRect);
        return _controlsPane.HandleOverlayInput(@event, cancelRect, unbindRect);
    }

    public void ReleaseTextFocus()
    {
        _thingUi?.ClearFocus();
    }

    public void SetSettingsVisible(bool visible)
    {
        _visible = visible;
        if (!visible)
        {
            _thingUi?.ClearSurface(SettingsSurfaceKey);
            return;
        }

        PushSettingsState();
        _thingUi?.ShowSurface(ThingUiLayer.DefaultProviderId, SettingsSurfaceKey, isModal: true);
    }

    public void SetGameValues(
        string callsign,
        TacticalRadarMode radarMode,
        bool showDropBrackets,
        bool killShotCamEnabled,
        WeatherMode weatherMode = WeatherMode.LiveSion)
    {
        string sanitized = GameSettings.SanitizeCallsign(callsign);
        bool editingCallsign = _thingUi is not null &&
            _thingUi.IsSurfaceTextInputFocused(SettingsSurfaceKey) &&
            string.Equals(_thingUi.FocusedInputNodeId, "settings_callsign", StringComparison.Ordinal);

        if (!editingCallsign || _suppressCallsignCommit)
        {
            _callsign = sanitized;
        }
        _radarMode = Enum.IsDefined(radarMode) ? radarMode : TacticalRadarMode.PlayerRelative;
        _showDropBrackets = showDropBrackets;
        _killShotCamEnabled = killShotCamEnabled;
        _weatherMode = Enum.IsDefined(weatherMode) ? weatherMode : WeatherMode.LiveSion;
        PushSettingsState();
    }

    public void SetWeatherTelemetrySummary(string summary)
    {
        _weatherSummary = string.IsNullOrWhiteSpace(summary)
            ? SionLiveWeatherProvider.DefaultSummaryText
            : summary;
        PushSettingsState();
    }

    public void SetGraphicsValues(
        VfxResolutionScale vfxRes,
        VolumetricSamples volSamples,
        bool borderlessFullscreen,
        bool volumetricCloudsEnabled = true,
        TerrainQuality terrainQuality = TerrainQuality.High,
        GeometryDetail geometryDetail = GeometryDetail.High,
        bool physicsDebrisGarnish = true)
    {
        _vfxRes = vfxRes;
        _volSamples = volSamples;
        _borderlessFullscreen = borderlessFullscreen;
        _volumetricCloudsEnabled = volumetricCloudsEnabled;
        _terrainQuality = Enum.IsDefined(terrainQuality) ? terrainQuality : TerrainQuality.High;
        _geometryDetail = Enum.IsDefined(geometryDetail) ? geometryDetail : GeometryDetail.High;
        _physicsDebrisGarnish = physicsDebrisGarnish;
        PushSettingsState();
    }

    public void SelectCategory(SettingsCategory category)
    {
        if (_activeCategory != category)
        {
            ReleaseTextFocus();
        }
        _activeCategory = category;
        PushSettingsState();
        if (_visible)
        {
            _thingUi?.PumpNow();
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

        if (_activeCategory == SettingsCategory.Game)
        {
            _thingUi?.ResetActiveSurfaceDrafts();
        }
    }

    private void PushSettingsState()
    {
        if (_thingUi is null)
        {
            return;
        }

        var snap = new SettingsStateSnapshot
        {
            ActiveCategoryIndex = (int)_activeCategory,
            Callsign = _callsign,
            RadarMode = _radarMode,
            ShowDropBrackets = _showDropBrackets,
            KillShotCamEnabled = _killShotCamEnabled,
            WeatherMode = _weatherMode,
            WeatherSummary = _weatherSummary,
            VfxRes = _vfxRes,
            VolSamples = _volSamples,
            TerrainQuality = _terrainQuality,
            GeometryDetail = _geometryDetail,
            VolumetricCloudsEnabled = _volumetricCloudsEnabled,
            BorderlessFullscreen = _borderlessFullscreen,
            PhysicsDebrisGarnish = _physicsDebrisGarnish,
            ControlsCategoryFilter = _controlsPane?.ActiveCategoryFilter ?? -1,
            ControlsInputMode = (int)(_controlsPane?.InputMode ?? ControlsInputMode.KeyboardMouse),
            ControlsSearchQuery = _controlsPane?.SearchQuery ?? string.Empty,
            ControlsStatusText = _controlsPane?.StatusText ?? string.Empty,
            ControlsStatusColorKind = _controlsPane?.StatusColorKind ?? 0,
            ControlsListening = _controlsPane?.IsListeningForCapture ?? false,
            UnassignedCount = _controlsPane?.UnassignedActionCount ?? 0,
            UnassignedTitle = _controlsPane?.GetUnassignedSummaryText() ?? string.Empty,
            UnassignedSummary = _controlsPane?.GetUnassignedSummaryText() ?? string.Empty,
            OverflowText = _controlsPane?.GetOverflowUnassignedText() ?? string.Empty,
            GetChip = idx =>
            {
                string chipTxt = string.Empty;
                bool hasChip = _controlsPane is not null && _controlsPane.TryGetUnassignedChip(idx, out chipTxt);
                return (hasChip, chipTxt);
            }
        };

        _thingUi.AdmitStateArray(
            ThingUiLayer.DefaultProviderId,
            SettingsSurfaceBuilder.StateSchema,
            SettingsSurfaceBuilder.StateKey,
            (ref MessagePackWriter w) => SettingsSurfaceBuilder.WriteStateArray(ref w, snap));
    }

    private void OnSettingsEmbed(string slotKind, string slotId, Rect2 embedRect, HbGpuCanvas canvas, uint clipMin, uint clipMax)
    {
        if (string.Equals(slotKind, SettingsSurfaceBuilder.ControlsDiagramSlotKind, StringComparison.Ordinal) &&
            string.Equals(slotId, SettingsSurfaceBuilder.ControlsDiagramSlotId, StringComparison.Ordinal) &&
            _activeCategory == SettingsCategory.Controls)
        {
            _lastEmbedRect = embedRect;
            _controlsPane?.RenderEmbed(embedRect, canvas, clipMin, clipMax);
        }
    }

    private bool OnSettingsEmbedPointerInput(InputEvent @event)
    {
        if (!_visible || _activeCategory != SettingsCategory.Controls || _controlsPane is null)
        {
            return false;
        }
        if (_thingUi is not null &&
            _thingUi.TryGetLastEmbedRect(SettingsSurfaceBuilder.ControlsDiagramSlotKind, SettingsSurfaceBuilder.ControlsDiagramSlotId, out Rect2 embedRect))
        {
            _lastEmbedRect = embedRect;
        }
        return _controlsPane.HandleDiagramPointerInput(@event, _lastEmbedRect);
    }

    private void FindCaptureActionButtonRects(out Rect2 cancelRect, out Rect2 unbindRect)
    {
        cancelRect = default;
        unbindRect = default;
        if (_thingUi is null)
        {
            return;
        }

        float cutoffY = _lastEmbedRect.Size.Y > 1f ? _lastEmbedRect.Position.Y : 400f;
        ThingRgba redBorder = ImperialThingPalette.ToThingRgba(ImperialThingPalette.WithAlpha(ImperialThingPalette.RedCol, 170));
        ThingRgba orangeBorder = ImperialThingPalette.ToThingRgba(ImperialThingPalette.WithAlpha(ImperialThingPalette.OrangeCol, 170));

        ThingCmd[] cmds = _thingUi.LastFrame.Commands;
        for (int i = 0; i < cmds.Length; i++)
        {
            ref readonly ThingCmd c = ref cmds[i];
            if (c.Kind != ThingNative.CmdStrokeRect || c.Y >= cutoffY || c.H > 32f)
            {
                continue;
            }
            if (ColorsEqual(c.Color, redBorder))
            {
                unbindRect = new Rect2(c.X, c.Y, c.W, c.H);
            }
            else if (ColorsEqual(c.Color, orangeBorder))
            {
                cancelRect = new Rect2(c.X, c.Y, c.W, c.H);
            }
        }
    }

    private static bool ColorsEqual(ThingRgba a, ThingRgba b) =>
        a.R == b.R && a.G == b.G && a.B == b.B && a.A == b.A;

    private void OnSettingsTextBlurred(string nodeId, string text)
    {
        string raw = text ?? string.Empty;
        if (string.Equals(nodeId, "settings_callsign", StringComparison.Ordinal))
        {
            if (_suppressCallsignCommit)
            {
                return;
            }
            string sanitized = GameSettings.SanitizeCallsign(raw);
            bool draftDiverged = !string.Equals(raw, sanitized, StringComparison.Ordinal);
            OnGameOptionSelected(callsign: sanitized);
            if (draftDiverged)
            {
                _thingUi?.ResetActiveSurfaceDrafts();
            }
        }
        else if (string.Equals(nodeId, "ctrl_search", StringComparison.Ordinal))
        {
            _controlsPane?.SetSearchText(raw);
        }
    }

    private CommandResult HandleSettingsCommand(CommandInvocation inv)
    {
        if (TryGetCapturedText(inv, "settings_callsign", out string? rawCallsign) && !_suppressCallsignCommit)
        {
            OnGameOptionSelected(callsign: GameSettings.SanitizeCallsign(rawCallsign));
        }
        if (TryGetCapturedText(inv, "ctrl_search", out string? rawSearch))
        {
            _controlsPane?.SetSearchText(rawSearch ?? string.Empty);
        }

        switch (inv.Command)
        {
            case "st_tab_game":
                SelectCategory(SettingsCategory.Game);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "st_tab_graphics":
                SelectCategory(SettingsCategory.Graphics);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "st_tab_controls":
                SelectCategory(SettingsCategory.Controls);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "st_submit_callsign":
                PushSettingsState();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "st_radar_rel": OnGameOptionSelected(radarMode: TacticalRadarMode.PlayerRelative); break;
            case "st_radar_north": OnGameOptionSelected(radarMode: TacticalRadarMode.NorthUp); break;
            case "st_drops_on": OnGameOptionSelected(showDropBrackets: true); break;
            case "st_drops_off": OnGameOptionSelected(showDropBrackets: false); break;
            case "st_killcam_on": OnGameOptionSelected(killShotCamEnabled: true); break;
            case "st_killcam_off": OnGameOptionSelected(killShotCamEnabled: false); break;
            case "st_weather_live": OnGameOptionSelected(weatherMode: WeatherMode.LiveSion); break;
            case "st_weather_clear": OnGameOptionSelected(weatherMode: WeatherMode.Clear); break;
            case "st_weather_storm": OnGameOptionSelected(weatherMode: WeatherMode.StormBreak); break;
            case "st_weather_fog": OnGameOptionSelected(weatherMode: WeatherMode.OvercastFog); break;
            case "st_weather_rain": OnGameOptionSelected(weatherMode: WeatherMode.RainStorm); break;
            case "st_weather_snow": OnGameOptionSelected(weatherMode: WeatherMode.SnowSquall); break;

            case "st_vfx_half": OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.Half); break;
            case "st_vfx_high": OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.ThreeQuarter); break;
            case "st_vfx_full": OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.Full); break;
            case "st_vol_low": OnGraphicsOptionSelected(volSamples: VolumetricSamples.Low); break;
            case "st_vol_med": OnGraphicsOptionSelected(volSamples: VolumetricSamples.Medium); break;
            case "st_vol_high": OnGraphicsOptionSelected(volSamples: VolumetricSamples.High); break;
            case "st_vol_ultra": OnGraphicsOptionSelected(volSamples: VolumetricSamples.Ultra); break;
            case "st_ter_med": OnGraphicsOptionSelected(terrainQuality: TerrainQuality.Medium); break;
            case "st_ter_high": OnGraphicsOptionSelected(terrainQuality: TerrainQuality.High); break;
            case "st_ter_ultra": OnGraphicsOptionSelected(terrainQuality: TerrainQuality.Ultra); break;
            case "st_geom_low": OnGraphicsOptionSelected(geometryDetail: GeometryDetail.Low); break;
            case "st_geom_med": OnGraphicsOptionSelected(geometryDetail: GeometryDetail.Medium); break;
            case "st_geom_high": OnGraphicsOptionSelected(geometryDetail: GeometryDetail.High); break;
            case "st_geom_ultra": OnGraphicsOptionSelected(geometryDetail: GeometryDetail.Ultra); break;
            case "st_clouds_on": OnGraphicsOptionSelected(volumetricCloudsEnabled: true); break;
            case "st_clouds_off": OnGraphicsOptionSelected(volumetricCloudsEnabled: false); break;
            case "st_disp_fs": OnGraphicsOptionSelected(borderlessFullscreen: true); break;
            case "st_disp_win": OnGraphicsOptionSelected(borderlessFullscreen: false); break;
            case "st_debris_on": OnGraphicsOptionSelected(physicsDebrisGarnish: true); break;
            case "st_debris_off": OnGraphicsOptionSelected(physicsDebrisGarnish: false); break;

            case "ctrl_mode_kbm": _controlsPane?.SetInputMode(ControlsInputMode.KeyboardMouse); break;
            case "ctrl_mode_pad": _controlsPane?.SetInputMode(ControlsInputMode.Gamepad); break;
            case "ctrl_cat_all": _controlsPane?.SelectCategoryFilter(-1); break;
            case "ctrl_cat_move": _controlsPane?.SelectCategoryFilter((int)InputActionCategory.Movement); break;
            case "ctrl_cat_weap": _controlsPane?.SelectCategoryFilter((int)InputActionCategory.Weapons); break;
            case "ctrl_cat_targ": _controlsPane?.SelectCategoryFilter((int)InputActionCategory.Targeting); break;
            case "ctrl_cat_sys": _controlsPane?.SelectCategoryFilter((int)InputActionCategory.System); break;
            case "ctrl_submit_search": break;
            case "ctrl_unbind": _controlsPane?.UnbindActiveCapture(); break;
            case "ctrl_cancel_capture": _controlsPane?.CancelCapture("Rebind cancelled."); break;
            case "ctrl_chip_0": _controlsPane?.ActivateUnassignedChip(0); break;
            case "ctrl_chip_1": _controlsPane?.ActivateUnassignedChip(1); break;
            case "ctrl_chip_2": _controlsPane?.ActivateUnassignedChip(2); break;
            case "ctrl_chip_3": _controlsPane?.ActivateUnassignedChip(3); break;
            case "ctrl_chip_4": _controlsPane?.ActivateUnassignedChip(4); break;
            case "ctrl_chip_5": _controlsPane?.ActivateUnassignedChip(5); break;
            case "ctrl_chip_6": _controlsPane?.ActivateUnassignedChip(6); break;

            case "settings_reset":
                OnResetDefaultsPressed();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "settings_back":
                BackRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
        }

        return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);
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
        PushSettingsState();
        GameChanged?.Invoke(_callsign, _radarMode, _showDropBrackets, _killShotCamEnabled, _weatherMode);
    }

    private void OnGraphicsOptionSelected(
        VfxResolutionScale? vfxRes = null,
        VolumetricSamples? volSamples = null,
        bool? borderlessFullscreen = null,
        bool? volumetricCloudsEnabled = null,
        TerrainQuality? terrainQuality = null,
        GeometryDetail? geometryDetail = null,
        bool? physicsDebrisGarnish = null)
    {
        VfxResolutionScale nextRes = vfxRes ?? _vfxRes;
        VolumetricSamples nextSamples = volSamples ?? _volSamples;
        bool nextFullscreen = borderlessFullscreen ?? _borderlessFullscreen;
        bool nextClouds = volumetricCloudsEnabled ?? _volumetricCloudsEnabled;
        TerrainQuality nextTerrain = terrainQuality ?? _terrainQuality;
        GeometryDetail nextGeometry = geometryDetail ?? _geometryDetail;
        bool nextDebris = physicsDebrisGarnish ?? _physicsDebrisGarnish;

        if (nextRes == _vfxRes
            && nextSamples == _volSamples
            && nextFullscreen == _borderlessFullscreen
            && nextClouds == _volumetricCloudsEnabled
            && nextTerrain == _terrainQuality
            && nextGeometry == _geometryDetail
            && nextDebris == _physicsDebrisGarnish)
        {
            return;
        }

        _vfxRes = nextRes;
        _volSamples = nextSamples;
        _borderlessFullscreen = nextFullscreen;
        _volumetricCloudsEnabled = nextClouds;
        _terrainQuality = nextTerrain;
        _geometryDetail = nextGeometry;
        _physicsDebrisGarnish = nextDebris;
        PushSettingsState();
        GraphicsChanged?.Invoke(_vfxRes, _volSamples, _borderlessFullscreen, _volumetricCloudsEnabled, _terrainQuality, _geometryDetail, _physicsDebrisGarnish);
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
}
