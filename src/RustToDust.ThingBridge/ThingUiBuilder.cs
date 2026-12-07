using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;

namespace RustToDust.ThingBridge;

/// <summary>
/// Industrial Imperial color palette and ergonomic Thing 2 <see cref="GameCult.Thing.Contract"/>
/// node builders for Rust to Dust UI surfaces.
/// </summary>
public static class ImperialThingPalette
{
    public static readonly Rgba BgDark = new(0x13, 0x16, 0x13, 0xFF);
    public static readonly Rgba BgInner = new(0x1B, 0x1F, 0x1B, 0xFF);
    public static readonly Rgba BgHover = new(0x24, 0x2B, 0x23, 0xFF);
    public static readonly Rgba BgPressed = new(0x2E, 0x37, 0x2C, 0xFF);
    public static readonly Rgba BorderCol = new(0x3E, 0x46, 0x38, 0xFF);
    public static readonly Rgba OliveCol = new(0x9B, 0xB0, 0x6A, 0xFF);
    public static readonly Rgba OrangeCol = new(0xE0, 0x8A, 0x4A, 0xFF);
    public static readonly Rgba TextLight = new(0xE4, 0xDF, 0xD2, 0xFF);
    public static readonly Rgba TextMuted = new(0x98, 0x94, 0x87, 0xFF);
    public static readonly Rgba CyanCol = new(0x44, 0xD9, 0xE8, 0xFF);
    public static readonly Rgba GoldCol = new(0xE6, 0xB8, 0x38, 0xFF);
    public static readonly Rgba RedCol = new(0xD9, 0x38, 0x29, 0xFF);
    public static readonly Rgba ScrimCol = new(8, 10, 8, 143);

    public static Rgba WithAlpha(Rgba c, byte alpha) => new(c.R, c.G, c.B, alpha);

    public static ThingRgba ToThingRgba(Rgba c) => new(c.R, c.G, c.B, c.A);

