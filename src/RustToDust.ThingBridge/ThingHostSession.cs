using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using GameCult.Thing.Contract;
using MessagePack;

namespace RustToDust.ThingBridge;

public delegate void MessagePackStateWriter(ref MessagePackWriter writer);

public readonly record struct ThingThemeColorSpec(string Name, ThingRgba Color);

public readonly record struct ThingThemeStyleSpec(
    string Name,
    ThingRgba Color,
    uint? FontId,
    float Size,
    bool Bold = false,
    bool Italic = false,
    bool Underline = false);

public readonly record struct ThingImeState(
    bool Active,
    bool Multiline,
    float CaretX,
    float CaretY,
    float CaretW,
    float CaretH,
    string Node,
    string Text,
    uint WindowStart,
    uint SelectionStart,
    uint SelectionEnd,
    bool HasComposition,
    uint CompositionStart,
    uint CompositionEnd)
{
    public static readonly ThingImeState Inactive = new(
        Active: false,
        Multiline: false,
        CaretX: 0f,
        CaretY: 0f,
        CaretW: 0f,
        CaretH: 0f,
        Node: string.Empty,
        Text: string.Empty,
        WindowStart: 0u,
        SelectionStart: 0u,
        SelectionEnd: 0u,
        HasComposition: false,
        CompositionStart: 0u,
        CompositionEnd: 0u);
}

public readonly record struct ThingDecodedEffect(uint Kind, string Target, byte[] ResumeBytes);

public readonly record struct ThingDecodedDiagnostic(uint Code, string Surface, string? Node, string Detail);

public readonly record struct ThingConfirmingState(bool Active, string Surface, string Node, string Command, string Text);

public sealed class ThingFrameResult
{
    public static readonly ThingFrameResult Empty = new(
        Array.Empty<ThingCmd>(),
        Array.Empty<ThingGlyph>(),
        Array.Empty<ThingPoint>(),
        Array.Empty<byte>(),
        Array.Empty<CommandInvocation>(),
        Array.Empty<ThingDecodedEffect>(),
        Array.Empty<ThingDecodedDiagnostic>(),
        hasNextWake: false,
        nextWakeMs: 0L,
        clipboardText: null,
        wantsPointer: false,
        wantsKeyboard: false,
        cursorShape: ThingNative.CursorDefault,
        isConfirming: false,
        ime: ThingImeState.Inactive);

    public ThingCmd[] Commands { get; }
    public ThingGlyph[] Glyphs { get; }
    public ThingPoint[] Points { get; }
    public byte[] Bytes { get; }
    public CommandInvocation[] Outbound { get; }
    public ThingDecodedEffect[] Effects { get; }
    public ThingDecodedDiagnostic[] Diagnostics { get; }
    public bool HasNextWake { get; }
    public long NextWakeMs { get; }
    public string? ClipboardText { get; }
    public bool WantsPointer { get; }
    public bool WantsKeyboard { get; }
    public uint CursorShape { get; }
    public bool IsConfirming { get; }
    public ThingImeState Ime { get; }

    public ThingFrameResult(
        ThingCmd[] commands,
        ThingGlyph[] glyphs,
        ThingPoint[] points,
        byte[] bytes,
        CommandInvocation[] outbound,
        ThingDecodedEffect[] effects,
        ThingDecodedDiagnostic[] diagnostics,
        bool hasNextWake,
        long nextWakeMs,
        string? clipboardText,
        bool wantsPointer,
        bool wantsKeyboard,
        uint cursorShape,
        bool isConfirming,
        ThingImeState ime)
    {
        Commands = commands;
        Glyphs = glyphs;
        Points = points;
        Bytes = bytes;
        Outbound = outbound;
        Effects = effects;
        Diagnostics = diagnostics;
        HasNextWake = hasNextWake;
        NextWakeMs = nextWakeMs;
        ClipboardText = clipboardText;
        WantsPointer = wantsPointer;
        WantsKeyboard = wantsKeyboard;
        CursorShape = cursorShape;
        IsConfirming = isConfirming;
        Ime = ime;
    }

