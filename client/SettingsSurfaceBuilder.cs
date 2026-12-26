using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;
using MessagePack;
using RustToDust.Core;
using RustToDust.ThingBridge;
using ThingNode = GameCult.Thing.Contract.Node;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Client;

public readonly struct SettingsStateSnapshot
{
    public required int ActiveCategoryIndex { get; init; }
    public required string Callsign { get; init; }
    public required TacticalRadarMode RadarMode { get; init; }
    public required bool ShowDropBrackets { get; init; }
    public required bool KillShotCamEnabled { get; init; }
    public required WeatherMode WeatherMode { get; init; }
    public required string WeatherSummary { get; init; }
    public required VfxResolutionScale VfxRes { get; init; }
    public required VolumetricSamples VolSamples { get; init; }
    public required TerrainQuality TerrainQuality { get; init; }
    public required GeometryDetail GeometryDetail { get; init; }
    public required bool VolumetricCloudsEnabled { get; init; }
    public required bool BorderlessFullscreen { get; init; }
    public bool PhysicsDebrisGarnish { get; init; }
    public required int ControlsCategoryFilter { get; init; }
    public int ControlsInputMode { get; init; }
    public required string ControlsSearchQuery { get; init; }
    public required string ControlsStatusText { get; init; }
    public required int ControlsStatusColorKind { get; init; }
    public required bool ControlsListening { get; init; }
    public required int UnassignedCount { get; init; }
    public required string UnassignedTitle { get; init; }
    public required string UnassignedSummary { get; init; }
    public required string OverflowText { get; init; }
    public required Func<int, (bool Visible, string Text)> GetChip { get; init; }
}

/// <summary>
/// Pure C# Thing 2 surface definition, schema member registry, and MessagePack state writer
/// for <see cref="SettingsOverlay"/> — shared directly between the Godot client and CPU tests.
/// </summary>
public static class SettingsSurfaceBuilder
{
    public const string DefaultProviderId = "rtd.ui";
    public const string StateSchema = "rtd.settings.state.v1";
    public const string StateKey = "rtd:state:settings";
    public const string ControlsDiagramSlotKind = "rtd.controls_diagram";
    public const string ControlsDiagramSlotId = "ansi104";
    public const int MaxUnassignedChips = 7;

    public static readonly string[] StateMembers =
    {
        // Category tabs (6)
        "show_game", "not_game",
        "show_graphics", "not_graphics",
        "show_controls", "not_controls",
        // Game pane (20)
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
        // Graphics pane (34)
        "vfx_half", "vfx_half_off",
        "vfx_high", "vfx_high_off",
        "vfx_full", "vfx_full_off",
        "vol_low", "vol_low_off",
        "vol_med", "vol_med_off",
        "vol_high", "vol_high_off",
        "vol_ultra", "vol_ultra_off",
        "ter_med", "ter_med_off",
        "ter_high", "ter_high_off",
        "ter_ultra", "ter_ultra_off",
        "geom_low", "geom_low_off",
        "geom_med", "geom_med_off",
        "geom_high", "geom_high_off",
        "geom_ultra", "geom_ultra_off",
        "clouds_on", "clouds_off",
        "disp_fs", "disp_win",
        "debris_on", "debris_off",
        // Controls pane (39)
        "ctrl_mode_kbm", "ctrl_mode_pad",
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
        "ctrl_more_vis", "ctrl_more_txt"
    };

