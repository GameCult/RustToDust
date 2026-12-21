using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Single-authority GPU compute baker &amp; global shader uniform owner for 2.5D heightfield
/// 4-cardinal sky-visibility (<c>rtd_sky_vis_map</c>) and max-height pyramid (<c>rtd_h_occ_map</c>).
/// Always active (SDFGI permanently disabled).
/// </summary>
public sealed class SkyVisibilitySystem
{
    private const int MaxDirtyTilesPerFrame = 1;
    private const int MaxPooledPatchBuffers = 32;
    private const int PushConstantBytes = 48;

    [StructLayout(LayoutKind.Sequential)]
    private struct BakePush
    {
        public Vector4 MapInfo; // x = originX, y = originZ, z = invMapSize, w = texelSizeM
        public int RectX;
        public int RectZ;
        public int RectW;
        public int RectH;
        public uint Stage;
        public uint FullW;
        public uint SrcW;
        public uint SrcH;
    }

    private readonly struct PendingDirtyTile
    {
        public readonly int Tx;
        public readonly int Tz;
        public readonly byte[] PatchBytes;

        public PendingDirtyTile(int tx, int tz, byte[] patchBytes)
        {
            Tx = tx;
            Tz = tz;
            PatchBytes = patchBytes;
        }
    }

    private readonly struct DirtyRasterizeWorkItem
    {
        public readonly long Generation;
        public readonly int Tx;
        public readonly int Tz;
        public readonly Half[] BaseTerrainHeights;
        public readonly float HalfMapSizeMeters;
        public readonly int GridRes;
        public readonly SionCityCatalog Catalog;
        public readonly Dictionary<ushort, ulong>? CollapsedMasksSnapshot;

        public DirtyRasterizeWorkItem(
            long generation,
            int tx,
            int tz,
            Half[] baseTerrainHeights,
            float halfMapSizeMeters,
            int gridRes,
            SionCityCatalog catalog,
            Dictionary<ushort, ulong>? collapsedMasksSnapshot)
        {
            Generation = generation;
            Tx = tx;
            Tz = tz;
            BaseTerrainHeights = baseTerrainHeights;
            HalfMapSizeMeters = halfMapSizeMeters;
            GridRes = gridRes;
            Catalog = catalog;
            CollapsedMasksSnapshot = collapsedMasksSnapshot;
        }
    }

    private readonly struct DirtyRasterizeCompletedItem
    {
        public readonly long Generation;
        public readonly int Tx;
        public readonly int Tz;
        public readonly byte[] PatchBytes;

        public DirtyRasterizeCompletedItem(long generation, int tx, int tz, byte[] patchBytes)
        {
            Generation = generation;
            Tx = tx;
            Tz = tz;
            PatchBytes = patchBytes;
        }
    }

    private readonly SkyVisibilityGrid _grid = new();
    private readonly byte[] _pushBytes = new byte[PushConstantBytes];
    private readonly object _pendingLock = new();
    private readonly List<PendingDirtyTile> _pendingDirtyTiles = new();
    private readonly ConcurrentBag<byte[]> _patchPool = new();
    private readonly object _workerLock = new();
    private readonly Queue<DirtyRasterizeWorkItem> _workerInputQueue = new();
    private readonly ConcurrentQueue<DirtyRasterizeCompletedItem> _completedDirtyTiles = new();
    private readonly Half[] _workerScratch96x96 = new Half[SkyVisibilityGrid.TilePatchTexels];
    private long _mapGeneration = 1;
    private bool _workerRunning;
    private bool _disposed;

    private Texture2Drd? _skyVisTexRd;
    private Texture2Drd? _hOccTexRd;
    private ImageTexture? _dummySkyVisTex;
    private ImageTexture? _dummyHOccTex;

    private bool _rdInitialized;
    private bool _rdFailed;
    private bool _hasActiveMapTextures;
    private Rid _shaderRid;
    private Rid _pipeRid;
    private Rid _hOccSamplerRid;
    private Rid _baseDemSamplerRid;
    private Rid _dummy1x1R16fRid;
    private Rid _dummy1x1Rgba8Rid;
    private Rid _tilePatchSsboRid;

    private Rid _baseDemRid;
    private Rid _hOccRid;
    private readonly Rid[] _hOccMipViews = new Rid[SkyVisibilityGrid.MipCount];
    private Rid _skyVisRid;

    private int _bakedGridRes;
    private float _bakedHalfMapSize;
    private float _bakedMapSize;
    private float _strength = 1.0f;
    private bool _globalsRegistered;

