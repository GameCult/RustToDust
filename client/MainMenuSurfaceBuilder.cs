using System;
using System.Globalization;
using GameCult.Thing.Contract;
using MessagePack;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.ThingBridge;
using ThingNode = GameCult.Thing.Contract.Node;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Client;

public interface IMainMenuUi
{
    void AdmitStateArray(string providerId, string schemaId, string key, MessagePackStateWriter writeArray);
    void ShowSurface(string providerId, string surfaceKey, bool isModal);
    void ClearSurface(string surfaceKey);
    bool IsNodeTextInputFocused(string surfaceKey, string nodeId);
    string? LiveImeTextForFocusedNode(string surfaceKey, string nodeId);
    void ResetActiveSurfaceDrafts();
}

/// <summary>
/// Pure C# Thing 2 surface definitions, schema registries, and controller state for
/// <see cref="MainMenu"/> and the <c>[ESC]</c> pause overlay — shared between the Godot client and CPU tests.
/// </summary>
public static class MainMenuSurfaceBuilder
{
    public const string DefaultProviderId = "rtd.ui";
    public static readonly string MainMenuSurfaceKey = ThingKeys.SurfaceKey(DefaultProviderId, "main_menu");
    public static readonly string PauseOverlaySurfaceKey = ThingKeys.SurfaceKey(DefaultProviderId, "pause_overlay");

    public const string MainMenuStateSchema = "rtd.main_menu.state.v1";
    public const string MainMenuStateKey = "rtd:state:main_menu";
    public const string PauseStateSchema = "rtd.pause.state.v1";
    public const string PauseStateKey = "rtd:state:pause";
    public const string PauseControlsSlotKind = SettingsSurfaceBuilder.ControlsDiagramSlotKind;
    public const string PauseControlsSlotId = "pause_controls";
    public const string StockOptionValue = "stock";

    public static readonly string[] BaseMainMenuStateMembers =
    {
        "callsign",
        "status_text",
        "show_status_info",
        "show_status_error",
        "show_host_panel",
        "server_name",
        "port",
        "host_map",
        "host_squad",
        "list_public",
        "host_error",
        "show_host_error",
        "show_customize_panel",
        "cos_chassis",
        "cos_livery",
        "cos_dorsal",
        "cos_shoulder",
        "cos_pod",
        "show_briefing_panel"
    };

    public static readonly string[] PauseStateMembers =
    {
        "context",
        "telemetry",
        "controls",
        "broadcast",
        "show_broadcast",
        "attribution",
        "show_attrib",
        "show_briefing",
        "not_briefing",
        "pctrl_mode_kbm",
        "pctrl_mode_pad",
        "pctrl_cat_all", "pctrl_cat_all_off",
        "pctrl_cat_move", "pctrl_cat_move_off",
        "pctrl_cat_weap", "pctrl_cat_weap_off",
        "pctrl_cat_targ", "pctrl_cat_targ_off",
        "pctrl_cat_sys", "pctrl_cat_sys_off",
        "pctrl_status",
        "pctrl_st_muted", "pctrl_st_cyan", "pctrl_st_gold", "pctrl_st_red",
        "pctrl_listening",
        "pctrl_summary"
    };

    public static string[] BuildMainMenuSchemaMembers()
    {
        var all = new string[BaseMainMenuStateMembers.Length + MainMenuCosmeticsState.SchemaMembers.Length];
        Array.Copy(BaseMainMenuStateMembers, all, BaseMainMenuStateMembers.Length);
        Array.Copy(MainMenuCosmeticsState.SchemaMembers, 0, all, BaseMainMenuStateMembers.Length, MainMenuCosmeticsState.SchemaMembers.Length);
        return all;
    }

    private static readonly SelectOption[] SquadOptions =
    {
        new("1", "FFA (1)"),
        new("2", "DUO (2)"),
        new("3", "TRIO (3)"),
        new("4", "QUAD (4)")
    };

    private static readonly SelectOption[] MapOptions =
    {
        new("sion", "SION (3KM ALPINE)"),
        new("desert", "DESERT RING")
    };

    private static readonly SelectOption[] ChassisPreviewOptions = BuildChassisPreviewOptions();
    private static readonly SelectOption[] LiveryOptions = BuildCosmeticOptions("Stock (Olive / Orange)", CosmeticCatalog.Liveries);
    private static readonly SelectOption[] DorsalBoltOnOptions = BuildCosmeticOptions("None", CosmeticCatalog.DorsalBoltOns);
    private static readonly SelectOption[] ShoulderBoltOnOptions = BuildCosmeticOptions("None", CosmeticCatalog.ShoulderBoltOns);
    private static readonly SelectOption[] PodAccentOptions = BuildCosmeticOptions("Stock Drop Pod", CosmeticCatalog.PodAccents);

    private static SelectOption[] BuildChassisPreviewOptions()
    {
        var all = Catalog.AllChassis;
        var opts = new SelectOption[all.Count];
        for (int i = 0; i < all.Count; i++)
        {
            opts[i] = new SelectOption(all[i].Id, all[i].Name.ToUpperInvariant());
        }
        return opts;
    }

    private static SelectOption[] BuildCosmeticOptions(string stockLabel, System.Collections.Generic.IReadOnlyList<CosmeticDef> defs)
    {
        var opts = new SelectOption[defs.Count + 1];
        opts[0] = new SelectOption(StockOptionValue, stockLabel);
        for (int i = 0; i < defs.Count; i++)
        {
            opts[i + 1] = new SelectOption(defs[i].Id, defs[i].DisplayName);
        }
        return opts;
    }

    public static string ToOptionValue(string? cosmeticId) =>
        string.IsNullOrEmpty(cosmeticId) ? StockOptionValue : cosmeticId;

    public static string FromOptionValue(string? optionValue) =>
        string.IsNullOrWhiteSpace(optionValue) || string.Equals(optionValue, StockOptionValue, StringComparison.Ordinal)
            ? string.Empty
            : optionValue.Trim();

    public static readonly (string Heading, string Body)[] FieldBriefingBullets =
    {
        (
            "1. GRID-LOCALIZED DAMAGE",
            "Hits carve armor and structural cells on a 2D chassis grid; a breached core destroys the rig, while stripped hardpoints swap from salvage."
        ),
        (
            "2. TRAPEZOIDAL THERMAL PLATEAU",
            "Weapons peak inside the olive sweet-spot band on the crosshair heat arc — too cold or past plateau drops output until thermal lockout."
        ),
        (
            "3. SPECTATOR RING & PROVOCATION",
            "Shrinking orbital Tourist, Patron, and Exemplar drones broadcast and judge combat; stay inside the ring and watch fire lines unless provoking."
        ),
        (
            "4. CONTROLS & [TAB] GARAGE",
            "WASD move  ·  LMB/RMB/MMB & 4-6 fire  ·  G alpha  ·  V optic  ·  E bolt/salvage  ·  Q repair  ·  R target  ·  TAB garage  ·  F9 net  ·  ESC pause."
        )
    };

