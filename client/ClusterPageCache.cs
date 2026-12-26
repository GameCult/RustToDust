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
/// Shared fixed-budget multi-stream GPU LRU page cache (default 256 MiB: 8192 x 4096 RGBA16UI = 4096 x 64 KiB pages)
/// with dynamic pinned root residency across concurrent streams, 4-frame eviction grace window, distance-prioritized
/// missing-page streaming and eviction, single-row <c>TextureCopy</c> uploads, per-stream 2-frame
/// <c>BufferGetDataAsync</c> feedback rings, and background <c>.clod</c> page decompression.
/// </summary>
public sealed class ClusterPageCache
{
    public const int PageAtlasWidthTexels = 8192;
    public const int PageByteSize = PageAtlasWidthTexels * 8; // 65,536 bytes (64 KiB)
    public const int DefaultMaxAtlasSlots = 4096;             // 4096 * 64 KiB = 256 MiB
    public const uint NonResidentSlot = 0xFFFFFFFFu;
    public const int EvictionGraceFrames = 4;
    public const int DefaultMaxUploadsPerFrame = 32;          // 2 MiB/frame cap per stream
    public const int FeedbackRingSize = 2;
    public const int IoChannelCapacity = 512;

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

    private sealed class StreamState
    {
        public readonly int StreamId;
        public ClusterLodAsset? Asset;
        public uint MountGeneration;
        public bool PinAllPages;
        public int PinnedPageCount;
        public int ResidentPageCount;
        public int PageBitsetWordCount = 1;
        public int GroupBitsetWordCount = 1;
        public uint FeedbackByteSize = 8u;
        public uint[] PageToSlot = Array.Empty<uint>();
        public bool[] PageResident = Array.Empty<bool>();
        public bool[] PageQueued = Array.Empty<bool>();
        public uint[] GroupResidentBitset = Array.Empty<uint>();
        public byte[] PageResidentBytes = Array.Empty<byte>();
        public byte[] GroupResidentBytes = Array.Empty<byte>();
        public Rid PageResidentSsboRd;
        public Rid GroupResidentSsboRd;
        public readonly Rid[] FeedbackSsboRd = new Rid[FeedbackRingSize];
        public readonly bool[] FeedbackInFlight = new bool[FeedbackRingSize];
        public readonly List<CompletedPage> DeferredUploads = new(16);
        public bool ResidencyDirty;
        public CancellationTokenSource? WorkerCts;
        public Channel<ushort>? IoChannel;
        public Task? WorkerTask;
        public ConcurrentQueue<CompletedPage> CompletedPages = new();

        public StreamState(int streamId)
        {
            StreamId = streamId;
        }
    }

    private readonly object _stateLock = new();
    private readonly byte[] _stagingUploadBuf = new byte[PageByteSize];
    private readonly List<ushort> _tmpMissingPages = new(64);
    private readonly List<ushort> _tmpRequiredPrefixPages = new(512);
    private readonly List<int> _tmpCutClusters = new(1024);
    private readonly List<(StreamState Stream, List<ushort> Missing)> _tmpSyncMissing = new(4);
    private readonly Dictionary<int, StreamState> _streams = new(4);

    private Rid _pageAtlasTexRd;
    private Rid _stagingRowTexRd;
    private int _allocatedAtlasSlots;

    private ClusterCacheSlotState[] _slots = Array.Empty<ClusterCacheSlotState>();
    private int _maxAtlasSlots = DefaultMaxAtlasSlots;
    private int _maxUploadsPerFrame = DefaultMaxUploadsPerFrame;
    private int _pinnedPageCount;
    private int _residentPageCount;
    private int _pendingIoCount;
    private int _evictionCount;
    private ulong _frameIndex;
    private System.Numerics.Vector3 _lastCamPos;
    private bool _hasCamPos;
    private bool _disposed;

    public Rid PageAtlasTexRd => _pageAtlasTexRd;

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

    public bool IsAnyStreamMounted
    {
        get
        {
            lock (_stateLock)
            {
                if (_disposed || !_pageAtlasTexRd.IsValid)
                {
                    return false;
                }
                foreach (StreamState s in _streams.Values)
                {
                    if (s.Asset is not null && s.PageResidentSsboRd.IsValid && s.GroupResidentSsboRd.IsValid)
                    {
                        return true;
                    }
                }
                return false;
            }
        }
    }

    public bool IsStreamMounted(int streamId)
    {
        lock (_stateLock)
        {
            return !_disposed
                && _pageAtlasTexRd.IsValid
                && _streams.TryGetValue(streamId, out StreamState? s)
                && s.Asset is not null
                && s.PageResidentSsboRd.IsValid
                && s.GroupResidentSsboRd.IsValid;
        }
    }

