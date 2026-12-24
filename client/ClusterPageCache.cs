using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Fixed-budget GPU LRU page cache (default 64 MiB: 8192 x 1024 RGBA16UI = 1024 x 64 KiB pages)
/// with pinned root residency, 4-frame eviction grace window, single-row <c>TextureCopy</c> uploads,
/// 2-frame <c>BufferGetDataAsync</c> feedback ring, and background <c>.clod</c> page decompression.
/// </summary>
public sealed class ClusterPageCache
{
    public const int PageAtlasWidthTexels = 8192;
    public const int PageByteSize = PageAtlasWidthTexels * 8; // 65,536 bytes (64 KiB)
    public const int DefaultMaxAtlasSlots = 1024;             // 1024 * 64 KiB = 64 MiB
    public const uint NonResidentSlot = 0xFFFFFFFFu;
    public const int EvictionGraceFrames = 4;
    public const int DefaultMaxUploadsPerFrame = 8;           // 512 KiB/frame cap
    public const int FeedbackRingSize = 2;

    private struct SlotEntry
    {
        public ushort PageId;
        public bool Occupied;
        public bool Pinned;
        public ulong LastUsedFrame;
    }

    private readonly struct CompletedPage
    {
        public readonly uint Generation;
        public readonly ushort PageId;
        public readonly byte[] Bytes;

        public CompletedPage(uint generation, ushort pageId, byte[] bytes)
        {
            Generation = generation;
            PageId = pageId;
            Bytes = bytes;
        }
    }

    private readonly object _stateLock = new();
    private readonly byte[] _stagingUploadBuf = new byte[PageByteSize];
    private readonly List<ushort> _tmpMissingPages = new(64);
    private readonly List<int> _tmpCutClusters = new(1024);
    private readonly List<CompletedPage> _deferredUploads = new(16);

    private readonly Rid[] _feedbackSsboRd = new Rid[FeedbackRingSize];
    private readonly bool[] _feedbackInFlight = new bool[FeedbackRingSize];

    private Rid _pageAtlasTexRd;
    private Rid _stagingRowTexRd;
    private Rid _pageResidentSsboRd;
    private Rid _groupResidentSsboRd;
    private int _allocatedAtlasSlots;

    private ClusterLodAsset? _asset;
    private SlotEntry[] _slots = Array.Empty<SlotEntry>();
    private uint[] _pageToSlot = Array.Empty<uint>();
    private bool[] _pageResident = Array.Empty<bool>();
    private bool[] _pageQueued = Array.Empty<bool>();
    private uint[] _groupResidentBitset = Array.Empty<uint>();
    private byte[] _pageResidentBytes = Array.Empty<byte>();
    private byte[] _groupResidentBytes = Array.Empty<byte>();

    private int _maxAtlasSlots = DefaultMaxAtlasSlots;
    private int _maxUploadsPerFrame = DefaultMaxUploadsPerFrame;
    private int _pinnedPageCount;
    private int _residentPageCount;
    private int _pendingIoCount;
    private int _evictionCount;
    private int _pageBitsetWordCount = 1;
    private int _groupBitsetWordCount = 1;
    private uint _feedbackByteSize = 8u;
    private ulong _frameIndex;
    private uint _mountGeneration;
    private bool _disposed;

    private CancellationTokenSource? _workerCts;
    private Channel<ushort>? _ioChannel;
    private Task? _workerTask;
    private ConcurrentQueue<CompletedPage> _completedPages = new();

    public Rid PageAtlasTexRd => _pageAtlasTexRd;
    public Rid PageResidentSsboRd => _pageResidentSsboRd;
    public Rid GroupResidentSsboRd => _groupResidentSsboRd;

    public int MaxAtlasSlots
    {
        get { lock (_stateLock) return _maxAtlasSlots; }
    }

    public int MaxUploadsPerFrame
    {
        get { lock (_stateLock) return _maxUploadsPerFrame; }
        set { lock (_stateLock) _maxUploadsPerFrame = Math.Max(1, value); }
    }

    public int PinnedPageCount
    {
        get { lock (_stateLock) return _pinnedPageCount; }
    }

    public int ResidentPageCount
    {
        get { lock (_stateLock) return _residentPageCount; }
    }

    public int PendingIoCount
    {
        get { lock (_stateLock) return _pendingIoCount; }
    }

    public int EvictionCount
    {
        get { lock (_stateLock) return _evictionCount; }
    }

    public int PageBitsetWordCount
    {
        get { lock (_stateLock) return _pageBitsetWordCount; }
    }