    private static ThingNode BuildFieldBriefingPanel(string idPrefix, BoolSource visibleBind, string closeCommand, double topMargin)
    {
        var children = new System.Collections.Generic.List<ThingNode>(16)
        {
            Label($"{idPrefix}_hdr", "FIELD BRIEFING", "heading_cyan_md"),
            Label($"{idPrefix}_sub", "Four rules to survive your first drop.", "caption_olive", wrap: true),
            Divider($"{idPrefix}_div1")
        };

        for (int i = 0; i < FieldBriefingBullets.Length; i++)
        {
            var (heading, body) = FieldBriefingBullets[i];
            children.Add(Label($"{idPrefix}_b{i}_hdr", heading, "caption_gold", wrap: true));
            children.Add(Label($"{idPrefix}_b{i}_body", body, "caption_light", wrap: true, maxLines: 3));
        }

        children.Add(Divider($"{idPrefix}_div2"));
        children.Add(ImperialButton(
            $"{idPrefix}_close",
            "CLOSE",
            closeCommand,
            ImperialThingPalette.OliveCol,
            minHeight: 32.0,
            textStyle: "button_sm"));

        return ImperialPanel(
            $"{idPrefix}_panel",
            ImperialThingPalette.CyanCol,
            children.ToArray(),
            gap: 6.0,
            padH: 18.0,
            padV: 14.0,
            bgAlpha: 238,
            borderWidth: 1.5,
            cornerLen: 16.0,
            width: Px(440.0),
            margin: topMargin > 0.0 ? Pad(top: topMargin, right: 0.0, bottom: 0.0, left: 0.0) : ZeroEdges,
            visible: visibleBind);
    }