    public static void WriteStateArray(ref MessagePackWriter w, in SettingsStateSnapshot s)
    {
        int written = 0;
        void WriteBool(ref MessagePackWriter writer, bool v) { writer.Write(v); written++; }
        void WriteStr(ref MessagePackWriter writer, string v) { writer.Write(v); written++; }

        w.WriteArrayHeader(StateMembers.Length);

        // Category tabs (6)
        WriteBool(ref w, s.ActiveCategoryIndex == 0);
        WriteBool(ref w, s.ActiveCategoryIndex != 0);
        WriteBool(ref w, s.ActiveCategoryIndex == 1);
        WriteBool(ref w, s.ActiveCategoryIndex != 1);
        WriteBool(ref w, s.ActiveCategoryIndex == 2);
        WriteBool(ref w, s.ActiveCategoryIndex != 2);

        // Game pane (20)
        WriteStr(ref w, s.Callsign);
        WriteBool(ref w, s.RadarMode == TacticalRadarMode.PlayerRelative);
        WriteBool(ref w, s.RadarMode == TacticalRadarMode.NorthUp);
        WriteBool(ref w, s.ShowDropBrackets);
        WriteBool(ref w, !s.ShowDropBrackets);
        WriteBool(ref w, s.KillShotCamEnabled);
        WriteBool(ref w, !s.KillShotCamEnabled);
        WriteBool(ref w, s.WeatherMode == WeatherMode.LiveSion);
        WriteBool(ref w, s.WeatherMode != WeatherMode.LiveSion);
        WriteBool(ref w, s.WeatherMode == WeatherMode.Clear);
        WriteBool(ref w, s.WeatherMode != WeatherMode.Clear);
        WriteBool(ref w, s.WeatherMode == WeatherMode.StormBreak);
        WriteBool(ref w, s.WeatherMode != WeatherMode.StormBreak);
        WriteBool(ref w, s.WeatherMode == WeatherMode.OvercastFog);
        WriteBool(ref w, s.WeatherMode != WeatherMode.OvercastFog);
        WriteBool(ref w, s.WeatherMode == WeatherMode.RainStorm);
        WriteBool(ref w, s.WeatherMode != WeatherMode.RainStorm);
        WriteBool(ref w, s.WeatherMode == WeatherMode.SnowSquall);
        WriteBool(ref w, s.WeatherMode != WeatherMode.SnowSquall);
        WriteStr(ref w, s.WeatherSummary);

        // Graphics pane (34)
        WriteBool(ref w, s.VfxRes == VfxResolutionScale.Half);
        WriteBool(ref w, s.VfxRes != VfxResolutionScale.Half);
        WriteBool(ref w, s.VfxRes == VfxResolutionScale.ThreeQuarter);
        WriteBool(ref w, s.VfxRes != VfxResolutionScale.ThreeQuarter);
        WriteBool(ref w, s.VfxRes == VfxResolutionScale.Full);
        WriteBool(ref w, s.VfxRes != VfxResolutionScale.Full);
        WriteBool(ref w, s.VolSamples == VolumetricSamples.Low);
        WriteBool(ref w, s.VolSamples != VolumetricSamples.Low);
        WriteBool(ref w, s.VolSamples == VolumetricSamples.Medium);
        WriteBool(ref w, s.VolSamples != VolumetricSamples.Medium);
        WriteBool(ref w, s.VolSamples == VolumetricSamples.High);
        WriteBool(ref w, s.VolSamples != VolumetricSamples.High);
        WriteBool(ref w, s.VolSamples == VolumetricSamples.Ultra);
        WriteBool(ref w, s.VolSamples != VolumetricSamples.Ultra);
        WriteBool(ref w, s.TerrainQuality == TerrainQuality.Medium);
        WriteBool(ref w, s.TerrainQuality != TerrainQuality.Medium);
        WriteBool(ref w, s.TerrainQuality == TerrainQuality.High);
        WriteBool(ref w, s.TerrainQuality != TerrainQuality.High);
        WriteBool(ref w, s.TerrainQuality == TerrainQuality.Ultra);
        WriteBool(ref w, s.TerrainQuality != TerrainQuality.Ultra);
        WriteBool(ref w, s.GeometryDetail == GeometryDetail.Low);
        WriteBool(ref w, s.GeometryDetail != GeometryDetail.Low);
        WriteBool(ref w, s.GeometryDetail == GeometryDetail.Medium);
        WriteBool(ref w, s.GeometryDetail != GeometryDetail.Medium);
        WriteBool(ref w, s.GeometryDetail == GeometryDetail.High);
        WriteBool(ref w, s.GeometryDetail != GeometryDetail.High);
        WriteBool(ref w, s.GeometryDetail == GeometryDetail.Ultra);
        WriteBool(ref w, s.GeometryDetail != GeometryDetail.Ultra);
        WriteBool(ref w, s.VolumetricCloudsEnabled);
        WriteBool(ref w, !s.VolumetricCloudsEnabled);
        WriteBool(ref w, s.BorderlessFullscreen);
        WriteBool(ref w, !s.BorderlessFullscreen);
        WriteBool(ref w, s.PhysicsDebrisGarnish);
        WriteBool(ref w, !s.PhysicsDebrisGarnish);

        // Controls pane (39)
        WriteBool(ref w, s.ControlsInputMode == 0);
        WriteBool(ref w, s.ControlsInputMode != 0);
        WriteBool(ref w, s.ControlsCategoryFilter == -1);
        WriteBool(ref w, s.ControlsCategoryFilter != -1);
        WriteBool(ref w, s.ControlsCategoryFilter == (int)InputActionCategory.Movement);
        WriteBool(ref w, s.ControlsCategoryFilter != (int)InputActionCategory.Movement);
        WriteBool(ref w, s.ControlsCategoryFilter == (int)InputActionCategory.Weapons);
        WriteBool(ref w, s.ControlsCategoryFilter != (int)InputActionCategory.Weapons);
        WriteBool(ref w, s.ControlsCategoryFilter == (int)InputActionCategory.Targeting);
        WriteBool(ref w, s.ControlsCategoryFilter != (int)InputActionCategory.Targeting);
        WriteBool(ref w, s.ControlsCategoryFilter == (int)InputActionCategory.System);
        WriteBool(ref w, s.ControlsCategoryFilter != (int)InputActionCategory.System);
        WriteStr(ref w, s.ControlsSearchQuery);
        WriteStr(ref w, s.ControlsStatusText);
        WriteBool(ref w, s.ControlsStatusColorKind == 0);
        WriteBool(ref w, s.ControlsStatusColorKind == 1);
        WriteBool(ref w, s.ControlsStatusColorKind == 2);
        WriteBool(ref w, s.ControlsStatusColorKind == 3);
        WriteBool(ref w, s.ControlsListening);
        WriteBool(ref w, s.UnassignedCount > 0);
        WriteBool(ref w, s.UnassignedCount == 0);
        WriteStr(ref w, s.UnassignedTitle);
        WriteStr(ref w, s.UnassignedSummary);

        for (int i = 0; i < MaxUnassignedChips; i++)
        {
            var (vis, txt) = s.GetChip(i);
            WriteBool(ref w, vis);
            WriteStr(ref w, vis ? txt : string.Empty);
        }

        WriteBool(ref w, s.UnassignedCount > MaxUnassignedChips);
        WriteStr(ref w, s.OverflowText);

        if (written != StateMembers.Length)
        {
            throw new InvalidOperationException(
                $"Settings state writer mismatch: wrote {written} slots, schema declares {StateMembers.Length}.");
        }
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

    public static SurfaceDocument BuildSurface(string providerId = DefaultProviderId)
    {
        var st = new StateRef(providerId, StateSchema, StateKey);

        var headerRow = Row("st_hdr_row", new ThingNode[]
        {
            Label("st_title", "SETTINGS", "heading_xl")
        }, gap: 12.0, alignItems: new ItemAlignEnd());

        var navCol = Col("st_nav_col", new ThingNode[]
        {
            SegmentedButton("st_btn_game", "GAME", "st_tab_game", ImperialThingPalette.CyanCol, StateBindBool(st, "show_game"), StateBindBool(st, "not_game"), minHeight: 38.0, activeTextStyle: "button_active", inactiveTextStyle: "button_muted", grow: 0.0),
            SegmentedButton("st_btn_gfx", "GRAPHICS", "st_tab_graphics", ImperialThingPalette.CyanCol, StateBindBool(st, "show_graphics"), StateBindBool(st, "not_graphics"), minHeight: 38.0, activeTextStyle: "button_active", inactiveTextStyle: "button_muted", grow: 0.0),
            SegmentedButton("st_btn_ctrl", "CONTROLS", "st_tab_controls", ImperialThingPalette.CyanCol, StateBindBool(st, "show_controls"), StateBindBool(st, "not_controls"), minHeight: 38.0, activeTextStyle: "button_active", inactiveTextStyle: "button_muted", grow: 0.0)
        }, gap: 8.0, width: Px(168.0), minWidth: Px(168.0), shrink: 0.0);

        var vSep = new BoxNode(
            Common("st_vsep"),
            MakeStyle(width: Px(1.0), shrink: 0.0),
            new Paint(ImperialThingPalette.WithAlpha(ImperialThingPalette.BorderCol, 192), null, 0.0),
            new RoleGroup(),
            Array.Empty<ThingNode>());

        var gamePane = Col("st_game_pane", new ThingNode[]
        {
            Col("st_call_block", new ThingNode[]
            {
                Row("st_call_row", new ThingNode[]
                {
                    FixedLabel("st_call_lbl", "PILOT CALLSIGN", 228.0, "body_sm"),
                    TextInputField("settings_callsign", GameSettings.DefaultCallsign, StateBindText(st, "callsign"), "st_submit_callsign")
                }, gap: 12.0),
                Label("st_call_hint", "Shown in Solo, Server Browser, and Multiplayer (max 24 chars)", "caption_muted")
            }, gap: 4.0),

            SettingRow("st_radar", "TACTICAL RADAR", "Player-Relative rotates with your rig (400m); North-Up keeps north at the top", new[]
            {
                SegmentedButton("st_btn_radar_rel", "Player-Relative", "st_radar_rel", ImperialThingPalette.CyanCol, StateBindBool(st, "radar_rel"), StateBindBool(st, "radar_north")),
                SegmentedButton("st_btn_radar_n", "North-Up", "st_radar_north", ImperialThingPalette.OrangeCol, StateBindBool(st, "radar_north"), StateBindBool(st, "radar_rel"))
            }),

            SettingRow("st_drops", "DROP / SALVAGE BRACKETS", "Show 3D salvage brackets and hover tags within 160m", new[]
            {
                SegmentedButton("st_btn_drops_on", "On", "st_drops_on", ImperialThingPalette.CyanCol, StateBindBool(st, "drops_on"), StateBindBool(st, "drops_off")),
                SegmentedButton("st_btn_drops_off", "Off", "st_drops_off", ImperialThingPalette.OrangeCol, StateBindBool(st, "drops_off"), StateBindBool(st, "drops_on"))
            }),

            SettingRow("st_killcam", "KILL-SHOT CAM (SOLO)", "Slow-motion camera on safe kills (cancels on input or danger)", new[]
            {
                SegmentedButton("st_btn_kc_on", "On", "st_killcam_on", ImperialThingPalette.CyanCol, StateBindBool(st, "killcam_on"), StateBindBool(st, "killcam_off")),
                SegmentedButton("st_btn_kc_off", "Off", "st_killcam_off", ImperialThingPalette.OrangeCol, StateBindBool(st, "killcam_off"), StateBindBool(st, "killcam_on"))
            }),

            SettingRow("st_weather", "SION WEATHER", "Live mirrors real Sion weather and sun/moon time; presets force fixed weather", new[]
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

        var graphicsPane = Col("st_graphics_pane", new ThingNode[]
        {
            SettingRow("st_vfx", "VFX / FOG RESOLUTION", "Resolution for smoke, fireballs & exhaust plumes (Full = native)", new[]
            {
                SegmentedButton("st_btn_vfx_h", "Half (0.5x)", "st_vfx_half", ImperialThingPalette.CyanCol, StateBindBool(st, "vfx_half"), StateBindBool(st, "vfx_half_off")),
                SegmentedButton("st_btn_vfx_m", "High (0.75x)", "st_vfx_high", ImperialThingPalette.CyanCol, StateBindBool(st, "vfx_high"), StateBindBool(st, "vfx_high_off")),
                SegmentedButton("st_btn_vfx_f", "Full (1.0x)", "st_vfx_full", ImperialThingPalette.CyanCol, StateBindBool(st, "vfx_full"), StateBindBool(st, "vfx_full_off"))
            }),

            SettingRow("st_vol", "VOLUMETRIC SAMPLE COUNT", "Smoke and fog detail quality (higher = smoother gradients)", new[]
            {
                SegmentedButton("st_btn_vol_l", "Low (8)", "st_vol_low", ImperialThingPalette.CyanCol, StateBindBool(st, "vol_low"), StateBindBool(st, "vol_low_off")),
                SegmentedButton("st_btn_vol_m", "Medium (10)", "st_vol_med", ImperialThingPalette.CyanCol, StateBindBool(st, "vol_med"), StateBindBool(st, "vol_med_off")),
                SegmentedButton("st_btn_vol_h", "High (16)", "st_vol_high", ImperialThingPalette.CyanCol, StateBindBool(st, "vol_high"), StateBindBool(st, "vol_high_off")),
                SegmentedButton("st_btn_vol_u", "Ultra (24)", "st_vol_ultra", ImperialThingPalette.CyanCol, StateBindBool(st, "vol_ultra"), StateBindBool(st, "vol_ultra_off"))
            }),

            SettingRow("st_terrain", "TERRAIN & FOLIAGE", "Terrain surface detail, grass, and Alpine foliage density", new[]
            {
                SegmentedButton("st_btn_ter_m", "Medium", "st_ter_med", ImperialThingPalette.CyanCol, StateBindBool(st, "ter_med"), StateBindBool(st, "ter_med_off")),
                SegmentedButton("st_btn_ter_h", "High", "st_ter_high", ImperialThingPalette.CyanCol, StateBindBool(st, "ter_high"), StateBindBool(st, "ter_high_off")),
                SegmentedButton("st_btn_ter_u", "Ultra", "st_ter_ultra", ImperialThingPalette.CyanCol, StateBindBool(st, "ter_ultra"), StateBindBool(st, "ter_ultra_off"))
            }),

            SettingRow("st_geometry", "GEOMETRY DETAIL", "Mesh polygon density and near-field building detail", new[]
            {
                SegmentedButton("st_btn_geom_l", "Low", "st_geom_low", ImperialThingPalette.CyanCol, StateBindBool(st, "geom_low"), StateBindBool(st, "geom_low_off")),
                SegmentedButton("st_btn_geom_m", "Medium", "st_geom_med", ImperialThingPalette.CyanCol, StateBindBool(st, "geom_med"), StateBindBool(st, "geom_med_off")),
                SegmentedButton("st_btn_geom_h", "High", "st_geom_high", ImperialThingPalette.CyanCol, StateBindBool(st, "geom_high"), StateBindBool(st, "geom_high_off")),
                SegmentedButton("st_btn_geom_u", "Ultra", "st_geom_ultra", ImperialThingPalette.CyanCol, StateBindBool(st, "geom_ultra"), StateBindBool(st, "geom_ultra_off"))
            }),

            SettingRow("st_clouds", "3D CLOUDS", "Volumetric Alpine clouds and sun shafts", new[]
            {
                SegmentedButton("st_btn_cl_on", "On", "st_clouds_on", ImperialThingPalette.CyanCol, StateBindBool(st, "clouds_on"), StateBindBool(st, "clouds_off")),
                SegmentedButton("st_btn_cl_off", "Off", "st_clouds_off", ImperialThingPalette.OrangeCol, StateBindBool(st, "clouds_off"), StateBindBool(st, "clouds_on"))
            }),

            SettingRow("st_disp", "DISPLAY MODE", "Window mode (toggle anytime with Alt+Enter or F11)", new[]
            {
                SegmentedButton("st_btn_disp_fs", "Borderless Fullscreen", "st_disp_fs", ImperialThingPalette.OrangeCol, StateBindBool(st, "disp_fs"), StateBindBool(st, "disp_win")),
                SegmentedButton("st_btn_disp_w", "Windowed", "st_disp_win", ImperialThingPalette.OrangeCol, StateBindBool(st, "disp_win"), StateBindBool(st, "disp_fs"))
            }),

            SettingRow("st_debris", "PROP DEBRIS PHYSICS", "Launch shattered prop sub-parts as physical debris garnish (disable on low-core CPUs)", new[]
            {
                SegmentedButton("st_btn_deb_on", "On", "st_debris_on", ImperialThingPalette.CyanCol, StateBindBool(st, "debris_on"), StateBindBool(st, "debris_off")),
                SegmentedButton("st_btn_deb_off", "Off", "st_debris_off", ImperialThingPalette.OrangeCol, StateBindBool(st, "debris_off"), StateBindBool(st, "debris_on"))
            })
        }, gap: 8.0, width: Px(700.0), visible: StateBindBool(st, "show_graphics"));

        var ctrlFilterRow = Row("ctrl_top_row", new ThingNode[]
        {
            SegmentedButton("ctrl_btn_kbm", "KB + MOUSE", "ctrl_mode_kbm", ImperialThingPalette.GoldCol, StateBindBool(st, "ctrl_mode_kbm"), StateBindBool(st, "ctrl_mode_pad"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 96.0),
            SegmentedButton("ctrl_btn_pad", "GAMEPAD", "ctrl_mode_pad", ImperialThingPalette.GoldCol, StateBindBool(st, "ctrl_mode_pad"), StateBindBool(st, "ctrl_mode_kbm"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 86.0),
            SegmentedButton("ctrl_btn_all", "ALL", "ctrl_cat_all", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_all"), StateBindBool(st, "ctrl_cat_all_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 64.0),
            SegmentedButton("ctrl_btn_move", "MOVE", "ctrl_cat_move", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_move"), StateBindBool(st, "ctrl_cat_move_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 68.0),
            SegmentedButton("ctrl_btn_weap", "WEAPONS", "ctrl_cat_weap", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_weap"), StateBindBool(st, "ctrl_cat_weap_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 76.0),
            SegmentedButton("ctrl_btn_targ", "TARGET", "ctrl_cat_targ", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_targ"), StateBindBool(st, "ctrl_cat_targ_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 70.0),
            SegmentedButton("ctrl_btn_sys", "SYSTEM", "ctrl_cat_sys", ImperialThingPalette.CyanCol, StateBindBool(st, "ctrl_cat_sys"), StateBindBool(st, "ctrl_cat_sys_off"), minHeight: 28.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 70.0),
            new BoxNode(Common("ctrl_top_spacer"), MakeStyle(grow: 1.0), EmptyPaint, new RoleGroup(), Array.Empty<ThingNode>()),
            TextInputField("ctrl_search", "Search action or key...", StateBindText(st, "ctrl_search"), "ctrl_submit_search", minHeight: 24.0, width: 196.0)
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
            BoundLabel("ctrl_un_ok_sum", st, "ctrl_unassigned_summary", "caption", visible: StateBindBool(st, "ctrl_no_unassigned")),
            BoundLabel("ctrl_un_hdr", st, "ctrl_unassigned_title", "caption_gold", visible: StateBindBool(st, "ctrl_has_unassigned"))
        };
        for (int i = 0; i < MaxUnassignedChips; i++)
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
            providerId,
            "settings",
            version: 1,
            title: "Settings",
            root: scrim,
            commands: new[]
            {
                Cmd("st_tab_game", "settings_callsign", "ctrl_search"),
                Cmd("st_tab_graphics", "settings_callsign", "ctrl_search"),
                Cmd("st_tab_controls", "settings_callsign", "ctrl_search"),
                Cmd("st_submit_callsign", "settings_callsign"),
                Cmd("st_radar_rel"), Cmd("st_radar_north"),
                Cmd("st_drops_on"), Cmd("st_drops_off"),
                Cmd("st_killcam_on"), Cmd("st_killcam_off"),
                Cmd("st_weather_live"), Cmd("st_weather_clear"), Cmd("st_weather_storm"),
                Cmd("st_weather_fog"), Cmd("st_weather_rain"), Cmd("st_weather_snow"),
                Cmd("st_vfx_half"), Cmd("st_vfx_high"), Cmd("st_vfx_full"),
                Cmd("st_vol_low"), Cmd("st_vol_med"), Cmd("st_vol_high"), Cmd("st_vol_ultra"),
                Cmd("st_ter_med"), Cmd("st_ter_high"), Cmd("st_ter_ultra"),
                Cmd("st_geom_low"), Cmd("st_geom_med"), Cmd("st_geom_high"), Cmd("st_geom_ultra"),
                Cmd("st_clouds_on"), Cmd("st_clouds_off"),
                Cmd("st_disp_fs"), Cmd("st_disp_win"),
                Cmd("st_debris_on"), Cmd("st_debris_off"),
                Cmd("ctrl_mode_kbm", "ctrl_search"),
                Cmd("ctrl_mode_pad", "ctrl_search"),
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