    public static void ApplyImperialTheme(
        ThingHostSession host,
        uint regularFontId,
        uint mediumFontId,
        uint boldFontId,
        float scrollbarWidth = 8f)
    {
        ReadOnlySpan<ThingThemeColorSpec> colors =
        [
            new("thing.surface", ToThingRgba(BgDark)),
            new("thing.error", ToThingRgba(RedCol)),
            new("thing.placeholder", ToThingRgba(WithAlpha(TextMuted, 165))),
            new("thing.scrim", ToThingRgba(ScrimCol)),
            new("thing.scrollbar.thumb", new ThingRgba(0x9B, 0xB0, 0x6A, 0x99)),
            new("thing.control.fill", ToThingRgba(BgInner)),
            new("thing.control.border", ToThingRgba(BorderCol)),
            new("thing.control.accent", ToThingRgba(CyanCol)),
            new("thing.control.text", ToThingRgba(TextLight)),
            new("thing.control.disabled", ToThingRgba(WithAlpha(BgDark, 166))),
            new("thing.plot.mark", ToThingRgba(CyanCol)),
            new("thing.focus", ToThingRgba(CyanCol)),
            new("thing.selection", new ThingRgba(0x2E, 0x4C, 0x52, 0xCC)),
            new("thing.caret", ToThingRgba(CyanCol)),
            new("thing.composition", new ThingRgba(0x44, 0xD9, 0xE8, 0x55)),
        ];

        ReadOnlySpan<ThingThemeStyleSpec> styles =
        [
            new("title", ToThingRgba(TextLight), boldFontId, 32f, Bold: true),
            new("subtitle", ToThingRgba(TextMuted), mediumFontId, 11f),
            new("heading", ToThingRgba(TextLight), boldFontId, 16f, Bold: true),
            new("heading_lg", ToThingRgba(TextLight), boldFontId, 20f, Bold: true),
            new("heading_lg_cyan", ToThingRgba(CyanCol), boldFontId, 20f, Bold: true),
            new("heading_xl", ToThingRgba(TextLight), boldFontId, 24f, Bold: true),
            new("heading_orange", ToThingRgba(OrangeCol), boldFontId, 16f, Bold: true),
            new("heading_gold", ToThingRgba(GoldCol), boldFontId, 14f, Bold: true),
            new("heading_cyan", ToThingRgba(CyanCol), boldFontId, 13f, Bold: true),
            new("heading_cyan_md", ToThingRgba(CyanCol), boldFontId, 14f, Bold: true),
            new("body", ToThingRgba(TextLight), regularFontId, 13f),
            new("body_sm", ToThingRgba(TextLight), regularFontId, 12f),
            new("body_white", new ThingRgba(0xFF, 0xFF, 0xFF, 0xFF), regularFontId, 12f),
            new("body_muted", ToThingRgba(TextMuted), regularFontId, 12f),
            new("body_cyan", ToThingRgba(CyanCol), regularFontId, 12f),
            new("body_olive", ToThingRgba(OliveCol), regularFontId, 12f),
            new("body_gold", ToThingRgba(GoldCol), regularFontId, 12f),
            new("body_orange", ToThingRgba(OrangeCol), regularFontId, 12f),
            new("body_red", ToThingRgba(RedCol), regularFontId, 12f),
            new("caption", ToThingRgba(TextMuted), regularFontId, 11f),
            new("caption_light", ToThingRgba(TextLight), regularFontId, 11f),
            new("caption_white", new ThingRgba(0xFF, 0xFF, 0xFF, 0xFF), regularFontId, 11f),
            new("caption_gold", ToThingRgba(GoldCol), mediumFontId, 11f),
            new("caption_muted", ToThingRgba(TextMuted), regularFontId, 10f),
            new("caption_cyan", ToThingRgba(CyanCol), regularFontId, 11f),
            new("caption_cyan_sm", ToThingRgba(CyanCol), regularFontId, 10f),
            new("caption_olive", ToThingRgba(OliveCol), regularFontId, 11f),
            new("caption_orange", ToThingRgba(OrangeCol), regularFontId, 11f),
            new("caption_red", ToThingRgba(RedCol), regularFontId, 11f),
            new("badge", ToThingRgba(OliveCol), boldFontId, 12f, Bold: true),
            new("badge_olive", ToThingRgba(OliveCol), boldFontId, 12f, Bold: true),
            new("badge_cyan", ToThingRgba(CyanCol), boldFontId, 12f, Bold: true),
            new("badge_gold", ToThingRgba(GoldCol), boldFontId, 12f, Bold: true),
            new("badge_orange", ToThingRgba(OrangeCol), boldFontId, 12f, Bold: true),
            new("badge_red", ToThingRgba(RedCol), boldFontId, 12f, Bold: true),
            new("badge_muted", ToThingRgba(TextMuted), mediumFontId, 11f),
            new("button", ToThingRgba(TextLight), mediumFontId, 14f, Bold: true),
            new("button_sm", ToThingRgba(TextLight), mediumFontId, 12f, Bold: true),
            new("button_xs", ToThingRgba(TextLight), mediumFontId, 11f, Bold: true),
            new("button_active", new ThingRgba(0xFF, 0xFF, 0xFF, 0xFF), boldFontId, 12f, Bold: true),
            new("button_xs_active", new ThingRgba(0xFF, 0xFF, 0xFF, 0xFF), boldFontId, 11f, Bold: true),
            new("button_muted", ToThingRgba(TextMuted), mediumFontId, 12f, Bold: false),
            new("button_xs_muted", ToThingRgba(TextMuted), mediumFontId, 11f, Bold: false),
            new("thing.text", ToThingRgba(TextLight), regularFontId, 13f),
            new("thing.text.placeholder", ToThingRgba(WithAlpha(TextMuted, 165)), regularFontId, 13f),
        ];

        host.SetTheme(colors, styles, scrollbarWidth);
    }
}

public static class ThingUiBuilder
{
    public const string EmptyPayloadSchema = "rtd.cmd.empty.v1";

    public static readonly Dimension AutoDim = new DimensionAuto();
    public static readonly Dimension ContentDim = new DimensionContent();
    public static readonly Size2 ZeroSize = new(Px(0), Px(0));
    public static readonly Size2 AutoSize = new(AutoDim, AutoDim);
    public static readonly Edges ZeroEdges = new(Px(0), Px(0), Px(0), Px(0));
    public static readonly Edges AutoEdges = new(AutoDim, AutoDim, AutoDim, AutoDim);
    public static readonly Paint EmptyPaint = new(null, null, 0.0);

    public static readonly BoolSource AlwaysVisible = new BoolLiteral(true);
    public static readonly BoolSource AlwaysHidden = new BoolLiteral(false);
    public static readonly BoolSource AlwaysEnabled = new BoolLiteral(true);
    public static readonly StateSource ItemState = new StateSourceItem();

