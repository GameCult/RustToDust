using System;
using System.Collections.Generic;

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
        Scorch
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
        public const float ArenaSize = 1536f;
        public const float HalfExtent = 768f;
        public const int TileGridCount = 8;
        public const float TileSize = ArenaSize / TileGridCount; // 192m
        public const float MinWorldHeight = -18f;
        public const float MaxWorldHeight = 52f;
        public const float HeightSpan = MaxWorldHeight - MinWorldHeight; // 70m
        public const int MaxDynamicDecals = 256;

        private readonly record struct BrushPrecomp(
            float CosR,
            float SinR,
            float InvRx,
            float InvRz,
            float MaxRadiusSq)
        {
            public static BrushPrecomp From(in TerrainBrush b)
            {
                float maxR = MathF.Max(0.1f, MathF.Max(b.RadiusX, b.RadiusZ));
                return new BrushPrecomp(
                    MathF.Cos(b.RotationRad),
                    MathF.Sin(b.RotationRad),
                    1f / MathF.Max(0.1f, b.RadiusX),
                    1f / MathF.Max(0.1f, b.RadiusZ),
                    maxR * maxR);
            }
        }

        private readonly List<TerrainBrush> _brushes = new();
        private readonly List<BrushPrecomp> _brushPrecomps = new();
        private readonly List<int>[,] _tileBrushIndices = new List<int>[TileGridCount, TileGridCount];
        private readonly float[,] _tileMaxHeight = new float[TileGridCount, TileGridCount];
        private readonly Queue<int> _dynamicDecalSlots = new();
        private int _nextBrushId = 1;

        public TerrainField(ulong seed)
        {
            Seed = seed;
            TileVersions = new int[TileGridCount, TileGridCount];
            for (int tz = 0; tz < TileGridCount; tz++)
            {
                for (int tx = 0; tx < TileGridCount; tx++)
                {
                    _tileBrushIndices[tx, tz] = new List<int>(32);
                }
            }
        }

        public ulong Seed { get; }
        public IReadOnlyList<TerrainBrush> Brushes => _brushes;
        public int[,] TileVersions { get; }
        public ulong DirtyTileMask { get; private set; }

        public void ClearDirtyMask() => DirtyTileMask = 0UL;

        public IReadOnlyList<int> GetTileBrushIndices(int tx, int tz) => _tileBrushIndices[tx, tz];

        public static TerrainField Generate(ulong seed, IReadOnlyList<ArenaBoxSpec> coverBoxes)
        {
            var field = new TerrainField(seed);
            var rng = new Random((int)(seed ^ (seed >> 32)));

            // 1. Flat compacted salvage pads around cover ruins & center plaza (keeps cover seated cleanly near ~0m)
            field.AddBrush(new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.SalvagePad,
                X: 0f,
                Z: 0f,
                RotationRad: 0f,
                RadiusX: 28f,
                RadiusZ: 28f,
                HeightDelta: 0.20f,
                Roughness: 0.90f,
                Metallic: 0.05f,
                AlbedoR: 0.44f,
                AlbedoG: 0.40f,
                AlbedoB: 0.35f,
                Dynamic: false));

            for (int i = 0; i < coverBoxes.Count; i++)
            {
                var box = coverBoxes[i];
                float padR = MathF.Max(box.HalfX, box.HalfZ) + 12f;
                field.AddBrush(new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.SalvagePad,
                    X: box.X,
                    Z: box.Z,
                    RotationRad: 0f,
                    RadiusX: padR,
                    RadiusZ: padR,
                    HeightDelta: 0.10f + (float)rng.NextDouble() * 0.25f,
                    Roughness: 0.92f,
                    Metallic: 0.04f,
                    AlbedoR: 0.42f,
                    AlbedoG: 0.38f,
                    AlbedoB: 0.34f,
                    Dynamic: false));
            }

            // 2. Dirt track ring segments around the mid-valley loop (r ~ 260..290m)
            const int roadCount = 16;
            for (int i = 0; i < roadCount; i++)
            {
                float angle = (i / (float)roadCount) * MathF.Tau + 0.14f;
                float r = 275f + (float)(rng.NextDouble() * 20.0 - 10.0);
                float rx = MathF.Cos(angle) * r;
                float rz = MathF.Sin(angle) * r;
                float tangentRot = angle + MathF.PI * 0.5f;
                field.AddBrush(new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.Road,
                    X: rx,
                    Z: rz,
                    RotationRad: tangentRot,
                    RadiusX: 64f,
                    RadiusZ: 11f,
                    HeightDelta: -0.22f,
                    Roughness: 0.94f,
                    Metallic: 0.02f,
                    AlbedoR: 0.56f,
                    AlbedoG: 0.40f,
                    AlbedoB: 0.25f,
                    Dynamic: false));
            }

            // 3. Tall flat-topped rust mesas & buttes (+22m..+44m, radius 45..110m) for huge landmarks and full hull-down cover
            int mesaCount = 0;
            int attempts = 0;
            while (mesaCount < 14 && attempts < 500)
            {
                attempts++;
                float angle = (float)(rng.NextDouble() * MathF.Tau);
                float dist = 125f + (float)rng.NextDouble() * 520f;
                float x = MathF.Cos(angle) * dist;
                float z = MathF.Sin(angle) * dist;
                float rx = 45f + (float)rng.NextDouble() * 65f;
                float rz = 45f + (float)rng.NextDouble() * 65f;

                if (MathF.Abs(field.SampleHeight(x, z)) > 4.0f)
                {
                    continue;
                }

                var candidate = new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.Mesa,
                    X: x,
                    Z: z,
                    RotationRad: (float)(rng.NextDouble() * MathF.PI),
                    RadiusX: rx,
                    RadiusZ: rz,
                    HeightDelta: 22f + (float)rng.NextDouble() * 22f,
                    Roughness: 0.86f,
                    Metallic: 0.08f,
                    AlbedoR: 0.48f,
                    AlbedoG: 0.25f,
                    AlbedoB: 0.17f,
                    Dynamic: false);

                if (!IsBrushClearOfCover(in candidate, coverBoxes))
                {
                    continue;
                }

                field.AddBrush(candidate);
                mesaCount++;
            }

            // 4. Sweeping high sand dune ridges (+10m..+26m, RadiusX 90..180m, RadiusZ 30..65m) forming blind crests
            int duneCount = 0;
            attempts = 0;
            while (duneCount < 30 && attempts < 700)
            {
                attempts++;
                float x = (float)(rng.NextDouble() * 1280.0 - 640.0);
                float z = (float)(rng.NextDouble() * 1280.0 - 640.0);
                float radiusX = 90f + (float)rng.NextDouble() * 90f;
                float radiusZ = 30f + (float)rng.NextDouble() * 35f;

                if (field.SampleHeight(x, z) > 15f)
                {
                    continue;
                }

                float heightDelta = 10f + (float)rng.NextDouble() * 16f;
                float rot = (float)(rng.NextDouble() * MathF.PI);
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

            // 5. Deep dry canyons / arroyos (-8m..-16m carved washes) letting buggies run concealed below the skyline
            int canyonCount = 0;
            attempts = 0;
            while (canyonCount < 12 && attempts < 450)
            {
                attempts++;
                float x = (float)(rng.NextDouble() * 1160.0 - 580.0);
                float z = (float)(rng.NextDouble() * 1160.0 - 580.0);
                float radiusX = 42f + (float)rng.NextDouble() * 34f;
                float radiusZ = 115f + (float)rng.NextDouble() * 85f;

                float curH = field.SampleHeight(x, z);
                if (curH < -2.5f || curH > 12f)
                {
                    continue;
                }

                float heightDelta = -(8f + (float)rng.NextDouble() * 7.5f);
                float rot = (float)(rng.NextDouble() * MathF.PI);
                var candidate = new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.DuneRidge,
                    X: x,
                    Z: z,
                    RotationRad: rot,
                    RadiusX: radiusX,
                    RadiusZ: radiusZ,
                    HeightDelta: heightDelta,
                    Roughness: 0.96f,
                    Metallic: 0.02f,
                    AlbedoR: 0.54f,
                    AlbedoG: 0.38f,
                    AlbedoB: 0.25f,
                    Dynamic: false);

                if (!IsBrushClearOfCover(in candidate, coverBoxes))
                {
                    continue;
                }

                field.AddBrush(candidate);
                canyonCount++;
            }

            // Bump all initial tile versions to 1 so clients detect initial bake needed
            for (int tz = 0; tz < TileGridCount; tz++)
            {
                for (int tx = 0; tx < TileGridCount; tx++)
                {
                    field.TileVersions[tx, tz] = 1;
                    field.DirtyTileMask |= 1UL << (tz * TileGridCount + tx);
                }
            }

            return field;
        }

        public void StampCrater(float x, float z, float radius, float depth)
        {
            float clampedR = Math.Clamp(radius, 1.2f, 16f);
            float clampedDepth = Math.Clamp(MathF.Abs(depth), 0.15f, 4.5f);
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
                HeightDelta: -0.04f,
                Roughness: 0.95f,
                Metallic: 0.02f,
                AlbedoR: 0.42f,
                AlbedoG: 0.29f,
                AlbedoB: 0.18f,
                Dynamic: true));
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
                Dynamic: true));
        }

        public float SampleHeight(float x, float z)
        {
            float cx = Math.Clamp(x, -HalfExtent, HalfExtent);
            float cz = Math.Clamp(z, -HalfExtent, HalfExtent);
            WorldToTile(cx, cz, out int tx, out int tz);

            float h = 0f;
            var indices = _tileBrushIndices[tx, tz];
            for (int i = 0; i < indices.Count; i++)
            {
                int idx = indices[i];
                var b = _brushes[idx];
                if (b.Kind == TerrainBrushKind.Scorch)
                {
                    continue;
                }
                h += EvaluateBrushHeightFast(in b, _brushPrecomps[idx], cx, cz);
            }

            return Math.Clamp(h, MinWorldHeight, MaxWorldHeight);
        }

        public (float Nx, float Ny, float Nz) SampleNormal(float x, float z)
        {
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

                float cx = Math.Clamp(px, -HalfExtent, HalfExtent);
                float cz = Math.Clamp(pz, -HalfExtent, HalfExtent);
                WorldToTile(cx, cz, out int tx, out int tz);
                if (py <= _tileMaxHeight[tx, tz])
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
                if (py > _tileMaxHeight[tx, tz] + 1.5f)
                {
                    float farT = MathF.Min(ct + 14f, maxDistance);
                    float fx = Math.Clamp(ox + dx * farT, -HalfExtent, HalfExtent);
                    float fz = Math.Clamp(oz + dz * farT, -HalfExtent, HalfExtent);
                    WorldToTile(fx, fz, out int ftx, out int ftz);
                    float fy = oy + dy * farT;
                    if (ftx == tx && ftz == tz && fy > _tileMaxHeight[tx, tz] + 0.5f)
                    {
                        step = MathF.Max(step, farT - ct);
                    }
                }
                t = ct + step;
            }

            hitX = 0f;
            hitY = 0f;
            hitZ = 0f;
            hitDist = maxDistance;
            return false;
        }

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

            return EvaluateBrushKernel(in b, u, r2);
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

            return EvaluateBrushKernel(in b, u, r2);
        }

        private static float EvaluateBrushKernel(in TerrainBrush b, float u, float r2)
        {
            switch (b.Kind)
            {
                case TerrainBrushKind.DuneRidge:
                {
                    float env = 1f - r2;
                    env *= env;
                    float ridge = MathF.Max(0f, 1f - u * u);
                    float asym = 1f + 0.32f * u;
                    return b.HeightDelta * env * (0.35f + 0.65f * ridge) * asym;
                }
                case TerrainBrushKind.Mesa:
                {
                    float r = MathF.Sqrt(r2);
                    float t = Math.Clamp((1f - r) / 0.45f, 0f, 1f);
                    float plateau = t * t * (3f - 2f * t);
                    return b.HeightDelta * plateau;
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
                    float rim = (0.32f * depth) * rimT * rimT;
                    return pit + rim;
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
            return brush;
        }

        private TerrainBrush SetDynamicDecal(TerrainBrush template)
        {
            var brush = template with { Id = _nextBrushId++ };
            if (_dynamicDecalSlots.Count >= MaxDynamicDecals)
            {
                int slot = _dynamicDecalSlots.Dequeue();
                var prev = _brushes[slot];
                UnregisterBrushFromTiles(slot, in prev);
                _brushes[slot] = brush;
                _brushPrecomps[slot] = BrushPrecomp.From(in brush);
                RegisterBrushInTiles(slot, in brush, incrementTileVersion: true);
                _dynamicDecalSlots.Enqueue(slot);
                return brush;
            }

            int index = _brushes.Count;
            _brushes.Add(brush);
            _brushPrecomps.Add(BrushPrecomp.From(in brush));
            RegisterBrushInTiles(index, in brush, incrementTileVersion: true);
            _dynamicDecalSlots.Enqueue(index);
            return brush;
        }

        private static float GetBrushMaxPositiveHeight(in TerrainBrush b) => b.Kind switch
        {
            TerrainBrushKind.DuneRidge => b.HeightDelta > 0f ? b.HeightDelta * 1.33f : 0f,
            TerrainBrushKind.Mesa => b.HeightDelta > 0f ? b.HeightDelta : 0f,
            TerrainBrushKind.SalvagePad or TerrainBrushKind.Road or TerrainBrushKind.Track => b.HeightDelta > 0f ? b.HeightDelta : 0f,
            TerrainBrushKind.Crater => 0.33f * MathF.Abs(b.HeightDelta),
            _ => 0f
        };

        private void RecomputeTileMaxHeight(int tx, int tz)
        {
            float sum = 0f;
            var indices = _tileBrushIndices[tx, tz];
            for (int i = 0; i < indices.Count; i++)
            {
                sum += GetBrushMaxPositiveHeight(_brushes[indices[i]]);
            }
            _tileMaxHeight[tx, tz] = Math.Min(MaxWorldHeight, sum + 0.05f);
        }

        private void RegisterBrushInTiles(int index, in TerrainBrush brush, bool incrementTileVersion)
        {
            float maxPos = GetBrushMaxPositiveHeight(in brush);
            GetBrushTileBounds(in brush, out int minTx, out int maxTx, out int minTz, out int maxTz);
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    _tileBrushIndices[tx, tz].Add(index);
                    _tileMaxHeight[tx, tz] = Math.Min(MaxWorldHeight, _tileMaxHeight[tx, tz] + maxPos + 0.05f);
                    if (incrementTileVersion)
                    {
                        TileVersions[tx, tz]++;
                        DirtyTileMask |= 1UL << (tz * TileGridCount + tx);
                    }
                }
            }
        }

        private void UnregisterBrushFromTiles(int index, in TerrainBrush brush)
        {
            GetBrushTileBounds(in brush, out int minTx, out int maxTx, out int minTz, out int maxTz);
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    _tileBrushIndices[tx, tz].Remove(index);
                    RecomputeTileMaxHeight(tx, tz);
                    TileVersions[tx, tz]++;
                    DirtyTileMask |= 1UL << (tz * TileGridCount + tx);
                }
            }
        }

        private static void GetBrushTileBounds(in TerrainBrush brush, out int minTx, out int maxTx, out int minTz, out int maxTz)
        {
            const float gutterPaddingMeters = 3.5f;
            float extent = MathF.Sqrt(brush.RadiusX * brush.RadiusX + brush.RadiusZ * brush.RadiusZ) + gutterPaddingMeters;
            float minX = brush.X - extent;
            float maxX = brush.X + extent;
            float minZ = brush.Z - extent;
            float maxZ = brush.Z + extent;

            WorldToTile(Math.Clamp(minX, -HalfExtent, HalfExtent), Math.Clamp(minZ, -HalfExtent, HalfExtent), out minTx, out minTz);
            WorldToTile(Math.Clamp(maxX, -HalfExtent, HalfExtent), Math.Clamp(maxZ, -HalfExtent, HalfExtent), out maxTx, out maxTz);
        }

        public static void WorldToTile(float x, float z, out int tx, out int tz)
        {
            float nx = (x + HalfExtent) / TileSize;
            float nz = (z + HalfExtent) / TileSize;
            tx = Math.Clamp((int)MathF.Floor(nx), 0, TileGridCount - 1);
            tz = Math.Clamp((int)MathF.Floor(nz), 0, TileGridCount - 1);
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
