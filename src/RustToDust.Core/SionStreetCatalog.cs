using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;

namespace RustToDust.Core
{
    public enum SionStreetSurfaceClass : byte
    {
        Asphalt = 0,
        OldTownPaves = 1,
        SidewalkGranite = 2,
        GraniteCurb = 3,
        PlazaPaves = 4,
        RailBallast = 5,
        SteelRailTimber = 6,
        StadiumPitchMarkings = 7,
        RoundaboutIsland = 8,
    }

    [Flags]
    public enum SionStreetFeatureMask : byte
    {
        None = 0,
        CrosswalkEndA = 1 << 0,
        CrosswalkEndB = 1 << 1,
        BusZigzag = 1 << 2,
        BlueZone = 1 << 3,
        DashedCenterline = 1 << 4,
        ContinuousEdgeLine = 1 << 5,
        OuterSkirt = 1 << 6,
        RoundaboutMarking = 1 << 7,
    }

    public sealed class UnpackedStreetTile
    {
        public UnpackedStreetTile(
            int tx,
            int tz,
            Vector3 boundsMin,
            Vector3 boundsMax,
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] cwRenderIndices,
            Vector3[] colPositions,
            int[] colIndices)
        {
            Tx = tx;
            Tz = tz;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            ColorsRgba = colorsRgba;
            CwRenderIndices = cwRenderIndices;
            ColPositions = colPositions;
            ColIndices = colIndices;
        }

        public int Tx { get; }
        public int Tz { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }
        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector4[] ColorsRgba { get; }
        public int[] CwRenderIndices { get; }
        public Vector3[] ColPositions { get; }
        public int[] ColIndices { get; }

        private const int ColGridRes = 64;
        private const int DeckGridRes = 192; // 1.0 m resolution for exact cutout physics parity
        private float[]? _colMaxYGrid;
        private float[]? _deckYGrid;

        public float SampleMaxColY(float worldX, float worldZ)
        {
            var grid = System.Threading.Volatile.Read(ref _colMaxYGrid);
            if (grid is null)
            {
                grid = BuildColMaxYGrid();
                System.Threading.Volatile.Write(ref _colMaxYGrid, grid);
            }
            float tileMinX = -SionStreetCatalog.ArenaHalfExtent + Tx * SionStreetCatalog.TileSizeMeters;
            float tileMinZ = -SionStreetCatalog.ArenaHalfExtent + Tz * SionStreetCatalog.TileSizeMeters;
            int gx = Math.Clamp((int)((worldX - tileMinX) * (ColGridRes / SionStreetCatalog.TileSizeMeters)), 0, ColGridRes - 1);
            int gz = Math.Clamp((int)((worldZ - tileMinZ) * (ColGridRes / SionStreetCatalog.TileSizeMeters)), 0, ColGridRes - 1);
            return grid[gz * ColGridRes + gx];
        }

        /// <summary>
        /// Samples exact horizontal non-curb, non-wall RSTR deck height (1.0 m grid, conservative
        /// interior-only rasterization) or <see cref="float.NegativeInfinity"/> if uncovered.
        /// Used for physics cutout parity so phantom bare-earth heightfield bumps never poke above decks.
        /// </summary>
        public float SampleHorizontalDeckY(float worldX, float worldZ)
        {
            var grid = System.Threading.Volatile.Read(ref _deckYGrid);
            if (grid is null)
            {
                grid = BuildDeckYGrid();
                System.Threading.Volatile.Write(ref _deckYGrid, grid);
            }
            float tileMinX = -SionStreetCatalog.ArenaHalfExtent + Tx * SionStreetCatalog.TileSizeMeters;
            float tileMinZ = -SionStreetCatalog.ArenaHalfExtent + Tz * SionStreetCatalog.TileSizeMeters;
            int gx = (int)((worldX - tileMinX) * (DeckGridRes / SionStreetCatalog.TileSizeMeters));
            int gz = (int)((worldZ - tileMinZ) * (DeckGridRes / SionStreetCatalog.TileSizeMeters));
            if ((uint)gx >= DeckGridRes || (uint)gz >= DeckGridRes)
            {
                return float.NegativeInfinity;
            }
            return grid[gz * DeckGridRes + gx];
        }

