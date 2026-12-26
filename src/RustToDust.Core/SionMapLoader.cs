using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;

namespace RustToDust.Core
{
    public sealed record SionCgaTileMeta(
        int Tx,
        int Tz,
        string RcgaRelativePath,
        int BuildingCount,
        Vector3 Center,
        Vector3 BoundsMin,
        Vector3 BoundsMax);

    public sealed record SionTileMeta(
        int Tx,
        int Tz,
        string Lod2RelativePath,
        string Lod1RelativePath,
        string CollisionRelativePath,
        int BuildingCount,
        Vector3 Center,
        Vector3 BoundsMin,
        Vector3 BoundsMax);

    public sealed record SionMetadata(
        string Name,
        string Attribution,
        float SizeMeters,
        int TileGrid,
        float TileSizeMeters,
        int GridRes,
        float CellSizeMeters,
        float MinY,
        float MaxY,
        string SurfaceTexture,
        IReadOnlyList<SionTileMeta> Tiles,
        string DemAssetHash = "",
        string HeightmapFile = "heightmap_05m.u16z",
        float HeightmapMinY = 0f,
        float HeightmapScale = 1f,
        string SurfaceMaskTexture = "terrain_surface_mask.png",
        int BuildingTileGrid = 6,
        float BuildingTileSizeMeters = 512f,
        IReadOnlyList<SionCgaTileMeta>? CgaTiles = null,
        float OuterSizeMeters = 0f,
        int OuterGridRes = 0,
        float OuterCellSizeMeters = 0f,
        string OuterHeightmapFile = "",
        float OuterHeightmapMinY = 0f,
        float OuterHeightmapScale = 1f,
        string OuterMaskTexture = "",
        double CenterE = SionLv95Transform.DefaultCenterE,
        double CenterN = SionLv95Transform.DefaultCenterN,
        double BaseElevationM = SionLv95Transform.DefaultBaseElevationM);

    public readonly record struct SionBuildingAabb(
        string Id,
        string Name,
        string Class,
        string ArchStyle,
        int TileX,
        int TileZ,
        float CenterX,
        float CenterY,
        float CenterZ,
        float HalfX,
        float HalfY,
        float HalfZ,
        float GroundY,
        float RoofY)
    {
        public bool ContainsXz(float x, float z, float padding = 0f) =>
            MathF.Abs(x - CenterX) <= HalfX + padding &&
            MathF.Abs(z - CenterZ) <= HalfZ + padding;
    }

    public sealed class SionMapData
    {
        private const int SpatialGridRes = 64;

        private readonly ushort[] _baseDem;
        private readonly ushort[]? _outerDem;
        private readonly byte[]? _waterAlphaMask;
        private readonly SionBuildingAabb[] _buildings;
        private readonly List<int>[] _cellBuildings;
        private readonly float[] _cellMinGroundY;
        private readonly float[] _cellMaxRoofY;
        private readonly float _halfExtent;
        private readonly float _cellSize;