    public Rid GetPageResidentSsboRd(int streamId)
    {
        lock (_stateLock)
        {
            return _streams.TryGetValue(streamId, out StreamState? s) ? s.PageResidentSsboRd : new Rid();
        }
    }

    public Rid GetGroupResidentSsboRd(int streamId)
    {
        lock (_stateLock)
        {
            return _streams.TryGetValue(streamId, out StreamState? s) ? s.GroupResidentSsboRd : new Rid();
        }
    }

    public int GetPageBitsetWordCount(int streamId)
    {
        lock (_stateLock)
        {
            return _streams.TryGetValue(streamId, out StreamState? s) ? s.PageBitsetWordCount : 1;
        }
    }

    public int GetGroupBitsetWordCount(int streamId)
    {
        lock (_stateLock)
        {
            return _streams.TryGetValue(streamId, out StreamState? s) ? s.GroupBitsetWordCount : 1;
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
    /// Mounts <paramref name="asset"/> into <paramref name="streamId"/> on the render thread:
    /// ensures the shared fixed-budget atlas + 64 KiB staging row, dynamically allocates pinned root slots,
    /// initializes per-stream residency SSBOs and 2-frame feedback ring, and starts the stream's background worker.
    /// </summary>
    public bool MountStream(RenderingDevice rd, int streamId, ClusterLodAsset asset, bool pinAllPages = false)
    {
        ArgumentNullException.ThrowIfNull(rd);
        ArgumentNullException.ThrowIfNull(asset);

        StreamState stream;
        lock (_stateLock)
        {
            _disposed = false;
            if (!_streams.TryGetValue(streamId, out stream!))
            {
                stream = new StreamState(streamId);
                _streams[streamId] = stream;
            }
        }

        // Cleanly release any prior mount on this streamId
        StopStreamWorker(stream);
        FreeStreamBuffers(rd, stream);

        int effectivePinnedCount = pinAllPages ? asset.PageCount : asset.PinnedPageCount;
        int otherPinnedCount;
        int targetSlots;
        uint generation;
        bool needAtlasRealloc;
        lock (_stateLock)
        {
            ReleaseStreamSlotsLocked(stream);

            stream.MountGeneration++;
            generation = stream.MountGeneration;
            stream.Asset = asset;
            stream.PinAllPages = pinAllPages;
            stream.PinnedPageCount = effectivePinnedCount;
            stream.ResidentPageCount = 0;
            stream.DeferredUploads.Clear();
            stream.CompletedPages = new ConcurrentQueue<CompletedPage>();
            stream.FeedbackInFlight[0] = false;
            stream.FeedbackInFlight[1] = false;
            stream.ResidencyDirty = false;

            otherPinnedCount = _pinnedPageCount;
            targetSlots = Math.Max(_maxAtlasSlots, Math.Max(1, otherPinnedCount + effectivePinnedCount));
            _maxAtlasSlots = targetSlots;
            needAtlasRealloc = !_pageAtlasTexRd.IsValid || _allocatedAtlasSlots != targetSlots;
        }

        // Ensure shared 8192 x 1 (64 KiB) staging row texture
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

        // Ensure shared fixed-cap 8192 x targetSlots atlas texture
        if (needAtlasRealloc)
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
            if (needAtlasRealloc)
            {
                _slots = new ClusterCacheSlotState[targetSlots];
                _pinnedPageCount = 0;
                _residentPageCount = 0;

                // Re-upload pinned roots for any already-mounted peer streams after atlas reallocation
                foreach (StreamState peer in _streams.Values)
                {
                    if (ReferenceEquals(peer, stream) || peer.Asset is null)
                    {
                        continue;
                    }
                    Array.Fill(peer.PageToSlot, NonResidentSlot);
                    Array.Clear(peer.PageResident, 0, peer.PageResident.Length);
                    Array.Clear(peer.PageQueued, 0, peer.PageQueued.Length);
                    peer.ResidentPageCount = 0;
                    peer.DeferredUploads.Clear();
                    for (int p = 0; p < peer.PinnedPageCount; p++)
                    {
                        if (!TryAllocatePinnedSlotLocked(out int pSlot))
                        {
                            GD.PrintErr($"ClusterPageCache: out of atlas slots re-pinning stream {peer.StreamId}.");
                            return false;
                        }
                        ReadOnlySpan<byte> peerBytes = p < peer.Asset.PinnedPageCount
                            ? peer.Asset.GetPinnedPageBytes((ushort)p)
                            : peer.Asset.ReadPage((ushort)p);
                        UploadPageRow(rd, pSlot, peerBytes);
                        ref readonly ClodPageBounds peerBounds = ref peer.Asset.GetPageBounds(p);
                        _slots[pSlot] = new ClusterCacheSlotState
                        {
                            StreamId = peer.StreamId,
                            PageId = (ushort)p,
                            Occupied = true,
                            Pinned = true,
                            LastUsedFrame = _frameIndex,
                            PageCenter = peerBounds.SphereCenter,
                            PageRadius = peerBounds.SphereRadius
                        };
                        peer.PageToSlot[p] = (uint)pSlot;
                        peer.PageResident[p] = true;
                        peer.ResidentPageCount++;
                        _pinnedPageCount++;
                        _residentPageCount++;
                    }
                    peer.ResidencyDirty = true;
                }
            }

            stream.PageToSlot = new uint[pageCount];
            Array.Fill(stream.PageToSlot, NonResidentSlot);
            stream.PageResident = new bool[pageCount];
            stream.PageQueued = new bool[pageCount];
            stream.GroupResidentBitset = new uint[groupWords];
            stream.PageResidentBytes = new byte[pageCount * 4];
            stream.GroupResidentBytes = new byte[groupWords * 4];
            stream.PageBitsetWordCount = pageWords;
            stream.GroupBitsetWordCount = groupWords;
            stream.FeedbackByteSize = feedbackBytes;

            // Dynamically allocate pinned root slots from free (or evictable dynamic) slots
            for (int p = 0; p < stream.PinnedPageCount; p++)
            {
                if (!TryAllocatePinnedSlotLocked(out int slot))
                {
                    GD.PrintErr($"ClusterPageCache: out of atlas slots pinning root page {p} for stream {streamId} (budget={_slots.Length}).");
                    return false;
                }

                EvictSlotIfOccupiedLocked(slot);
                ReadOnlySpan<byte> pinnedBytes = p < asset.PinnedPageCount
                    ? asset.GetPinnedPageBytes((ushort)p)
                    : asset.ReadPage((ushort)p);
                UploadPageRow(rd, slot, pinnedBytes);
                ref readonly ClodPageBounds pinBounds = ref asset.GetPageBounds(p);
                _slots[slot] = new ClusterCacheSlotState
                {
                    StreamId = streamId,
                    PageId = (ushort)p,
                    Occupied = true,
                    Pinned = true,
                    LastUsedFrame = _frameIndex,
                    PageCenter = pinBounds.SphereCenter,
                    PageRadius = pinBounds.SphereRadius
                };
                stream.PageToSlot[p] = (uint)slot;
                stream.PageResident[p] = true;
                stream.ResidentPageCount++;
                _pinnedPageCount++;
                _residentPageCount++;
            }

            asset.ComputePrefixResidentGroups(stream.PageResident, stream.GroupResidentBitset);
            MemoryMarshal.AsBytes(stream.PageToSlot.AsSpan()).CopyTo(stream.PageResidentBytes);
            MemoryMarshal.AsBytes(stream.GroupResidentBitset.AsSpan()).CopyTo(stream.GroupResidentBytes);
            stream.ResidencyDirty = false;

            // Flush any peer stream whose dynamic pages were evicted or re-pinned
            FlushDirtyPeerResidencyLocked(rd, excludeStream: stream);
        }

        stream.PageResidentSsboRd = rd.StorageBufferCreate((uint)stream.PageResidentBytes.Length, stream.PageResidentBytes);
        stream.GroupResidentSsboRd = rd.StorageBufferCreate((uint)stream.GroupResidentBytes.Length, stream.GroupResidentBytes);
        byte[] zeroFeedback = new byte[feedbackBytes];
        for (int i = 0; i < FeedbackRingSize; i++)
        {
            stream.FeedbackSsboRd[i] = rd.StorageBufferCreate(feedbackBytes, zeroFeedback);
        }

        if (!stream.PageResidentSsboRd.IsValid || !stream.GroupResidentSsboRd.IsValid
            || !stream.FeedbackSsboRd[0].IsValid || !stream.FeedbackSsboRd[1].IsValid)
        {
            GD.PrintErr($"ClusterPageCache: failed to allocate residency or feedback SSBOs for stream {streamId}.");
            return false;
        }

        if (!pinAllPages)
        {
            StartStreamWorker(stream, asset, generation);
        }
        return true;
    }

    public void UnmountStream(RenderingDevice? rd, int streamId)
    {
        StreamState? stream;
        lock (_stateLock)
        {
            if (!_streams.TryGetValue(streamId, out stream))
            {
                return;
            }
        }

        StopStreamWorker(stream);

        lock (_stateLock)
        {
            ReleaseStreamSlotsLocked(stream);
            stream.MountGeneration++;
            stream.Asset = null;
            stream.PinnedPageCount = 0;
            stream.ResidentPageCount = 0;
            stream.DeferredUploads.Clear();
            stream.CompletedPages = new ConcurrentQueue<CompletedPage>();
            stream.FeedbackInFlight[0] = false;
            stream.FeedbackInFlight[1] = false;
            stream.ResidencyDirty = false;
        }

        if (rd is not null)
        {
            FreeStreamBuffers(rd, stream);
        }
    }

    /// <summary>
    /// Advances the global LRU frame clock once per render frame before dispatching active streams.
    /// </summary>
    public void AdvanceFrame()
    {
        lock (_stateLock)
        {
            _frameIndex++;
        }
    }

    public void AdvanceFrame(System.Numerics.Vector3 camPos)
    {
        lock (_stateLock)
        {
            _frameIndex++;
            _lastCamPos = camPos;
            _hasCamPos = true;
        }
    }

    /// <summary>
    /// Phase 0 (per-stream upload drain): drains completed background-decompressed pages for
    /// <paramref name="streamId"/> into free, grace-aged, or farther-distance dynamic LRU slots
    /// (capped at <see cref="MaxUploadsPerFrame"/>), prioritized nearest-to-camera first.
    /// Must be called for ALL active streams BEFORE <see cref="FlushAllDirtyResidency"/> and before
    /// ANY stream dispatches Phase 1 compute culling, preventing cross-stream eviction-after-cull hazards.
    /// </summary>
    public void DrainPendingUploadsForStream(RenderingDevice rd, int streamId)
    {
        lock (_stateLock)
        {
            DrainPendingUploadsForStreamLocked(rd, streamId);
        }
    }

    public void DrainPendingUploadsForStream(RenderingDevice rd, int streamId, System.Numerics.Vector3 camPos)
    {
        lock (_stateLock)
        {
            _lastCamPos = camPos;
            _hasCamPos = true;
            DrainPendingUploadsForStreamLocked(rd, streamId);
        }
    }

    private void DrainPendingUploadsForStreamLocked(RenderingDevice rd, int streamId)
    {
        if (_disposed || !_pageAtlasTexRd.IsValid
            || !_streams.TryGetValue(streamId, out StreamState? stream)
            || stream.Asset is null
            || stream.PinAllPages
            || !stream.PageResidentSsboRd.IsValid)
        {
            return;
        }

        // Drain newly completed pages into DeferredUploads so we can upload strictly nearest-to-camera first
        while (stream.CompletedPages.TryDequeue(out CompletedPage completed))
        {
            if (completed.Generation != stream.MountGeneration)
            {
                continue;
            }
            if (stream.PageResident[completed.PageId])
            {
                stream.PageQueued[completed.PageId] = false;
                continue;
            }
            stream.DeferredUploads.Add(completed);
        }

        if (stream.DeferredUploads.Count == 0)
        {
            return;
        }

        if (_hasCamPos && stream.DeferredUploads.Count > 1)
        {
            ClusterLodAsset asset = stream.Asset;
            System.Numerics.Vector3 camPos = _lastCamPos;
            stream.DeferredUploads.Sort((a, b) =>
            {
                float da = asset.GetPageDistanceToCamera(a.PageId, camPos);
                float db = asset.GetPageDistanceToCamera(b.PageId, camPos);
                int cmp = da.CompareTo(db);
                return cmp != 0 ? cmp : a.PageId.CompareTo(b.PageId);
            });
        }

        int uploadsThisFrame = 0;
        int writeIdx = 0;
        for (int i = 0; i < stream.DeferredUploads.Count; i++)
        {
            CompletedPage item = stream.DeferredUploads[i];
            if (item.Generation != stream.MountGeneration)
            {
                continue;
            }
            if (stream.PageResident[item.PageId])
            {
                stream.PageQueued[item.PageId] = false;
                continue;
            }

            float reqDist = _hasCamPos
                ? stream.Asset.GetPageDistanceToCamera(item.PageId, _lastCamPos)
                : float.PositiveInfinity;

            if (uploadsThisFrame < _maxUploadsPerFrame && TryAllocateSlotLocked(allowForceEvict: false, reqDist, out int slot))
            {
                InstallPageInSlotLocked(rd, stream, slot, item.PageId, item.Bytes);
                uploadsThisFrame++;
            }
            else
            {
                stream.DeferredUploads[writeIdx++] = item;
            }
        }
        if (writeIdx < stream.DeferredUploads.Count)
        {
            stream.DeferredUploads.RemoveRange(writeIdx, stream.DeferredUploads.Count - writeIdx);
        }
    }

    /// <summary>
    /// Phase 0 barrier: uploads dirty residency SSBOs (<c>PageResidentSsboRd</c> + <c>GroupResidentSsboRd</c>)
    /// ONCE across all streams touched by Phase 0 uploads or cross-stream evictions.
    /// </summary>
    public void FlushAllDirtyResidency(RenderingDevice rd)
    {
        lock (_stateLock)
        {
            if (_disposed || !_pageAtlasTexRd.IsValid)
            {
                return;
            }
            FlushAllDirtyResidencyLocked(rd);
        }
    }

    /// <summary>
    /// Phase 1 helper: selects a free feedback ring slot for <paramref name="streamId"/> and clears it.
    /// </summary>
    public void AcquireFeedbackSlot(
        RenderingDevice rd,
        int streamId,
        out Rid feedbackSsboRd,
        out int ringIdx,
        out bool feedbackEnabled)
    {
        feedbackSsboRd = new Rid();
        ringIdx = 0;
        feedbackEnabled = false;
        uint feedbackByteSize = 0u;

        lock (_stateLock)
        {
            if (_disposed || !_pageAtlasTexRd.IsValid
                || !_streams.TryGetValue(streamId, out StreamState? stream)
                || stream.Asset is null
                || stream.PinAllPages
                || !stream.PageResidentSsboRd.IsValid)
            {
                return;
            }

            int preferred = (int)(_frameIndex & 1UL);
            int alternate = 1 - preferred;
            if (!stream.FeedbackInFlight[preferred])
            {
                ringIdx = preferred;
                feedbackSsboRd = stream.FeedbackSsboRd[preferred];
                feedbackEnabled = true;
            }
            else if (!stream.FeedbackInFlight[alternate])
            {
                ringIdx = alternate;
                feedbackSsboRd = stream.FeedbackSsboRd[alternate];
                feedbackEnabled = true;
            }
            else
            {
                ringIdx = preferred;
                feedbackSsboRd = stream.FeedbackSsboRd[preferred];
                feedbackEnabled = false;
            }
            feedbackByteSize = stream.FeedbackByteSize;
        }

        if (feedbackEnabled && feedbackSsboRd.IsValid && feedbackByteSize > 0u)
        {
            rd.BufferClear(feedbackSsboRd, 0u, feedbackByteSize);
        }
    }

    /// <summary>
    /// Submits a non-stalling <c>BufferGetDataAsync</c> readback for the feedback ring buffer written
    /// by Phase 1 compute. Must be called on the render thread after <c>ComputeListEnd()</c>.
    /// </summary>
    public void SubmitFeedbackReadback(RenderingDevice rd, int streamId, int ringIdx)
    {
        Rid ssbo;
        uint generation;
        StreamState? stream;
        lock (_stateLock)
        {
            if (_disposed || ringIdx < 0 || ringIdx >= FeedbackRingSize
                || !_streams.TryGetValue(streamId, out stream)
                || stream.Asset is null)
            {
                return;
            }
            if (stream.FeedbackInFlight[ringIdx] || !stream.FeedbackSsboRd[ringIdx].IsValid)
            {
                return;
            }
            stream.FeedbackInFlight[ringIdx] = true;
            ssbo = stream.FeedbackSsboRd[ringIdx];
            generation = stream.MountGeneration;
        }

        Error err = rd.BufferGetDataAsync(ssbo, Callable.From<byte[]>(data => OnFeedbackReadback(streamId, ringIdx, generation, data)));
        if (err != Error.Ok)
        {
            lock (_stateLock)
            {
                if (_streams.TryGetValue(streamId, out StreamState? cur) && generation == cur.MountGeneration)
                {
                    cur.FeedbackInFlight[ringIdx] = false;
                }
            }
        }
    }

    /// <summary>
    /// Synchronously resolves and uploads all frustum-visible pages needed by the current camera cut
    /// across all mounted streams on the render thread (used by <c>RendererDaemonHost</c> and
    /// deterministic captures). Advances <c>_frameIndex</c> per refinement pass and stamps ONLY
    /// active frustum-visible prefix-chain pages across all streams so out-of-frustum / previous-pose
    /// pages are immediately evictable and foreground LOD 0 pages converge without starvation.
    /// </summary>
    public void FlushAllStreamsForCameraSync(
        RenderingDevice rd,
        System.Numerics.Vector3 camPos,
        float pxPerMeterAtUnitDist,
        float nearPlaneM,
        float maxScreenErrorPx,
        ReadOnlySpan<System.Numerics.Vector4> frustumPlanes = default)
    {
        lock (_stateLock)
        {
            if (_disposed || !_pageAtlasTexRd.IsValid)
            {
                return;
            }
            _lastCamPos = camPos;
            _hasCamPos = true;

            // Progressive distance-ring refinement (foreground -> midground -> horizon):
            // guarantees foreground buildings/cliffs within 160m converge to 100% LOD 0
            // with their full prefix-resident ancestor chain BEFORE distant horizon pages
            // consume remaining dynamic atlas slots.
            ReadOnlySpan<float> distanceRings = stackalloc float[] { 160f, 450f, float.PositiveInfinity };
            const int maxIterationsPerRing = 12;

            for (int ring = 0; ring < distanceRings.Length; ring++)
            {
                float maxDistM = distanceRings[ring];
                for (int iter = 0; iter < maxIterationsPerRing; iter++)
                {
                    _frameIndex++;
                    _tmpSyncMissing.Clear();
                    int totalMissing = 0;

                    // Pass A: evaluate frustum-culled resident cuts across ALL mounted streams and protect
                    // ONLY pages belonging to active frustum-visible cuts & their prefix-resident chains.
                    foreach (StreamState stream in _streams.Values)
                    {
                        if (stream.Asset is null || stream.PinAllPages || !stream.PageResidentSsboRd.IsValid)
                        {
                            continue;
                        }

                        var streamMissing = new List<ushort>(64);
                        stream.Asset.SelectResidentCut(
                            camPos,
                            pxPerMeterAtUnitDist,
                            maxScreenErrorPx,
                            pid => pid < stream.PageResident.Length && stream.PageResident[pid],
                            _tmpCutClusters,
                            streamMissing,
                            nearPlaneM,
                            frustumPlanes,
                            _tmpRequiredPrefixPages,
                            maxDistM);

                        for (int i = 0; i < _tmpRequiredPrefixPages.Count; i++)
                        {
                            ushort pid = _tmpRequiredPrefixPages[i];
                            uint slot = stream.PageToSlot[pid];
                            if (slot != NonResidentSlot)
                            {
                                _slots[slot].LastUsedFrame = _frameIndex;
                            }
                        }

                        if (streamMissing.Count > 0)
                        {
                            _tmpSyncMissing.Add((stream, streamMissing));
                            totalMissing += streamMissing.Count;
                        }
                    }

                    if (totalMissing == 0)
                    {
                        break;
                    }

                    // Pass B: upload missing pages (already sorted nearest-to-camera first) into free or
                    // non-active (LastUsedFrame < _frameIndex) slots.
                    bool uploadedInPass = false;
                    for (int s = 0; s < _tmpSyncMissing.Count; s++)
                    {
                        (StreamState stream, List<ushort> missing) = _tmpSyncMissing[s];
                        for (int i = 0; i < missing.Count; i++)
                        {
                            ushort pid = missing[i];
                            if (stream.PageResident[pid])
                            {
                                continue;
                            }

                            float reqDist = stream.Asset!.GetPageDistanceToCamera(pid, camPos);
                            if (!TryAllocateSlotLocked(allowForceEvict: true, reqDist, out int slot))
                            {
                                break;
                            }

                            byte[] pageBytes = stream.Asset!.ReadPage(pid);
                            InstallPageInSlotLocked(rd, stream, slot, pid, pageBytes);
                            uploadedInPass = true;
                        }
                    }

                    if (!uploadedInPass)
                    {
                        break;
                    }
                }
            }

            FlushAllDirtyResidencyLocked(rd);
        }
    }

    public void DisposeRdResources(RenderingDevice? rd)
    {
        List<StreamState> allStreams;
        lock (_stateLock)
        {
            _disposed = true;
            allStreams = new List<StreamState>(_streams.Values);
        }

        for (int i = 0; i < allStreams.Count; i++)
        {
            StopStreamWorker(allStreams[i]);
        }

        lock (_stateLock)
        {
            for (int i = 0; i < allStreams.Count; i++)
            {
                StreamState s = allStreams[i];
                s.MountGeneration++;
                s.Asset = null;
                s.PinnedPageCount = 0;
                s.ResidentPageCount = 0;
                s.DeferredUploads.Clear();
                s.FeedbackInFlight[0] = false;
                s.FeedbackInFlight[1] = false;
                s.ResidencyDirty = false;
            }
            _residentPageCount = 0;
            _pinnedPageCount = 0;
            _pendingIoCount = 0;
            _slots = Array.Empty<ClusterCacheSlotState>();
        }

        if (rd is null)
        {
            return;
        }

        for (int i = 0; i < allStreams.Count; i++)
        {
            FreeStreamBuffers(rd, allStreams[i]);
        }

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

    private void OnFeedbackReadback(int streamId, int ringIdx, uint generation, byte[] data)
    {
        lock (_stateLock)
        {
            if (!_streams.TryGetValue(streamId, out StreamState? stream))
            {
                return;
            }
            if (generation == stream.MountGeneration && ringIdx >= 0 && ringIdx < FeedbackRingSize)
            {
                stream.FeedbackInFlight[ringIdx] = false;
            }
            if (_disposed || generation != stream.MountGeneration || stream.Asset is null)
            {
                return;
            }
            if (data is null || data.Length < stream.FeedbackByteSize)
            {
                return;
            }

            ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(data.AsSpan(0, (int)stream.FeedbackByteSize));
            ReadOnlySpan<uint> pageUsedMask = words.Slice(0, stream.PageBitsetWordCount);
            ReadOnlySpan<uint> groupReqMask = words.Slice(stream.PageBitsetWordCount, stream.GroupBitsetWordCount);

            // 1. Touch LRU timestamps for every page drawn/queued in Phase 1 AND its required DAG
            //    ancestor/sibling prefix pages so active LOD 0 subtrees never self-evict their own
            //    parent groups after EvictionGraceFrames.
            int pageCount = stream.PageToSlot.Length;
            uint[] expandedUsed = System.Buffers.ArrayPool<uint>.Shared.Rent(stream.PageBitsetWordCount);
            try
            {
                Span<uint> expandedSpan = expandedUsed.AsSpan(0, stream.PageBitsetWordCount);
                stream.Asset.ExpandUsedPagesWithAncestors(pageUsedMask, expandedSpan);
                for (int w = 0; w < expandedSpan.Length; w++)
                {
                    uint bits = expandedSpan[w];
                    while (bits != 0u)
                    {
                        int bit = BitOperations.TrailingZeroCount(bits);
                        bits &= bits - 1u;
                        int pid = (w << 5) | bit;
                        if (pid >= pageCount)
                        {
                            break;
                        }
                        uint slot = stream.PageToSlot[pid];
                        if (slot != NonResidentSlot)
                        {
                            _slots[slot].LastUsedFrame = _frameIndex;
                        }
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<uint>.Shared.Return(expandedUsed, clearArray: false);
            }

            // 2. Enqueue missing pages for requested DAG refinement groups, sorted nearest-to-camera first
            stream.Asset.CollectMissingPagesForRequestedGroups(groupReqMask, stream.PageResident, _tmpMissingPages);
            if (_hasCamPos && _tmpMissingPages.Count > 1)
            {
                ClusterPageCachePolicy.SortPagesByCameraDistance(_tmpMissingPages, stream.Asset.PageBounds, _lastCamPos);
            }
            ChannelWriter<ushort>? writer = stream.IoChannel?.Writer;
            if (writer is not null)
            {
                for (int i = 0; i < _tmpMissingPages.Count; i++)
                {
                    ushort pid = _tmpMissingPages[i];
                    if (pid < stream.PageResident.Length && !stream.PageResident[pid] && !stream.PageQueued[pid])
                    {
                        stream.PageQueued[pid] = true;
                        if (writer.TryWrite(pid))
                        {
                            _pendingIoCount++;
                        }
                        else
                        {
                            stream.PageQueued[pid] = false;
                        }
                    }
                }
            }
        }
    }

    private void StartStreamWorker(StreamState stream, ClusterLodAsset asset, uint generation)
    {
        var cts = new CancellationTokenSource();
        var channel = Channel.CreateBounded<ushort>(new BoundedChannelOptions(IoChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        stream.WorkerCts = cts;
        stream.IoChannel = channel;
        CancellationToken ct = cts.Token;

        stream.WorkerTask = Task.Run(async () =>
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
                        GD.PrintErr($"ClusterPageCache: async ReadPage({pageId}) failed for stream {stream.StreamId}: {ex.Message}");
                    }

                    lock (_stateLock)
                    {
                        if (generation == stream.MountGeneration && _pendingIoCount > 0)
                        {
                            _pendingIoCount--;
                        }
                        if (pageBytes is null && generation == stream.MountGeneration && pageId < stream.PageQueued.Length)
                        {
                            stream.PageQueued[pageId] = false;
                        }
                    }

                    if (pageBytes is not null && !ct.IsCancellationRequested)
                    {
                        stream.CompletedPages.Enqueue(new CompletedPage(generation, pageId, pageBytes));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on teardown / remount
            }
        }, ct);
    }

    private static void StopStreamWorker(StreamState stream)
    {
        CancellationTokenSource? cts = stream.WorkerCts;
        Channel<ushort>? ch = stream.IoChannel;
        stream.WorkerCts = null;
        stream.IoChannel = null;
        stream.WorkerTask = null;

        try { ch?.Writer.TryComplete(); } catch { }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private void ReleaseStreamSlotsLocked(StreamState stream)
    {
        for (int s = 0; s < _slots.Length; s++)
        {
            if (_slots[s].Occupied && _slots[s].StreamId == stream.StreamId)
            {
                if (_slots[s].Pinned && _pinnedPageCount > 0)
                {
                    _pinnedPageCount--;
                }
                if (_residentPageCount > 0)
                {
                    _residentPageCount--;
                }
                _slots[s] = default;
            }
        }
    }

    private bool TryAllocatePinnedSlotLocked(out int outSlot)
    {
        for (int s = 0; s < _slots.Length; s++)
        {
            if (!_slots[s].Occupied)
            {
                outSlot = s;
                return true;
            }
        }

        // Fall back to evicting the oldest non-pinned dynamic slot
        int bestSlot = -1;
        ulong bestFrame = ulong.MaxValue;
        for (int s = 0; s < _slots.Length; s++)
        {
            if (_slots[s].Pinned)
            {
                continue;
            }
            if (_slots[s].LastUsedFrame < bestFrame)
            {
                bestFrame = _slots[s].LastUsedFrame;
                bestSlot = s;
            }
        }

        outSlot = bestSlot;
        return bestSlot >= 0;
    }

    private bool TryAllocateSlotLocked(bool allowForceEvict, float requestedPageDist, out int outSlot)
    {
        return ClusterPageCachePolicy.SelectSlotForAllocation(
            _slots,
            _frameIndex,
            EvictionGraceFrames,
            allowForceEvict,
            _hasCamPos,
            _lastCamPos,
            requestedPageDist,
            out outSlot);
    }

    private void EvictSlotIfOccupiedLocked(int slot)
    {
        if (!_slots[slot].Occupied)
        {
            return;
        }

        int evictedStreamId = _slots[slot].StreamId;
        ushort evictedPage = _slots[slot].PageId;
        if (_streams.TryGetValue(evictedStreamId, out StreamState? evictedStream)
            && evictedPage < evictedStream.PageToSlot.Length
            && evictedStream.PageToSlot[evictedPage] == (uint)slot)
        {
            evictedStream.PageToSlot[evictedPage] = NonResidentSlot;
            evictedStream.PageResident[evictedPage] = false;
            if (evictedStream.ResidentPageCount > 0)
            {
                evictedStream.ResidentPageCount--;
            }
            evictedStream.ResidencyDirty = true;
            if (_residentPageCount > 0)
            {
                _residentPageCount--;
            }
            _evictionCount++;
        }
        _slots[slot] = default;
    }

    private void InstallPageInSlotLocked(RenderingDevice rd, StreamState stream, int slot, ushort pageId, ReadOnlySpan<byte> pageBytes)
    {
        EvictSlotIfOccupiedLocked(slot);

        UploadPageRow(rd, slot, pageBytes);

        ref readonly ClodPageBounds bounds = ref stream.Asset!.GetPageBounds(pageId);
        _slots[slot] = new ClusterCacheSlotState
        {
            StreamId = stream.StreamId,
            PageId = pageId,
            Occupied = true,
            Pinned = false,
            LastUsedFrame = _frameIndex,
            PageCenter = bounds.SphereCenter,
            PageRadius = bounds.SphereRadius
        };
        stream.PageToSlot[pageId] = (uint)slot;
        stream.PageResident[pageId] = true;
        stream.PageQueued[pageId] = false;
        stream.ResidentPageCount++;
        stream.ResidencyDirty = true;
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

    private void FlushDirtyPeerResidencyLocked(RenderingDevice rd, StreamState excludeStream)
    {
        foreach (StreamState s in _streams.Values)
        {
            if (!ReferenceEquals(s, excludeStream) && s.ResidencyDirty && s.Asset is not null && s.PageResidentSsboRd.IsValid)
            {
                UploadResidencyBuffersLocked(rd, s);
                s.ResidencyDirty = false;
            }
        }
    }

    private void FlushAllDirtyResidencyLocked(RenderingDevice rd)
    {
        foreach (StreamState s in _streams.Values)
        {
            if (s.ResidencyDirty && s.Asset is not null && s.PageResidentSsboRd.IsValid)
            {
                UploadResidencyBuffersLocked(rd, s);
                s.ResidencyDirty = false;
            }
        }
    }

    private static void UploadResidencyBuffersLocked(RenderingDevice rd, StreamState stream)
    {
        if (stream.Asset is null)
        {
            return;
        }
        stream.Asset.ComputePrefixResidentGroups(stream.PageResident, stream.GroupResidentBitset);
        MemoryMarshal.AsBytes(stream.PageToSlot.AsSpan()).CopyTo(stream.PageResidentBytes);
        MemoryMarshal.AsBytes(stream.GroupResidentBitset.AsSpan()).CopyTo(stream.GroupResidentBytes);
        rd.BufferUpdate(stream.PageResidentSsboRd, 0u, (uint)stream.PageResidentBytes.Length, stream.PageResidentBytes);
        rd.BufferUpdate(stream.GroupResidentSsboRd, 0u, (uint)stream.GroupResidentBytes.Length, stream.GroupResidentBytes);
    }

    private static void FreeStreamBuffers(RenderingDevice rd, StreamState stream)
    {
        if (stream.PageResidentSsboRd.IsValid)
        {
            rd.FreeRid(stream.PageResidentSsboRd);
            stream.PageResidentSsboRd = new Rid();
        }
        if (stream.GroupResidentSsboRd.IsValid)
        {
            rd.FreeRid(stream.GroupResidentSsboRd);
            stream.GroupResidentSsboRd = new Rid();
        }
        for (int i = 0; i < FeedbackRingSize; i++)
        {
            if (stream.FeedbackSsboRd[i].IsValid)
            {
                rd.FreeRid(stream.FeedbackSsboRd[i]);
                stream.FeedbackSsboRd[i] = new Rid();
            }
        }
    }
}