    public static Rgba BlendRgb(Rgba a, Rgba b, double tA, byte alpha = 255)
    {
        double tB = 1.0 - tA;
        byte r = (byte)Math.Clamp((int)Math.Round(a.R * tA + b.R * tB), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(a.G * tA + b.G * tB), 0, 255);
        byte bl = (byte)Math.Clamp((int)Math.Round(a.B * tA + b.B * tB), 0, 255);
        return new Rgba(r, g, bl, alpha);
    }

    public static Dimension Px(double value) => new DimensionPx(value);
    public static Dimension Pct(double percentPoints) => new DimensionPercent(percentPoints);
    public static Dimension Fr(double value) => new DimensionFr(value);

    public static Edges Pad(double all) => new(Px(all), Px(all), Px(all), Px(all));
    public static Edges Pad(double horizontal, double vertical) => new(Px(vertical), Px(horizontal), Px(vertical), Px(horizontal));
    public static Edges Pad(double top, double right, double bottom, double left) => new(Px(top), Px(right), Px(bottom), Px(left));

    public static NodeCommon Common(string id, BoolSource? visible = null, TextSource? a11yLabel = null) =>
        new(id, visible ?? AlwaysVisible, a11yLabel);

    public static TextSource LiteralText(string text) => new TextLiteral(text);
    public static BoolSource LiteralBool(bool value) => new BoolLiteral(value);

    public static MemberPath Member(string name) => new(new MemberStep[] { new MemberName(name) });

    public static Bind BindMember(StateSource stateSource, string memberName, Format? format = null) =>
        new(stateSource, Member(memberName), format);

    public static TextSource StateBindText(StateSource stateSource, string memberName, Format? format = null) =>
        new TextSourceBound(stateSource, Member(memberName), format);

    public static BoolSource StateBindBool(StateSource stateSource, string memberName) =>
        new BoolSourceBound(stateSource, Member(memberName), null);

    public static CommandRef CmdRef(string commandId) => new CommandIdRef(commandId);

    public static CommandDecl Cmd(string id, params string[] captures) =>
        new(id, EmptyPayloadSchema, captures, null);

    public static BoxStyle MakeStyle(
        Direction? direction = null,
        double gapX = 0.0,
        double gapY = 0.0,
        Edges? padding = null,
        Edges? margin = null,
        Dimension? width = null,
        Dimension? height = null,
        Dimension? minWidth = null,
        Dimension? minHeight = null,
        Dimension? maxWidth = null,
        Dimension? maxHeight = null,
        Position? position = null,
        Edges? inset = null,
        Overflow? overflow = null,
        ItemAlign? alignItems = null,
        ItemAlign? alignSelf = null,
        ContentAlign? alignContent = null,
        ContentAlign? justifyContent = null,
        double grow = 0.0,
        double shrink = 1.0,
        Dimension? basis = null)
    {
        return new BoxStyle(
            display: new DisplayFlex(),
            direction: direction ?? new DirectionColumn(),
            wrap: new WrapNoWrap(),
            gap: new Size2(Px(gapX), Px(gapY)),
            padding: padding ?? ZeroEdges,
            margin: margin ?? ZeroEdges,
            size: new Size2(width ?? AutoDim, height ?? AutoDim),
            minSize: new Size2(minWidth ?? AutoDim, minHeight ?? AutoDim),
            maxSize: new Size2(maxWidth ?? AutoDim, maxHeight ?? AutoDim),
            position: position ?? new PositionRelative(),
            inset: inset ?? AutoEdges,
            overflow: overflow ?? new OverflowVisible(),
            alignItems: alignItems ?? new ItemAlignStretch(),
            alignSelf: alignSelf ?? new ItemAlignAuto(),
            alignContent: alignContent ?? new ContentAlignAuto(),
            justifyContent: justifyContent ?? new ContentAlignStart(),
            grow: grow,
            shrink: shrink,
            basis: basis ?? AutoDim,
            gridColumns: Array.Empty<Dimension>(),
            gridRows: Array.Empty<Dimension>());
    }

