using System;
using GameCult.Thing.Contract;
using RustToDust.Core;
using RustToDust.ThingBridge;
using ThingNode = GameCult.Thing.Contract.Node;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Client;

public static class LobbySurfaceBuilder
{
    public const string DefaultProviderId = "rtd.ui";
    public static readonly string LobbySurfaceKey = ThingKeys.SurfaceKey(DefaultProviderId, "lobby");

    public const string LobbyStateSchema = "rtd.lobby.state.v1";
    public const string LobbyStateKey = "rtd:state:lobby";
    public const string LobbySlotSchema = "rtd.lobby_slot.state.v1";
    public const string LobbySlotKeyPrefix = "rtd:state:lobby_slot:";

    public static readonly string[] LobbyStateMembers =
    {
        "panel_title",
        "mode_badge",
        "mode_cyan",
        "mode_orange",
        "mode_red",
        "countdown_text",
        "cd_cyan",
        "cd_gold",
        "cd_orange",
        "cd_red",
        "roster_summary",
        "map_val",
        "map_label",
        "seed_text",
        "squad_val",
        "squad_label",
        "weather_val",
        "weather_label",
        "tod_val",
        "tod_label",
        "weather_summary",
        "authority_note",
        "is_host",
        "is_not_host",
        "switch_squad_text",
        "can_switch_squad",
        "ready_text",
        "show_ready",
        "can_ready",
        "ready_on",
        "ready_off",
        "launch_text",
        "show_launch",
        "net_status",
        "selected_callsign",
        "selected_role_tag",
        "selected_weapon_tag",
        "selected_sig_tag",
        "selected_quip",
        "has_dossier",
        "aim_val",
        "agg_val",
        "col_val",
        "grd_val",
        "crf_val",
        "aim_0", "aim_1", "aim_2", "aim_3", "aim_4", "aim_5", "aim_6", "aim_7",
        "agg_0", "agg_1", "agg_2", "agg_3", "agg_4", "agg_5", "agg_6", "agg_7",
        "col_0", "col_1", "col_2", "col_3", "col_4", "col_5", "col_6", "col_7",
        "grd_0", "grd_1", "grd_2", "grd_3", "grd_4", "grd_5", "grd_6", "grd_7",
        "crf_0", "crf_1", "crf_2", "crf_3", "crf_4", "crf_5", "crf_6", "crf_7"
    };

    public static readonly string[] LobbySlotMembers =
    {
        "key",
        "slot_label",
        "squad_badge",
        "sq_0",
        "sq_1",
        "sq_2",
        "sq_3",
        "sq_4",
        "sq_5",
        "sq_muted",
        "name",
        "name_light",
        "name_white",
        "name_muted",
        "role_badge",
        "role_gold",
        "role_cyan",
        "role_muted",
        "ready_badge",
        "ready_olive",
        "ready_orange",
        "ready_muted",
        "is_local",
        "is_other_human",
        "is_bot",
        "is_selected",
        "role_short"
    };

    public static readonly Rgba[] SquadPalette =
    {
        new(0x52, 0xE3, 0xA8, 0xFF),
        ImperialThingPalette.CyanCol,
        ImperialThingPalette.GoldCol,
        ImperialThingPalette.OrangeCol,
        ImperialThingPalette.OliveCol,
        new(0xD6, 0x7C, 0xFF, 0xFF)
    };

    public static readonly SelectOption[] MapOptions =
    {
        new("sion", "SION (3KM ALPINE)"),
        new("desert", "DESERT RING")
    };

    public static readonly SelectOption[] SquadOptions =
    {
        new("1", "FFA (1)"),
        new("2", "DUO (2)"),
        new("3", "TRIO (3)"),
        new("4", "QUAD (4)")
    };

    public static readonly SelectOption[] WeatherOptions =
    {
        new("0", "LIVE SION (SIO)"),
        new("1", "CLEAR ALPINE"),
        new("2", "STORM BREAK"),
        new("3", "OVERCAST FOG"),
        new("4", "RAIN STORM"),
        new("5", "SNOW SQUALL")
    };