    public int GroupBitsetWordCount
    {
        get { lock (_stateLock) return _groupBitsetWordCount; }
    }

    public bool IsMounted
    {
        get
        {
            lock (_stateLock)
            {
                return !_disposed
                    && _asset is not null
                    && _pageAtlasTexRd.IsValid
                    && _pageResidentSsboRd.IsValid
                    && _groupResidentSsboRd.IsValid;
            }
        }
    }

    public void ConfigureCacheBudgetForTest(int maxAtlasSlots)
    {
        lock (_stateLock)
        {
            _maxAtlasSlots = Math.Max(1, maxAtlasSlots);
        }
    }

    /// <summary>
    /// Mounts <paramref name="asset"/> on the render thread: ensures the fixed-budget atlas + 64 KiB staging row,
    /// uploads only pinned root pages into slots <c>[0 .. pinnedCount - 1]</c>, initializes residency SSBOs and
    /// the 2-frame feedback ring, and starts the background decompression worker.
    /// </summary>
    public bool MountAsset(RenderingDevice rd, ClusterLodAsset asset)
    {
        ArgumentNullException.ThrowIfNull(rd);
        ArgumentNullException.ThrowIfNull(asset);

        StopWorker();

        int targetSlots;
        uint generation;
        lock (_stateLock)
        {
            _disposed = false;
            _mountGeneration++;
            generation = _mountGeneration;
            _asset = asset;
            _pinnedPageCount = asset.PinnedPageCount;
            targetSlots = Math.Max(_maxAtlasSlots, Math.Max(1, _pinnedPageCount));
            _maxAtlasSlots = targetSlots;
            _residentPageCount = 0;
            _pendingIoCount = 0;
            _evictionCount = 0;
            _frameIndex = 0;
            _deferredUploads.Clear();
            _completedPages = new ConcurrentQueue<CompletedPage>();
            _feedbackInFlight[0] = false;
            _feedbackInFlight[1] = false;
        }

        // Free previous per-asset SSBOs
        FreePerAssetBuffers(rd);

        // Ensure 8192 x 1 (64 KiB) staging row texture
        if (!_stagingRowTexRd.IsValid)
        {
            var stageFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16G16B16A16Uint,
                Width = PageAtlasWidthTexels,
                Height = 1,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.CanUpdateBit | RenderingDevice.TextureUsageBits.CanCopyFromBit
            };
            _stagingRowTexRd = rd.TextureCreate(stageFmt, new RDTextureView());
            if (!_stagingRowTexRd.IsValid)
            {
                GD.PrintErr("ClusterPageCache: failed to create 8192x1 staging row texture.");
                return false;
            }
        }