    public static BoxNode Col(
        string id,
        IReadOnlyList<Node> children,
        double gap = 0.0,
        Edges? padding = null,
        Edges? margin = null,
        Dimension? width = null,
        Dimension? height = null,
        Dimension? minWidth = null,
        Dimension? minHeight = null,
        ItemAlign? alignItems = null,
        ContentAlign? justifyContent = null,
        double grow = 0.0,
        double shrink = 1.0,
        Dimension? basis = null,
        Paint? paint = null,
        BoolSource? visible = null,
        Role? role = null,
        Overflow? overflow = null)
    {
        return new BoxNode(
            Common(id, visible),
            MakeStyle(
                direction: new DirectionColumn(),
                gapY: gap,
                padding: padding,
                margin: margin,
                width: width,
                height: height,
                minWidth: minWidth,
                minHeight: minHeight,
                overflow: overflow,
                alignItems: alignItems ?? new ItemAlignStretch(),
                justifyContent: justifyContent ?? new ContentAlignStart(),
                grow: grow,
                shrink: shrink,
                basis: basis),
            paint ?? EmptyPaint,
            role ?? new RoleGroup(),
            children);
    }

    public static BoxNode ScrollCol(
        string id,
        IReadOnlyList<Node> children,
        double gap = 4.0,
        Edges? padding = null,
        Dimension? width = null,
        Dimension? height = null,
        Dimension? minHeight = null,
        double grow = 1.0,
        Paint? paint = null,
        BoolSource? visible = null)
    {
        return Col(
            id,
            children,
            gap: gap,
            padding: padding,
            width: width,
            height: height,
            minHeight: minHeight,
            grow: grow,
            shrink: 1.0,
            basis: grow > 0.0 ? Px(0.0) : AutoDim,
            paint: paint,
            visible: visible,
            role: new RoleList(),
            overflow: new OverflowScroll());
    }

    public static RepeatNode Repeat(
        string id,
        CollectionSource collection,
        string keyMember,
        Node template,
        BoolSource? visible = null)
    {
        return new RepeatNode(Common(id, visible), collection, Member(keyMember), template);
    }

    public static EmbedNode Embed(
        string id,
        string slotKind,
        string slotId,
        double width,
        double height,
        BoolSource? visible = null)
    {
        return new EmbedNode(Common(id, visible), slotKind, slotId, width, height);
    }

    public static BoxNode Row(
        string id,
        IReadOnlyList<Node> children,
        double gap = 0.0,
        Edges? padding = null,
        Edges? margin = null,
        Dimension? width = null,
        Dimension? height = null,
        Dimension? minHeight = null,
        ItemAlign? alignItems = null,
        ContentAlign? justifyContent = null,
        double grow = 0.0,
        double shrink = 1.0,
        Paint? paint = null,
        BoolSource? visible = null)
    {
        return new BoxNode(
            Common(id, visible),
            MakeStyle(
                direction: new DirectionRow(),
                gapX: gap,
                padding: padding,
                margin: margin,
                width: width,
                height: height,
                minHeight: minHeight,
                alignItems: alignItems ?? new ItemAlignCenter(),
                justifyContent: justifyContent ?? new ContentAlignStart(),
                grow: grow,
                shrink: shrink),
            paint ?? EmptyPaint,
            new RoleGroup(),
            children);
    }

