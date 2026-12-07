using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using GameCult.Thing.Contract;
using MessagePack;
using RustToDust.Client;
using RustToDust.HbGpu;
using RustToDust.ThingBridge;
using Xunit;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Tests;

public sealed class ThingBridgeTests
{
    private static string ResolveKryptonFontPath()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(dir, "assets", "fonts", "Krypton.ttf");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            string? parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent == dir)
            {
                break;
            }
            dir = parent;
        }
        throw new FileNotFoundException("Could not locate assets/fonts/Krypton.ttf from test output directory.");
    }

    private static int OffsetOf<T>(string fieldName) where T : struct =>
        (int)Marshal.OffsetOf<T>(fieldName);

    [Fact]
    public void AbiStructLayoutsMatchHeader()
    {
        Assert.Equal(1u, ThingNative.thing_ffi_abi_version());

        // 1. ThingRgba (4 B)
        Assert.Equal(4, Marshal.SizeOf<ThingRgba>());
        Assert.Equal(0, OffsetOf<ThingRgba>(nameof(ThingRgba.R)));
        Assert.Equal(1, OffsetOf<ThingRgba>(nameof(ThingRgba.G)));
        Assert.Equal(2, OffsetOf<ThingRgba>(nameof(ThingRgba.B)));
        Assert.Equal(3, OffsetOf<ThingRgba>(nameof(ThingRgba.A)));

        // 2. ThingSpan (8 B)
        Assert.Equal(8, Marshal.SizeOf<ThingSpan>());
        Assert.Equal(0, OffsetOf<ThingSpan>(nameof(ThingSpan.Off)));
        Assert.Equal(4, OffsetOf<ThingSpan>(nameof(ThingSpan.Len)));

        // 3. ThingGlyph (12 B)
        Assert.Equal(12, Marshal.SizeOf<ThingGlyph>());
        Assert.Equal(0, OffsetOf<ThingGlyph>(nameof(ThingGlyph.Id)));
        Assert.Equal(4, OffsetOf<ThingGlyph>(nameof(ThingGlyph.X)));
        Assert.Equal(8, OffsetOf<ThingGlyph>(nameof(ThingGlyph.Y)));

        // 4. ThingPoint (8 B)
        Assert.Equal(8, Marshal.SizeOf<ThingPoint>());
        Assert.Equal(0, OffsetOf<ThingPoint>(nameof(ThingPoint.X)));
        Assert.Equal(4, OffsetOf<ThingPoint>(nameof(ThingPoint.Y)));

        // 5. ThingCmd (48 B)
        Assert.Equal(48, Marshal.SizeOf<ThingCmd>());
        Assert.Equal(0, OffsetOf<ThingCmd>(nameof(ThingCmd.Kind)));
        Assert.Equal(4, OffsetOf<ThingCmd>(nameof(ThingCmd.Color)));
        Assert.Equal(8, OffsetOf<ThingCmd>(nameof(ThingCmd.X)));
        Assert.Equal(12, OffsetOf<ThingCmd>(nameof(ThingCmd.Y)));
        Assert.Equal(16, OffsetOf<ThingCmd>(nameof(ThingCmd.W)));
        Assert.Equal(20, OffsetOf<ThingCmd>(nameof(ThingCmd.H)));
        Assert.Equal(24, OffsetOf<ThingCmd>(nameof(ThingCmd.RadiusOrSize)));
        Assert.Equal(28, OffsetOf<ThingCmd>(nameof(ThingCmd.StrokeWidth)));
        Assert.Equal(32, OffsetOf<ThingCmd>(nameof(ThingCmd.Off1)));
        Assert.Equal(36, OffsetOf<ThingCmd>(nameof(ThingCmd.Len1)));
        Assert.Equal(40, OffsetOf<ThingCmd>(nameof(ThingCmd.Off2)));
        Assert.Equal(44, OffsetOf<ThingCmd>(nameof(ThingCmd.Len2)));

        // 6. ThingIme (64 B)
        Assert.Equal(64, Marshal.SizeOf<ThingIme>());
        Assert.Equal(0, OffsetOf<ThingIme>(nameof(ThingIme.Active)));
        Assert.Equal(4, OffsetOf<ThingIme>(nameof(ThingIme.Multiline)));
        Assert.Equal(8, OffsetOf<ThingIme>(nameof(ThingIme.CaretX)));
        Assert.Equal(12, OffsetOf<ThingIme>(nameof(ThingIme.CaretY)));
        Assert.Equal(16, OffsetOf<ThingIme>(nameof(ThingIme.CaretW)));
        Assert.Equal(20, OffsetOf<ThingIme>(nameof(ThingIme.CaretH)));
        Assert.Equal(24, OffsetOf<ThingIme>(nameof(ThingIme.Node)));
        Assert.Equal(32, OffsetOf<ThingIme>(nameof(ThingIme.Text)));
        Assert.Equal(40, OffsetOf<ThingIme>(nameof(ThingIme.WindowStart)));
        Assert.Equal(44, OffsetOf<ThingIme>(nameof(ThingIme.SelectionStart)));
        Assert.Equal(48, OffsetOf<ThingIme>(nameof(ThingIme.SelectionEnd)));
        Assert.Equal(52, OffsetOf<ThingIme>(nameof(ThingIme.HasComposition)));
        Assert.Equal(56, OffsetOf<ThingIme>(nameof(ThingIme.CompositionStart)));
        Assert.Equal(60, OffsetOf<ThingIme>(nameof(ThingIme.CompositionEnd)));

        // 7. ThingEffect (20 B)
        Assert.Equal(20, Marshal.SizeOf<ThingEffect>());
        Assert.Equal(0, OffsetOf<ThingEffect>(nameof(ThingEffect.Kind)));
        Assert.Equal(4, OffsetOf<ThingEffect>(nameof(ThingEffect.Target)));
        Assert.Equal(12, OffsetOf<ThingEffect>(nameof(ThingEffect.ResumeBytes)));

        // 8. ThingDiagnostic (32 B)
        Assert.Equal(32, Marshal.SizeOf<ThingDiagnostic>());
        Assert.Equal(0, OffsetOf<ThingDiagnostic>(nameof(ThingDiagnostic.Code)));
        Assert.Equal(4, OffsetOf<ThingDiagnostic>(nameof(ThingDiagnostic.HasNode)));
        Assert.Equal(8, OffsetOf<ThingDiagnostic>(nameof(ThingDiagnostic.Surface)));
        Assert.Equal(16, OffsetOf<ThingDiagnostic>(nameof(ThingDiagnostic.Node)));
        Assert.Equal(24, OffsetOf<ThingDiagnostic>(nameof(ThingDiagnostic.Detail)));

        // 9. ThingConfirming (56 B)
        Assert.Equal(56, Marshal.SizeOf<ThingConfirming>());
        Assert.Equal(0, OffsetOf<ThingConfirming>(nameof(ThingConfirming.SurfacePtr)));
        Assert.Equal(8, OffsetOf<ThingConfirming>(nameof(ThingConfirming.NodePtr)));
        Assert.Equal(16, OffsetOf<ThingConfirming>(nameof(ThingConfirming.CommandPtr)));
        Assert.Equal(24, OffsetOf<ThingConfirming>(nameof(ThingConfirming.TextPtr)));
        Assert.Equal(32, OffsetOf<ThingConfirming>(nameof(ThingConfirming.Active)));
        Assert.Equal(36, OffsetOf<ThingConfirming>(nameof(ThingConfirming.SurfaceLen)));
        Assert.Equal(40, OffsetOf<ThingConfirming>(nameof(ThingConfirming.NodeLen)));
        Assert.Equal(44, OffsetOf<ThingConfirming>(nameof(ThingConfirming.CommandLen)));
        Assert.Equal(48, OffsetOf<ThingConfirming>(nameof(ThingConfirming.TextLen)));
        Assert.Equal(52, OffsetOf<ThingConfirming>(nameof(ThingConfirming.Pad)));

        // 10. ThingInput (72 B)
        Assert.Equal(72, Marshal.SizeOf<ThingInput>());
        Assert.Equal(0, OffsetOf<ThingInput>(nameof(ThingInput.TextPtr)));
        Assert.Equal(8, OffsetOf<ThingInput>(nameof(ThingInput.Kind)));
        Assert.Equal(12, OffsetOf<ThingInput>(nameof(ThingInput.TextLen)));
        Assert.Equal(16, OffsetOf<ThingInput>(nameof(ThingInput.X)));
        Assert.Equal(20, OffsetOf<ThingInput>(nameof(ThingInput.Y)));
        Assert.Equal(24, OffsetOf<ThingInput>(nameof(ThingInput.Dx)));
        Assert.Equal(28, OffsetOf<ThingInput>(nameof(ThingInput.Dy)));
        Assert.Equal(32, OffsetOf<ThingInput>(nameof(ThingInput.Modifiers)));
        Assert.Equal(36, OffsetOf<ThingInput>(nameof(ThingInput.Button)));
        Assert.Equal(40, OffsetOf<ThingInput>(nameof(ThingInput.WheelUnit)));
        Assert.Equal(44, OffsetOf<ThingInput>(nameof(ThingInput.KeyKind)));
        Assert.Equal(48, OffsetOf<ThingInput>(nameof(ThingInput.KeyCode)));
        Assert.Equal(52, OffsetOf<ThingInput>(nameof(ThingInput.Repeat)));
        Assert.Equal(56, OffsetOf<ThingInput>(nameof(ThingInput.Focused)));
        Assert.Equal(60, OffsetOf<ThingInput>(nameof(ThingInput.HasCursor)));
        Assert.Equal(64, OffsetOf<ThingInput>(nameof(ThingInput.CursorStart)));
        Assert.Equal(68, OffsetOf<ThingInput>(nameof(ThingInput.CursorEnd)));

        // 11. ThingThemeColor (16 B)
        Assert.Equal(16, Marshal.SizeOf<ThingThemeColor>());
        Assert.Equal(0, OffsetOf<ThingThemeColor>(nameof(ThingThemeColor.NamePtr)));
        Assert.Equal(8, OffsetOf<ThingThemeColor>(nameof(ThingThemeColor.NameLen)));
        Assert.Equal(12, OffsetOf<ThingThemeColor>(nameof(ThingThemeColor.Color)));

        // 12. ThingThemeStyle (40 B)
        Assert.Equal(40, Marshal.SizeOf<ThingThemeStyle>());
        Assert.Equal(0, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.NamePtr)));
        Assert.Equal(8, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.NameLen)));
        Assert.Equal(12, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.Color)));
        Assert.Equal(16, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.HasFont)));
        Assert.Equal(20, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.FontId)));
        Assert.Equal(24, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.Size)));
        Assert.Equal(28, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.Bold)));
        Assert.Equal(32, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.Italic)));
        Assert.Equal(36, OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle.Underline)));

        // 13. ThingStateMember (16 B)
        Assert.Equal(16, Marshal.SizeOf<ThingStateMember>());
        Assert.Equal(0, OffsetOf<ThingStateMember>(nameof(ThingStateMember.NamePtr)));
        Assert.Equal(8, OffsetOf<ThingStateMember>(nameof(ThingStateMember.NameLen)));
        Assert.Equal(12, OffsetOf<ThingStateMember>(nameof(ThingStateMember.Slot)));

        // 14. ThingFrameView (192 B)
        Assert.Equal(192, Marshal.SizeOf<ThingFrameView>());
        Assert.Equal(0, OffsetOf<ThingFrameView>(nameof(ThingFrameView.CommandsPtr)));
        Assert.Equal(8, OffsetOf<ThingFrameView>(nameof(ThingFrameView.GlyphsPtr)));
        Assert.Equal(16, OffsetOf<ThingFrameView>(nameof(ThingFrameView.PointsPtr)));
        Assert.Equal(24, OffsetOf<ThingFrameView>(nameof(ThingFrameView.BytesPtr)));
        Assert.Equal(32, OffsetOf<ThingFrameView>(nameof(ThingFrameView.OutboundPtr)));
        Assert.Equal(40, OffsetOf<ThingFrameView>(nameof(ThingFrameView.EffectsPtr)));
        Assert.Equal(48, OffsetOf<ThingFrameView>(nameof(ThingFrameView.DiagnosticsPtr)));
        Assert.Equal(56, OffsetOf<ThingFrameView>(nameof(ThingFrameView.NextWakeMs)));
        Assert.Equal(64, OffsetOf<ThingFrameView>(nameof(ThingFrameView.CommandsLen)));
        Assert.Equal(68, OffsetOf<ThingFrameView>(nameof(ThingFrameView.GlyphsLen)));
        Assert.Equal(72, OffsetOf<ThingFrameView>(nameof(ThingFrameView.PointsLen)));
        Assert.Equal(76, OffsetOf<ThingFrameView>(nameof(ThingFrameView.BytesLen)));
        Assert.Equal(80, OffsetOf<ThingFrameView>(nameof(ThingFrameView.OutboundLen)));
        Assert.Equal(84, OffsetOf<ThingFrameView>(nameof(ThingFrameView.EffectsLen)));
        Assert.Equal(88, OffsetOf<ThingFrameView>(nameof(ThingFrameView.DiagnosticsLen)));
        Assert.Equal(92, OffsetOf<ThingFrameView>(nameof(ThingFrameView.HasNextWake)));
        Assert.Equal(96, OffsetOf<ThingFrameView>(nameof(ThingFrameView.HasClipboard)));
        Assert.Equal(100, OffsetOf<ThingFrameView>(nameof(ThingFrameView.Clipboard)));
        Assert.Equal(108, OffsetOf<ThingFrameView>(nameof(ThingFrameView.WantsPointer)));
        Assert.Equal(112, OffsetOf<ThingFrameView>(nameof(ThingFrameView.WantsKeyboard)));
        Assert.Equal(116, OffsetOf<ThingFrameView>(nameof(ThingFrameView.CursorShape)));
        Assert.Equal(120, OffsetOf<ThingFrameView>(nameof(ThingFrameView.IsConfirming)));
        Assert.Equal(124, OffsetOf<ThingFrameView>(nameof(ThingFrameView.Pad)));
        Assert.Equal(128, OffsetOf<ThingFrameView>(nameof(ThingFrameView.Ime)));
    }

    [Fact]
    public void ThingHostRoundTripRendersKryptonGlyphsAndCapturesCommands()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint fReg = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint fMed = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint fBold = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        Assert.Equal(0u, fReg);
        Assert.Equal(1u, fMed);
        Assert.Equal(2u, fBold);

        ImperialThingPalette.ApplyImperialTheme(host, fReg, fMed, fBold);

        const string provider = "rtd.ui";
        const string schema = "rtd.net_panel.state.v1";
        const string stateKey = "rtd:state:net_panel";
        host.RegisterSchema(schema, "title", "mode_badge", "status_text", "callsign", "endpoint");

        var st = new StateRef(provider, schema, stateKey);
        var panel = ImperialPanel(
            "net_panel",
            ImperialThingPalette.CyanCol,
            new Node[]
            {
                Row("hdr", new Node[]
                {
                    BoundLabel("title", st, "title", "heading_cyan"),
                    BoundLabel("badge", st, "mode_badge", "badge_olive")
                }, gap: 8.0, justifyContent: new ContentAlignSpaceBetween()),
                BoundLabel("status", st, "status_text", "caption", wrap: true),
                Row("call_row", new Node[]
                {
                    FixedLabel("call_lbl", "CALLSIGN", 74.0, "caption"),
                    TextInputField("net_callsign", "Pilot", StateBindText(st, "callsign"), "net_submit_callsign", minHeight: 26.0)
                }, gap: 6.0),
                Row("ep_row", new Node[]
                {
                    FixedLabel("ep_lbl", "HOST:PORT", 74.0, "caption"),
                    TextInputField("net_endpoint", "127.0.0.1:3076", StateBindText(st, "endpoint"), "net_submit_endpoint", minHeight: 26.0)
                }, gap: 6.0),
                Row("btn_row", new Node[]
                {
                    ImperialButton("net_btn_host", "HOST", "net_host", ImperialThingPalette.CyanCol, minHeight: 28.0, textStyle: "button_sm", grow: 1.0),
                    ImperialButton("net_btn_close", "CLOSE", "net_close", ImperialThingPalette.BorderCol, minHeight: 28.0, textStyle: "button_sm")
                }, gap: 6.0)
            },
            gap: 8.0,
            padH: 14.0,
            padV: 12.0,
            width: Px(376.0));

        var doc = new SurfaceDocument(
            provider,
            "net_panel",
            version: 1,
            title: "Multiplayer Link",
            root: Col("net_root", new Node[] { panel }, width: Pct(100.0), height: Pct(100.0), alignItems: new ItemAlignCenter()),
            commands: new[]
            {
                Cmd("net_submit_callsign", "net_callsign"),
                Cmd("net_submit_endpoint", "net_endpoint"),
                Cmd("net_host", "net_callsign", "net_endpoint"),
                Cmd("net_close")
            });

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(5);
            w.Write("MULTIPLAYER LINK  [F9]");
            w.Write("SOLO");
            w.Write("OFFLINE SOLO");
            w.Write("Pilot");
            w.Write("127.0.0.1:3076");
        });
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);

        ThingFrameResult f0 = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(f0.Diagnostics);
        Assert.Contains(f0.Commands, c => c.Kind == ThingNative.CmdFillRect);
        Assert.Contains(f0.Commands, c => c.Kind == ThingNative.CmdStrokeRect);
        Assert.Contains(f0.Commands, c => c.Kind == ThingNative.CmdText);
        Assert.True(f0.Glyphs.Length > 20);

        // Verify Thing PixelMeasure glyphs feed directly into HbGpuBlobCache + HbGpuCommandWriter.DrawBlob
        using var fontCache = new HbGpuFontCache();
        fontCache.RegisterFontFromFile(0, kryptonPath);
        var atlas = new HbGpuAtlasAllocator();
        var blobCache = new HbGpuBlobCache(atlas);
        var writer = new HbGpuCommandWriter();
        writer.BeginFrame();
        int upem = fontCache.GetMetrics(0).Upem;
        float[] weights = { 450f, 600f, 700f };

        int encodedGlyphQuads = 0;
        foreach (ThingCmd cmd in f0.Commands)
        {
            if (cmd.Kind != ThingNative.CmdText) continue;
            float wght = cmd.Off2 < weights.Length ? weights[cmd.Off2] : 450f;
            HbGpuStyleKey sk = HbGpuStyleKey.FromAxes(0, wght, 100f, 0f);
            float scale = cmd.RadiusOrSize / upem;
            for (uint i = cmd.Off1; i < cmd.Off1 + cmd.Len1; i++)
            {
                ThingGlyph g = f0.Glyphs[i];
                Assert.True(float.IsFinite(g.X) && float.IsFinite(g.Y));
                CachedBlob blob = blobCache.GetOrEncodeGlyph(fontCache, 0, g.Id, sk.QWght, sk.QWdth, sk.QSlnt);
                if (blob.IsValid)
                {
                    writer.DrawBlob(blob, cmd.X + g.X, cmd.Y + g.Y, scale, 0f, 0f, -scale, 0f, 0f, 1f, 1f, 1f, 1f);
                    encodedGlyphQuads++;
                }
            }
        }
        Assert.True(encodedGlyphQuads > 15, $"Expected > 15 visible Krypton glyphs encoded to HbGpu, got {encodedGlyphQuads}");
        Assert.Equal(encodedGlyphQuads, writer.QuadCount);

        // Tab to first focusable control (net_callsign TextInput), verify IME active + WantsKeyboard
        host.PushKey(ThingNative.KeyTab);
        ThingFrameResult f1 = host.Frame(16, 1280f, 720f, 1f);
        Assert.True(f1.Ime.Active);
        Assert.Equal("net_callsign", f1.Ime.Node);
        Assert.Equal("Pilot", f1.Ime.Text);
        Assert.True(f1.WantsKeyboard);

        // Select all (Ctrl+A) and replace text with "Valkyrie"
        host.PushKey(ThingNative.KeyChar, 'a', ThingNative.ModCtrl);
        host.PushText("Valkyrie");
        ThingFrameResult f2 = host.Frame(32, 1280f, 720f, 1f);
        Assert.True(f2.Ime.Active);
        Assert.Equal("Valkyrie", f2.Ime.Text);

        // Hover over the caret area inside TextInput -> CursorText + WantsPointer
        host.PushPointerMove(f2.Ime.CaretX, f2.Ime.CaretY + f2.Ime.CaretH * 0.5f);
        ThingFrameResult fHover = host.Frame(48, 1280f, 720f, 1f);
        Assert.True(fHover.WantsPointer);
        Assert.Equal(ThingNative.CursorText, fHover.CursorShape);

        // Tab past net_endpoint to net_btn_host, press Enter -> CommandInvocation captures "Valkyrie" & endpoint
        host.PushKey(ThingNative.KeyTab); // -> net_endpoint
        host.PushKey(ThingNative.KeyTab); // -> net_btn_host
        host.PushKey(ThingNative.KeyEnter);
        ThingFrameResult f3 = host.Frame(64, 1280f, 720f, 1f);
        Assert.Single(f3.Outbound);
        CommandInvocation inv = f3.Outbound[0];
        Assert.Equal("net_host", inv.Command);
        Assert.Equal("net_btn_host", inv.Source);

        var capCall = Assert.Single(inv.Captured, c => c.Node == "net_callsign");
        Assert.Equal("Valkyrie", Assert.IsType<TextValue>(capCall.Value).Value);
        var capEp = Assert.Single(inv.Captured, c => c.Node == "net_endpoint");
        Assert.Equal("127.0.0.1:3076", Assert.IsType<TextValue>(capEp.Value).Value);

        // Admit updated state + Completed result (clearDrafts: true)
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(5);
            w.Write("MULTIPLAYER LINK  [F9]");
            w.Write("HOST");
            w.Write("HOSTING :3076");
            w.Write("Valkyrie");
            w.Write("127.0.0.1:3076");
        });
        host.AdmitCommandResult(provider, CommandResult.Completed(inv, 1, null, clearDrafts: true, null));

        ThingFrameResult f4 = host.Frame(80, 1280f, 720f, 1f);
        Assert.Empty(f4.Diagnostics);
        Assert.Empty(f4.Outbound);
    }

    [Fact]
    public void ThingHostMainMenuSelectChooserEscapeAndHostPanelVisibilityRoundTrip()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);

        const string provider = "rtd.ui";
        const string schema = "rtd.main_menu.test.v1";
        const string stateKey = "rtd:state:mm_test";
        host.RegisterSchema(schema, "solo_squad", "show_host_panel", "list_public");

        var st = new StateRef(provider, schema, stateKey);
        var squadOpts = new[]
        {
            new SelectOption("1", "FFA (1)"),
            new SelectOption("2", "DUO (2)"),
            new SelectOption("3", "TRIO (3)"),
            new SelectOption("4", "QUAD (4)")
        };

        var doc = new SurfaceDocument(
            provider,
            "mm_test",
            version: 1,
            title: "Main Menu Test",
            root: Row("root", new Node[]
            {
                ImperialPanel("left", ImperialThingPalette.OrangeCol, new Node[]
                {
                    SelectField("mm_solo_squad", squadOpts, st, "solo_squad", "mm_select_solo_squad"),
                    ImperialButton("mm_btn_host", "HOST MATCH", "mm_toggle_host", ImperialThingPalette.GoldCol, minHeight: 36.0)
                }, width: Px(410.0)),
                ImperialPanel("host", ImperialThingPalette.GoldCol, new Node[]
                {
                    ToggleRow("mm_list_public", "List on Public Directory", st, "list_public", "mm_toggle_list_public")
                }, width: Px(420.0), visible: StateBindBool(st, "show_host_panel"))
            }, gap: 20.0, width: Pct(100.0), height: Pct(100.0)),
            commands: new[]
            {
                Cmd("mm_select_solo_squad", "mm_solo_squad"),
                Cmd("mm_toggle_host"),
                Cmd("mm_toggle_list_public", "mm_list_public")
            });

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(3);
            w.Write("3");
            w.Write(false);
            w.Write(false);
        });
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);

        ThingFrameResult closed = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(closed.Diagnostics);
        int baseCmdCount = closed.Commands.Length;

        // Focus SelectNode and open chooser with Space
        host.PushKey(ThingNative.KeyTab);
        host.PushKey(ThingNative.KeyChar, ' ');
        ThingFrameResult chooserOpen = host.Frame(16, 1280f, 720f, 1f);
        Assert.True(chooserOpen.WantsKeyboard);
        Assert.False(chooserOpen.Ime.Active);
        Assert.True(chooserOpen.Commands.Length > baseCmdCount, "Select chooser should emit popup list commands");

        // Escape closes Select chooser cleanly (command count returns to baseline + focus ring)
        host.PushKey(ThingNative.KeyEscape);
        ThingFrameResult chooserClosed = host.Frame(32, 1280f, 720f, 1f);
        Assert.True(chooserClosed.Commands.Length < chooserOpen.Commands.Length);

        // Re-open chooser, move Down (3 -> 4), press Enter -> emits ChoiceValue("4")
        host.PushKey(ThingNative.KeyChar, ' ');
        ThingFrameResult reopened = host.Frame(48, 1280f, 720f, 1f);
        Assert.True(reopened.Commands.Length > chooserClosed.Commands.Length);

        host.PushKey(ThingNative.KeyDown);
        host.PushKey(ThingNative.KeyEnter);
        ThingFrameResult chosen = host.Frame(64, 1280f, 720f, 1f);
        Assert.Single(chosen.Outbound);
        Assert.Equal("mm_select_solo_squad", chosen.Outbound[0].Command);
        Assert.Equal("4", Assert.IsType<ChoiceValue>(chosen.Outbound[0].Captured[0].Value).Value);
        host.AdmitCommandResult(provider, CommandResult.Completed(chosen.Outbound[0], 1, null, clearDrafts: true, null));

        // Flip show_host_panel via state array (zero SurfaceDocument republish) -> command count grows
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(3);
            w.Write("4");
            w.Write(true);
            w.Write(false);
        });
        ThingFrameResult withHost = host.Frame(80, 1280f, 720f, 1f);
        Assert.Empty(withHost.Diagnostics);
        Assert.True(withHost.Commands.Length > baseCmdCount + 5, "HostPanel should render when show_host_panel=true");
    }

    [Fact]
    public void ThingStateArrayOrderAndRefusalCheck()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f0, f0);

        const string provider = "rtd.ui";
        const string schema = "rtd.refusal.test.v1";
        const string stateKey = "rtd:state:refusal_test";
        host.RegisterSchema(schema, "label");

        var st = new StateRef(provider, schema, stateKey);
        var doc = new SurfaceDocument(
            provider,
            "refusal_test",
            version: 1,
            title: "Refusal Test",
            root: Col("root", new Node[] { BoundLabel("lbl", st, "label", "body") }),
            commands: Array.Empty<CommandDecl>());

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write("INITIAL");
        });
        host.ShowSurface(provider, doc.RecordKey);

        ThingFrameResult initFrame = host.Frame(0, 640f, 480f, 1f);
        Assert.Empty(initFrame.Diagnostics);
        Assert.True(initFrame.Glyphs.Length > 0);

        // 1. Admit a malformed non-array state payload (single int instead of positional MessagePack array)
        host.AdmitState(provider, schema, stateKey, new byte[] { 0x2A });
        ThingFrameResult badFrame = host.Frame(16, 640f, 480f, 1f);
        Assert.Contains(badFrame.Diagnostics, d => d.Code == ThingNative.DiagDecodeRefused);

        // Recover to valid state before testing undescribed-slot refusal
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write("RECOVERED_1");
        });
        ThingFrameResult rec1 = host.Frame(24, 640f, 480f, 1f);
        Assert.Empty(rec1.Diagnostics);
        Assert.True(rec1.Glyphs.Length > 0);

        // 2. Admit an array with an undescribed non-nil slot -> refused by thing-state
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(2);
            w.Write("VALID_SLOT_0");
            w.Write("UNDESCRIBED_SLOT_1");
        });
        ThingFrameResult extraSlotFrame = host.Frame(32, 640f, 480f, 1f);
        Assert.Contains(extraSlotFrame.Diagnostics, d => d.Code == ThingNative.DiagDecodeRefused);

        // 3. Recovery via valid state array clears diagnostics
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write("RECOVERED");
        });
        ThingFrameResult okFrame = host.Frame(48, 640f, 480f, 1f);
        Assert.Empty(okFrame.Diagnostics);
        Assert.True(okFrame.Glyphs.Length > 0);

        // 4. Explicit record refusal emits DiagDecodeRefused carrying detail
        host.RefuseRecord(provider, schema, stateKey, "corrupt state record");
        ThingFrameResult refusedFrame = host.Frame(64, 640f, 480f, 1f);
        Assert.Contains(refusedFrame.Diagnostics, d => d.Code == ThingNative.DiagDecodeRefused && d.Detail == "corrupt state record");

        // 5. Re-admitting valid state recovers cleanly again
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write("RECOVERED_2");
        });
        ThingFrameResult okFrame2 = host.Frame(80, 640f, 480f, 1f);
        Assert.Empty(okFrame2.Diagnostics);
        Assert.True(okFrame2.Glyphs.Length > 0);
    }

    [Fact]
    public void ThingHostClearSurfacePurgesDraftsAndDrainsCommandResultWithoutUnknownInvocation()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f0, f0);

        const string provider = "rtd.ui";
        const string schema = "rtd.clear_draft.test.v1";
        const string stateKey = "rtd:state:clear_draft";
        host.RegisterSchema(schema, "callsign");

        var st = new StateRef(provider, schema, stateKey);
        var doc = new SurfaceDocument(
            provider,
            "main_menu_clear_test",
            version: 1,
            title: "Main Menu Clear Test",
            root: Col("root", new Node[]
            {
                TextInputField("mm_callsign", "Pilot", StateBindText(st, "callsign"), "mm_submit"),
                ImperialButton("mm_btn_settings", "SETTINGS", "mm_settings", ImperialThingPalette.CyanCol, minHeight: 34.0)
            }, width: Px(400.0)),
            commands: new[]
            {
                Cmd("mm_submit", "mm_callsign"),
                Cmd("mm_settings", "mm_callsign")
            });

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write("Pilot");
        });
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);
        ThingFrameResult f0Res = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(f0Res.Diagnostics);

        // Part A: Type "OldDraft" -> trigger mm_settings command -> admit result & drain BEFORE ClearSurface
        host.PushKey(ThingNative.KeyTab); // -> mm_callsign
        host.PushKey(ThingNative.KeyChar, 'a', ThingNative.ModCtrl);
        host.PushText("OldDraft");
        ThingFrameResult typed = host.Frame(16, 1280f, 720f, 1f);
        Assert.True(typed.Ime.Active);
        Assert.Equal("OldDraft", typed.Ime.Text);

        host.PushKey(ThingNative.KeyTab); // -> mm_btn_settings
        host.PushKey(ThingNative.KeyEnter);
        ThingFrameResult invoked = host.Frame(32, 1280f, 720f, 1f);
        Assert.Single(invoked.Outbound);
        CommandInvocation inv = invoked.Outbound[0];
        Assert.Equal("mm_settings", inv.Command);

        // Drain CommandResult first (exact ThingUiLayer deferred-switch order) -> zero UnknownInvocation
        host.AdmitCommandResult(provider, CommandResult.Completed(inv, 1, null, clearDrafts: true, null));
        ThingFrameResult drained = host.Frame(48, 1280f, 720f, 1f);
        Assert.Empty(drained.Diagnostics);

        // Now ClearSurfaceAndPurgeDrafts transitions shown -> None and drops drafts
        ThingFrameResult cleared = host.ClearSurfaceAndPurgeDrafts(doc, 64, 1280f, 720f, 1f, reshow: false);
        Assert.Empty(cleared.Diagnostics);

        // Part B: Unsubmitted draft ("OldDraft") -> direct ClearSurfaceAndPurgeDrafts -> admit "NewPilot" -> ShowSurface
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);
        host.Frame(80, 1280f, 720f, 1f);

        host.PushKey(ThingNative.KeyTab); // -> mm_callsign
        host.PushKey(ThingNative.KeyChar, 'a', ThingNative.ModCtrl);
        host.PushText("OldDraft");
        ThingFrameResult unsubmitted = host.Frame(96, 1280f, 720f, 1f);
        Assert.Equal("OldDraft", unsubmitted.Ime.Text);

        ThingFrameResult cleared2 = host.ClearSurfaceAndPurgeDrafts(doc, 112, 1280f, 720f, 1f, reshow: false);
        Assert.Empty(cleared2.Diagnostics);

        // While hidden (e.g. inside SettingsOverlay), callsign updates to "NewPilot"
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write("NewPilot");
        });

        // Return to MainMenu -> must render "NewPilot", NEVER stale "OldDraft", with 0 diagnostics
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);
        ThingFrameResult reopened = host.Frame(128, 1280f, 720f, 1f);
        Assert.Empty(reopened.Diagnostics);

        host.PushKey(ThingNative.KeyTab); // -> mm_callsign
        ThingFrameResult focusedAgain = host.Frame(144, 1280f, 720f, 1f);
        Assert.Empty(focusedAgain.Diagnostics);
        Assert.True(focusedAgain.Ime.Active);
        Assert.Equal("NewPilot", focusedAgain.Ime.Text);
    }

    [Fact]
    public void ThingHostPostBlurSanitizationPurgesStaleOverlongAndWhitespaceDrafts()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f0, f0);

        const string provider = "rtd.ui";
        const string schema = "rtd.blur_sanitize.test.v1";
        const string stateKey = "rtd:state:blur_sanitize";
        host.RegisterSchema(schema, "callsign");

        var st = new StateRef(provider, schema, stateKey);
        var doc = new SurfaceDocument(
            provider,
            "blur_sanitize_test",
            version: 1,
            title: "Blur Sanitize Test",
            root: Col("root", new Node[]
            {
                TextInputField("mm_callsign", GameSettings.DefaultCallsign, StateBindText(st, "callsign"), "mm_submit"),
                ImperialButton("mm_btn_other", "OTHER", "mm_other", ImperialThingPalette.GoldCol, minHeight: 34.0)
            }, width: Px(400.0)),
            commands: new[]
            {
                Cmd("mm_submit", "mm_callsign"),
                Cmd("mm_other")
            });

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write(GameSettings.DefaultCallsign);
        });
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);
        host.Frame(0, 1280f, 720f, 1f);

        // Case A: Type 30-char callsign -> blur -> sanitize to 24 chars -> ResetActiveSurfaceDrafts (reshow: true)
        const string overlong = "Pilot_1234567890_ABCDEFGHIJKLM"; // 30 chars
        string expectedClamped = GameSettings.SanitizeCallsign(overlong);
        Assert.Equal(GameSettings.MaxCallsignLength, expectedClamped.Length);

        host.PushKey(ThingNative.KeyTab); // -> mm_callsign
        host.PushKey(ThingNative.KeyChar, 'a', ThingNative.ModCtrl);
        host.PushText(overlong);
        ThingFrameResult rawFrame = host.Frame(16, 1280f, 720f, 1f);
        Assert.True(rawFrame.Ime.Active);
        Assert.Equal(overlong, rawFrame.Ime.Text);

        // Blur by tabbing to next button
        host.PushKey(ThingNative.KeyTab);
        ThingFrameResult blurred = host.Frame(32, 1280f, 720f, 1f);
        Assert.False(blurred.Ime.Active);

        // Simulate OnMainMenuTextBlurred: admit sanitized state + purge stale 30-char draft via reshow
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write(expectedClamped);
        });
        ThingFrameResult resetFrame = host.ClearSurfaceAndPurgeDrafts(doc, 48, 1280f, 720f, 1f, reshow: true);
        Assert.Empty(resetFrame.Diagnostics);

        // Re-focus mm_callsign -> displays exact 24-char clamped value, NOT stale 30-char draft
        host.PushKey(ThingNative.KeyTab);
        ThingFrameResult afterClamp = host.Frame(64, 1280f, 720f, 1f);
        Assert.True(afterClamp.Ime.Active);
        Assert.Equal(expectedClamped, afterClamp.Ime.Text);

        // Case B: Type whitespace-only "   " -> blur -> sanitizes to GameSettings.DefaultCallsign ("Pilot")
        host.PushKey(ThingNative.KeyChar, 'a', ThingNative.ModCtrl);
        host.PushText("   ");
        ThingFrameResult wsFrame = host.Frame(80, 1280f, 720f, 1f);
        Assert.Equal("   ", wsFrame.Ime.Text);

        host.PushKey(ThingNative.KeyTab); // blur
        host.Frame(96, 1280f, 720f, 1f);

        string expectedDefault = GameSettings.SanitizeCallsign("   ");
        Assert.Equal(GameSettings.DefaultCallsign, expectedDefault);
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write(expectedDefault);
        });
        ThingFrameResult resetWs = host.ClearSurfaceAndPurgeDrafts(doc, 112, 1280f, 720f, 1f, reshow: true);
        Assert.Empty(resetWs.Diagnostics);

        host.PushKey(ThingNative.KeyTab);
        ThingFrameResult afterWs = host.Frame(128, 1280f, 720f, 1f);
        Assert.True(afterWs.Ime.Active);
        Assert.Equal(GameSettings.DefaultCallsign, afterWs.Ime.Text);
    }
}