        internal SionMapData(
            string directoryPath,
            SionMetadata metadata,
            ushort[] baseDem,
            float baseDemMinY,
            float baseDemScale,
            SionBuildingAabb[] buildings,
            SionCityCatalog? cityCatalog = null,
            SionTreeCatalog? trees = null,
            SionStreetCatalog? streets = null,
            SionTrackCatalog? tracks = null,
            SionPropCatalog? props = null,
            ushort[]? outerDem = null,
            float outerDemMinY = 0f,
            float outerDemScale = 1f,
            string? outerMaskPath = null,
            SionCrossingCatalog? crossings = null,
            byte[]? waterAlphaMask = null,
            int surfaceMaskRes = 0,
            SionGroundCatalog? ground = null)
        {
            DirectoryPath = directoryPath;
            Metadata = metadata;
            _baseDem = baseDem;
            BaseDemMinY = baseDemMinY;
            BaseDemScale = baseDemScale;
            _outerDem = outerDem;
            OuterDemMinY = outerDemMinY;
            OuterDemScale = outerDemScale;
            OuterMaskPath = outerMaskPath;
            _waterAlphaMask = waterAlphaMask;
            SurfaceMaskRes = surfaceMaskRes;
            _buildings = buildings;
            CityCatalog = cityCatalog;
            Ground = ground ?? SionGroundCatalog.Empty;
            cityCatalog?.AttachGroundCatalog(Ground);
            cityCatalog?.AttachSharedBaseDem(baseDem, metadata.GridRes, metadata.SizeMeters, baseDemMinY, baseDemScale);
            Trees = trees ?? SionTreeCatalog.Empty;
            Streets = streets ?? SionStreetCatalog.Empty;
            Tracks = tracks ?? SionTrackCatalog.Empty;
            Props = props ?? SionPropCatalog.Empty;
            Crossings = crossings ?? SionCrossingCatalog.Empty;
            string fp = !string.IsNullOrWhiteSpace(metadata.DemAssetHash)
                ? $"sion:{metadata.DemAssetHash}"
                : $"sion:{metadata.GridRes}:{metadata.CellSizeMeters:F3}";
            if (cityCatalog is not null)
            {
                fp = $"{fp}:{cityCatalog.AssetFingerprint}";
            }
            if (Ground.PopulatedTileCount > 0 && !string.IsNullOrEmpty(Ground.AssetHash))
            {
                fp = $"{fp}:ground:{Ground.AssetHash}";
            }
            if (!string.IsNullOrEmpty(Trees.AssetHash))
            {
                fp = $"{fp}:trees:{Trees.AssetHash}";
            }
            if (!string.IsNullOrEmpty(Streets.AssetHash))
            {
                fp = $"{fp}:streets:{Streets.AssetHash}";
            }
            if (!string.IsNullOrEmpty(Tracks.AssetHash))
            {
                fp = $"{fp}:tracks:{Tracks.AssetHash}";
            }
            if (!string.IsNullOrEmpty(Props.AssetHash))
            {
                fp = $"{fp}:props:{Props.AssetHash}";
            }
            if (!string.IsNullOrEmpty(Crossings.AssetHash))
            {
                fp = $"{fp}:crossings:{Crossings.AssetHash}";
            }
            AssetFingerprint = fp;

            _halfExtent = metadata.SizeMeters * 0.5f;
            _cellSize = metadata.SizeMeters / SpatialGridRes;

            int cellCount = SpatialGridRes * SpatialGridRes;
            _cellBuildings = new List<int>[cellCount];
            _cellMinGroundY = new float[cellCount];
            _cellMaxRoofY = new float[cellCount];
            for (int i = 0; i < cellCount; i++)
            {
                _cellBuildings[i] = new List<int>(2);
                _cellMinGroundY[i] = float.PositiveInfinity;
                _cellMaxRoofY[i] = float.NegativeInfinity;
            }

            for (int bIdx = 0; bIdx < _buildings.Length; bIdx++)
            {
                ref readonly var b = ref _buildings[bIdx];
                WorldToCell(b.CenterX - b.HalfX, b.CenterZ - b.HalfZ, out int minCx, out int minCz);
                WorldToCell(b.CenterX + b.HalfX, b.CenterZ + b.HalfZ, out int maxCx, out int maxCz);
                for (int cz = minCz; cz <= maxCz; cz++)
                {
                    for (int cx = minCx; cx <= maxCx; cx++)
                    {
                        int cell = cz * SpatialGridRes + cx;
                        _cellBuildings[cell].Add(bIdx);
                        if (b.GroundY < _cellMinGroundY[cell]) _cellMinGroundY[cell] = b.GroundY;
                        if (b.RoofY > _cellMaxRoofY[cell]) _cellMaxRoofY[cell] = b.RoofY;
                    }
                }
            }
        }

        public string DirectoryPath { get; }
        public SionMetadata Metadata { get; }
        public ushort[] BaseDem => _baseDem;
        public float BaseDemMinY { get; }
        public float BaseDemScale { get; }
        public ushort[]? OuterDem => _outerDem;
        public float OuterDemMinY { get; }
        public float OuterDemScale { get; }
        public string? OuterMaskPath { get; }
        public bool HasOuterTerrain => _outerDem is not null && Metadata.OuterGridRes > 1 && Metadata.OuterSizeMeters > Metadata.SizeMeters;
        public string AssetFingerprint { get; }
        public float SampleBaseDemAtIndex(int index) => BaseDemMinY + _baseDem[index] * BaseDemScale;

        public float SampleBaseDemBilinear(float wx, float wz)
        {
            int res = Metadata.GridRes;
            if (_baseDem.Length == 0 || res <= 1 || Metadata.SizeMeters <= 1f)
            {
                return BaseDemMinY;
            }
            float step = Metadata.SizeMeters / (res - 1);
            float fx = Math.Clamp((wx + _halfExtent) / step, 0f, res - 1.0001f);
            float fz = Math.Clamp((wz + _halfExtent) / step, 0f, res - 1.0001f);
            int x0 = (int)MathF.Floor(fx);
            int z0 = (int)MathF.Floor(fz);
            int x1 = Math.Min(x0 + 1, res - 1);
            int z1 = Math.Min(z0 + 1, res - 1);
            float tx = fx - x0;
            float tz = fz - z0;
            float h00 = BaseDemMinY + _baseDem[z0 * res + x0] * BaseDemScale;
            float h10 = BaseDemMinY + _baseDem[z0 * res + x1] * BaseDemScale;
            float h01 = BaseDemMinY + _baseDem[z1 * res + x0] * BaseDemScale;
            float h11 = BaseDemMinY + _baseDem[z1 * res + x1] * BaseDemScale;
            return (h00 * (1f - tx) + h10 * tx) * (1f - tz) + (h01 * (1f - tx) + h11 * tx) * tz;
        }