    public static SurfaceDocument BuildMainMenuSurface()
    {
        var st = new StateRef(DefaultProviderId, MainMenuStateSchema, MainMenuStateKey);

        var leftPanel = ImperialPanel(
            "mm_panel",
            ImperialThingPalette.OrangeCol,
            new ThingNode[]
            {
                Label("mm_title", "RUST TO DUST", "title"),
                Label("mm_version", GameVersion.DisplayText, "caption_muted"),
                Divider("mm_div1"),

                Row("mm_call_row", new ThingNode[]
                {
                    FixedLabel("mm_call_lbl", "CALLSIGN", 82.0, "body_muted"),
                    TextInputField("mm_callsign", GameSettings.DefaultCallsign, StateBindText(st, "callsign"), "mm_submit_callsign")
                }, gap: 10.0),

                Divider("mm_div2"),

                ImperialButton("mm_btn_solo", "PLAY SOLO", "mm_play_solo", ImperialThingPalette.OliveCol, minHeight: 36.0),
                ImperialButton("mm_btn_browser", "SERVER BROWSER", "mm_browser", ImperialThingPalette.CyanCol, minHeight: 35.0),
                ImperialButton("mm_btn_host", "HOST MATCH", "mm_toggle_host", ImperialThingPalette.GoldCol, minHeight: 35.0),
                ImperialButton("mm_customize", "CUSTOMIZE RIG", "mm_toggle_customize", ImperialThingPalette.GoldCol, minHeight: 35.0),
                ImperialButton("mm_btn_briefing", "FIELD BRIEFING", "mm_toggle_briefing", ImperialThingPalette.CyanCol, minHeight: 34.0),
                ImperialButton("mm_btn_settings", "SETTINGS", "mm_settings", ImperialThingPalette.CyanCol, minHeight: 35.0),

                Divider("mm_div3"),

                ImperialButton("mm_btn_quit", "QUIT", "mm_quit", ImperialThingPalette.RedCol, minHeight: 32.0, textStyle: "button_sm"),

                BoundLabel("mm_status_info", st, "status_text", "caption_cyan", wrap: true, visible: StateBindBool(st, "show_status_info")),
                BoundLabel("mm_status_err", st, "status_text", "caption_red", wrap: true, visible: StateBindBool(st, "show_status_error")),

                Label("mm_footer", "Map data: swisstopo", "caption_muted")
            },
            gap: 8.0,
            padH: 20.0,
            padV: 14.0,
            bgAlpha: 232,
            borderWidth: 2.0,
            cornerLen: 18.0,
            width: Px(410.0));

        var hostPanel = ImperialPanel(
            "mm_host_panel",
            ImperialThingPalette.GoldCol,
            new ThingNode[]
            {
                Label("mm_host_hdr", "HOST MATCH", "heading_gold"),
                Divider("mm_host_div"),

                Row("mm_srv_row", new ThingNode[]
                {
                    FixedLabel("mm_srv_lbl", "SERVER NAME", 106.0, "caption"),
                    TextInputField("mm_server_name", "Server Name", StateBindText(st, "server_name"), "mm_submit_host_field")
                }, gap: 8.0),

                Row("mm_port_row", new ThingNode[]
                {
                    FixedLabel("mm_port_lbl", "UDP PORT", 106.0, "caption"),
                    TextInputField("mm_port", "3076", StateBindText(st, "port"), "mm_submit_host_field")
                }, gap: 8.0),

                Row("mm_map_row", new ThingNode[]
                {
                    FixedLabel("mm_map_lbl", "DROP ZONE", 106.0, "caption"),
                    SelectField("mm_host_map", MapOptions, st, "host_map", "mm_select_host_map")
                }, gap: 8.0),

                Row("mm_hsq_row", new ThingNode[]
                {
                    FixedLabel("mm_hsq_lbl", "SQUAD MODE", 106.0, "caption"),
                    SelectField("mm_host_squad", SquadOptions, st, "host_squad", "mm_select_host_squad")
                }, gap: 8.0),

                ToggleRow("mm_list_public", "List on Public Directory", st, "list_public", "mm_toggle_list_public", "body"),

                BoundLabel("mm_host_err", st, "host_error", "caption_red", wrap: true, visible: StateBindBool(st, "show_host_error")),

                Row("mm_host_btns", new ThingNode[]
                {
                    ImperialButton("mm_btn_launch", "LAUNCH LOBBY", "mm_launch_host", ImperialThingPalette.OliveCol, minHeight: 34.0, textStyle: "button_sm", grow: 1.0),
                    ImperialButton("mm_btn_cancel", "CANCEL", "mm_cancel_host", ImperialThingPalette.BorderCol, minHeight: 34.0, textStyle: "button_sm")
                }, gap: 8.0)
            },
            gap: 10.0,
            padH: 18.0,
            padV: 16.0,
            bgAlpha: 237,
            borderWidth: 1.5,
            cornerLen: 16.0,
            width: Px(420.0),
            margin: Pad(top: 64.0, right: 0.0, bottom: 0.0, left: 0.0),
            visible: StateBindBool(st, "show_host_panel"));

        var customizePanel = ImperialPanel(
            "mm_customize_panel",
            ImperialThingPalette.CyanCol,
            new ThingNode[]
            {
                Label("mm_cos_hdr", "CUSTOMIZE RIG", "heading_cyan_md"),
                Label("mm_cos_pledge", "Cosmetic only — no combat stats. Free in Solo; Bifrost verified online.", "caption_olive", wrap: true),
                Divider("mm_cos_div1"),

                Row("mm_cos_ch_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_ch_lbl", "PREVIEW CHASSIS", 122.0, "caption"),
                    SelectField("mm_cos_chassis", ChassisPreviewOptions, st, "cos_chassis", "mm_select_cos_chassis")
                }, gap: 8.0),

                Row("mm_cos_liv_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_liv_lbl", "PAINT LIVERY", 122.0, "caption"),
                    SelectField("mm_cos_livery", LiveryOptions, st, "cos_livery", "mm_select_cos_livery")
                }, gap: 8.0),

                Row("mm_cos_dor_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_dor_lbl", "DORSAL BOLT-ON", 122.0, "caption"),
                    SelectField("mm_cos_dorsal", DorsalBoltOnOptions, st, "cos_dorsal", "mm_select_cos_dorsal")
                }, gap: 8.0),

                Row("mm_cos_sh_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_sh_lbl", "SHOULDER BOLT-ON", 122.0, "caption"),
                    SelectField("mm_cos_shoulder", ShoulderBoltOnOptions, st, "cos_shoulder", "mm_select_cos_shoulder")
                }, gap: 8.0),

                Row("mm_cos_pod_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_pod_lbl", "DROP POD ACCENT", 122.0, "caption"),
                    SelectField("mm_cos_pod", PodAccentOptions, st, "cos_pod", "mm_select_cos_pod")
                }, gap: 8.0),

                BoundLabel("mm_cos_sel_owned", st, "cos_selection_summary", "caption_olive", wrap: true, maxLines: 2, visible: StateBindBool(st, "show_cos_sel_owned")),
                BoundLabel("mm_cos_sel_unowned", st, "cos_selection_summary", "caption_orange", wrap: true, maxLines: 2, visible: StateBindBool(st, "show_cos_sel_unowned")),

                Divider("mm_cos_div2"),
                BoundLabel("mm_cos_acct_summary", st, "cos_account_summary", "caption_light", wrap: true, maxLines: 2),

                Row("mm_cos_bifrost_btns", new ThingNode[]
                {
                    ImperialBoundButton("mm_cos_link_or_refresh", st, "cos_link_btn_text", "mm_cos_link_or_refresh", ImperialThingPalette.CyanCol, minHeight: 30.0, textStyle: "button_xs", grow: 1.0, enabled: StateBindBool(st, "cos_can_network_action")),
                    ImperialButton("mm_cos_unlink", "UNLINK", "mm_cos_unlink", ImperialThingPalette.RedCol, minHeight: 30.0, textStyle: "button_xs", visible: StateBindBool(st, "cos_is_linked"))
                }, gap: 6.0, visible: StateBindBool(st, "show_cos_idle_actions")),

                Col("mm_cos_claim_box", new ThingNode[]
                {
                    BoundLabel("mm_cos_claim_code", st, "cos_claim_code_text", "heading_gold", wrap: true),
                    BoundLabel("mm_cos_claim_url", st, "cos_claim_url_text", "caption_muted", wrap: true, maxLines: 2),
                    Row("mm_cos_claim_btns", new ThingNode[]
                    {
                        ImperialButton("mm_cos_claim_open", "OPEN LINK", "mm_cos_claim_open", ImperialThingPalette.CyanCol, minHeight: 30.0, textStyle: "button_xs", grow: 1.0),
                        ImperialButton("mm_cos_claim_copy", "COPY CODE", "mm_cos_claim_copy", ImperialThingPalette.OliveCol, minHeight: 30.0, textStyle: "button_xs", grow: 1.0),
                        ImperialButton("mm_cos_claim_cancel", "CANCEL", "mm_cos_claim_cancel", ImperialThingPalette.RedCol, minHeight: 30.0, textStyle: "button_xs")
                    }, gap: 6.0)
                }, gap: 5.0, visible: StateBindBool(st, "show_cos_claim_panel")),

                BoundLabel("mm_cos_auth_info", st, "cos_auth_status", "caption_cyan", wrap: true, maxLines: 2, visible: StateBindBool(st, "show_cos_auth_info")),
                BoundLabel("mm_cos_auth_err", st, "cos_auth_status", "caption_red", wrap: true, maxLines: 2, visible: StateBindBool(st, "show_cos_auth_error")),

                Label("mm_cos_note", "Livery & bolt-ons carry across chassis swaps in-match. Discarded wrecks revert to stripped salvage.", "caption_muted", wrap: true),

                Row("mm_cos_btns", new ThingNode[]
                {
                    ImperialButton("mm_cos_reset", "RESET TO STOCK", "mm_cos_reset", ImperialThingPalette.OrangeCol, minHeight: 32.0, textStyle: "button_sm", grow: 1.0),
                    ImperialButton("mm_cos_close", "DONE", "mm_cos_close", ImperialThingPalette.OliveCol, minHeight: 32.0, textStyle: "button_sm")
                }, gap: 8.0)
            },
            gap: 7.0,
            padH: 18.0,
            padV: 12.0,
            bgAlpha: 237,
            borderWidth: 1.5,
            cornerLen: 16.0,
            width: Px(420.0),
            margin: Pad(top: 12.0, right: 0.0, bottom: 0.0, left: 0.0),
            visible: StateBindBool(st, "show_customize_panel"));

        var briefingPanel = BuildFieldBriefingPanel("mm_briefing", StateBindBool(st, "show_briefing_panel"), "mm_briefing_close", topMargin: 48.0);

        var root = Row(
            "mm_root",
            new ThingNode[] { leftPanel, hostPanel, customizePanel, briefingPanel },
            gap: 22.0,
            padding: Pad(top: 36.0, right: 48.0, bottom: 20.0, left: 48.0),
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignStart());

        return new SurfaceDocument(
            DefaultProviderId,
            "main_menu",
            version: 1,
            title: "Rust to Dust — Main Menu",
            root: root,
            commands: new[]
            {
                Cmd("mm_submit_callsign", "mm_callsign"),
                Cmd("mm_play_solo", "mm_callsign"),
                Cmd("mm_browser", "mm_callsign"),
                Cmd("mm_toggle_host", "mm_callsign"),
                Cmd("mm_toggle_customize", "mm_callsign"),
                Cmd("mm_toggle_briefing", "mm_callsign"),
                Cmd("mm_briefing_close"),
                Cmd("mm_select_cos_chassis", "mm_cos_chassis"),
                Cmd("mm_select_cos_livery", "mm_cos_livery"),
                Cmd("mm_select_cos_dorsal", "mm_cos_dorsal"),
                Cmd("mm_select_cos_shoulder", "mm_cos_shoulder"),
                Cmd("mm_select_cos_pod", "mm_cos_pod"),
                Cmd("mm_cos_reset"),
                Cmd("mm_cos_link_or_refresh"),
                Cmd("mm_cos_unlink"),
                Cmd("mm_cos_claim_open"),
                Cmd("mm_cos_claim_copy"),
                Cmd("mm_cos_claim_cancel"),
                Cmd("mm_cos_close"),
                Cmd("mm_settings", "mm_callsign"),
                Cmd("mm_quit"),
                Cmd("mm_select_host_map", "mm_host_map"),
                Cmd("mm_select_host_squad", "mm_host_squad"),
                Cmd("mm_toggle_list_public", "mm_list_public"),
                Cmd("mm_submit_host_field", "mm_server_name", "mm_port"),
                Cmd("mm_launch_host", "mm_callsign", "mm_server_name", "mm_port", "mm_host_map", "mm_host_squad", "mm_list_public"),
                Cmd("mm_cancel_host")
            });
    }

    public static SurfaceDocument BuildPauseSurface()
    {
        var st = new StateRef(DefaultProviderId, PauseStateSchema, PauseStateKey);

        var headerRow = Row("pause_hdr_row", new ThingNode[]
        {
            Label("pause_title", "PAUSED", "heading_orange"),
            BoundLabel("pause_ctx", st, "context", "caption"),
            new BoxNode(Common("pause_hdr_spacer"), MakeStyle(grow: 1.0), EmptyPaint, new RoleGroup(), Array.Empty<ThingNode>()),
            BoundLabel("pause_telemetry", st, "telemetry", "caption_cyan_sm")
        }, gap: 12.0, alignItems: new ItemAlignCenter());

        var ctrlToolbar = Row("pause_ctrl_bar", new ThingNode[]
        {
            Label("pause_ctrl_hdr", "CONTROLS", "caption_gold"),
            SegmentedButton("pctrl_btn_kbm", "KB + MOUSE", "pause_ctrl_mode_kbm", ImperialThingPalette.GoldCol, StateBindBool(st, "pctrl_mode_kbm"), StateBindBool(st, "pctrl_mode_pad"), minHeight: 26.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 92.0),
            SegmentedButton("pctrl_btn_pad", "GAMEPAD", "pause_ctrl_mode_pad", ImperialThingPalette.GoldCol, StateBindBool(st, "pctrl_mode_pad"), StateBindBool(st, "pctrl_mode_kbm"), minHeight: 26.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 82.0),
            SegmentedButton("pctrl_btn_all", "ALL", "pause_ctrl_cat_all", ImperialThingPalette.CyanCol, StateBindBool(st, "pctrl_cat_all"), StateBindBool(st, "pctrl_cat_all_off"), minHeight: 26.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 58.0),
            SegmentedButton("pctrl_btn_move", "MOVE", "pause_ctrl_cat_move", ImperialThingPalette.CyanCol, StateBindBool(st, "pctrl_cat_move"), StateBindBool(st, "pctrl_cat_move_off"), minHeight: 26.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 64.0),
            SegmentedButton("pctrl_btn_weap", "WEAPONS", "pause_ctrl_cat_weap", ImperialThingPalette.CyanCol, StateBindBool(st, "pctrl_cat_weap"), StateBindBool(st, "pctrl_cat_weap_off"), minHeight: 26.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 74.0),
            SegmentedButton("pctrl_btn_targ", "TARGET", "pause_ctrl_cat_targ", ImperialThingPalette.CyanCol, StateBindBool(st, "pctrl_cat_targ"), StateBindBool(st, "pctrl_cat_targ_off"), minHeight: 26.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 68.0),
            SegmentedButton("pctrl_btn_sys", "SYS", "pause_ctrl_cat_sys", ImperialThingPalette.CyanCol, StateBindBool(st, "pctrl_cat_sys"), StateBindBool(st, "pctrl_cat_sys_off"), minHeight: 26.0, activeTextStyle: "button_xs_active", inactiveTextStyle: "button_xs_muted", grow: 0.0, width: 54.0),
            new BoxNode(Common("pctrl_bar_spacer"), MakeStyle(grow: 1.0), EmptyPaint, new RoleGroup(), Array.Empty<ThingNode>()),
            ImperialButton("pctrl_btn_reset", "RESET DEFAULTS", "pause_ctrl_reset", ImperialThingPalette.GoldCol, minHeight: 26.0, textStyle: "button_xs", width: 122.0)
        }, gap: 5.0, alignItems: new ItemAlignCenter());

        var ctrlStatusRow = Row("pause_ctrl_status_row", new ThingNode[]
        {
            new BoxNode(
                Common("pctrl_status_box"),
                MakeStyle(direction: new DirectionRow(), grow: 1.0, shrink: 1.0, basis: Px(0.0), alignItems: new ItemAlignCenter()),
                EmptyPaint,
                new RoleGroup(),
                new ThingNode[]
                {
                    BoundLabel("pctrl_st_m", st, "pctrl_status", "caption", visible: StateBindBool(st, "pctrl_st_muted")),
                    BoundLabel("pctrl_st_c", st, "pctrl_status", "caption_cyan", visible: StateBindBool(st, "pctrl_st_cyan")),
                    BoundLabel("pctrl_st_g", st, "pctrl_status", "caption_gold", visible: StateBindBool(st, "pctrl_st_gold")),
                    BoundLabel("pctrl_st_r", st, "pctrl_status", "caption_red", visible: StateBindBool(st, "pctrl_st_red"))
                }),
            ImperialButton("pctrl_btn_unbind", "UNBIND", "pause_ctrl_unbind", ImperialThingPalette.RedCol, minHeight: 22.0, textStyle: "button_xs", width: 72.0, visible: StateBindBool(st, "pctrl_listening")),
            ImperialButton("pctrl_btn_cancel", "CANCEL [ESC]", "pause_ctrl_cancel", ImperialThingPalette.OrangeCol, minHeight: 22.0, textStyle: "button_xs", width: 102.0, visible: StateBindBool(st, "pctrl_listening"))
        }, gap: 6.0);

        var topControlsSection = Col("pause_controls_section", new ThingNode[]
        {
            ctrlToolbar,
            ctrlStatusRow,
            Embed("pause_ctrl_embed", PauseControlsSlotKind, PauseControlsSlotId, width: 880.0, height: 270.0),
            BoundLabel("pause_ctrl_summary", st, "pctrl_summary", "caption_muted")
        }, gap: 5.0, visible: StateBindBool(st, "not_briefing"));

        var pauseBriefing = BuildFieldBriefingPanel("pause_briefing", StateBindBool(st, "show_briefing"), "pause_briefing_close", topMargin: 0.0);

        var primaryActionsRow = Row("pause_actions_primary", new ThingNode[]
        {
            ImperialButton("pause_btn_resume", "RESUME", "pause_resume", ImperialThingPalette.OliveCol, minHeight: 34.0, grow: 1.5),
            ImperialButton("pause_btn_briefing", "FIELD BRIEFING", "pause_toggle_briefing", ImperialThingPalette.CyanCol, minHeight: 34.0, textStyle: "button_sm", grow: 1.0),
            ImperialButton("pause_btn_settings", "SETTINGS", "pause_settings", ImperialThingPalette.CyanCol, minHeight: 34.0, grow: 1.0)
        }, gap: 8.0);

        var secondaryActionsRow = Row("pause_actions_secondary", new ThingNode[]
        {
            ImperialButton("pause_btn_menu", "RETURN TO MAIN MENU", "pause_main_menu", ImperialThingPalette.OrangeCol, minHeight: 30.0, textStyle: "button_sm", grow: 1.2),
            ImperialButton("pause_btn_quit", "QUIT", "pause_quit", ImperialThingPalette.RedCol, minHeight: 30.0, textStyle: "button_sm", grow: 0.8)
        }, gap: 8.0);

        var panel = ImperialPanel(
            "pause_panel",
            ImperialThingPalette.OrangeCol,
            new ThingNode[]
            {
                headerRow,
                Divider("pause_div_top"),
                topControlsSection,
                pauseBriefing,
                Col("pause_bcast_box", new ThingNode[]
                {
                    Divider("pause_div_bc"),
                    Row("pause_bc_row", new ThingNode[]
                    {
                        FixedLabel("pause_bc_hdr", "BROADCAST:", 92.0, "caption_gold"),
                        BoundLabel("pause_broadcast", st, "broadcast", "caption_light", wrap: true, maxLines: 2)
                    }, gap: 6.0, alignItems: new ItemAlignCenter())
                }, gap: 4.0, visible: StateBindBool(st, "show_broadcast")),
                Divider("pause_div_actions"),
                primaryActionsRow,
                secondaryActionsRow,
                BoundLabel("pause_attrib", st, "attribution", "caption_muted", visible: StateBindBool(st, "show_attrib"))
            },
            gap: 6.0,
            padH: 18.0,
            padV: 12.0,
            bgAlpha: 242,
            borderWidth: 2.0,
            cornerLen: 16.0,
            width: Px(920.0));

        var scrim = Col(
            "pause_scrim",
            new ThingNode[] { panel },
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignCenter(),
            justifyContent: new ContentAlignCenter(),
            paint: new Paint(ImperialThingPalette.ScrimCol, null, 0.0),
            role: new RoleDialog());

        return new SurfaceDocument(
            DefaultProviderId,
            "pause_overlay",
            version: 1,
            title: "Tactical Pause",
            root: scrim,
            commands: new[]
            {
                Cmd("pause_resume"),
                Cmd("pause_toggle_briefing"),
                Cmd("pause_briefing_close"),
                Cmd("pause_settings"),
                Cmd("pause_main_menu"),
                Cmd("pause_quit"),
                Cmd("pause_ctrl_mode_kbm"),
                Cmd("pause_ctrl_mode_pad"),
                Cmd("pause_ctrl_cat_all"),
                Cmd("pause_ctrl_cat_move"),
                Cmd("pause_ctrl_cat_weap"),
                Cmd("pause_ctrl_cat_targ"),
                Cmd("pause_ctrl_cat_sys"),
                Cmd("pause_ctrl_unbind"),
                Cmd("pause_ctrl_cancel"),
                Cmd("pause_ctrl_reset")
            });
    }
}