    /// <summary>
    /// Industrial Imperial panel with dark fill, border, and 4 pure-Thing corner L-bracket accent strips.
    /// Zero C# post-pass chrome shadowing: Taffy lays out and Thing renders every primitive.
    /// </summary>
    public static BoxNode ImperialPanel(
        string id,
        Rgba accentColor,
        IReadOnlyList<Node> contentChildren,
        double gap = 10.0,
        double padH = 18.0,
        double padV = 16.0,
        byte bgAlpha = 232,
        double borderWidth = 1.5,
        double cornerLen = 14.0,
        double cornerThick = 2.0,
        Dimension? width = null,
        Dimension? height = null,
        Edges? margin = null,
        BoolSource? visible = null)
    {
        var children = new List<Node>(8 + contentChildren.Count)
        {
            CornerBar($"{id}_c_tl_h", accentColor, cornerLen, cornerThick, top: Px(0), left: Px(0)),
            CornerBar($"{id}_c_tl_v", accentColor, cornerThick, cornerLen, top: Px(0), left: Px(0)),
            CornerBar($"{id}_c_tr_h", accentColor, cornerLen, cornerThick, top: Px(0), right: Px(0)),
            CornerBar($"{id}_c_tr_v", accentColor, cornerThick, cornerLen, top: Px(0), right: Px(0)),
            CornerBar($"{id}_c_br_h", accentColor, cornerLen, cornerThick, bottom: Px(0), right: Px(0)),
            CornerBar($"{id}_c_br_v", accentColor, cornerThick, cornerLen, bottom: Px(0), right: Px(0)),
            CornerBar($"{id}_c_bl_h", accentColor, cornerLen, cornerThick, bottom: Px(0), left: Px(0)),
            CornerBar($"{id}_c_bl_v", accentColor, cornerThick, cornerLen, bottom: Px(0), left: Px(0)),
        };

        for (int i = 0; i < contentChildren.Count; i++)
        {
            children.Add(contentChildren[i]);
        }

        var paint = new Paint(
            ImperialThingPalette.WithAlpha(ImperialThingPalette.BgDark, bgAlpha),
            new Border(ImperialThingPalette.BorderCol, borderWidth),
            0.0);

        return new BoxNode(
            Common(id, visible),
            MakeStyle(
                direction: new DirectionColumn(),
                gapY: gap,
                padding: Pad(padH, padV),
                margin: margin,
                width: width,
                height: height,
                alignItems: new ItemAlignStretch()),
            paint,
            new RoleRegion(),
            children);
    }

    private static BoxNode CornerBar(
        string id,
        Rgba color,
        double w,
        double h,
        Dimension? top = null,
        Dimension? right = null,
        Dimension? bottom = null,
        Dimension? left = null)
    {
        return new BoxNode(
            Common(id),
            MakeStyle(
                width: Px(w),
                height: Px(h),
                position: new PositionAbsolute(),
                inset: new Edges(top ?? AutoDim, right ?? AutoDim, bottom ?? AutoDim, left ?? AutoDim)),
            new Paint(color, null, 0.0),
            new RoleGroup(),
            Array.Empty<Node>());
    }

    public static BoxNode Divider(string id, Rgba? color = null)
    {
        var col = color ?? ImperialThingPalette.WithAlpha(ImperialThingPalette.BorderCol, 192);
        return new BoxNode(
            Common(id),
            MakeStyle(height: Px(1.0)),
            new Paint(col, null, 0.0),
            new RoleGroup(),
            Array.Empty<Node>());
    }

    public static TextNode Label(
        string id,
        string text,
        string styleToken = "body",
        bool wrap = false,
        int? maxLines = null,
        BoolSource? visible = null)
    {
        return new TextNode(Common(id, visible), LiteralText(text), styleToken, wrap, maxLines, selectable: false);
    }

    public static TextNode BoundLabel(
        string id,
        StateSource stateSource,
        string memberName,
        string styleToken = "body",
        bool wrap = false,
        int? maxLines = null,
        BoolSource? visible = null)
    {
        return new TextNode(Common(id, visible), StateBindText(stateSource, memberName), styleToken, wrap, maxLines, selectable: false);
    }

    public static BoxNode FixedBoundLabel(
        string id,
        StateSource stateSource,
        string memberName,
        double widthPx,
        string styleToken = "body_muted",
        BoolSource? visible = null)
    {
        return new BoxNode(
            Common($"{id}_box", visible),
            MakeStyle(
                direction: new DirectionRow(),
                width: Px(widthPx),
                minWidth: Px(widthPx),
                alignItems: new ItemAlignCenter(),
                shrink: 0.0),
            EmptyPaint,
            new RoleGroup(),
            new Node[] { BoundLabel(id, stateSource, memberName, styleToken) });
    }

    public static BoxNode FixedLabel(string id, string text, double widthPx, string styleToken = "body_muted")
    {
        return new BoxNode(
            Common($"{id}_box"),
            MakeStyle(
                direction: new DirectionRow(),
                width: Px(widthPx),
                minWidth: Px(widthPx),
                alignItems: new ItemAlignCenter(),
                shrink: 0.0),
            EmptyPaint,
            new RoleGroup(),
            new Node[] { Label(id, text, styleToken) });
    }

    public static BoxNode CenteredLabel(string id, TextSource content, string styleToken)
    {
        return new BoxNode(
            Common($"{id}_center"),
            MakeStyle(
                direction: new DirectionRow(),
                justifyContent: new ContentAlignCenter(),
                alignItems: new ItemAlignCenter()),
            EmptyPaint,
            new RoleGroup(),
            new Node[] { new TextNode(Common(id), content, styleToken, wrap: false, maxLines: 1, selectable: false) });
    }