        public float SampleOuterHeight(float wx, float wz)
        {
            if (_outerDem is null || Metadata.OuterGridRes <= 1 || Metadata.OuterSizeMeters <= 1f)
            {
                return 0f;
            }
            int res = Metadata.OuterGridRes;
            float half = Metadata.OuterSizeMeters * 0.5f;
            float step = Metadata.OuterSizeMeters / (res - 1);
            float fx = Math.Clamp((wx + half) / step, 0f, res - 1.0001f);
            float fz = Math.Clamp((wz + half) / step, 0f, res - 1.0001f);
            int x0 = (int)MathF.Floor(fx);
            int z0 = (int)MathF.Floor(fz);
            int x1 = Math.Min(x0 + 1, res - 1);
            int z1 = Math.Min(z0 + 1, res - 1);
            float tx = fx - x0;
            float tz = fz - z0;
            float h00 = OuterDemMinY + _outerDem[z0 * res + x0] * OuterDemScale;
            float h10 = OuterDemMinY + _outerDem[z0 * res + x1] * OuterDemScale;
            float h01 = OuterDemMinY + _outerDem[z1 * res + x0] * OuterDemScale;
            float h11 = OuterDemMinY + _outerDem[z1 * res + x1] * OuterDemScale;
            return (h00 * (1f - tx) + h10 * tx) * (1f - tz) + (h01 * (1f - tx) + h11 * tx) * tz;
        }
        public IReadOnlyList<SionBuildingAabb> Buildings => _buildings;
        public SionCityCatalog? CityCatalog { get; }
        public SionGroundCatalog Ground { get; }
        public SionTreeCatalog Trees { get; }
        public SionStreetCatalog Streets { get; }
        public SionTrackCatalog Tracks { get; }
        public SionPropCatalog Props { get; }
        public SionCrossingCatalog Crossings { get; }
        public int SurfaceMaskRes { get; }
        public byte[]? WaterAlphaMask => _waterAlphaMask;

        public bool IsWaterAt(float worldX, float worldZ, float padMeters = 0f, byte alphaThreshold = 96)
        {
            if (_waterAlphaMask is null || SurfaceMaskRes <= 1 || Metadata.SizeMeters <= 1f)
            {
                return false;
            }

            bool SampleCell(float wx, float wz)
            {
                float fx = Math.Clamp((wx + _halfExtent) / Metadata.SizeMeters * (SurfaceMaskRes - 1), 0f, SurfaceMaskRes - 1);
                float fz = Math.Clamp((wz + _halfExtent) / Metadata.SizeMeters * (SurfaceMaskRes - 1), 0f, SurfaceMaskRes - 1);
                int ix = Math.Clamp((int)MathF.Round(fx), 0, SurfaceMaskRes - 1);
                int iz = Math.Clamp((int)MathF.Round(fz), 0, SurfaceMaskRes - 1);
                return _waterAlphaMask[iz * SurfaceMaskRes + ix] >= alphaThreshold;
            }

            if (SampleCell(worldX, worldZ))
            {
                return true;
            }

            if (padMeters > 0f)
            {
                if (SampleCell(worldX + padMeters, worldZ) ||
                    SampleCell(worldX - padMeters, worldZ) ||
                    SampleCell(worldX, worldZ + padMeters) ||
                    SampleCell(worldX, worldZ - padMeters))
                {
                    return true;
                }
                if (padMeters > 1.5f)
                {
                    float halfPad = padMeters * 0.5f;
                    if (SampleCell(worldX + halfPad, worldZ) ||
                        SampleCell(worldX - halfPad, worldZ) ||
                        SampleCell(worldX, worldZ + halfPad) ||
                        SampleCell(worldX, worldZ - halfPad))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public SionMapData WithCrossings(SionCrossingCatalog? crossings) =>
            new(DirectoryPath, Metadata, _baseDem, BaseDemMinY, BaseDemScale, _buildings,
                CityCatalog, Trees, Streets, Tracks, Props,
                _outerDem, OuterDemMinY, OuterDemScale, OuterMaskPath, crossings,
                _waterAlphaMask, SurfaceMaskRes, Ground);

        public SionMapData WithWaterAlphaMask(byte[]? waterAlphaMask, int surfaceMaskRes) =>
            new(DirectoryPath, Metadata, _baseDem, BaseDemMinY, BaseDemScale, _buildings,
                CityCatalog, Trees, Streets, Tracks, Props,
                _outerDem, OuterDemMinY, OuterDemScale, OuterMaskPath, Crossings,
                waterAlphaMask, surfaceMaskRes, Ground);

        public bool IsInsideAnyBuildingXz(float x, float z, float padding = 0f)
        {
            float pad = MathF.Max(0f, padding);
            WorldToCell(x - pad, z - pad, out int minCx, out int minCz);
            WorldToCell(x + pad, z + pad, out int maxCx, out int maxCz);

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    var list = _cellBuildings[cz * SpatialGridRes + cx];
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (_buildings[list[i]].ContainsXz(x, z, pad))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        public bool TryGetBuildingAt(float x, float z, float padding, out SionBuildingAabb building)
        {
            float pad = MathF.Max(0f, padding);
            WorldToCell(x - pad, z - pad, out int minCx, out int minCz);
            WorldToCell(x + pad, z + pad, out int maxCx, out int maxCz);

            bool found = false;
            building = default;
            float bestRoofY = float.NegativeInfinity;

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    var list = _cellBuildings[cz * SpatialGridRes + cx];
                    for (int i = 0; i < list.Count; i++)
                    {
                        ref readonly var b = ref _buildings[list[i]];
                        if (b.ContainsXz(x, z, pad) && b.RoofY > bestRoofY)
                        {
                            bestRoofY = b.RoofY;
                            building = b;
                            found = true;
                        }
                    }
                }
            }
            return found;
        }

        public bool IntersectsAnyBuildingAabb(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDist)
        {
            if (_buildings.Length == 0 || maxDist <= 0f)
            {
                return false;
            }

            // Clip ray to arena XZ bounds so DDA stays strictly inside [0, SpatialGridRes - 1].
            float tMin = 0f;
            float tMax = maxDist;
            if (!SlabClip(ox, dx, -_halfExtent, _halfExtent, ref tMin, ref tMax)) return false;
            if (!SlabClip(oz, dz, -_halfExtent, _halfExtent, ref tMin, ref tMax)) return false;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            WorldToCell(sx, sz, out int cx, out int cz);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            WorldToCell(ex, ez, out int endCx, out int endCz);

            int stepX = dx > 1e-6f ? 1 : (dx < -1e-6f ? -1 : 0);
            int stepZ = dz > 1e-6f ? 1 : (dz < -1e-6f ? -1 : 0);

            float tDeltaX = stepX != 0 ? _cellSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? _cellSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBoundaryX = -_halfExtent + (cx + (stepX > 0 ? 1 : 0)) * _cellSize;
            float nextBoundaryZ = -_halfExtent + (cz + (stepZ > 0 ? 1 : 0)) * _cellSize;

            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBoundaryX - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBoundaryZ - sz) / dz) : float.PositiveInfinity;

            float curT = tMin;
            int maxSteps = SpatialGridRes * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                float nextT = MathF.Min(tMax, MathF.Min(tMaxX, tMaxZ));
                int cellIdx = cz * SpatialGridRes + cx;
                var list = _cellBuildings[cellIdx];
                if (list.Count > 0)
                {
                    float y0 = oy + dy * curT;
                    float y1 = oy + dy * nextT;
                    float segMinY = MathF.Min(y0, y1);
                    float segMaxY = MathF.Max(y0, y1);
                    if (segMaxY >= _cellMinGroundY[cellIdx] - 0.5f && segMinY <= _cellMaxRoofY[cellIdx] + 0.5f)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            ref readonly var b = ref _buildings[list[i]];
                            if (RayIntersectsBuilding(ox, oy, oz, dx, dy, dz, maxDist, in b))
                            {
                                return true;
                            }
                        }
                    }
                }

