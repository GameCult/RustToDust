using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;
using Godot;
using MessagePack;
using RustToDust.Core;
using RustToDust.ThingBridge;
using ThingNode = GameCult.Thing.Contract.Node;
using static RustToDust.ThingBridge.ThingUiBuilder;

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

    private const string SettingsStateSchema = "rtd.settings.state.v1";
    private const string SettingsStateKey = "rtd:state:settings";
    private const string ControlsDiagramSlotKind = "rtd.controls_diagram";
    private const string ControlsDiagramSlotId = "ansi104";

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
    private string _weatherSummary = "SION (SIO): --\u00b0C \u2022 --% CLOUD \u2022 -- m/s \u2022 Data: Open-Meteo / MeteoSwiss";
    private bool _suppressCallsignCommit;

    private VfxResolutionScale _vfxRes = VfxResolutionScale.Half;
    private VolumetricSamples _volSamples = VolumetricSamples.Medium;
    private SdfgiQuality _sdfgi = SdfgiQuality.Balanced;
    private bool _borderlessFullscreen = true;
    private bool _volumetricCloudsEnabled = true;
    private TerrainQuality _terrainQuality = TerrainQuality.High;

    public event Action<string, TacticalRadarMode, bool, bool, WeatherMode>? GameChanged;
    public event Action<VfxResolutionScale, VolumetricSamples, SdfgiQuality, bool, bool, TerrainQuality>? GraphicsChanged;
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

        _thingUi.RegisterSchema(
            SettingsStateSchema,
            // Category tabs (6)
            "show_game", "not_game",
            "show_graphics", "not_graphics",
            "show_controls", "not_controls",
            // Game pane (21)
            "callsign",
            "radar_rel", "radar_north",
            "drops_on", "drops_off",
            "killcam_on", "killcam_off",
            "w_live", "w_live_off",
            "w_clear", "w_clear_off",
            "w_storm", "w_storm_off",
            "w_fog", "w_fog_off",
            "w_rain", "w_rain_off",
            "w_snow", "w_snow_off",
            "weather_summary",
            // Graphics pane (30)
            "vfx_half", "vfx_half_off",
            "vfx_high", "vfx_high_off",
            "vfx_full", "vfx_full_off",
            "vol_low", "vol_low_off",
            "vol_med", "vol_med_off",
            "vol_high", "vol_high_off",
            "vol_ultra", "vol_ultra_off",
            "sdfgi_off_on", "sdfgi_off_off",
            "sdfgi_bal", "sdfgi_bal_off",
            "sdfgi_high", "sdfgi_high_off",
            "ter_med", "ter_med_off",
            "ter_high", "ter_high_off",
            "ter_ultra", "ter_ultra_off",
            "clouds_on", "clouds_off",
            "disp_fs", "disp_win",
            // Controls pane (37)
            "ctrl_cat_all", "ctrl_cat_all_off",
            "ctrl_cat_move", "ctrl_cat_move_off",
            "ctrl_cat_weap", "ctrl_cat_weap_off",
            "ctrl_cat_targ", "ctrl_cat_targ_off",
            "ctrl_cat_sys", "ctrl_cat_sys_off",
            "ctrl_search",
            "ctrl_status",
            "ctrl_st_muted", "ctrl_st_cyan", "ctrl_st_gold", "ctrl_st_red",
            "ctrl_listening",
            "ctrl_has_unassigned", "ctrl_no_unassigned",
            "ctrl_unassigned_title", "ctrl_unassigned_summary",
            "ctrl_chip0_vis", "ctrl_chip0_txt",
            "ctrl_chip1_vis", "ctrl_chip1_txt",
            "ctrl_chip2_vis", "ctrl_chip2_txt",
            "ctrl_chip3_vis", "ctrl_chip3_txt",
            "ctrl_chip4_vis", "ctrl_chip4_txt",
            "ctrl_chip5_vis", "ctrl_chip5_txt",
            "ctrl_chip6_vis", "ctrl_chip6_txt",
            "ctrl_more_vis", "ctrl_more_txt");

        _thingUi.RegisterSurface(
            BuildSettingsSurface(),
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
            ? "SION (SIO): --\u00b0C \u2022 --% CLOUD \u2022 -- m/s \u2022 Data: Open-Meteo / MeteoSwiss"
            : summary;
        PushSettingsState();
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

        int catFilter = _controlsPane?.ActiveCategoryFilter ?? -1;
        string search = _controlsPane?.SearchQuery ?? string.Empty;
        string ctrlStatus = _controlsPane?.StatusText ?? string.Empty;
        int stColor = _controlsPane?.StatusColorKind ?? 0;
        bool listening = _controlsPane?.IsListeningForCapture ?? false;
        int unassignedCount = _controlsPane?.UnassignedActionCount ?? 0;
        string unassignedTitle = _controlsPane?.GetUnassignedSummaryText() ?? "STATUS:";
        string unassignedSummary = _controlsPane?.GetUnassignedSummaryText() ?? string.Empty;
        string overflowTxt = _controlsPane?.GetOverflowUnassignedText() ?? string.Empty;

        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, SettingsStateSchema, SettingsStateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(94);
            // Category tabs (6)
            w.Write(_activeCategory == SettingsCategory.Game);
            w.Write(_activeCategory != SettingsCategory.Game);
            w.Write(_activeCategory == SettingsCategory.Graphics);
            w.Write(_activeCategory != SettingsCategory.Graphics);
            w.Write(_activeCategory == SettingsCategory.Controls);
            w.Write(_activeCategory != SettingsCategory.Controls);

            // Game pane (21)
            w.Write(_callsign);
            w.Write(_radarMode == TacticalRadarMode.PlayerRelative);
            w.Write(_radarMode == TacticalRadarMode.NorthUp);
            w.Write(_showDropBrackets);
            w.Write(!_showDropBrackets);
            w.Write(_killShotCamEnabled);
            w.Write(!_killShotCamEnabled);
            w.Write(_weatherMode == WeatherMode.LiveSion);
            w.Write(_weatherMode != WeatherMode.LiveSion);
            w.Write(_weatherMode == WeatherMode.Clear);
            w.Write(_weatherMode != WeatherMode.Clear);
            w.Write(_weatherMode == WeatherMode.StormBreak);
            w.Write(_weatherMode != WeatherMode.StormBreak);
            w.Write(_weatherMode == WeatherMode.OvercastFog);
            w.Write(_weatherMode != WeatherMode.OvercastFog);
            w.Write(_weatherMode == WeatherMode.RainStorm);
            w.Write(_weatherMode != WeatherMode.RainStorm);
            w.Write(_weatherMode == WeatherMode.SnowSquall);
            w.Write(_weatherMode != WeatherMode.SnowSquall);
            w.Write(_weatherSummary);

            // Graphics pane (30)
            w.Write(_vfxRes == VfxResolutionScale.Half);
            w.Write(_vfxRes != VfxResolutionScale.Half);
            w.Write(_vfxRes == VfxResolutionScale.ThreeQuarter);
            w.Write(_vfxRes != VfxResolutionScale.ThreeQuarter);
            w.Write(_vfxRes == VfxResolutionScale.Full);
            w.Write(_vfxRes != VfxResolutionScale.Full);
            w.Write(_volSamples == VolumetricSamples.Low);
            w.Write(_volSamples != VolumetricSamples.Low);
            w.Write(_volSamples == VolumetricSamples.Medium);
            w.Write(_volSamples != VolumetricSamples.Medium);
            w.Write(_volSamples == VolumetricSamples.High);
            w.Write(_volSamples != VolumetricSamples.High);
            w.Write(_volSamples == VolumetricSamples.Ultra);
            w.Write(_volSamples != VolumetricSamples.Ultra);
            w.Write(_sdfgi == SdfgiQuality.Off);
            w.Write(_sdfgi != SdfgiQuality.Off);
            w.Write(_sdfgi == SdfgiQuality.Balanced);
            w.Write(_sdfgi != SdfgiQuality.Balanced);
            w.Write(_sdfgi == SdfgiQuality.High);
            w.Write(_sdfgi != SdfgiQuality.High);
            w.Write(_terrainQuality == TerrainQuality.Medium);
            w.Write(_terrainQuality != TerrainQuality.Medium);
            w.Write(_terrainQuality == TerrainQuality.High);
            w.Write(_terrainQuality != TerrainQuality.High);
            w.Write(_terrainQuality == TerrainQuality.Ultra);
            w.Write(_terrainQuality != TerrainQuality.Ultra);
            w.Write(_volumetricCloudsEnabled);
            w.Write(!_volumetricCloudsEnabled);
            w.Write(_borderlessFullscreen);
            w.Write(!_borderlessFullscreen);

            // Controls pane (37)
            w.Write(catFilter == -1);
            w.Write(catFilter != -1);
            w.Write(catFilter == (int)InputActionCategory.Movement);
            w.Write(catFilter != (int)InputActionCategory.Movement);
            w.Write(catFilter == (int)InputActionCategory.Weapons);
            w.Write(catFilter != (int)InputActionCategory.Weapons);
            w.Write(catFilter == (int)InputActionCategory.Targeting);
            w.Write(catFilter != (int)InputActionCategory.Targeting);
            w.Write(catFilter == (int)InputActionCategory.System);
            w.Write(catFilter != (int)InputActionCategory.System);
            w.Write(search);
            w.Write(ctrlStatus);
            w.Write(stColor == 0);
            w.Write(stColor == 1);
            w.Write(stColor == 2);
            w.Write(stColor == 3);
            w.Write(listening);
            w.Write(unassignedCount > 0);
            w.Write(unassignedCount == 0);
            w.Write(unassignedTitle);
            w.Write(unassignedSummary);

            for (int i = 0; i < ControlsInputPane.MaxUnassignedChips; i++)
            {
                string chipTxt = string.Empty;
                bool hasChip = _controlsPane is not null && _controlsPane.TryGetUnassignedChip(i, out chipTxt);
                w.Write(hasChip);
                w.Write(hasChip ? chipTxt : string.Empty);
            }

            w.Write(unassignedCount > ControlsInputPane.MaxUnassignedChips);
            w.Write(overflowTxt);
        });
    }

    private void OnSettingsEmbed(string slotKind, string slotId, Rect2 embedRect, HbGpuCanvas canvas, uint clipMin, uint clipMax)
    {
        if (string.Equals(slotKind, ControlsDiagramSlotKind, StringComparison.Ordinal) &&
            string.Equals(slotId, ControlsDiagramSlotId, StringComparison.Ordinal) &&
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
        if (_thingUi is not null && _thingUi.TryGetLastEmbedRect(ControlsDiagramSlotKind, ControlsDiagramSlotId, out Rect2 embedRect))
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
            case "st_sdfgi_off": OnGraphicsOptionSelected(sdfgi: SdfgiQuality.Off); break;
            case "st_sdfgi_bal": OnGraphicsOptionSelected(sdfgi: SdfgiQuality.Balanced); break;
            case "st_sdfgi_high": OnGraphicsOptionSelected(sdfgi: SdfgiQuality.High); break;
            case "st_ter_med": OnGraphicsOptionSelected(terrainQuality: TerrainQuality.Medium); break;
            case "st_ter_high": OnGraphicsOptionSelected(terrainQuality: TerrainQuality.High); break;
            case "st_ter_ultra": OnGraphicsOptionSelected(terrainQuality: TerrainQuality.Ultra); break;
            case "st_clouds_on": OnGraphicsOptionSelected(volumetricCloudsEnabled: true); break;
            case "st_clouds_off": OnGraphicsOptionSelected(volumetricCloudsEnabled: false); break;
            case "st_disp_fs": OnGraphicsOptionSelected(borderlessFullscreen: true); break;
            case "st_disp_win": OnGraphicsOptionSelected(borderlessFullscreen: false); break;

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
        PushSettingsState();
        GraphicsChanged?.Invoke(_vfxRes, _volSamples, _sdfgi, _borderlessFullscreen, _volumetricCloudsEnabled, _terrainQuality);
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

    private static ThingNode SettingRow(
        string id,
        string labelText,
        string hintText,
        ThingNode[] buttons)
    {
        var btnGroup = new BoxNode(
            Common($"{id}_btns"),
            MakeStyle(direction: new DirectionRow(), gapX: 6.0, grow: 1.0, shrink: 1.0, basis: Px(0.0), alignItems: new ItemAlignCenter()),
            EmptyPaint,
            new RoleGroup(),
            buttons);

        var row = Row($"{id}_row", new ThingNode[]
        {
            FixedLabel($"{id}_lbl", labelText, 228.0, "body_sm"),
            btnGroup
        }, gap: 12.0);

        return Col(id, new ThingNode[]
        {
            row,
            Label($"{id}_hint", hintText, "caption_muted")
        }, gap: 4.0);
    }

    public static SurfaceDocument BuildSettingsSurface()
    {
        var st = new StateRef(ThingUiLayer.DefaultProviderId, SettingsStateSchema, SettingsStateKey);

        var headerRow = Row("st_hdr_row", new ThingNode[]
        {
            Col("st_title_col", new ThingNode[]
            {
                Label("st_sub", "SYSTEM CONFIGURATION  •  SUBMENU", "caption_gold"),
                Label("st_title", "SETTINGS", "heading_xl")
            }, gap: 2.0, grow: 1.0, shrink: 1.0, basis: Px(0.0)),
            Label("st_live_badge", "LIVE APPLY  •  NO RESTART", "caption_cyan")
        }, gap: 12.0, alignItems: new ItemAlignEnd());

        var navCol = Col("st_nav_col", new ThingNode[]
        {
            Label("st_cat_hdr", "CATEGORIES", "caption_muted"),
            SegmentedButton("st_btn_game", "GAME", "st_tab_game", ImperialThingPalette.CyanCol, StateBindBool(st, "show_game"), StateBindBool(st, "not_game"), minHeight: 38.0, activeTextStyle: "button_active", inactiveTextStyle: "button_muted", grow: 0.0),
            SegmentedButton("st_btn_gfx", "GRAPHICS", "st_tab_graphics", ImperialThingPalette.CyanCol, StateBindBool(st, "show_graphics"), StateBindBool(st, "not_graphics"), minHeight: 38.0, activeTextStyle: "button_active", inactiveTextStyle: "button_muted", grow: 0.0),
            SegmentedButton("st_btn_ctrl", "CONTROLS", "st_tab_controls", ImperialThingPalette.CyanCol, StateBindBool(st, "show_controls"), StateBindBool(st, "not_controls"), minHeight: 38.0, activeTextStyle: "button_active", inactiveTextStyle: "button_muted", grow: 0.0),
            ImperialButton("st_btn_audio", "AUDIO  [SOON]", "st_tab_audio", ImperialThingPalette.BorderCol, minHeight: 34.0, textStyle: "button_muted", enabled: AlwaysHidden)
        }, gap: 8.0, width: Px(168.0), minWidth: Px(168.0), shrink: 0.0);

        var vSep = new BoxNode(
            Common("st_vsep"),
            MakeStyle(width: Px(1.0), shrink: 0.0),
            new Paint(ImperialThingPalette.WithAlpha(ImperialThingPalette.BorderCol, 192), null, 0.0),
            new RoleGroup(),
            Array.Empty<ThingNode>());

        // 1. GAME PANE
        var gamePane = Col("st_game_pane", new ThingNode[]
        {
            Label("st_game_hdr", "GAME  •  PILOT IDENTITY, HUD & CAMERA", "heading_cyan_md"),
            Col("st_call_block", new ThingNode[]
            {
                Row("st_call_row", new ThingNode[]
                {
                    FixedLabel("st_call_lbl", "PILOT CALLSIGN", 228.0, "body_sm"),
                    TextInputField("settings_callsign", GameSettings.DefaultCallsign, StateBindText(st, "callsign"), "st_submit_callsign")
                }, gap: 12.0),
                Label("st_call_hint", "Pilot identity persisted across Solo, Server Browser & Multiplayer (max 24 chars)", "caption_muted")
            }, gap: 4.0),

            SettingRow("st_radar", "TACTICAL RADAR", "Player-Relative centers on your rig (heading-up, 400m); North-Up fixes arena orientation", new[]
            {
                SegmentedButton("st_btn_radar_rel", "Player-Relative", "st_radar_rel", ImperialThingPalette.CyanCol, StateBindBool(st, "radar_rel"), StateBindBool(st, "radar_north")),
                SegmentedButton("st_btn_radar_n", "North-Up", "st_radar_north", ImperialThingPalette.OrangeCol, StateBindBool(st, "radar_north"), StateBindBool(st, "radar_rel"))
            }),

            SettingRow("st_drops", "DROP / SALVAGE BRACKETS", "On-screen 3D salvage brackets & reticle-hover inspect tags within 160m", new[]
            {
                SegmentedButton("st_btn_drops_on", "On", "st_drops_on", ImperialThingPalette.CyanCol, StateBindBool(st, "drops_on"), StateBindBool(st, "drops_off")),
                SegmentedButton("st_btn_drops_off", "Off", "st_drops_off", ImperialThingPalette.OrangeCol, StateBindBool(st, "drops_off"), StateBindBool(st, "drops_on"))
            }),

            SettingRow("st_killcam", "KILL-SHOT CAM (SOLO)", "Slow-motion cinematic orbit on safe kills (cancels instantly on input or danger)", new[]
            {
                SegmentedButton("st_btn_kc_on", "On", "st_killcam_on", ImperialThingPalette.CyanCol, StateBindBool(st, "killcam_on"), StateBindBool(st, "killcam_off")),
                SegmentedButton("st_btn_kc_off", "Off", "st_killcam_off", ImperialThingPalette.OrangeCol, StateBindBool(st, "killcam_off"), StateBindBool(st, "killcam_on"))
            }),

            SettingRow("st_weather", "SION WEATHER", "Live mirrors real Sion (Valais) weather & UTC sun/moon clock; presets force fixed tactical weather", new[]
            {
                SegmentedButton("st_btn_w_live", "Live", "st_weather_live", ImperialThingPalette.CyanCol, StateBindBool(st, "w_live"), StateBindBool(st, "w_live_off")),
                SegmentedButton("st_btn_w_clear", "Clear", "st_weather_clear", ImperialThingPalette.GoldCol, StateBindBool(st, "w_clear"), StateBindBool(st, "w_clear_off")),
                SegmentedButton("st_btn_w_storm", "Storm Break", "st_weather_storm", ImperialThingPalette.OrangeCol, StateBindBool(st, "w_storm"), StateBindBool(st, "w_storm_off")),
                SegmentedButton("st_btn_w_fog", "Fog", "st_weather_fog", ImperialThingPalette.OliveCol, StateBindBool(st, "w_fog"), StateBindBool(st, "w_fog_off")),
                SegmentedButton("st_btn_w_rain", "Rain", "st_weather_rain", ImperialThingPalette.CyanCol, StateBindBool(st, "w_rain"), StateBindBool(st, "w_rain_off")),
                SegmentedButton("st_btn_w_snow", "Snow", "st_weather_snow", ImperialThingPalette.CyanCol, StateBindBool(st, "w_snow"), StateBindBool(st, "w_snow_off"))
            }),

            BoundLabel("st_weather_telem", st, "weather_summary", "caption_cyan_sm")
        }, gap: 14.0, width: Px(700.0), visible: StateBindBool(st, "show_game"));

        // 2. GRAPHICS PANE
        var graphicsPane = Col("st_graphics_pane", new ThingNode[]
        {
            Label("st_gfx_hdr", "GRAPHICS  •  VOLUMETRICS, TERRAIN, GI & DISPLAY", "heading_cyan_md"),

            SettingRow("st_vfx", "VFX / FOG RESOLUTION", "Compute resolution for raymarched smoke, fireballs & plumes (Full = 1:1 native)", new[]
            {
                SegmentedButton("st_btn_vfx_h", "Half (0.5x)", "st_vfx_half", ImperialThingPalette.CyanCol, StateBindBool(st, "vfx_half"), StateBindBool(st, "vfx_half_off")),
                SegmentedButton("st_btn_vfx_m", "High (0.75x)", "st_vfx_high", ImperialThingPalette.CyanCol, StateBindBool(st, "vfx_high"), StateBindBool(st, "vfx_high_off")),
                SegmentedButton("st_btn_vfx_f", "Full (1.0x)", "st_vfx_full", ImperialThingPalette.CyanCol, StateBindBool(st, "vfx_full"), StateBindBool(st, "vfx_full_off"))
            }),

            SettingRow("st_vol", "VOLUMETRIC SAMPLE COUNT", "Raymarch step budget per pixel (higher = smoother volume density & gradients)", new[]
            {
                SegmentedButton("st_btn_vol_l", "Low (8)", "st_vol_low", ImperialThingPalette.CyanCol, StateBindBool(st, "vol_low"), StateBindBool(st, "vol_low_off")),
                SegmentedButton("st_btn_vol_m", "Medium (10)", "st_vol_med", ImperialThingPalette.CyanCol, StateBindBool(st, "vol_med"), StateBindBool(st, "vol_med_off")),
                SegmentedButton("st_btn_vol_h", "High (16)", "st_vol_high", ImperialThingPalette.CyanCol, StateBindBool(st, "vol_high"), StateBindBool(st, "vol_high_off")),
                SegmentedButton("st_btn_vol_u", "Ultra (24)", "st_vol_ultra", ImperialThingPalette.CyanCol, StateBindBool(st, "vol_ultra"), StateBindBool(st, "vol_ultra_off"))
            }),

            SettingRow("st_sdfgi", "GLOBAL ILLUMINATION (SDFGI)", "Signed-distance multi-bounce sky & terrain indirect lighting", new[]
            {
                SegmentedButton("st_btn_gi_o", "Off", "st_sdfgi_off", ImperialThingPalette.OliveCol, StateBindBool(st, "sdfgi_off_on"), StateBindBool(st, "sdfgi_off_off")),
                SegmentedButton("st_btn_gi_b", "Balanced", "st_sdfgi_bal", ImperialThingPalette.OliveCol, StateBindBool(st, "sdfgi_bal"), StateBindBool(st, "sdfgi_bal_off")),
                SegmentedButton("st_btn_gi_h", "High", "st_sdfgi_high", ImperialThingPalette.OliveCol, StateBindBool(st, "sdfgi_high"), StateBindBool(st, "sdfgi_high_off"))
            }),

            SettingRow("st_terrain", "TERRAIN & FOLIAGE", "PBR displacement, parallax crevices, LEADR/SGGX Alps & Valais ground cover density", new[]
            {
                SegmentedButton("st_btn_ter_m", "Medium", "st_ter_med", ImperialThingPalette.CyanCol, StateBindBool(st, "ter_med"), StateBindBool(st, "ter_med_off")),
                SegmentedButton("st_btn_ter_h", "High", "st_ter_high", ImperialThingPalette.CyanCol, StateBindBool(st, "ter_high"), StateBindBool(st, "ter_high_off")),
                SegmentedButton("st_btn_ter_u", "Ultra", "st_ter_ultra", ImperialThingPalette.CyanCol, StateBindBool(st, "ter_ultra"), StateBindBool(st, "ter_ultra_off"))
            }),

            SettingRow("st_clouds", "3D CLOUDS", "Planet-curved Nubis volumetric Alpine cloudscape & crepuscular godrays", new[]
            {
                SegmentedButton("st_btn_cl_on", "On", "st_clouds_on", ImperialThingPalette.CyanCol, StateBindBool(st, "clouds_on"), StateBindBool(st, "clouds_off")),
                SegmentedButton("st_btn_cl_off", "Off", "st_clouds_off", ImperialThingPalette.OrangeCol, StateBindBool(st, "clouds_off"), StateBindBool(st, "clouds_on"))
            }),

            SettingRow("st_disp", "DISPLAY MODE", "Window presentation mode (also toggleable anytime via Alt+Enter or F11)", new[]
            {
                SegmentedButton("st_btn_disp_fs", "Borderless Fullscreen", "st_disp_fs", ImperialThingPalette.OrangeCol, StateBindBool(st, "disp_fs"), StateBindBool(st, "disp_win")),
                SegmentedButton("st_btn_disp_w", "Windowed", "st_disp_win", ImperialThingPalette.OrangeCol, StateBindBool(st, "disp_win"), StateBindBool(st, "disp_fs"))
            })
        }, gap: 9.0, width: Px(700.0), visible: StateBindBool(st, "show_graphics"));

        // 3. CONTROLS PANE (with EmbedNode for ANSI-104 Diagram)
        var ctrlFilterRow = Row("ctrl_top_row", new ThingNode[]
        {
            SegmentedButton("ctrl_btn_all", "ALL", "ctrl_cat_all", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_all"), StateBindBool(st, "ctrl_cat_all_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 74.0),
            SegmentedButton("ctrl_btn_move", "MOVE", "ctrl_cat_move", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_move"), StateBindBool(st, "ctrl_cat_move_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 74.0),
            SegmentedButton("ctrl_btn_weap", "WEAPONS", "ctrl_cat_weap", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_weap"), StateBindBool(st, "ctrl_cat_weap_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 78.0),
            SegmentedButton("ctrl_btn_targ", "TARGET", "ctrl_cat_targ", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_targ"), StateBindBool(st, "ctrl_cat_targ_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 74.0),
            SegmentedButton("ctrl_btn_sys", "SYSTEM", "ctrl_cat_sys", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_sys"), StateBindBool(st, "ctrl_cat_sys_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 74.0),
            new BoxNode(Common("ctrl_top_spacer"), MakeStyle(grow: 1.0), EmptyPaint, new RoleGroup(), Array.Empty<ThingNode>()),
            TextInputField("ctrl_search", "Search action or key...", StateBindText(st, "ctrl_search"), "ctrl_submit_search", minHeight: 24.0, width: 210.0)
        }, gap: 6.0);

        var ctrlStatusRow = Row("ctrl_status_row", new ThingNode[]
        {
            new BoxNode(
                Common("ctrl_status_box"),
                MakeStyle(direction: new DirectionRow(), grow: 1.0, shrink: 1.0, basis: Px(0.0), alignItems: new ItemAlignCenter()),
                EmptyPaint,
                new RoleGroup(),
                new ThingNode[]
                {
                    BoundLabel("ctrl_st_m", st, "ctrl_status", "caption", visible: StateBindBool(st, "ctrl_st_muted")),
                    BoundLabel("ctrl_st_c", st, "ctrl_status", "caption_cyan", visible: StateBindBool(st, "ctrl_st_cyan")),
                    BoundLabel("ctrl_st_g", st, "ctrl_status", "caption_gold", visible: StateBindBool(st, "ctrl_st_gold")),
                    BoundLabel("ctrl_st_r", st, "ctrl_status", "caption_red", visible: StateBindBool(st, "ctrl_st_red"))
                }),
            ImperialButton("ctrl_btn_unbind", "UNBIND", "ctrl_unbind", ImperialThingPalette.RedCol, minHeight: 24.0, textStyle: "button_xs", width: 74.0, visible: StateBindBool(st, "ctrl_listening")),
            ImperialButton("ctrl_btn_cancel", "CANCEL [ESC]", "ctrl_cancel_capture", ImperialThingPalette.OrangeCol, minHeight: 24.0, textStyle: "button_xs", width: 106.0, visible: StateBindBool(st, "ctrl_listening"))
        }, gap: 8.0);

        var unassignedChildren = new List<ThingNode>
        {
            Label("ctrl_un_ok_lbl", "STATUS:", "caption_olive", visible: StateBindBool(st, "ctrl_no_unassigned")),
            BoundLabel("ctrl_un_ok_sum", st, "ctrl_unassigned_summary", "caption", visible: StateBindBool(st, "ctrl_no_unassigned")),
            BoundLabel("ctrl_un_hdr", st, "ctrl_unassigned_title", "caption_gold", visible: StateBindBool(st, "ctrl_has_unassigned"))
        };
        for (int i = 0; i < ControlsInputPane.MaxUnassignedChips; i++)
        {
            unassignedChildren.Add(ImperialBoundButton(
                $"ctrl_chip_btn_{i}",
                st,
                $"ctrl_chip{i}_txt",
                $"ctrl_chip_{i}",
                ImperialThingPalette.GoldCol,
                minHeight: 24.0,
                textStyle: "button_xs",
                visible: StateBindBool(st, $"ctrl_chip{i}_vis")));
        }
        unassignedChildren.Add(BoundLabel("ctrl_un_more", st, "ctrl_more_txt", "caption", visible: StateBindBool(st, "ctrl_more_vis")));

        var unassignedRow = Row("ctrl_unassigned_row", unassignedChildren, gap: 6.0, minHeight: Px(24.0));

        var controlsPane = Col("st_controls_pane", new ThingNode[]
        {
            ctrlFilterRow,
            ctrlStatusRow,
            Embed("ctrl_diagram_embed", ControlsDiagramSlotKind, ControlsDiagramSlotId, width: 900.0, height: 310.0),
            unassignedRow
        }, gap: 8.0, width: Px(900.0), visible: StateBindBool(st, "show_controls"));

        var split = Row("st_split", new ThingNode[]
        {
            navCol,
            vSep,
            gamePane,
            graphicsPane,
            controlsPane
        }, gap: 18.0, alignItems: new ItemAlignStretch());

        var footerRow = Row("st_footer_row", new ThingNode[]
        {
            ImperialButton("st_btn_reset", "RESET DEFAULTS", "settings_reset", ImperialThingPalette.GoldCol, minHeight: 36.0, textStyle: "button_sm", width: 180.0),
            new BoxNode(Common("st_footer_spacer"), MakeStyle(grow: 1.0), EmptyPaint, new RoleGroup(), Array.Empty<ThingNode>()),
            ImperialButton("st_btn_back", "BACK  [ESC]", "settings_back", ImperialThingPalette.OrangeCol, minHeight: 36.0, textStyle: "button_sm", width: 160.0)
        }, gap: 10.0);

        var panel = ImperialPanel(
            "settings_panel",
            ImperialThingPalette.OrangeCol,
            new ThingNode[]
            {
                headerRow,
                Divider("st_div1"),
                split,
                Divider("st_div2"),
                footerRow
            },
            gap: 12.0,
            padH: 22.0,
            padV: 20.0,
            bgAlpha: 240,
            borderWidth: 2.0,
            cornerLen: 18.0);

        var scrim = Col(
            "settings_scrim",
            new ThingNode[] { panel },
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignCenter(),
            justifyContent: new ContentAlignCenter(),
            paint: new Paint(ImperialThingPalette.ScrimCol, null, 0.0),
            role: new RoleDialog());

        return new SurfaceDocument(
            ThingUiLayer.DefaultProviderId,
            "settings",
            version: 1,
            title: "Settings",
            root: scrim,
            commands: new[]
            {
                Cmd("st_tab_game", "settings_callsign", "ctrl_search"),
                Cmd("st_tab_graphics", "settings_callsign", "ctrl_search"),
                Cmd("st_tab_controls", "settings_callsign", "ctrl_search"),
                Cmd("st_tab_audio"),
                Cmd("st_submit_callsign", "settings_callsign"),
                Cmd("st_radar_rel"), Cmd("st_radar_north"),
                Cmd("st_drops_on"), Cmd("st_drops_off"),
                Cmd("st_killcam_on"), Cmd("st_killcam_off"),
                Cmd("st_weather_live"), Cmd("st_weather_clear"), Cmd("st_weather_storm"),
                Cmd("st_weather_fog"), Cmd("st_weather_rain"), Cmd("st_weather_snow"),
                Cmd("st_vfx_half"), Cmd("st_vfx_high"), Cmd("st_vfx_full"),
                Cmd("st_vol_low"), Cmd("st_vol_med"), Cmd("st_vol_high"), Cmd("st_vol_ultra"),
                Cmd("st_sdfgi_off"), Cmd("st_sdfgi_bal"), Cmd("st_sdfgi_high"),
                Cmd("st_ter_med"), Cmd("st_ter_high"), Cmd("st_ter_ultra"),
                Cmd("st_clouds_on"), Cmd("st_clouds_off"),
                Cmd("st_disp_fs"), Cmd("st_disp_win"),
                Cmd("ctrl_cat_all", "ctrl_search"),
                Cmd("ctrl_cat_move", "ctrl_search"),
                Cmd("ctrl_cat_weap", "ctrl_search"),
                Cmd("ctrl_cat_targ", "ctrl_search"),
                Cmd("ctrl_cat_sys", "ctrl_search"),
                Cmd("ctrl_submit_search", "ctrl_search"),
                Cmd("ctrl_unbind"),
                Cmd("ctrl_cancel_capture"),
                Cmd("ctrl_chip_0"), Cmd("ctrl_chip_1"), Cmd("ctrl_chip_2"),
                Cmd("ctrl_chip_3"), Cmd("ctrl_chip_4"), Cmd("ctrl_chip_5"), Cmd("ctrl_chip_6"),
                Cmd("settings_reset"),
                Cmd("settings_back", "settings_callsign")
            });
    }
}