    private byte[]? _pendingFullBaseDemBytes;
    private byte[]? _pendingFullHOccBytes;
    private int _pendingFullRes;
    private float _pendingHalfMap;
    private float _pendingMapSize;

    private bool _hasBakedStaticKey;
    private ArenaMapKind _bakedStaticMapKind;
    private SionCityCatalog? _bakedSionCatalog;
    private ulong _bakedTerrainSeed;
    private int _bakedCoverHash;
    private bool _bakedIsPristine;

    public SkyVisibilityGrid Grid => _grid;
    public long FullBakeCount { get; private set; }
    public long DirtyBakeCount { get; private set; }
    public long RebuildGridCount { get; private set; }
    public long ForceSyncCount { get; private set; }
    public float CurrentStrength => _strength;

    public bool NeedsPristineRebuildForSion(SionCityCatalog? cityCatalog) =>
        !(_hasBakedStaticKey &&
          _bakedStaticMapKind == ArenaMapKind.Sion &&
          cityCatalog is not null &&
          ReferenceEquals(_bakedSionCatalog, cityCatalog) &&
          _bakedIsPristine);

    private static bool IsPristineSionCity(SionCityDestructionState? destruction)
    {
        if (destruction is null)
        {
            return true;
        }
        if (destruction.RenderVersion != 0 || destruction.DamagedBuildings.Count != 0)
        {
            return false;
        }
        int[] tileVers = destruction.TileColVersions;
        for (int i = 0; i < tileVers.Length; i++)
        {
            if (tileVers[i] != 0)
            {
                return false;
            }
        }
        return true;
    }

    private static int ComputeCoverHash(IReadOnlyList<ArenaBoxSpec>? arenaCoverBoxes)
    {
        if (arenaCoverBoxes is null || arenaCoverBoxes.Count == 0)
        {
            return 0;
        }
        var hc = new HashCode();
        hc.Add(arenaCoverBoxes.Count);
        for (int i = 0; i < arenaCoverBoxes.Count; i++)
        {
            var b = arenaCoverBoxes[i];
            hc.Add(b.X);
            hc.Add(b.Y);
            hc.Add(b.Z);
            hc.Add(b.HalfX);
            hc.Add(b.HalfY);
            hc.Add(b.HalfZ);
            hc.Add(b.IsBoundary);
        }
        return hc.ToHashCode();
    }