    public static Node ImperialButton(
        string id,
        string text,
        string commandId,
        Rgba accentColor,
        double minHeight = 36.0,
        string textStyle = "button",
        double grow = 0.0,
        double? width = null,
        BoolSource? enabled = null,
        BoolSource? visible = null)
    {
        return ImperialButtonCore(
            id,
            LiteralText(text),
            commandId,
            accentColor,
            minHeight,
            textStyle,
            grow,
            width,
            enabled,
            visible);
    }

    public static Node ImperialBoundButton(
        string id,
        StateSource stateSource,
        string textMember,
        string commandId,
        Rgba accentColor,
        double minHeight = 36.0,
        string textStyle = "button",
        double grow = 0.0,
        double? width = null,
        BoolSource? enabled = null,
        BoolSource? visible = null)
    {
        return ImperialButtonCore(
            id,
            StateBindText(stateSource, textMember),
            commandId,
            accentColor,
            minHeight,
            textStyle,
            grow,
            width,
            enabled,
            visible);
    }

    private static Node ImperialButtonCore(
        string id,
        TextSource labelSource,
        string commandId,
        Rgba accentColor,
        double minHeight,
        string textStyle,
        double grow,
        double? width,
        BoolSource? enabled,
        BoolSource? visible)
    {
        var inner = new BoxNode(
            Common($"{id}_inner"),
            MakeStyle(
                direction: new DirectionRow(),
                padding: Pad(10.0, 6.0),
                width: width.HasValue ? Px(width.Value) : AutoDim,
                minWidth: width.HasValue ? Px(width.Value) : AutoDim,
                minHeight: Px(minHeight),
                alignItems: new ItemAlignCenter(),
                justifyContent: new ContentAlignCenter(),
                grow: 1.0),
            new Paint(
                ImperialThingPalette.BgInner,
                new Border(ImperialThingPalette.WithAlpha(accentColor, 170), 1.5),
                0.0),
            new RoleGroup(),
            new Node[] { new TextNode(Common($"{id}_lbl"), labelSource, textStyle, wrap: false, maxLines: 1, selectable: false) });

        var button = new ButtonNode(
            Common(id, visible, a11yLabel: labelSource),
            new Node[] { inner },
            CmdRef(commandId),
            enabled ?? AlwaysEnabled);

        if (grow > 0.0)
        {
            return new BoxNode(
                Common($"{id}_slot", visible),
                MakeStyle(
                    direction: new DirectionColumn(),
                    alignItems: new ItemAlignStretch(),
                    grow: grow,
                    shrink: 1.0,
                    basis: Px(0.0)),
                EmptyPaint,
                new RoleGroup(),
                new Node[] { button });
        }

        return button;
    }

    public static Node SegmentedButton(
        string id,
        string text,
        string commandId,
        Rgba accentColor,
        BoolSource isSelected,
        BoolSource isUnselected,
        double minHeight = 32.0,
        string activeTextStyle = "button_active",
        string inactiveTextStyle = "button_muted",
        double grow = 1.0,
        double? width = null,
        BoolSource? enabled = null,
        BoolSource? visible = null)
    {
        var activeBox = new BoxNode(
            Common($"{id}_on", isSelected),
            MakeStyle(
                direction: new DirectionRow(),
                padding: Pad(8.0, 5.0),
                width: width.HasValue ? Px(width.Value) : AutoDim,
                minWidth: width.HasValue ? Px(width.Value) : AutoDim,
                minHeight: Px(minHeight),
                alignItems: new ItemAlignCenter(),
                justifyContent: new ContentAlignCenter(),
                grow: 1.0),
            new Paint(
                BlendRgb(accentColor, ImperialThingPalette.BgPressed, 0.24),
                new Border(accentColor, 2.0),
                0.0),
            new RoleGroup(),
            new Node[] { Label($"{id}_lbl_on", text, activeTextStyle) });

        var inactiveBox = new BoxNode(
            Common($"{id}_off", isUnselected),
            MakeStyle(
                direction: new DirectionRow(),
                padding: Pad(8.0, 5.0),
                width: width.HasValue ? Px(width.Value) : AutoDim,
                minWidth: width.HasValue ? Px(width.Value) : AutoDim,
                minHeight: Px(minHeight),
                alignItems: new ItemAlignCenter(),
                justifyContent: new ContentAlignCenter(),
                grow: 1.0),
            new Paint(
                ImperialThingPalette.BgInner,
                new Border(ImperialThingPalette.BorderCol, 1.0),
                0.0),
            new RoleGroup(),
            new Node[] { Label($"{id}_lbl_off", text, inactiveTextStyle) });

        var button = new ButtonNode(
            Common(id, visible, a11yLabel: LiteralText(text)),
            new Node[] { activeBox, inactiveBox },
            CmdRef(commandId),
            enabled ?? AlwaysEnabled);

        if (grow > 0.0)
        {
            return new BoxNode(
                Common($"{id}_slot", visible),
                MakeStyle(
                    direction: new DirectionColumn(),
                    alignItems: new ItemAlignStretch(),
                    grow: grow,
                    shrink: 1.0,
                    basis: Px(0.0)),
                EmptyPaint,
                new RoleGroup(),
                new Node[] { button });
        }

        return button;
    }

