using System;
using System.Runtime.InteropServices;

namespace RustToDust.ThingBridge;

/// <summary>
/// P/Invoke declarations and C99 ABI v1 structs matching <c>crates/thing-ffi/include/thing_ffi.h</c>.
/// </summary>
public static unsafe class ThingNative
{
    public const string LibraryName = "thing_ffi";
    public const uint AbiVersion = 1u;

    // Status codes
    public const int Ok = 0;
    public const int ErrNull = -1;
    public const int ErrInvalidArg = -2;
    public const int ErrInvalidUtf8 = -3;
    public const int ErrInvalidFont = -4;
    public const int ErrCodec = -5;
    public const int ErrPanic = -6;
    public const int ErrInternal = -7;

    // RenderCommand kinds (ThingCmd.Kind)
    public const uint CmdFillRect = 0u;
    public const uint CmdStrokeRect = 1u;
    public const uint CmdText = 2u;
    public const uint CmdImage = 3u;
    public const uint CmdClipPush = 4u;
    public const uint CmdClipPop = 5u;
    public const uint CmdPolyline = 6u;
    public const uint CmdPolygon = 7u;
    public const uint CmdEmbed = 8u;

    // HostEffect kinds (ThingEffect.Kind)
    public const uint EffectOpenSurface = 0u;
    public const uint EffectOpenExternal = 1u;

    // Host cursor shapes (ThingFrameView.CursorShape)
    public const uint CursorDefault = 0u;
    public const uint CursorPointer = 1u;
    public const uint CursorText = 2u;
    public const uint CursorEwResize = 3u;
    public const uint CursorNsResize = 4u;

    // Diagnostic codes (0..=26)
    public const uint DiagDecodeRefused = 0u;
    public const uint DiagUnresolvedUse = 1u;
    public const uint DiagCompositionCycle = 2u;
    public const uint DiagCompositionInvalid = 3u;
    public const uint DiagUndeclaredCommand = 4u;
    public const uint DiagDuplicateNodeId = 5u;
    public const uint DiagUnboundParam = 6u;
    public const uint DiagExpansionLimit = 7u;
    public const uint DiagTooDeepToResolve = 8u;
    public const uint DiagBindSchemaMismatch = 9u;
    public const uint DiagAssetMissing = 10u;
    public const uint DiagBindMemberMissing = 11u;
    public const uint DiagBindTypeMismatch = 12u;
    public const uint DiagRepeatKeyDuplicate = 13u;
    public const uint DiagStaleVersionIgnored = 14u;
    public const uint DiagStyleValueInvalid = 15u;
    public const uint DiagLayoutOutOfRange = 16u;
    public const uint DiagOverlayAnchorMissing = 17u;
    public const uint DiagThemeTokenUnknown = 18u;
    public const uint DiagMalformedResult = 19u;
    public const uint DiagUnknownInvocation = 20u;
    public const uint DiagResultAfterTerminal = 21u;
    public const uint DiagInvocationTimedOut = 22u;
    public const uint DiagCaptureUnavailable = 23u;
    public const uint DiagCaptureUndeclared = 24u;
    public const uint DiagActivationRefused = 25u;
    public const uint DiagActivationBlocked = 26u;

    // Input event kinds (ThingInput.Kind)
    public const uint InputKey = 0u;
    public const uint InputText = 1u;
    public const uint InputCompose = 2u;
    public const uint InputPointerDown = 3u;
    public const uint InputPointerMove = 4u;
    public const uint InputPointerUp = 5u;
    public const uint InputPointerCancel = 6u;
    public const uint InputWheel = 7u;
    public const uint InputFocus = 8u;

    // Modifier bitflags (ThingInput.Modifiers)
    public const uint ModShift = 1u;
    public const uint ModCtrl = 2u;
    public const uint ModAlt = 4u;
    public const uint ModMeta = 8u;

    // Pointer buttons (ThingInput.Button)
    public const uint ButtonPrimary = 0u;
    public const uint ButtonSecondary = 1u;
    public const uint ButtonMiddle = 2u;

    // Wheel units (ThingInput.WheelUnit)
    public const uint WheelUnits = 0u;
    public const uint WheelLines = 1u;