    public void EnsureInitialized(Action<StringName, RenderingServer.GlobalShaderParameterType, Variant> registerGlobal)
    {
        if (_globalsRegistered)
        {
            return;
        }
        _globalsRegistered = true;

        _dummySkyVisTex = CreateDummyRgba8Texture();
        _dummyHOccTex = CreateDummyR16fTexture();

        registerGlobal("rtd_sky_vis_params", RenderingServer.GlobalShaderParameterType.Vec4, new Vector4(0f, 0f, SkyVisibilityGrid.TexelSizeMeters, 0f));
        registerGlobal("rtd_sky_vis_map", RenderingServer.GlobalShaderParameterType.Sampler2D, _dummySkyVisTex);
        registerGlobal("rtd_h_occ_map", RenderingServer.GlobalShaderParameterType.Sampler2D, _dummyHOccTex);
        registerGlobal("rtd_sun_bounce_dir", RenderingServer.GlobalShaderParameterType.Vec4, new Vector4(0.45f, 0.55f, 0.70f, 0f));
        registerGlobal("rtd_sun_bounce_color", RenderingServer.GlobalShaderParameterType.Vec4, new Vector4(1.0f, 0.88f, 0.72f, 0f));

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            _skyVisTexRd = new Texture2Drd();
            _hOccTexRd = new Texture2Drd();
        }
    }

    public void SetStrength(float strength)
    {
        _strength = Math.Clamp(strength, 0f, 1f);
        PublishParamsGlobal();
    }

    public void UpdateSunBounce(Vector3 liveSunDir, float sunEnergy, Color sunColor, float nightFactor, float overcastDim, ArenaMapKind mapKind)
    {
        if (!_globalsRegistered || RenderingServer.Singleton is null)
        {
            return;
        }
        float nf = Math.Clamp(nightFactor, 0f, 1f);
        float oc = Math.Clamp(overcastDim, 0f, 1f);
        float dayBounce = Math.Clamp(sunEnergy / 2.85f, 0f, 1f) * (1f - nf) * oc;
        float moonBounce = nf * 0.42f * Math.Clamp(sunEnergy / 0.58f, 0f, 1f);
        float sunBounceStrength = dayBounce + moonBounce;
        Vector3 dayTint = mapKind == ArenaMapKind.Desert
            ? new Vector3(1.0f, 0.74f, 0.48f)
            : new Vector3(1.0f, 0.88f, 0.72f);
        Vector3 nightTint = new(0.68f, 0.80f, 1.0f);
        float tintBlend = sunBounceStrength > 1e-5f ? moonBounce / sunBounceStrength : nf;
        Vector3 tint = dayTint.Lerp(nightTint, tintBlend);
        Vector4 bounceCol = new(tint.X * sunColor.R, tint.Y * sunColor.G, tint.Z * sunColor.B, dayBounce);
        RenderingServer.GlobalShaderParameterSet("rtd_sun_bounce_dir", new Vector4(liveSunDir.X, liveSunDir.Y, liveSunDir.Z, sunBounceStrength));
        RenderingServer.GlobalShaderParameterSet("rtd_sun_bounce_color", bounceCol);
    }

    public void RebuildForMap(
        ArenaMapKind mapKind,
        TerrainField terrain,
        SionCityCatalog? cityCatalog,
        SionCityDestructionState? destruction,
        IReadOnlyList<ArenaBoxSpec>? arenaCoverBoxes)
    {
        ArgumentNullException.ThrowIfNull(terrain);

        bool targetPristine = IsPristineSionCity(destruction);
        int coverHash = mapKind == ArenaMapKind.Desert ? ComputeCoverHash(arenaCoverBoxes) : 0;
        if (_hasBakedStaticKey && _bakedStaticMapKind == mapKind)
        {
            if (mapKind == ArenaMapKind.Sion &&
                cityCatalog is not null &&
                ReferenceEquals(_bakedSionCatalog, cityCatalog) &&
                targetPristine &&
                _bakedIsPristine)
            {
                return;
            }
            if (mapKind == ArenaMapKind.Desert &&
                _bakedTerrainSeed == terrain.Seed &&
                _bakedCoverHash == coverHash &&
                _bakedIsPristine)
            {
                return;
            }
        }

        lock (_workerLock)
        {
            Interlocked.Increment(ref _mapGeneration);
            _workerInputQueue.Clear();
        }
        while (_completedDirtyTiles.TryDequeue(out var stale))
        {
            ReturnPatchBuffer(stale.PatchBytes);
        }

        _grid.RebuildForMap(mapKind, terrain, cityCatalog, destruction, arenaCoverBoxes);
        RebuildGridCount++;
        _hasBakedStaticKey = true;
        _bakedStaticMapKind = mapKind;
        _bakedSionCatalog = mapKind == ArenaMapKind.Sion ? cityCatalog : null;
        _bakedTerrainSeed = terrain.Seed;
        _bakedCoverHash = coverHash;
        _bakedIsPristine = targetPristine;
        PublishParamsGlobal();

        if (RenderingServer.GetRenderingDevice() is null)
        {
            return;
        }

        lock (_pendingLock)
        {
            for (int i = 0; i < _pendingDirtyTiles.Count; i++)
            {
                ReturnPatchBuffer(_pendingDirtyTiles[i].PatchBytes);
            }
            _pendingDirtyTiles.Clear();
            _pendingFullBaseDemBytes = _grid.CopyBaseDemBytes();
            _pendingFullHOccBytes = _grid.CopyHOccBytes();
            _pendingFullRes = _grid.GridRes;
            _pendingHalfMap = _grid.HalfMapSizeMeters;
            _pendingMapSize = _grid.MapSizeMeters;
        }

        RenderingServer.CallOnRenderThread(Callable.From(BakeFullOnRenderThread));
        RenderingServer.ForceSync();
        ForceSyncCount++;

        if (_hasActiveMapTextures && _globalsRegistered && RenderingServer.Singleton is not null)
        {
            if (_hOccTexRd is not null) RenderingServer.GlobalShaderParameterSet("rtd_h_occ_map", _hOccTexRd);
            if (_skyVisTexRd is not null) RenderingServer.GlobalShaderParameterSet("rtd_sky_vis_map", _skyVisTexRd);
        }
        PublishParamsGlobal();
    }

    public void Sync(MatchState? state)
    {
        if (state is null || _grid.MapKind != ArenaMapKind.Sion)
        {
            return;
        }
        var destruction = state.SionCity;
        var catalog = destruction?.Catalog;
        if (catalog is null || destruction is null)
        {
            return;
        }

        if (_grid.CollectDirtyTiles(catalog, destruction))
        {
            _bakedIsPristine = false;
            bool spawnWorker = false;
            Half[] baseHeights = _grid.BaseTerrainHeights;
            float halfMap = _grid.HalfMapSizeMeters;
            int gridRes = _grid.GridRes;
            lock (_workerLock)
            {
                if (!_disposed)
                {
                    long gen = Volatile.Read(ref _mapGeneration);
                    while (_grid.TryDequeueDirtyTileSnapshot(catalog, destruction, out int tx, out int tz, out var masks))
                    {
                        _workerInputQueue.Enqueue(new DirtyRasterizeWorkItem(
                            gen, tx, tz, baseHeights, halfMap, gridRes, catalog, masks));
                    }
                    if (_workerInputQueue.Count > 0 && !_workerRunning)
                    {
                        _workerRunning = true;
                        spawnWorker = true;
                    }
                }
            }
            if (spawnWorker)
            {
                _ = Task.Run(DirtyRasterizeWorkerLoop);
            }
        }

        long liveGen = Volatile.Read(ref _mapGeneration);
        bool queuedAny = false;
        int forwarded = 0;
        while (forwarded < MaxDirtyTilesPerFrame && _completedDirtyTiles.TryDequeue(out var completed))
        {
            if (completed.Generation != liveGen)
            {
                ReturnPatchBuffer(completed.PatchBytes);
                continue;
            }
            _grid.ApplyTilePatchToHOcc(completed.Tx, completed.Tz, completed.PatchBytes);
            lock (_pendingLock)
            {
                _pendingDirtyTiles.Add(new PendingDirtyTile(completed.Tx, completed.Tz, completed.PatchBytes));
            }
            forwarded++;
            queuedAny = true;
        }

        if (queuedAny && RenderingServer.GetRenderingDevice() is not null)
        {
            RenderingServer.CallOnRenderThread(Callable.From(BakeDirtyTilesOnRenderThread));
        }
    }

    public void Dispose()
    {
        lock (_workerLock)
        {
            _disposed = true;
            Interlocked.Increment(ref _mapGeneration);
            _workerInputQueue.Clear();
        }
        while (_completedDirtyTiles.TryDequeue(out var stale))
        {
            ReturnPatchBuffer(stale.PatchBytes);
        }
        lock (_pendingLock)
        {
            for (int i = 0; i < _pendingDirtyTiles.Count; i++)
            {
                ReturnPatchBuffer(_pendingDirtyTiles[i].PatchBytes);
            }
            _pendingDirtyTiles.Clear();
        }

        if (_skyVisTexRd is not null)
        {
            _skyVisTexRd.TextureRdRid = new Rid();
        }
        if (_hOccTexRd is not null)
        {
            _hOccTexRd.TextureRdRid = new Rid();
        }
        if (_globalsRegistered && RenderingServer.Singleton is not null)
        {
            if (_dummySkyVisTex is not null)
            {
                RenderingServer.GlobalShaderParameterSet("rtd_sky_vis_map", _dummySkyVisTex);
            }
            if (_dummyHOccTex is not null)
            {
                RenderingServer.GlobalShaderParameterSet("rtd_h_occ_map", _dummyHOccTex);
            }
            RenderingServer.GlobalShaderParameterSet("rtd_sky_vis_params", new Vector4(0f, 0f, SkyVisibilityGrid.TexelSizeMeters, 0f));
        }
        _hasActiveMapTextures = false;

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            RenderingServer.CallOnRenderThread(Callable.From(DisposeRdResourcesOnRenderThread));
        }
    }

    private void PublishParamsGlobal()
    {
        if (!_globalsRegistered || RenderingServer.Singleton is null)
        {
            return;
        }
        float effectiveStrength = _hasActiveMapTextures ? _strength : 0f;
        float invMap = _grid.MapSizeMeters > 0f ? 1.0f / _grid.MapSizeMeters : 0f;
        RenderingServer.GlobalShaderParameterSet(
            "rtd_sky_vis_params",
            new Vector4(-_grid.HalfMapSizeMeters, invMap, SkyVisibilityGrid.TexelSizeMeters, effectiveStrength));
    }

    private void BakeFullOnRenderThread()
    {
        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        byte[]? baseDemBytes;
        byte[]? hOccBytes;
        int fullRes;
        float halfMap;
        float mapSize;
        lock (_pendingLock)
        {
            baseDemBytes = _pendingFullBaseDemBytes;
            hOccBytes = _pendingFullHOccBytes;
            fullRes = _pendingFullRes;
            halfMap = _pendingHalfMap;
            mapSize = _pendingMapSize;
            _pendingFullBaseDemBytes = null;
            _pendingFullHOccBytes = null;
        }

        if (rd is null || baseDemBytes is null || hOccBytes is null || fullRes <= 0 || !EnsurePipelineOnRenderThread(rd))
        {
            return;
        }

        AllocateMapTexturesOnRenderThread(rd, fullRes);
        if (!_baseDemRid.IsValid || !_hOccRid.IsValid || !_skyVisRid.IsValid)
        {
            return;
        }

        // Upload base DEM (R16F) and mip-0 H_occ via one-shot staging TextureCopy
        rd.TextureUpdate(_baseDemRid, 0, baseDemBytes);

        var stageFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16Sfloat,
            Width = (uint)fullRes,
            Height = (uint)fullRes,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.CanCopyFromBit
        };
        Rid stageRid = rd.TextureCreate(stageFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { hOccBytes });
        rd.TextureCopy(stageRid, _hOccRid, Vector3.Zero, Vector3.Zero, new Vector3(fullRes, fullRes, 1), 0, 0, 0, 0);
        rd.FreeRid(stageRid);

        _bakedGridRes = fullRes;
        _bakedHalfMapSize = halfMap;
        _bakedMapSize = mapSize;

        var setsToFree = new List<Rid>(SkyVisibilityGrid.MipCount);
        long cl = rd.ComputeListBegin();
        rd.ComputeListBindComputePipeline(cl, _pipeRid);

        // Stage 1: Full max-mip pyramid (mips 1..5)
        for (int m = 1; m < SkyVisibilityGrid.MipCount; m++)
        {
            int srcSize = Math.Max(1, fullRes >> (m - 1));
            int dstSize = Math.Max(1, fullRes >> m);
            Rid mipSet = BuildUniformSet(rd, _hOccMipViews[m], _hOccMipViews[m - 1], _dummy1x1Rgba8Rid, bindSamplers: false);
            setsToFree.Add(mipSet);
            DispatchStage(rd, cl, mipSet, stage: 1u, 0, 0, dstSize, dstSize, fullRes, srcSize, srcSize);
            rd.ComputeListAddBarrier(cl);
        }
        rd.ComputeListEnd();

        // Stage 2: Full 4-cardinal horizon cone march (separate compute list so _hOccRid is sampler-only)
        long cl2 = rd.ComputeListBegin();
        rd.ComputeListBindComputePipeline(cl2, _pipeRid);
        Rid horizonSet = BuildUniformSet(rd, _dummy1x1R16fRid, _dummy1x1R16fRid, _skyVisRid, bindSamplers: true);
        setsToFree.Add(horizonSet);
        DispatchStage(rd, cl2, horizonSet, stage: 2u, 0, 0, fullRes, fullRes, fullRes, fullRes, fullRes);
        rd.ComputeListEnd();

        for (int i = 0; i < setsToFree.Count; i++)
        {
            if (setsToFree[i].IsValid) rd.FreeRid(setsToFree[i]);
        }

        if (_hOccTexRd is not null && _hOccTexRd.TextureRdRid != _hOccRid)
        {
            _hOccTexRd.TextureRdRid = _hOccRid;
        }
        if (_skyVisTexRd is not null && _skyVisTexRd.TextureRdRid != _skyVisRid)
        {
            _skyVisTexRd.TextureRdRid = _skyVisRid;
        }
        _hasActiveMapTextures = _hOccRid.IsValid && _skyVisRid.IsValid;
        FullBakeCount++;
    }

    private void DirtyRasterizeWorkerLoop()
    {
        while (true)
        {
            DirtyRasterizeWorkItem work;
            lock (_workerLock)
            {
                if (_disposed || _workerInputQueue.Count == 0)
                {
                    _workerRunning = false;
                    return;
                }
                work = _workerInputQueue.Dequeue();
            }

            if (work.Generation != Volatile.Read(ref _mapGeneration))
            {
                continue;
            }

            byte[] patchBytes = RentPatchBuffer();
            bool published = false;
            try
            {
                SkyVisibilityGrid.RasterizeSionTilePatchWithSnapshot(
                    work.Tx,
                    work.Tz,
                    work.BaseTerrainHeights,
                    work.HalfMapSizeMeters,
                    work.GridRes,
                    work.Catalog,
                    work.CollapsedMasksSnapshot,
                    _workerScratch96x96,
                    patchBytes);

                if (!_disposed && work.Generation == Volatile.Read(ref _mapGeneration))
                {
                    _completedDirtyTiles.Enqueue(new DirtyRasterizeCompletedItem(
                        work.Generation, work.Tx, work.Tz, patchBytes));
                    published = true;
                }
            }
            finally
            {
                if (!published)
                {
                    ReturnPatchBuffer(patchBytes);
                }
            }
        }
    }

    private byte[] RentPatchBuffer() =>
        _patchPool.TryTake(out byte[]? buf) && buf.Length == SkyVisibilityGrid.TilePatchBytes
            ? buf
            : new byte[SkyVisibilityGrid.TilePatchBytes];

    private void ReturnPatchBuffer(byte[]? buf)
    {
        if (buf is not null && buf.Length == SkyVisibilityGrid.TilePatchBytes && _patchPool.Count < MaxPooledPatchBuffers)
        {
            _patchPool.Add(buf);
        }
    }

    private void BakeDirtyTilesOnRenderThread()
    {
        List<PendingDirtyTile> batch;
        lock (_pendingLock)
        {
            if (_pendingDirtyTiles.Count == 0)
            {
                return;
            }
            batch = new List<PendingDirtyTile>(_pendingDirtyTiles);
            _pendingDirtyTiles.Clear();
        }

        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null || !_rdInitialized || !_hOccRid.IsValid || !_skyVisRid.IsValid || _bakedGridRes <= 0)
        {
            for (int t = 0; t < batch.Count; t++)
            {
                ReturnPatchBuffer(batch[t].PatchBytes);
            }
            return;
        }

        var setsToFree = new List<Rid>(SkyVisibilityGrid.MipCount + 1);
        for (int t = 0; t < batch.Count; t++)
        {
            PendingDirtyTile item = batch[t];
            try
            {
                if (item.PatchBytes.Length != SkyVisibilityGrid.TilePatchBytes)
                {
                    continue;
                }

                rd.BufferUpdate(_tilePatchSsboRid, 0, SkyVisibilityGrid.TilePatchBytes, item.PatchBytes);

                long cl = rd.ComputeListBegin();
                rd.ComputeListBindComputePipeline(cl, _pipeRid);

                // Stage 0: Scatter 96x96 tile into H_occ mip 0
                Rid scatterSet = BuildUniformSet(rd, _hOccMipViews[0], _dummy1x1R16fRid, _dummy1x1Rgba8Rid, bindSamplers: false);
                setsToFree.Add(scatterSet);
                DispatchStage(
                    rd, cl, scatterSet, stage: 0u,
                    item.Tx * SkyVisibilityGrid.SionTileTexels,
                    item.Tz * SkyVisibilityGrid.SionTileTexels,
                    SkyVisibilityGrid.SionTileTexels,
                    SkyVisibilityGrid.SionTileTexels,
                    _bakedGridRes,
                    _bakedGridRes,
                    _bakedGridRes);
                rd.ComputeListAddBarrier(cl);

                // Stage 1: Max-mip update over dirty tile bounds in mips 1..5
                for (int m = 1; m < SkyVisibilityGrid.MipCount; m++)
                {
                    int srcSize = Math.Max(1, _bakedGridRes >> (m - 1));
                    SkyVisibilityGrid.ComputeDirtyMipRect(item.Tx, item.Tz, m, _bakedGridRes, out int minX, out int minZ, out int w, out int h);
                    Rid mipSet = BuildUniformSet(rd, _hOccMipViews[m], _hOccMipViews[m - 1], _dummy1x1Rgba8Rid, bindSamplers: false);
                    setsToFree.Add(mipSet);
                    DispatchStage(rd, cl, mipSet, stage: 1u, minX, minZ, w, h, _bakedGridRes, srcSize, srcSize);
                    rd.ComputeListAddBarrier(cl);
                }
                rd.ComputeListEnd();

                // Stage 2: Horizon-cone rebuild strictly over dirty tile + 80m halo
                SkyVisibilityGrid.ComputeDirtyHorizonRect(item.Tx, item.Tz, _bakedGridRes, out int hMinX, out int hMinZ, out int hW, out int hH);
                long cl2 = rd.ComputeListBegin();
                rd.ComputeListBindComputePipeline(cl2, _pipeRid);
                Rid horizonSet = BuildUniformSet(rd, _dummy1x1R16fRid, _dummy1x1R16fRid, _skyVisRid, bindSamplers: true);
                setsToFree.Add(horizonSet);
                DispatchStage(rd, cl2, horizonSet, stage: 2u, hMinX, hMinZ, hW, hH, _bakedGridRes, _bakedGridRes, _bakedGridRes);
                rd.ComputeListEnd();

                for (int i = 0; i < setsToFree.Count; i++)
                {
                    if (setsToFree[i].IsValid) rd.FreeRid(setsToFree[i]);
                }
                setsToFree.Clear();
                DirtyBakeCount++;
            }
            finally
            {
                ReturnPatchBuffer(item.PatchBytes);
            }
        }
    }

    private void DispatchStage(
        RenderingDevice rd,
        long cl,
        Rid uniformSet,
        uint stage,
        int rectX,
        int rectZ,
        int rectW,
        int rectH,
        int fullW,
        int srcW,
        int srcH)
    {
        float invMap = _bakedMapSize > 0f ? 1.0f / _bakedMapSize : 0f;
        var push = new BakePush
        {
            MapInfo = new Vector4(-_bakedHalfMapSize, -_bakedHalfMapSize, invMap, SkyVisibilityGrid.TexelSizeMeters),
            RectX = rectX,
            RectZ = rectZ,
            RectW = rectW,
            RectH = rectH,
            Stage = stage,
            FullW = (uint)fullW,
            SrcW = (uint)srcW,
            SrcH = (uint)srcH
        };
        MemoryMarshal.Write(_pushBytes, in push);

        uint gx = (uint)((rectW + 7) / 8);
        uint gy = (uint)((rectH + 7) / 8);
        rd.ComputeListBindUniformSet(cl, uniformSet, 0);
        rd.ComputeListSetPushConstant(cl, _pushBytes, PushConstantBytes);
        rd.ComputeListDispatch(cl, gx, gy, 1);
    }

    private Rid BuildUniformSet(RenderingDevice rd, Rid dstHOccImg, Rid srcHOccImg, Rid dstSkyVisImg, bool bindSamplers)
    {
        Rid hOccTex = bindSamplers ? _hOccRid : _dummy1x1R16fRid;
        Rid baseDemTex = bindSamplers ? _baseDemRid : _dummy1x1R16fRid;
        var uniforms = new Godot.Collections.Array<RDUniform>
        {
            new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 0, _Ids = new Godot.Collections.Array<Rid> { dstHOccImg } },
            new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1, _Ids = new Godot.Collections.Array<Rid> { srcHOccImg } },
            new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 2, _Ids = new Godot.Collections.Array<Rid> { dstSkyVisImg } },
            new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3, _Ids = new Godot.Collections.Array<Rid> { _hOccSamplerRid, hOccTex } },
            new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4, _Ids = new Godot.Collections.Array<Rid> { _baseDemSamplerRid, baseDemTex } },
            new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 5, _Ids = new Godot.Collections.Array<Rid> { _tilePatchSsboRid } }
        };
        return rd.UniformSetCreate(uniforms, _shaderRid, 0);
    }

    private bool EnsurePipelineOnRenderThread(RenderingDevice rd)
    {
        if (_rdInitialized)
        {
            return true;
        }
        if (_rdFailed)
        {
            return false;
        }

        string source = ComputeShaderLoader.LoadGlslSource("res://sky_visibility_bake.glsl");
        if (string.IsNullOrWhiteSpace(source))
        {
            GD.PrintErr("SkyVisibilitySystem: missing compute shader res://sky_visibility_bake.glsl");
            _rdFailed = true;
            return false;
        }

        using var rdSrc = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceCompute = source
        };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(rdSrc, allowCache: true);
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
        {
            GD.PrintErr($"SkyVisibilitySystem: SPIR-V compile error in sky_visibility_bake.glsl: {spirv.CompileErrorCompute}");
            _rdFailed = true;
            return false;
        }

        _shaderRid = rd.ShaderCreateFromSpirV(spirv, "sky_visibility_bake");
        _pipeRid = rd.ComputePipelineCreate(_shaderRid);
        if (!_shaderRid.IsValid || !_pipeRid.IsValid)
        {
            GD.PrintErr("SkyVisibilitySystem: failed to create compute pipeline");
            _rdFailed = true;
            return false;
        }

        _hOccSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MipFilter = RenderingDevice.SamplerFilter.Linear,
            MaxLod = SkyVisibilityGrid.MipCount - 1,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        _baseDemSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });

        _dummy1x1R16fRid = rd.TextureCreate(
            new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16Sfloat,
                Width = 1,
                Height = 1,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.StorageBit | RenderingDevice.TextureUsageBits.SamplingBit
            },
            new RDTextureView(),
            new Godot.Collections.Array<byte[]> { new byte[2] });

        _dummy1x1Rgba8Rid = rd.TextureCreate(
            new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
                Width = 1,
                Height = 1,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.StorageBit | RenderingDevice.TextureUsageBits.SamplingBit
            },
            new RDTextureView(),
            new Godot.Collections.Array<byte[]> { new byte[4] });

        _tilePatchSsboRid = rd.StorageBufferCreate(SkyVisibilityGrid.TilePatchBytes);
        _rdInitialized = true;
        return true;
    }

    private void AllocateMapTexturesOnRenderThread(RenderingDevice rd, int fullRes)
    {
        if (_bakedGridRes == fullRes && _baseDemRid.IsValid && _hOccRid.IsValid && _skyVisRid.IsValid)
        {
            return;
        }

        FreeMapTexturesOnRenderThread(rd);

        _baseDemRid = rd.TextureCreate(
            new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16Sfloat,
                Width = (uint)fullRes,
                Height = (uint)fullRes,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanUpdateBit
            },
            new RDTextureView());

        _hOccRid = rd.TextureCreate(
            new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16Sfloat,
                Width = (uint)fullRes,
                Height = (uint)fullRes,
                Depth = 1,
                Mipmaps = SkyVisibilityGrid.MipCount,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit |
                            RenderingDevice.TextureUsageBits.StorageBit |
                            RenderingDevice.TextureUsageBits.CanCopyToBit
            },
            new RDTextureView());

        for (int m = 0; m < SkyVisibilityGrid.MipCount; m++)
        {
            _hOccMipViews[m] = rd.TextureCreateSharedFromSlice(
                new RDTextureView(),
                _hOccRid,
                0,
                (uint)m,
                1,
                RenderingDevice.TextureSliceType.Slice2D);
        }

        _skyVisRid = rd.TextureCreate(
            new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
                Width = (uint)fullRes,
                Height = (uint)fullRes,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
            },
            new RDTextureView());
    }

    private void FreeMapTexturesOnRenderThread(RenderingDevice rd)
    {
        if (_hOccTexRd is not null)
        {
            _hOccTexRd.TextureRdRid = new Rid();
        }
        if (_skyVisTexRd is not null)
        {
            _skyVisTexRd.TextureRdRid = new Rid();
        }
        for (int m = 0; m < _hOccMipViews.Length; m++)
        {
            if (_hOccMipViews[m].IsValid)
            {
                rd.FreeRid(_hOccMipViews[m]);
                _hOccMipViews[m] = new Rid();
            }
        }
        if (_baseDemRid.IsValid) { rd.FreeRid(_baseDemRid); _baseDemRid = new Rid(); }
        if (_hOccRid.IsValid) { rd.FreeRid(_hOccRid); _hOccRid = new Rid(); }
        if (_skyVisRid.IsValid) { rd.FreeRid(_skyVisRid); _skyVisRid = new Rid(); }
        _bakedGridRes = 0;
    }

    private void DisposeRdResourcesOnRenderThread()
    {
        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null)
        {
            return;
        }
        FreeMapTexturesOnRenderThread(rd);
        if (_tilePatchSsboRid.IsValid) { rd.FreeRid(_tilePatchSsboRid); _tilePatchSsboRid = new Rid(); }
        if (_dummy1x1R16fRid.IsValid) { rd.FreeRid(_dummy1x1R16fRid); _dummy1x1R16fRid = new Rid(); }
        if (_dummy1x1Rgba8Rid.IsValid) { rd.FreeRid(_dummy1x1Rgba8Rid); _dummy1x1Rgba8Rid = new Rid(); }
        if (_hOccSamplerRid.IsValid) { rd.FreeRid(_hOccSamplerRid); _hOccSamplerRid = new Rid(); }
        if (_baseDemSamplerRid.IsValid) { rd.FreeRid(_baseDemSamplerRid); _baseDemSamplerRid = new Rid(); }
        if (_pipeRid.IsValid) { rd.FreeRid(_pipeRid); _pipeRid = new Rid(); }
        if (_shaderRid.IsValid) { rd.FreeRid(_shaderRid); _shaderRid = new Rid(); }
        _rdInitialized = false;
    }

    private static ImageTexture CreateDummyRgba8Texture()
    {
        var img = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        img.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
        return ImageTexture.CreateFromImage(img);
    }

    private static ImageTexture CreateDummyR16fTexture()
    {
        var img = Image.CreateEmpty(1, 1, false, Image.Format.Rh);
        img.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
        return ImageTexture.CreateFromImage(img);
    }
}