    public static BoxNode TextInputField(
        string inputId,
        string placeholder,
        TextSource initial,
        string submitCommandId,
        double minHeight = 24.0,
        double? width = null)
    {
        var input = new TextInputNode(
            Common(inputId),
            multiline: false,
            new InputKindText(),
            LiteralText(placeholder),
            initial,
            CmdRef(submitCommandId));

        return new BoxNode(
            Common($"{inputId}_wrap"),
            MakeStyle(
                direction: new DirectionColumn(),
                width: width.HasValue ? Px(width.Value) : AutoDim,
                minWidth: width.HasValue ? Px(width.Value) : AutoDim,
                minHeight: Px(minHeight),
                alignItems: new ItemAlignStretch(),
                justifyContent: new ContentAlignCenter(),
                grow: width.HasValue ? 0.0 : 1.0,
                shrink: width.HasValue ? 0.0 : 1.0,
                basis: width.HasValue ? AutoDim : Px(0.0)),
            new Paint(ImperialThingPalette.BgInner, null, 0.0),
            new RoleGroup(),
            new Node[] { input });
    }

    public static BoxNode SelectField(
        string selectId,
        IReadOnlyList<SelectOption> options,
        StateSource stateSource,
        string valueMember,
        string onChangeCommandId,
        double minHeight = 24.0,
        double? width = null)
    {
        var select = new SelectNode(
            Common(selectId),
            new LiteralOptions(options),
            BindMember(stateSource, valueMember),
            CmdRef(onChangeCommandId));

        return new BoxNode(
            Common($"{selectId}_wrap"),
            MakeStyle(
                direction: new DirectionColumn(),
                width: width.HasValue ? Px(width.Value) : AutoDim,
                minWidth: width.HasValue ? Px(width.Value) : AutoDim,
                minHeight: Px(minHeight),
                alignItems: new ItemAlignStretch(),
                justifyContent: new ContentAlignCenter(),
                grow: width.HasValue ? 0.0 : 1.0,
                shrink: width.HasValue ? 0.0 : 1.0,
                basis: width.HasValue ? AutoDim : Px(0.0)),
            new Paint(ImperialThingPalette.BgInner, null, 0.0),
            new RoleGroup(),
            new Node[] { select });
    }

    public static BoxNode ToggleRow(
        string toggleId,
        string labelText,
        StateRef stateRef,
        string checkedMember,
        string onChangeCommandId,
        string labelStyle = "body")
    {
        var toggle = new ToggleNode(
            Common(toggleId, a11yLabel: LiteralText(labelText)),
            StateBindBool(stateRef, checkedMember),
            CmdRef(onChangeCommandId));

        var toggleWrap = new BoxNode(
            Common($"{toggleId}_wrap"),
            MakeStyle(width: Px(34.0), height: Px(20.0), shrink: 0.0),
            new Paint(ImperialThingPalette.BgInner, null, 0.0),
            new RoleGroup(),
            new Node[] { toggle });

        return Row(
            $"{toggleId}_row",
            new Node[]
            {
                toggleWrap,
                Label($"{toggleId}_lbl", labelText, labelStyle)
            },
            gap: 10.0,
            alignItems: new ItemAlignCenter());
    }
}
