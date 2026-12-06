using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

namespace RustToDust.Core
{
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
        float BuildingTileSizeMeters = 512f);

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

    public sealed class SionCollisionMesh
    {
        public SionCollisionMesh(int tx, int tz, Vector3[] vertices, int[] indices, Vector3 boundsMin, Vector3 boundsMax)
        {
            Tx = tx;
            Tz = tz;
            Vertices = vertices;
            Indices = indices;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
        }

        public int Tx { get; }
        public int Tz { get; }
        public Vector3[] Vertices { get; }
        public int[] Indices { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }
    }

    public sealed class SionMapData
    {
        private const int SpatialGridRes = 64;

        private readonly ushort[] _baseDem;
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
            SionCollisionMesh[] collisionMeshes,
            SionCityCatalog? cityCatalog = null,
            SionTreeCatalog? trees = null)
        {
            DirectoryPath = directoryPath;
            Metadata = metadata;
            _baseDem = baseDem;
            BaseDemMinY = baseDemMinY;
            BaseDemScale = baseDemScale;
            _buildings = buildings;
            CollisionMeshes = collisionMeshes;
            CityCatalog = cityCatalog;
            Trees = trees ?? SionTreeCatalog.Empty;
            string fp = !string.IsNullOrWhiteSpace(metadata.DemAssetHash)
                ? $"sion:{metadata.DemAssetHash}"
                : $"sion:{metadata.GridRes}:{metadata.CellSizeMeters:F3}";
            if (cityCatalog is not null)
            {
                fp = $"{fp}:{cityCatalog.AssetFingerprint}";
            }
            if (!string.IsNullOrEmpty(Trees.AssetHash))
            {
                fp = $"{fp}:trees:{Trees.AssetHash}";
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
        public string AssetFingerprint { get; }
        public float SampleBaseDemAtIndex(int index) => BaseDemMinY + _baseDem[index] * BaseDemScale;
        public IReadOnlyList<SionBuildingAabb> Buildings => _buildings;
        public IReadOnlyList<SionCollisionMesh> CollisionMeshes { get; }
        public SionCityCatalog? CityCatalog { get; }
        public SionTreeCatalog Trees { get; }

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
            File.Exists(Path.Combine(dir, "buildings_manifest.json"));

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

            var meta = LoadMetadata(Path.Combine(root, "metadata.json"));
            string hmFile = string.IsNullOrWhiteSpace(meta.HeightmapFile) ? "heightmap_05m.u16z" : meta.HeightmapFile;
            ushort[] baseDem = LoadHeightmapU16z(
                Path.Combine(root, hmFile),
                meta.GridRes,
                out float demMinY,
                out float demScale);
            SionBuildingAabb[] buildings = LoadBuildingsManifest(Path.Combine(root, "buildings_manifest.json"));
            var colMeshes = new SionCollisionMesh[meta.Tiles.Count];
            for (int i = 0; i < meta.Tiles.Count; i++)
            {
                var t = meta.Tiles[i];
                string colPath = Path.Combine(root, t.CollisionRelativePath.Replace('/', Path.DirectorySeparatorChar));
                colMeshes[i] = LoadRcolFile(colPath, t.Tx, t.Tz);
            }

            SionCityCatalog? cityCatalog = File.Exists(Path.Combine(root, "buildings_cga.bin"))
                ? SionCityCatalog.Load(root)
                : null;

            string treesPath = Path.Combine(root, "trees_sion.bin");
            SionTreeCatalog trees = File.Exists(treesPath)
                ? SionTreeCatalog.LoadBinary(treesPath)
                : SionTreeCatalog.Empty;

            var data = new SionMapData(root, meta, baseDem, demMinY, demScale, buildings, colMeshes, cityCatalog, trees);
            lock (CacheLock)
            {
                Cache[root] = data;
            }
            return data;
        }

        private static SionMetadata LoadMetadata(string path)
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var r = doc.RootElement;

            var tilesElem = r.GetProperty("tiles");
            var tiles = new List<SionTileMeta>(tilesElem.GetArrayLength());
            foreach (var te in tilesElem.EnumerateArray())
            {
                tiles.Add(new SionTileMeta(
                    Tx: te.GetProperty("tx").GetInt32(),
                    Tz: te.GetProperty("tz").GetInt32(),
                    Lod2RelativePath: te.GetProperty("lod2").GetString() ?? "",
                    Lod1RelativePath: te.GetProperty("lod1").GetString() ?? "",
                    CollisionRelativePath: te.GetProperty("collision").GetString() ?? "",
                    BuildingCount: te.GetProperty("buildingCount").GetInt32(),
                    Center: ReadVec3(te.GetProperty("center")),
                    BoundsMin: ReadVec3(te.GetProperty("boundsMin")),
                    BoundsMax: ReadVec3(te.GetProperty("boundsMax"))));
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
                BuildingTileGrid: r.TryGetProperty("buildingTileGrid", out var btg) ? btg.GetInt32() : 6,
                BuildingTileSizeMeters: r.TryGetProperty("buildingTileSizeMeters", out var bts) ? bts.GetSingle() : 512f);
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

        public static SionCollisionMesh LoadRcolFile(string path, int expectedTx = -1, int expectedTz = -1)
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length < 48)
            {
                throw new InvalidDataException($"RCOL file '{path}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> s = raw;
            if (s[0] != (byte)'R' || s[1] != (byte)'C' || s[2] != (byte)'O' || s[3] != (byte)'L')
            {
                throw new InvalidDataException($"Invalid RCOL magic in '{path}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RCOL version {version} in '{path}'.");
            }

            int tx = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(8, 4));
            int tz = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(12, 4));
            if ((expectedTx >= 0 && tx != expectedTx) || (expectedTz >= 0 && tz != expectedTz))
            {
                throw new InvalidDataException($"RCOL tile mismatch in '{path}': header=({tx},{tz}), expected=({expectedTx},{expectedTz}).");
            }

            int vertexCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(16, 4)));
            int indexCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(20, 4)));
            if (vertexCount < 3 || indexCount < 3 || indexCount % 3 != 0)
            {
                throw new InvalidDataException($"Invalid RCOL counts in '{path}': verts={vertexCount}, indices={indexCount}.");
            }

            var bmin = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(24, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(28, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(32, 4)));
            var bmax = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(36, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(40, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(44, 4)));

            int expectedBytes = 48 + vertexCount * 12 + indexCount * 4;
            if (raw.Length != expectedBytes)
            {
                throw new InvalidDataException($"RCOL byte length mismatch in '{path}': expected {expectedBytes}, got {raw.Length}.");
            }

            var vertices = new Vector3[vertexCount];
            int offset = 48;
            for (int i = 0; i < vertexCount; i++)
            {
                float x = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset, 4));
                float y = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset + 4, 4));
                float z = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset + 8, 4));
                vertices[i] = new Vector3(x, y, z);
                offset += 12;
            }

            var indices = new int[indexCount];
            for (int i = 0; i < indexCount; i++)
            {
                int idx = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(offset, 4));
                if ((uint)idx >= (uint)vertexCount)
                {
                    throw new InvalidDataException($"RCOL index {idx} out of range [0..{vertexCount}) in '{path}'.");
                }
                indices[i] = idx;
                offset += 4;
            }

            return new SionCollisionMesh(tx, tz, vertices, indices, bmin, bmax);
        }

        private static Vector3 ReadVec3(JsonElement arr) =>
            new(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle());
    }
}