    public static readonly SelectOption[] TimeOfDayOptions =
    {
        new("0", "LIVE (SION CLOCK)"),
        new("1", "DAWN"),
        new("2", "DAYLIGHT"),
        new("3", "GOLDEN HOUR"),
        new("4", "DUSK"),
        new("5", "NIGHT")
    };

    public static int WeatherModeToOptionIndex(WeatherMode mode) => mode switch
    {
        WeatherMode.LiveSion => 0,
        WeatherMode.Clear => 1,
        WeatherMode.StormBreak => 2,
        WeatherMode.OvercastFog => 3,
        WeatherMode.RainStorm => 4,
        WeatherMode.SnowSquall => 5,
        _ => 1
    };

    public static WeatherMode OptionIndexToWeatherMode(int idx) => idx switch
    {
        0 => WeatherMode.LiveSion,
        1 => WeatherMode.Clear,
        2 => WeatherMode.StormBreak,
        3 => WeatherMode.OvercastFog,
        4 => WeatherMode.RainStorm,
        5 => WeatherMode.SnowSquall,
        _ => WeatherMode.Clear
    };

    public static int TimeOfDayToOptionIndex(TimeOfDayMode mode) => mode switch
    {
        TimeOfDayMode.Live => 0,
        TimeOfDayMode.Dawn => 1,
        TimeOfDayMode.Day => 2,
        TimeOfDayMode.GoldenHour => 3,
        TimeOfDayMode.Dusk => 4,
        TimeOfDayMode.Night => 5,
        _ => 2
    };

    public static TimeOfDayMode OptionIndexToTimeOfDay(int idx) => idx switch
    {
        0 => TimeOfDayMode.Live,
        1 => TimeOfDayMode.Dawn,
        2 => TimeOfDayMode.Day,
        3 => TimeOfDayMode.GoldenHour,
        4 => TimeOfDayMode.Dusk,
        5 => TimeOfDayMode.Night,
        _ => TimeOfDayMode.Day
    };

