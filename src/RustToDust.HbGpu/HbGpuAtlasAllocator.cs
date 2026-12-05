using System;
using System.Runtime.InteropServices;

namespace RustToDust.HbGpu;

/// <summary>
/// Manages texel offsets inside the single 262,144-texel (2.0 MiB) RGBA16I GPU atlas:
/// - Persistent zone: [0 .. 229,376) with a 75% (172,032) watermark reset trigger.
/// - Dynamic scratch ring: [229,376 .. 262,144).
/// Queues uploads into pre-allocated staging storage for zero-GC render-thread commits.
/// </summary>
public sealed class HbGpuAtlasAllocator
{
    public const uint TotalTexels = 262_144;
    public const uint PersistentCapacity = 229_376;
    public const uint PersistentResetWatermark = 172_032; // 75% of PersistentCapacity
    public const uint DynamicBase = PersistentCapacity;
    public const uint DynamicCapacity = TotalTexels - PersistentCapacity; // 32,768
    public const int BytesPerTexel = 8;
    public const int TotalBytes = (int)(TotalTexels * BytesPerTexel);

    public struct UploadChunk
    {
        public uint AtlasTexelOffset;
        public uint ShortOffset;
        public uint TexelCount;
    }

    private readonly short[] _pendingShorts = new short[TotalTexels * 4];
    private readonly UploadChunk[] _pendingChunks = new UploadChunk[2048];
    private uint _pendingShortCursor;
    private int _pendingChunkCount;

    public uint PersistentCursor { get; private set; }
    public uint DynamicCursor { get; private set; }
    public uint Epoch { get; private set; } = 1;

    public bool NeedsPersistentReset => PersistentCursor > PersistentResetWatermark;

    public int PendingChunkCount => _pendingChunkCount;

    public ReadOnlySpan<short> PendingShortPool => _pendingShorts;

    public ReadOnlySpan<UploadChunk> PendingChunks => _pendingChunks.AsSpan(0, _pendingChunkCount);

    public void ResetPersistent()
    {
        PersistentCursor = 0;
        Epoch++;
    }

    public uint AllocatePersistent(ReadOnlySpan<short> rgba16iShorts)
    {
        if (rgba16iShorts.IsEmpty || (rgba16iShorts.Length & 3) != 0)
        {
            throw new ArgumentException("Texel data must be a non-empty multiple of 4 shorts.", nameof(rgba16iShorts));
        }

        uint texels = (uint)(rgba16iShorts.Length >> 2);
        if (PersistentCursor + texels > PersistentCapacity)
        {
            throw new InvalidOperationException(
                $"Persistent atlas overflow: cursor={PersistentCursor}, needed={texels}, cap={PersistentCapacity}.");
        }

        uint atlasOffset = PersistentCursor;
        PersistentCursor += texels;
        QueueUpload(atlasOffset, rgba16iShorts, texels);
        return atlasOffset;
    }

    public uint AllocateDynamic(ReadOnlySpan<short> rgba16iShorts)
    {
        if (rgba16iShorts.IsEmpty || (rgba16iShorts.Length & 3) != 0)
        {
            throw new ArgumentException("Texel data must be a non-empty multiple of 4 shorts.", nameof(rgba16iShorts));
        }

        uint texels = (uint)(rgba16iShorts.Length >> 2);
        if (texels > DynamicCapacity)
        {
            throw new InvalidOperationException(
                $"Dynamic blob ({texels} texels) exceeds DynamicCapacity ({DynamicCapacity}).");
        }

        if (DynamicCursor + texels > DynamicCapacity)
        {
            DynamicCursor = 0;
        }

        uint atlasOffset = DynamicBase + DynamicCursor;
        DynamicCursor += texels;
        QueueUpload(atlasOffset, rgba16iShorts, texels);
        return atlasOffset;
    }

    private void QueueUpload(uint atlasOffset, ReadOnlySpan<short> rgba16iShorts, uint texels)
    {
        if (_pendingChunkCount >= _pendingChunks.Length ||
            _pendingShortCursor + (uint)rgba16iShorts.Length > (uint)_pendingShorts.Length)
        {
            // Should never happen in normal HUD usage; reset pending ring head safely if overwhelmed without draining.
            throw new InvalidOperationException("Atlas pending upload staging buffer full before render-thread drain.");
        }

        rgba16iShorts.CopyTo(_pendingShorts.AsSpan((int)_pendingShortCursor));
        _pendingChunks[_pendingChunkCount++] = new UploadChunk
        {
            AtlasTexelOffset = atlasOffset,
            ShortOffset = _pendingShortCursor,
            TexelCount = texels
        };
        _pendingShortCursor += (uint)rgba16iShorts.Length;
    }

    /// <summary>
    /// Copies all pending upload chunks into a caller-owned staging byte[] at index 0
    /// and invokes uploadCallback(atlasByteOffset, byteCount). Zero allocations when callback is cached.
    /// </summary>
    public int DrainChunks(byte[] stagingBuffer, Action<uint, uint> uploadCallback)
    {
        int count = _pendingChunkCount;
        if (count == 0)
        {
            return 0;
        }

        for (int i = 0; i < count; i++)
        {
            UploadChunk c = _pendingChunks[i];
            uint byteCount = c.TexelCount * BytesPerTexel;
            if (byteCount > (uint)stagingBuffer.Length)
            {
                throw new InvalidOperationException($"Upload chunk ({byteCount} B) exceeds staging buffer ({stagingBuffer.Length} B).");
            }
            Buffer.BlockCopy(_pendingShorts, (int)(c.ShortOffset * sizeof(short)), stagingBuffer, 0, (int)byteCount);
            uploadCallback(c.AtlasTexelOffset * BytesPerTexel, byteCount);
        }

        _pendingChunkCount = 0;
        _pendingShortCursor = 0;
        return count;
    }

    /// <summary>
    /// Copies all pending upload chunks into a full 2 MiB mirror buffer at their atlas byte offsets.
    /// Returns how many chunks were drained. Zero allocations.
    /// </summary>
    public int DrainToMirror(byte[] atlasMirrorBytes)
    {
        int count = _pendingChunkCount;
        if (count == 0)
        {
            return 0;
        }

        for (int i = 0; i < count; i++)
        {
            UploadChunk c = _pendingChunks[i];
            int dstOffset = (int)(c.AtlasTexelOffset * BytesPerTexel);
            int byteCount = (int)(c.TexelCount * BytesPerTexel);
            Buffer.BlockCopy(_pendingShorts, (int)(c.ShortOffset * sizeof(short)), atlasMirrorBytes, dstOffset, byteCount);
        }

        _pendingChunkCount = 0;
        _pendingShortCursor = 0;
        return count;
    }

    public void ClearPending()
    {
        _pendingChunkCount = 0;
        _pendingShortCursor = 0;
    }
}