        private float[] BuildDeckYGrid()
        {
            var grid = new float[DeckGridRes * DeckGridRes];
            Array.Fill(grid, float.NegativeInfinity);
            if (CwRenderIndices.Length < 3)
            {
                return grid;
            }
            float tileMinX = -SionStreetCatalog.ArenaHalfExtent + Tx * SionStreetCatalog.TileSizeMeters;
            float tileMinZ = -SionStreetCatalog.ArenaHalfExtent + Tz * SionStreetCatalog.TileSizeMeters;
            float invCell = DeckGridRes / SionStreetCatalog.TileSizeMeters;
            float cell = SionStreetCatalog.TileSizeMeters / DeckGridRes;
            const float curbSurfNorm = (float)SionStreetSurfaceClass.GraniteCurb / 255f;
            const float curbEps = 0.5f / 255f;

            for (int i = 0; i + 2 < CwRenderIndices.Length; i += 3)
            {
                int i0 = CwRenderIndices[i];
                int i1 = CwRenderIndices[i + 1];
                int i2 = CwRenderIndices[i + 2];
                // Exclude vertical/battered granite curbs & retaining walls and outer skirts
                if (MathF.Abs(ColorsRgba[i0].X - curbSurfNorm) < curbEps)
                {
                    continue;
                }
                int feat = (int)MathF.Round(ColorsRgba[i0].Y * 255f);
                if ((feat & (int)SionStreetFeatureMask.OuterSkirt) != 0)
                {
                    continue;
                }
                if (Normals[i0].Y < 0.45f)
                {
                    continue;
                }
                var p0 = Positions[i0];
                var p1 = Positions[i1];
                var p2 = Positions[i2];
                float v0x = p1.X - p0.X, v0z = p1.Z - p0.Z;
                float v1x = p2.X - p0.X, v1z = p2.Z - p0.Z;
                float denom = v0x * v1z - v0z * v1x;
                if (MathF.Abs(denom) < 1e-6f)
                {
                    continue;
                }
                float invD = 1f / denom;

                float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
                float maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                float minZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
                float maxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));
                int x0 = Math.Clamp((int)MathF.Floor((minX - tileMinX) * invCell), 0, DeckGridRes - 1);
                int x1 = Math.Clamp((int)MathF.Floor((maxX - tileMinX) * invCell), 0, DeckGridRes - 1);
                int z0 = Math.Clamp((int)MathF.Floor((minZ - tileMinZ) * invCell), 0, DeckGridRes - 1);
                int z1 = Math.Clamp((int)MathF.Floor((maxZ - tileMinZ) * invCell), 0, DeckGridRes - 1);
                for (int gz = z0; gz <= z1; gz++)
                {
                    float cz = tileMinZ + (gz + 0.5f) * cell;
                    float dz = cz - p0.Z;
                    int row = gz * DeckGridRes;
                    for (int gx = x0; gx <= x1; gx++)
                    {
                        float cx = tileMinX + (gx + 0.5f) * cell;
                        float dx = cx - p0.X;
                        float u = (dx * v1z - dz * v1x) * invD;
                        if (u < -0.02f || u > 1.02f) continue;
                        float v = (v0x * dz - v0z * dx) * invD;
                        if (v < -0.02f || u + v > 1.02f) continue;
                        float y = p0.Y + u * (p1.Y - p0.Y) + v * (p2.Y - p0.Y);
                        if (y > grid[row + gx])
                        {
                            grid[row + gx] = y;
                        }
                    }
                }
            }
            return grid;
        }

        private float[] BuildColMaxYGrid()
        {
            var grid = new float[ColGridRes * ColGridRes];
            Array.Fill(grid, float.NegativeInfinity);
            if (ColIndices.Length < 3)
            {
                return grid;
            }
            float tileMinX = -SionStreetCatalog.ArenaHalfExtent + Tx * SionStreetCatalog.TileSizeMeters;
            float tileMinZ = -SionStreetCatalog.ArenaHalfExtent + Tz * SionStreetCatalog.TileSizeMeters;
            float invCell = ColGridRes / SionStreetCatalog.TileSizeMeters;

            for (int i = 0; i + 2 < ColIndices.Length; i += 3)
            {
                var p0 = ColPositions[ColIndices[i]];
                var p1 = ColPositions[ColIndices[i + 1]];
                var p2 = ColPositions[ColIndices[i + 2]];
                float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
                float maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                float minZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
                float maxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));
                float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));

                int x0 = Math.Clamp((int)MathF.Floor((minX - tileMinX) * invCell), 0, ColGridRes - 1);
                int x1 = Math.Clamp((int)MathF.Floor((maxX - tileMinX) * invCell), 0, ColGridRes - 1);
                int z0 = Math.Clamp((int)MathF.Floor((minZ - tileMinZ) * invCell), 0, ColGridRes - 1);
                int z1 = Math.Clamp((int)MathF.Floor((maxZ - tileMinZ) * invCell), 0, ColGridRes - 1);
                for (int gz = z0; gz <= z1; gz++)
                {
                    int row = gz * ColGridRes;
                    for (int gx = x0; gx <= x1; gx++)
                    {
                        if (maxY > grid[row + gx])
                        {
                            grid[row + gx] = maxY;
                        }
                    }
                }
            }
            return grid;
        }
    }

    public sealed class SionStreetCatalog
    {
        public const int TileGrid = 16;
        public const int TileCount = TileGrid * TileGrid;
        public const float TileSizeMeters = 192f;
        public const float ArenaHalfExtent = 1536f;
        public const int HeaderBytes = 40;
        public const int DirEntryBytes = 28;
        public const int DirectoryBytes = TileCount * DirEntryBytes;

        private readonly record struct DirEntry(
            uint Offset,
            uint CompressedLen,
            uint UncompressedLen,
            uint RenderVertCount,
            uint RenderIndexCount,
            uint ColVertCount,
            uint ColIndexCount);

        private readonly byte[] _fileBytes;
        private readonly DirEntry[] _dir;
        private readonly object _tileLock = new();
        private readonly UnpackedStreetTile?[] _tileCache = new UnpackedStreetTile?[TileCount];

        public static readonly SionStreetCatalog Empty = new();

        private SionStreetCatalog()
        {
            _fileBytes = Array.Empty<byte>();
            _dir = new DirEntry[TileCount];
            AssetHash = string.Empty;
        }

        private SionStreetCatalog(
            byte[] fileBytes,
            DirEntry[] dir,
            int populatedTileCount,
            int totalRenderVerts,
            int totalRenderIndices,
            int totalColTris,
            string assetHash)
        {
            _fileBytes = fileBytes;
            _dir = dir;
            PopulatedTileCount = populatedTileCount;
            TotalRenderVerts = totalRenderVerts;
            TotalRenderIndices = totalRenderIndices;
            TotalColTris = totalColTris;
            AssetHash = assetHash;
        }

        public int PopulatedTileCount { get; }
        public int TotalRenderVerts { get; }
        public int TotalRenderIndices { get; }
        public int TotalColTris { get; }
        public string AssetHash { get; }

        public bool HasTile(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return false;
            }
            return _dir[tz * TileGrid + tx].RenderIndexCount >= 3;
        }

        public bool HasTileCollision(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return false;
            }
            return _dir[tz * TileGrid + tx].ColIndexCount >= 3;
        }

        public float SampleStreetMaxY(float worldX, float worldZ)
        {
            if (PopulatedTileCount == 0)
            {
                return float.NegativeInfinity;
            }
            int tx = Math.Clamp((int)MathF.Floor((worldX + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            int tz = Math.Clamp((int)MathF.Floor((worldZ + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            if (!HasTileCollision(tx, tz) || !TryGetTile(tx, tz, out var tile) || tile is null)
            {
                return float.NegativeInfinity;
            }
            return tile.SampleMaxColY(worldX, worldZ);
        }

        /// <summary>
        /// Lowers bare-earth heightfield vertices covered by horizontal RSTR street/plaza/alley decks
        /// when bare DEM pokes above deck surface (within 1.80 m), keeping physics grounded solely on
        /// the RSTR mesh without punching holes into the void.
        /// </summary>
        public int ApplyUrbanDeckPhysicsSink(
            int tx,
            int tz,
            Span<float> heights,
            int side,
            float originX,
            float originZ,
            float cellSize,
            ref float minY,
            ref float maxY)
        {
            if (PopulatedTileCount == 0 || !HasTile(tx, tz) || !TryGetTile(tx, tz, out var tile) || tile is null)
            {
                return 0;
            }
            int sunk = 0;
            float nMin = float.PositiveInfinity;
            float nMax = float.NegativeInfinity;
            for (int lz = 0; lz < side; lz++)
            {
                float wz = originZ + lz * cellSize;
                int row = lz * side;
                for (int lx = 0; lx < side; lx++)
                {
                    float wx = originX + lx * cellSize;
                    float h = heights[row + lx];
                    float deckY = tile.SampleHorizontalDeckY(wx, wz);
                    if (!float.IsNegativeInfinity(deckY) && h > deckY - 0.04f && h - deckY <= 1.80f)
                    {
                        float target = deckY - 0.14f;
                        if (target < h)
                        {
                            h = target;
                            heights[row + lx] = h;
                            sunk++;
                        }
                    }
                    if (h < nMin) nMin = h;
                    if (h > nMax) nMax = h;
                }
            }
            if (sunk > 0 && float.IsFinite(nMin) && float.IsFinite(nMax))
            {
                minY = nMin;
                maxY = nMax;
            }
            return sunk;
        }

        /// <summary>
        /// Produces a copy of the 0.5 m base DEM with horizontal RSTR street/plaza/alley/apron
        /// coverage shaved to <c>deckY - 0.14 m</c> (padded by ~0.28 m at deck edges so every
        /// DEM quad overlapping a deck stays cleanly underneath), preventing uncut 1 px erosion,
        /// curb_guard, and seam_guard gaps in terrain_cutout_mask.png from poking raw DEM spikes
        /// through paved urban ground while leaving terrain outside decks and under bridges intact.
        /// </summary>
        public ushort[] BuildVisualShavedDem(
            ushort[] baseDem,
            int gridRes,
            float minY,
            float scale,
            float sizeMeters)
        {
            var shaved = (ushort[])baseDem.Clone();
            if (PopulatedTileCount == 0
                || gridRes < 2
                || !float.IsFinite(minY)
                || !float.IsFinite(scale)
                || scale <= 0f
                || !float.IsFinite(sizeMeters)
                || sizeMeters <= 0f
                || baseDem.Length != gridRes * gridRes)
            {
                return shaved;
            }

            float step = sizeMeters / (gridRes - 1);
            float invStep = 1f / step;
            float halfExtent = sizeMeters * 0.5f;
            float invScale = 1f / scale;

            // Per-tile 0.5 m rasterization of horizontal non-retaining-wall RSTR deck triangles.
            // Using 0.55-cell barycentric padding ensures every 0.5 m vertex of any terrain quad
            // touching a paved deck edge is clamped <= deckY - 0.14 m.
            const float curbSurfNorm = (float)SionStreetSurfaceClass.GraniteCurb / 255f;
            const float curbEps = 0.5f / 255f;
            const float padUv = 0.08f; // subtle barycentric pad in triangle space + 0.55 px bbox pad
            const float sinkDepthM = 0.14f;
            const float maxPokeClearanceM = 3.20f; // clears up to 2.92 m Place de la Planta terrace spikes while preserving >= 4.5 m railway underpass embankments

            var exactDeckY = new float[gridRes * gridRes];
            var padDeckY = new float[gridRes * gridRes];
            var curbDeckY = new float[gridRes * gridRes];
            Array.Fill(exactDeckY, float.PositiveInfinity);
            Array.Fill(padDeckY, float.PositiveInfinity);
            Array.Fill(curbDeckY, float.PositiveInfinity);

            for (int tz = 0; tz < TileGrid; tz++)
            {
                for (int tx = 0; tx < TileGrid; tx++)
                {
                    if (!HasTile(tx, tz) || !TryGetTile(tx, tz, out var tile) || tile is null)
                    {
                        continue;
                    }
                    int[] indices = tile.CwRenderIndices;
                    if (indices.Length < 3)
                    {
                        continue;
                    }
                    Vector3[] pos = tile.Positions;
                    Vector3[] nrm = tile.Normals;
                    Vector4[] cols = tile.ColorsRgba;

                    for (int i = 0; i + 2 < indices.Length; i += 3)
                    {
                        int i0 = indices[i];
                        int i1 = indices[i + 1];
                        int i2 = indices[i + 2];

                        // Skip retaining walls and vertical curbs; keep walkable horizontal decks and curb coping separately
                        // so 0.14m curb copings never mask lower asphalt/sidewalk deck elevations inside overlap margins.
                        bool isCurbSurf = MathF.Abs(cols[i0].X - curbSurfNorm) < curbEps;
                        int hwDm = (int)MathF.Round(cols[i0].W * 255f);
                        if (isCurbSurf && hwDm == 254)
                        {
                            continue;
                        }
                        int feat = (int)MathF.Round(cols[i0].Y * 255f);
                        if ((feat & (int)SionStreetFeatureMask.OuterSkirt) != 0)
                        {
                            continue;
                        }

                        Vector3 p0 = pos[i0];
                        Vector3 p1 = pos[i1];
                        Vector3 p2 = pos[i2];
                        Vector3 triN = Vector3.Cross(p1 - p0, p2 - p0);
                        float triNLen = triN.Length();
                        if (triNLen <= 1e-6f || MathF.Abs(triN.Y) / triNLen <= 0.45f)
                        {
                            continue;
                        }
                        float v0x = p1.X - p0.X, v0z = p1.Z - p0.Z;
                        float v1x = p2.X - p0.X, v1z = p2.Z - p0.Z;
                        float denom = v0x * v1z - v0z * v1x;
                        if (!float.IsFinite(denom) || MathF.Abs(denom) < 1e-6f)
                        {
                            continue;
                        }
                        float invD = 1f / denom;

                        float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
                        float maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                        float minZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
                        float maxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));

                        int x0 = Math.Clamp((int)MathF.Floor((minX + halfExtent) * invStep - 0.55f), 0, gridRes - 1);
                        int x1 = Math.Clamp((int)MathF.Ceiling((maxX + halfExtent) * invStep + 0.55f), 0, gridRes - 1);
                        int z0 = Math.Clamp((int)MathF.Floor((minZ + halfExtent) * invStep - 0.55f), 0, gridRes - 1);
                        int z1 = Math.Clamp((int)MathF.Ceiling((maxZ + halfExtent) * invStep + 0.55f), 0, gridRes - 1);

                        // Also enforce <= 0.30 m world-space margin from triangle edges
                        float edgeLenMax = MathF.Max(
                            MathF.Sqrt(v0x * v0x + v0z * v0z),
                            MathF.Max(
                                MathF.Sqrt(v1x * v1x + v1z * v1z),
                                MathF.Sqrt((p2.X - p1.X) * (p2.X - p1.X) + (p2.Z - p1.Z) * (p2.Z - p1.Z))));
                        float worldPadUv = MathF.Min(0.35f, MathF.Max(padUv, 0.32f / MathF.Max(0.4f, edgeLenMax)));

                        for (int gz = z0; gz <= z1; gz++)
                        {
                            float wz = -halfExtent + gz * step;
                            float dz = wz - p0.Z;
                            int row = gz * gridRes;
                            for (int gx = x0; gx <= x1; gx++)
                            {
                                float wx = -halfExtent + gx * step;
                                float dx = wx - p0.X;
                                float u = (dx * v1z - dz * v1x) * invD;
                                if (u < -worldPadUv || u > 1f + worldPadUv) continue;
                                float v = (v0x * dz - v0z * dx) * invD;
                                if (v < -worldPadUv || u + v > 1f + worldPadUv) continue;

                                float uc = Math.Clamp(u, 0f, 1f);
                                float vc = Math.Clamp(v, 0f, 1f - uc);
                                float y = p0.Y + uc * (p1.Y - p0.Y) + vc * (p2.Y - p0.Y);
                                int idx = row + gx;
                                if (isCurbSurf)
                                {
                                    if (u >= -1e-3f && v >= -1e-3f && u + v <= 1.001f)
                                    {
                                        if (y < curbDeckY[idx])
                                        {
                                            curbDeckY[idx] = y;
                                        }
                                    }
                                    else if (y < padDeckY[idx])
                                    {
                                        padDeckY[idx] = y;
                                    }
                                }
                                else if (u >= -1e-3f && v >= -1e-3f && u + v <= 1.001f)
                                {
                                    if (y < exactDeckY[idx])
                                    {
                                        exactDeckY[idx] = y;
                                    }
                                }
                                else
                                {
                                    if (y < padDeckY[idx])
                                    {
                                        padDeckY[idx] = y;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            var sunkFlags = new bool[gridRes * gridRes];
            for (int i = 0; i < shaved.Length; i++)
            {
                bool hasExactSurface = !float.IsPositiveInfinity(exactDeckY[i]) || !float.IsPositiveInfinity(curbDeckY[i]);
                float deckY = !float.IsPositiveInfinity(exactDeckY[i])
                    ? exactDeckY[i]
                    : (!float.IsPositiveInfinity(padDeckY[i]) ? padDeckY[i] : curbDeckY[i]);
                exactDeckY[i] = deckY;
                if (float.IsPositiveInfinity(deckY))
                {
                    continue;
                }
                float h = minY + shaved[i] * scale;
                if (h - deckY <= maxPokeClearanceM)
                {
                    // Every cell strictly inside an exact road/plaza/curb triangle seeds the 3-cell collar,
                    // while pad-only halo cells stay eligible for collar clamping by adjacent lower decks.
                    if (hasExactSurface)
                    {
                        sunkFlags[i] = true;
                    }
                    if (h > deckY - 0.04f)
                    {
                        float target = deckY - sinkDepthM;
                        if (target < h)
                        {
                            int q = Math.Clamp((int)MathF.Floor((target - minY) * invScale), 0, 65535);
                            shaved[i] = (ushort)q;
                        }
                    }
                }
            }

            // Smooth 4-cell (2.0 m) min-deck distance collar outside decks: covers eroded cutout edges,
            // full 2.0 m tile seam_guard, curb_guard, and multi-terrace junctions. Propagate minDeckAt
            // unconditionally across all neighbors (never blocked by intermediate curbs/steps), while
            // clamping each uncut cell only when rawH - minNbrDeck <= 1.35 m (preserving > 1.35 m cliffs).
            var minDeckAt = new float[gridRes * gridRes];
            for (int i = 0; i < minDeckAt.Length; i++)
            {
                minDeckAt[i] = sunkFlags[i] ? exactDeckY[i] : float.PositiveInfinity;
            }
            float[] passOffsets = { -0.10f, -0.08f, -0.05f, -0.02f };
            for (int pass = 0; pass < passOffsets.Length; pass++)
            {
                var nextMinDeck = (float[])minDeckAt.Clone();
                float clampBias = passOffsets[pass];
                for (int gz = 1; gz < gridRes - 1; gz++)
                {
                    int row = gz * gridRes;
                    for (int gx = 1; gx < gridRes - 1; gx++)
                    {
                        int idx = row + gx;
                        float minNbrDeck = float.PositiveInfinity;
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            int nRow = (gz + dz) * gridRes;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dz == 0) continue;
                                float nd = minDeckAt[nRow + (gx + dx)];
                                if (nd < minNbrDeck) minNbrDeck = nd;
                            }
                        }
                        if (float.IsPositiveInfinity(minNbrDeck))
                        {
                            continue;
                        }
                        if (minNbrDeck < nextMinDeck[idx])
                        {
                            nextMinDeck[idx] = minNbrDeck;
                        }
                        if (sunkFlags[idx])
                        {
                            continue;
                        }
                        float rawH = minY + baseDem[idx] * scale;
                        float curH = minY + shaved[idx] * scale;
                        if (curH > minNbrDeck - 0.04f && rawH - minNbrDeck <= 1.35f)
                        {
                            float clampY = minNbrDeck + clampBias;
                            if (clampY < curH)
                            {
                                shaved[idx] = (ushort)Math.Clamp((int)MathF.Floor((clampY - minY) * invScale), 0, 65535);
                            }
                        }
                    }
                }
                minDeckAt = nextMinDeck;
            }

            // Final 1-cell safety cap directly adjacent to exact lower decks: guarantees that even
            // steep curb/ramp transition cells (rawH - minNbrDeck <= 1.35 m) can never poke > minNbrDeck.
            for (int gz = 1; gz < gridRes - 1; gz++)
            {
                int row = gz * gridRes;
                for (int gx = 1; gx < gridRes - 1; gx++)
                {
                    int idx = row + gx;
                    float rawH = minY + baseDem[idx] * scale;
                    float minNbrDeck = float.PositiveInfinity;
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int nRow = (gz + dz) * gridRes;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dz == 0) continue;
                            int nIdx = nRow + (gx + dx);
                            if (sunkFlags[nIdx] && !float.IsPositiveInfinity(exactDeckY[nIdx]))
                            {
                                if (exactDeckY[nIdx] < minNbrDeck) minNbrDeck = exactDeckY[nIdx];
                            }
                        }
                    }
                    if (!float.IsPositiveInfinity(minNbrDeck) && rawH - minNbrDeck <= 1.35f)
                    {
                        float curH = minY + shaved[idx] * scale;
                        float capY = minNbrDeck - 0.02f;
                        if (curH > capY)
                        {
                            shaved[idx] = (ushort)Math.Clamp((int)MathF.Floor((capY - minY) * invScale), 0, 65535);
                        }
                    }
                }
            }

            return shaved;
        }

        public static SionStreetCatalog LoadBinary(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            return ParseBytes(raw, path);
        }

        public static SionStreetCatalog ParseBytes(byte[] raw, string sourceName = "streets_sion.rstr")
        {
            if (raw.Length < HeaderBytes + DirectoryBytes)
            {
                throw new InvalidDataException($"RSTR file '{sourceName}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.AsSpan(0, HeaderBytes);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'S' || hdr[2] != (byte)'T' || hdr[3] != (byte)'R')
            {
                throw new InvalidDataException($"Invalid RSTR magic in '{sourceName}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RSTR version {version} in '{sourceName}'.");
            }

            uint tileGrid = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            if (tileGrid != TileGrid)
            {
                throw new InvalidDataException($"Unexpected RSTR tileGrid {tileGrid} != {TileGrid} in '{sourceName}'.");
            }

            int popCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4)));
            int totalRv = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4)));
            int totalRi = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4)));
            int totalCt = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(24, 4)));

            var dir = new DirEntry[TileCount];
            int dirOff = HeaderBytes;
            int countedPop = 0;
            for (int i = 0; i < TileCount; i++)
            {
                uint off = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff, 4));
                uint clen = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 4, 4));
                uint ulen = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 8, 4));
                uint rv = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 12, 4));
                uint ri = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 16, 4));
                uint cv = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 20, 4));
                uint ci = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 24, 4));
                dirOff += DirEntryBytes;

                if (clen > 0)
                {
                    if (off < HeaderBytes + DirectoryBytes || (ulong)off + clen > (ulong)raw.Length)
                    {
                        throw new InvalidDataException($"RSTR tile {i} payload [{off}+{clen}] out of bounds in '{sourceName}'.");
                    }
                    if (rv > 65535u || cv > 65535u || (ri % 3u) != 0 || (ci % 3u) != 0)
                    {
                        throw new InvalidDataException($"RSTR tile {i} invalid counts in '{sourceName}'.");
                    }
                    countedPop++;
                }
                dir[i] = new DirEntry(off, clen, ulen, rv, ri, cv, ci);
            }

            if (countedPop != popCount)
            {
                throw new InvalidDataException($"RSTR populatedTileCount {popCount} != {countedPop} in '{sourceName}'.");
            }

            string assetHash = Convert.ToHexString(SHA256.HashData(raw)).Substring(0, 16).ToLowerInvariant();
            return new SionStreetCatalog(raw, dir, popCount, totalRv, totalRi, totalCt, assetHash);
        }

        public bool TryGetTile(int tx, int tz, out UnpackedStreetTile? tile)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                tile = null;
                return false;
            }
            int idx = tz * TileGrid + tx;
            if (_dir[idx].CompressedLen == 0)
            {
                tile = null;
                return false;
            }

            var cached = System.Threading.Volatile.Read(ref _tileCache[idx]);
            if (cached is not null)
            {
                tile = cached;
                return true;
            }

            var unpacked = DecodeTile(tx, tz, in _dir[idx]);
            lock (_tileLock)
            {
                var existing = _tileCache[idx];
                if (existing is null)
                {
                    System.Threading.Volatile.Write(ref _tileCache[idx], unpacked);
                    existing = unpacked;
                }
                tile = existing;
            }
            return tile is not null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public bool BuildTileCollisionMesh(int tx, int tz, List<Vector3> outVerts, List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();
            if (!TryGetTile(tx, tz, out var tile) || tile is null || tile.ColIndices.Length < 3)
            {
                return false;
            }

            outVerts.AddRange(tile.ColPositions);
            outIndices.AddRange(tile.ColIndices);
            return true;
        }

        private UnpackedStreetTile DecodeTile(int tx, int tz, in DirEntry entry)
        {
            byte[] payload = new byte[entry.UncompressedLen];
            using (var ms = new MemoryStream(_fileBytes, (int)entry.Offset, (int)entry.CompressedLen, writable: false))
            using (var zlib = new ZLibStream(ms, CompressionMode.Decompress))
            {
                int total = 0;
                while (total < payload.Length)
                {
                    int read = zlib.Read(payload, total, payload.Length - total);
                    if (read <= 0)
                    {
                        throw new InvalidDataException($"Unexpected EOF decompressing RSTR tile ({tx},{tz}).");
                    }
                    total += read;
                }
            }

            int rv = (int)entry.RenderVertCount;
            int ri = (int)entry.RenderIndexCount;
            int cv = (int)entry.ColVertCount;
            int ci = (int)entry.ColIndexCount;

            int expectedLen = 24 + rv * 16 + ri * 2 + cv * 6 + ci * 2;
            if (payload.Length != expectedLen)
            {
                throw new InvalidDataException($"RSTR tile ({tx},{tz}) length mismatch: {payload.Length} != {expectedLen}.");
            }

            ReadOnlySpan<byte> p = payload;
            var origin = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(8, 4)));
            var scale = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(12, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(16, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(20, 4)));

            int off = 24;
            var positions = new Vector3[rv];
            var normals = new Vector3[rv];
            var uvs = new Vector2[rv];
            var colors = new Vector4[rv];
            var bmin = new Vector3(float.PositiveInfinity);
            var bmax = new Vector3(float.NegativeInfinity);

            for (int i = 0; i < rv; i++)
            {
                short qx = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off, 2));
                short qy = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 2, 2));
                short qz = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 4, 2));
                sbyte nx = unchecked((sbyte)p[off + 6]);
                sbyte ny = unchecked((sbyte)p[off + 7]);
                short qu = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 8, 2));
                short qv = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 10, 2));
                byte surf = p[off + 12];
                byte feat = p[off + 13];
                byte ao = p[off + 14];
                byte hwDm = p[off + 15];
                off += 16;

                var pos = new Vector3(
                    origin.X + qx * scale.X,
                    origin.Y + qy * scale.Y,
                    origin.Z + qz * scale.Z);
                positions[i] = pos;
                bmin = Vector3.Min(bmin, pos);
                bmax = Vector3.Max(bmax, pos);
                normals[i] = RcgaTileGeometry.DecodeOctNormal(nx, ny);
                uvs[i] = new Vector2(qu * 0.1f, qv * 0.01f);
                colors[i] = new Vector4(surf / 255f, feat / 255f, ao / 255f, hwDm / 255f);
            }

            var cwIndices = new int[ri];
            for (int i = 0; i < ri; i += 3)
            {
                ushort i0 = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off, 2));
                ushort i1 = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off + 2, 2));
                ushort i2 = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off + 4, 2));
                off += 6;
                if (i0 >= rv || i1 >= rv || i2 >= rv)
                {
                    throw new InvalidDataException($"RSTR tile ({tx},{tz}) render index out of range.");
                }
                // Flip CCW outward -> CW for Godot cull_back
                cwIndices[i] = i0;
                cwIndices[i + 1] = i2;
                cwIndices[i + 2] = i1;
            }

            var colPositions = new Vector3[cv];
            for (int i = 0; i < cv; i++)
            {
                short qx = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off, 2));
                short qy = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 2, 2));
                short qz = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 4, 2));
                off += 6;
                colPositions[i] = new Vector3(
                    origin.X + qx * scale.X,
                    origin.Y + qy * scale.Y,
                    origin.Z + qz * scale.Z);
            }

            var colIndices = new int[ci];
            for (int i = 0; i < ci; i++)
            {
                ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off, 2));
                off += 2;
                if (idx >= cv)
                {
                    throw new InvalidDataException($"RSTR tile ({tx},{tz}) col index out of range.");
                }
                colIndices[i] = idx;
            }

            return new UnpackedStreetTile(tx, tz, bmin, bmax, positions, normals, uvs, colors, cwIndices, colPositions, colIndices);
        }
    }
}