        // Ensure fixed-cap 8192 x targetSlots atlas texture
        if (!_pageAtlasTexRd.IsValid || _allocatedAtlasSlots != targetSlots)
        {
            if (_pageAtlasTexRd.IsValid)
            {
                rd.FreeRid(_pageAtlasTexRd);
                _pageAtlasTexRd = new Rid();
                _allocatedAtlasSlots = 0;
            }

            var atlasFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16G16B16A16Uint,
                Width = PageAtlasWidthTexels,
                Height = (uint)targetSlots,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanCopyToBit
            };
            _pageAtlasTexRd = rd.TextureCreate(atlasFmt, new RDTextureView());
            if (!_pageAtlasTexRd.IsValid)
            {
                GD.PrintErr($"ClusterPageCache: failed to create 8192x{targetSlots} RGBA16UI page atlas.");
                return false;
            }
            _allocatedAtlasSlots = targetSlots;
        }

        int pageCount = Math.Max(1, asset.PageCount);
        int pageWords = asset.PageBitsetWordCount;
        int groupWords = asset.GroupBitsetWordCount;
        uint feedbackBytes = (uint)((pageWords + groupWords) * 4);

        lock (_stateLock)
        {
            _slots = new SlotEntry[targetSlots];
            _pageToSlot = new uint[pageCount];
            Array.Fill(_pageToSlot, NonResidentSlot);
            _pageResident = new bool[pageCount];
            _pageQueued = new bool[pageCount];
            _groupResidentBitset = new uint[groupWords];
            _pageResidentBytes = new byte[pageCount * 4];
            _groupResidentBytes = new byte[groupWords * 4];
            _pageBitsetWordCount = pageWords;
            _groupBitsetWordCount = groupWords;
            _feedbackByteSize = feedbackBytes;

            // Upload pinned root pages permanently into slots [0 .. pinnedCount - 1]
            for (int p = 0; p < _pinnedPageCount; p++)
            {
                ReadOnlySpan<byte> pinnedBytes = asset.GetPinnedPageBytes((ushort)p);
                UploadPageRow(rd, p, pinnedBytes);
                _slots[p] = new SlotEntry
                {
                    PageId = (ushort)p,
                    Occupied = true,
                    Pinned = true,
                    LastUsedFrame = 0
                };
                _pageToSlot[p] = (uint)p;
                _pageResident[p] = true;
                _residentPageCount++;
            }

            asset.ComputePrefixResidentGroups(_pageResident, _groupResidentBitset);
            MemoryMarshal.AsBytes(_pageToSlot.AsSpan()).CopyTo(_pageResidentBytes);
            MemoryMarshal.AsBytes(_groupResidentBitset.AsSpan()).CopyTo(_groupResidentBytes);
        }

        _pageResidentSsboRd = rd.StorageBufferCreate((uint)_pageResidentBytes.Length, _pageResidentBytes);
        _groupResidentSsboRd = rd.StorageBufferCreate((uint)_groupResidentBytes.Length, _groupResidentBytes);
        byte[] zeroFeedback = new byte[feedbackBytes];
        for (int i = 0; i < FeedbackRingSize; i++)
        {
            _feedbackSsboRd[i] = rd.StorageBufferCreate(feedbackBytes, zeroFeedback);
        }

        if (!_pageResidentSsboRd.IsValid || !_groupResidentSsboRd.IsValid
            || !_feedbackSsboRd[0].IsValid || !_feedbackSsboRd[1].IsValid)
        {
            GD.PrintErr("ClusterPageCache: failed to allocate residency or feedback SSBOs.");
            return false;
        }

        StartWorker(asset, generation);
        return true;
    }

    /// <summary>
    /// Advances the cache frame on the render thread: drains completed background-decompressed pages
    /// into free or grace-aged LRU slots (capped at <see cref="MaxUploadsPerFrame"/>), updates residency
    /// SSBOs when changed, and selects a free feedback ring slot for Phase 1.
    /// </summary>
    public void BeginFrame(
        RenderingDevice rd,
        out Rid feedbackSsboRd,
        out int ringIdx,
        out bool feedbackEnabled)
    {
        bool residencyDirty = false;
        feedbackSsboRd = new Rid();
        ringIdx = 0;
        feedbackEnabled = false;

        lock (_stateLock)
        {
            if (_disposed || _asset is null || !_pageAtlasTexRd.IsValid)
            {
                return;
            }

            _frameIndex++;
            int uploadsThisFrame = 0;

            // 1. Retry deferred pages from previous frame(s) first
            if (_deferredUploads.Count > 0)
            {
                int writeIdx = 0;
                for (int i = 0; i < _deferredUploads.Count; i++)
                {
                    CompletedPage item = _deferredUploads[i];
                    if (item.Generation != _mountGeneration)
                    {
                        continue;
                    }
                    if (_pageResident[item.PageId])
                    {
                        _pageQueued[item.PageId] = false;
                        continue;
                    }
                    if (uploadsThisFrame < _maxUploadsPerFrame && TryAllocateSlotLocked(allowForceEvict: false, out int slot))
                    {
                        InstallPageInSlotLocked(rd, slot, item.PageId, item.Bytes);
                        uploadsThisFrame++;
                        residencyDirty = true;
                    }
                    else
                    {
                        _deferredUploads[writeIdx++] = item;
                    }
                }
                if (writeIdx < _deferredUploads.Count)
                {
                    _deferredUploads.RemoveRange(writeIdx, _deferredUploads.Count - writeIdx);
                }
            }

            // 2. Drain newly completed pages from background worker
            while (uploadsThisFrame < _maxUploadsPerFrame && _completedPages.TryDequeue(out CompletedPage item))
            {
                if (item.Generation != _mountGeneration)
                {
                    continue;
                }
                if (_pageResident[item.PageId])
                {
                    _pageQueued[item.PageId] = false;
                    continue;
                }

                if (TryAllocateSlotLocked(allowForceEvict: false, out int slot))
                {
                    InstallPageInSlotLocked(rd, slot, item.PageId, item.Bytes);
                    uploadsThisFrame++;
                    residencyDirty = true;
                }
                else
                {
                    _deferredUploads.Add(item);
                    break;
                }
            }

            if (residencyDirty)
            {
                UploadResidencyBuffersLocked(rd);
            }

            // 3. Pick a feedback ring slot not currently in flight
            int preferred = (int)(_frameIndex & 1UL);
            int alternate = 1 - preferred;
            if (!_feedbackInFlight[preferred])
            {
                ringIdx = preferred;
                feedbackSsboRd = _feedbackSsboRd[preferred];
                feedbackEnabled = true;
            }
            else if (!_feedbackInFlight[alternate])
            {
                ringIdx = alternate;
                feedbackSsboRd = _feedbackSsboRd[alternate];
                feedbackEnabled = true;
            }
            else
            {
                ringIdx = preferred;
                feedbackSsboRd = _feedbackSsboRd[preferred];
                feedbackEnabled = false;
            }
        }

        if (feedbackEnabled && feedbackSsboRd.IsValid)
        {
            rd.BufferClear(feedbackSsboRd, 0u, _feedbackByteSize);
        }
    }

    /// <summary>
    /// Submits a non-stalling <c>BufferGetDataAsync</c> readback for the feedback ring buffer written
    /// by Phase 1 compute. Must be called on the render thread after <c>ComputeListEnd()</c>.
    /// </summary>
    public void SubmitFeedbackReadback(RenderingDevice rd, int ringIdx)
    {
        Rid ssbo;
        uint generation;
        lock (_stateLock)
        {
            if (_disposed || _asset is null || ringIdx < 0 || ringIdx >= FeedbackRingSize)
            {
                return;
            }
            if (_feedbackInFlight[ringIdx] || !_feedbackSsboRd[ringIdx].IsValid)
            {
                return;
            }
            _feedbackInFlight[ringIdx] = true;
            ssbo = _feedbackSsboRd[ringIdx];
            generation = _mountGeneration;
        }

        Error err = rd.BufferGetDataAsync(ssbo, Callable.From<byte[]>(data => OnFeedbackReadback(ringIdx, generation, data)));
        if (err != Error.Ok)
        {
            lock (_stateLock)
            {
                if (generation == _mountGeneration)
                {
                    _feedbackInFlight[ringIdx] = false;
                }
            }
        }
    }

    /// <summary>
    /// Synchronously resolves and uploads all pages needed by the current camera cut on the render thread
    /// (used by <c>RendererDaemonHost</c> and deterministic <c>Smoke.cs</c> captures).
    /// </summary>
    public void FlushPagesForCameraSync(
        RenderingDevice rd,
        System.Numerics.Vector3 camPos,
        float pxPerMeterAtUnitDist,
        float nearPlaneM,
        float maxScreenErrorPx)
    {
        lock (_stateLock)
        {
            if (_disposed || _asset is null || !_pageAtlasTexRd.IsValid)
            {
                return;
            }

            _frameIndex++;
            bool anyUploaded = false;
            const int maxIterations = 16;

            for (int iter = 0; iter < maxIterations; iter++)
            {
                _asset.SelectResidentCut(
                    camPos,
                    pxPerMeterAtUnitDist,
                    maxScreenErrorPx,
                    pid => pid < _pageResident.Length && _pageResident[pid],
                    _tmpCutClusters,
                    _tmpMissingPages,
                    nearPlaneM);

                // Touch LRU for currently selected cut pages
                for (int i = 0; i < _tmpCutClusters.Count; i++)
                {
                    ushort pid = _asset.GetCluster(_tmpCutClusters[i]).PageId;
                    uint slot = _pageToSlot[pid];
                    if (slot != NonResidentSlot)
                    {
                        _slots[slot].LastUsedFrame = _frameIndex;
                    }
                }

                if (_tmpMissingPages.Count == 0)
                {
                    break;
                }

                bool uploadedInPass = false;
                for (int i = 0; i < _tmpMissingPages.Count; i++)
                {
                    ushort pid = _tmpMissingPages[i];
                    if (_pageResident[pid])
                    {
                        continue;
                    }

                    if (!TryAllocateSlotLocked(allowForceEvict: true, out int slot))
                    {
                        break;
                    }

                    byte[] pageBytes = _asset.ReadPage(pid);
                    InstallPageInSlotLocked(rd, slot, pid, pageBytes);
                    uploadedInPass = true;
                    anyUploaded = true;
                }

                if (!uploadedInPass)
                {
                    break;
                }
            }

            if (anyUploaded)
            {
                UploadResidencyBuffersLocked(rd);
            }
        }
    }

    public void DisposeRdResources(RenderingDevice? rd)
    {
        StopWorker();

        lock (_stateLock)
        {
            _disposed = true;
            _mountGeneration++;
            _asset = null;
            _residentPageCount = 0;
            _pinnedPageCount = 0;
            _pendingIoCount = 0;
            _deferredUploads.Clear();
            _feedbackInFlight[0] = false;
            _feedbackInFlight[1] = false;
        }

        if (rd is null)
        {
            return;
        }

        FreePerAssetBuffers(rd);

        if (_pageAtlasTexRd.IsValid)
        {
            rd.FreeRid(_pageAtlasTexRd);
            _pageAtlasTexRd = new Rid();
            _allocatedAtlasSlots = 0;
        }
        if (_stagingRowTexRd.IsValid)
        {
            rd.FreeRid(_stagingRowTexRd);
            _stagingRowTexRd = new Rid();
        }
    }

    private void OnFeedbackReadback(int ringIdx, uint generation, byte[] data)
    {
        lock (_stateLock)
        {
            if (generation == _mountGeneration && ringIdx >= 0 && ringIdx < FeedbackRingSize)
            {
                _feedbackInFlight[ringIdx] = false;
            }
            if (_disposed || generation != _mountGeneration || _asset is null)
            {
                return;
            }
            if (data is null || data.Length < _feedbackByteSize)
            {
                return;
            }

            ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(data.AsSpan(0, (int)_feedbackByteSize));
            ReadOnlySpan<uint> pageUsedMask = words.Slice(0, _pageBitsetWordCount);
            ReadOnlySpan<uint> groupReqMask = words.Slice(_pageBitsetWordCount, _groupBitsetWordCount);

            // 1. Touch LRU timestamps for every page drawn/queued in Phase 1
            int pageCount = _pageToSlot.Length;
            for (int w = 0; w < pageUsedMask.Length; w++)
            {
                uint bits = pageUsedMask[w];
                while (bits != 0u)
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1u;
                    int pid = (w << 5) | bit;
                    if (pid >= pageCount)
                    {
                        break;
                    }
                    uint slot = _pageToSlot[pid];
                    if (slot != NonResidentSlot)
                    {
                        _slots[slot].LastUsedFrame = _frameIndex;
                    }
                }
            }

            // 2. Enqueue missing pages for requested DAG refinement groups
            _asset.CollectMissingPagesForRequestedGroups(groupReqMask, _pageResident, _tmpMissingPages);
            ChannelWriter<ushort>? writer = _ioChannel?.Writer;
            if (writer is not null)
            {
                for (int i = 0; i < _tmpMissingPages.Count; i++)
                {
                    ushort pid = _tmpMissingPages[i];
                    if (pid < _pageResident.Length && !_pageResident[pid] && !_pageQueued[pid])
                    {
                        _pageQueued[pid] = true;
                        if (writer.TryWrite(pid))
                        {
                            _pendingIoCount++;
                        }
                        else
                        {
                            _pageQueued[pid] = false;
                        }
                    }
                }
            }
        }
    }

    private void StartWorker(ClusterLodAsset asset, uint generation)
    {
        var cts = new CancellationTokenSource();
        var channel = Channel.CreateBounded<ushort>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        _workerCts = cts;
        _ioChannel = channel;
        CancellationToken ct = cts.Token;

        _workerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (ushort pageId in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    byte[]? pageBytes = null;
                    try
                    {
                        pageBytes = asset.ReadPage(pageId);
                    }
                    catch (Exception ex)
                    {
                        GD.PrintErr($"ClusterPageCache: async ReadPage({pageId}) failed: {ex.Message}");
                    }

                    lock (_stateLock)
                    {
                        if (_pendingIoCount > 0)
                        {
                            _pendingIoCount--;
                        }
                        if (pageBytes is null && generation == _mountGeneration && pageId < _pageQueued.Length)
                        {
                            _pageQueued[pageId] = false;
                        }
                    }

                    if (pageBytes is not null && !ct.IsCancellationRequested)
                    {
                        _completedPages.Enqueue(new CompletedPage(generation, pageId, pageBytes));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on teardown / remount
            }
        }, ct);
    }

    private void StopWorker()
    {
        CancellationTokenSource? cts = _workerCts;
        Channel<ushort>? ch = _ioChannel;
        _workerCts = null;
        _ioChannel = null;
        _workerTask = null;

        try { ch?.Writer.TryComplete(); } catch { }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private bool TryAllocateSlotLocked(bool allowForceEvict, out int outSlot)
    {
        // 1. Prefer any unoccupied dynamic slot
        for (int s = _pinnedPageCount; s < _slots.Length; s++)
        {
            if (!_slots[s].Occupied)
            {
                outSlot = s;
                return true;
            }
        }

        // 2. Otherwise pick the least-recently-used dynamic slot respecting the 4-frame grace window
        int bestSlot = -1;
        ulong bestFrame = ulong.MaxValue;
        for (int s = _pinnedPageCount; s < _slots.Length; s++)
        {
            if (_slots[s].Pinned)
            {
                continue;
            }
            ulong age = _frameIndex >= _slots[s].LastUsedFrame ? (_frameIndex - _slots[s].LastUsedFrame) : 0UL;
            if (allowForceEvict)
            {
                if (_slots[s].LastUsedFrame >= _frameIndex)
                {
                    continue;
                }
            }
            else if (age < EvictionGraceFrames)
            {
                continue;
            }
            if (_slots[s].LastUsedFrame < bestFrame)
            {
                bestFrame = _slots[s].LastUsedFrame;
                bestSlot = s;
            }
        }

        if (bestSlot >= 0)
        {
            outSlot = bestSlot;
            return true;
        }

        outSlot = -1;
        return false;
    }

    private void InstallPageInSlotLocked(RenderingDevice rd, int slot, ushort pageId, ReadOnlySpan<byte> pageBytes)
    {
        if (_slots[slot].Occupied)
        {
            ushort evictedPage = _slots[slot].PageId;
            if (evictedPage < _pageToSlot.Length && _pageToSlot[evictedPage] == (uint)slot)
            {
                _pageToSlot[evictedPage] = NonResidentSlot;
                _pageResident[evictedPage] = false;
                _residentPageCount--;
                _evictionCount++;
            }
        }

        UploadPageRow(rd, slot, pageBytes);

        _slots[slot] = new SlotEntry
        {
            PageId = pageId,
            Occupied = true,
            Pinned = false,
            LastUsedFrame = _frameIndex
        };
        _pageToSlot[pageId] = (uint)slot;
        _pageResident[pageId] = true;
        _pageQueued[pageId] = false;
        _residentPageCount++;
    }

    private void UploadPageRow(RenderingDevice rd, int slot, ReadOnlySpan<byte> pageBytes)
    {
        int copyLen = Math.Min(pageBytes.Length, PageByteSize);
        pageBytes.Slice(0, copyLen).CopyTo(_stagingUploadBuf);
        if (copyLen < PageByteSize)
        {
            Array.Clear(_stagingUploadBuf, copyLen, PageByteSize - copyLen);
        }

        rd.TextureUpdate(_stagingRowTexRd, 0u, _stagingUploadBuf);
        rd.TextureCopy(
            _stagingRowTexRd,
            _pageAtlasTexRd,
            Godot.Vector3.Zero,
            new Godot.Vector3(0f, slot, 0f),
            new Godot.Vector3(PageAtlasWidthTexels, 1f, 1f),
            0u,
            0u,
            0u,
            0u);
    }

    private void UploadResidencyBuffersLocked(RenderingDevice rd)
    {
        if (_asset is null)
        {
            return;
        }
        _asset.ComputePrefixResidentGroups(_pageResident, _groupResidentBitset);
        MemoryMarshal.AsBytes(_pageToSlot.AsSpan()).CopyTo(_pageResidentBytes);
        MemoryMarshal.AsBytes(_groupResidentBitset.AsSpan()).CopyTo(_groupResidentBytes);
        rd.BufferUpdate(_pageResidentSsboRd, 0u, (uint)_pageResidentBytes.Length, _pageResidentBytes);
        rd.BufferUpdate(_groupResidentSsboRd, 0u, (uint)_groupResidentBytes.Length, _groupResidentBytes);
    }

    private void FreePerAssetBuffers(RenderingDevice rd)
    {
        if (_pageResidentSsboRd.IsValid)
        {
            rd.FreeRid(_pageResidentSsboRd);
            _pageResidentSsboRd = new Rid();
        }
        if (_groupResidentSsboRd.IsValid)
        {
            rd.FreeRid(_groupResidentSsboRd);
            _groupResidentSsboRd = new Rid();
        }
        for (int i = 0; i < FeedbackRingSize; i++)
        {
            if (_feedbackSsboRd[i].IsValid)
            {
                rd.FreeRid(_feedbackSsboRd[i]);
                _feedbackSsboRd[i] = new Rid();
            }
        }
    }
}