    // Key kinds (ThingInput.KeyKind)
    public const uint KeyChar = 0u;
    public const uint KeyEnter = 1u;
    public const uint KeyTab = 2u;
    public const uint KeyBackspace = 3u;
    public const uint KeyDelete = 4u;
    public const uint KeyEscape = 5u;
    public const uint KeyLeft = 6u;
    public const uint KeyRight = 7u;
    public const uint KeyUp = 8u;
    public const uint KeyDown = 9u;
    public const uint KeyHome = 10u;
    public const uint KeyEnd = 11u;
    public const uint KeyPageUp = 12u;
    public const uint KeyPageDown = 13u;
    public const uint KeyInsert = 14u;
    public const uint KeyF = 15u;

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern uint thing_ffi_abi_version();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_create(
        byte* client_ptr,
        uint client_len,
        uint timeout_ms,
        IntPtr* out_host);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void thing_host_destroy(IntPtr host);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_last_error(
        IntPtr host,
        byte** out_ptr,
        uint* out_len);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_register_font(
        IntPtr host,
        byte* bytes_ptr,
        uint bytes_len,
        float wght,
        float wdth,
        float slnt,
        uint* out_font_id);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_set_theme(
        IntPtr host,
        ThingThemeColor* colors_ptr,
        uint colors_len,
        ThingThemeStyle* styles_ptr,
        uint styles_len,
        float scrollbar);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_register_schema(
        IntPtr host,
        byte* schema_ptr,
        uint schema_len,
        ThingStateMember* members_ptr,
        uint members_len);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_admit_contract(
        IntPtr host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len,
        byte* key_ptr,
        uint key_len,
        byte* payload_ptr,
        uint payload_len,
        byte* stored_at_ptr,
        uint stored_at_len);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_admit_state(
        IntPtr host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len,
        byte* key_ptr,
        uint key_len,
        byte* payload_ptr,
        uint payload_len);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_delete_record(
        IntPtr host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len,
        byte* key_ptr,
        uint key_len);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_refuse_record(
        IntPtr host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len,
        byte* key_ptr,
        uint key_len,
        byte* detail_ptr,
        uint detail_len);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_purge_records(
        IntPtr host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_show_surface(
        IntPtr host,
        byte* provider_ptr,
        uint provider_len,
        byte* key_ptr,
        uint key_len);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_clear_surface(IntPtr host);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_push_input(IntPtr host, ThingInput* input);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_confirm(IntPtr host, uint accept, long now_ms);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_confirming(IntPtr host, ThingConfirming* out_confirming);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_resume(
        IntPtr host,
        byte* resume_ptr,
        uint resume_len,
        long now_ms);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int thing_host_frame(
        IntPtr host,
        long now_ms,
        float viewport_w,
        float viewport_h,
        float scale,
        ThingFrameView** out_frame);
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingRgba
{
    public byte R;
    public byte G;
    public byte B;
    public byte A;

    public ThingRgba(byte r, byte g, byte b, byte a = 255)
    {
        R = r;
        G = g;
        B = b;
        A = a;
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingSpan
{
    public uint Off;
    public uint Len;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingGlyph
{
    public uint Id;
    public float X;
    public float Y;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingPoint
{
    public float X;
    public float Y;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingCmd
{
    public uint Kind;
    public ThingRgba Color;
    public float X;
    public float Y;
    public float W;
    public float H;
    public float RadiusOrSize;
    public float StrokeWidth;
    public uint Off1;
    public uint Len1;
    public uint Off2;
    public uint Len2;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingIme
{
    public uint Active;
    public uint Multiline;
    public float CaretX;
    public float CaretY;
    public float CaretW;
    public float CaretH;
    public ThingSpan Node;
    public ThingSpan Text;
    public uint WindowStart;
    public uint SelectionStart;
    public uint SelectionEnd;
    public uint HasComposition;
    public uint CompositionStart;
    public uint CompositionEnd;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingEffect
{
    public uint Kind;
    public ThingSpan Target;
    public ThingSpan ResumeBytes;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingDiagnostic
{
    public uint Code;
    public uint HasNode;
    public ThingSpan Surface;
    public ThingSpan Node;
    public ThingSpan Detail;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingConfirming
{
    public IntPtr SurfacePtr;
    public IntPtr NodePtr;
    public IntPtr CommandPtr;
    public IntPtr TextPtr;
    public uint Active;
    public uint SurfaceLen;
    public uint NodeLen;
    public uint CommandLen;
    public uint TextLen;
    public uint Pad;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingInput
{
    public IntPtr TextPtr;
    public uint Kind;
    public uint TextLen;
    public float X;
    public float Y;
    public float Dx;
    public float Dy;
    public uint Modifiers;
    public uint Button;
    public uint WheelUnit;
    public uint KeyKind;
    public uint KeyCode;
    public uint Repeat;
    public uint Focused;
    public uint HasCursor;
    public uint CursorStart;
    public uint CursorEnd;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingThemeColor
{
    public IntPtr NamePtr;
    public uint NameLen;
    public ThingRgba Color;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingThemeStyle
{
    public IntPtr NamePtr;
    public uint NameLen;
    public ThingRgba Color;
    public uint HasFont;
    public uint FontId;
    public float Size;
    public uint Bold;
    public uint Italic;
    public uint Underline;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingStateMember
{
    public IntPtr NamePtr;
    public uint NameLen;
    public uint Slot;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingFrameView
{
    public IntPtr CommandsPtr;
    public IntPtr GlyphsPtr;
    public IntPtr PointsPtr;
    public IntPtr BytesPtr;
    public IntPtr OutboundPtr;
    public IntPtr EffectsPtr;
    public IntPtr DiagnosticsPtr;
    public long NextWakeMs;
    public uint CommandsLen;
    public uint GlyphsLen;
    public uint PointsLen;
    public uint BytesLen;
    public uint OutboundLen;
    public uint EffectsLen;
    public uint DiagnosticsLen;
    public uint HasNextWake;
    public uint HasClipboard;
    public ThingSpan Clipboard;
    public uint WantsPointer;
    public uint WantsKeyboard;
    public uint CursorShape;
    public uint IsConfirming;
    public uint Pad;
    public ThingIme Ime;
}
