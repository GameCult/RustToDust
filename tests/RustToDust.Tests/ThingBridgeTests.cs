using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using GameCult.Networking.Quic;
using GameCult.Thing.Contract;
using MessagePack;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.HbGpu;
using RustToDust.Net;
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

    [Fact]
    public void ThingHostLobbyRepeatAndConfigRoundTrip()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);

        const string provider = "rtd.ui";
        const string lobbySchema = "rtd.lobby.test.v1";
        const string lobbyKey = "rtd:state:lobby_test";
        const string slotSchema = "rtd.lobby_slot.test.v1";
        const string slotPrefix = "rtd:state:lobby_slot_test:";

        host.RegisterSchema(lobbySchema, "map_val", "seed_text", "squad_val", "weather_val", "is_host");
        host.RegisterSchema(slotSchema, "key", "slot_label", "name");

        var st = new StateRef(provider, lobbySchema, lobbyKey);
        var slotTemplate = Row("lobby_slot_row", new Node[]
        {
            FixedBoundLabel("ls_idx", ItemState, "slot_label", 60.0, "caption"),
            BoundLabel("ls_name", ItemState, "name", "body_sm")
        }, gap: 8.0);

        var doc = new SurfaceDocument(
            provider,
            "lobby_test",
            version: 1,
            title: "Lobby Test",
            root: Row("lobby_root", new Node[]
            {
                Col("lobby_left", new Node[]
                {
                    Repeat("lobby_slots", new RecordsSource(provider, slotSchema, slotPrefix), "key", slotTemplate)
                }, gap: 4.0, width: Px(520.0)),
                Col("lobby_right", new Node[]
                {
                    SelectField("lobby_map", new[] { new SelectOption("sion", "SION"), new SelectOption("desert", "DESERT") }, st, "map_val", "lobby_select_map"),
                    TextInputField("lobby_seed", "42", StateBindText(st, "seed_text"), "lobby_submit_seed"),
                    SelectField("lobby_squad", new[] { new SelectOption("1", "FFA (1)"), new SelectOption("3", "TRIO (3)") }, st, "squad_val", "lobby_select_squad"),
                    ImperialButton("lobby_btn_apply", "APPLY", "lobby_apply", ImperialThingPalette.GoldCol, minHeight: 32.0, enabled: StateBindBool(st, "is_host"))
                }, gap: 8.0, width: Px(360.0))
            }, gap: 16.0, width: Pct(100.0), height: Pct(100.0)),
            commands: new[]
            {
                Cmd("lobby_select_map", "lobby_map"),
                Cmd("lobby_submit_seed", "lobby_seed"),
                Cmd("lobby_select_squad", "lobby_squad"),
                Cmd("lobby_apply", "lobby_map", "lobby_seed", "lobby_squad")
            });

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, lobbySchema, lobbyKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(5);
            w.Write("sion");
            w.Write("42");
            w.Write("3");
            w.Write("0");
            w.Write(true);
        });
        for (int i = 0; i < 12; i++)
        {
            string idxStr = $"{i:00}";
            host.AdmitStateArray(provider, slotSchema, $"{slotPrefix}{idxStr}", (ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(3);
                w.Write(idxStr);
                w.Write($"SLOT {i + 1:00}");
                w.Write(i == 0 ? "Pilot" : "AI BACKFILL");
            });
        }

        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);

        ThingFrameResult f = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(f.Diagnostics);
        Assert.True(f.Glyphs.Length > 40, $"Expected 12 RepeatNode slots + controls glyphs > 40, got {f.Glyphs.Length}");

        // Tab to lobby_map -> lobby_seed, set "9001", tab to lobby_squad -> lobby_btn_apply, press Enter
        host.PushKey(ThingNative.KeyTab); // -> lobby_map
        host.PushKey(ThingNative.KeyTab); // -> lobby_seed
        host.PushKey(ThingNative.KeyChar, 'a', ThingNative.ModCtrl);
        host.PushText("9001");
        host.PushKey(ThingNative.KeyTab); // -> lobby_squad
        host.PushKey(ThingNative.KeyTab); // -> lobby_btn_apply
        host.PushKey(ThingNative.KeyEnter);

        ThingFrameResult applied = host.Frame(16, 1280f, 720f, 1f);
        Assert.Single(applied.Outbound);
        CommandInvocation inv = applied.Outbound[0];
        Assert.Equal("lobby_apply", inv.Command);
        Assert.Equal("9001", Assert.IsType<TextValue>(Assert.Single(inv.Captured, c => c.Node == "lobby_seed").Value).Value);
        Assert.Equal("sion", Assert.IsType<ChoiceValue>(Assert.Single(inv.Captured, c => c.Node == "lobby_map").Value).Value);
        Assert.Equal("3", Assert.IsType<ChoiceValue>(Assert.Single(inv.Captured, c => c.Node == "lobby_squad").Value).Value);
        host.AdmitCommandResult(provider, CommandResult.Completed(inv, 1, null, clearDrafts: true, null));
        ThingFrameResult drained = host.Frame(32, 1280f, 720f, 1f);
        Assert.Empty(drained.Diagnostics);
    }

    [Fact]
    public void ThingHostServerBrowserRepeatSelectionAndPurgeRoundTrip()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);

        const string provider = "rtd.ui";
        const string stateSchema = "rtd.browser.test.v1";
        const string stateKey = "rtd:state:browser_test";
        const string rowSchema = "rtd.browser_row.test.v1";
        const string rowPrefix = "rtd:state:browser_row_test:";

        host.RegisterSchema(stateSchema, "callsign", "probe_local", "direct_ep", "can_join");
        host.RegisterSchema(rowSchema, "key", "name", "ping", "is_selected");

        var st = new StateRef(provider, stateSchema, stateKey);
        var rowTemplate = new ButtonNode(
            Common("sb_row_btn"),
            new Node[]
            {
                Row("sb_row_inner", new Node[]
                {
                    new BoxNode(Common("sb_row_sel", StateBindBool(ItemState, "is_selected")), MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges), new Paint(ImperialThingPalette.BgPressed, new Border(ImperialThingPalette.OliveCol, 2.0), 0.0), new RoleGroup(), Array.Empty<Node>()),
                    BoundLabel("sb_row_name", ItemState, "name", "body"),
                    BoundLabel("sb_row_ping", ItemState, "ping", "body_olive")
                }, gap: 8.0, padding: Pad(8.0, 4.0), minHeight: Px(32.0))
            },
            CmdRef("sb_select_row"),
            AlwaysEnabled);

        var doc = new SurfaceDocument(
            provider,
            "browser_test",
            version: 1,
            title: "Server Browser Test",
            root: Col("sb_root", new Node[]
            {
                Row("sb_hdr", new Node[]
                {
                    TextInputField("sb_callsign", "Pilot", StateBindText(st, "callsign"), "sb_submit_callsign", width: 150.0),
                    ToggleRow("sb_probe_local", "Probe Localhost", st, "probe_local", "sb_toggle_probe")
                }, gap: 10.0),
                ScrollCol("sb_scroll", new Node[]
                {
                    Repeat("sb_rows_repeat", new RecordsSource(provider, rowSchema, rowPrefix), "key", rowTemplate)
                }, minHeight: Px(200.0)),
                Row("sb_footer", new Node[]
                {
                    TextInputField("sb_direct_ep", "127.0.0.1:3076", StateBindText(st, "direct_ep"), "sb_submit_ep", width: 220.0),
                    ImperialButton("sb_btn_join", "JOIN", "sb_join", ImperialThingPalette.OliveCol, minHeight: 32.0, enabled: StateBindBool(st, "can_join"))
                }, gap: 10.0)
            }, gap: 10.0, width: Px(900.0), height: Px(500.0)),
            commands: new[]
            {
                Cmd("sb_submit_callsign", "sb_callsign"),
                Cmd("sb_toggle_probe", "sb_probe_local"),
                Cmd("sb_select_row"),
                Cmd("sb_submit_ep", "sb_direct_ep"),
                Cmd("sb_join", "sb_callsign")
            });

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, stateSchema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(4);
            w.Write("Pilot");
            w.Write(true);
            w.Write("127.0.0.1:3076");
            w.Write(false);
        });
        host.AdmitStateArray(provider, rowSchema, $"{rowPrefix}0000", (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(4);
            w.Write("local:127.0.0.1:3076");
            w.Write("[LOCAL] Sion Arena");
            w.Write("1 ms");
            w.Write(false);
        });

        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);
        ThingFrameResult f0Res = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(f0Res.Diagnostics);

        // Tab past sb_callsign -> sb_probe_local -> first Repeat row button, press Enter -> extracts row key
        host.PushKey(ThingNative.KeyTab); // sb_callsign
        host.PushKey(ThingNative.KeyTab); // sb_probe_local
        host.PushKey(ThingNative.KeyTab); // sb_rows_repeat#.../sb_row_btn
        host.PushKey(ThingNative.KeyEnter);

        ThingFrameResult rowClicked = host.Frame(16, 1280f, 720f, 1f);
        Assert.Single(rowClicked.Outbound);
        CommandInvocation rowInv = rowClicked.Outbound[0];
        Assert.Equal("sb_select_row", rowInv.Command);
        Assert.Equal("sb_row_btn", rowInv.Source);
        string extractedKey = Assert.Single(rowInv.Items);
        Assert.Equal("local:127.0.0.1:3076", extractedKey);

        host.AdmitCommandResult(provider, CommandResult.Completed(rowInv, 1, null, clearDrafts: false, null));
        ThingFrameResult drained = host.Frame(32, 1280f, 720f, 1f);
        Assert.Empty(drained.Diagnostics);

        // Purge row records and pump -> zero diagnostics
        host.PurgeRecords(provider, rowSchema);
        ThingFrameResult purged = host.Frame(48, 1280f, 720f, 1f);
        Assert.Empty(purged.Diagnostics);
    }

    [Fact]
    public void ThingHostSettingsEmbedNodeEmitsAnsi104RectWhenControlsTabActive()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);

        const string provider = "rtd.ui";
        const string schema = "rtd.settings.test.v1";
        const string stateKey = "rtd:state:settings_test";
        host.RegisterSchema(schema, "show_game", "not_game", "show_controls", "not_controls", "callsign");

        var st = new StateRef(provider, schema, stateKey);
        var doc = new SurfaceDocument(
            provider,
            "settings_test",
            version: 1,
            title: "Settings Test",
            root: Col("st_scrim", new Node[]
            {
                ImperialPanel("st_panel", ImperialThingPalette.OrangeCol, new Node[]
                {
                    Row("st_tabs", new Node[]
                    {
                        SegmentedButton("st_tab_g", "GAME", "st_tab_game", ImperialThingPalette.CyanCol, StateBindBool(st, "show_game"), StateBindBool(st, "not_game")),
                        SegmentedButton("st_tab_c", "CONTROLS", "st_tab_controls", ImperialThingPalette.CyanCol, StateBindBool(st, "show_controls"), StateBindBool(st, "not_controls"))
                    }, gap: 8.0),
                    Col("st_game_pane", new Node[]
                    {
                        TextInputField("settings_callsign", "Pilot", StateBindText(st, "callsign"), "st_submit")
                    }, visible: StateBindBool(st, "show_game")),
                    Col("st_ctrl_pane", new Node[]
                    {
                        Embed("ctrl_diagram_embed", "rtd.controls_diagram", "ansi104", 900.0, 310.0)
                    }, width: Px(900.0), visible: StateBindBool(st, "show_controls"))
                }, gap: 10.0)
            }, width: Pct(100.0), height: Pct(100.0), alignItems: new ItemAlignCenter(), justifyContent: new ContentAlignCenter()),
            commands: new[]
            {
                Cmd("st_tab_game"),
                Cmd("st_tab_controls"),
                Cmd("st_submit", "settings_callsign")
            });

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(5);
            w.Write(true);
            w.Write(false);
            w.Write(false);
            w.Write(true);
            w.Write("Pilot");
        });
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);

        // When GAME is active and CONTROLS is hidden, no CmdEmbed should be emitted
        ThingFrameResult gameFrame = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(gameFrame.Diagnostics);
        Assert.DoesNotContain(gameFrame.Commands, c => c.Kind == ThingNative.CmdEmbed);

        // Switch to CONTROLS tab via button invocation
        host.PushKey(ThingNative.KeyTab); // -> st_tab_g
        host.PushKey(ThingNative.KeyTab); // -> st_tab_c
        host.PushKey(ThingNative.KeyEnter);
        ThingFrameResult tabInv = host.Frame(16, 1280f, 720f, 1f);
        Assert.Single(tabInv.Outbound);
        Assert.Equal("st_tab_controls", tabInv.Outbound[0].Command);

        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(5);
            w.Write(false);
            w.Write(true);
            w.Write(true);
            w.Write(false);
            w.Write("Pilot");
        });
        host.AdmitCommandResult(provider, CommandResult.Completed(tabInv.Outbound[0], 1, null, clearDrafts: true, null));

        ThingFrameResult ctrlFrame = host.Frame(32, 1280f, 720f, 1f);
        Assert.Empty(ctrlFrame.Diagnostics);
        ThingCmd embedCmd = Assert.Single(ctrlFrame.Commands, c => c.Kind == ThingNative.CmdEmbed);
        Assert.Equal("rtd.controls_diagram", ctrlFrame.ReadSpanUtf8(embedCmd.Off1, embedCmd.Len1));
        Assert.Equal("ansi104", ctrlFrame.ReadSpanUtf8(embedCmd.Off2, embedCmd.Len2));
        Assert.True(embedCmd.W >= 899f && embedCmd.H >= 309f, $"Expected Embed rect >= 900x310, got {embedCmd.W}x{embedCmd.H}");
    }

    [Fact]
    public void ThingHostSettingsRealSchemaBoundsAndEmbedRoundTrip()
    {
        Assert.Equal(99, SettingsSurfaceBuilder.StateMembers.Length);

        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);

        host.RegisterSchema(SettingsSurfaceBuilder.StateSchema, SettingsSurfaceBuilder.StateMembers);
        SurfaceDocument doc = SettingsSurfaceBuilder.BuildSurface(SettingsSurfaceBuilder.DefaultProviderId);
        host.AdmitSurface(doc);

        SettingsStateSnapshot MakeSnapshot(int cat) => new()
        {
            ActiveCategoryIndex = cat,
            Callsign = "Pilot",
            RadarMode = TacticalRadarMode.PlayerRelative,
            ShowDropBrackets = true,
            KillShotCamEnabled = true,
            WeatherMode = WeatherMode.LiveSion,
            WeatherSummary = "SION (SIO): 12°C",
            VfxRes = VfxResolutionScale.Half,
            VolSamples = VolumetricSamples.Medium,
            TerrainQuality = TerrainQuality.High,
            GeometryDetail = GeometryDetail.High,
            VolumetricCloudsEnabled = true,
            BorderlessFullscreen = true,
            PhysicsDebrisGarnish = true,
            ControlsCategoryFilter = -1,
            ControlsSearchQuery = string.Empty,
            ControlsStatusText = "Ready",
            ControlsStatusColorKind = 0,
            ControlsListening = false,
            UnassignedCount = 0,
            UnassignedTitle = "STATUS:",
            UnassignedSummary = "All actions bound",
            OverflowText = string.Empty,
            GetChip = _ => (false, string.Empty)
        };

        void AssertPanelFits(ThingFrameResult f, string label)
        {
            Assert.Empty(f.Diagnostics);
            ThingCmd panel = f.Commands.First(c =>
                c.Kind == ThingNative.CmdFillRect && c.W >= 40f && c.H >= 40f && (c.W < 1276f || c.H < 716f));
            Assert.True(panel.X >= 0f && panel.Y >= 0f && panel.X + panel.W <= 1280.5f && panel.Y + panel.H <= 720.5f,
                $"Expected {label} panel ({panel.X},{panel.Y},{panel.W},{panel.H}) to fit within 1280x720");
        }

        host.ShowSurface(SettingsSurfaceBuilder.DefaultProviderId, doc.RecordKey);
        host.PushFocus(true);

        // 1. GAME (cat = 0)
        host.AdmitStateArray(SettingsSurfaceBuilder.DefaultProviderId, SettingsSurfaceBuilder.StateSchema, SettingsSurfaceBuilder.StateKey,
            (ref MessagePackWriter w) => SettingsSurfaceBuilder.WriteStateArray(ref w, MakeSnapshot(0)));
        ThingFrameResult gameFrame = host.Frame(0, 1280f, 720f, 1f);
        AssertPanelFits(gameFrame, "GAME");
        Assert.DoesNotContain(gameFrame.Commands, c => c.Kind == ThingNative.CmdEmbed);

        // 2. GRAPHICS (cat = 1)
        host.AdmitStateArray(SettingsSurfaceBuilder.DefaultProviderId, SettingsSurfaceBuilder.StateSchema, SettingsSurfaceBuilder.StateKey,
            (ref MessagePackWriter w) => SettingsSurfaceBuilder.WriteStateArray(ref w, MakeSnapshot(1)));
        ThingFrameResult gfxFrame = host.Frame(16, 1280f, 720f, 1f);
        AssertPanelFits(gfxFrame, "GRAPHICS");
        Assert.DoesNotContain(gfxFrame.Commands, c => c.Kind == ThingNative.CmdEmbed);

        // 3. CONTROLS (cat = 2) -> emits EmbedNode("rtd.controls_diagram", "ansi104")
        host.AdmitStateArray(SettingsSurfaceBuilder.DefaultProviderId, SettingsSurfaceBuilder.StateSchema, SettingsSurfaceBuilder.StateKey,
            (ref MessagePackWriter w) => SettingsSurfaceBuilder.WriteStateArray(ref w, MakeSnapshot(2)));
        ThingFrameResult ctrlFrame = host.Frame(32, 1280f, 720f, 1f);
        AssertPanelFits(ctrlFrame, "CONTROLS");
        ThingCmd embed = Assert.Single(ctrlFrame.Commands, c => c.Kind == ThingNative.CmdEmbed);
        Assert.Equal(SettingsSurfaceBuilder.ControlsDiagramSlotKind, ctrlFrame.ReadSpanUtf8(embed.Off1, embed.Len1));
        Assert.Equal(SettingsSurfaceBuilder.ControlsDiagramSlotId, ctrlFrame.ReadSpanUtf8(embed.Off2, embed.Len2));
        Assert.True(embed.W >= 899f && embed.H >= 309f);
    }

    [Fact]
    public void ThingHostPauseSurface_1280x720_TopHalfControlsEmbedAndBottomActionsFitZeroDiagnostics()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);

        host.RegisterSchema(MainMenuSurfaceBuilder.PauseStateSchema, MainMenuSurfaceBuilder.PauseStateMembers);
        SurfaceDocument doc = MainMenuSurfaceBuilder.BuildPauseSurface();
        host.AdmitSurface(doc);
        host.ShowSurface(MainMenuSurfaceBuilder.DefaultProviderId, doc.RecordKey);
        host.PushFocus(true);

        void PushState(bool gamepadMode, bool listening, bool showBriefing, bool showBroadcast)
        {
            host.AdmitStateArray(
                MainMenuSurfaceBuilder.DefaultProviderId,
                MainMenuSurfaceBuilder.PauseStateSchema,
                MainMenuSurfaceBuilder.PauseStateKey,
                (ref MessagePackWriter w) =>
                {
                    w.WriteArrayHeader(MainMenuSurfaceBuilder.PauseStateMembers.Length);
                    w.Write("SOLO — SION");
                    w.Write("ALIVE: 8/12  ·  RING: PHASE 2");
                    w.Write(string.Empty);
                    w.Write(showBroadcast ? "PATRON DRONE: Strong opening engagement in sector 4." : string.Empty);
                    w.Write(showBroadcast);
                    w.Write("Map data: swisstopo");
                    w.Write(true);
                    w.Write(showBriefing);
                    w.Write(!showBriefing);
                    w.Write(!gamepadMode);
                    w.Write(gamepadMode);
                    w.Write(true); w.Write(false);
                    w.Write(false); w.Write(true);
                    w.Write(false); w.Write(true);
                    w.Write(false); w.Write(true);
                    w.Write(false); w.Write(true);
                    w.Write(listening ? "PRESS BUTTON for Fire Group 1 (GAMEPAD)" : "Click any key or badge to rebind.");
                    w.Write(!listening);
                    w.Write(false);
                    w.Write(listening);
                    w.Write(false);
                    w.Write(listening);
                    w.Write(gamepadMode ? "LS: DRIVE  ·  RS: AIM  ·  START: PAUSE" : "All 30 actions bound.");
                });
        }

        void AssertPauseFits(ThingFrameResult f, string label)
        {
            Assert.Empty(f.Diagnostics);
            ThingCmd panel = f.Commands.First(c =>
                c.Kind == ThingNative.CmdFillRect && c.W >= 400f && c.H >= 200f && (c.W < 1276f || c.H < 716f));
            Assert.True(panel.X >= 0f && panel.Y >= 0f && panel.X + panel.W <= 1280.5f && panel.Y + panel.H <= 720.5f,
                $"Expected {label} pause panel ({panel.X},{panel.Y},{panel.W},{panel.H}) to fit within 1280x720");
        }

        // 1. KB+M mode with broadcast & attribution visible -> fits 1280x720, emits top-half controls embed
        PushState(gamepadMode: false, listening: false, showBriefing: false, showBroadcast: true);
        ThingFrameResult kbmFrame = host.Frame(0, 1280f, 720f, 1f);
        AssertPauseFits(kbmFrame, "PAUSE_KBM");
        ThingCmd embed = Assert.Single(kbmFrame.Commands, c => c.Kind == ThingNative.CmdEmbed);
        Assert.Equal(MainMenuSurfaceBuilder.PauseControlsSlotKind, kbmFrame.ReadSpanUtf8(embed.Off1, embed.Len1));
        Assert.Equal(MainMenuSurfaceBuilder.PauseControlsSlotId, kbmFrame.ReadSpanUtf8(embed.Off2, embed.Len2));
        Assert.True(embed.W >= 875f && embed.H >= 265f, $"Expected pause embed >= 875x265, got {embed.W}x{embed.H}");
        Assert.True(embed.Y < 260f, $"Expected controls embed in top half of pause menu, got Y={embed.Y}");

        // 2. Gamepad listening mode -> fits 1280x720 with 0 diagnostics
        PushState(gamepadMode: true, listening: true, showBriefing: false, showBroadcast: true);
        ThingFrameResult padFrame = host.Frame(16, 1280f, 720f, 1f);
        AssertPauseFits(padFrame, "PAUSE_GAMEPAD_LISTENING");
        Assert.Single(padFrame.Commands, c => c.Kind == ThingNative.CmdEmbed);

        // 3. Field Briefing open -> hides embed, fits 1280x720 with 0 diagnostics
        PushState(gamepadMode: false, listening: false, showBriefing: true, showBroadcast: false);
        ThingFrameResult briefFrame = host.Frame(32, 1280f, 720f, 1f);
        AssertPauseFits(briefFrame, "PAUSE_BRIEFING");
        Assert.DoesNotContain(briefFrame.Commands, c => c.Kind == ThingNative.CmdEmbed);
    }

    [Fact]
    public void ThingHostClearFocusClearsTextInputFocusAndIme()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f0, f0);

        const string provider = "rtd.ui";
        const string schema = "rtd.clear_focus.test.v1";
        const string stateKey = "rtd:state:clear_focus_test";
        host.RegisterSchema(schema, "callsign");

        var st = new StateRef(provider, schema, stateKey);
        var doc = new SurfaceDocument(
            provider,
            "clear_focus_test",
            version: 1,
            title: "Clear Focus Test",
            root: Col("root", new Node[]
            {
                TextInputField("settings_callsign", "Pilot", StateBindText(st, "callsign"), "st_submit")
            }, width: Px(400.0)),
            commands: new[] { Cmd("st_submit", "settings_callsign") });

        host.AdmitSurface(doc);
        host.AdmitStateArray(provider, schema, stateKey, (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write("Pilot");
        });
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);
        host.Frame(0, 1280f, 720f, 1f);

        // Focus TextInput via Tab -> Ime.Active == true
        host.PushKey(ThingNative.KeyTab);
        ThingFrameResult focused = host.Frame(16, 1280f, 720f, 1f);
        Assert.True(focused.Ime.Active);
        Assert.Equal("settings_callsign", focused.Ime.Node);

        // ClearFocus() must clear Focus.node -> Ime.Active == false on the very next Frame
        host.ClearFocus();
        ThingFrameResult cleared = host.Frame(32, 1280f, 720f, 1f);
        Assert.Empty(cleared.Diagnostics);
        Assert.False(cleared.Ime.Active);
    }

    [Fact]
    public void ThingHostPointerPressReleasedAfterMoveLeavesNoStuckState()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f0, f0);

        const string provider = "rtd.ui";
        var doc = new SurfaceDocument(
            provider,
            "pointer_release_test",
            version: 1,
            title: "Pointer Release Test",
            root: Col("root", new Node[]
            {
                ImperialButton("btn_a", "ACTION A", "act_a", ImperialThingPalette.CyanCol, minHeight: 36.0),
                Embed("ctrl_diagram_embed", "rtd.controls_diagram", "ansi104", 400.0, 200.0)
            }, gap: 10.0, width: Px(420.0)),
            commands: new[] { Cmd("act_a") });

        host.AdmitSurface(doc);
        host.ShowSurface(provider, doc.RecordKey);
        host.PushFocus(true);

        ThingFrameResult f0Res = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(f0Res.Diagnostics);
        ThingCmd btnRect = f0Res.Commands.First(c => c.Kind == ThingNative.CmdFillRect && c.W >= 100f && c.H <= 40f);
        ThingCmd embedRect = Assert.Single(f0Res.Commands, c => c.Kind == ThingNative.CmdEmbed);

        // Press inside Thing button, move into embedRect, release -> cleanly completes/cancels without firing inside embed or diagnostics
        host.PushPointerButton(true, btnRect.X + 10f, btnRect.Y + 10f, ThingNative.ButtonPrimary);
        host.PushPointerMove(embedRect.X + 20f, embedRect.Y + 20f);
        host.PushPointerButton(false, embedRect.X + 20f, embedRect.Y + 20f, ThingNative.ButtonPrimary);
        ThingFrameResult released = host.Frame(16, 1280f, 720f, 1f);
        Assert.Empty(released.Diagnostics);
        Assert.Empty(released.Outbound);

        // Subsequent click on button still fires normally (no stuck press)
        host.PushPointerButton(true, btnRect.X + 10f, btnRect.Y + 10f, ThingNative.ButtonPrimary);
        host.PushPointerButton(false, btnRect.X + 10f, btnRect.Y + 10f, ThingNative.ButtonPrimary);
        ThingFrameResult clicked = host.Frame(32, 1280f, 720f, 1f);
        Assert.Empty(clicked.Diagnostics);
        CommandInvocation inv = Assert.Single(clicked.Outbound);
        Assert.Equal("act_a", inv.Command);
    }

    [Fact]
    public void LobbySurfaceBuilder_1280x720_SoloHostedClient_ZeroDiagnosticsAndCommands()
    {
        Assert.Equal(99, SettingsSurfaceBuilder.StateMembers.Length);
        Assert.DoesNotContain(LobbySurfaceBuilder.WeatherOptions, o =>
            o.Label.Contains("NIGHT", StringComparison.OrdinalIgnoreCase) ||
            o.Label.Contains("GOLDEN", StringComparison.OrdinalIgnoreCase));

        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);

        host.RegisterSchema(LobbySurfaceBuilder.LobbyStateSchema, LobbySurfaceBuilder.LobbyStateMembers);
        host.RegisterSchema(LobbySurfaceBuilder.LobbySlotSchema, LobbySurfaceBuilder.LobbySlotMembers);
        SurfaceDocument doc = LobbySurfaceBuilder.BuildLobbySurface();
        host.AdmitSurface(doc);

        for (int i = 0; i < MatchState.ContenderCount; i++)
        {
            string key = $"{i:00}";
            host.AdmitStateArray(LobbySurfaceBuilder.DefaultProviderId, LobbySurfaceBuilder.LobbySlotSchema, $"{LobbySurfaceBuilder.LobbySlotKeyPrefix}{key}", (ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(LobbySurfaceBuilder.LobbySlotMembers.Length);
                w.Write(key);
                w.Write($"SLOT {i + 1:00}");
                w.Write("[SQ 1]");
                w.Write(true); w.Write(false); w.Write(false); w.Write(false); w.Write(false); w.Write(false); w.Write(false);
                w.Write(i == 0 ? "Pilot" : $"Bot{i:00}");
                w.Write(i == 0); w.Write(false); w.Write(i != 0);
                w.Write(i == 0 ? "[SOLO / YOU]" : "[BOT]");
                w.Write(i == 0); w.Write(false); w.Write(i != 0);
                w.Write(i == 0 ? "[DROP]" : "[ARMED]");
                w.Write(i == 0); w.Write(false); w.Write(i != 0);
                w.Write(i == 0); w.Write(false); w.Write(i != 0);
                w.Write(false);
                w.Write("");
            });
        }

        static void AdmitLobbyState(ThingHostSession h, string title, bool isHost, bool showReady, bool readyVal, bool showLaunch)
        {
            h.AdmitStateArray(LobbySurfaceBuilder.DefaultProviderId, LobbySurfaceBuilder.LobbyStateSchema, LobbySurfaceBuilder.LobbyStateKey, (ref MessagePackWriter w) =>
            {
                w.WriteArrayHeader(LobbySurfaceBuilder.LobbyStateMembers.Length);
                w.Write(title);
                w.Write(showReady ? "HOST :3076 (1/12)" : "SOLO");
                w.Write(true); w.Write(false); w.Write(false);
                w.Write("SOLO BRIEFING  •  CONFIGURE DROP ZONE & PRESS LAUNCH DROP");
                w.Write(true); w.Write(false); w.Write(false); w.Write(false);
                w.Write("PILOT: 1/1   •   AI CONTENDERS: 11   •   SQUAD: 3-PILOT");
                w.Write("sion");
                w.Write("SION (3KM ALPINE)");
                w.Write("42");
                w.Write("3");
                w.Write("TRIO (3)");
                w.Write("0");
                w.Write("LIVE SION (SIO)");
                w.Write("0");
                w.Write("LIVE (SION CLOCK)");
                w.Write("SION (SIO): 14.0°C • 20% CLOUD • 3.2 m/s");
                w.Write("SOLO DEPLOYMENT: Configure map, seed, squad mode, Sion weather, and time of day.");
                w.Write(isHost);
                w.Write(!isHost);
                w.Write("SWITCH SQUAD  [SQ 1]");
                w.Write(true);
                w.Write(readyVal ? "READY [ON]" : "READY UP");
                w.Write(showReady);
                w.Write(showReady);
                w.Write(showReady && readyVal);
                w.Write(showReady && !readyVal);
                w.Write("LAUNCH DROP");
                w.Write(showLaunch);
                w.Write("SOLO  •  MAP: SION 3KM  •  SEED 42");
                w.Write("VEX");
                w.Write("[RUSHER]");
                w.Write("AUTOCANNON");
                w.Write("FLANK");
                w.Write("\"Full throttle.\"");
                w.Write(true);
                w.Write("72"); w.Write("84"); w.Write("60"); w.Write("45"); w.Write("55");
                for (int p = 0; p < 40; p++)
                {
                    w.Write(p % 2 == 0);
                }
            });
        }

        host.ShowSurface(LobbySurfaceBuilder.DefaultProviderId, doc.RecordKey);
        host.PushFocus(true);

        // 1. Solo mode: READY UP hidden, LAUNCH DROP visible, 0 diagnostics in 1280x720
        AdmitLobbyState(host, "SOLO DEPLOYMENT BRIEFING", isHost: true, showReady: false, readyVal: false, showLaunch: true);
        ThingFrameResult soloFrame = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(soloFrame.Diagnostics);
        Assert.True(soloFrame.Glyphs.Length > 80);
        ThingCmd panel = soloFrame.Commands.First(c =>
            c.Kind == ThingNative.CmdFillRect && c.W >= 800f && c.H >= 500f && c.W < 1276f && c.H < 716f);
        Assert.True(panel.X >= 0f && panel.Y >= 0f && panel.X + panel.W <= 1280.5f && panel.Y + panel.H <= 720.5f);

        // 2. Hosted Lobby mode: READY UP visible + LAUNCH DROP visible (more draw commands than Solo), 0 diagnostics
        AdmitLobbyState(host, "PRE-MATCH ORBITAL LOBBY", isHost: true, showReady: true, readyVal: false, showLaunch: true);
        ThingFrameResult hostFrame = host.Frame(16, 1280f, 720f, 1f);
        Assert.Empty(hostFrame.Diagnostics);
        Assert.True(hostFrame.Commands.Length > soloFrame.Commands.Length,
            $"Expected Hosted Lobby ({hostFrame.Commands.Length} cmds) to render READY UP beyond Solo ({soloFrame.Commands.Length} cmds)");

        // 3. Remote Client read-only mode: LAUNCH DROP & host selectors hidden (fewer draw commands than Host), 0 diagnostics
        AdmitLobbyState(host, "PRE-MATCH ORBITAL LOBBY", isHost: false, showReady: true, readyVal: true, showLaunch: false);
        ThingFrameResult clientFrame = host.Frame(32, 1280f, 720f, 1f);
        Assert.Empty(clientFrame.Diagnostics);
        Assert.True(hostFrame.Commands.Length > clientFrame.Commands.Length,
            $"Expected Host Lobby ({hostFrame.Commands.Length} cmds) > ReadOnly Client ({clientFrame.Commands.Length} cmds)");

        // 4. Solo mode interactive TIME OF DAY SelectField round-trip (Tab -> lobby_tod, Space, Down, Enter -> lobby_select_tod)
        AdmitLobbyState(host, "SOLO DEPLOYMENT BRIEFING", isHost: true, showReady: false, readyVal: false, showLaunch: true);
        host.Frame(48, 1280f, 720f, 1f);
        // Tab order in Solo Lobby: 12 slot buttons -> lobby_map -> lobby_seed -> lobby_btn_rnd -> lobby_squad -> lobby_weather -> lobby_tod
        for (int t = 0; t < MatchState.ContenderCount + 6; t++)
        {
            host.PushKey(ThingNative.KeyTab);
        }
        host.PushKey(ThingNative.KeyChar, ' ');
        ThingFrameResult todOpen = host.Frame(64, 1280f, 720f, 1f);
        Assert.True(todOpen.Commands.Length > soloFrame.Commands.Length, "TIME OF DAY chooser should open popup list");
        host.PushKey(ThingNative.KeyDown);
        host.PushKey(ThingNative.KeyEnter);
        ThingFrameResult todChosen = host.Frame(80, 1280f, 720f, 1f);
        CommandInvocation todInv = Assert.Single(todChosen.Outbound);
        Assert.Equal("lobby_select_tod", todInv.Command);
        Assert.Equal("1", Assert.IsType<ChoiceValue>(todInv.Captured[0].Value).Value);
        host.AdmitCommandResult(LobbySurfaceBuilder.DefaultProviderId, CommandResult.Completed(todInv, 1, null, clearDrafts: true, null));
    }

    [Fact]
    public void GameVersionDisplayTextFormatsDevAndReleaseVersions()
    {
        Assert.Equal("v0.7.8 (effc08e)", GameVersion.FormatInformationalVersion("0.7.8+effc08ed6a158ba9b198fd5e1b2ca50cd7b7db99"));
        Assert.Equal("v0.7.9", GameVersion.FormatInformationalVersion("0.7.9"));
        Assert.Equal("v0.7.9-rc1", GameVersion.FormatInformationalVersion("v0.7.9-rc1"));
        Assert.StartsWith("v0.7.8", GameVersion.DisplayText, StringComparison.Ordinal);
    }

    private sealed class TestServerBrowserUi : IServerBrowserUi
    {
        private readonly ThingHostSession _host;
        public TestServerBrowserUi(ThingHostSession host) => _host = host;
        public void AdmitStateArray(string providerId, string schemaId, string key, MessagePackStateWriter writeArray) =>
            _host.AdmitStateArray(providerId, schemaId, key, writeArray);
        public void PurgeRecords(string providerId, string schemaId) =>
            _host.PurgeRecords(providerId, schemaId);
        public bool IsNodeTextInputFocused(string surfaceKey, string nodeId) => false;
        public void ResetActiveSurfaceDrafts() { }
    }

    [Fact]
    public void ThingHostServerBrowserRealSurfaceSelectionInlineJoinAndUnjoinableRejection()
    {
        string kryptonPath = ResolveKryptonFontPath();
        byte[] ttfBytes = File.ReadAllBytes(kryptonPath);

        using var host = new ThingHostSession("rtd.test", 15_000u);
        uint f0 = host.RegisterFont(ttfBytes, 450f, 100f, 0f);
        uint f1 = host.RegisterFont(ttfBytes, 600f, 100f, 0f);
        uint f2 = host.RegisterFont(ttfBytes, 700f, 100f, 0f);
        ImperialThingPalette.ApplyImperialTheme(host, f0, f1, f2);

        host.RegisterSchema(ServerBrowserSurfaceBuilder.BrowserStateSchema, ServerBrowserSurfaceBuilder.BrowserStateMembers);
        host.RegisterSchema(ServerBrowserSurfaceBuilder.BrowserRowSchema, ServerBrowserSurfaceBuilder.BrowserRowMembers);

        SurfaceDocument doc = ServerBrowserSurfaceBuilder.BuildBrowserSurface();
        host.AdmitSurface(doc);

        var controller = new ServerBrowserController();
        controller.AttachUi(new TestServerBrowserUi(host));

        var joinCalls = new List<(string Endpoint, string Callsign)>();
        controller.JoinRequested += (ep, cs) => joinCalls.Add((ep, cs));

        QuicPeerId peer1 = QuicPeerId.Parse(new string('a', 64));
        QuicPeerId peer2 = QuicPeerId.Parse(new string('b', 64));
        QuicPeerId peer3 = QuicPeerId.Parse(new string('c', 64));

        var row0 = new ServerBrowserRowModel
        {
            Key = "dir:srv1:1.2.3.4:3076",
            RecordKey = controller.NextRowRecordKey("srv1"),
            Host = "1.2.3.4",
            Port = 3076,
            PingPort = 3077,
            ExpectedPeerId = peer1,
            Name = "Alpine Server",
            Map = "SION",
            Humans = 3,
            MaxHumans = 12,
            Phase = "LOBBY",
            IsLocalProbe = false,
            Probing = false,
            TimedOut = false,
            PingMs = 18
        };
        var row1 = new ServerBrowserRowModel
        {
            Key = "dir:srv2:5.6.7.8:3076",
            RecordKey = controller.NextRowRecordKey("srv2"),
            Host = "5.6.7.8",
            Port = 3076,
            PingPort = 3077,
            ExpectedPeerId = peer2,
            Name = "Desert Outpost",
            Map = "DESERT",
            Humans = 6,
            MaxHumans = 12,
            Phase = "IN-MATCH",
            IsLocalProbe = false,
            Probing = false,
            TimedOut = false,
            PingMs = 42
        };
        var probingRow = new ServerBrowserRowModel
        {
            Key = "dir:srv3:9.10.11.12:3076",
            RecordKey = controller.NextRowRecordKey("srv3"),
            Host = "9.10.11.12",
            Port = 3076,
            PingPort = 3077,
            ExpectedPeerId = peer3,
            Name = "Probing Relay",
            Map = "SION",
            Humans = 0,
            MaxHumans = 12,
            Phase = "LOBBY",
            IsLocalProbe = false,
            Probing = true,
            TimedOut = false
        };
        var timedOutRow = new ServerBrowserRowModel
        {
            Key = "local:127.0.0.1:3076",
            RecordKey = controller.NextRowRecordKey("local"),
            Host = "127.0.0.1",
            Port = 3076,
            PingPort = 3077,
            Name = "LOCALHOST (127.0.0.1:3076)",
            Map = "-",
            Humans = 0,
            MaxHumans = 12,
            Phase = "OFFLINE",
            IsLocalProbe = true,
            Probing = false,
            TimedOut = true
        };

        Assert.True(ServerBrowserSurfaceBuilder.CanJoinRow(row0));
        Assert.True(ServerBrowserSurfaceBuilder.CanJoinRow(row1));
        Assert.False(ServerBrowserSurfaceBuilder.CanJoinRow(probingRow));
        Assert.False(ServerBrowserSurfaceBuilder.CanJoinRow(timedOutRow));

        controller.AddRow(row0);
        controller.AddRow(row1);
        controller.AddRow(probingRow);
        controller.AddRow(timedOutRow);
        controller.PushBrowserState();

        host.ShowSurface(ServerBrowserSurfaceBuilder.DefaultProviderId, doc.RecordKey);
        host.PushFocus(true);
        ThingFrameResult f0Res = host.Frame(0, 1280f, 720f, 1f);
        Assert.Empty(f0Res.Diagnostics);

        // Tab order: sb_btn_refresh -> sb_btn_host -> sb_btn_back -> sb_callsign -> sb_probe_local -> row0 sb_row_btn
        for (int i = 0; i < 6; i++)
        {
            host.PushKey(ThingNative.KeyTab);
        }
        host.PushKey(ThingNative.KeyEnter);

        ThingFrameResult selectRes = host.Frame(16, 1280f, 720f, 1f);
        Assert.Empty(selectRes.Diagnostics);
        CommandInvocation selectInv = Assert.Single(selectRes.Outbound);
        Assert.Equal("sb_select_row", selectInv.Command);
        Assert.Equal(row0.Key, Assert.Single(selectInv.Items));
        host.AdmitCommandResult(ServerBrowserSurfaceBuilder.DefaultProviderId, controller.HandleBrowserCommand(selectInv));
        Assert.Equal(row0.Key, controller.SelectedKey);
        Assert.Empty(joinCalls);

        // Keep row0 selected; Tab across row0 sb_row_join -> row1 sb_row_btn -> row1 sb_row_join (non-selected row!)
        host.PushKey(ThingNative.KeyTab);
        host.PushKey(ThingNative.KeyTab);
        host.PushKey(ThingNative.KeyTab);
        host.PushKey(ThingNative.KeyEnter);

        ThingFrameResult inlineJoinRes = host.Frame(32, 1280f, 720f, 1f);
        Assert.Empty(inlineJoinRes.Diagnostics);
        CommandInvocation joinInv = Assert.Single(inlineJoinRes.Outbound);
        Assert.Equal("sb_join_row", joinInv.Command);
        Assert.Equal("sb_row_join", joinInv.Source);
        Assert.Equal(row1.Key, Assert.Single(joinInv.Items));
        host.AdmitCommandResult(ServerBrowserSurfaceBuilder.DefaultProviderId, controller.HandleBrowserCommand(joinInv));
        Assert.Equal(row0.Key, controller.SelectedKey);
        var joined = Assert.Single(joinCalls);
        Assert.Equal($"5.6.7.8:3076@{peer2.ToHex()}", joined.Endpoint);
        joinCalls.Clear();

        // Tab from row1 sb_row_join must skip disabled row2/row3 sb_row_join buttons (can_join_row == false)
        // Next focus stop is probingRow sb_row_btn, then timedOutRow sb_row_btn, then sb_direct_endpoint
        host.PushKey(ThingNative.KeyTab);
        host.PushKey(ThingNative.KeyEnter);
        ThingFrameResult probingBtnRes = host.Frame(48, 1280f, 720f, 1f);
        Assert.Empty(probingBtnRes.Diagnostics);
        CommandInvocation probingSel = Assert.Single(probingBtnRes.Outbound);
        Assert.Equal("sb_select_row", probingSel.Command);
        Assert.Equal(probingRow.Key, Assert.Single(probingSel.Items));
        host.AdmitCommandResult(ServerBrowserSurfaceBuilder.DefaultProviderId, controller.HandleBrowserCommand(probingSel));

        host.PushKey(ThingNative.KeyTab);
        host.PushKey(ThingNative.KeyEnter);
        ThingFrameResult timedOutBtnRes = host.Frame(64, 1280f, 720f, 1f);
        Assert.Empty(timedOutBtnRes.Diagnostics);
        CommandInvocation timedOutSel = Assert.Single(timedOutBtnRes.Outbound);
        Assert.Equal("sb_select_row", timedOutSel.Command);
        Assert.Equal(timedOutRow.Key, Assert.Single(timedOutSel.Items));
        host.AdmitCommandResult(ServerBrowserSurfaceBuilder.DefaultProviderId, controller.HandleBrowserCommand(timedOutSel));

        // Double-click and direct JoinRowByKey on probing & timed-out rows must be rejected with zero JoinRequested
        controller.SelectRowByKey(probingRow.Key);
        controller.SelectRowByKey(probingRow.Key);
        Assert.False(controller.JoinRowByKey(probingRow.Key));

        controller.SelectRowByKey(timedOutRow.Key);
        controller.SelectRowByKey(timedOutRow.Key);
        Assert.False(controller.JoinRowByKey(timedOutRow.Key));

        var incompatibleRow = new ServerBrowserRowModel
        {
            Key = "dir:old:4.4.4.4:3076",
            RecordKey = controller.NextRowRecordKey("old"),
            Host = "4.4.4.4",
            Port = 3076,
            ExpectedPeerId = peer3,
            Name = "Legacy",
            Map = "DESERT",
            Humans = 1,
            MaxHumans = 12,
            Phase = "LOBBY",
            IsLocalProbe = false,
            ProtocolVersion = ServerMatchHost.ProtocolVersion + 1,
            Probing = false,
            TimedOut = false,
            PingMs = 20
        };
        Assert.False(ServerBrowserSurfaceBuilder.CanJoinRow(incompatibleRow));
        controller.AddRow(incompatibleRow);
        Assert.False(controller.JoinRowByKey(incompatibleRow.Key));
        Assert.Contains("protocol", controller.FooterError, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(joinCalls);
    }
}