                if (cx == endCx && cz == endCz)
                {
                    break;
                }

                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    cx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    cz += stepZ;
                }

                if (cx < 0 || cx >= SpatialGridRes || cz < 0 || cz >= SpatialGridRes || curT > tMax)
                {
                    break;
                }
            }

            return false;
        }

        private void WorldToCell(float x, float z, out int cx, out int cz)
        {
            float nx = (x + _halfExtent) / _cellSize;
            float nz = (z + _halfExtent) / _cellSize;
            cx = Math.Clamp((int)MathF.Floor(nx), 0, SpatialGridRes - 1);
            cz = Math.Clamp((int)MathF.Floor(nz), 0, SpatialGridRes - 1);
        }

        private static bool RayIntersectsBuilding(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDist,
            in SionBuildingAabb b)
        {
            float tMin = 0f;
            float tMax = maxDist;
            if (!SlabClip(ox, dx, b.CenterX - b.HalfX, b.CenterX + b.HalfX, ref tMin, ref tMax)) return false;
            if (!SlabClip(oy, dy, b.GroundY, b.RoofY, ref tMin, ref tMax)) return false;
            if (!SlabClip(oz, dz, b.CenterZ - b.HalfZ, b.CenterZ + b.HalfZ, ref tMin, ref tMax)) return false;
            return tMax >= tMin;
        }

        private static bool SlabClip(float o, float d, float minB, float maxB, ref float tMin, ref float tMax)
        {
            if (MathF.Abs(d) < 1e-6f)
            {
                return o >= minB && o <= maxB;
            }
            float invD = 1f / d;
            float t1 = (minB - o) * invD;
            float t2 = (maxB - o) * invD;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = MathF.Max(tMin, t1);
            tMax = MathF.Min(tMax, t2);
            return tMax >= tMin;
        }
    }

    public static class SionMapLoader
    {
        private static readonly object CacheLock = new();
        private static readonly object LoadGate = new();
        private static readonly Dictionary<string, SionMapData> Cache = new(StringComparer.OrdinalIgnoreCase);

        public static string LocateSionDirectory() =>
            AssetPathResolver.LocateSubdirectory(
                Path.Combine("maps", "sion"),
                IsValidSionDirectory,
                "containing metadata.json and heightmap_05m.u16z");

        private static bool IsValidSionDirectory(string dir) =>
            Directory.Exists(dir) &&
            File.Exists(Path.Combine(dir, "metadata.json")) &&
            File.Exists(Path.Combine(dir, "heightmap_05m.u16z")) &&
            File.Exists(Path.Combine(dir, "buildings_manifest.json")) &&
            File.Exists(Path.Combine(dir, "buildings_cga.bin"));

        public static SionMapData Load(string? sionDirectory = null)
        {
            string root = Path.GetFullPath(sionDirectory ?? LocateSionDirectory());
            lock (CacheLock)
            {
                if (Cache.TryGetValue(root, out var cached))
                {
                    return cached;
                }
            }

            lock (LoadGate)
            {
                lock (CacheLock)
                {
                    if (Cache.TryGetValue(root, out var cached))
                    {
                        return cached;
                    }
                }

                var meta = LoadMetadata(Path.Combine(root, "metadata.json"));
                string hmFile = string.IsNullOrWhiteSpace(meta.HeightmapFile) ? "heightmap_05m.u16z" : meta.HeightmapFile;
                string hmPath = Path.Combine(root, hmFile);
                string buildingsManifestPath = Path.Combine(root, "buildings_manifest.json");
                string cgaPath = Path.Combine(root, "buildings_cga.bin");
                string treesPath = Path.Combine(root, "trees_sion.bin");
                string streetsPath = Path.Combine(root, "streets_sion.rstr");
                string groundPath = Path.Combine(root, "ground_sion.rsgd");
                string tracksPath = Path.Combine(root, "tracks_sion.rdtk");
                string propsPath = Path.Combine(root, "props_sion.rdpr");
                string crossingsPath = Path.Combine(root, "crossings_sion.json");
                string? outerHmPath = (!string.IsNullOrWhiteSpace(meta.OuterHeightmapFile) && meta.OuterGridRes > 1)
                    ? Path.Combine(root, meta.OuterHeightmapFile)
                    : null;
                string surfaceMaskName = string.IsNullOrWhiteSpace(meta.SurfaceMaskTexture)
                    ? "terrain_surface_mask.png"
                    : meta.SurfaceMaskTexture;
                string surfaceMaskPath = Path.Combine(root, surfaceMaskName);

                ushort[] baseDem = Array.Empty<ushort>();
                float demMinY = 0f;
                float demScale = 1f;
                SionBuildingAabb[] buildings = Array.Empty<SionBuildingAabb>();
                SionCityCatalog? cityCatalog = null;
                SionGroundCatalog ground = SionGroundCatalog.Empty;
                SionTreeCatalog trees = SionTreeCatalog.Empty;
                SionStreetCatalog streets = SionStreetCatalog.Empty;
                SionTrackCatalog tracks = SionTrackCatalog.Empty;
                SionPropCatalog props = SionPropCatalog.Empty;
                SionCrossingCatalog crossings = SionCrossingCatalog.Empty;
                ushort[]? outerDem = null;
                float outerDemMinY = 0f;
                float outerDemScale = 1f;
                byte[]? waterAlphaMask = null;
                int surfaceMaskRes = 0;

                Parallel.Invoke(
                    () => baseDem = LoadHeightmapU16z(hmPath, meta.GridRes, out demMinY, out demScale),
                    () => buildings = LoadBuildingsManifest(buildingsManifestPath),
                    () =>
                    {
                        if (File.Exists(cgaPath))
                        {
                            cityCatalog = SionCityCatalog.Load(root);
                        }
                    },
                    () =>
                    {
                        if (File.Exists(groundPath))
                        {
                            ground = SionGroundCatalog.LoadBinary(groundPath);
                        }
                    },
                    () =>
                    {
                        if (File.Exists(treesPath))
                        {
                            trees = SionTreeCatalog.LoadBinary(treesPath);
                        }
                    },
                    () =>
                    {
                        if (File.Exists(streetsPath))
                        {
                            streets = SionStreetCatalog.LoadBinary(streetsPath);
                        }
                    },
                    () =>
                    {
                        if (File.Exists(tracksPath))
                        {
                            tracks = SionTrackCatalog.LoadBinary(tracksPath);
                        }
                    },
                    () =>
                    {
                        if (File.Exists(propsPath))
                        {
                            props = SionPropCatalog.LoadBinary(propsPath);
                        }
                    },
                    () =>
                    {
                        if (File.Exists(crossingsPath))
                        {
                            crossings = SionCrossingCatalog.LoadJson(crossingsPath);
                        }
                    },
                    () =>
                    {
                        if (outerHmPath is not null && File.Exists(outerHmPath))
                        {
                            outerDem = LoadHeightmapU16z(outerHmPath, meta.OuterGridRes, out outerDemMinY, out outerDemScale);
                        }
                    },
                    () =>
                    {
                        if (File.Exists(surfaceMaskPath))
                        {
                            waterAlphaMask = LoadSurfaceMaskAlpha(surfaceMaskPath, out surfaceMaskRes);
                        }
                    });

                string outerMaskName = string.IsNullOrWhiteSpace(meta.OuterMaskTexture)
                    ? "terrain_outer_mask.png"
                    : meta.OuterMaskTexture;
                string candidateOuterMask = Path.Combine(root, outerMaskName);
                string? outerMaskPath = File.Exists(candidateOuterMask) ? candidateOuterMask : null;

                var data = new SionMapData(
                    root, meta, baseDem, demMinY, demScale, buildings,
                    cityCatalog, trees, streets, tracks, props,
                    outerDem, outerDemMinY, outerDemScale, outerMaskPath, crossings,
                    waterAlphaMask, surfaceMaskRes, ground);
                lock (CacheLock)
                {
                    Cache[root] = data;
                }
                return data;
            }
        }

        public static SionMetadata LoadMetadata(string path)
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var r = doc.RootElement;

            var tiles = new List<SionTileMeta>();
            if (r.TryGetProperty("tiles", out var tilesElem) && tilesElem.ValueKind == JsonValueKind.Array)
            {
                tiles.Capacity = tilesElem.GetArrayLength();
                foreach (var te in tilesElem.EnumerateArray())
                {
                    tiles.Add(new SionTileMeta(
                        Tx: te.GetProperty("tx").GetInt32(),
                        Tz: te.GetProperty("tz").GetInt32(),
                        Lod2RelativePath: te.TryGetProperty("lod2", out var l2) ? (l2.GetString() ?? "") : "",
                        Lod1RelativePath: te.TryGetProperty("lod1", out var l1) ? (l1.GetString() ?? "") : "",
                        CollisionRelativePath: te.TryGetProperty("collision", out var cl) ? (cl.GetString() ?? "") : "",
                        BuildingCount: te.GetProperty("buildingCount").GetInt32(),
                        Center: ReadVec3(te.GetProperty("center")),
                        BoundsMin: ReadVec3(te.GetProperty("boundsMin")),
                        BoundsMax: ReadVec3(te.GetProperty("boundsMax"))));
                }
            }

            var cgaTiles = new List<SionCgaTileMeta>();
            if (r.TryGetProperty("cgaTiles", out var cgaElem) && cgaElem.ValueKind == JsonValueKind.Array)
            {
                cgaTiles.Capacity = cgaElem.GetArrayLength();
                foreach (var cte in cgaElem.EnumerateArray())
                {
                    cgaTiles.Add(new SionCgaTileMeta(
                        Tx: cte.GetProperty("tx").GetInt32(),
                        Tz: cte.GetProperty("tz").GetInt32(),
                        RcgaRelativePath: cte.GetProperty("rcga").GetString() ?? "",
                        BuildingCount: cte.GetProperty("buildingCount").GetInt32(),
                        Center: ReadVec3(cte.GetProperty("center")),
                        BoundsMin: ReadVec3(cte.GetProperty("boundsMin")),
                        BoundsMax: ReadVec3(cte.GetProperty("boundsMax"))));
                }
            }

            return new SionMetadata(
                Name: r.GetProperty("name").GetString() ?? "Sion",
                Attribution: r.GetProperty("attribution").GetString() ?? "Federal Office of Topography swisstopo",
                SizeMeters: r.GetProperty("sizeMeters").GetSingle(),
                TileGrid: r.GetProperty("tileGrid").GetInt32(),
                TileSizeMeters: r.GetProperty("tileSizeMeters").GetSingle(),
                GridRes: r.GetProperty("gridRes").GetInt32(),
                CellSizeMeters: r.GetProperty("cellSizeMeters").GetSingle(),
                MinY: r.GetProperty("minY").GetSingle(),
                MaxY: r.GetProperty("maxY").GetSingle(),
                SurfaceTexture: r.GetProperty("surfaceTexture").GetString() ?? "terrain_surface.png",
                Tiles: tiles,
                DemAssetHash: r.TryGetProperty("demAssetHash", out var dh) ? (dh.GetString() ?? "") : "",
                HeightmapFile: r.TryGetProperty("heightmapFile", out var hf) ? (hf.GetString() ?? "heightmap_05m.u16z") : "heightmap_05m.u16z",
                HeightmapMinY: r.TryGetProperty("heightmapMinY", out var hmin) ? hmin.GetSingle() : 0f,
                HeightmapScale: r.TryGetProperty("heightmapScale", out var hsc) ? hsc.GetSingle() : 1f,
                SurfaceMaskTexture: r.TryGetProperty("surfaceMaskTexture", out var sm) ? (sm.GetString() ?? "terrain_surface_mask.png") : "terrain_surface_mask.png",
                BuildingTileGrid: r.TryGetProperty("buildingTileGrid", out var btg) ? btg.GetInt32() : 16,
                BuildingTileSizeMeters: r.TryGetProperty("buildingTileSizeMeters", out var bts) ? bts.GetSingle() : 192f,
                CgaTiles: cgaTiles,
                OuterSizeMeters: r.TryGetProperty("outerSizeMeters", out var osz) ? osz.GetSingle() : 0f,
                OuterGridRes: r.TryGetProperty("outerGridRes", out var ogr) ? ogr.GetInt32() : 0,
                OuterCellSizeMeters: r.TryGetProperty("outerCellSizeMeters", out var ocs) ? ocs.GetSingle() : 0f,
                OuterHeightmapFile: r.TryGetProperty("outerHeightmapFile", out var ohf) ? (ohf.GetString() ?? "") : "",
                OuterHeightmapMinY: r.TryGetProperty("outerHeightmapMinY", out var ohmin) ? ohmin.GetSingle() : 0f,
                OuterHeightmapScale: r.TryGetProperty("outerHeightmapScale", out var ohsc) ? ohsc.GetSingle() : 1f,
                OuterMaskTexture: r.TryGetProperty("outerMaskTexture", out var omt) ? (omt.GetString() ?? "") : "",
                CenterE: r.TryGetProperty("centerE", out var ce) && ce.ValueKind == JsonValueKind.Number ? ce.GetDouble() : SionLv95Transform.DefaultCenterE,
                CenterN: r.TryGetProperty("centerN", out var cn) && cn.ValueKind == JsonValueKind.Number ? cn.GetDouble() : SionLv95Transform.DefaultCenterN,
                BaseElevationM: r.TryGetProperty("baseElevationM", out var be) && be.ValueKind == JsonValueKind.Number ? be.GetDouble() : SionLv95Transform.DefaultBaseElevationM);
        }

        private static byte[] LoadSurfaceMaskAlpha(string path, out int res)
        {
            byte[] png = File.ReadAllBytes(path);
            if (png.Length < 33 ||
                png[0] != 0x89 || png[1] != (byte)'P' || png[2] != (byte)'N' || png[3] != (byte)'G' ||
                png[4] != 0x0D || png[5] != 0x0A || png[6] != 0x1A || png[7] != 0x0A)
            {
                throw new InvalidDataException($"Invalid PNG signature in '{path}'.");
            }

            int width = 0;
            int height = 0;
            byte bitDepth = 0;
            byte colorType = 0;
            using var idatStream = new MemoryStream();
            int pos = 8;
            while (pos + 12 <= png.Length)
            {
                int chunkLen = checked((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos, 4)));
                ReadOnlySpan<byte> chunkType = png.AsSpan(pos + 4, 4);
                int dataStart = pos + 8;
                if (chunkLen < 0 || dataStart + chunkLen + 4 > png.Length)
                {
                    throw new InvalidDataException($"Truncated PNG chunk in '{path}'.");
                }

                if (chunkType[0] == (byte)'I' && chunkType[1] == (byte)'H' && chunkType[2] == (byte)'D' && chunkType[3] == (byte)'R')
                {
                    if (chunkLen < 13)
                    {
                        throw new InvalidDataException($"Invalid IHDR chunk in '{path}'.");
                    }
                    width = checked((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(dataStart, 4)));
                    height = checked((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(dataStart + 4, 4)));
                    bitDepth = png[dataStart + 8];
                    colorType = png[dataStart + 9];
                    byte compression = png[dataStart + 10];
                    byte filter = png[dataStart + 11];
                    byte interlace = png[dataStart + 12];
                    if (bitDepth != 8 || colorType != 6 || compression != 0 || filter != 0 || interlace != 0)
                    {
                        throw new InvalidDataException(
                            $"Unsupported PNG format in '{path}' (bitDepth={bitDepth}, colorType={colorType}, interlace={interlace}); expected 8-bit non-interlaced RGBA.");
                    }
                }
                else if (chunkType[0] == (byte)'I' && chunkType[1] == (byte)'D' && chunkType[2] == (byte)'A' && chunkType[3] == (byte)'T')
                {
                    idatStream.Write(png, dataStart, chunkLen);
                }
                else if (chunkType[0] == (byte)'I' && chunkType[1] == (byte)'E' && chunkType[2] == (byte)'N' && chunkType[3] == (byte)'D')
                {
                    break;
                }

                pos = dataStart + chunkLen + 4;
            }

            if (width <= 0 || width != height)
            {
                throw new InvalidDataException($"Expected square surface mask PNG in '{path}', got {width}x{height}.");
            }

            res = width;
            int stride = width * 4;
            int expectedScanBytes = height * (1 + stride);
            byte[] scanlines = new byte[expectedScanBytes];
            idatStream.Position = 0;
            using (var zlib = new ZLibStream(idatStream, CompressionMode.Decompress))
            {
                int totalRead = 0;
                while (totalRead < expectedScanBytes)
                {
                    int read = zlib.Read(scanlines, totalRead, expectedScanBytes - totalRead);
                    if (read <= 0)
                    {
                        throw new InvalidDataException($"Unexpected EOF decompressing PNG IDAT in '{path}' at {totalRead}/{expectedScanBytes}.");
                    }
                    totalRead += read;
                }
            }

            byte[] curRow = new byte[stride];
            byte[] prevRow = new byte[stride];
            byte[] alpha = new byte[width * height];

            for (int y = 0; y < height; y++)
            {
                int rowOff = y * (1 + stride);
                byte filterType = scanlines[rowOff];
                ReadOnlySpan<byte> src = scanlines.AsSpan(rowOff + 1, stride);

                switch (filterType)
                {
                    case 0:
                        src.CopyTo(curRow);
                        break;
                    case 1:
                        for (int i = 0; i < stride; i++)
                        {
                            byte left = i >= 4 ? curRow[i - 4] : (byte)0;
                            curRow[i] = unchecked((byte)(src[i] + left));
                        }
                        break;
                    case 2:
                        for (int i = 0; i < stride; i++)
                        {
                            curRow[i] = unchecked((byte)(src[i] + prevRow[i]));
                        }
                        break;
                    case 3:
                        for (int i = 0; i < stride; i++)
                        {
                            byte left = i >= 4 ? curRow[i - 4] : (byte)0;
                            curRow[i] = unchecked((byte)(src[i] + ((left + prevRow[i]) >> 1)));
                        }
                        break;
                    case 4:
                        for (int i = 0; i < stride; i++)
                        {
                            byte a = i >= 4 ? curRow[i - 4] : (byte)0;
                            byte b = prevRow[i];
                            byte c = i >= 4 ? prevRow[i - 4] : (byte)0;
                            int p = a + b - c;
                            int pa = Math.Abs(p - a);
                            int pb = Math.Abs(p - b);
                            int pc = Math.Abs(p - c);
                            byte pr = (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
                            curRow[i] = unchecked((byte)(src[i] + pr));
                        }
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported PNG filter type {filterType} at row {y} in '{path}'.");
                }

                int alphaBase = y * width;
                for (int x = 0; x < width; x++)
                {
                    alpha[alphaBase + x] = curRow[x * 4 + 3];
                }
                (prevRow, curRow) = (curRow, prevRow);
            }

            return alpha;
        }

        private static ushort[] LoadHeightmapU16z(string path, int expectedGridRes, out float minY, out float scale)
        {
            byte[] fileBytes = File.ReadAllBytes(path);
            if (fileBytes.Length < 24)
            {
                throw new InvalidDataException($"Heightmap file '{path}' too small ({fileBytes.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = fileBytes.AsSpan(0, 24);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'D' || hdr[2] != (byte)'H' || hdr[3] != (byte)'M')
            {
                throw new InvalidDataException($"Invalid RDHM magic in '{path}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 2)
            {
                throw new InvalidDataException($"Unsupported RDHM version {version} in '{path}'.");
            }

            int gridRes = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4)));
            if (gridRes != expectedGridRes)
            {
                throw new InvalidDataException($"RDHM gridRes mismatch in '{path}': header={gridRes}, metadata={expectedGridRes}.");
            }

            minY = BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(12, 4));
            scale = BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(16, 4));
            int rawByteCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4)));
            int expectedSamples = gridRes * gridRes;
            if (rawByteCount != expectedSamples * 2)
            {
                throw new InvalidDataException($"RDHM rawByteCount mismatch in '{path}': {rawByteCount} != {expectedSamples * 2}.");
            }

            byte[] raw = new byte[rawByteCount];
            using (var ms = new MemoryStream(fileBytes, 24, fileBytes.Length - 24, writable: false))
            using (var zlib = new ZLibStream(ms, CompressionMode.Decompress))
            {
                int totalRead = 0;
                while (totalRead < rawByteCount)
                {
                    int read = zlib.Read(raw, totalRead, rawByteCount - totalRead);
                    if (read <= 0)
                    {
                        throw new InvalidDataException($"Unexpected EOF decompressing RDHM payload in '{path}' at {totalRead}/{rawByteCount}.");
                    }
                    totalRead += read;
                }
            }

            var heights = new ushort[expectedSamples];
            ReadOnlySpan<byte> span = raw;
            for (int r = 0; r < gridRes; r++)
            {
                int rowStart = r * gridRes;
                ushort pred = r > 0 ? heights[(r - 1) * gridRes] : (ushort)0;
                for (int c = 0; c < gridRes; c++)
                {
                    int idx = rowStart + c;
                    ushort zz = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(idx * 2, 2));
                    short d = unchecked((short)((zz >> 1) ^ -(zz & 1)));
                    ushort val = unchecked((ushort)(pred + d));
                    heights[idx] = val;
                    pred = val;
                }
            }
            return heights;
        }

        private static SionBuildingAabb[] LoadBuildingsManifest(string path)
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var arr = doc.RootElement.GetProperty("buildings");
            var result = new SionBuildingAabb[arr.GetArrayLength()];
            int idx = 0;
            foreach (var b in arr.EnumerateArray())
            {
                var tile = b.GetProperty("tile");
                var center = b.GetProperty("center");
                var size = b.GetProperty("size");

                result[idx++] = new SionBuildingAabb(
                    Id: b.GetProperty("id").GetString() ?? "",
                    Name: b.GetProperty("name").GetString() ?? "",
                    Class: b.GetProperty("class").GetString() ?? "",
                    ArchStyle: b.GetProperty("archStyle").GetString() ?? "",
                    TileX: tile[0].GetInt32(),
                    TileZ: tile[1].GetInt32(),
                    CenterX: center[0].GetSingle(),
                    CenterY: center[1].GetSingle(),
                    CenterZ: center[2].GetSingle(),
                    HalfX: size[0].GetSingle() * 0.5f,
                    HalfY: size[1].GetSingle() * 0.5f,
                    HalfZ: size[2].GetSingle() * 0.5f,
                    GroundY: b.GetProperty("groundY").GetSingle(),
                    RoofY: b.GetProperty("roofY").GetSingle());
            }
            return result;
        }

        private static Vector3 ReadVec3(JsonElement arr) =>
            new(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle());
    }
}
