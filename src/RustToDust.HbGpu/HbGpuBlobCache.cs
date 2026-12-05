using System;
using System.Collections.Generic;

namespace RustToDust.HbGpu;

/// <summary>
/// Encodes and caches RGBA16I Slug blobs for font glyphs and static/dynamic vector shapes
/// using a pre-allocated 65,536-short (128 KiB) scratch buffer.
/// </summary>
public sealed unsafe class HbGpuBlobCache
{
    public const int ScratchShortsCapacity = 65_536;
    public const uint ScratchTexelsCapacity = ScratchShortsCapacity / 4; // 16,384 texels

    private readonly HbGpuAtlasAllocator _atlas;
    private readonly Dictionary<GlyphBlobKey, CachedBlob> _glyphBlobs = new(512);
    private readonly Dictionary<VectorBlobKey, CachedBlob> _vectorBlobs = new(64);
    private readonly short[] _scratchShorts = new short[ScratchShortsCapacity];
    private bool _persistentOverflowPending;

    public HbGpuBlobCache(HbGpuAtlasAllocator atlas)
    {
        _atlas = atlas ?? throw new ArgumentNullException(nameof(atlas));
    }

    public HbGpuAtlasAllocator Atlas => _atlas;

    public int CachedGlyphCount => _glyphBlobs.Count;

    public int CachedVectorCount => _vectorBlobs.Count;

    public bool IsPersistentOverflowPending => _persistentOverflowPending;

    public bool EnsureBudgetOrReset()
    {
        if (!_atlas.NeedsPersistentReset && !_persistentOverflowPending)
        {
            return false;
        }

        _atlas.ResetPersistent();
        _glyphBlobs.Clear();
        _vectorBlobs.Clear();
        _persistentOverflowPending = false;
        return true;
    }

    public CachedBlob GetOrEncodeGlyph(
        HbGpuFontCache fonts,
        byte fontId,
        uint glyphId,
        ushort qWght,
        ushort qWdth,
        short qSlnt)
    {
        var key = new GlyphBlobKey(fontId, glyphId, qWght, qWdth, qSlnt);
        if (_glyphBlobs.TryGetValue(key, out CachedBlob cached))
        {
            return cached;
        }

        IntPtr fontHandle = fonts.GetOrCreateStyle(new HbGpuStyleKey(fontId, qWght, qWdth, qSlnt));
        int texelCount;
        RtdHbExtents ext;
        fixed (short* dst = _scratchShorts)
        {
            texelCount = HbGpuNative.EncodeGlyph(fontHandle, glyphId, dst, ScratchTexelsCapacity, out ext);
        }

        if (texelCount < 0)
        {
            throw new InvalidOperationException($"rtd_hb_encode_glyph failed for glyph {glyphId} (code {texelCount}).");
        }

        CachedBlob blob;
        if (texelCount == 0)
        {
            blob = new CachedBlob(0, 0, 0, 0, 0, 0, IsEmpty: true);
        }
        else
        {
            if (_atlas.PersistentCursor + (uint)texelCount > HbGpuAtlasAllocator.PersistentCapacity)
            {
                // Never wipe persistent atlas mid-frame while earlier quads reference pre-reset offsets.
                // Flag for reset at next BeginFrame() and skip overflow glyphs cleanly for this frame.
                _persistentOverflowPending = true;
                return new CachedBlob(0, 0, 0, 0, 0, 0, IsEmpty: true);
            }

            uint offset = _atlas.AllocatePersistent(_scratchShorts.AsSpan(0, texelCount * 4));
            blob = new CachedBlob(
                offset,
                checked((short)ext.MinX),
                checked((short)ext.MinY),
                checked((short)ext.MaxX),
                checked((short)ext.MaxY),
                (uint)texelCount,
                IsEmpty: false);
        }

        _glyphBlobs[key] = blob;
        return blob;
    }

    public bool TryGetStaticPath(VectorBlobKey key, out CachedBlob cached) =>
        _vectorBlobs.TryGetValue(key, out cached);

    public CachedBlob GetOrEncodeStaticPath(
        VectorBlobKey key,
        uint designUpem,
        ReadOnlySpan<byte> verbs,
        ReadOnlySpan<float> args)
    {
        if (_vectorBlobs.TryGetValue(key, out CachedBlob cached))
        {
            return cached;
        }

        int texelCount = EncodePathIntoScratch(designUpem, verbs, args, out RtdHbExtents ext);
        CachedBlob blob;
        if (texelCount == 0)
        {
            blob = new CachedBlob(0, 0, 0, 0, 0, 0, IsEmpty: true);
        }
        else
        {
            if (_atlas.PersistentCursor + (uint)texelCount > HbGpuAtlasAllocator.PersistentCapacity)
            {
                // Never wipe persistent atlas mid-frame while earlier quads reference pre-reset offsets.
                _persistentOverflowPending = true;
                return new CachedBlob(0, 0, 0, 0, 0, 0, IsEmpty: true);
            }

            uint offset = _atlas.AllocatePersistent(_scratchShorts.AsSpan(0, texelCount * 4));
            blob = new CachedBlob(
                offset,
                checked((short)ext.MinX),
                checked((short)ext.MinY),
                checked((short)ext.MaxX),
                checked((short)ext.MaxY),
                (uint)texelCount,
                IsEmpty: false);
        }

        _vectorBlobs[key] = blob;
        return blob;
    }

    public CachedBlob EncodeDynamicPath(
        uint designUpem,
        ReadOnlySpan<byte> verbs,
        ReadOnlySpan<float> args)
    {
        int texelCount = EncodePathIntoScratch(designUpem, verbs, args, out RtdHbExtents ext);
        if (texelCount == 0)
        {
            return new CachedBlob(0, 0, 0, 0, 0, 0, IsEmpty: true);
        }

        uint offset = _atlas.AllocateDynamic(_scratchShorts.AsSpan(0, texelCount * 4));
        return new CachedBlob(
            offset,
            checked((short)ext.MinX),
            checked((short)ext.MinY),
            checked((short)ext.MaxX),
            checked((short)ext.MaxY),
            (uint)texelCount,
            IsEmpty: false);
    }

    private int EncodePathIntoScratch(
        uint designUpem,
        ReadOnlySpan<byte> verbs,
        ReadOnlySpan<float> args,
        out RtdHbExtents ext)
    {
        int texelCount;
        fixed (byte* vPtr = verbs)
        fixed (float* aPtr = args)
        fixed (short* dst = _scratchShorts)
        {
            texelCount = HbGpuNative.EncodePath(
                designUpem,
                vPtr,
                (uint)verbs.Length,
                aPtr,
                (uint)args.Length,
                dst,
                ScratchTexelsCapacity,
                out ext);
        }

        if (texelCount < 0)
        {
            throw new InvalidOperationException($"rtd_hb_encode_path failed (code {texelCount}).");
        }

        return texelCount;
    }
}