public sealed class MainMenuController
{
    public enum OverlayKind
    {
        Hidden,
        MainMenu,
        PauseOverlay
    }

    private IMainMenuUi? _ui;
    private OverlayKind _overlayKind = OverlayKind.Hidden;

    private string _callsign = GameSettings.DefaultCallsign;
    private string _statusText = string.Empty;
    private bool _statusIsError;
    private bool _hostPanelOpen;
    private bool _customizePanelOpen;
    private bool _briefingPanelOpen;
    private string _previewChassisId = Catalog.Paladin.Id;
    private CosmeticLoadout _cosmetics = CosmeticLoadout.Default;
    private CosmeticEntitlementSnapshot _entitlementSnapshot = CosmeticEntitlementSnapshot.Empty;
    private string _serverName = "Rust to Dust";
    private string _portText = "3076";
    private ArenaMapKind _hostMap = ArenaMapKind.Sion;
    private byte _hostSquadSize = 1;
    private bool _listPublic;
    private string _hostError = string.Empty;
    private string _pauseContext = "IN MATCH";
    private string _pauseTelemetry = string.Empty;
    private string _pauseControls = string.Empty;
    private string _pauseBroadcast = string.Empty;
    private bool _pauseShowBroadcast;
    private string _pauseAttribution = string.Empty;
    private bool _pauseShowAttrib;
    private bool _pauseBriefingOpen;
    private int _pauseControlsInputMode;
    private int _pauseControlsCategoryFilter = -1;
    private string _pauseControlsStatus = "Click any key or badge to rebind (right-click for Secondary), or drag to assign.";
    private int _pauseControlsStatusColorKind;
    private bool _pauseControlsListening;
    private string _pauseControlsSummary = string.Empty;

