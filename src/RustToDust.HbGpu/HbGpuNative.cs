using System;
using System.Runtime.InteropServices;

namespace RustToDust.HbGpu;

public static unsafe class HbGpuNative
{
    public const string LibraryName = "rtd_hbgpu";

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "rtd_hb_version_string")]
    private static extern IntPtr NativeVersionString();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "rtd_hb_shader_source")]
    private static extern IntPtr NativeShaderSource(uint stage, uint kind);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "rtd_hb_font_create")]
    public static extern IntPtr FontCreate(
        byte* ttf,
        uint len,
        uint faceIndex,
        out RtdHbFontMetrics outMetrics);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "rtd_hb_font_create_variant")]
    public static extern IntPtr FontCreateVariant(
        IntPtr baseFont,
        float wght,
        float wdth,
        float slnt);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "rtd_hb_font_destroy")]
    public static extern void FontDestroy(IntPtr font);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "rtd_hb_shape_utf16")]
    public static extern uint ShapeUtf16(
        IntPtr font,
        char* utf16,
        uint charLen,
        uint featureFlags,
        RtdHbShapedGlyph* outGlyphs,
        uint cap);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "rtd_hb_encode_glyph")]
    public static extern int EncodeGlyph(
        IntPtr font,
        uint glyphId,
        short* outRgba16i,
        uint capTexels,
        out RtdHbExtents outExt);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "rtd_hb_encode_path")]
    public static extern int EncodePath(
        uint designUpem,
        byte* verbs,
        uint nVerbs,
        float* args,
        uint nArgs,
        short* outRgba16i,
        uint capTexels,
        out RtdHbExtents outExt);

    public static string GetVersionString() =>
        Marshal.PtrToStringUTF8(NativeVersionString()) ?? string.Empty;

    public static string GetShaderSource(HbGpuShaderStage stage, HbGpuShaderKind kind) =>
        Marshal.PtrToStringUTF8(NativeShaderSource((uint)stage, (uint)kind)) ?? string.Empty;
}