    public string ReadSpanUtf8(uint off, uint len)
    {
        if (len == 0 || off + len > (uint)Bytes.Length)
        {
            return string.Empty;
        }
        return Encoding.UTF8.GetString(Bytes, (int)off, (int)len);
    }
}

/// <summary>
/// Managed owner for one isolated native <c>ThingHost</c> handle (<c>thing-ffi</c> ABI v1),
/// using <see cref="GameCult.Thing.Contract"/> directly for MessagePack wire serialization.
/// </summary>
public sealed unsafe class ThingHostSession : IDisposable
{
    public const string SurfaceSchemaId = "gamecult.thing.surface.v1";
    public const string CompositionSchemaId = "gamecult.thing.composition.v1";
    public const string CommandResultSchemaId = "gamecult.thing.command_result.v1";
    public const string AssetCatalogSchemaId = "gamecult.thing.asset_catalog.v1";

    private static readonly Type[] ContractDocumentTypes =
    {
        typeof(SurfaceDocument),
        typeof(CompositionDocument),
        typeof(CommandInvocation),
        typeof(CommandResult),
        typeof(AssetCatalog),
    };

    public static readonly CultDocumentRegistry ContractRegistry = CultDocumentRegistry.ForTypes(ContractDocumentTypes);

    private IntPtr _host;
    private bool _disposed;

    public ThingHostSession(string clientId = "rtd.client", uint invocationTimeoutMs = 15_000u)
    {
        uint abi = ThingNative.thing_ffi_abi_version();
        if (abi != ThingNative.AbiVersion)
        {
            throw new InvalidOperationException(
                $"thing_ffi ABI mismatch: expected v{ThingNative.AbiVersion}, got v{abi}.");
        }

        byte[] clientBytes = Encoding.UTF8.GetBytes(clientId ?? "rtd.client");
        IntPtr handle = IntPtr.Zero;
        int rc;
        fixed (byte* pClient = clientBytes)
        {
            rc = ThingNative.thing_host_create(
                clientBytes.Length == 0 ? null : pClient,
                (uint)clientBytes.Length,
                invocationTimeoutMs,
                &handle);
        }

        if (rc != ThingNative.Ok || handle == IntPtr.Zero)
        {
            throw new InvalidOperationException($"thing_host_create failed with status {rc}.");
        }

        _host = handle;
    }

    public bool IsDisposed => _disposed;

    public uint RegisterFont(ReadOnlySpan<byte> ttfBytes, float wght = 400f, float wdth = 100f, float slnt = 0f)
    {
        EnsureAlive();
        uint fontId = 0;
        int rc;
        fixed (byte* pBytes = ttfBytes)
        {
            rc = ThingNative.thing_host_register_font(
                _host,
                ttfBytes.IsEmpty ? null : pBytes,
                (uint)ttfBytes.Length,
                wght,
                wdth,
                slnt,
                &fontId);
        }
        CheckStatus(rc, nameof(ThingNative.thing_host_register_font));
        return fontId;
    }

    public void SetTheme(
        ReadOnlySpan<ThingThemeColorSpec> colors,
        ReadOnlySpan<ThingThemeStyleSpec> styles,
        float scrollbarWidth = 8f)
    {
        EnsureAlive();
        var pinned = new List<GCHandle>(colors.Length + styles.Length);
        try
        {
            var nativeColors = colors.Length > 0 ? new ThingThemeColor[colors.Length] : Array.Empty<ThingThemeColor>();
            for (int i = 0; i < colors.Length; i++)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(colors[i].Name);
                IntPtr ptr = PinBytes(utf8, pinned);
                nativeColors[i] = new ThingThemeColor
                {
                    NamePtr = ptr,
                    NameLen = (uint)utf8.Length,
                    Color = colors[i].Color
                };
            }

            var nativeStyles = styles.Length > 0 ? new ThingThemeStyle[styles.Length] : Array.Empty<ThingThemeStyle>();
            for (int i = 0; i < styles.Length; i++)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(styles[i].Name);
                IntPtr ptr = PinBytes(utf8, pinned);
                nativeStyles[i] = new ThingThemeStyle
                {
                    NamePtr = ptr,
                    NameLen = (uint)utf8.Length,
                    Color = styles[i].Color,
                    HasFont = styles[i].FontId.HasValue ? 1u : 0u,
                    FontId = styles[i].FontId ?? 0u,
                    Size = styles[i].Size,
                    Bold = styles[i].Bold ? 1u : 0u,
                    Italic = styles[i].Italic ? 1u : 0u,
                    Underline = styles[i].Underline ? 1u : 0u
                };
            }