    public event Action<string>? SoloMenuRequested;
    public event Action<string>? ServerBrowserRequested;
    public event Action<int, string, ArenaMapKind, bool, string, byte>? HostLobbyRequested;
    public event Action<string>? CallsignChanged;
    public event Action<CosmeticLoadout>? CosmeticsChanged;
    public event Action<string>? PreviewChassisChanged;
    public event Action? QuitRequested;
    public event Action? ResumeRequested;
    public event Action? ReturnToMainMenuRequested;
    public event Action? SettingsRequested;
    public event Action? CustomizePanelOpened;
    public event Action? LinkBifrostRequested;
    public event Action? CancelBifrostLinkRequested;
    public event Action? RefreshBifrostRequested;
    public event Action? UnlinkBifrostRequested;
    public event Action? OpenClaimVerificationUrlRequested;
    public event Action? CopyClaimCodeRequested;
    public event Action<int>? PauseControlsModeRequested;
    public event Action<int>? PauseControlsCategoryRequested;
    public event Action? PauseControlsUnbindRequested;
    public event Action? PauseControlsCancelCaptureRequested;
    public event Action? PauseControlsResetDefaultsRequested;

    public OverlayKind CurrentOverlayKind => _overlayKind;
    public bool IsHostPanelOpen => _hostPanelOpen;
    public bool IsCustomizePanelOpen => _customizePanelOpen;
    public bool IsBriefingPanelOpen => _briefingPanelOpen;
    public bool IsPauseBriefingOpen => _pauseBriefingOpen;
    public string PreviewChassisId => _previewChassisId;
    public CosmeticLoadout CurrentCosmetics => _cosmetics;
    public byte SelectedHostSquadSize => _hostSquadSize;

    public bool IsTextInputFocused =>
        _overlayKind == OverlayKind.MainMenu &&
        (_ui?.IsNodeTextInputFocused(MainMenuSurfaceBuilder.MainMenuSurfaceKey, "mm_callsign") ?? false);

    public string Callsign
    {
        get
        {
            if (_ui is not null &&
                _ui.LiveImeTextForFocusedNode(MainMenuSurfaceBuilder.MainMenuSurfaceKey, "mm_callsign") is string liveIme)
            {
                return GameSettings.SanitizeCallsign(liveIme);
            }
            return GameSettings.SanitizeCallsign(_callsign);
        }
    }

    public void AttachUi(IMainMenuUi ui)
    {
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        PushMainMenuState();
        PushPauseState();
    }

    public void SetOverlayKind(OverlayKind kind)
    {
        _overlayKind = kind;
        if (kind != OverlayKind.MainMenu)
        {
            _briefingPanelOpen = false;
        }
        if (kind != OverlayKind.PauseOverlay)
        {
            _pauseBriefingOpen = false;
        }
        if (_ui is null)
        {
            return;
        }

        switch (kind)
        {
            case OverlayKind.MainMenu:
                PushMainMenuState();
                _ui.ShowSurface(MainMenuSurfaceBuilder.DefaultProviderId, MainMenuSurfaceBuilder.MainMenuSurfaceKey, isModal: true);
                break;

            case OverlayKind.PauseOverlay:
                PushPauseState();
                _ui.ShowSurface(MainMenuSurfaceBuilder.DefaultProviderId, MainMenuSurfaceBuilder.PauseOverlaySurfaceKey, isModal: true);
                break;

            default:
                _ui.ClearSurface(MainMenuSurfaceBuilder.MainMenuSurfaceKey);
                _ui.ClearSurface(MainMenuSurfaceBuilder.PauseOverlaySurfaceKey);
                break;
        }
    }