    public static SurfaceDocument BuildLobbySurface()
    {
        var st = new StateRef(DefaultProviderId, LobbyStateSchema, LobbyStateKey);

        var headerRow = Row("lobby_hdr_row", new ThingNode[]
        {
            BoundLabel("lobby_title", st, "panel_title", "heading_lg"),
            BoundLabel("lobby_mode_cyan", st, "mode_badge", "badge_cyan", visible: StateBindBool(st, "mode_cyan")),
            BoundLabel("lobby_mode_orange", st, "mode_badge", "badge_orange", visible: StateBindBool(st, "mode_orange")),
            BoundLabel("lobby_mode_red", st, "mode_badge", "badge_red", visible: StateBindBool(st, "mode_red"))
        }, gap: 12.0, justifyContent: new ContentAlignSpaceBetween());

        var countdownBannerFull = Col(
            "lobby_cd_wrap",
            new ThingNode[]
            {
                new BoxNode(
                    Common("lobby_cd_box"),
                    MakeStyle(
                        direction: new DirectionColumn(),
                        width: Pct(100.0),
                        maxWidth: Px(994.0),
                        overflow: new OverflowClip(),
                        padding: Pad(12.0, 8.0),
                        alignItems: new ItemAlignStretch(),
                        justifyContent: new ContentAlignCenter()),
                    new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.GoldCol, 1.0), 0.0),
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("lobby_cd_lbl_c", st, "countdown_text", "heading_cyan", wrap: true, maxLines: 2, visible: StateBindBool(st, "cd_cyan")),
                        BoundLabel("lobby_cd_lbl_g", st, "countdown_text", "heading_gold", wrap: true, maxLines: 2, visible: StateBindBool(st, "cd_gold")),
                        BoundLabel("lobby_cd_lbl_o", st, "countdown_text", "heading_orange", wrap: true, maxLines: 2, visible: StateBindBool(st, "cd_orange")),
                        BoundLabel("lobby_cd_lbl_r", st, "countdown_text", "body_red", wrap: true, maxLines: 2, visible: StateBindBool(st, "cd_red"))
                    })
            });

        var slotInner = new BoxNode(
            Common("lobby_slot_frame"),
            MakeStyle(
                direction: new DirectionRow(),
                gapX: 8.0,
                padding: Pad(8.0, 3.0),
                minHeight: Px(25.0),
                alignItems: new ItemAlignCenter(),
                grow: 1.0),
            new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.WithAlpha(ImperialThingPalette.BorderCol, 140), 1.0), 0.0),
            new RoleListItem(),
            new ThingNode[]
            {
                new BoxNode(
                    Common("lobby_slot_local_bg", StateBindBool(ItemState, "is_local")),
                    MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                    new Paint(ImperialThingPalette.BgHover, new Border(ImperialThingPalette.CyanCol, 1.0), 0.0),
                    new RoleGroup(),
                    Array.Empty<ThingNode>()),
                new BoxNode(
                    Common("lobby_slot_human_bg", StateBindBool(ItemState, "is_other_human")),
                    MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                    new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.BorderCol, 1.0), 0.0),
                    new RoleGroup(),
                    Array.Empty<ThingNode>()),
                new BoxNode(
                    Common("lobby_slot_sel_bg", StateBindBool(ItemState, "is_selected")),
                    MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                    new Paint(ImperialThingPalette.BgPressed, new Border(ImperialThingPalette.GoldCol, 1.5), 0.0),
                    new RoleGroup(),
                    Array.Empty<ThingNode>()),

                FixedBoundLabel("ls_idx", ItemState, "slot_label", 60.0, "caption"),

                new BoxNode(
                    Common("ls_sq_box"),
                    MakeStyle(direction: new DirectionRow(), width: Px(54.0), minWidth: Px(54.0), alignItems: new ItemAlignCenter(), shrink: 0.0),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("ls_sq_0", ItemState, "squad_badge", "caption_olive", visible: StateBindBool(ItemState, "sq_0")),
                        BoundLabel("ls_sq_1", ItemState, "squad_badge", "caption_cyan", visible: StateBindBool(ItemState, "sq_1")),
                        BoundLabel("ls_sq_2", ItemState, "squad_badge", "caption_gold", visible: StateBindBool(ItemState, "sq_2")),
                        BoundLabel("ls_sq_3", ItemState, "squad_badge", "caption_orange", visible: StateBindBool(ItemState, "sq_3")),
                        BoundLabel("ls_sq_4", ItemState, "squad_badge", "caption_olive", visible: StateBindBool(ItemState, "sq_4")),
                        BoundLabel("ls_sq_5", ItemState, "squad_badge", "caption_cyan", visible: StateBindBool(ItemState, "sq_5")),
                        BoundLabel("ls_sq_m", ItemState, "squad_badge", "caption", visible: StateBindBool(ItemState, "sq_muted"))
                    }),

                new BoxNode(
                    Common("ls_name_box"),
                    MakeStyle(direction: new DirectionRow(), grow: 1.0, shrink: 1.0, basis: Px(0.0), alignItems: new ItemAlignCenter()),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("ls_name_l", ItemState, "name", "body_sm", visible: StateBindBool(ItemState, "name_light")),
                        BoundLabel("ls_name_w", ItemState, "name", "body_white", visible: StateBindBool(ItemState, "name_white")),
                        BoundLabel("ls_name_m", ItemState, "name", "body_muted", visible: StateBindBool(ItemState, "name_muted"))
                    }),

                new BoxNode(
                    Common("ls_role_box"),
                    MakeStyle(direction: new DirectionRow(), width: Px(104.0), minWidth: Px(104.0), justifyContent: new ContentAlignEnd(), alignItems: new ItemAlignCenter(), shrink: 0.0),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("ls_role_g", ItemState, "role_badge", "caption_gold", visible: StateBindBool(ItemState, "role_gold")),
                        BoundLabel("ls_role_c", ItemState, "role_badge", "caption_cyan", visible: StateBindBool(ItemState, "role_cyan")),
                        BoundLabel("ls_role_m", ItemState, "role_badge", "caption", visible: StateBindBool(ItemState, "role_muted"))
                    }),

                new BoxNode(
                    Common("ls_rdy_box"),
                    MakeStyle(direction: new DirectionRow(), width: Px(72.0), minWidth: Px(72.0), justifyContent: new ContentAlignEnd(), alignItems: new ItemAlignCenter(), shrink: 0.0),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("ls_rdy_ol", ItemState, "ready_badge", "caption_olive", visible: StateBindBool(ItemState, "ready_olive")),
                        BoundLabel("ls_rdy_or", ItemState, "ready_badge", "caption_orange", visible: StateBindBool(ItemState, "ready_orange")),
                        BoundLabel("ls_rdy_m", ItemState, "ready_badge", "caption", visible: StateBindBool(ItemState, "ready_muted"))
                    })
            });

        var slotTemplate = new ButtonNode(
            Common("lobby_slot_btn"),
            new ThingNode[] { slotInner },
            CmdRef("lobby_select_slot"),
            AlwaysEnabled);

        static ThingNode BuildStatPipRow(StateRef stRef, string idPrefix, string label, string memberPrefix, string valMember, Rgba fillCol)
        {
            var pips = new ThingNode[8];
            for (int p = 0; p < 8; p++)
            {
                pips[p] = new BoxNode(
                    Common($"{idPrefix}_pip_bg_{p}"),
                    MakeStyle(width: Px(13.0), height: Px(7.0)),
                    new Paint(ImperialThingPalette.BgDark, new Border(ImperialThingPalette.BorderCol, 1.0), 0.0),
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        new BoxNode(
                            Common($"{idPrefix}_pip_on_{p}", StateBindBool(stRef, $"{memberPrefix}_{p}")),
                            MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                            new Paint(fillCol, null, 0.0),
                            new RoleGroup(),
                            Array.Empty<ThingNode>())
                    });
            }

            return Row($"{idPrefix}_row", new ThingNode[]
            {
                FixedLabel($"{idPrefix}_lbl", label, 34.0, "caption_gold"),
                new BoxNode(
                    Common($"{idPrefix}_bar"),
                    MakeStyle(direction: new DirectionRow(), gapX: 2.0, alignItems: new ItemAlignCenter()),
                    EmptyPaint,
                    new RoleGroup(),
                    pips),
                FixedBoundLabel($"{idPrefix}_val", stRef, valMember, 22.0, "caption_light")
            }, gap: 6.0);
        }

        var dossierPanel = new BoxNode(
            Common("lobby_dossier_card", StateBindBool(st, "has_dossier")),
            MakeStyle(
                direction: new DirectionColumn(),
                gapY: 4.0,
                padding: Pad(10.0, 7.0),
                alignItems: new ItemAlignStretch()),
            new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.WithAlpha(ImperialThingPalette.GoldCol, 180), 1.0), 0.0),
            new RoleGroup(),
            new ThingNode[]
            {
                Row("lobby_dos_hdr", new ThingNode[]
                {
                    Label("lobby_dos_kicker", "CONTENDER DOSSIER", "caption_orange"),
                    BoundLabel("lobby_dos_name", st, "selected_callsign", "heading_gold"),
                    BoundLabel("lobby_dos_role", st, "selected_role_tag", "caption_cyan"),
                    BoundLabel("lobby_dos_wpn", st, "selected_weapon_tag", "caption_olive"),
                    BoundLabel("lobby_dos_sig", st, "selected_sig_tag", "caption")
                }, gap: 8.0),
                BoundLabel("lobby_dos_quip", st, "selected_quip", "caption_light"),
                Row("lobby_dos_stats_grid", new ThingNode[]
                {
                    Col("lobby_dos_col_l", new ThingNode[]
                    {
                        BuildStatPipRow(st, "dos_aim", "AIM", "aim", "aim_val", ImperialThingPalette.CyanCol),
                        BuildStatPipRow(st, "dos_agg", "AGG", "agg", "agg_val", ImperialThingPalette.OrangeCol),
                        BuildStatPipRow(st, "dos_col", "COL", "col", "col_val", ImperialThingPalette.OliveCol)
                    }, gap: 3.0, grow: 1.0),
                    Col("lobby_dos_col_r", new ThingNode[]
                    {
                        BuildStatPipRow(st, "dos_grd", "GRD", "grd", "grd_val", ImperialThingPalette.GoldCol),
                        BuildStatPipRow(st, "dos_crf", "CRF", "crf", "crf_val", ImperialThingPalette.TextLight)
                    }, gap: 3.0, grow: 1.0)
                }, gap: 14.0, alignItems: new ItemAlignStart())
            });

        var leftCol = new BoxNode(
            Common("lobby_left_col"),
            MakeStyle(
                direction: new DirectionColumn(),
                gapY: 3.0,
                grow: 1.35,
                shrink: 1.0,
                basis: Px(0.0),
                alignItems: new ItemAlignStretch()),
            EmptyPaint,
            new RoleGroup(),
            new ThingNode[]
            {
                Label("lobby_roster_hdr", "CONTENDERS", "caption_orange"),
                Repeat(
                    "lobby_slots_repeat",
                    new RecordsSource(DefaultProviderId, LobbySlotSchema, LobbySlotKeyPrefix),
                    "key",
                    slotTemplate),
                BoundLabel("lobby_roster_summary", st, "roster_summary", "caption_olive"),
                dossierPanel
            });

        const double cfgLabelW = 106.0;
        var rightCol = new BoxNode(
            Common("lobby_right_col"),
            MakeStyle(
                direction: new DirectionColumn(),
                gapY: 6.0,
                grow: 1.0,
                shrink: 1.0,
                basis: Px(0.0),
                alignItems: new ItemAlignStretch()),
            EmptyPaint,
            new RoleGroup(),
            new ThingNode[]
            {
                Label("lobby_cfg_hdr", "MATCH SETTINGS", "caption_gold"),
                Divider("lobby_cfg_div1"),

                Row("lobby_map_row", new ThingNode[]
                {
                    FixedLabel("lobby_map_lbl", "MAP", cfgLabelW, "body_muted"),
                    SelectField("lobby_map", MapOptions, st, "map_val", "lobby_select_map"),
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_map_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_map_ro_lbl", "MAP", cfgLabelW, "body_muted"),
                    BoundLabel("lobby_map_ro_val", st, "map_label", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                Row("lobby_seed_row", new ThingNode[]
                {
                    FixedLabel("lobby_seed_lbl", "SEED", cfgLabelW, "body_muted"),
                    TextInputField("lobby_seed", "42", StateBindText(st, "seed_text"), "lobby_submit_seed"),
                    ImperialButton("lobby_btn_rnd", "RND", "lobby_random_seed", ImperialThingPalette.BorderCol, minHeight: 26.0, textStyle: "button_sm", width: 54.0)
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_seed_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_seed_ro_lbl", "SEED", cfgLabelW, "body_muted"),
                    BoundLabel("lobby_seed_ro_val", st, "seed_text", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                Row("lobby_squad_row", new ThingNode[]
                {
                    FixedLabel("lobby_squad_lbl", "SQUAD", cfgLabelW, "body_muted"),
                    SelectField("lobby_squad", SquadOptions, st, "squad_val", "lobby_select_squad")
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_squad_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_squad_ro_lbl", "SQUAD", cfgLabelW, "body_muted"),
                    BoundLabel("lobby_squad_ro_val", st, "squad_label", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                Row("lobby_weather_row", new ThingNode[]
                {
                    FixedLabel("lobby_weather_lbl", "WEATHER", cfgLabelW, "body_muted"),
                    SelectField("lobby_weather", WeatherOptions, st, "weather_val", "lobby_select_weather")
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_weather_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_weather_ro_lbl", "WEATHER", cfgLabelW, "body_muted"),
                    BoundLabel("lobby_weather_ro_val", st, "weather_label", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                Row("lobby_tod_row", new ThingNode[]
                {
                    FixedLabel("lobby_tod_lbl", "TIME OF DAY", cfgLabelW, "body_muted"),
                    SelectField("lobby_tod", TimeOfDayOptions, st, "tod_val", "lobby_select_tod")
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_tod_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_tod_ro_lbl", "TIME OF DAY", cfgLabelW, "body_muted"),
                    BoundLabel("lobby_tod_ro_val", st, "tod_label", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                BoundLabel("lobby_weather_telem", st, "weather_summary", "caption_cyan_sm", wrap: true),

                ImperialButton("lobby_btn_apply", "APPLY SEED", "lobby_apply", ImperialThingPalette.GoldCol, minHeight: 30.0, textStyle: "button_sm", enabled: StateBindBool(st, "is_host"), visible: StateBindBool(st, "is_host")),

                BoundLabel("lobby_auth_client", st, "authority_note", "caption", wrap: true, visible: StateBindBool(st, "is_not_host")),

                Divider("lobby_cfg_div2"),
                new BoxNode(Common("lobby_spacer"), MakeStyle(grow: 1.0), EmptyPaint, new RoleGroup(), Array.Empty<ThingNode>()),

                ImperialBoundButton("lobby_btn_switch_sq", st, "switch_squad_text", "lobby_switch_squad", SquadPalette[0], minHeight: 34.0, textStyle: "button_sm", enabled: StateBindBool(st, "can_switch_squad")),
                ImperialBoundButton("lobby_btn_ready_on", st, "ready_text", "lobby_ready", ImperialThingPalette.OliveCol, minHeight: 36.0, textStyle: "button", enabled: StateBindBool(st, "can_ready"), visible: StateBindBool(st, "ready_on")),
                ImperialBoundButton("lobby_btn_ready_off", st, "ready_text", "lobby_ready", ImperialThingPalette.CyanCol, minHeight: 36.0, textStyle: "button", enabled: StateBindBool(st, "can_ready"), visible: StateBindBool(st, "ready_off")),
                ImperialBoundButton("lobby_btn_launch", st, "launch_text", "lobby_launch", ImperialThingPalette.OliveCol, minHeight: 36.0, textStyle: "button", enabled: StateBindBool(st, "is_host"), visible: StateBindBool(st, "show_launch")),
                ImperialButton("lobby_btn_leave", "LEAVE TO MENU", "lobby_leave", ImperialThingPalette.RedCol, minHeight: 34.0, textStyle: "button_sm")
            });

        var bodyRow = Row("lobby_body_row", new ThingNode[] { leftCol, rightCol }, gap: 16.0, alignItems: new ItemAlignStretch(), grow: 1.0);

        var panel = ImperialPanel(
            "lobby_panel",
            ImperialThingPalette.CyanCol,
            new ThingNode[]
            {
                headerRow,
                countdownBannerFull,
                bodyRow,
                BoundLabel("lobby_net_status", st, "net_status", "caption", wrap: true)
            },
            gap: 10.0,
            padH: 18.0,
            padV: 16.0,
            bgAlpha: 235,
            borderWidth: 2.0,
            cornerLen: 18.0,
            width: Px(1030.0),
            height: Px(676.0));

        var scrim = Col(
            "lobby_scrim",
            new ThingNode[] { panel },
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignCenter(),
            justifyContent: new ContentAlignCenter(),
            paint: new Paint(new Rgba(8, 10, 8, 92), null, 0.0),
            role: new RoleDialog());

        return new SurfaceDocument(
            DefaultProviderId,
            "lobby",
            version: 1,
            title: "Match Lobby",
            root: scrim,
            commands: new[]
            {
                Cmd("lobby_select_map", "lobby_map"),
                Cmd("lobby_select_squad", "lobby_squad"),
                Cmd("lobby_submit_seed", "lobby_seed"),
                Cmd("lobby_apply", "lobby_map", "lobby_seed", "lobby_squad"),
                Cmd("lobby_random_seed"),
                Cmd("lobby_select_weather", "lobby_weather"),
                Cmd("lobby_select_tod", "lobby_tod"),
                Cmd("lobby_switch_squad"),
                Cmd("lobby_ready"),
                Cmd("lobby_launch"),
                Cmd("lobby_leave"),
                Cmd("lobby_select_slot")
            });
    }
}