            int rc;
            fixed (ThingThemeColor* pColors = nativeColors)
            fixed (ThingThemeStyle* pStyles = nativeStyles)
            {
                rc = ThingNative.thing_host_set_theme(
                    _host,
                    nativeColors.Length == 0 ? null : pColors,
                    (uint)nativeColors.Length,
                    nativeStyles.Length == 0 ? null : pStyles,
                    (uint)nativeStyles.Length,
                    scrollbarWidth);
            }
            CheckStatus(rc, nameof(ThingNative.thing_host_set_theme));
        }
        finally
        {
            UnpinAll(pinned);
        }
    }

    public void RegisterSchema(string schemaId, params string[] memberNames)
    {
        EnsureAlive();
        byte[] schemaBytes = Encoding.UTF8.GetBytes(schemaId);
        var pinned = new List<GCHandle>(memberNames.Length);
        try
        {
            var members = memberNames.Length > 0 ? new ThingStateMember[memberNames.Length] : Array.Empty<ThingStateMember>();
            for (int i = 0; i < memberNames.Length; i++)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(memberNames[i]);
                IntPtr ptr = PinBytes(utf8, pinned);
                members[i] = new ThingStateMember
                {
                    NamePtr = ptr,
                    NameLen = (uint)utf8.Length,
                    Slot = (uint)i
                };
            }

            int rc;
            fixed (byte* pSchema = schemaBytes)
            fixed (ThingStateMember* pMembers = members)
            {
                rc = ThingNative.thing_host_register_schema(
                    _host,
                    schemaBytes.Length == 0 ? null : pSchema,
                    (uint)schemaBytes.Length,
                    members.Length == 0 ? null : pMembers,
                    (uint)members.Length);
            }
            CheckStatus(rc, nameof(ThingNative.thing_host_register_schema));
        }
        finally
        {
            UnpinAll(pinned);
        }
    }

    public void AdmitContract(
        string providerId,
        string schemaId,
        string key,
        ReadOnlySpan<byte> payload,
        DateTimeOffset? storedAt = null)
    {
        EnsureAlive();
        byte[] pProviderBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] pSchemaBytes = Encoding.UTF8.GetBytes(schemaId);
        byte[] pKeyBytes = Encoding.UTF8.GetBytes(key);
        byte[] pStoredAtBytes = Encoding.UTF8.GetBytes((storedAt ?? DateTimeOffset.UtcNow).ToString("O"));

        int rc;
        fixed (byte* pProvider = pProviderBytes)
        fixed (byte* pSchema = pSchemaBytes)
        fixed (byte* pKey = pKeyBytes)
        fixed (byte* pPayload = payload)
        fixed (byte* pStoredAt = pStoredAtBytes)
        {
            rc = ThingNative.thing_host_admit_contract(
                _host,
                pProviderBytes.Length == 0 ? null : pProvider, (uint)pProviderBytes.Length,
                pSchemaBytes.Length == 0 ? null : pSchema, (uint)pSchemaBytes.Length,
                pKeyBytes.Length == 0 ? null : pKey, (uint)pKeyBytes.Length,
                payload.IsEmpty ? null : pPayload, (uint)payload.Length,
                pStoredAtBytes.Length == 0 ? null : pStoredAt, (uint)pStoredAtBytes.Length);
        }
        CheckStatus(rc, nameof(ThingNative.thing_host_admit_contract));
    }

    public void AdmitSurface(SurfaceDocument surface, DateTimeOffset? storedAt = null)
    {
        byte[] payload = CultDocumentMessagePackSerialization.SerializeUntyped(
            surface,
            typeof(SurfaceDocument),
            ContractRegistry);
        AdmitContract(surface.ProviderId, SurfaceSchemaId, surface.RecordKey, payload, storedAt);
    }

    public void AdmitCommandResult(string providerId, CommandResult result, DateTimeOffset? storedAt = null)
    {
        byte[] payload = CultDocumentMessagePackSerialization.SerializeUntyped(
            result,
            typeof(CommandResult),
            ContractRegistry);
        AdmitContract(providerId, CommandResultSchemaId, result.RecordKey, payload, storedAt);
    }

    public void AdmitState(string providerId, string schemaId, string key, ReadOnlySpan<byte> payload)
    {
        EnsureAlive();
        byte[] pProviderBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] pSchemaBytes = Encoding.UTF8.GetBytes(schemaId);
        byte[] pKeyBytes = Encoding.UTF8.GetBytes(key);

        int rc;
        fixed (byte* pProvider = pProviderBytes)
        fixed (byte* pSchema = pSchemaBytes)
        fixed (byte* pKey = pKeyBytes)
        fixed (byte* pPayload = payload)
        {
            rc = ThingNative.thing_host_admit_state(
                _host,
                pProviderBytes.Length == 0 ? null : pProvider, (uint)pProviderBytes.Length,
                pSchemaBytes.Length == 0 ? null : pSchema, (uint)pSchemaBytes.Length,
                pKeyBytes.Length == 0 ? null : pKey, (uint)pKeyBytes.Length,
                payload.IsEmpty ? null : pPayload, (uint)payload.Length);
        }
        CheckStatus(rc, nameof(ThingNative.thing_host_admit_state));
    }

    public void AdmitStateArray(string providerId, string schemaId, string key, MessagePackStateWriter writeArray)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new MessagePackWriter(buffer);
        writeArray(ref writer);
        writer.Flush();
        AdmitState(providerId, schemaId, key, buffer.WrittenSpan);
    }

    public void DeleteRecord(string providerId, string schemaId, string key)
    {
        EnsureAlive();
        byte[] pProviderBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] pSchemaBytes = Encoding.UTF8.GetBytes(schemaId);
        byte[] pKeyBytes = Encoding.UTF8.GetBytes(key);

        int rc;
        fixed (byte* pProvider = pProviderBytes)
        fixed (byte* pSchema = pSchemaBytes)
        fixed (byte* pKey = pKeyBytes)
        {
            rc = ThingNative.thing_host_delete_record(
                _host,
                pProviderBytes.Length == 0 ? null : pProvider, (uint)pProviderBytes.Length,
                pSchemaBytes.Length == 0 ? null : pSchema, (uint)pSchemaBytes.Length,
                pKeyBytes.Length == 0 ? null : pKey, (uint)pKeyBytes.Length);
        }
        CheckStatus(rc, nameof(ThingNative.thing_host_delete_record));
    }

    public void RefuseRecord(string providerId, string schemaId, string key, string detail)
    {
        EnsureAlive();
        byte[] pProviderBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] pSchemaBytes = Encoding.UTF8.GetBytes(schemaId);
        byte[] pKeyBytes = Encoding.UTF8.GetBytes(key);
        byte[] pDetailBytes = Encoding.UTF8.GetBytes(detail ?? string.Empty);

        int rc;
        fixed (byte* pProvider = pProviderBytes)
        fixed (byte* pSchema = pSchemaBytes)
        fixed (byte* pKey = pKeyBytes)
        fixed (byte* pDetail = pDetailBytes)
        {
            rc = ThingNative.thing_host_refuse_record(
                _host,
                pProviderBytes.Length == 0 ? null : pProvider, (uint)pProviderBytes.Length,
                pSchemaBytes.Length == 0 ? null : pSchema, (uint)pSchemaBytes.Length,
                pKeyBytes.Length == 0 ? null : pKey, (uint)pKeyBytes.Length,
                pDetailBytes.Length == 0 ? null : pDetail, (uint)pDetailBytes.Length);
        }
        CheckStatus(rc, nameof(ThingNative.thing_host_refuse_record));
    }

    public void PurgeRecords(string providerId, string schemaId)
    {
        EnsureAlive();
        byte[] pProviderBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] pSchemaBytes = Encoding.UTF8.GetBytes(schemaId);

        int rc;
        fixed (byte* pProvider = pProviderBytes)
        fixed (byte* pSchema = pSchemaBytes)
        {
            rc = ThingNative.thing_host_purge_records(
                _host,
                pProviderBytes.Length == 0 ? null : pProvider, (uint)pProviderBytes.Length,
                pSchemaBytes.Length == 0 ? null : pSchema, (uint)pSchemaBytes.Length);
        }
        CheckStatus(rc, nameof(ThingNative.thing_host_purge_records));
    }

    public void ShowSurface(string providerId, string surfaceKey)
    {
        EnsureAlive();
        byte[] pProviderBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] pKeyBytes = Encoding.UTF8.GetBytes(surfaceKey);

        int rc;
        fixed (byte* pProvider = pProviderBytes)
        fixed (byte* pKey = pKeyBytes)
        {
            rc = ThingNative.thing_host_show_surface(
                _host,
                pProviderBytes.Length == 0 ? null : pProvider, (uint)pProviderBytes.Length,
                pKeyBytes.Length == 0 ? null : pKey, (uint)pKeyBytes.Length);
        }
        CheckStatus(rc, nameof(ThingNative.thing_host_show_surface));
    }

    public void ClearSurface()
    {
        EnsureAlive();
        int rc = ThingNative.thing_host_clear_surface(_host);
        CheckStatus(rc, nameof(ThingNative.thing_host_clear_surface));
    }

    public void PushInput(in ThingInput input)
    {
        EnsureAlive();
        ThingInput copy = input;
        int rc = ThingNative.thing_host_push_input(_host, &copy);
        CheckStatus(rc, nameof(ThingNative.thing_host_push_input));
    }

    public void PushPointerMove(float x, float y, uint modifiers = 0u)
    {
        PushInput(new ThingInput
        {
            Kind = ThingNative.InputPointerMove,
            X = x,
            Y = y,
            Modifiers = modifiers
        });
    }

    public void PushPointerButton(bool down, float x, float y, uint button = ThingNative.ButtonPrimary, uint modifiers = 0u)
    {
        PushInput(new ThingInput
        {
            Kind = down ? ThingNative.InputPointerDown : ThingNative.InputPointerUp,
            X = x,
            Y = y,
            Button = button,
            Modifiers = modifiers
        });
    }

    public void PushPointerCancel()
    {
        PushInput(new ThingInput { Kind = ThingNative.InputPointerCancel });
    }

    public void PushWheel(float x, float y, float dx, float dy, uint unit = ThingNative.WheelLines, uint modifiers = 0u)
    {
        PushInput(new ThingInput
        {
            Kind = ThingNative.InputWheel,
            X = x,
            Y = y,
            Dx = dx,
            Dy = dy,
            WheelUnit = unit,
            Modifiers = modifiers
        });
    }

    public void PushKey(uint keyKind, uint keyCode = 0u, uint modifiers = 0u, bool repeat = false)
    {
        PushInput(new ThingInput
        {
            Kind = ThingNative.InputKey,
            KeyKind = keyKind,
            KeyCode = keyCode,
            Modifiers = modifiers,
            Repeat = repeat ? 1u : 0u
        });
    }

    public void PushText(string text)
    {
        EnsureAlive();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        fixed (byte* pUtf8 = utf8)
        {
            var input = new ThingInput
            {
                Kind = ThingNative.InputText,
                TextPtr = (IntPtr)pUtf8,
                TextLen = (uint)utf8.Length
            };
            int rc = ThingNative.thing_host_push_input(_host, &input);
            CheckStatus(rc, nameof(ThingNative.thing_host_push_input));
        }
    }

    public void PushFocus(bool focused)
    {
        PushInput(new ThingInput
        {
            Kind = ThingNative.InputFocus,
            Focused = focused ? 1u : 0u
        });
    }

    /// <summary>
    /// Clears focused node state in <c>thing-core</c> by clicking an off-surface point
    /// (<c>(-1, -1)</c>) followed by pointer cancel so <c>Focus.node</c> becomes <c>None</c>
    /// and <c>Ime.Active</c> drops to <c>false</c>.
    /// </summary>
    public void ClearFocus()
    {
        EnsureAlive();
        PushPointerButton(down: true, x: -1f, y: -1f, button: ThingNative.ButtonPrimary);
        PushPointerButton(down: false, x: -1f, y: -1f, button: ThingNative.ButtonPrimary);
        PushPointerCancel();
    }

    public void Confirm(bool accept, long nowMs)
    {
        EnsureAlive();
        int rc = ThingNative.thing_host_confirm(_host, accept ? 1u : 0u, nowMs);
        CheckStatus(rc, nameof(ThingNative.thing_host_confirm));
    }

    public ThingConfirmingState GetConfirming()
    {
        EnsureAlive();
        ThingConfirming raw = default;
        int rc = ThingNative.thing_host_confirming(_host, &raw);
        CheckStatus(rc, nameof(ThingNative.thing_host_confirming));
        if (raw.Active == 0)
        {
            return new ThingConfirmingState(false, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        return new ThingConfirmingState(
            Active: true,
            Surface: ReadRawUtf8(raw.SurfacePtr, raw.SurfaceLen),
            Node: ReadRawUtf8(raw.NodePtr, raw.NodeLen),
            Command: ReadRawUtf8(raw.CommandPtr, raw.CommandLen),
            Text: ReadRawUtf8(raw.TextPtr, raw.TextLen));
    }

    public void Resume(ReadOnlySpan<byte> resumeBytes, long nowMs)
    {
        EnsureAlive();
        int rc;
        fixed (byte* pResume = resumeBytes)
        {
            rc = ThingNative.thing_host_resume(
                _host,
                resumeBytes.IsEmpty ? null : pResume,
                (uint)resumeBytes.Length,
                nowMs);
        }
        CheckStatus(rc, nameof(ThingNative.thing_host_resume));
    }

    public ThingFrameResult Frame(long nowMs, float viewportW, float viewportH, float scale = 1f)
    {
        EnsureAlive();
        ThingFrameView* pView = null;
        int rc = ThingNative.thing_host_frame(_host, nowMs, viewportW, viewportH, scale, &pView);
        CheckStatus(rc, nameof(ThingNative.thing_host_frame));
        if (pView == null)
        {
            return ThingFrameResult.Empty;
        }

        ref readonly ThingFrameView v = ref *pView;

        ThingCmd[] commands = CopyArray<ThingCmd>(v.CommandsPtr, v.CommandsLen);
        ThingGlyph[] glyphs = CopyArray<ThingGlyph>(v.GlyphsPtr, v.GlyphsLen);
        ThingPoint[] points = CopyArray<ThingPoint>(v.PointsPtr, v.PointsLen);
        byte[] bytes = CopyArray<byte>(v.BytesPtr, v.BytesLen);

        CommandInvocation[] outbound;
        if (v.OutboundLen > 0 && v.OutboundPtr != IntPtr.Zero)
        {
            outbound = new CommandInvocation[v.OutboundLen];
            ThingSpan* spans = (ThingSpan*)v.OutboundPtr;
            for (int i = 0; i < (int)v.OutboundLen; i++)
            {
                ThingSpan sp = spans[i];
                byte[] slice = new byte[sp.Len];
                Buffer.BlockCopy(bytes, (int)sp.Off, slice, 0, (int)sp.Len);
                outbound[i] = (CommandInvocation)CultDocumentMessagePackSerialization.DeserializeUntyped(
                    typeof(CommandInvocation),
                    slice,
                    ContractRegistry);
            }
        }
        else
        {
            outbound = Array.Empty<CommandInvocation>();
        }

        ThingDecodedEffect[] effects;
        if (v.EffectsLen > 0 && v.EffectsPtr != IntPtr.Zero)
        {
            effects = new ThingDecodedEffect[v.EffectsLen];
            ThingEffect* rawEffects = (ThingEffect*)v.EffectsPtr;
            for (int i = 0; i < (int)v.EffectsLen; i++)
            {
                ThingEffect ef = rawEffects[i];
                string target = ReadSpanUtf8(bytes, ef.Target);
                byte[] resume = ef.ResumeBytes.Len > 0
                    ? SliceBytes(bytes, ef.ResumeBytes)
                    : Array.Empty<byte>();
                effects[i] = new ThingDecodedEffect(ef.Kind, target, resume);
            }
        }
        else
        {
            effects = Array.Empty<ThingDecodedEffect>();
        }

        ThingDecodedDiagnostic[] diagnostics;
        if (v.DiagnosticsLen > 0 && v.DiagnosticsPtr != IntPtr.Zero)
        {
            diagnostics = new ThingDecodedDiagnostic[v.DiagnosticsLen];
            ThingDiagnostic* rawDiags = (ThingDiagnostic*)v.DiagnosticsPtr;
            for (int i = 0; i < (int)v.DiagnosticsLen; i++)
            {
                ThingDiagnostic d = rawDiags[i];
                diagnostics[i] = new ThingDecodedDiagnostic(
                    d.Code,
                    ReadSpanUtf8(bytes, d.Surface),
                    d.HasNode != 0 ? ReadSpanUtf8(bytes, d.Node) : null,
                    ReadSpanUtf8(bytes, d.Detail));
            }
        }
        else
        {
            diagnostics = Array.Empty<ThingDecodedDiagnostic>();
        }

        string? clipboardText = v.HasClipboard != 0
            ? ReadSpanUtf8(bytes, v.Clipboard)
            : null;

        ThingImeState ime = v.Ime.Active != 0
            ? new ThingImeState(
                Active: true,
                Multiline: v.Ime.Multiline != 0,
                CaretX: v.Ime.CaretX,
                CaretY: v.Ime.CaretY,
                CaretW: v.Ime.CaretW,
                CaretH: v.Ime.CaretH,
                Node: ReadSpanUtf8(bytes, v.Ime.Node),
                Text: ReadSpanUtf8(bytes, v.Ime.Text),
                WindowStart: v.Ime.WindowStart,
                SelectionStart: v.Ime.SelectionStart,
                SelectionEnd: v.Ime.SelectionEnd,
                HasComposition: v.Ime.HasComposition != 0,
                CompositionStart: v.Ime.CompositionStart,
                CompositionEnd: v.Ime.CompositionEnd)
            : ThingImeState.Inactive;

        return new ThingFrameResult(
            commands,
            glyphs,
            points,
            bytes,
            outbound,
            effects,
            diagnostics,
            hasNextWake: v.HasNextWake != 0,
            nextWakeMs: v.NextWakeMs,
            clipboardText: clipboardText,
            wantsPointer: v.WantsPointer != 0,
            wantsKeyboard: v.WantsKeyboard != 0,
            cursorShape: v.CursorShape,
            isConfirming: v.IsConfirming != 0,
            ime: ime);
    }

    public ThingFrameResult ClearSurfaceAndPurgeDrafts(
        SurfaceDocument surface,
        long nowMs,
        float viewportW,
        float viewportH,
        float scale = 1f,
        bool reshow = false)
    {
        EnsureAlive();
        if (surface is null)
        {
            throw new ArgumentNullException(nameof(surface));
        }

        // 1. Delete surface while shown -> Frame drains Change::Delete -> purges Core.drafts for this surface.
        DeleteRecord(surface.ProviderId, SurfaceSchemaId, surface.RecordKey);
        Frame(nowMs, viewportW, viewportH, scale);

        // 2. Clear surface -> Frame runs Core::switch() -> removes Resolver version tombstone & sets core.shown = None.
        ClearSurface();
        ThingFrameResult cleared = Frame(nowMs, viewportW, viewportH, scale);

        // 3. Re-admit surface so it is ready in RecordStore for the next ShowSurface without tombstone conflict.
        AdmitSurface(surface);

        if (!reshow)
        {
            return cleared;
        }

        // 4. Optional immediate reshow for post-blur draft reset -> rebinds cleanly from fresh sanitized state.
        ShowSurface(surface.ProviderId, surface.RecordKey);
        PushFocus(true);
        return Frame(nowMs, viewportW, viewportH, scale);
    }

    public string GetLastError()
    {
        if (_host == IntPtr.Zero)
        {
            return string.Empty;
        }
        byte* ptr = null;
        uint len = 0;
        int rc = ThingNative.thing_host_last_error(_host, &ptr, &len);
        if (rc != ThingNative.Ok || ptr == null || len == 0)
        {
            return string.Empty;
        }
        return Encoding.UTF8.GetString(ptr, (int)len);
    }

    ~ThingHostSession()
    {
        Dispose(disposing: false);
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_host != IntPtr.Zero)
        {
            ThingNative.thing_host_destroy(_host);
            _host = IntPtr.Zero;
        }
    }

    private void EnsureAlive()
    {
        if (_disposed || _host == IntPtr.Zero)
        {
            throw new ObjectDisposedException(nameof(ThingHostSession));
        }
    }

    private void CheckStatus(int status, string callName)
    {
        if (status == ThingNative.Ok)
        {
            return;
        }
        string err = GetLastError();
        throw new InvalidOperationException(
            string.IsNullOrEmpty(err)
                ? $"{callName} failed with status {status}."
                : $"{callName} failed with status {status}: {err}");
    }

    private static IntPtr PinBytes(byte[] bytes, List<GCHandle> pinned)
    {
        if (bytes.Length == 0)
        {
            return IntPtr.Zero;
        }
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        pinned.Add(handle);
        return handle.AddrOfPinnedObject();
    }

    private static void UnpinAll(List<GCHandle> pinned)
    {
        for (int i = 0; i < pinned.Count; i++)
        {
            if (pinned[i].IsAllocated)
            {
                pinned[i].Free();
            }
        }
    }

    private static T[] CopyArray<T>(IntPtr ptr, uint len) where T : unmanaged
    {
        if (len == 0 || ptr == IntPtr.Zero)
        {
            return Array.Empty<T>();
        }
        var arr = new T[len];
        new ReadOnlySpan<T>((void*)ptr, (int)len).CopyTo(arr);
        return arr;
    }

    private static string ReadRawUtf8(IntPtr ptr, uint len)
    {
        if (ptr == IntPtr.Zero || len == 0)
        {
            return string.Empty;
        }
        return Encoding.UTF8.GetString((byte*)ptr, (int)len);
    }

    private static string ReadSpanUtf8(byte[] arena, ThingSpan span)
    {
        if (span.Len == 0 || span.Off + span.Len > (uint)arena.Length)
        {
            return string.Empty;
        }
        return Encoding.UTF8.GetString(arena, (int)span.Off, (int)span.Len);
    }

    private static byte[] SliceBytes(byte[] arena, ThingSpan span)
    {
        if (span.Len == 0 || span.Off + span.Len > (uint)arena.Length)
        {
            return Array.Empty<byte>();
        }
        var copy = new byte[span.Len];
        Buffer.BlockCopy(arena, (int)span.Off, copy, 0, (int)span.Len);
        return copy;
    }
}
