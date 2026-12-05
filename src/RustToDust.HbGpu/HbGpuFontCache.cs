using System;
using System.Collections.Generic;
using System.IO;

namespace RustToDust.HbGpu;

/// <summary>
/// Owns loaded font faces and lazy quantized-axis (wght, wdth, slnt) hb_font_t* handles.
/// Avoids per-frame hb_font_set_variations thrash.
/// </summary>
public sealed unsafe class HbGpuFontCache : IDisposable
{
    private readonly Dictionary<byte, IntPtr> _baseFaces = new();
    private readonly Dictionary<byte, RtdHbFontMetrics> _metrics = new();
    private readonly Dictionary<HbGpuStyleKey, IntPtr> _styles = new();
    private bool _disposed;

    public byte RegisterFontFromFile(byte fontId, string path, uint faceIndex = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] bytes = File.ReadAllBytes(path);
        return RegisterFont(fontId, bytes, faceIndex);
    }

    public byte RegisterFont(byte fontId, ReadOnlySpan<byte> ttfBytes, uint faceIndex = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ttfBytes.IsEmpty)
        {
            throw new ArgumentException("Font bytes cannot be empty.", nameof(ttfBytes));
        }

        if (_baseFaces.TryGetValue(fontId, out IntPtr existing) && existing != IntPtr.Zero)
        {
            throw new InvalidOperationException($"FontId {fontId} is already registered.");
        }

        fixed (byte* ptr = ttfBytes)
        {
            IntPtr baseHandle = HbGpuNative.FontCreate(ptr, (uint)ttfBytes.Length, faceIndex, out RtdHbFontMetrics metrics);
            if (baseHandle == IntPtr.Zero)
            {
                throw new InvalidOperationException($"rtd_hb_font_create failed for FontId {fontId}.");
            }

            _baseFaces[fontId] = baseHandle;
            _metrics[fontId] = metrics;
        }

        return fontId;
    }

    public RtdHbFontMetrics GetMetrics(byte fontId) => _metrics[fontId];

    public bool TryGetMetrics(byte fontId, out RtdHbFontMetrics metrics) =>
        _metrics.TryGetValue(fontId, out metrics);

    public IntPtr GetOrCreateStyle(HbGpuStyleKey key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_styles.TryGetValue(key, out IntPtr handle))
        {
            return handle;
        }

        if (!_baseFaces.TryGetValue(key.FontId, out IntPtr baseHandle))
        {
            throw new KeyNotFoundException($"FontId {key.FontId} is not registered in HbGpuFontCache.");
        }

        float wght = key.QWght;
        float wdth = key.QWdth * 0.1f;
        float slnt = key.QSlnt * 0.1f;
        IntPtr variant = HbGpuNative.FontCreateVariant(baseHandle, wght, wdth, slnt);
        if (variant == IntPtr.Zero)
        {
            throw new InvalidOperationException($"rtd_hb_font_create_variant failed for {key}.");
        }

        _styles[key] = variant;
        return variant;
    }

    public IntPtr GetOrCreateStyle(byte fontId, float wght, float wdth, float slnt) =>
        GetOrCreateStyle(HbGpuStyleKey.FromAxes(fontId, wght, wdth, slnt));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (IntPtr handle in _styles.Values)
        {
            if (handle != IntPtr.Zero)
            {
                HbGpuNative.FontDestroy(handle);
            }
        }
        _styles.Clear();

        foreach (IntPtr baseHandle in _baseFaces.Values)
        {
            if (baseHandle != IntPtr.Zero)
            {
                HbGpuNative.FontDestroy(baseHandle);
            }
        }
        _baseFaces.Clear();
        _metrics.Clear();
    }
}
