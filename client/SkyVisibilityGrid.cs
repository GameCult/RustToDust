using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Pure C# 2.5D heightfield (<c>H_occ</c>) rasterizer &amp; dirty-tile collapse tracker for
/// <see cref="SkyVisibilitySystem"/> (no Godot runtime dependency so unit tests run directly).
/// </summary>
public sealed class SkyVisibilityGrid
{
    public const float TexelSizeMeters = 2.0f;
    public const float SionMapSizeMeters = 3072.0f;
    public const int SionGridRes = 1536;
    public const int SionTileGrid = SionCityCatalog.TileGrid; // 16
    public const int SionTileTexels = 96; // 192m / 2m
    public const float DesertMapSizeMeters = TerrainField.ArenaSize; // 3072m
    public const int DesertGridRes = 1536;
    public const int DesertTileGrid = TerrainField.DesertTileGridCount; // 16
    public const int MipCount = 6;
    public const float HorizonRadiusMeters = 80.0f;
    public const int HorizonHaloTexels = 40; // 80m / 2m
    public const int TilePatchTexels = SionTileTexels * SionTileTexels; // 9216
    public const int TilePatchBytes = TilePatchTexels * 2; // 18432 (18 KiB)

    private readonly int[] _syncedTileColVersions = new int[SionCityCatalog.TileCount];
    private readonly bool[] _dirtyTileQueued = new bool[SionCityCatalog.TileCount];
    private readonly Queue<int> _dirtyTileQueue = new();
    private SionCityDestructionState? _boundDestruction;

    public ArenaMapKind MapKind { get; private set; } = ArenaMapKind.Sion;
    public int GridRes { get; private set; } = SionGridRes;
    public int TileGrid { get; private set; } = SionTileGrid;
    public float MapSizeMeters { get; private set; } = SionMapSizeMeters;
    public float HalfMapSizeMeters { get; private set; } = SionMapSizeMeters * 0.5f;
    public Half[] BaseTerrainHeights { get; private set; } = Array.Empty<Half>();
    public Half[] HOccHeights { get; private set; } = Array.Empty<Half>();
    public int LastColVersion { get; private set; }
    public int QueuedDirtyTileCount => _dirtyTileQueue.Count;

    public void RebuildForMap(
        ArenaMapKind mapKind,
        TerrainField terrain,
        SionCityCatalog? cityCatalog,
        SionCityDestructionState? destruction,
        IReadOnlyList<ArenaBoxSpec>? arenaCoverBoxes)
    {
        ArgumentNullException.ThrowIfNull(terrain);

        MapKind = mapKind;
        if (mapKind == ArenaMapKind.Sion)
        {
            GridRes = SionGridRes;
            TileGrid = SionTileGrid;
            MapSizeMeters = SionMapSizeMeters;
        }
        else
        {
            GridRes = DesertGridRes;
            TileGrid = DesertTileGrid;
            MapSizeMeters = DesertMapSizeMeters;
        }
        HalfMapSizeMeters = MapSizeMeters * 0.5f;

        int total = GridRes * GridRes;
        BaseTerrainHeights = new Half[total];
        if (HOccHeights.Length != total)
        {
            HOccHeights = new Half[total];
        }

        _dirtyTileQueue.Clear();
        Array.Clear(_dirtyTileQueued);

        float half = HalfMapSizeMeters;
        int res = GridRes;
        Half[] baseHeights = BaseTerrainHeights;
        Parallel.For(0, res, pz =>
        {
            float wz = -half + (pz + 0.5f) * TexelSizeMeters;
            int row = pz * res;
            for (int px = 0; px < res; px++)
            {
                float wx = -half + (px + 0.5f) * TexelSizeMeters;
                baseHeights[row + px] = (Half)terrain.SampleBaseHeight(wx, wz);
            }
        });

        Array.Copy(BaseTerrainHeights, HOccHeights, total);

        if (mapKind == ArenaMapKind.Sion && cityCatalog is not null)
        {
            Parallel.For(0, SionTileGrid * SionTileGrid, tileIdx =>
            {
                int tz = tileIdx / SionTileGrid;
                int tx = tileIdx % SionTileGrid;
                RasterizeSionTileBuildingsOnly(tx, tz, cityCatalog, destruction);
            });

            _boundDestruction = destruction;
            if (destruction is not null)
            {
                Array.Copy(destruction.TileColVersions, _syncedTileColVersions, SionCityCatalog.TileCount);
                LastColVersion = destruction.ColVersion;
            }
            else
            {
                Array.Clear(_syncedTileColVersions);
                LastColVersion = 0;
            }
        }
        else
        {
            _boundDestruction = null;
            Array.Clear(_syncedTileColVersions);
            LastColVersion = 0;
            if (arenaCoverBoxes is not null)
            {
                RasterizeDesertCoverBoxes(arenaCoverBoxes);
            }
        }
    }

