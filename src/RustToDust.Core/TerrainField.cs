using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace RustToDust.Core
{
    public enum TerrainBrushKind
    {
        DuneRidge,
        Mesa,
        SalvagePad,
        Road,
        Crater,
        Track,
        Scorch,
        Rubble,
        GradedTrack = 8,
        Ramp = 9
    }

    public readonly record struct TerrainBrush(
        int Id,
        TerrainBrushKind Kind,
        float X,
        float Z,
        float RotationRad,
        float RadiusX,
        float RadiusZ,
        float HeightDelta,
        float Roughness,
        float Metallic,
        float AlbedoR,
        float AlbedoG,
        float AlbedoB,
        bool Dynamic);

    public sealed class TerrainField
    {
        public const float ArenaSize = 3072f;
        public const float HalfExtent = 1536f;
        public const int DesertTileGridCount = 16;
        public const float TileSize = ArenaSize / DesertTileGridCount; // 192m
        public const float DesertWindDirX = 0.8411784f; // normalize(0.84, 0.54)
        public const float DesertWindDirZ = 0.5407576f;
        private const int AccelGridCount = 64;
        private const int AccelCellCount = AccelGridCount * AccelGridCount;
        public const float MinWorldHeight = -18f;
        public const float MaxWorldHeight = 52f;
        public const float HeightSpan = MaxWorldHeight - MinWorldHeight; // 70m
        public const int MaxTrackDecals = 4096;
        public const int MaxScorchDecals = 512;
        public const float CraterCoalesceRadiusMeters = 0.75f;

        private readonly record struct BrushPrecomp(
            float CosR,
            float SinR,
            float InvRx,
            float InvRz,
            float MaxRadiusSq)
        {
            public static BrushPrecomp From(in TerrainBrush b)
            {
                float cosR = MathF.Cos(b.RotationRad);
                float sinR = MathF.Sin(b.RotationRad);
                float maxR = (b.Kind == TerrainBrushKind.GradedTrack || b.Kind == TerrainBrushKind.Ramp)
                    ? MathF.Max(0.1f, b.RadiusX + b.RadiusZ)
                    : MathF.Max(0.1f, MathF.Max(b.RadiusX, b.RadiusZ));
                return new BrushPrecomp(
                    cosR,
                    sinR,
                    1f / MathF.Max(0.1f, b.RadiusX),
                    1f / MathF.Max(0.1f, b.RadiusZ),
                    maxR * maxR);
            }
        }

        private readonly List<TerrainBrush> _brushes = new();
        private readonly List<BrushPrecomp> _brushPrecomps = new();
        private readonly List<int>[,] _tileBrushIndices;
        private readonly List<int>[,] _staticStructuralTileBrushes;
        private readonly List<int>[,] _dynamicStructuralTileBrushes;
        private readonly int[,] _dynamicStructuralTileCounts;
        private readonly List<int>[] _cellBrushIndices = new List<int>[AccelCellCount];
        private readonly float[] _cellMaxHeight = new float[AccelCellCount];
        private readonly float[] _cellBaseMaxHeight = new float[AccelCellCount];
        private readonly Queue<int> _trackDecalSlots = new();
        private readonly Queue<int> _scorchDecalSlots = new();
        private float[]? _heightmap;
        private ushort[]? _sharedU16Heights;
        private SionGroundCatalog? _groundCatalog;
        private float _baseMinY;
        private float _baseScale;
        private bool _desertProceduralBase;
        private float _desertSeedOffsetX;
        private float _desertSeedOffsetZ;
        private readonly float[]?[,] _staticTileHeights;
        private readonly float[]?[,] _staticTileRubble;
        private TerrainBrush[]? _frozenStaticBrushes;
        private BrushPrecomp[]? _frozenStaticPrecomps;
        private int[]?[]? _frozenStaticCellIndices;
        private int _nextBrushId = 1;

        public TerrainField(ulong seed, int tileGridCount = DesertTileGridCount)
        {
            if (tileGridCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tileGridCount));
            }
            Seed = seed;
            TileGridCount = tileGridCount;
            StructuralTileVersions = new int[tileGridCount, tileGridCount];
            VisualTileVersions = new int[tileGridCount, tileGridCount];
            _tileBrushIndices = new List<int>[tileGridCount, tileGridCount];
            _staticStructuralTileBrushes = new List<int>[tileGridCount, tileGridCount];
            _dynamicStructuralTileBrushes = new List<int>[tileGridCount, tileGridCount];
            _dynamicStructuralTileCounts = new int[tileGridCount, tileGridCount];
            _staticTileHeights = new float[tileGridCount, tileGridCount][];
            _staticTileRubble = new float[tileGridCount, tileGridCount][];
            for (int tz = 0; tz < tileGridCount; tz++)
            {
                for (int tx = 0; tx < tileGridCount; tx++)
                {
                    _tileBrushIndices[tx, tz] = new List<int>(32);
                    _staticStructuralTileBrushes[tx, tz] = new List<int>(16);
                    _dynamicStructuralTileBrushes[tx, tz] = new List<int>(8);
                }
            }
            for (int c = 0; c < AccelCellCount; c++)
            {
                _cellBrushIndices[c] = new List<int>(4);
            }
        }

        public ulong Seed { get; }
        public int TileGridCount { get; }
        public bool IsHeightmapMode { get; private set; }
        public bool IsTinMode { get; private set; }
        public SionGroundCatalog? GroundCatalog => _groundCatalog;
        public float MapSize { get; private set; } = ArenaSize;
        public float MapHalfExtent { get; private set; } = HalfExtent;
        public float MapTileSize { get; private set; } = TileSize;
        public float MapMinHeight { get; private set; } = MinWorldHeight;
        public float MapMaxHeight { get; private set; } = MaxWorldHeight;
        public int HeightmapRes { get; private set; }
        public float HeightmapCellSize { get; private set; }
        public int PhysicsTileResolution => IsHeightmapMode ? ((HeightmapRes - 1) / TileGridCount + 1) : 0;
        public ushort[]? SharedU16Heights => _sharedU16Heights;
        public float BaseMinY => _baseMinY;
        public float BaseScale => _baseScale;
        public bool IsDesertProceduralBase => _desertProceduralBase;
        public float DesertSeedOffsetX => _desertSeedOffsetX;
        public float DesertSeedOffsetZ => _desertSeedOffsetZ;
        private float AccelCellSize => MapSize / AccelGridCount;
        public IReadOnlyList<TerrainBrush> Brushes => _brushes;
        public int CombatScarCount { get; private set; }
        public int StructuralVersion { get; private set; } = 1;
        public int[,] StructuralTileVersions { get; }
        public int[,] VisualTileVersions { get; }
        public int[,] TileVersions => VisualTileVersions;

        public static TerrainField LoadHeightmap(
            float sizeMeters,
            int gridRes,
            ReadOnlySpan<float> heights,
            float minY,
            float maxY,
            ulong seed = 0UL)
        {
            if (sizeMeters <= 0f || !float.IsFinite(sizeMeters))
            {
                throw new ArgumentOutOfRangeException(nameof(sizeMeters));
            }
            if (gridRes < 2)
            {
                throw new ArgumentOutOfRangeException(nameof(gridRes));
            }
            if (heights.Length != gridRes * gridRes)
            {
                throw new ArgumentException($"Expected {gridRes * gridRes} height samples, got {heights.Length}.", nameof(heights));
            }

            int tileGridCount = Math.Max(1, (int)MathF.Round(sizeMeters / TileSize));
            var field = new TerrainField(seed, tileGridCount)
            {
                IsHeightmapMode = true,
                MapSize = sizeMeters,
                MapHalfExtent = sizeMeters * 0.5f,
                MapTileSize = sizeMeters / tileGridCount,
                MapMinHeight = minY - 8f,
                MapMaxHeight = maxY + 4f,
                HeightmapRes = gridRes,
                HeightmapCellSize = sizeMeters / (gridRes - 1),
                _heightmap = heights.ToArray()
            };

            field.InitializeAccelGridFromHeightmap(gridRes);
            return field;
        }

        public static TerrainField LoadSharedHeightmap(
            float sizeMeters,
            int gridRes,
            int tileGridCount,
            ushort[] sharedU16Heights,
            float baseMinY,
            float baseScale,
            float worldMinY,
            float worldMaxY,
            ulong seed = 0UL)
        {
            if (sizeMeters <= 0f || !float.IsFinite(sizeMeters))
            {
                throw new ArgumentOutOfRangeException(nameof(sizeMeters));
            }
            if (gridRes < 2)
            {
                throw new ArgumentOutOfRangeException(nameof(gridRes));
            }
            if (sharedU16Heights is null || sharedU16Heights.Length != gridRes * gridRes)
            {
                throw new ArgumentException($"Expected {gridRes * gridRes} u16 height samples, got {sharedU16Heights?.Length ?? 0}.", nameof(sharedU16Heights));
            }

            var field = new TerrainField(seed, tileGridCount)
            {
                IsHeightmapMode = true,
                MapSize = sizeMeters,
                MapHalfExtent = sizeMeters * 0.5f,
                MapTileSize = sizeMeters / tileGridCount,
                MapMinHeight = worldMinY - 8f,
                MapMaxHeight = worldMaxY + 4f,
                HeightmapRes = gridRes,
                HeightmapCellSize = sizeMeters / (gridRes - 1),
                _sharedU16Heights = sharedU16Heights,
                _baseMinY = baseMinY,
                _baseScale = baseScale
            };

            field.InitializeAccelGridFromHeightmap(gridRes);
            return field;
        }

        public static TerrainField LoadGroundCatalog(
            SionGroundCatalog ground,
            float sizeMeters,
            float minY,
            float maxY,
            ulong seed = 0UL)
        {
            ArgumentNullException.ThrowIfNull(ground);
            if (sizeMeters <= 0f || !float.IsFinite(sizeMeters))
            {
                throw new ArgumentOutOfRangeException(nameof(sizeMeters));
            }

            const int tileGridCount = SionGroundCatalog.TileGrid;
            var field = new TerrainField(seed, tileGridCount)
            {
                IsTinMode = true,
                IsHeightmapMode = false,
                MapSize = sizeMeters,
                MapHalfExtent = sizeMeters * 0.5f,
                MapTileSize = sizeMeters / tileGridCount,
                MapMinHeight = minY - 8f,
                MapMaxHeight = maxY + 4f,
                _groundCatalog = ground
            };

            float cellMax = field.MapMaxHeight;
            for (int c = 0; c < AccelCellCount; c++)
            {
                field._cellBaseMaxHeight[c] = cellMax;
                field._cellMaxHeight[c] = cellMax;
            }
            for (int tz = 0; tz < tileGridCount; tz++)
            {
                for (int tx = 0; tx < tileGridCount; tx++)
                {
                    field.StructuralTileVersions[tx, tz] = 1;
                    field.VisualTileVersions[tx, tz] = 1;
                }
            }
            return field;
        }

        private void InitializeAccelGridFromHeightmap(int gridRes)
        {
            float half = MapHalfExtent;
            float cellSize = AccelCellSize;
            float invDemStep = 1f / HeightmapCellSize;

            for (int cz = 0; cz < AccelGridCount; cz++)
            {
                float minZ = -half + cz * cellSize;
                float maxZ = minZ + cellSize;
                int iz0 = Math.Clamp((int)MathF.Floor((minZ + half) * invDemStep) - 1, 0, gridRes - 1);
                int iz1 = Math.Clamp((int)MathF.Ceiling((maxZ + half) * invDemStep) + 1, 0, gridRes - 1);

                for (int cx = 0; cx < AccelGridCount; cx++)
                {
                    float minX = -half + cx * cellSize;
                    float maxX = minX + cellSize;
                    int ix0 = Math.Clamp((int)MathF.Floor((minX + half) * invDemStep) - 1, 0, gridRes - 1);
                    int ix1 = Math.Clamp((int)MathF.Ceiling((maxX + half) * invDemStep) + 1, 0, gridRes - 1);

                    float cellMax = float.NegativeInfinity;
                    for (int iz = iz0; iz <= iz1; iz++)
                    {
                        int row = iz * gridRes;
                        for (int ix = ix0; ix <= ix1; ix++)
                        {
                            float h = _sharedU16Heights is not null
                                ? _baseMinY + _sharedU16Heights[row + ix] * _baseScale
                                : _heightmap![row + ix];
                            if (h > cellMax)
                            {
                                cellMax = h;
                            }
                        }
                    }

                    int cellIdx = cz * AccelGridCount + cx;
                    float boundedMax = float.IsNegativeInfinity(cellMax) ? 0f : cellMax + 0.05f;
                    _cellBaseMaxHeight[cellIdx] = boundedMax;
                    _cellMaxHeight[cellIdx] = boundedMax;
                }
            }

            for (int tz = 0; tz < TileGridCount; tz++)
            {
                for (int tx = 0; tx < TileGridCount; tx++)
                {
                    StructuralTileVersions[tx, tz] = 1;
                    VisualTileVersions[tx, tz] = 1;
                }
            }
        }

        public IReadOnlyList<int> GetTileBrushIndices(int tx, int tz) => _tileBrushIndices[tx, tz];

        public static TerrainField Generate(
            ulong seed,
            IReadOnlyList<ArenaBoxSpec> coverBoxes,
            IReadOnlyList<DesertOutpostSpec>? outposts = null)
        {
            var field = new TerrainField(seed);
            var rng = new Random((int)(seed ^ (seed >> 32)));
            field._desertProceduralBase = true;
            field._desertSeedOffsetX = (float)(rng.NextDouble() * 1024.0 - 512.0);
            field._desertSeedOffsetZ = (float)(rng.NextDouble() * 1024.0 - 512.0);
            field.InitializeDesertBaseAccelGrid();

            // 1. Plateau-graded compacted hardpan pads: center plaza + one cohesive pad per Desert Recon Outpost
            field.AddBrush(new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.SalvagePad,
                X: 0f,
                Z: 0f,
                RotationRad: 0f,
                RadiusX: 36f,
                RadiusZ: 36f,
                HeightDelta: 0.25f,
                Roughness: 0.90f,
                Metallic: 0.05f,
                AlbedoR: 0.44f,
                AlbedoG: 0.40f,
                AlbedoB: 0.35f,
                Dynamic: false));

            if (outposts is not null && outposts.Count > 0)
            {
                for (int i = 0; i < outposts.Count; i++)
                {
                    var outpost = outposts[i];
                    field.AddBrush(new TerrainBrush(
                        Id: 0,
                        Kind: TerrainBrushKind.SalvagePad,
                        X: outpost.CenterX,
                        Z: outpost.CenterZ,
                        RotationRad: 0f,
                        RadiusX: outpost.PadRadius,
                        RadiusZ: outpost.PadRadius,
                        HeightDelta: DesertOutpostLayout.DefaultPadHeightDelta,
                        Roughness: 0.92f,
                        Metallic: 0.04f,
                        AlbedoR: 0.56f,
                        AlbedoG: 0.42f,
                        AlbedoB: 0.28f,
                        Dynamic: false));
                }
            }
            else
            {
                for (int i = 0; i < coverBoxes.Count; i++)
                {
                    var box = coverBoxes[i];
                    float padR = MathF.Max(box.HalfX, box.HalfZ) + 14f;
                    field.AddBrush(new TerrainBrush(
                        Id: 0,
                        Kind: TerrainBrushKind.SalvagePad,
                        X: box.X,
                        Z: box.Z,
                        RotationRad: 0f,
                        RadiusX: padR,
                        RadiusZ: padR,
                        HeightDelta: DesertOutpostLayout.DefaultPadHeightDelta,
                        Roughness: 0.92f,
                        Metallic: 0.04f,
                        AlbedoR: 0.56f,
                        AlbedoG: 0.42f,
                        AlbedoB: 0.28f,
                        Dynamic: false));
                }
            }

            // 2. Tangential dirt track ring segments around the 3072m mid-valley loop (r ~ 540m)
            const int roadCount = 16;
            for (int i = 0; i < roadCount; i++)
            {
                float angle = (i / (float)roadCount) * MathF.Tau + 0.14f;
                float r = 540f + (float)(rng.NextDouble() * 36.0 - 18.0);
                float rx = MathF.Cos(angle) * r;
                float rz = MathF.Sin(angle) * r;
                float tangentRot = angle + MathF.PI * 0.5f;
                field.AddBrush(new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.Road,
                    X: rx,
                    Z: rz,
                    RotationRad: tangentRot,
                    RadiusX: 112f,
                    RadiusZ: 12f,
                    HeightDelta: -0.14f,
                    Roughness: 0.94f,
                    Metallic: 0.02f,
                    AlbedoR: 0.68f,
                    AlbedoG: 0.46f,
                    AlbedoB: 0.27f,
                    Dynamic: false));
            }

            // 3. Multi-lobe sandstone mesa & outcrop formations (7 formations -> 14..18 Mesa lobes + flanking Rubble talus skirts)
            int formationCount = 0;
            int mesaCount = 0;
            int attempts = 0;
            float windAngle = MathF.Atan2(DesertWindDirZ, DesertWindDirX);
            while (formationCount < 7 && mesaCount < 18 && attempts < 500)
            {
                attempts++;
                float angle = (formationCount / 7f) * MathF.Tau + (float)(rng.NextDouble() * 0.55 - 0.275);
                // Place at least 3 formations inside ~860m so traversal tests and core engagements enjoy dramatic mesas
                float dist = formationCount < 3
                    ? 260f + (float)rng.NextDouble() * 540f
                    : 640f + (float)rng.NextDouble() * 640f;
                float cx = MathF.Cos(angle) * dist;
                float cz = MathF.Sin(angle) * dist;
                if (field.SampleHeight(cx, cz) > 16.0f)
                {
                    continue;
                }

                float baseDelta = 26.5f + (float)rng.NextDouble() * 7.5f;
                float mainRx = 48f + (float)rng.NextDouble() * 24f;
                float mainRz = 44f + (float)rng.NextDouble() * 22f;
                float mainRot = windAngle + (float)(rng.NextDouble() * 0.9 - 0.45);

                var mainMesa = new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.Mesa,
                    X: cx,
                    Z: cz,
                    RotationRad: mainRot,
                    RadiusX: mainRx,
                    RadiusZ: mainRz,
                    HeightDelta: baseDelta,
                    Roughness: 0.88f,
                    Metallic: 0.06f,
                    AlbedoR: 0.50f,
                    AlbedoG: 0.26f,
                    AlbedoB: 0.17f,
                    Dynamic: false);

                if (!IsBrushClearOfCover(in mainMesa, coverBoxes))
                {
                    continue;
                }

                field.AddBrush(mainMesa);
                mesaCount++;
                formationCount++;

                int extraLobes = (mesaCount <= 14 && rng.NextDouble() < 0.70) ? 2 : 1;
                for (int l = 0; l < extraLobes && mesaCount < 18; l++)
                {
                    float lAng = mainRot + (l == 0 ? 0.55f : -0.65f) + (float)(rng.NextDouble() * 0.5 - 0.25);
                    float lOff = 0.52f * MathF.Max(mainRx, mainRz) + (float)rng.NextDouble() * 26f;
                    float lx = cx + MathF.Cos(lAng) * lOff;
                    float lz = cz + MathF.Sin(lAng) * lOff;
                    if (MathF.Abs(lx) > HalfExtent - 130f || MathF.Abs(lz) > HalfExtent - 130f)
                    {
                        continue;
                    }
                    float lDelta = MathF.Max(22.0f, baseDelta - 1.5f - (float)rng.NextDouble() * 2.5f);
                    var lobeMesa = new TerrainBrush(
                        Id: 0,
                        Kind: TerrainBrushKind.Mesa,
                        X: lx,
                        Z: lz,
                        RotationRad: lAng + (float)(rng.NextDouble() * 0.6 - 0.3),
                        RadiusX: 46f + (float)rng.NextDouble() * 28f,
                        RadiusZ: 44f + (float)rng.NextDouble() * 24f,
                        HeightDelta: lDelta,
                        Roughness: 0.89f,
                        Metallic: 0.06f,
                        AlbedoR: 0.47f,
                        AlbedoG: 0.25f,
                        AlbedoB: 0.16f,
                        Dynamic: false);
                    if (IsBrushClearOfCover(in lobeMesa, coverBoxes))
                    {
                        field.AddBrush(lobeMesa);
                        mesaCount++;
                    }
                }

                // Flanking talus rubble skirts around mesa toe
                for (int t = 0; t < 3; t++)
                {
                    float tAng = mainRot + (t / 3f) * MathF.Tau + (float)(rng.NextDouble() * 0.6);
                    float tDist = 0.65f * MathF.Sqrt(mainRx * mainRz) + (float)rng.NextDouble() * 6f;
                    float tx = cx + MathF.Cos(tAng) * tDist;
                    float tz = cz + MathF.Sin(tAng) * tDist;
                    var talus = new TerrainBrush(
                        Id: 0,
                        Kind: TerrainBrushKind.Rubble,
                        X: tx,
                        Z: tz,
                        RotationRad: tAng,
                        RadiusX: 12f + (float)rng.NextDouble() * 6f,
                        RadiusZ: 11f + (float)rng.NextDouble() * 5f,
                        HeightDelta: 0.25f + (float)rng.NextDouble() * 0.20f,
                        Roughness: 0.96f,
                        Metallic: 0.03f,
                        AlbedoR: 0.56f,
                        AlbedoG: 0.36f,
                        AlbedoB: 0.24f,
                        Dynamic: false);
                    if (IsBrushClearOfCover(in talus, coverBoxes))
                    {
                        field.AddBrush(talus);
                    }
                }
            }

            // 4. Wind-aligned hero DuneRidge crests (20 ridges within +-25 deg of prevailing wind)
            int duneCount = 0;
            attempts = 0;
            const float maxYawOffsetRad = 25f * MathF.PI / 180f;
            while (duneCount < 20 && attempts < 700)
            {
                attempts++;
                float range = duneCount < 8 ? 880f : 1320f;
                float x = (float)(rng.NextDouble() * (2.0 * range) - range);
                float z = (float)(rng.NextDouble() * (2.0 * range) - range);
                float radiusX = 115f + (float)rng.NextDouble() * 95f;
                float radiusZ = 66f + (float)rng.NextDouble() * 30f;

                if (field.SampleHeight(x, z) > 0f)
                {
                    continue;
                }

                float heightDelta = 14f + (float)rng.NextDouble() * 2.5f;
                float rot = windAngle + (float)(rng.NextDouble() * 2.0 - 1.0) * maxYawOffsetRad;
                var candidate = new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.DuneRidge,
                    X: x,
                    Z: z,
                    RotationRad: rot,
                    RadiusX: radiusX,
                    RadiusZ: radiusZ,
                    HeightDelta: heightDelta,
                    Roughness: 0.89f,
                    Metallic: 0.02f,
                    AlbedoR: 0.78f,
                    AlbedoG: 0.56f,
                    AlbedoB: 0.34f,
                    Dynamic: false);

                if (!IsBrushClearOfCover(in candidate, coverBoxes))
                {
                    continue;
                }

                field.AddBrush(candidate);
                duneCount++;
            }

            // 5. Coherent winding dry wadi / arroyo washes (3..4 chained channels -> 12 carved wash segments)
            int wadiCount = 0;
            attempts = 0;
            while (wadiCount < 12 && attempts < 120)
            {
                attempts++;
                float startAng = (float)(rng.NextDouble() * MathF.Tau);
                float startR = 320f + (float)rng.NextDouble() * 760f;
                float wx = MathF.Cos(startAng) * startR;
                float wz = MathF.Sin(startAng) * startR;
                float heading = windAngle + (float)(rng.NextDouble() * 1.4 - 0.7);
                int chainLen = Math.Min(4, 12 - wadiCount);
                for (int s = 0; s < chainLen; s++)
                {
                    if (MathF.Abs(wx) > HalfExtent - 150f || MathF.Abs(wz) > HalfExtent - 150f)
                    {
                        break;
                    }
                    float curH = field.SampleHeight(wx, wz);
                    float segRx = 118f + (float)rng.NextDouble() * 44f;
                    float segRz = 34f + (float)rng.NextDouble() * 16f;
                    if (curH >= -2.0f && curH <= 16.0f)
                    {
                        var washSeg = new TerrainBrush(
                            Id: 0,
                            Kind: TerrainBrushKind.DuneRidge,
                            X: wx,
                            Z: wz,
                            RotationRad: heading,
                            RadiusX: segRx,
                            RadiusZ: segRz,
                            HeightDelta: -(8.5f + (float)rng.NextDouble() * 4.5f),
                            Roughness: 0.96f,
                            Metallic: 0.02f,
                            AlbedoR: 0.54f,
                            AlbedoG: 0.38f,
                            AlbedoB: 0.25f,
                            Dynamic: false);
                        if (IsBrushClearOfCover(in washSeg, coverBoxes) && IsBrushClearOfMesas(in washSeg, field._brushes))
                        {
                            field.AddBrush(washSeg);
                            wadiCount++;
                        }
                    }
                    heading += (float)(rng.NextDouble() * 0.65 - 0.325);
                    float stepLen = segRx * 1.15f;
                    wx += MathF.Cos(heading) * stepLen;
                    wz += MathF.Sin(heading) * stepLen;
                }
            }

            // Bump all initial tile versions to 1 so clients detect initial bake needed
            for (int tz = 0; tz < field.TileGridCount; tz++)
            {
                for (int tx = 0; tx < field.TileGridCount; tx++)
                {
                    field.StructuralTileVersions[tx, tz] = 1;
                    field.VisualTileVersions[tx, tz] = 1;
                }
            }

            return field;
        }

        private void InitializeDesertBaseAccelGrid()
        {
            float half = MapHalfExtent;
            float cellSize = AccelCellSize;
            for (int cz = 0; cz < AccelGridCount; cz++)
            {
                float minZ = -half + cz * cellSize;
                for (int cx = 0; cx < AccelGridCount; cx++)
                {
                    float minX = -half + cx * cellSize;
                    float cellMax = float.NegativeInfinity;
                    for (int sz = 0; sz <= 4; sz++)
                    {
                        float wz = minZ + sz * (cellSize * 0.25f);
                        for (int sx = 0; sx <= 4; sx++)
                        {
                            float wx = minX + sx * (cellSize * 0.25f);
                            float h = EvaluateDesertBaseHeight(wx, wz, _desertSeedOffsetX, _desertSeedOffsetZ);
                            if (h > cellMax) cellMax = h;
                        }
                    }
                    int cellIdx = cz * AccelGridCount + cx;
                    float boundedMax = (float.IsNegativeInfinity(cellMax) ? 0f : cellMax) + 5.0f;
                    _cellBaseMaxHeight[cellIdx] = boundedMax;
                    _cellMaxHeight[cellIdx] = boundedMax;
                }
            }
        }

        private readonly record struct DesertSimplexCell(
            float N,
            float Dny,
            float W0,
            float W1,
            float W2,
            float D0,
            float D1,
            float D2,
            float G01,
            float G12,
            float G20);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float DesertMod289(float x) => x - MathF.Floor(x * (1.0f / 289.0f)) * 289.0f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float DesertPermute(float x) => DesertMod289(((x * 34.0f) + 1.0f) * x);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void DesertGradFromHash(float h, float windBias, out float gx, out float gy)
        {
            const float TwoPi = 6.28318530f;
            const float HalfPi = 1.57079633f;
            float ang = (h / 289.0f) * TwoPi;
            if (windBias > 0.001f)
            {
                float halfH = MathF.Floor(h * 0.5f);
                float signVal = (h - 2.0f * halfH) < 0.5f ? 1.0f : -1.0f;
                float jitter = (halfH / 144.0f - 0.5f) * 2.0f * (HalfPi * (1.0f - windBias));
                ang = signVal * HalfPi + jitter;
            }
            gx = MathF.Cos(ang);
            gy = MathF.Sin(ang);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static DesertSimplexCell EvalDesertSimplexCell(float px, float py, float windBias)
        {
            const float F2 = 0.366025403784439f;
            const float G2 = 0.211324865405187f;

            float s = (px + py) * F2;
            float ix = MathF.Floor(px + s);
            float iy = MathF.Floor(py + s);
            float t = (ix + iy) * G2;
            float x0 = px - (ix - t);
            float y0 = py - (iy - t);

            float off1x = x0 > y0 ? 1.0f : 0.0f;
            float off1y = x0 > y0 ? 0.0f : 1.0f;
            float x1 = x0 - off1x + G2;
            float y1 = y0 - off1y + G2;
            float x2 = x0 - 1.0f + 2.0f * G2;
            float y2 = y0 - 1.0f + 2.0f * G2;

            float ixM = DesertMod289(ix);
            float iyM = DesertMod289(iy);
            float ix1M = DesertMod289(ix + off1x);
            float iy1M = DesertMod289(iy + off1y);
            float ix2M = DesertMod289(ix + 1.0f);
            float iy2M = DesertMod289(iy + 1.0f);

            float h0 = DesertPermute(DesertPermute(iyM) + ixM);
            float h1 = DesertPermute(DesertPermute(iy1M) + ix1M);
            float h2 = DesertPermute(DesertPermute(iy2M) + ix2M);

            DesertGradFromHash(h0, windBias, out float gx0, out float gy0);
            DesertGradFromHash(h1, windBias, out float gx1, out float gy1);
            DesertGradFromHash(h2, windBias, out float gx2, out float gy2);

            float t0 = MathF.Max(0.0f, 0.5f - (x0 * x0 + y0 * y0));
            float t1 = MathF.Max(0.0f, 0.5f - (x1 * x1 + y1 * y1));
            float t2 = MathF.Max(0.0f, 0.5f - (x2 * x2 + y2 * y2));

            float t0_2 = t0 * t0;
            float t1_2 = t1 * t1;
            float t2_2 = t2 * t2;

            float w0 = t0_2 * t0_2;
            float w1 = t1_2 * t1_2;
            float w2 = t2_2 * t2_2;

            float d0 = gx0 * x0 + gy0 * y0;
            float d1 = gx1 * x1 + gy1 * y1;
            float d2 = gx2 * x2 + gy2 * y2;

            float n = 70.0f * (w0 * d0 + w1 * d1 + w2 * d2);
            float dny = 70.0f * (
                -8.0f * t0_2 * t0 * y0 * d0 + w0 * gy0 +
                -8.0f * t1_2 * t1 * y1 * d1 + w1 * gy1 +
                -8.0f * t2_2 * t2 * y2 * d2 + w2 * gy2);

            return new DesertSimplexCell(
                N: n,
                Dny: dny,
                W0: w0,
                W1: w1,
                W2: w2,
                D0: d0,
                D1: d1,
                D2: d2,
                G01: gx0 * gx1 + gy0 * gy1,
                G12: gx1 * gx2 + gy1 * gy2,
                G20: gx2 * gx0 + gy2 * gy0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvalDesertCellCollision(float pwx, float pwy, float windBias)
        {
            var c = EvalDesertSimplexCell(pwx, pwy, windBias);
            float opp01 = Math.Clamp(0.5f * (1.0f - c.G01), 0.0f, 1.0f);
            float opp12 = Math.Clamp(0.5f * (1.0f - c.G12), 0.0f, 1.0f);
            float opp20 = Math.Clamp(0.5f * (1.0f - c.G20), 0.0f, 1.0f);

            float r01 = MathF.Max(0.0f, MathF.Min(0.45f + c.D0, 0.45f + c.D1)) * opp01 * MathF.Sqrt(c.W0 * c.W1 + 1e-9f);
            float r12 = MathF.Max(0.0f, MathF.Min(0.45f + c.D1, 0.45f + c.D2)) * opp12 * MathF.Sqrt(c.W1 * c.W2 + 1e-9f);
            float r20 = MathF.Max(0.0f, MathF.Min(0.45f + c.D2, 0.45f + c.D0)) * opp20 * MathF.Sqrt(c.W2 * c.W0 + 1e-9f);
            return r01 + r12 + r20;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvalDesertErg(float pwx, float pwy, float windBias)
        {
            var c = EvalDesertSimplexCell(pwx, pwy, windBias);
            float normDenom = 3.2f + (4.2f - 3.2f) * windBias;
            float gradMod = Math.Clamp(MathF.Abs(c.Dny) / normDenom, 0.0f, 1.0f);
            float ridge = MathF.Pow(MathF.Max(1.0f - MathF.Abs(c.N), 1e-5f), 1.65f);
            float h = ridge * (0.15f + 0.85f * gradMod);
            return Math.Clamp((h - 0.02f) / 0.98f, 0.0f, 1.0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvalDesertReg2(float pwx, float pwy, float windBias)
        {
            float bias2 = MathF.Max(0.0f, windBias - 0.05f);
            float raw = EvalDesertCellCollision(pwx, pwy, windBias) +
                0.28f * EvalDesertCellCollision(pwx * 1.9f + 5.1f, pwy * 2.1f + 3.7f, bias2);
            return Math.Clamp(raw * 88.0f, 0.0f, 1.0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static float EvaluateDesertBaseHeight(float x, float z, float seedOffX, float seedOffZ)
        {
            float sx = x + seedOffX;
            float sz = z + seedOffZ;
            float u = sx * DesertWindDirX + sz * DesertWindDirZ;
            float v = -sx * DesertWindDirZ + sz * DesertWindDirX;

            float px = u * 0.0019f;
            float py = v * 0.0029f;

            var tw = EvalDesertSimplexCell(px * 0.35f + 11.3f, py * 0.35f + 7.1f, 0.0f);
            float pwx = px + 0.16f * tw.N;
            float pwy = py + 0.14f * tw.N;

            var dm = EvalDesertSimplexCell(pwx * 0.22f + 3.7f, pwy * 0.16f + 9.2f, 0.0f);
            float maskT = Math.Clamp((Math.Clamp(0.55f + 0.55f * dm.N, 0.0f, 1.0f) - 0.18f) / (0.82f - 0.18f), 0.0f, 1.0f);
            float mask = maskT * maskT * (3.0f - 2.0f * maskT);

            float erg = (0.08f + 0.92f * EvalDesertErg(pwx, pwy, 0.72f)) * 25.0f;
            float reg = EvalDesertReg2(pwx * 1.25f, pwy * 1.25f, 0.72f) * 14.5f;
            return reg + (erg - reg) * mask - 8.5f;
        }

        public void InitializeStaticBrushes(IReadOnlyList<TerrainBrush> staticBrushes)
        {
            if (staticBrushes is null || staticBrushes.Count == 0)
            {
                return;
            }
            for (int i = 0; i < staticBrushes.Count; i++)
            {
                var template = staticBrushes[i] with { Dynamic = false };
                AddBrush(template);
            }
        }

        public void StampCrater(float x, float z, float radius, float depth)
        {
            float clampedR = Math.Clamp(radius, 1.2f, 16f);
            float clampedDepth = Math.Clamp(MathF.Abs(depth), 0.15f, 4.5f);

            const float coalesceSq = CraterCoalesceRadiusMeters * CraterCoalesceRadiusMeters;
            for (int i = _brushes.Count - 1; i >= 0; i--)
            {
                var existing = _brushes[i];
                if (existing.Kind != TerrainBrushKind.Crater || !existing.Dynamic)
                {
                    continue;
                }

                float dx = existing.X - x;
                float dz = existing.Z - z;
                if (dx * dx + dz * dz < coalesceSq)
                {
                    float newR = MathF.Max(existing.RadiusX, clampedR);
                    float existingDepth = MathF.Abs(existing.HeightDelta);
                    float newDepth = MathF.Max(existingDepth, clampedDepth);
                    if (newR > existing.RadiusX || newDepth > existingDepth)
                    {
                        UnregisterBrushFromTiles(i, in existing);
                        var updated = existing with
                        {
                            RadiusX = newR,
                            RadiusZ = newR,
                            HeightDelta = -newDepth
                        };
                        _brushes[i] = updated;
                        _brushPrecomps[i] = BrushPrecomp.From(in updated);
                        RegisterBrushInTiles(i, in updated, incrementTileVersion: true);
                    }
                    return;
                }
            }

            AddBrush(new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.Crater,
                X: x,
                Z: z,
                RotationRad: 0f,
                RadiusX: clampedR,
                RadiusZ: clampedR,
                HeightDelta: -clampedDepth,
                Roughness: 0.96f,
                Metallic: 0.12f,
                AlbedoR: 0.15f,
                AlbedoG: 0.12f,
                AlbedoB: 0.10f,
                Dynamic: true));
        }

        public void StampRubble(float x, float z, float radius, float heightDelta, float yaw = 0f)
        {
            float clampedR = Math.Clamp(radius, 1.5f, 18f);
            float clampedH = Math.Clamp(MathF.Abs(heightDelta), 0.15f, 2.5f);
            AddBrush(new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.Rubble,
                X: x,
                Z: z,
                RotationRad: yaw,
                RadiusX: clampedR,
                RadiusZ: clampedR,
                HeightDelta: clampedH,
                Roughness: 0.97f,
                Metallic: 0.05f,
                AlbedoR: 0.42f,
                AlbedoG: 0.39f,
                AlbedoB: 0.35f,
                Dynamic: true));
        }

        public void StampRubbleTalus(float x, float z, float radius, float peakHeight, float yaw = 0f)
        {
            float clampedR = Math.Clamp(radius, 1.5f, 18f);
            float clampedH = Math.Clamp(MathF.Abs(peakHeight), 0.15f, 2.5f);
            AddBrush(new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.Rubble,
                X: x,
                Z: z,
                RotationRad: yaw,
                RadiusX: clampedR,
                RadiusZ: clampedR,
                HeightDelta: clampedH,
                Roughness: 0.96f,
                Metallic: 0.02f,
                AlbedoR: 0.62f,
                AlbedoG: 0.59f,
                AlbedoB: 0.54f,
                Dynamic: true));
        }

        public void StampTrack(float x, float z, float yaw, float width, float length)
        {
            SetDynamicDecal(new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.Track,
                X: x,
                Z: z,
                RotationRad: -yaw + MathF.PI * 0.5f,
                RadiusX: Math.Clamp(length * 0.5f, 0.8f, 6f),
                RadiusZ: Math.Clamp(width * 0.5f, 0.5f, 4f),
                HeightDelta: -0.11f,
                Roughness: 0.95f,
                Metallic: 0.02f,
                AlbedoR: 0.40f,
                AlbedoG: 0.27f,
                AlbedoB: 0.16f,
                Dynamic: true), _trackDecalSlots, MaxTrackDecals);
        }

        public void StampScorch(float x, float z, float radius)
        {
            float r = Math.Clamp(radius, 0.8f, 10f);
            SetDynamicDecal(new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.Scorch,
                X: x,
                Z: z,
                RotationRad: 0f,
                RadiusX: r,
                RadiusZ: r,
                HeightDelta: 0f,
                Roughness: 0.95f,
                Metallic: 0.10f,
                AlbedoR: 0.14f,
                AlbedoG: 0.11f,
                AlbedoB: 0.10f,
                Dynamic: true), _scorchDecalSlots, MaxScorchDecals);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public float SampleBaseHeight(float x, float z)
        {
            float half = MapHalfExtent;
            float cx = Math.Clamp(x, -half, half);
            float cz = Math.Clamp(z, -half, half);

            if (_groundCatalog is not null)
            {
                return _groundCatalog.TrySampleGroundHighest(cx, cz, out float y, out _, minNormalY: 0.25f)
                    ? y
                    : MapMinHeight;
            }

            if (_sharedU16Heights is not null)
            {
                int res = HeightmapRes;
                float fx = Math.Clamp((cx + half) / HeightmapCellSize, 0f, res - 1f);
                float fz = Math.Clamp((cz + half) / HeightmapCellSize, 0f, res - 1f);
                int ix = Math.Clamp((int)fx, 0, res - 2);
                int iz = Math.Clamp((int)fz, 0, res - 2);
                float tx = Math.Clamp(fx - ix, 0f, 1f);
                float tz = Math.Clamp(fz - iz, 0f, 1f);
                int row0 = iz * res;
                int row1 = row0 + res;
                float h00 = _baseMinY + _sharedU16Heights[row0 + ix] * _baseScale;
                float h10 = _baseMinY + _sharedU16Heights[row0 + ix + 1] * _baseScale;
                float h01 = _baseMinY + _sharedU16Heights[row1 + ix] * _baseScale;
                float h11 = _baseMinY + _sharedU16Heights[row1 + ix + 1] * _baseScale;
                return (h00 * (1f - tx) + h10 * tx) * (1f - tz) + (h01 * (1f - tx) + h11 * tx) * tz;
            }

            if (_heightmap is not null)
            {
                int res = HeightmapRes;
                float fx = Math.Clamp((cx + half) / HeightmapCellSize, 0f, res - 1f);
                float fz = Math.Clamp((cz + half) / HeightmapCellSize, 0f, res - 1f);
                int ix = Math.Clamp((int)fx, 0, res - 2);
                int iz = Math.Clamp((int)fz, 0, res - 2);
                float tx = Math.Clamp(fx - ix, 0f, 1f);
                float tz = Math.Clamp(fz - iz, 0f, 1f);
                int row0 = iz * res;
                int row1 = row0 + res;
                float h00 = _heightmap[row0 + ix];
                float h10 = _heightmap[row0 + ix + 1];
                float h01 = _heightmap[row1 + ix];
                float h11 = _heightmap[row1 + ix + 1];
                return (h00 * (1f - tx) + h10 * tx) * (1f - tz) + (h01 * (1f - tx) + h11 * tx) * tz;
            }

            if (_desertProceduralBase)
            {
                return EvaluateDesertBaseHeight(cx, cz, _desertSeedOffsetX, _desertSeedOffsetZ);
            }

            return 0f;
        }

        public float SampleDeltaHeight(float x, float z)
        {
            if (IsTinMode || _brushes.Count == 0)
            {
                return 0f;
            }
            return SampleHeight(x, z) - SampleBaseHeight(x, z);
        }

        public void CopyTileDynamicStructuralBounds(int tx, int tz, List<(float MinX, float MaxX, float MinZ, float MaxZ)> dst)
        {
            dst.Clear();
            if ((uint)tx >= (uint)TileGridCount || (uint)tz >= (uint)TileGridCount)
            {
                return;
            }
            var list = _dynamicStructuralTileBrushes[tx, tz];
            for (int i = 0; i < list.Count; i++)
            {
                var b = _brushes[list[i]];
                float ext = MathF.Max(b.RadiusX, b.RadiusZ) + 0.5f;
                dst.Add((b.X - ext, b.X + ext, b.Z - ext, b.Z + ext));
            }
        }

        public float SampleHeight(float x, float z)
        {
            return SampleHeightWithOptionalExtraRamp(x, z, hasExtra: false, default, default);
        }

        public float SampleHeightWithAdditionalRamp(float x, float z, in TerrainBrush extraRamp)
        {
            var precomp = BrushPrecomp.From(in extraRamp);
            return SampleHeightWithOptionalExtraRamp(x, z, hasExtra: true, in extraRamp, in precomp);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private float SampleHeightWithOptionalExtraRamp(
            float x,
            float z,
            bool hasExtra,
            in TerrainBrush extraRamp,
            in BrushPrecomp extraPrecomp)
        {
            float half = MapHalfExtent;
            float cx = Math.Clamp(x, -half, half);
            float cz = Math.Clamp(z, -half, half);

            if (IsTinMode)
            {
                return SampleBaseHeight(cx, cz);
            }

            float baseHere = SampleBaseHeight(cx, cz);
            float h = baseHere;

            if (_brushes.Count > 0 || hasExtra)
            {
                WorldToAccelCell(cx, cz, out int acx, out int acz);
                var indices = _cellBrushIndices[acz * AccelGridCount + acx];
                float rubbleDelta = 0f;
                float trackDhAccum = 0f;
                float trackGeomWAccum = 0f;
                float trackMaxGeomW = 0f;
                float padDhAccum = 0f;
                float padGeomWAccum = 0f;
                float padMaxGeomW = 0f;
                for (int i = 0; i < indices.Count; i++)
                {
                    int idx = indices[i];
                    var b = _brushes[idx];
                    if (b.Kind == TerrainBrushKind.Track || b.Kind == TerrainBrushKind.Scorch)
                    {
                        continue;
                    }
                    if (b.Kind == TerrainBrushKind.SalvagePad && _desertProceduralBase)
                    {
                        EvaluateDesertSalvagePadFast(in b, _brushPrecomps[idx], cx, cz, baseHere, out float pdh, out float pw);
                        padDhAccum += pdh;
                        padGeomWAccum += pw;
                        if (pw > padMaxGeomW) padMaxGeomW = pw;
                        continue;
                    }
                    if (b.Kind == TerrainBrushKind.GradedTrack || b.Kind == TerrainBrushKind.Ramp)
                    {
                        float tdh, tw;
                        if (b.Kind == TerrainBrushKind.GradedTrack)
                        {
                            EvaluateGradedTrackFast(in b, _brushPrecomps[idx], cx, cz, h, out tdh, out tw);
                        }
                        else
                        {
                            EvaluateRampFast(in b, _brushPrecomps[idx], cx, cz, h, out tdh, out tw);
                        }
                        trackDhAccum += tdh;
                        trackGeomWAccum += tw;
                        if (tw > trackMaxGeomW) trackMaxGeomW = tw;
                        continue;
                    }
                    float dh = EvaluateBrushHeightFast(in b, _brushPrecomps[idx], cx, cz);
                    if (b.Kind == TerrainBrushKind.Rubble)
                    {
                        rubbleDelta += dh;
                    }
                    else
                    {
                        h += dh;
                    }
                }
                if (hasExtra && extraRamp.Kind == TerrainBrushKind.Ramp)
                {
                    EvaluateRampFast(in extraRamp, in extraPrecomp, cx, cz, h, out float etdh, out float etw);
                    trackDhAccum += etdh;
                    trackGeomWAccum += etw;
                    if (etw > trackMaxGeomW) trackMaxGeomW = etw;
                }
                if (padGeomWAccum > 1e-5f)
                {
                    h += (padDhAccum / padGeomWAccum) * padMaxGeomW;
                }
                if (trackGeomWAccum > 1e-5f)
                {
                    h += (trackDhAccum / trackGeomWAccum) * trackMaxGeomW;
                }
                if (rubbleDelta > 0f)
                {
                    h += MathF.Min(1.10f, rubbleDelta);
                }
            }

            return Math.Clamp(h, MapMinHeight, MapMaxHeight);
        }

        public float SampleRubbleHeight(float x, float z)
        {
            if (_brushes.Count == 0)
            {
                return 0f;
            }
            float half = MapHalfExtent;
            float cx = Math.Clamp(x, -half, half);
            float cz = Math.Clamp(z, -half, half);
            WorldToAccelCell(cx, cz, out int acx, out int acz);
            var indices = _cellBrushIndices[acz * AccelGridCount + acx];
            float total = 0f;
            for (int i = 0; i < indices.Count; i++)
            {
                int idx = indices[i];
                var b = _brushes[idx];
                if (b.Kind != TerrainBrushKind.Rubble)
                {
                    continue;
                }
                float dh = EvaluateBrushHeightFast(in b, _brushPrecomps[idx], x, z);
                if (dh > 0f)
                {
                    total += dh;
                }
            }
            return total;
        }

        public void FreezeAllStaticTileHeights()
        {
            if (!IsHeightmapMode)
            {
                return;
            }
            int grid = TileGridCount;
            int samplesPerTile = (HeightmapRes - 1) / grid;
            int side = samplesPerTile + 1;
            for (int tz = 0; tz < grid; tz++)
            {
                int gz0 = tz * samplesPerTile;
                for (int tx = 0; tx < grid; tx++)
                {
                    if (_staticStructuralTileBrushes[tx, tz].Count > 0)
                    {
                        EnsureStaticTileHeights(tx, tz, side, tx * samplesPerTile, gz0, out _);
                    }
                }
            }

            if (Volatile.Read(ref _frozenStaticCellIndices) is null && _brushes.Count > 0)
            {
                int n = _brushes.Count;
                var brushesCopy = new TerrainBrush[n];
                var precompsCopy = new BrushPrecomp[n];
                for (int i = 0; i < n; i++)
                {
                    brushesCopy[i] = _brushes[i];
                    precompsCopy[i] = _brushPrecomps[i];
                }
                var cellCopy = new int[]?[AccelCellCount];
                for (int ci = 0; ci < AccelCellCount; ci++)
                {
                    var src = _cellBrushIndices[ci];
                    if (src.Count == 0)
                    {
                        continue;
                    }
                    int staticCount = 0;
                    for (int k = 0; k < src.Count; k++)
                    {
                        int bi = src[k];
                        if (bi < n && !brushesCopy[bi].Dynamic)
                        {
                            staticCount++;
                        }
                    }
                    if (staticCount == 0)
                    {
                        continue;
                    }
                    var dstCell = new int[staticCount];
                    int w = 0;
                    for (int k = 0; k < src.Count; k++)
                    {
                        int bi = src[k];
                        if (bi < n && !brushesCopy[bi].Dynamic)
                        {
                            dstCell[w++] = bi;
                        }
                    }
                    cellCopy[ci] = dstCell;
                }
                _frozenStaticBrushes = brushesCopy;
                _frozenStaticPrecomps = precompsCopy;
                Volatile.Write(ref _frozenStaticCellIndices, cellCopy);
            }
        }

        public bool HasDynamicStructuralBrushes(int tx, int tz) =>
            (uint)tx < (uint)TileGridCount &&
            (uint)tz < (uint)TileGridCount &&
            Volatile.Read(ref _dynamicStructuralTileCounts[tx, tz]) > 0;

        public bool HasDynamicStructuralBrushesNearTile(int tx, int tz)
        {
            if (_brushes.Count == 0)
            {
                return false;
            }
            int grid = TileGridCount;
            int minTx = Math.Max(0, tx - 1);
            int maxTx = Math.Min(grid - 1, tx + 1);
            int minTz = Math.Max(0, tz - 1);
            int maxTz = Math.Min(grid - 1, tz + 1);
            for (int z = minTz; z <= maxTz; z++)
            {
                for (int x = minTx; x <= maxTx; x++)
                {
                    if (_dynamicStructuralTileBrushes[x, z].Count > 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Thread-safe static-only height sample for background street BVH pre-compilation.
        /// Reads only immutable base heights and the frozen static brush snapshot created by
        /// <see cref="FreezeAllStaticTileHeights"/> (never reads mutable <see cref="_brushes"/>).
        /// </summary>
        public float SampleStaticHeightThreadSafe(float x, float z)
        {
            float half = MapHalfExtent;
            float cx = Math.Clamp(x, -half, half);
            float cz = Math.Clamp(z, -half, half);
            if (IsTinMode)
            {
                return Math.Clamp(SampleBaseHeight(cx, cz), MapMinHeight, MapMaxHeight);
            }
            float baseHere = SampleBaseHeight(cx, cz);
            float h = baseHere;

            var cellIndices = Volatile.Read(ref _frozenStaticCellIndices);
            if (cellIndices is null)
            {
                return Math.Clamp(h, MapMinHeight, MapMaxHeight);
            }
            var brushes = _frozenStaticBrushes!;
            var precomps = _frozenStaticPrecomps!;

            WorldToAccelCell(cx, cz, out int acx, out int acz);
            var indices = cellIndices[acz * AccelGridCount + acx];
            if (indices is null)
            {
                return Math.Clamp(h, MapMinHeight, MapMaxHeight);
            }

            float rubbleDelta = 0f;
            float trackDhAccum = 0f;
            float trackGeomWAccum = 0f;
            float trackMaxGeomW = 0f;
            float padDhAccum = 0f;
            float padGeomWAccum = 0f;
            float padMaxGeomW = 0f;
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                ref readonly var b = ref brushes[idx];
                if (b.Kind == TerrainBrushKind.Track || b.Kind == TerrainBrushKind.Scorch)
                {
                    continue;
                }
                if (b.Kind == TerrainBrushKind.SalvagePad && _desertProceduralBase)
                {
                    EvaluateDesertSalvagePadFast(in b, in precomps[idx], cx, cz, baseHere, out float pdh, out float pw);
                    padDhAccum += pdh;
                    padGeomWAccum += pw;
                    if (pw > padMaxGeomW) padMaxGeomW = pw;
                    continue;
                }
                if (b.Kind == TerrainBrushKind.GradedTrack || b.Kind == TerrainBrushKind.Ramp)
                {
                    float tdh, tw;
                    if (b.Kind == TerrainBrushKind.GradedTrack)
                    {
                        EvaluateGradedTrackFast(in b, in precomps[idx], cx, cz, h, out tdh, out tw);
                    }
                    else
                    {
                        EvaluateRampFast(in b, in precomps[idx], cx, cz, h, out tdh, out tw);
                    }
                    trackDhAccum += tdh;
                    trackGeomWAccum += tw;
                    if (tw > trackMaxGeomW) trackMaxGeomW = tw;
                    continue;
                }
                float dh = EvaluateBrushHeightFast(in b, in precomps[idx], cx, cz);
                if (b.Kind == TerrainBrushKind.Rubble)
                {
                    rubbleDelta += dh;
                }
                else
                {
                    h += dh;
                }
            }

            if (padGeomWAccum > 1e-5f)
            {
                h += (padDhAccum / padGeomWAccum) * padMaxGeomW;
            }
            if (trackGeomWAccum > 1e-5f)
            {
                h += (trackDhAccum / trackGeomWAccum) * trackMaxGeomW;
            }
            if (rubbleDelta > 0f)
            {
                h += MathF.Min(1.10f, rubbleDelta);
            }
            return Math.Clamp(h, MapMinHeight, MapMaxHeight);
        }

        public bool HasStructuralBrushesNearTile(int tx, int tz)
        {
            if (_brushes.Count == 0)
            {
                return false;
            }
            int grid = TileGridCount;
            int minTx = Math.Max(0, tx - 1);
            int maxTx = Math.Min(grid - 1, tx + 1);
            int minTz = Math.Max(0, tz - 1);
            int maxTz = Math.Min(grid - 1, tz + 1);
            for (int z = minTz; z <= maxTz; z++)
            {
                for (int x = minTx; x <= maxTx; x++)
                {
                    if (_staticStructuralTileBrushes[x, z].Count > 0 ||
                        _dynamicStructuralTileBrushes[x, z].Count > 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Thread-safe height extraction for background BVH compilation. Reads only immutable base heights
        /// and pre-frozen <see cref="_staticTileHeights"/>/<see cref="_staticTileRubble"/> snapshots.
        /// Caller must invoke <see cref="FreezeAllStaticTileHeights"/> on the owning thread before spawning workers.
        /// </summary>
        public bool ExtractBaseOrStaticTilePhysicsHeightsThreadSafe(
            int tx,
            int tz,
            Span<float> dst,
            out float minY,
            out float maxY,
            out int version)
        {
            minY = 0f;
            maxY = 0f;
            version = 0;
            if (!IsHeightmapMode || (uint)tx >= (uint)TileGridCount || (uint)tz >= (uint)TileGridCount)
            {
                return false;
            }

            int samplesPerTile = (HeightmapRes - 1) / TileGridCount;
            int side = samplesPerTile + 1;
            int count = side * side;
            if (dst.Length < count)
            {
                return false;
            }

            if (HasDynamicStructuralBrushes(tx, tz))
            {
                return false;
            }

            version = Volatile.Read(ref StructuralTileVersions[tx, tz]);
            float[]? staticH = Volatile.Read(ref _staticTileHeights[tx, tz]);
            if (staticH is not null)
            {
                staticH.AsSpan(0, count).CopyTo(dst);
                float[]? staticRubble = _staticTileRubble[tx, tz];
                if (staticRubble is not null)
                {
                    for (int i = 0; i < count; i++)
                    {
                        float rd = staticRubble[i];
                        if (rd > 0f)
                        {
                            dst[i] += MathF.Min(1.10f, rd);
                        }
                    }
                }
            }
            else
            {
                CopyBaseTileHeights(side, tx * samplesPerTile, tz * samplesPerTile, dst);
            }

            if (HasDynamicStructuralBrushes(tx, tz) || Volatile.Read(ref StructuralTileVersions[tx, tz]) != version)
            {
                return false;
            }

            float minVal = float.PositiveInfinity;
            float maxVal = float.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                float clamped = Math.Clamp(dst[i], MapMinHeight, MapMaxHeight);
                dst[i] = clamped;
                if (clamped < minVal) minVal = clamped;
                if (clamped > maxVal) maxVal = clamped;
            }

            minY = float.IsPositiveInfinity(minVal) ? 0f : minVal;
            maxY = float.IsNegativeInfinity(maxVal) ? 0f : maxVal;
            return true;
        }

        public void ExtractTilePhysicsHeights(int tx, int tz, Span<float> dst, out float minY, out float maxY)
        {
            if ((uint)tx >= (uint)TileGridCount || (uint)tz >= (uint)TileGridCount)
            {
                throw new ArgumentOutOfRangeException(nameof(tx));
            }
            if (!IsHeightmapMode)
            {
                throw new InvalidOperationException("ExtractTilePhysicsHeights requires heightmap mode.");
            }

            int samplesPerTile = (HeightmapRes - 1) / TileGridCount;
            int side = samplesPerTile + 1;
            int count = side * side;
            if (dst.Length < count)
            {
                throw new ArgumentException($"Destination span too small: need {count}, got {dst.Length}.", nameof(dst));
            }

            int gx0 = tx * samplesPerTile;
            int gz0 = tz * samplesPerTile;
            float half = MapHalfExtent;
            float step = HeightmapCellSize;
            int res = HeightmapRes;

            var staticBrushes = _staticStructuralTileBrushes[tx, tz];
            var dynBrushes = _dynamicStructuralTileBrushes[tx, tz];
            float[]? staticRubble = null;

            if (staticBrushes.Count > 0)
            {
                float[] staticH = EnsureStaticTileHeights(tx, tz, side, gx0, gz0, out staticRubble);
                staticH.AsSpan(0, count).CopyTo(dst);
            }
            else
            {
                CopyBaseTileHeights(side, gx0, gz0, dst);
            }

            if (dynBrushes.Count > 0 || staticRubble is not null)
            {
                bool hasDynRubble = false;
                bool hasDynTrack = false;
                for (int bi = 0; bi < dynBrushes.Count; bi++)
                {
                    var kind = _brushes[dynBrushes[bi]].Kind;
                    if (kind == TerrainBrushKind.Rubble) hasDynRubble = true;
                    else if (kind == TerrainBrushKind.GradedTrack || kind == TerrainBrushKind.Ramp) hasDynTrack = true;
                }

                float[]? rubbleAccum = hasDynRubble ? ArrayPool<float>.Shared.Rent(count) : null;
                float[]? trackDhAccum = hasDynTrack ? ArrayPool<float>.Shared.Rent(count) : null;
                float[]? trackGeomWAccum = hasDynTrack ? ArrayPool<float>.Shared.Rent(count) : null;
                float[]? trackMaxGeomW = hasDynTrack ? ArrayPool<float>.Shared.Rent(count) : null;

                try
                {
                    if (rubbleAccum is not null)
                    {
                        if (staticRubble is not null)
                        {
                            staticRubble.AsSpan(0, count).CopyTo(rubbleAccum);
                        }
                        else
                        {
                            Array.Clear(rubbleAccum, 0, count);
                        }
                    }
                    if (hasDynTrack)
                    {
                        Array.Clear(trackDhAccum!, 0, count);
                        Array.Clear(trackGeomWAccum!, 0, count);
                        Array.Clear(trackMaxGeomW!, 0, count);
                    }

                    for (int bi = 0; bi < dynBrushes.Count; bi++)
                    {
                        int bIdx = dynBrushes[bi];
                        var b = _brushes[bIdx];
                        var precomp = _brushPrecomps[bIdx];
                        if (!ComputeTileSampleAabb(side, gx0, gz0, half, step, in precomp, in b, out int lx0, out int lx1, out int lz0, out int lz1))
                        {
                            continue;
                        }

                        if (b.Kind == TerrainBrushKind.GradedTrack || b.Kind == TerrainBrushKind.Ramp)
                        {
                            for (int lz = lz0; lz <= lz1; lz++)
                            {
                                int gz = gz0 + lz;
                                int globalRow = gz * res + gx0;
                                int localRow = lz * side;
                                float wz = -half + gz * step;
                                for (int lx = lx0; lx <= lx1; lx++)
                                {
                                    float baseH = _sharedU16Heights is not null
                                        ? _baseMinY + _sharedU16Heights[globalRow + lx] * _baseScale
                                        : _heightmap![globalRow + lx];
                                    float wx = -half + (gx0 + lx) * step;
                                    float tdh, tw;
                                    if (b.Kind == TerrainBrushKind.GradedTrack)
                                    {
                                        EvaluateGradedTrackFast(in b, in precomp, wx, wz, baseH, out tdh, out tw);
                                    }
                                    else
                                    {
                                        EvaluateRampFast(in b, in precomp, wx, wz, baseH, out tdh, out tw);
                                    }
                                    int lIdx = localRow + lx;
                                    trackDhAccum![lIdx] += tdh;
                                    trackGeomWAccum![lIdx] += tw;
                                    if (tw > trackMaxGeomW![lIdx]) trackMaxGeomW[lIdx] = tw;
                                }
                            }
                        }
                        else if (b.Kind == TerrainBrushKind.Rubble)
                        {
                            for (int lz = lz0; lz <= lz1; lz++)
                            {
                                int localRow = lz * side;
                                float wz = -half + (gz0 + lz) * step;
                                for (int lx = lx0; lx <= lx1; lx++)
                                {
                                    float wx = -half + (gx0 + lx) * step;
                                    rubbleAccum![localRow + lx] += EvaluateBrushHeightFast(in b, in precomp, wx, wz);
                                }
                            }
                        }
                        else
                        {
                            for (int lz = lz0; lz <= lz1; lz++)
                            {
                                int localRow = lz * side;
                                float wz = -half + (gz0 + lz) * step;
                                for (int lx = lx0; lx <= lx1; lx++)
                                {
                                    float wx = -half + (gx0 + lx) * step;
                                    dst[localRow + lx] += EvaluateBrushHeightFast(in b, in precomp, wx, wz);
                                }
                            }
                        }
                    }

                    if (hasDynTrack)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            float w = trackGeomWAccum![i];
                            if (w > 1e-5f)
                            {
                                dst[i] += (trackDhAccum![i] / w) * trackMaxGeomW![i];
                            }
                        }
                    }

                    if (rubbleAccum is not null)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            float rd = rubbleAccum[i];
                            if (rd > 0f)
                            {
                                dst[i] += MathF.Min(1.10f, rd);
                            }
                        }
                    }
                    else if (staticRubble is not null)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            float rd = staticRubble[i];
                            if (rd > 0f)
                            {
                                dst[i] += MathF.Min(1.10f, rd);
                            }
                        }
                    }
                }
                finally
                {
                    if (rubbleAccum is not null) ArrayPool<float>.Shared.Return(rubbleAccum);
                    if (trackDhAccum is not null) ArrayPool<float>.Shared.Return(trackDhAccum);
                    if (trackGeomWAccum is not null) ArrayPool<float>.Shared.Return(trackGeomWAccum);
                    if (trackMaxGeomW is not null) ArrayPool<float>.Shared.Return(trackMaxGeomW);
                }
            }

            float minVal = float.PositiveInfinity;
            float maxVal = float.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                float clamped = Math.Clamp(dst[i], MapMinHeight, MapMaxHeight);
                dst[i] = clamped;
                if (clamped < minVal) minVal = clamped;
                if (clamped > maxVal) maxVal = clamped;
            }

            minY = float.IsPositiveInfinity(minVal) ? 0f : minVal;
            maxY = float.IsNegativeInfinity(maxVal) ? 0f : maxVal;
        }

        private float[] EnsureStaticTileHeights(int tx, int tz, int side, int gx0, int gz0, out float[]? staticRubble)
        {
            var cached = Volatile.Read(ref _staticTileHeights[tx, tz]);
            if (cached is not null)
            {
                staticRubble = _staticTileRubble[tx, tz];
                return cached;
            }

            int count = side * side;
            var staticH = new float[count];
            CopyBaseTileHeights(side, gx0, gz0, staticH);
            staticRubble = null;

            var staticBrushes = _staticStructuralTileBrushes[tx, tz];
            bool hasTracks = false;
            for (int bi = 0; bi < staticBrushes.Count; bi++)
            {
                var k = _brushes[staticBrushes[bi]].Kind;
                if (k == TerrainBrushKind.GradedTrack || k == TerrainBrushKind.Ramp)
                {
                    hasTracks = true;
                    break;
                }
            }

            float half = MapHalfExtent;
            float step = HeightmapCellSize;
            float[]? trackDhAccum = hasTracks ? ArrayPool<float>.Shared.Rent(count) : null;
            float[]? trackGeomWAccum = hasTracks ? ArrayPool<float>.Shared.Rent(count) : null;
            float[]? trackMaxGeomW = hasTracks ? ArrayPool<float>.Shared.Rent(count) : null;

            try
            {
                if (hasTracks)
                {
                    Array.Clear(trackDhAccum!, 0, count);
                    Array.Clear(trackGeomWAccum!, 0, count);
                    Array.Clear(trackMaxGeomW!, 0, count);

                    for (int bi = 0; bi < staticBrushes.Count; bi++)
                    {
                        int bIdx = staticBrushes[bi];
                        var b = _brushes[bIdx];
                        if (b.Kind != TerrainBrushKind.GradedTrack && b.Kind != TerrainBrushKind.Ramp)
                        {
                            continue;
                        }
                        var precomp = _brushPrecomps[bIdx];
                        if (!ComputeTileSampleAabb(side, gx0, gz0, half, step, in precomp, in b, out int lx0, out int lx1, out int lz0, out int lz1))
                        {
                            continue;
                        }
                        for (int lz = lz0; lz <= lz1; lz++)
                        {
                            int localRow = lz * side;
                            float wz = -half + (gz0 + lz) * step;
                            for (int lx = lx0; lx <= lx1; lx++)
                            {
                                float wx = -half + (gx0 + lx) * step;
                                int lIdx = localRow + lx;
                                float tdh, tw;
                                if (b.Kind == TerrainBrushKind.GradedTrack)
                                {
                                    EvaluateGradedTrackFast(in b, in precomp, wx, wz, staticH[lIdx], out tdh, out tw);
                                }
                                else
                                {
                                    EvaluateRampFast(in b, in precomp, wx, wz, staticH[lIdx], out tdh, out tw);
                                }
                                trackDhAccum![lIdx] += tdh;
                                trackGeomWAccum![lIdx] += tw;
                                if (tw > trackMaxGeomW![lIdx]) trackMaxGeomW[lIdx] = tw;
                            }
                        }
                    }
                }

                for (int bi = 0; bi < staticBrushes.Count; bi++)
                {
                    int bIdx = staticBrushes[bi];
                    var b = _brushes[bIdx];
                    if (b.Kind == TerrainBrushKind.GradedTrack || b.Kind == TerrainBrushKind.Ramp)
                    {
                        continue;
                    }
                    var precomp = _brushPrecomps[bIdx];
                    if (!ComputeTileSampleAabb(side, gx0, gz0, half, step, in precomp, in b, out int lx0, out int lx1, out int lz0, out int lz1))
                    {
                        continue;
                    }
                    if (b.Kind == TerrainBrushKind.Rubble)
                    {
                        staticRubble ??= new float[count];
                        for (int lz = lz0; lz <= lz1; lz++)
                        {
                            int localRow = lz * side;
                            float wz = -half + (gz0 + lz) * step;
                            for (int lx = lx0; lx <= lx1; lx++)
                            {
                                float wx = -half + (gx0 + lx) * step;
                                staticRubble[localRow + lx] += EvaluateBrushHeightFast(in b, in precomp, wx, wz);
                            }
                        }
                    }
                    else
                    {
                        for (int lz = lz0; lz <= lz1; lz++)
                        {
                            int localRow = lz * side;
                            float wz = -half + (gz0 + lz) * step;
                            for (int lx = lx0; lx <= lx1; lx++)
                            {
                                float wx = -half + (gx0 + lx) * step;
                                staticH[localRow + lx] += EvaluateBrushHeightFast(in b, in precomp, wx, wz);
                            }
                        }
                    }
                }

                if (hasTracks)
                {
                    for (int i = 0; i < count; i++)
                    {
                        float w = trackGeomWAccum![i];
                        if (w > 1e-5f)
                        {
                            staticH[i] += (trackDhAccum![i] / w) * trackMaxGeomW![i];
                        }
                    }
                }
            }
            finally
            {
                if (trackDhAccum is not null) ArrayPool<float>.Shared.Return(trackDhAccum);
                if (trackGeomWAccum is not null) ArrayPool<float>.Shared.Return(trackGeomWAccum);
                if (trackMaxGeomW is not null) ArrayPool<float>.Shared.Return(trackMaxGeomW);
            }

            _staticTileRubble[tx, tz] = staticRubble;
            Volatile.Write(ref _staticTileHeights[tx, tz], staticH);
            return staticH;
        }

        private void CopyBaseTileHeights(int side, int gx0, int gz0, Span<float> dst)
        {
            int res = HeightmapRes;
            if (_sharedU16Heights is not null)
            {
                for (int lz = 0; lz < side; lz++)
                {
                    int globalRow = (gz0 + lz) * res + gx0;
                    int localRow = lz * side;
                    for (int lx = 0; lx < side; lx++)
                    {
                        dst[localRow + lx] = _baseMinY + _sharedU16Heights[globalRow + lx] * _baseScale;
                    }
                }
            }
            else
            {
                for (int lz = 0; lz < side; lz++)
                {
                    int globalRow = (gz0 + lz) * res + gx0;
                    int localRow = lz * side;
                    _heightmap.AsSpan(globalRow, side).CopyTo(dst.Slice(localRow, side));
                }
            }
        }

        private static bool ComputeTileSampleAabb(
            int side,
            int gx0,
            int gz0,
            float half,
            float step,
            in BrushPrecomp precomp,
            in TerrainBrush brush,
            out int lx0,
            out int lx1,
            out int lz0,
            out int lz1)
        {
            float maxR = MathF.Sqrt(precomp.MaxRadiusSq);
            float invStep = 1f / step;
            lx0 = Math.Max(0, (int)MathF.Floor((brush.X - maxR + half) * invStep) - gx0 - 1);
            lx1 = Math.Min(side - 1, (int)MathF.Ceiling((brush.X + maxR + half) * invStep) - gx0 + 1);
            lz0 = Math.Max(0, (int)MathF.Floor((brush.Z - maxR + half) * invStep) - gz0 - 1);
            lz1 = Math.Min(side - 1, (int)MathF.Ceiling((brush.Z + maxR + half) * invStep) - gz0 + 1);
            return lx0 <= lx1 && lz0 <= lz1;
        }

        public void ClearDynamicScars()
        {
            if (_brushes.Count == 0)
            {
                return;
            }

            bool anyDynamic = false;
            bool anyStructural = false;
            var staticBrushes = new List<TerrainBrush>(_brushes.Count);
            for (int i = 0; i < _brushes.Count; i++)
            {
                if (_brushes[i].Dynamic)
                {
                    anyDynamic = true;
                    GetBrushTileBounds(_brushes[i], out int minTx, out int maxTx, out int minTz, out int maxTz);
                    bool isStructural = _brushes[i].Kind != TerrainBrushKind.Track && _brushes[i].Kind != TerrainBrushKind.Scorch;
                    for (int tz = minTz; tz <= maxTz; tz++)
                    {
                        for (int tx = minTx; tx <= maxTx; tx++)
                        {
                            VisualTileVersions[tx, tz]++;
                            if (isStructural)
                            {
                                StructuralTileVersions[tx, tz]++;
                                anyStructural = true;
                            }
                        }
                    }
                }
                else
                {
                    staticBrushes.Add(_brushes[i]);
                }
            }

            if (!anyDynamic)
            {
                return;
            }
            if (anyStructural)
            {
                StructuralVersion++;
            }

            _brushes.Clear();
            _brushPrecomps.Clear();
            _trackDecalSlots.Clear();
            _scorchDecalSlots.Clear();
            CombatScarCount = 0;
            for (int tz = 0; tz < TileGridCount; tz++)
            {
                for (int tx = 0; tx < TileGridCount; tx++)
                {
                    _tileBrushIndices[tx, tz].Clear();
                    _staticStructuralTileBrushes[tx, tz].Clear();
                    _dynamicStructuralTileBrushes[tx, tz].Clear();
                    Volatile.Write(ref _dynamicStructuralTileCounts[tx, tz], 0);
                }
            }
            for (int c = 0; c < AccelCellCount; c++)
            {
                _cellBrushIndices[c].Clear();
                _cellMaxHeight[c] = _cellBaseMaxHeight[c];
            }

            for (int i = 0; i < staticBrushes.Count; i++)
            {
                int idx = _brushes.Count;
                var b = staticBrushes[i];
                _brushes.Add(b);
                _brushPrecomps.Add(BrushPrecomp.From(in b));
                RegisterBrushInTiles(idx, in b, incrementTileVersion: false);
            }
        }

        public (float Nx, float Ny, float Nz) SampleNormal(float x, float z)
        {
            if (_groundCatalog is not null)
            {
                float half = MapHalfExtent;
                float cx = Math.Clamp(x, -half, half);
                float cz = Math.Clamp(z, -half, half);
                if (_groundCatalog.TrySampleGroundHighest(cx, cz, out _, out var bvhNormal, minNormalY: 0.25f) &&
                    bvhNormal.LengthSquared() > 1e-6f)
                {
                    bvhNormal = System.Numerics.Vector3.Normalize(bvhNormal);
                    return (bvhNormal.X, bvhNormal.Y, bvhNormal.Z);
                }
                return (0f, 1f, 0f);
            }

            const float eps = 0.5f;
            float hL = SampleHeight(x - eps, z);
            float hR = SampleHeight(x + eps, z);
            float hD = SampleHeight(x, z - eps);
            float hU = SampleHeight(x, z + eps);

            float nx = hL - hR;
            float ny = 2f * eps;
            float nz = hD - hU;
            float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-5f)
            {
                return (0f, 1f, 0f);
            }
            return (nx / len, ny / len, nz / len);
        }

        public bool Raycast(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            out float hitX, out float hitY, out float hitZ, out float hitDist)
        {
            float half = MapHalfExtent;
            float accelSize = AccelCellSize;

            float prevT = 0f;
            float prevDiff = oy - SampleHeight(ox, oz);
            if (prevDiff <= 0f)
            {
                hitX = ox;
                hitY = oy;
                hitZ = oz;
                hitDist = 0f;
                return true;
            }

            float t = 1.5f;
            while (prevT < maxDistance)
            {
                float ct = MathF.Min(t, maxDistance);
                float px = ox + dx * ct;
                float py = oy + dy * ct;
                float pz = oz + dz * ct;

                float cx = Math.Clamp(px, -half, half);
                float cz = Math.Clamp(pz, -half, half);
                WorldToAccelCell(cx, cz, out int acx, out int acz);
                float cellMax = _cellMaxHeight[acz * AccelGridCount + acx] + 0.02f;

                // Fast-skip consecutive cells strictly below the ray without sampling brushes
                while (py > cellMax + 0.02f &&
                       ct < maxDistance &&
                       px >= -half && px <= half &&
                       pz >= -half && pz <= half)
                {
                    float cellMinX = -half + acx * accelSize;
                    float cellMaxX = cellMinX + accelSize;
                    float cellMinZ = -half + acz * accelSize;
                    float cellMaxZ = cellMinZ + accelSize;
                    float txExit = dx > 1e-6f ? (cellMaxX - px) / dx : (dx < -1e-6f ? (cellMinX - px) / dx : float.PositiveInfinity);
                    float tzExit = dz > 1e-6f ? (cellMaxZ - pz) / dz : (dz < -1e-6f ? (cellMinZ - pz) / dz : float.PositiveInfinity);
                    float tExit = MathF.Min(txExit, tzExit);
                    float advance = MathF.Min(tExit + 0.02f, maxDistance - ct);
                    if (advance <= 0.02f)
                    {
                        break;
                    }
                    float ey = py + dy * advance;
                    if (ey <= cellMax + 0.02f)
                    {
                        break;
                    }
                    prevT = ct + MathF.Min(tExit, maxDistance - ct);
                    ct += advance;
                    px = ox + dx * ct;
                    py = oy + dy * ct;
                    pz = oz + dz * ct;
                    cx = Math.Clamp(px, -half, half);
                    cz = Math.Clamp(pz, -half, half);
                    WorldToAccelCell(cx, cz, out acx, out acz);
                    cellMax = _cellMaxHeight[acz * AccelGridCount + acx] + 0.02f;
                }

                if (py <= cellMax)
                {
                    float diff = py - SampleHeight(px, pz);
                    if (diff <= 0f)
                    {
                        // Binary refine between prevT and ct
                        float lo = prevT;
                        float hi = ct;
                        for (int iter = 0; iter < 5; iter++)
                        {
                            float mid = 0.5f * (lo + hi);
                            float mx = ox + dx * mid;
                            float my = oy + dy * mid;
                            float mz = oz + dz * mid;
                            if (my - SampleHeight(mx, mz) > 0f)
                            {
                                lo = mid;
                            }
                            else
                            {
                                hi = mid;
                            }
                        }

                        hitDist = 0.5f * (lo + hi);
                        hitX = ox + dx * hitDist;
                        hitZ = oz + dz * hitDist;
                        hitY = SampleHeight(hitX, hitZ);
                        return true;
                    }
                }

                prevT = ct;
                if (ct >= maxDistance)
                {
                    break;
                }

                float step = ct < 160f ? 1.5f : 2.5f;
                t = ct + step;
            }

            hitX = 0f;
            hitY = 0f;
            hitZ = 0f;
            hitDist = maxDistance;
            return false;
        }

        private void EvaluateDesertSalvagePadFast(
            in TerrainBrush b,
            in BrushPrecomp p,
            float worldX,
            float worldZ,
            float baseHere,
            out float dh,
            out float geomWeight)
        {
            float dx = worldX - b.X;
            float dz = worldZ - b.Z;
            if (dx * dx + dz * dz >= p.MaxRadiusSq)
            {
                dh = 0f;
                geomWeight = 0f;
                return;
            }

            float lx = dx * p.CosR + dz * p.SinR;
            float lz = -dx * p.SinR + dz * p.CosR;
            float u = lx * p.InvRx;
            float v = lz * p.InvRz;
            float r2 = u * u + v * v;
            if (r2 >= 1f)
            {
                dh = 0f;
                geomWeight = 0f;
                return;
            }

            float r = MathF.Sqrt(r2);
            float t = Math.Clamp((r - 0.55f) / 0.45f, 0f, 1f);
            float w = 1f - t * t * (3f - 2f * t);
            float baseCenter = EvaluateDesertBaseHeight(b.X, b.Z, _desertSeedOffsetX, _desertSeedOffsetZ);
            dh = (baseCenter + b.HeightDelta - baseHere) * w;
            geomWeight = w;
        }

        private void EvaluateGradedTrackFast(
            in TerrainBrush b,
            in BrushPrecomp p,
            float worldX,
            float worldZ,
            float baseHeightAtPix,
            out float dh,
            out float geomWeight)
        {
            float dx = worldX - b.X;
            float dz = worldZ - b.Z;
            if (dx * dx + dz * dz >= p.MaxRadiusSq)
            {
                dh = 0f;
                geomWeight = 0f;
                return;
            }

            float lx = dx * p.CosR + dz * p.SinR;
            float lz = -dx * p.SinR + dz * p.CosR;
            float halfLen = MathF.Max(0.1f, b.RadiusX);
            float endGap = MathF.Max(0f, MathF.Abs(lx) - halfLen);
            float d = MathF.Sqrt(endGap * endGap + lz * lz) * p.InvRz;
            if (d >= 1f)
            {
                dh = 0f;
                geomWeight = 0f;
                return;
            }

            float sAlong = Math.Clamp(lx, -halfLen, halfLen);
            float px = b.X + sAlong * p.CosR;
            float pz = b.Z + sAlong * p.SinR;
            float hAxis = SampleBaseHeight(px, pz);

            float tBed = Math.Clamp((d - 0.55f) / 0.37f, 0f, 1f);
            float bedW = 1f - tBed * tBed * (3f - 2f * tBed);
            float tBerm = Math.Clamp((d - 0.65f) / 0.35f, 0f, 1f);
            float sBerm = MathF.Sin(MathF.PI * tBerm);
            float bermW = sBerm * sBerm;

            float gradeWeight = Math.Clamp(b.Metallic, 0f, 1f);
            const float bermScale = 0.22f;
            dh = (hAxis + b.HeightDelta - baseHeightAtPix) * (bedW * gradeWeight) + bermScale * bermW * gradeWeight;
            geomWeight = MathF.Max(bedW, bermW);
        }

        private void EvaluateRampFast(
            in TerrainBrush b,
            in BrushPrecomp p,
            float worldX,
            float worldZ,
            float baseHeightAtPix,
            out float dh,
            out float geomWeight)
        {
            float dx = worldX - b.X;
            float dz = worldZ - b.Z;
            if (dx * dx + dz * dz >= p.MaxRadiusSq)
            {
                dh = 0f;
                geomWeight = 0f;
                return;
            }

            float lx = dx * p.CosR + dz * p.SinR;
            float lz = -dx * p.SinR + dz * p.CosR;
            float halfLen = MathF.Max(0.1f, b.RadiusX);
            float endGap = MathF.Max(0f, MathF.Abs(lx) - halfLen);
            float d = MathF.Sqrt(endGap * endGap + lz * lz) * p.InvRz;
            if (d >= 1f)
            {
                dh = 0f;
                geomWeight = 0f;
                return;
            }

            float sAlong = Math.Clamp(lx, -halfLen, halfLen);
            float t = (sAlong + halfLen) / (2f * halfLen);
            float hA = SampleBaseHeight(b.X - halfLen * p.CosR, b.Z - halfLen * p.SinR);
            float hB = SampleBaseHeight(b.X + halfLen * p.CosR, b.Z + halfLen * p.SinR);
            float hAxis = hA + (hB - hA) * t;

            float tBed = Math.Clamp((d - 0.55f) / 0.37f, 0f, 1f);
            float bedW = 1f - tBed * tBed * (3f - 2f * tBed);
            float tBerm = Math.Clamp((d - 0.65f) / 0.35f, 0f, 1f);
            float sBerm = MathF.Sin(MathF.PI * tBerm);
            float bermW = sBerm * sBerm;

            float gradeWeight = Math.Clamp(b.Metallic, 0f, 1f);
            const float bermScale = 0.22f;
            dh = (hAxis + b.HeightDelta - baseHeightAtPix) * (bedW * gradeWeight) + bermScale * bermW * gradeWeight;
            geomWeight = MathF.Max(bedW, bermW);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static float EvaluateBrushHeightFast(in TerrainBrush b, in BrushPrecomp p, float worldX, float worldZ)
        {
            float dx = worldX - b.X;
            float dz = worldZ - b.Z;
            if (dx * dx + dz * dz >= p.MaxRadiusSq)
            {
                return 0f;
            }

            float lx = dx * p.CosR + dz * p.SinR;
            float lz = -dx * p.SinR + dz * p.CosR;

            float u = lx * p.InvRx;
            float v = lz * p.InvRz;
            float r2 = u * u + v * v;
            if (r2 >= 1f)
            {
                return 0f;
            }

            return EvaluateBrushKernel(in b, u, v, r2, worldX, worldZ);
        }

        public static float EvaluateBrushHeight(in TerrainBrush b, float worldX, float worldZ)
        {
            float dx = worldX - b.X;
            float dz = worldZ - b.Z;
            float cosR = MathF.Cos(b.RotationRad);
            float sinR = MathF.Sin(b.RotationRad);
            float lx = dx * cosR + dz * sinR;
            float lz = -dx * sinR + dz * cosR;

            float u = lx / MathF.Max(0.1f, b.RadiusX);
            float v = lz / MathF.Max(0.1f, b.RadiusZ);
            float r2 = u * u + v * v;
            if (r2 >= 1f)
            {
                return 0f;
            }

            return EvaluateBrushKernel(in b, u, v, r2, worldX, worldZ);
        }

        private static float EvaluateBrushKernel(in TerrainBrush b, float u, float v, float r2, float worldX, float worldZ)
        {
            switch (b.Kind)
            {
                case TerrainBrushKind.DuneRidge:
                {
                    float env = 1f - r2;
                    env *= env;
                    float ridgeBase = MathF.Max(0f, 1f - MathF.Abs(u));
                    float ridge = ridgeBase > 1e-6f ? MathF.Pow(ridgeBase, 1.45f) : 0f;
                    float asym = 1f + 0.32f * u;
                    return b.HeightDelta * env * (0.35f + 0.65f * ridge) * asym;
                }
                case TerrainBrushKind.Mesa:
                {
                    float r = MathF.Sqrt(r2);
                    float w1 = MathF.Sin(worldX * 0.068f + worldZ * 0.041f + b.X * 0.11f);
                    float w2 = MathF.Cos(worldX * -0.052f + worldZ * 0.089f + w1 * 1.15f);
                    float w3 = MathF.Sin(worldX * 0.135f - worldZ * 0.112f + b.Z * 0.07f);
                    float rockRib = (0.068f * w1 + 0.042f * w2 + 0.025f * w3) * Math.Clamp(r * (1f - r) * 4f, 0f, 1f);
                    float rEff = Math.Clamp(r + rockRib, 0f, 1f);
                    float t = Math.Clamp((1f - rEff) / 0.48f, 0f, 1f);
                    float plateau = t * t * (3f - 2f * t);
                    float ledge = Math.Clamp(plateau - 0.026f * MathF.Sin(plateau * 14.5f + w1 * 1.4f) * plateau * (1f - plateau) * 4f, 0f, 1f);
                    return b.HeightDelta * ledge;
                }
                case TerrainBrushKind.SalvagePad:
                case TerrainBrushKind.Road:
                case TerrainBrushKind.Track:
                {
                    float env = 1f - r2;
                    return b.HeightDelta * env * env;
                }
                case TerrainBrushKind.Crater:
                {
                    float r = MathF.Sqrt(r2);
                    float depth = MathF.Abs(b.HeightDelta);
                    float pitT = Math.Clamp(1f - r / 0.62f, 0f, 1f);
                    float pit = -depth * pitT * pitT * (3f - 2f * pitT);
                    float rimT = MathF.Sin(MathF.PI * Math.Clamp((r - 0.55f) / 0.45f, 0f, 1f));
                    float theta = r2 > 1e-8f ? MathF.Atan2(v, u) : 0f;
                    float rimRay = 0.80f + 0.20f * MathF.Cos(theta * 7.0f + MathF.Sin(theta * 3.0f) * 1.4f);
                    float rim = (0.32f * depth) * rimT * rimT * rimRay;
                    return pit + rim;
                }
                case TerrainBrushKind.Rubble:
                {
                    float env = 1f - r2;
                    env *= env;
                    float w1 = 0.5f + 0.5f * MathF.Cos(worldX * 2.35f + worldZ * 1.65f);
                    float w2 = 0.5f + 0.5f * MathF.Sin(worldX * -1.85f + worldZ * 2.60f + w1 * 1.4f);
                    float w3 = 0.5f + 0.5f * MathF.Cos(worldX * 4.10f - worldZ * 3.30f);
                    float rockRelief = Math.Clamp(0.42f + 0.30f * w1 + 0.18f * w2 + 0.10f * w3, 0.45f, 1.0f);
                    float tCore = Math.Clamp((r2 - 0.02f) / (0.18f - 0.02f), 0f, 1f);
                    float centerCore = 1f - tCore * tCore * (3f - 2f * tCore);
                    float coreTarget = MathF.Max(rockRelief, 0.78f);
                    float mound = rockRelief + (coreTarget - rockRelief) * centerCore;
                    return b.HeightDelta * env * mound;
                }
                default:
                    return 0f;
            }
        }

        private TerrainBrush AddBrush(TerrainBrush template)
        {
            var brush = template with { Id = _nextBrushId++ };
            int index = _brushes.Count;
            _brushes.Add(brush);
            _brushPrecomps.Add(BrushPrecomp.From(in brush));
            RegisterBrushInTiles(index, in brush, incrementTileVersion: true);
            if (brush.Dynamic)
            {
                CombatScarCount++;
            }
            return brush;
        }

        private TerrainBrush SetDynamicDecal(TerrainBrush template, Queue<int> decalSlots, int maxDecals)
        {
            var brush = template with { Id = _nextBrushId++ };
            if (decalSlots.Count >= maxDecals)
            {
                int slot = decalSlots.Dequeue();
                var prev = _brushes[slot];
                UnregisterBrushFromTiles(slot, in prev);
                _brushes[slot] = brush;
                _brushPrecomps[slot] = BrushPrecomp.From(in brush);
                RegisterBrushInTiles(slot, in brush, incrementTileVersion: true);
                decalSlots.Enqueue(slot);
                return brush;
            }

            int index = _brushes.Count;
            _brushes.Add(brush);
            _brushPrecomps.Add(BrushPrecomp.From(in brush));
            RegisterBrushInTiles(index, in brush, incrementTileVersion: true);
            decalSlots.Enqueue(index);
            CombatScarCount++;
            return brush;
        }

        private bool TryGetBrushCellBounds(
            in TerrainBrush b,
            in BrushPrecomp p,
            int cx, int cz,
            out float cellMaxPositiveHeight)
        {
            float half = MapHalfExtent;
            float accelSize = AccelCellSize;
            float minX = -half + cx * accelSize;
            float maxX = minX + accelSize;
            float minZ = -half + cz * accelSize;
            float maxZ = minZ + accelSize;

            // Project all 4 cell corners into brush local (lx, lz)
            float dx0 = minX - b.X, dx1 = maxX - b.X;
            float dz0 = minZ - b.Z, dz1 = maxZ - b.Z;
            float lx00 = dx0 * p.CosR + dz0 * p.SinR;
            float lx10 = dx1 * p.CosR + dz0 * p.SinR;
            float lx01 = dx0 * p.CosR + dz1 * p.SinR;
            float lx11 = dx1 * p.CosR + dz1 * p.SinR;

            float lz00 = -dx0 * p.SinR + dz0 * p.CosR;
            float lz10 = -dx1 * p.SinR + dz0 * p.CosR;
            float lz01 = -dx0 * p.SinR + dz1 * p.CosR;
            float lz11 = -dx1 * p.SinR + dz1 * p.CosR;

            float minLx = MathF.Min(MathF.Min(lx00, lx10), MathF.Min(lx01, lx11));
            float maxLx = MathF.Max(MathF.Max(lx00, lx10), MathF.Max(lx01, lx11));
            float minLz = MathF.Min(MathF.Min(lz00, lz10), MathF.Min(lz01, lz11));
            float maxLz = MathF.Max(MathF.Max(lz00, lz10), MathF.Max(lz01, lz11));

            float absMinLx = (minLx <= 0f && maxLx >= 0f) ? 0f : MathF.Min(MathF.Abs(minLx), MathF.Abs(maxLx));
            float absMinLz = (minLz <= 0f && maxLz >= 0f) ? 0f : MathF.Min(MathF.Abs(minLz), MathF.Abs(maxLz));

            if (b.Kind == TerrainBrushKind.GradedTrack || b.Kind == TerrainBrushKind.Ramp)
            {
                float halfLen = MathF.Max(0.1f, b.RadiusX);
                float endGap = MathF.Max(0f, absMinLx - halfLen);
                float dCap = MathF.Sqrt(endGap * endGap + absMinLz * absMinLz) * p.InvRz;
                if (dCap >= 1f)
                {
                    cellMaxPositiveHeight = 0f;
                    return false;
                }
                if (b.Kind == TerrainBrushKind.Ramp)
                {
                    float hA = SampleBaseHeight(b.X - halfLen * p.CosR, b.Z - halfLen * p.SinR);
                    float hB = SampleBaseHeight(b.X + halfLen * p.CosR, b.Z + halfLen * p.SinR);
                    float topY = MathF.Max(hA, hB) + MathF.Max(0f, b.HeightDelta) + 0.25f;
                    float baseCellMax = _cellBaseMaxHeight[cz * AccelGridCount + cx];
                    cellMaxPositiveHeight = MathF.Max(6.0f, topY - baseCellMax);
                }
                else
                {
                    cellMaxPositiveHeight = 6.0f;
                }
                return true;
            }

            float minU = absMinLx * p.InvRx;
            float minV = absMinLz * p.InvRz;
            float minR2 = minU * minU + minV * minV;
            if (minR2 >= 1f)
            {
                cellMaxPositiveHeight = 0f;
                return false;
            }

            switch (b.Kind)
            {
                case TerrainBrushKind.DuneRidge:
                {
                    if (b.HeightDelta <= 0f)
                    {
                        cellMaxPositiveHeight = 0f;
                    }
                    else
                    {
                        float env = 1f - minR2;
                        env *= env;
                        float ridgeBase = MathF.Max(0f, 1f - minU);
                        float ridge = ridgeBase > 1e-6f ? MathF.Pow(ridgeBase, 1.45f) : 0f;
                        float maxAsym = MathF.Max(0f, 1f + 0.32f * (maxLx * p.InvRx));
                        cellMaxPositiveHeight = b.HeightDelta * env * (0.35f + 0.65f * ridge) * maxAsym;
                    }
                    break;
                }
                case TerrainBrushKind.Mesa:
                {
                    if (b.HeightDelta <= 0f)
                    {
                        cellMaxPositiveHeight = 0f;
                    }
                    else
                    {
                        float r = MathF.Sqrt(minR2);
                        float rMinEff = MathF.Max(0f, r - 0.15f);
                        float t = Math.Clamp((1f - rMinEff) / 0.48f, 0f, 1f);
                        cellMaxPositiveHeight = b.HeightDelta * t * t * (3f - 2f * t);
                    }
                    break;
                }
                case TerrainBrushKind.SalvagePad:
                {
                    if (_desertProceduralBase)
                    {
                        float r = MathF.Sqrt(minR2);
                        float t = Math.Clamp((r - 0.55f) / 0.45f, 0f, 1f);
                        float w = 1f - t * t * (3f - 2f * t);
                        cellMaxPositiveHeight = (MathF.Max(0f, b.HeightDelta) + MathF.Max(b.RadiusX, b.RadiusZ) * 0.42f) * w;
                    }
                    else if (b.HeightDelta <= 0f)
                    {
                        cellMaxPositiveHeight = 0f;
                    }
                    else
                    {
                        float env = 1f - minR2;
                        cellMaxPositiveHeight = b.HeightDelta * env * env;
                    }
                    break;
                }
                case TerrainBrushKind.Road:
                case TerrainBrushKind.Track:
                {
                    if (b.HeightDelta <= 0f)
                    {
                        cellMaxPositiveHeight = 0f;
                    }
                    else
                    {
                        float env = 1f - minR2;
                        cellMaxPositiveHeight = b.HeightDelta * env * env;
                    }
                    break;
                }
                case TerrainBrushKind.Crater:
                    cellMaxPositiveHeight = 0.33f * MathF.Abs(b.HeightDelta);
                    break;
                case TerrainBrushKind.Rubble:
                {
                    float env = 1f - minR2;
                    cellMaxPositiveHeight = MathF.Max(0f, b.HeightDelta) * env * env;
                    break;
                }
                default:
                    cellMaxPositiveHeight = 0f;
                    break;
            }

            return true;
        }

        private void RecomputeCellMaxHeight(int cx, int cz)
        {
            int cellIdx = cz * AccelGridCount + cx;
            float sum = _cellBaseMaxHeight[cellIdx];
            var indices = _cellBrushIndices[cellIdx];
            for (int i = 0; i < indices.Count; i++)
            {
                int bIdx = indices[i];
                if (TryGetBrushCellBounds(_brushes[bIdx], _brushPrecomps[bIdx], cx, cz, out float h))
                {
                    sum += h;
                }
            }
            _cellMaxHeight[cellIdx] = Math.Min(MapMaxHeight, sum);
        }

        private void RegisterBrushInTiles(int index, in TerrainBrush brush, bool incrementTileVersion)
        {
            bool isStructural = brush.Kind != TerrainBrushKind.Track && brush.Kind != TerrainBrushKind.Scorch;
            bool bumpedStructural = false;
            GetBrushTileBounds(in brush, out int minTx, out int maxTx, out int minTz, out int maxTz);
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    _tileBrushIndices[tx, tz].Add(index);
                    if (isStructural)
                    {
                        if (brush.Dynamic)
                        {
                            _dynamicStructuralTileBrushes[tx, tz].Add(index);
                            Volatile.Write(ref _dynamicStructuralTileCounts[tx, tz], _dynamicStructuralTileBrushes[tx, tz].Count);
                        }
                        else
                        {
                            _staticStructuralTileBrushes[tx, tz].Add(index);
                            if (incrementTileVersion)
                            {
                                _staticTileHeights[tx, tz] = null;
                                _staticTileRubble[tx, tz] = null;
                            }
                        }
                    }
                    if (incrementTileVersion)
                    {
                        VisualTileVersions[tx, tz]++;
                        if (isStructural)
                        {
                            StructuralTileVersions[tx, tz]++;
                            bumpedStructural = true;
                        }
                    }
                }
            }
            if (bumpedStructural)
            {
                StructuralVersion++;
            }

            if (isStructural)
            {
                var precomp = _brushPrecomps[index];
                GetBrushAccelBounds(in brush, out int minCx, out int maxCx, out int minCz, out int maxCz);
                for (int cz = minCz; cz <= maxCz; cz++)
                {
                    for (int cx = minCx; cx <= maxCx; cx++)
                    {
                        if (TryGetBrushCellBounds(in brush, in precomp, cx, cz, out float cellMaxPos))
                        {
                            int cellIdx = cz * AccelGridCount + cx;
                            _cellBrushIndices[cellIdx].Add(index);
                            _cellMaxHeight[cellIdx] = Math.Min(MapMaxHeight, _cellMaxHeight[cellIdx] + cellMaxPos);
                        }
                    }
                }
            }
        }

        private void UnregisterBrushFromTiles(int index, in TerrainBrush brush)
        {
            bool isStructural = brush.Kind != TerrainBrushKind.Track && brush.Kind != TerrainBrushKind.Scorch;
            bool bumpedStructural = false;
            GetBrushTileBounds(in brush, out int minTx, out int maxTx, out int minTz, out int maxTz);
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    _tileBrushIndices[tx, tz].Remove(index);
                    VisualTileVersions[tx, tz]++;
                    if (isStructural)
                    {
                        if (brush.Dynamic)
                        {
                            _dynamicStructuralTileBrushes[tx, tz].Remove(index);
                            Volatile.Write(ref _dynamicStructuralTileCounts[tx, tz], _dynamicStructuralTileBrushes[tx, tz].Count);
                        }
                        else
                        {
                            _staticStructuralTileBrushes[tx, tz].Remove(index);
                            _staticTileHeights[tx, tz] = null;
                            _staticTileRubble[tx, tz] = null;
                        }
                        StructuralTileVersions[tx, tz]++;
                        bumpedStructural = true;
                    }
                }
            }
            if (bumpedStructural)
            {
                StructuralVersion++;
            }

            if (isStructural)
            {
                GetBrushAccelBounds(in brush, out int minCx, out int maxCx, out int minCz, out int maxCz);
                for (int cz = minCz; cz <= maxCz; cz++)
                {
                    for (int cx = minCx; cx <= maxCx; cx++)
                    {
                        int cellIdx = cz * AccelGridCount + cx;
                        _cellBrushIndices[cellIdx].Remove(index);
                        RecomputeCellMaxHeight(cx, cz);
                    }
                }
            }
        }

        private void GetBrushAccelBounds(in TerrainBrush brush, out int minCx, out int maxCx, out int minCz, out int maxCz)
        {
            float half = MapHalfExtent;
            float extent = (brush.Kind == TerrainBrushKind.GradedTrack || brush.Kind == TerrainBrushKind.Ramp)
                ? brush.RadiusX + brush.RadiusZ + 0.25f
                : MathF.Max(0.1f, MathF.Max(brush.RadiusX, brush.RadiusZ)) + 0.1f;
            WorldToAccelCell(Math.Clamp(brush.X - extent, -half, half), Math.Clamp(brush.Z - extent, -half, half), out minCx, out minCz);
            WorldToAccelCell(Math.Clamp(brush.X + extent, -half, half), Math.Clamp(brush.Z + extent, -half, half), out maxCx, out maxCz);
        }

        private void WorldToAccelCell(float x, float z, out int cx, out int cz)
        {
            float half = MapHalfExtent;
            float accelSize = AccelCellSize;
            float nx = (x + half) / accelSize;
            float nz = (z + half) / accelSize;
            cx = Math.Clamp((int)MathF.Floor(nx), 0, AccelGridCount - 1);
            cz = Math.Clamp((int)MathF.Floor(nz), 0, AccelGridCount - 1);
        }

        private void GetBrushTileBounds(in TerrainBrush brush, out int minTx, out int maxTx, out int minTz, out int maxTz)
        {
            const float gutterPaddingMeters = 3.5f;
            float half = MapHalfExtent;
            float extent = (brush.Kind == TerrainBrushKind.GradedTrack || brush.Kind == TerrainBrushKind.Ramp)
                ? brush.RadiusX + brush.RadiusZ + gutterPaddingMeters
                : MathF.Sqrt(brush.RadiusX * brush.RadiusX + brush.RadiusZ * brush.RadiusZ) + gutterPaddingMeters;
            float minX = brush.X - extent;
            float maxX = brush.X + extent;
            float minZ = brush.Z - extent;
            float maxZ = brush.Z + extent;

            MapWorldToTile(Math.Clamp(minX, -half, half), Math.Clamp(minZ, -half, half), out minTx, out minTz);
            MapWorldToTile(Math.Clamp(maxX, -half, half), Math.Clamp(maxZ, -half, half), out maxTx, out maxTz);
        }

        public void MapWorldToTile(float x, float z, out int tx, out int tz)
        {
            float nx = (x + MapHalfExtent) / MapTileSize;
            float nz = (z + MapHalfExtent) / MapTileSize;
            tx = Math.Clamp((int)MathF.Floor(nx), 0, TileGridCount - 1);
            tz = Math.Clamp((int)MathF.Floor(nz), 0, TileGridCount - 1);
        }

        public static void WorldToTile(float x, float z, out int tx, out int tz)
        {
            float nx = (x + HalfExtent) / TileSize;
            float nz = (z + HalfExtent) / TileSize;
            tx = Math.Clamp((int)MathF.Floor(nx), 0, DesertTileGridCount - 1);
            tz = Math.Clamp((int)MathF.Floor(nz), 0, DesertTileGridCount - 1);
        }

        public const int RequiredSionGpuScarTiles = 256;

        public static float PackGpuBrushKind(TerrainBrushKind kind, float metallic)
        {
            float w = (kind == TerrainBrushKind.GradedTrack || kind == TerrainBrushKind.Ramp)
                ? Math.Clamp(metallic, 0f, 1f) * 0.5f
                : 0f;
            return (float)(int)kind + w;
        }

        private static bool IsBrushClearOfMesas(in TerrainBrush candidate, IReadOnlyList<TerrainBrush> existing)
        {
            float candR = MathF.Max(candidate.RadiusX, candidate.RadiusZ);
            for (int i = 0; i < existing.Count; i++)
            {
                var m = existing[i];
                if (m.Kind != TerrainBrushKind.Mesa)
                {
                    continue;
                }
                float minDist = candR + MathF.Max(m.RadiusX, m.RadiusZ) + 24f;
                float dx = candidate.X - m.X;
                float dz = candidate.Z - m.Z;
                if (dx * dx + dz * dz < minDist * minDist)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsBrushClearOfCover(in TerrainBrush candidate, IReadOnlyList<ArenaBoxSpec> coverBoxes)
        {
            if (MathF.Abs(EvaluateBrushHeight(in candidate, 0f, 0f)) > 0.25f)
            {
                return false;
            }

            const float margin = 2.0f;
            for (int i = 0; i < coverBoxes.Count; i++)
            {
                var c = coverBoxes[i];
                float hx = c.HalfX + margin;
                float hz = c.HalfZ + margin;

                if (MathF.Abs(EvaluateBrushHeight(in candidate, c.X, c.Z)) > 0.25f ||
                    MathF.Abs(EvaluateBrushHeight(in candidate, c.X - hx, c.Z - hz)) > 0.25f ||
                    MathF.Abs(EvaluateBrushHeight(in candidate, c.X + hx, c.Z - hz)) > 0.25f ||
                    MathF.Abs(EvaluateBrushHeight(in candidate, c.X - hx, c.Z + hz)) > 0.25f ||
                    MathF.Abs(EvaluateBrushHeight(in candidate, c.X + hx, c.Z + hz)) > 0.25f)
                {
                    return false;
                }
            }
            return true;
        }
    }
}