    public void SetHostPanelOpen(bool open)
    {
        _hostPanelOpen = open;
        if (open)
        {
            _customizePanelOpen = false;
            _briefingPanelOpen = false;
            _hostError = string.Empty;
        }
        PushMainMenuState();
    }

    public void SetCustomizePanelOpen(bool open)
    {
        _customizePanelOpen = open;
        if (open)
        {
            _hostPanelOpen = false;
            _briefingPanelOpen = false;
        }
        PushMainMenuState();
        if (open)
        {
            CustomizePanelOpened?.Invoke();
        }
    }

    public void SetBriefingPanelOpen(bool open)
    {
        _briefingPanelOpen = open;
        if (open)
        {
            _hostPanelOpen = false;
            _customizePanelOpen = false;
        }
        PushMainMenuState();
    }

    public void SetPauseBriefingOpen(bool open)
    {
        _pauseBriefingOpen = open;
        PushPauseState();
    }

    public void SetEntitlementSnapshot(CosmeticEntitlementSnapshot? snapshot)
    {
        CosmeticEntitlementSnapshot safe = snapshot ?? CosmeticEntitlementSnapshot.Empty;
        if (!Equals(_entitlementSnapshot, safe))
        {
            _entitlementSnapshot = safe;
            PushMainMenuState();
        }
    }

    public void SetCosmetics(CosmeticLoadout? cosmetics)
    {
        CosmeticLoadout safe = CosmeticCatalog.Sanitize(cosmetics);
        if (!Equals(_cosmetics, safe))
        {
            _cosmetics = safe;
            PushMainMenuState();
        }
    }

    public void SetPreviewChassis(string chassisId)
    {
        if (!string.IsNullOrWhiteSpace(chassisId) &&
            Catalog.ChassisById.TryGetValue(chassisId.Trim(), out ChassisSpec? spec) &&
            !string.Equals(_previewChassisId, spec.Id, StringComparison.Ordinal))
        {
            _previewChassisId = spec.Id;
            PushMainMenuState();
            PreviewChassisChanged?.Invoke(_previewChassisId);
        }
    }

    public void SetCallsign(string callsign)
    {
        string sanitized = GameSettings.SanitizeCallsign(callsign);
        bool editingCallsign = _ui?.IsNodeTextInputFocused(MainMenuSurfaceBuilder.MainMenuSurfaceKey, "mm_callsign") ?? false;
        if (!editingCallsign && !string.Equals(_callsign, sanitized, StringComparison.Ordinal))
        {
            _callsign = sanitized;
            PushMainMenuState();
        }
    }

    public void SetDefaults(string callsign, string directoryUrl, ArenaMapKind defaultMap = ArenaMapKind.Sion, int defaultPort = 3076, byte defaultSquadSize = 1)
    {
        _callsign = GameSettings.SanitizeCallsign(callsign);
        byte clampedSquad = (byte)Math.Clamp((int)defaultSquadSize, 1, 4);
        _hostSquadSize = clampedSquad;
        _portText = defaultPort.ToString(CultureInfo.InvariantCulture);
        _hostMap = defaultMap;
        PushMainMenuState();
    }