    public bool CollectDirtyTiles(SionCityCatalog? catalog, SionCityDestructionState? destruction)
    {
        if (MapKind != ArenaMapKind.Sion || catalog is null || destruction is null)
        {
            return false;
        }
        bool destructionRefChanged = !ReferenceEquals(_boundDestruction, destruction);
        if (!destructionRefChanged && destruction.ColVersion == LastColVersion)
        {
            return _dirtyTileQueue.Count > 0;
        }

        int[] liveVersions = destruction.TileColVersions;
        for (int tileIdx = 0; tileIdx < SionCityCatalog.TileCount; tileIdx++)
        {
            int live = liveVersions[tileIdx];
            int prev = _syncedTileColVersions[tileIdx];
            if (!destructionRefChanged && live == prev)
            {
                continue;
            }
            if (destructionRefChanged && live == 0 && prev == 0)
            {
                continue;
            }
            _syncedTileColVersions[tileIdx] = live;
            EnqueueTile(tileIdx);

            // If any building registered to this tile extends across a 192m tile boundary,
            // also enqueue the overlapped neighbor tile(s) so perimeter cells refresh cleanly.
            int tx = tileIdx % SionTileGrid;
            int tz = tileIdx / SionTileGrid;
            var bIds = catalog.GetBuildingIdsForTile(tx, tz);
            for (int i = 0; i < bIds.Count; i++)
            {
                var b = catalog.Buildings[bIds[i]];
                int minTx = Math.Clamp((int)MathF.Floor((b.BoundsMin.X + SionMapSizeMeters * 0.5f) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
                int maxTx = Math.Clamp((int)MathF.Floor((b.BoundsMax.X + SionMapSizeMeters * 0.5f) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
                int minTz = Math.Clamp((int)MathF.Floor((b.BoundsMin.Z + SionMapSizeMeters * 0.5f) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
                int maxTz = Math.Clamp((int)MathF.Floor((b.BoundsMax.Z + SionMapSizeMeters * 0.5f) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
                for (int nz = minTz; nz <= maxTz; nz++)
                {
                    for (int nx = minTx; nx <= maxTx; nx++)
                    {
                        EnqueueTile(nz * SionTileGrid + nx);
                    }
                }
            }
        }

        _boundDestruction = destruction;
        LastColVersion = destruction.ColVersion;
        return _dirtyTileQueue.Count > 0;
    }

    public bool DequeueAndRasterizeNextDirtyTile(
        SionCityCatalog catalog,
        SionCityDestructionState destruction,
        Span<byte> patch18KiBOut,
        out int tx,
        out int tz)
    {
        if (patch18KiBOut.Length < TilePatchBytes)
        {
            throw new ArgumentException($"Patch buffer must be at least {TilePatchBytes} bytes.", nameof(patch18KiBOut));
        }
        if (_dirtyTileQueue.Count == 0)
        {
            tx = 0;
            tz = 0;
            return false;
        }

        int tileIdx = _dirtyTileQueue.Dequeue();
        _dirtyTileQueued[tileIdx] = false;
        tx = tileIdx % SionTileGrid;
        tz = tileIdx / SionTileGrid;

        RasterizeSionTile(tx, tz, catalog, destruction);
        PackTilePatchBytes(tx, tz, patch18KiBOut);
        return true;
    }

    public bool TryDequeueDirtyTileSnapshot(
        SionCityCatalog catalog,
        SionCityDestructionState destruction,
        out int tx,
        out int tz,
        out Dictionary<ushort, ulong>? collapsedMasksSnapshot)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(destruction);
        if (_dirtyTileQueue.Count == 0)
        {
            tx = 0;
            tz = 0;
            collapsedMasksSnapshot = null;
            return false;
        }

        int tileIdx = _dirtyTileQueue.Dequeue();
        _dirtyTileQueued[tileIdx] = false;
        tx = tileIdx % SionTileGrid;
        tz = tileIdx / SionTileGrid;

        float half = HalfMapSizeMeters;
        float tileMinX = -half + tx * SionCityCatalog.TileSizeMeters;
        float tileMaxX = tileMinX + SionCityCatalog.TileSizeMeters;
        float tileMinZ = -half + tz * SionCityCatalog.TileSizeMeters;
        float tileMaxZ = tileMinZ + SionCityCatalog.TileSizeMeters;

        int nMinTx = Math.Max(0, tx - 1);
        int nMaxTx = Math.Min(SionTileGrid - 1, tx + 1);
        int nMinTz = Math.Max(0, tz - 1);
        int nMaxTz = Math.Min(SionTileGrid - 1, tz + 1);

        Dictionary<ushort, ulong>? masks = null;
        var buildings = catalog.Buildings;
        for (int ntz = nMinTz; ntz <= nMaxTz; ntz++)
        {
            for (int ntx = nMinTx; ntx <= nMaxTx; ntx++)
            {
                var ids = catalog.GetBuildingIdsForTile(ntx, ntz);
                for (int i = 0; i < ids.Count; i++)
                {
                    int bIdInt = ids[i];
                    ushort bId = (ushort)bIdInt;
                    ulong mask = destruction.GetCollapsedMask(bId);
                    if (mask == 0UL)
                    {
                        continue;
                    }
                    var b = buildings[bIdInt];
                    if (b.BoundsMax.X < tileMinX || b.BoundsMin.X > tileMaxX ||
                        b.BoundsMax.Z < tileMinZ || b.BoundsMin.Z > tileMaxZ)
                    {
                        continue;
                    }
                    masks ??= new Dictionary<ushort, ulong>();
                    masks[bId] = mask;
                }
            }
        }

        collapsedMasksSnapshot = masks;
        return true;
    }

    public void RasterizeSionTilePatchWithSnapshot(
        int tx,
        int tz,
        SionCityCatalog catalog,
        IReadOnlyDictionary<ushort, ulong>? collapsedMasksSnapshot,
        Half[] scratch96x96,
        Span<byte> patch18KiBOut) =>
        RasterizeSionTilePatchWithSnapshot(
            tx, tz, BaseTerrainHeights, HalfMapSizeMeters, GridRes,
            catalog, collapsedMasksSnapshot, scratch96x96, patch18KiBOut);

    public static void RasterizeSionTilePatchWithSnapshot(
        int tx,
        int tz,
        Half[] baseTerrainHeights,
        float halfMapSizeMeters,
        int gridRes,
        SionCityCatalog catalog,
        IReadOnlyDictionary<ushort, ulong>? collapsedMasksSnapshot,
        Half[] scratch96x96,
        Span<byte> patch18KiBOut)
    {
        ArgumentNullException.ThrowIfNull(baseTerrainHeights);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(scratch96x96);
        if (scratch96x96.Length < TilePatchTexels)
        {
            throw new ArgumentException($"Scratch buffer must be at least {TilePatchTexels} Half elements.", nameof(scratch96x96));
        }
        if (patch18KiBOut.Length < TilePatchBytes)
        {
            throw new ArgumentException($"Patch buffer must be at least {TilePatchBytes} bytes.", nameof(patch18KiBOut));
        }

        int tilePxMin = tx * SionTileTexels;
        int tilePzMin = tz * SionTileTexels;
        for (int lz = 0; lz < SionTileTexels; lz++)
        {
            int rowOff = (tilePzMin + lz) * gridRes + tilePxMin;
            Array.Copy(baseTerrainHeights, rowOff, scratch96x96, lz * SionTileTexels, SionTileTexels);
        }

        RasterizeSionTileBuildingsCore(
            tx, tz, halfMapSizeMeters, gridRes,
            catalog, destruction: null, collapsedMasksSnapshot,
            scratch96x96, SionTileTexels, tilePxMin, tilePzMin);

        MemoryMarshal.AsBytes(scratch96x96.AsSpan(0, TilePatchTexels)).CopyTo(patch18KiBOut);
    }

    public void ApplyTilePatchToHOcc(int tx, int tz, ReadOnlySpan<byte> patch18KiB)
    {
        if (patch18KiB.Length < TilePatchBytes)
        {
            throw new ArgumentException($"Patch buffer must be at least {TilePatchBytes} bytes.", nameof(patch18KiB));
        }
        int tilePxMin = tx * SionTileTexels;
        int tilePzMin = tz * SionTileTexels;
        const int rowBytes = SionTileTexels * 2;
        int srcByteOffset = 0;
        for (int lz = 0; lz < SionTileTexels; lz++)
        {
            int rowOff = (tilePzMin + lz) * GridRes + tilePxMin;
            Span<Half> dstRow = HOccHeights.AsSpan(rowOff, SionTileTexels);
            MemoryMarshal.Cast<byte, Half>(patch18KiB.Slice(srcByteOffset, rowBytes)).CopyTo(dstRow);
            srcByteOffset += rowBytes;
        }
    }

    public void RasterizeSionTile(int tx, int tz, SionCityCatalog catalog, SionCityDestructionState? destruction)
    {
        int tilePxMin = tx * SionTileTexels;
        int tilePzMin = tz * SionTileTexels;
        for (int lz = 0; lz < SionTileTexels; lz++)
        {
            int rowOff = (tilePzMin + lz) * GridRes + tilePxMin;
            Array.Copy(BaseTerrainHeights, rowOff, HOccHeights, rowOff, SionTileTexels);
        }
        RasterizeSionTileBuildingsOnly(tx, tz, catalog, destruction);
    }

    public void PackTilePatchBytes(int tx, int tz, Span<byte> patch18KiBOut)
    {
        int tilePxMin = tx * SionTileTexels;
        int tilePzMin = tz * SionTileTexels;
        int dstByteOffset = 0;
        const int rowBytes = SionTileTexels * 2;
        for (int lz = 0; lz < SionTileTexels; lz++)
        {
            int rowOff = (tilePzMin + lz) * GridRes + tilePxMin;
            ReadOnlySpan<Half> rowSpan = HOccHeights.AsSpan(rowOff, SionTileTexels);
            MemoryMarshal.AsBytes(rowSpan).CopyTo(patch18KiBOut.Slice(dstByteOffset, rowBytes));
            dstByteOffset += rowBytes;
        }
    }

    public byte[] CopyBaseDemBytes()
    {
        byte[] bytes = new byte[BaseTerrainHeights.Length * 2];
        MemoryMarshal.AsBytes(BaseTerrainHeights.AsSpan()).CopyTo(bytes);
        return bytes;
    }

    public byte[] CopyHOccBytes()
    {
        byte[] bytes = new byte[HOccHeights.Length * 2];
        MemoryMarshal.AsBytes(HOccHeights.AsSpan()).CopyTo(bytes);
        return bytes;
    }

    public float SampleHOccAtWorld(float wx, float wz)
    {
        int px = Math.Clamp((int)MathF.Floor((wx + HalfMapSizeMeters) / TexelSizeMeters), 0, GridRes - 1);
        int pz = Math.Clamp((int)MathF.Floor((wz + HalfMapSizeMeters) / TexelSizeMeters), 0, GridRes - 1);
        return (float)HOccHeights[pz * GridRes + px];
    }

    public static void ComputeDirtyMipRect(int tx, int tz, int mipLevel, int fullRes, out int minX, out int minZ, out int width, out int height)
    {
        int dstSize = Math.Max(1, fullRes >> mipLevel);
        int shift = mipLevel;
        int px0 = tx * SionTileTexels;
        int pz0 = tz * SionTileTexels;
        int px1 = px0 + SionTileTexels;
        int pz1 = pz0 + SionTileTexels;
        int round = (1 << shift) - 1;
        minX = Math.Clamp(px0 >> shift, 0, dstSize - 1);
        minZ = Math.Clamp(pz0 >> shift, 0, dstSize - 1);
        int maxX = Math.Clamp((px1 + round) >> shift, minX + 1, dstSize);
        int maxZ = Math.Clamp((pz1 + round) >> shift, minZ + 1, dstSize);
        width = maxX - minX;
        height = maxZ - minZ;
    }

    public static void ComputeDirtyHorizonRect(int tx, int tz, int fullRes, out int minX, out int minZ, out int width, out int height)
    {
        int px0 = tx * SionTileTexels;
        int pz0 = tz * SionTileTexels;
        minX = Math.Max(0, px0 - HorizonHaloTexels);
        minZ = Math.Max(0, pz0 - HorizonHaloTexels);
        int maxX = Math.Min(fullRes, px0 + SionTileTexels + HorizonHaloTexels);
        int maxZ = Math.Min(fullRes, pz0 + SionTileTexels + HorizonHaloTexels);
        width = maxX - minX;
        height = maxZ - minZ;
    }

    private void EnqueueTile(int tileIdx)
    {
        if (!_dirtyTileQueued[tileIdx])
        {
            _dirtyTileQueued[tileIdx] = true;
            _dirtyTileQueue.Enqueue(tileIdx);
        }
    }

    private void RasterizeSionTileBuildingsOnly(int tx, int tz, SionCityCatalog catalog, SionCityDestructionState? destruction) =>
        RasterizeSionTileBuildingsCore(
            tx, tz, HalfMapSizeMeters, GridRes,
            catalog, destruction, collapsedMasksSnapshot: null,
            HOccHeights, GridRes, targetBasePx: 0, targetBasePz: 0);

    private static void RasterizeSionTileBuildingsCore(
        int tx,
        int tz,
        float half,
        int gridRes,
        SionCityCatalog catalog,
        SionCityDestructionState? destruction,
        IReadOnlyDictionary<ushort, ulong>? collapsedMasksSnapshot,
        Half[] targetBuffer,
        int targetStride,
        int targetBasePx,
        int targetBasePz)
    {
        int tilePxMin = tx * SionTileTexels;
        int tilePzMin = tz * SionTileTexels;
        int tilePxMax = tilePxMin + SionTileTexels - 1;
        int tilePzMax = tilePzMin + SionTileTexels - 1;
        float tileMinX = -half + tx * SionCityCatalog.TileSizeMeters;
        float tileMaxX = tileMinX + SionCityCatalog.TileSizeMeters;
        float tileMinZ = -half + tz * SionCityCatalog.TileSizeMeters;
        float tileMaxZ = tileMinZ + SionCityCatalog.TileSizeMeters;

        int nMinTx = Math.Max(0, tx - 1);
        int nMaxTx = Math.Min(SionTileGrid - 1, tx + 1);
        int nMinTz = Math.Max(0, tz - 1);
        int nMaxTz = Math.Min(SionTileGrid - 1, tz + 1);

        var buildings = catalog.Buildings;
        for (int ntz = nMinTz; ntz <= nMaxTz; ntz++)
        {
            for (int ntx = nMinTx; ntx <= nMaxTx; ntx++)
            {
                var ids = catalog.GetBuildingIdsForTile(ntx, ntz);
                for (int i = 0; i < ids.Count; i++)
                {
                    int bIdInt = ids[i];
                    ushort bId = (ushort)bIdInt;
                    var b = buildings[bIdInt];
                    ulong snapCollapsedMask = 0UL;
                    if (destruction is not null)
                    {
                        if (destruction.IsBuildingFullyCollapsed(bId))
                        {
                            continue;
                        }
                    }
                    else if (collapsedMasksSnapshot is not null && collapsedMasksSnapshot.TryGetValue(bId, out snapCollapsedMask))
                    {
                        ulong allMask = b.ZoneCount >= 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                        if ((snapCollapsedMask & allMask) == allMask)
                        {
                            continue;
                        }
                    }

                    if (b.Name.StartsWith("SBB Catenary", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (b.BoundsMax.X < tileMinX || b.BoundsMin.X > tileMaxX ||
                        b.BoundsMax.Z < tileMinZ || b.BoundsMin.Z > tileMaxZ)
                    {
                        continue;
                    }

                    var zones = catalog.GetZonesForBuilding(bId);
                    for (int z = 0; z < zones.Length; z++)
                    {
                        if (destruction is not null)
                        {
                            if (destruction.IsZoneCollapsed(bId, z))
                            {
                                continue;
                            }
                        }
                        else if ((uint)z < 64u && (snapCollapsedMask & (1UL << z)) != 0UL)
                        {
                            continue;
                        }

                        ref readonly var zm = ref zones[z];
                        if (zm.IsElevatedSpan)
                        {
                            continue;
                        }
                        if (zm.BoundsMax.X < tileMinX || zm.BoundsMin.X > tileMaxX ||
                            zm.BoundsMax.Z < tileMinZ || zm.BoundsMin.Z > tileMaxZ)
                        {
                            continue;
                        }

                        int px0 = Math.Clamp((int)MathF.Floor((zm.BoundsMin.X + half) / TexelSizeMeters), tilePxMin, tilePxMax);
                        int px1 = Math.Clamp((int)MathF.Floor((zm.BoundsMax.X + half) / TexelSizeMeters), tilePxMin, tilePxMax);
                        int pz0 = Math.Clamp((int)MathF.Floor((zm.BoundsMin.Z + half) / TexelSizeMeters), tilePzMin, tilePzMax);
                        int pz1 = Math.Clamp((int)MathF.Floor((zm.BoundsMax.Z + half) / TexelSizeMeters), tilePzMin, tilePzMax);

                        float topY = zm.BoundsMax.Y;
                        for (int pz = pz0; pz <= pz1; pz++)
                        {
                            float wz = -half + (pz + 0.5f) * TexelSizeMeters;
                            int row = (pz - targetBasePz) * targetStride;
                            for (int px = px0; px <= px1; px++)
                            {
                                int idx = row + (px - targetBasePx);
                                float curHOcc = (float)targetBuffer[idx];
                                if (topY <= curHOcc)
                                {
                                    continue;
                                }
                                float wx = -half + (px + 0.5f) * TexelSizeMeters;
                                if (!catalog.IsPointInsideIntactBuildingFootprintOrInteriorXz(bId, wx, wz))
                                {
                                    continue;
                                }
                                targetBuffer[idx] = (Half)topY;
                            }
                        }
                    }
                }
            }
        }
    }

    private void RasterizeDesertCoverBoxes(IReadOnlyList<ArenaBoxSpec> boxes)
    {
        float half = HalfMapSizeMeters;
        int maxIdx = GridRes - 1;
        for (int i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i];
            float minX = b.X - b.HalfX;
            float maxX = b.X + b.HalfX;
            float minZ = b.Z - b.HalfZ;
            float maxZ = b.Z + b.HalfZ;
            float topY = b.Y + b.HalfY;

            int px0 = Math.Clamp((int)MathF.Floor((minX + half) / TexelSizeMeters), 0, maxIdx);
            int px1 = Math.Clamp((int)MathF.Floor((maxX + half) / TexelSizeMeters), 0, maxIdx);
            int pz0 = Math.Clamp((int)MathF.Floor((minZ + half) / TexelSizeMeters), 0, maxIdx);
            int pz1 = Math.Clamp((int)MathF.Floor((maxZ + half) / TexelSizeMeters), 0, maxIdx);

            for (int pz = pz0; pz <= pz1; pz++)
            {
                float wz = -half + (pz + 0.5f) * TexelSizeMeters;
                if (wz < minZ || wz > maxZ)
                {
                    continue;
                }
                int row = pz * GridRes;
                for (int px = px0; px <= px1; px++)
                {
                    float wx = -half + (px + 0.5f) * TexelSizeMeters;
                    if (wx < minX || wx > maxX)
                    {
                        continue;
                    }
                    int idx = row + px;
                    if (topY > (float)HOccHeights[idx])
                    {
                        HOccHeights[idx] = (Half)topY;
                    }
                }
            }
        }
    }
}