    public void SetStatus(string? message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _statusText = string.Empty;
            _statusIsError = false;
        }
        else
        {
            _statusText = message.Trim();
            _statusIsError = isError;
        }
        PushMainMenuState();
    }

    public void SetHostError(string? message)
    {
        _hostError = string.IsNullOrWhiteSpace(message) ? string.Empty : message.Trim();
        PushMainMenuState();
    }

    public void SetPauseContext(string contextLine)
    {
        _pauseContext = string.IsNullOrWhiteSpace(contextLine) ? "IN MATCH" : contextLine;
        PushPauseState();
    }

    public void SetPauseOverlayData(
        string contextLine,
        string telemetryLine,
        string controlsSummary,
        string recentBroadcast,
        string attributionLine)
    {
        _pauseContext = string.IsNullOrWhiteSpace(contextLine) ? "IN MATCH" : contextLine;
        _pauseTelemetry = telemetryLine ?? string.Empty;
        _pauseControls = controlsSummary ?? string.Empty;
        _pauseBroadcast = string.IsNullOrWhiteSpace(recentBroadcast) ? string.Empty : recentBroadcast.Trim();
        _pauseShowBroadcast = !string.IsNullOrEmpty(_pauseBroadcast);
        _pauseAttribution = string.IsNullOrWhiteSpace(attributionLine) ? string.Empty : attributionLine.Trim();
        _pauseShowAttrib = !string.IsNullOrEmpty(_pauseAttribution);
        PushPauseState();
    }

    public void PushMainMenuState()
    {
        if (_ui is null)
        {
            return;
        }

        bool hasStatus = !string.IsNullOrEmpty(_statusText);
        bool hasHostErr = !string.IsNullOrEmpty(_hostError);
        string hostSquadStr = _hostSquadSize.ToString(CultureInfo.InvariantCulture);
        string hostMapStr = _hostMap == ArenaMapKind.Desert ? "desert" : "sion";

        MainMenuCosmeticsState cosState = MainMenuCosmeticsState.Build(_entitlementSnapshot, _cosmetics);

        _ui.AdmitStateArray(
            MainMenuSurfaceBuilder.DefaultProviderId,
            MainMenuSurfaceBuilder.MainMenuStateSchema,
            MainMenuSurfaceBuilder.MainMenuStateKey,
            (ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(MainMenuSurfaceBuilder.BaseMainMenuStateMembers.Length + MainMenuCosmeticsState.SchemaMembers.Length);
                w.Write(_callsign);
                w.Write(_statusText);
                w.Write(hasStatus && !_statusIsError);
                w.Write(hasStatus && _statusIsError);
                w.Write(_hostPanelOpen);
                w.Write(_serverName);
                w.Write(_portText);
                w.Write(hostMapStr);
                w.Write(hostSquadStr);
                w.Write(_listPublic);
                w.Write(_hostError);
                w.Write(hasHostErr);
                w.Write(_customizePanelOpen);
                w.Write(_previewChassisId);
                w.Write(MainMenuSurfaceBuilder.ToOptionValue(_cosmetics.LiveryId));
                w.Write(MainMenuSurfaceBuilder.ToOptionValue(_cosmetics.DorsalBoltOnId));
                w.Write(MainMenuSurfaceBuilder.ToOptionValue(_cosmetics.ShoulderBoltOnId));
                w.Write(MainMenuSurfaceBuilder.ToOptionValue(_cosmetics.PodAccentId));
                w.Write(_briefingPanelOpen);
                MainMenuCosmeticsState.WriteMembers(ref w, cosState);
            });
    }

    public void SetPauseControlsState(
        int inputMode,
        int categoryFilter,
        string statusText,
        int statusColorKind,
        bool listening,
        string summaryText)
    {
        _pauseControlsInputMode = inputMode;
        _pauseControlsCategoryFilter = categoryFilter;
        _pauseControlsStatus = statusText ?? string.Empty;
        _pauseControlsStatusColorKind = statusColorKind;
        _pauseControlsListening = listening;
        _pauseControlsSummary = summaryText ?? string.Empty;
        PushPauseState();
    }

    public void PushPauseState()
    {
        if (_ui is null)
        {
            return;
        }

        _ui.AdmitStateArray(
            MainMenuSurfaceBuilder.DefaultProviderId,
            MainMenuSurfaceBuilder.PauseStateSchema,
            MainMenuSurfaceBuilder.PauseStateKey,
            (ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(MainMenuSurfaceBuilder.PauseStateMembers.Length);
                w.Write(_pauseContext);
                w.Write(_pauseTelemetry);
                w.Write(_pauseControls);
                w.Write(_pauseBroadcast);
                w.Write(_pauseShowBroadcast);
                w.Write(_pauseAttribution);
                w.Write(_pauseShowAttrib);
                w.Write(_pauseBriefingOpen);
                w.Write(!_pauseBriefingOpen);
                w.Write(_pauseControlsInputMode == 0);
                w.Write(_pauseControlsInputMode != 0);
                w.Write(_pauseControlsCategoryFilter == -1);
                w.Write(_pauseControlsCategoryFilter != -1);
                w.Write(_pauseControlsCategoryFilter == (int)InputActionCategory.Movement);
                w.Write(_pauseControlsCategoryFilter != (int)InputActionCategory.Movement);
                w.Write(_pauseControlsCategoryFilter == (int)InputActionCategory.Weapons);
                w.Write(_pauseControlsCategoryFilter != (int)InputActionCategory.Weapons);
                w.Write(_pauseControlsCategoryFilter == (int)InputActionCategory.Targeting);
                w.Write(_pauseControlsCategoryFilter != (int)InputActionCategory.Targeting);
                w.Write(_pauseControlsCategoryFilter == (int)InputActionCategory.System);
                w.Write(_pauseControlsCategoryFilter != (int)InputActionCategory.System);
                w.Write(_pauseControlsStatus);
                w.Write(_pauseControlsStatusColorKind == 0);
                w.Write(_pauseControlsStatusColorKind == 1);
                w.Write(_pauseControlsStatusColorKind == 2);
                w.Write(_pauseControlsStatusColorKind == 3);
                w.Write(_pauseControlsListening);
                w.Write(_pauseControlsSummary);
            });
    }

    public void OnMainMenuTextBlurred(string nodeId, string text)
    {
        string raw = text ?? string.Empty;
        switch (nodeId)
        {
            case "mm_callsign":
            {
                string sanitized = GameSettings.SanitizeCallsign(raw);
                bool stateChanged = !string.Equals(_callsign, sanitized, StringComparison.Ordinal);
                bool draftDiverged = !string.Equals(raw, sanitized, StringComparison.Ordinal);
                if (stateChanged)
                {
                    _callsign = sanitized;
                    PushMainMenuState();
                }
                if (draftDiverged)
                {
                    _ui?.ResetActiveSurfaceDrafts();
                }
                CallsignChanged?.Invoke(sanitized);
                break;
            }
            case "mm_server_name":
            {
                string trimmed = string.IsNullOrWhiteSpace(raw) ? "Rust to Dust" : raw.Trim();
                if (trimmed.Length > 48) trimmed = trimmed[..48];
                bool stateChanged = !string.Equals(_serverName, trimmed, StringComparison.Ordinal);
                bool draftDiverged = !string.Equals(raw, trimmed, StringComparison.Ordinal);
                if (stateChanged)
                {
                    _serverName = trimmed;
                    PushMainMenuState();
                }
                if (draftDiverged)
                {
                    _ui?.ResetActiveSurfaceDrafts();
                }
                break;
            }
            case "mm_port":
            {
                string trimmed = raw.Trim();
                if (trimmed.Length > 5) trimmed = trimmed[..5];
                bool stateChanged = !string.Equals(_portText, trimmed, StringComparison.Ordinal);
                bool draftDiverged = !string.Equals(raw, trimmed, StringComparison.Ordinal);
                if (stateChanged)
                {
                    _portText = trimmed;
                    PushMainMenuState();
                }
                if (draftDiverged)
                {
                    _ui?.ResetActiveSurfaceDrafts();
                }
                break;
            }
        }
    }

    public CommandResult HandleMainMenuCommand(CommandInvocation inv)
    {
        ApplyCapturedCallsignIfPresent(inv, notifyChanged: inv.Command == "mm_submit_callsign");

        switch (inv.Command)
        {
            case "mm_submit_callsign":
                PushMainMenuState();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_play_solo":
                SoloMenuRequested?.Invoke(_callsign);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_browser":
                ServerBrowserRequested?.Invoke(_callsign);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_toggle_host":
                SetHostPanelOpen(!_hostPanelOpen);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_toggle_customize":
                SetCustomizePanelOpen(!_customizePanelOpen);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_toggle_briefing":
                SetBriefingPanelOpen(!_briefingPanelOpen);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_briefing_close":
                SetBriefingPanelOpen(false);
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_select_cos_chassis":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_chassis", out string? chChoice) &&
                    !string.IsNullOrWhiteSpace(chChoice) &&
                    Catalog.ChassisById.TryGetValue(chChoice.Trim(), out ChassisSpec? spec))
                {
                    _previewChassisId = spec.Id;
                    PushMainMenuState();
                    PreviewChassisChanged?.Invoke(_previewChassisId);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_cos_livery":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_livery", out string? choice))
                {
                    ApplyCosmeticSlotSelection(CosmeticSlot.Livery, MainMenuSurfaceBuilder.FromOptionValue(choice));
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_cos_dorsal":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_dorsal", out string? choice))
                {
                    ApplyCosmeticSlotSelection(CosmeticSlot.DorsalBoltOn, MainMenuSurfaceBuilder.FromOptionValue(choice));
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_cos_shoulder":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_shoulder", out string? choice))
                {
                    ApplyCosmeticSlotSelection(CosmeticSlot.ShoulderBoltOn, MainMenuSurfaceBuilder.FromOptionValue(choice));
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_cos_pod":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_pod", out string? choice))
                {
                    ApplyCosmeticSlotSelection(CosmeticSlot.PodAccent, MainMenuSurfaceBuilder.FromOptionValue(choice));
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_cos_reset":
                if (!Equals(_cosmetics, CosmeticLoadout.Default))
                {
                    _cosmetics = CosmeticLoadout.Default;
                    PushMainMenuState();
                    CosmeticsChanged?.Invoke(_cosmetics);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_cos_link_or_refresh":
                if (_entitlementSnapshot.IsLinked)
                {
                    RefreshBifrostRequested?.Invoke();
                }
                else
                {
                    LinkBifrostRequested?.Invoke();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_unlink":
                UnlinkBifrostRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_claim_open":
                OpenClaimVerificationUrlRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_claim_copy":
                CopyClaimCodeRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_claim_cancel":
                CancelBifrostLinkRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_close":
                SetCustomizePanelOpen(false);
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_settings":
                _hostPanelOpen = false;
                _customizePanelOpen = false;
                _briefingPanelOpen = false;
                PushMainMenuState();
                SettingsRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_quit":
                QuitRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_select_host_map":
            {
                if (TryGetCapturedChoice(inv, "mm_host_map", out string? mapChoice))
                {
                    _hostMap = string.Equals(mapChoice, "desert", StringComparison.OrdinalIgnoreCase)
                        ? ArenaMapKind.Desert
                        : ArenaMapKind.Sion;
                    PushMainMenuState();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_host_squad":
            {
                if (TryGetCapturedChoice(inv, "mm_host_squad", out string? sqChoice) &&
                    byte.TryParse(sqChoice, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sq))
                {
                    _hostSquadSize = (byte)Math.Clamp((int)sq, 1, 4);
                    PushMainMenuState();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_toggle_list_public":
            {
                if (TryGetCapturedBool(inv, "mm_list_public", out bool val))
                {
                    _listPublic = val;
                    PushMainMenuState();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_submit_host_field":
            {
                ApplyCapturedHostFields(inv);
                PushMainMenuState();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_launch_host":
            {
                ApplyCapturedHostFields(inv);
                if (!int.TryParse(_portText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) ||
                    port is < 1 or > 65535)
                {
                    SetHostError("UDP port must be between 1 and 65535.");
                    return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
                }

                string serverName = string.IsNullOrWhiteSpace(_serverName) ? "Rust to Dust" : _serverName.Trim();
                SetHostError(null);
                HostLobbyRequested?.Invoke(port, serverName, _hostMap, _listPublic, _callsign, _hostSquadSize);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_cancel_host":
                SetHostPanelOpen(false);
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            default:
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);
        }
    }

    public CommandResult HandlePauseCommand(CommandInvocation inv)
    {
        switch (inv.Command)
        {
            case "pause_resume":
                _pauseBriefingOpen = false;
                if (_pauseControlsListening) PauseControlsCancelCaptureRequested?.Invoke();
                ResumeRequested?.Invoke();
                break;
            case "pause_toggle_briefing":
                if (_pauseControlsListening) PauseControlsCancelCaptureRequested?.Invoke();
                SetPauseBriefingOpen(!_pauseBriefingOpen);
                break;
            case "pause_briefing_close":
                if (_pauseControlsListening) PauseControlsCancelCaptureRequested?.Invoke();
                SetPauseBriefingOpen(false);
                break;
            case "pause_settings":
                _pauseBriefingOpen = false;
                if (_pauseControlsListening) PauseControlsCancelCaptureRequested?.Invoke();
                PushPauseState();
                SettingsRequested?.Invoke();
                break;
            case "pause_main_menu":
                _pauseBriefingOpen = false;
                if (_pauseControlsListening) PauseControlsCancelCaptureRequested?.Invoke();
                ReturnToMainMenuRequested?.Invoke();
                break;
            case "pause_quit":
                if (_pauseControlsListening) PauseControlsCancelCaptureRequested?.Invoke();
                QuitRequested?.Invoke();
                break;
            case "pause_ctrl_mode_kbm":
                PauseControlsModeRequested?.Invoke((int)ControlsInputMode.KeyboardMouse);
                break;
            case "pause_ctrl_mode_pad":
                PauseControlsModeRequested?.Invoke((int)ControlsInputMode.Gamepad);
                break;
            case "pause_ctrl_cat_all":
                PauseControlsCategoryRequested?.Invoke(-1);
                break;
            case "pause_ctrl_cat_move":
                PauseControlsCategoryRequested?.Invoke((int)InputActionCategory.Movement);
                break;
            case "pause_ctrl_cat_weap":
                PauseControlsCategoryRequested?.Invoke((int)InputActionCategory.Weapons);
                break;
            case "pause_ctrl_cat_targ":
                PauseControlsCategoryRequested?.Invoke((int)InputActionCategory.Targeting);
                break;
            case "pause_ctrl_cat_sys":
                PauseControlsCategoryRequested?.Invoke((int)InputActionCategory.System);
                break;
            case "pause_ctrl_unbind":
                PauseControlsUnbindRequested?.Invoke();
                break;
            case "pause_ctrl_cancel":
                PauseControlsCancelCaptureRequested?.Invoke();
                break;
            case "pause_ctrl_reset":
                PauseControlsResetDefaultsRequested?.Invoke();
                break;
        }
        return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);
    }

    private void ApplyCosmeticSlotSelection(CosmeticSlot slot, string id)
    {
        CosmeticLoadout next = CosmeticCatalog.Sanitize(_cosmetics.WithSlot(slot, id));
        if (!Equals(_cosmetics, next))
        {
            _cosmetics = next;
            PushMainMenuState();
            CosmeticsChanged?.Invoke(_cosmetics);
        }
    }

    private void ApplyCapturedCallsignIfPresent(CommandInvocation inv, bool notifyChanged)
    {
        if (TryGetCapturedText(inv, "mm_callsign", out string? raw))
        {
            string sanitized = GameSettings.SanitizeCallsign(raw);
            bool changed = !string.Equals(_callsign, sanitized, StringComparison.Ordinal);
            _callsign = sanitized;
            if (changed)
            {
                PushMainMenuState();
            }
            if (changed || notifyChanged)
            {
                CallsignChanged?.Invoke(sanitized);
            }
        }
    }

    private void ApplyCapturedHostFields(CommandInvocation inv)
    {
        if (TryGetCapturedText(inv, "mm_server_name", out string? rawName))
        {
            string trimmed = string.IsNullOrWhiteSpace(rawName) ? "Rust to Dust" : rawName.Trim();
            if (trimmed.Length > 48) trimmed = trimmed[..48];
            _serverName = trimmed;
        }
        if (TryGetCapturedText(inv, "mm_port", out string? rawPort))
        {
            string trimmed = (rawPort ?? string.Empty).Trim();
            if (trimmed.Length > 5) trimmed = trimmed[..5];
            _portText = trimmed;
        }
        if (TryGetCapturedChoice(inv, "mm_host_map", out string? mapChoice))
        {
            _hostMap = string.Equals(mapChoice, "desert", StringComparison.OrdinalIgnoreCase)
                ? ArenaMapKind.Desert
                : ArenaMapKind.Sion;
        }
        if (TryGetCapturedChoice(inv, "mm_host_squad", out string? sqChoice) &&
            byte.TryParse(sqChoice, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sq))
        {
            _hostSquadSize = (byte)Math.Clamp((int)sq, 1, 4);
        }
        if (TryGetCapturedBool(inv, "mm_list_public", out bool listPub))
        {
            _listPublic = listPub;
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

    private static bool TryGetCapturedChoice(CommandInvocation inv, string nodeId, out string? value)
    {
        for (int i = 0; i < inv.Captured.Length; i++)
        {
            if (string.Equals(inv.Captured[i].Node, nodeId, StringComparison.Ordinal) &&
                inv.Captured[i].Value is ChoiceValue cv)
            {
                value = cv.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryGetCapturedBool(CommandInvocation inv, string nodeId, out bool value)
    {
        for (int i = 0; i < inv.Captured.Length; i++)
        {
            if (string.Equals(inv.Captured[i].Node, nodeId, StringComparison.Ordinal) &&
                inv.Captured[i].Value is BoolValue bv)
            {
                value = bv.Value;
                return true;
            }
        }
        value = false;
        return false;
    }
}
