using System;
using System.Collections.Generic;
using System.Numerics;
using Godot;
using RustToDust.Core;
using GdBasis = Godot.Basis;
using GdColor = Godot.Color;
using GdTransform3D = Godot.Transform3D;
using GdVector3 = Godot.Vector3;

namespace RustToDust.Client;

/// <summary>
/// Renders lazy 2.0 m x 2.0 m FortressStone breach assemblies:
/// 12 pooled MultiMeshInstance3D buckets (Moellon_0..5, Boutisse_0..1, Blocage_0..3)
/// + trimmed ChauxMortarMesh (strictly !IsMissing(a) &amp;&amp; !IsMissing(b))
/// + deterministic settled talus hero stones + transient live-blast falling burst.
/// Zero idle cost when ActiveDecomposedCellCount == 0 and no burst is in flight.
/// </summary>
public partial class FortressBreachRenderer : Node3D
{
    public readonly record struct EmittedMortarRecord(
        WallCellKey Key,
        int BondIndex,
        int NodeA,
        int NodeB);

    private struct StaticStoneEntry
    {
        public int BucketIndex;
        public GdTransform3D Xform;
        public GdColor Custom;
    }

    private struct TransientFallingStone
    {
        public int BucketIndex;
        public GdVector3 Position;
        public GdBasis Rotation;
        public GdVector3 Scale;
        public GdVector3 Velocity;
        public GdVector3 AngularVelocity;
        public GdColor Custom;
        public float Age;
        public float Lifetime;
        public bool Settled;
    }

    private sealed class BucketSlot
    {
        public required MultiMesh MultiMesh;
        public required MultiMeshInstance3D Node;
        public readonly List<StaticStoneEntry> StaticInstances = new(32);
        public float[]? StagingBuffer;
        public int ActiveCount;
    }

    private sealed class TransientBucketSlot
    {
        public required MultiMesh MultiMesh;
        public required MultiMeshInstance3D Node;
        public float[]? StagingBuffer;
        public int ActiveCount;
    }

    public const int MaxBreachBuildingCommitsPerFrame = 2;
    public const int MaxMortarTileCommitsPerFrame = 1;

    private sealed class LocalTerrainHeightSnapshot
    {
        private readonly float _minX;
        private readonly float _minZ;
        private readonly float _invStep;
        private readonly int _nx;
        private readonly int _nz;
        private readonly float[] _heights;

        private LocalTerrainHeightSnapshot(float minX, float minZ, float invStep, int nx, int nz, float[] heights)
        {
            _minX = minX;
            _minZ = minZ;
            _invStep = invStep;
            _nx = nx;
            _nz = nz;
            _heights = heights;
        }

        public static LocalTerrainHeightSnapshot Capture(TerrainField terrain, in CgaBuildingMeta bm)
        {
            float half = terrain.MapHalfExtent;
            float minX = Math.Clamp(bm.BoundsMin.X - 6f, -half, half);
            float maxX = Math.Clamp(bm.BoundsMax.X + 6f, -half, half);
            float minZ = Math.Clamp(bm.BoundsMin.Z - 6f, -half, half);
            float maxZ = Math.Clamp(bm.BoundsMax.Z + 6f, -half, half);
            float spanX = MathF.Max(1f, maxX - minX);
            float spanZ = MathF.Max(1f, maxZ - minZ);
            float step = MathF.Max(0.5f, MathF.Max(spanX, spanZ) / 95f);
            int nx = Math.Clamp((int)MathF.Ceiling(spanX / step) + 1, 2, 96);
            int nz = Math.Clamp((int)MathF.Ceiling(spanZ / step) + 1, 2, 96);
            var heights = new float[nx * nz];
            for (int iz = 0; iz < nz; iz++)
            {
                float wz = minZ + iz * step;
                int row = iz * nx;
                for (int ix = 0; ix < nx; ix++)
                {
                    heights[row + ix] = terrain.SampleHeight(minX + ix * step, wz);
                }
            }
            return new LocalTerrainHeightSnapshot(minX, minZ, 1f / step, nx, nz, heights);
        }

        public float SampleHeight(float x, float z)
        {
            float fx = Math.Clamp((x - _minX) * _invStep, 0f, _nx - 1.0001f);
            float fz = Math.Clamp((z - _minZ) * _invStep, 0f, _nz - 1.0001f);
            int ix = (int)fx;
            int iz = (int)fz;
            float tx = fx - ix;
            float tz = fz - iz;
            int row0 = iz * _nx + ix;
            int row1 = row0 + _nx;
            float h00 = _heights[row0];
            float h10 = _heights[row0 + 1];
            float h01 = _heights[row1];
            float h11 = _heights[row1 + 1];
            float h0 = h00 + (h10 - h00) * tx;
            float h1 = h01 + (h11 - h01) * tx;
            return h0 + (h1 - h0) * tz;
        }
    }

    private readonly record struct SnapshotCell(
        WallCellKey Key,
        ulong MissingLo,
        ulong MissingHi,
        int MissingCount,
        float SegVisYBot)
    {
        public bool IsMissing(int primIndex) =>
            primIndex < 64
                ? ((MissingLo >> primIndex) & 1UL) != 0UL
                : ((MissingHi >> (primIndex - 64)) & 1UL) != 0UL;
    }

    private sealed class BreachBuildingSnapshot
    {
        public required ushort BuildingId;
        public required int RenderVersion;
        public required int TerrainVerHash;
        public required int[] TerrainTileVers;
        public required SnapshotCell[] Cells;
        public required HashSet<WallCellKey> DecomposedKeys;
        public HashSet<(ushort QuoinIndex, short CellV)>? ActiveQuoins;
        public LocalTerrainHeightSnapshot? TerrainHeights;
    }

    private sealed class StagedBuildingBreach
    {
        public ushort BuildingId;
        public int RenderVersion;
        public int TerrainVerHash;
        public int[] SyncedTerrainTileVers = Array.Empty<int>();
        public int StaticStoneCount;
        public int TalusHeroStoneCount;
        public uint BucketMask;
        public readonly List<StaticStoneEntry> Stones = new(64);
        public readonly List<EmittedMortarRecord> MortarRecords = new(32);
        public readonly List<GdVector3> MortarPos = new(64);
        public readonly List<GdVector3> MortarNorm = new(64);
        public readonly List<int> MortarIdx = new(96);
    }

    private sealed class CachedBuildingBreach
    {
        public ushort BuildingId;
        public int TileIdx;
        public float CenterX;
        public float CenterZ;
        public int RenderVersion = -1;
        public int TerrainVerHash;
        public int StaticStoneCount;
        public int TalusHeroStoneCount;
        public uint BucketMask;
        public int MinTx, MaxTx, MinTz, MaxTz;
        public int[] SyncedTerrainTileVers = Array.Empty<int>();
        public List<StaticStoneEntry> Stones = new(64);
        public List<EmittedMortarRecord> MortarRecords = new(32);
        public List<GdVector3> MortarPos = new(64);
        public List<GdVector3> MortarNorm = new(64);
        public List<int> MortarIdx = new(96);
    }

    private const float Gravity = -20f;
    private const int MaxTransientStones = 320;
    private const int BucketLintelStone = WallAssemblyRecipe.AtomicMeshBucketCount + 0;     // 12
    private const int BucketQuoinBlock = WallAssemblyRecipe.AtomicMeshBucketCount + 1;      // 13
    private const int BucketConcreteSlabChunk = WallAssemblyRecipe.AtomicMeshBucketCount + 2; // 14
    private const int BucketTimberShutter = WallAssemblyRecipe.AtomicMeshBucketCount + 3;   // 15
    private const int BucketBrokenWindowGlass = WallAssemblyRecipe.AtomicMeshBucketCount + 4; // 16
    private const int BucketBrickChunk = WallAssemblyRecipe.AtomicMeshBucketCount + 5;      // 17
    private const int BucketRebarGrid = WallAssemblyRecipe.AtomicMeshBucketCount + 6;       // 18
    private const int BucketCorrugatedSteel = WallAssemblyRecipe.AtomicMeshBucketCount + 7; // 19
    private const int BucketTimberBeam = WallAssemblyRecipe.AtomicMeshBucketCount + 8;      // 20
    private const int TotalBucketCount = WallAssemblyRecipe.AtomicMeshBucketCount + 9;      // 21
    private static readonly int[] PrewarmBucketIndices =
    {
        0,
        BucketLintelStone,
        BucketBrickChunk,
        BucketRebarGrid,
        BucketCorrugatedSteel,
        BucketTimberBeam,
    };

    private WallAssemblyAssets? _assets;
    private BuildingPbrAssets? _pbrAssets;
    private ShaderMaterial? _stoneMaterial;
    private StandardMaterial3D? _mortarMaterial;
    private BucketSlot[]? _buckets;
    private TransientBucketSlot[]? _transientBuckets;
    private readonly MeshInstance3D?[] _mortarTileInstances = new MeshInstance3D?[SionCityCatalog.TileCount];
    private readonly ArrayMesh?[] _mortarTileMeshes = new ArrayMesh?[SionCityCatalog.TileCount];
    private readonly int[] _mortarTileFaceCounts = new int[SionCityCatalog.TileCount];
    private readonly bool[] _dirtyMortarTiles = new bool[SionCityCatalog.TileCount];
    private readonly List<CachedBuildingBreach>?[] _buildingsByTile = new List<CachedBuildingBreach>?[SionCityCatalog.TileCount];
    private readonly Dictionary<ushort, CachedBuildingBreach> _cachedBuildings = new();
    private readonly HashSet<ushort> _activeDecompIdScratch = new();
    private readonly List<ushort> _pruneBuildingIdsScratch = new();
    private readonly List<GdVector3> _tileMortarPosScratch = new(512);
    private readonly List<GdVector3> _tileMortarNormScratch = new(512);
    private readonly List<int> _tileMortarIdxScratch = new(768);
    private readonly List<TransientFallingStone> _transientStones = new(64);
    private readonly List<EmittedMortarRecord> _emittedMortarRecords = new(256);

    private SionCityDestructionState? _boundCity;
    private TerrainField? _boundTerrain;
    private WorldCityRenderer? _boundWorldCity;
    private WorldCityRenderer? _resolvedWorldCity;
    private int _syncedRenderVersion = -1;
    private int _lastRepairEpoch;
    private long _syncedTerrainGlobalVersion = -1;
    private int _dirtyMortarTileCount;
    private bool _hasPendingAsyncBreaches;
    private bool _emittedMortarRecordsDirty;
    private uint _prevTransientBucketMask;
    private bool _transientDirty;
    private int _warmupFramesRemaining;
    private bool _hasActivePrewarmDummies;
    private bool _hasPrewarmedShaders;
    private uint _rngState = 0x51A9F321u;

    public bool SynchronousStreaming { get; set; }
    public int StaticStoneCount { get; private set; }
    public int TalusHeroStoneCount { get; private set; }
    public int TransientStoneCount => _transientStones.Count;
    public int TrimmedMortarFaceCount { get; private set; }
    public int LastFrameBreachCommits { get; private set; }
    public int LastFrameMortarTileCommits { get; private set; }
    public bool HasBuildingPbr => _pbrAssets is not null && !_pbrAssets.IsFallback;
    public int RebarGridInstanceCount =>
        (_buckets is not null ? _buckets[BucketRebarGrid].MultiMesh.VisibleInstanceCount : 0) +
        (_transientBuckets is not null ? _transientBuckets[BucketRebarGrid].MultiMesh.VisibleInstanceCount : 0);
    public int GetBucketVisibleCount(int bucketIndex) =>
        (_buckets is not null && (uint)bucketIndex < (uint)_buckets.Length)
            ? _buckets[bucketIndex].MultiMesh.VisibleInstanceCount +
              (_transientBuckets is not null ? _transientBuckets[bucketIndex].MultiMesh.VisibleInstanceCount : 0)
            : 0;
    public IReadOnlyList<EmittedMortarRecord> EmittedMortarRecords
    {
        get
        {
            if (_emittedMortarRecordsDirty)
            {
                _emittedMortarRecords.Clear();
                foreach (var entry in _cachedBuildings.Values)
                {
                    if (entry.MortarRecords.Count > 0)
                    {
                        _emittedMortarRecords.AddRange(entry.MortarRecords);
                    }
                }
                _emittedMortarRecordsDirty = false;
            }
            return _emittedMortarRecords;
        }
    }

    public void BindWorldCityRenderer(WorldCityRenderer? worldCity)
    {
        _boundWorldCity = worldCity;
        _resolvedWorldCity = worldCity;
    }

    public bool AreDecomposedBuildingsCommittedForTile(
        SionCityCatalog catalog,
        SionCityDestructionState destruction,
        int tx,
        int tz)
    {
        var decompIds = destruction.DecomposedBuildingIds;
        for (int i = 0; i < decompIds.Count; i++)
        {
            ushort bId = decompIds[i];
            if (bId >= catalog.Buildings.Count)
            {
                continue;
            }
            var bm = catalog.Buildings[bId];
            if (bm.Tx != tx || bm.Tz != tz || destruction.GetDecomposedCellsForBuilding(bId).Count == 0)
            {
                continue;
            }
            int curRenderVer = destruction.GetBuildingRenderVersion(bId);
            if (!_cachedBuildings.TryGetValue(bId, out var entry) || entry.RenderVersion != curRenderVer)
            {
                return false;
            }
        }
        return true;
    }

    private WorldCityRenderer? ResolveWorldCityRenderer()
    {
        if (_boundWorldCity is not null && IsInstanceValid(_boundWorldCity))
        {
            return _boundWorldCity;
        }
        if (_resolvedWorldCity is not null && IsInstanceValid(_resolvedWorldCity))
        {
            return _resolvedWorldCity;
        }
        _resolvedWorldCity = GetParent()?.GetNodeOrNull<WorldCityRenderer>("WorldCity");
        return _resolvedWorldCity;
    }

    public int TotalVisibleMultiMeshInstances
    {
        get
        {
            if (_buckets is null) return 0;
            int sum = 0;
            for (int i = 0; i < _buckets.Length; i++)
            {
                sum += _buckets[i].MultiMesh.VisibleInstanceCount;
                if (_transientBuckets is not null)
                {
                    sum += _transientBuckets[i].MultiMesh.VisibleInstanceCount;
                }
            }
            return sum;
        }
    }

    public void EnsureInitialized()
    {
        if (_buckets is not null)
        {
            return;
        }

        _assets = WallAssemblyLibrary.LoadValereOrThrow();
        _pbrAssets = BuildingPbrLibrary.LoadOrFallback();
        Shader shader = GD.Load<Shader>("res://fortress_breach_stone.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://fortress_breach_stone.gdshader");
        _stoneMaterial = new ShaderMaterial { Shader = shader };
        _stoneMaterial.SetShaderParameter("valere_albedo_tex", _assets.AlbedoTex);
        _stoneMaterial.SetShaderParameter("valere_normal_tex", _assets.NormalTex);
        _stoneMaterial.SetShaderParameter("valere_orm_tex", _assets.OrmTex);
        _stoneMaterial.SetShaderParameter("blocage_albedo_tex", _assets.BlocageAlbedoTex);
        _stoneMaterial.SetShaderParameter("blocage_normal_tex", _assets.BlocageNormalTex);
        _stoneMaterial.SetShaderParameter("blocage_orm_tex", _assets.BlocageOrmTex);
        _stoneMaterial.SetShaderParameter("pbr_albedo_tex", _pbrAssets.AlbedoArray);
        _stoneMaterial.SetShaderParameter("pbr_normal_tex", _pbrAssets.NormalArray);
        _stoneMaterial.SetShaderParameter("pbr_ormh_tex", _pbrAssets.OrmhArray);
        _stoneMaterial.SetShaderParameter("pbr_layer_means", _pbrAssets.LayerMeanLinearRgb);
        _stoneMaterial.SetShaderParameter("pbr_layer_scales", _pbrAssets.LayerWorldScales);
        _stoneMaterial.SetShaderParameter("has_pbr_array", 1.0f);

        _mortarMaterial = new StandardMaterial3D
        {
            // Bramois air-lime mortar: linear ~(0.225, 0.206, 0.175) -> sRGB ~(0.51, 0.49, 0.45)
            AlbedoColor = new GdColor(0.51f, 0.49f, 0.45f, 1.0f),
            Roughness = 0.96f,
            Metallic = 0.00f,
            CullMode = BaseMaterial3D.CullModeEnum.Back,
        };

        var aabb = new Aabb(new GdVector3(-1600f, -60f, -1600f), new GdVector3(3200f, 450f, 3200f));
        _buckets = new BucketSlot[TotalBucketCount];
        _transientBuckets = new TransientBucketSlot[TotalBucketCount];
        var unitBoxMesh = new BoxMesh { Size = new GdVector3(1f, 1f, 1f) };
        ArrayMesh brickChunkMesh = BuildBrickChunkMesh();
        ArrayMesh rebarGridMesh = BuildRebarGridMesh();
        ArrayMesh corrugatedSteelMesh = BuildCorrugatedSteelMesh();
        ArrayMesh timberBeamMesh = BuildTimberBeamMesh();
        for (int i = 0; i < _buckets.Length; i++)
        {
            Mesh bucketMesh = i switch
            {
                < WallAssemblyRecipe.AtomicMeshBucketCount => _assets.ChunkMeshes[i],
                BucketBrickChunk => brickChunkMesh,
                BucketRebarGrid => rebarGridMesh,
                BucketCorrugatedSteel => corrugatedSteelMesh,
                BucketTimberBeam => timberBeamMesh,
                _ => unitBoxMesh,
            };
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseColors = false,
                UseCustomData = true,
                Mesh = bucketMesh,
                InstanceCount = 0,
                VisibleInstanceCount = 0,
            };
            var mmi = new MultiMeshInstance3D
            {
                Name = $"BreachBucket_{i}",
                Multimesh = mm,
                MaterialOverride = _stoneMaterial,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
                CustomAabb = aabb,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false,
            };
            AddChild(mmi);
            _buckets[i] = new BucketSlot
            {
                MultiMesh = mm,
                Node = mmi,
            };

            var tmm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseColors = false,
                UseCustomData = true,
                Mesh = bucketMesh,
                InstanceCount = 0,
                VisibleInstanceCount = 0,
            };
            var tmmi = new MultiMeshInstance3D
            {
                Name = $"BreachTransientBucket_{i}",
                Multimesh = tmm,
                MaterialOverride = _stoneMaterial,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
                CustomAabb = aabb,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false,
            };
            AddChild(tmmi);
            _transientBuckets[i] = new TransientBucketSlot
            {
                MultiMesh = tmm,
                Node = tmmi,
            };
        }

        Visible = false;
    }

    public void ConsumeEvents(MatchState state, IReadOnlyList<ISimEvent> events, ParticlePool? particles, GdVector3 camPos, bool hasCam)
    {
        if (state.SionCity is not { } city || events.Count == 0)
        {
            return;
        }

        if (!ReferenceEquals(_boundCity, city) || city.RepairEpoch != _lastRepairEpoch)
        {
            ClearVisuals(force: true);
            _boundCity = city;
            _lastRepairEpoch = city.RepairEpoch;
        }

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not WallBreachEvent wbe || wbe.NewlyDetachedMask11.Length < 11)
            {
                continue;
            }
            var (newLo, newHi) = WallCellState.UnpackMissing11Bytes(wbe.NewlyDetachedMask11);
            if (newLo == 0UL && newHi == 0UL)
            {
                continue;
            }

            EnsureInitialized();
            var recipe = _assets!.Recipe;
            var memberKind = (ConstructiveMemberKind)wbe.MemberKind;
            var bZones = city.Catalog.GetZonesForBuilding(wbe.BuildingId);
            CgaMaterialClass zoneMat = wbe.ZoneIndex < bZones.Length ? bZones[wbe.ZoneIndex].MaterialClass : CgaMaterialClass.FortressStone;
            var hitPos = new GdVector3(wbe.HitX, wbe.HitY, wbe.HitZ);
            if (hasCam && hitPos.DistanceSquaredTo(camPos) <= 480f * 480f)
            {
                particles?.EmitBuildingFractureBurst(
                    hitPos,
                    zoneMat,
                    collapsedZoneCount: 1,
                    radiusM: 2.8f,
                    camPos,
                    hasCam);
            }

            if (memberKind != ConstructiveMemberKind.WallCell)
            {
                EmitConstructiveTransientBurst(city, wbe, memberKind, zoneMat, newLo);
                continue;
            }

            var segs = city.Catalog.GetFortressWallSegments(wbe.BuildingId, wbe.ZoneIndex);
            if (wbe.SegIndex >= segs.Length)
            {
                continue;
            }
            ref readonly var seg = ref segs[wbe.SegIndex];
            int wallPal = ResolveZoneWallPaletteId(city, wbe.BuildingId, wbe.ZoneIndex);
            float wallTint = ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, ConstructivePrimRole.WallStone, wallPal);

            int primCount = Math.Min(recipe.Primitives.Length, WallAssemblyRecipe.ExpectedPrimitiveCount);
            for (int pid = 0; pid < primCount; pid++)
            {
                bool det = pid < 64 ? ((newLo >> pid) & 1UL) != 0UL : ((newHi >> (pid - 64)) & 1UL) != 0UL;
                if (!det)
                {
                    continue;
                }
                if (!seg.TryClipPrimitive(recipe, pid, wbe.CellU, wbe.CellV, out float u0, out float u1, out float y0, out float y1, out float d0, out float d1))
                {
                    continue;
                }

                ref readonly var prim = ref recipe.Primitives[pid];
                System.Numerics.Vector3 wc = seg.LocalToWorld(0.5f * (u0 + u1), 0.5f * (y0 + y1), 0.5f * (d0 + d1));
                var pos = new GdVector3(wc.X, wc.Y, wc.Z);
                var basis = BuildCellLocalBasis(in seg, prim.Role == WallPrimitiveRole.InnerMoellon);
                var scale = new GdVector3(u1 - u0, y1 - y0, d1 - d0);

                float outPush = (2.4f + NextFloat() * 3.4f) * (0.75f + 0.25f * Math.Clamp(wbe.Impulse / 85f, 0.5f, 1.5f));
                float sidePush = (NextFloat() - 0.5f) * 2.8f;
                float upPush = 0.6f + NextFloat() * 2.4f;
                GdVector3 nOut = new(seg.N_Out.X, 0f, seg.N_Out.Z);
                GdVector3 tU = new(seg.T_U.X, 0f, seg.T_U.Z);
                GdVector3 vel = nOut * outPush + tU * sidePush + GdVector3.Up * upPush;
                GdVector3 angVel = new(
                    (NextFloat() * 2f - 1f) * 6.5f,
                    (NextFloat() * 2f - 1f) * 6.5f,
                    (NextFloat() * 2f - 1f) * 6.5f);

                if (_transientStones.Count >= MaxTransientStones)
                {
                    _transientStones.RemoveAt(0);
                }
                _transientStones.Add(new TransientFallingStone
                {
                    BucketIndex = PickWallCellBucket(zoneMat, prim.MeshVariantIndex),
                    Position = pos,
                    Rotation = basis,
                    Scale = scale,
                    Velocity = vel,
                    AngularVelocity = angVel,
                    Custom = new GdColor(0.35f, prim.Role == WallPrimitiveRole.Blocage ? 1.0f : 0.0f, prim.BlockSeed, wallTint),
                    Age = 0f,
                    Lifetime = 1.65f + NextFloat() * 0.45f,
                    Settled = false,
                });
                _transientDirty = true;
            }
        }
    }

    public void Sync(MatchState state, float dt)
    {
        var city = state.SionCity;
        if (state.MapKind != ArenaMapKind.Sion || city is null)
        {
            ClearVisuals();
            return;
        }

        if (!ReferenceEquals(_boundCity, city))
        {
            ClearVisuals(force: true);
            _boundCity = city;
            _lastRepairEpoch = city.RepairEpoch;
        }
        _boundTerrain = state.Terrain;

        if (city.RepairEpoch != _lastRepairEpoch)
        {
            ClearVisuals(force: true);
            _lastRepairEpoch = city.RepairEpoch;
        }

        bool hasCells = city.ActiveDecomposedCellCount > 0;
        if (!hasCells && _syncedRenderVersion >= 0 && _syncedRenderVersion != city.RenderVersion)
        {
            ClearVisuals(force: true);
            return;
        }
        bool hasTransient = _transientStones.Count > 0;
        if (!hasCells && !hasTransient)
        {
            if (_warmupFramesRemaining > 0)
            {
                _warmupFramesRemaining--;
                return;
            }
            if (Visible)
            {
                ClearVisuals(force: true);
            }
            return;
        }

        ClearPrewarmDummies();
        EnsureInitialized();
        Visible = true;

        bool stepTransient = hasTransient && dt > 0f && float.IsFinite(dt);
        if (stepTransient)
        {
            StepTransientStones(Math.Clamp(dt, 0f, 0.05f), state.Terrain);
        }

        LastFrameBreachCommits = 0;
        LastFrameMortarTileCommits = 0;

        bool cityRenderChanged = _syncedRenderVersion != city.RenderVersion;
        bool terrainChanged = hasCells && _syncedTerrainGlobalVersion != state.Terrain.StructuralVersion;
        if (hasCells && (cityRenderChanged || terrainChanged || _hasPendingAsyncBreaches || _dirtyMortarTileCount > 0))
        {
            WorldCityRenderer? worldCity = ResolveWorldCityRenderer();
            bool syncMode = SynchronousStreaming || worldCity is null || worldCity.SynchronousStreaming;
            SionAsyncTileStageQueue? stageQueue = syncMode ? null : worldCity?.StageQueue;
            GdVector3 camPos = worldCity is not null ? worldCity.LastCamPos : GdVector3.Zero;

            SyncIncrementalStaticBuildings(city, state.Terrain, terrainChanged, stageQueue, camPos);
            _syncedRenderVersion = city.RenderVersion;
            _syncedTerrainGlobalVersion = state.Terrain.StructuralVersion;
        }
        else if (!hasCells && _cachedBuildings.Count > 0)
        {
            ClearStaticCachedVisuals();
        }

        if (stepTransient || _transientDirty)
        {
            CommitTransientBuckets();
            _transientDirty = false;
        }
    }

    private (MeshInstance3D Instance, ArrayMesh Mesh) EnsureMortarTileSlot(int tileIdx)
    {
        var inst = _mortarTileInstances[tileIdx];
        var mesh = _mortarTileMeshes[tileIdx];
        if (inst is null || mesh is null)
        {
            mesh = new ArrayMesh();
            inst = new MeshInstance3D
            {
                Name = $"ChauxMortarTile_{tileIdx}",
                Mesh = mesh,
                MaterialOverride = _mortarMaterial,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
                Visible = false,
            };
            AddChild(inst);
            _mortarTileMeshes[tileIdx] = mesh;
            _mortarTileInstances[tileIdx] = inst;
        }
        return (inst, mesh);
    }

    /// <summary>
    /// Pre-warms <c>fortress_breach_stone.gdshader</c> and mortar material for 2 cold frames
    /// with tiny 0.001-scale instances across all representative mesh buckets before combat begins.
    /// </summary>
    public void PrewarmShaders(GdVector3 nearPos, GdVector3 camForward)
    {
        if (_hasPrewarmedShaders || StaticStoneCount > 0 || _transientStones.Count > 0)
        {
            return;
        }
        _hasPrewarmedShaders = true;
        EnsureInitialized();

        GdVector3 fwd = camForward.LengthSquared() > 1e-4f ? camForward.Normalized() : GdVector3.Forward;
        GdVector3 pos = nearPos + fwd * 4f + new GdVector3(0f, 1.5f, 0f);
        _warmupFramesRemaining = 2;
        _hasActivePrewarmDummies = true;
        Visible = true;

        var (warmMortarInst, warmMortarMesh) = EnsureMortarTileSlot(0);
        warmMortarMesh.ClearSurfaces();
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new[]
        {
            pos,
            pos + new GdVector3(0.001f, 0f, 0f),
            pos + new GdVector3(0f, 0.001f, 0f),
        };
        arrays[(int)Mesh.ArrayType.Normal] = new[] { GdVector3.Up, GdVector3.Up, GdVector3.Up };
        arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2 };
        warmMortarMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        warmMortarMesh.SurfaceSetMaterial(0, _mortarMaterial);
        warmMortarInst.Visible = true;

        if (_buckets is not null)
        {
            var xf = new GdTransform3D(GdBasis.FromScale(new GdVector3(0.001f, 0.001f, 0.001f)), pos);
            var custom = new GdColor(0f, 0f, 0f, 0f);
            for (int k = 0; k < PrewarmBucketIndices.Length; k++)
            {
                var b = _buckets[PrewarmBucketIndices[k]];
                if (b.MultiMesh.InstanceCount < 1)
                {
                    b.MultiMesh.InstanceCount = 32;
                }
                float[] staging = MultiMeshBufferHelper.EnsureStagingBuffer16(b.MultiMesh, ref b.StagingBuffer);
                MultiMeshBufferHelper.WriteInstance16(staging, 0, in xf, in custom);
                MultiMeshBufferHelper.Commit16(b.MultiMesh, ref b.StagingBuffer, 1);
                b.ActiveCount = 1;
                b.Node.Visible = true;
            }
        }
    }

    private void ClearPrewarmDummies()
    {
        _warmupFramesRemaining = 0;
        if (!_hasActivePrewarmDummies)
        {
            return;
        }
        _hasActivePrewarmDummies = false;

        if (_mortarTileMeshes[0] is { } warmMesh)
        {
            warmMesh.ClearSurfaces();
        }
        if (_mortarTileInstances[0] is { } warmInst)
        {
            warmInst.Visible = false;
        }
        _mortarTileFaceCounts[0] = 0;

        if (_buckets is not null)
        {
            for (int k = 0; k < PrewarmBucketIndices.Length; k++)
            {
                var b = _buckets[PrewarmBucketIndices[k]];
                b.ActiveCount = 0;
                b.MultiMesh.VisibleInstanceCount = 0;
                b.Node.Visible = false;
            }
        }
    }

    private void ClearStaticCachedVisuals()
    {
        StaticStoneCount = 0;
        TalusHeroStoneCount = 0;
        TrimmedMortarFaceCount = 0;
        _dirtyMortarTileCount = 0;
        _hasPendingAsyncBreaches = false;
        _emittedMortarRecordsDirty = false;
        _emittedMortarRecords.Clear();
        _cachedBuildings.Clear();
        for (int i = 0; i < _buildingsByTile.Length; i++)
        {
            _buildingsByTile[i]?.Clear();
        }
        Array.Clear(_dirtyMortarTiles);
        Array.Clear(_mortarTileFaceCounts);
        for (int i = 0; i < _mortarTileInstances.Length; i++)
        {
            if (_mortarTileMeshes[i] is { } mesh)
            {
                mesh.ClearSurfaces();
            }
            if (_mortarTileInstances[i] is { } inst)
            {
                inst.Visible = false;
            }
        }
        if (_buckets is not null)
        {
            for (int i = 0; i < _buckets.Length; i++)
            {
                _buckets[i].StaticInstances.Clear();
                _buckets[i].ActiveCount = 0;
                _buckets[i].MultiMesh.VisibleInstanceCount = 0;
                _buckets[i].Node.Visible = false;
            }
        }
    }

    public void ClearVisuals(bool force = false)
    {
        if (!force && _warmupFramesRemaining > 0)
        {
            _warmupFramesRemaining--;
            return;
        }
        _warmupFramesRemaining = 0;
        _hasActivePrewarmDummies = false;
        Visible = false;
        _transientStones.Clear();
        _transientDirty = false;
        _prevTransientBucketMask = 0u;
        _syncedRenderVersion = -1;
        _syncedTerrainGlobalVersion = -1;
        ClearStaticCachedVisuals();
        if (_transientBuckets is not null)
        {
            for (int i = 0; i < _transientBuckets.Length; i++)
            {
                _transientBuckets[i].ActiveCount = 0;
                _transientBuckets[i].MultiMesh.VisibleInstanceCount = 0;
                _transientBuckets[i].Node.Visible = false;
            }
        }
    }

    private void StepTransientStones(float dt, TerrainField terrain)
    {
        for (int i = _transientStones.Count - 1; i >= 0; i--)
        {
            var s = _transientStones[i];
            s.Age += dt;
            if (s.Age >= s.Lifetime)
            {
                _transientStones.RemoveAt(i);
                continue;
            }
            if (!s.Settled)
            {
                s.Velocity += new GdVector3(0f, Gravity * dt, 0f);
                s.Position += s.Velocity * dt;
                float spin = s.AngularVelocity.Length();
                if (spin > 1e-4f)
                {
                    s.Rotation = (new GdBasis(s.AngularVelocity / spin, spin * dt) * s.Rotation).Orthonormalized();
                }
                float floorY = terrain.SampleHeight(s.Position.X, s.Position.Z) + s.Scale.Y * 0.35f;
                if (s.Position.Y <= floorY)
                {
                    s.Position.Y = floorY;
                    if (s.Velocity.Y < -1.5f)
                    {
                        s.Velocity = new GdVector3(s.Velocity.X * 0.50f, -s.Velocity.Y * 0.28f, s.Velocity.Z * 0.50f);
                        s.AngularVelocity *= 0.45f;
                    }
                    else
                    {
                        s.Velocity = GdVector3.Zero;
                        s.AngularVelocity = GdVector3.Zero;
                        s.Settled = true;
                    }
                }
            }
            _transientStones[i] = s;
        }
        _transientDirty = true;
    }

    private void MarkMortarTileDirty(int tileIdx)
    {
        if (!_dirtyMortarTiles[tileIdx])
        {
            _dirtyMortarTiles[tileIdx] = true;
            _dirtyMortarTileCount++;
        }
    }

    private void RegisterBuildingInTile(CachedBuildingBreach entry)
    {
        var list = _buildingsByTile[entry.TileIdx];
        if (list is null)
        {
            list = new List<CachedBuildingBreach>(4);
            _buildingsByTile[entry.TileIdx] = list;
        }
        list.Add(entry);
    }

    private void UnregisterBuildingFromTile(CachedBuildingBreach entry)
    {
        var list = _buildingsByTile[entry.TileIdx];
        if (list is null)
        {
            return;
        }
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i], entry))
            {
                int last = list.Count - 1;
                if (i != last)
                {
                    list[i] = list[last];
                }
                list.RemoveAt(last);
                break;
            }
        }
    }

    private void SyncIncrementalStaticBuildings(
        SionCityDestructionState city,
        TerrainField terrain,
        bool terrainChanged,
        SionAsyncTileStageQueue? stageQueue,
        GdVector3 camPos)
    {
        var decompIds = city.DecomposedBuildingIds;
        var recipe = _assets!.Recipe;

        uint dirtyBucketMask = 0u;
        int breachCommitsThisFrame = 0;

        if (_cachedBuildings.Count > 0)
        {
            _activeDecompIdScratch.Clear();
            for (int bi = 0; bi < decompIds.Count; bi++)
            {
                ushort bId = decompIds[bi];
                if (city.GetDecomposedCellsForBuilding(bId).Count > 0)
                {
                    _activeDecompIdScratch.Add(bId);
                }
            }

            _pruneBuildingIdsScratch.Clear();
            foreach (var kv in _cachedBuildings)
            {
                if (!_activeDecompIdScratch.Contains(kv.Key))
                {
                    _pruneBuildingIdsScratch.Add(kv.Key);
                }
            }

            for (int pi = 0; pi < _pruneBuildingIdsScratch.Count; pi++)
            {
                ushort deadId = _pruneBuildingIdsScratch[pi];
                if (_cachedBuildings.Remove(deadId, out var deadEntry))
                {
                    UnregisterBuildingFromTile(deadEntry);
                    StaticStoneCount -= deadEntry.StaticStoneCount;
                    TalusHeroStoneCount -= deadEntry.TalusHeroStoneCount;
                    dirtyBucketMask |= deadEntry.BucketMask;
                    MarkMortarTileDirty(deadEntry.TileIdx);
                    _emittedMortarRecordsDirty = true;
                }
            }
        }

        // 1. Drain completed async building breaches (up to MaxBreachBuildingCommitsPerFrame closest to camera)
        if (stageQueue is not null)
        {
            breachCommitsThisFrame = stageQueue.DrainBudgetedClosest(
                MaxBreachBuildingCommitsPerFrame,
                maxBudgetMs: 0.0,
                res =>
                {
                    ushort bId = (ushort)res.TileIdx;
                    if (_cachedBuildings.TryGetValue(bId, out var ce))
                    {
                        float dx = ce.CenterX - camPos.X;
                        float dz = ce.CenterZ - camPos.Z;
                        return dx * dx + dz * dz;
                    }
                    return float.PositiveInfinity;
                },
                res =>
                {
                    if (res.Error is not null)
                    {
                        GD.PushWarning($"FortressBreachRenderer: async breach stage failed for bldg {res.TileIdx}: {res.Error.Message}");
                        return false;
                    }
                    if (res.Payload is not StagedBuildingBreach staged)
                    {
                        return false;
                    }
                    ushort bId = staged.BuildingId;
                    if (!_cachedBuildings.TryGetValue(bId, out var entry))
                    {
                        return false;
                    }
                    if (city.GetDecomposedCellsForBuilding(bId).Count == 0)
                    {
                        return false;
                    }
                    int curRenderVer = city.GetBuildingRenderVersion(bId);
                    int curTerrainHash = ComputeOverlappingTerrainHash(entry, terrain);
                    if (staged.RenderVersion != curRenderVer || staged.TerrainVerHash != curTerrainHash)
                    {
                        // Stale staged result: discard without consuming frame commit budget.
                        return false;
                    }
                    if (entry.RenderVersion == curRenderVer && entry.TerrainVerHash == curTerrainHash)
                    {
                        return false;
                    }
                    dirtyBucketMask |= ApplyStagedBuildingBreach(entry, staged);
                    return true;
                },
                out _,
                out _,
                canCommit: res => res.Kind == SionTileStageKind.FortressBreach);
        }

        // 2. Scan active decomposed buildings: build inline (sync) or enqueue immutable snapshot (async)
        bool anyPendingAsync = false;
        for (int bi = 0; bi < decompIds.Count; bi++)
        {
            ushort bId = decompIds[bi];
            if (city.GetDecomposedCellsForBuilding(bId).Count == 0)
            {
                continue;
            }
            int curRenderVer = city.GetBuildingRenderVersion(bId);
            bool isNew = false;
            if (!_cachedBuildings.TryGetValue(bId, out var entry))
            {
                entry = CreateCachedBuildingEntry(city, terrain, bId);
                _cachedBuildings[bId] = entry;
                RegisterBuildingInTile(entry);
                isNew = true;
            }

            bool terrainDirty = isNew || HasOverlappingTerrainChanged(entry, terrain);
            if (entry.RenderVersion == curRenderVer && !terrainDirty)
            {
                continue;
            }

            int[] terrainVers = CaptureOverlappingTerrainVersions(entry, terrain);
            int terrainHash = HashTerrainVersions(terrainVers);

            if (stageQueue is null)
            {
                var snap = CaptureBuildingSnapshot(entry, city, terrain, curRenderVer, terrainHash, terrainVers);
                var staged = BuildStagedBuildingBreach(snap, city.Catalog, recipe);
                dirtyBucketMask |= ApplyStagedBuildingBreach(entry, staged);
                breachCommitsThisFrame++;
            }
            else
            {
                anyPendingAsync = true;
                if (stageQueue.CanEnqueue(SionTileStageKind.FortressBreach, bId, curRenderVer, terrainHash))
                {
                    var snap = CaptureBuildingSnapshot(entry, city, terrain, curRenderVer, terrainHash, terrainVers);
                    var bm = city.Catalog.Buildings[bId];
                    float dx = entry.CenterX - camPos.X;
                    float dz = entry.CenterZ - camPos.Z;
                    float distSq = dx * dx + dz * dz;
                    var catalog = city.Catalog;
                    stageQueue.EnqueueFortressBreach(
                        bm.Tx,
                        bm.Tz,
                        bId,
                        distSq,
                        curRenderVer,
                        terrainHash,
                        () => BuildStagedBuildingBreach(snap, catalog, recipe));
                }
            }
        }

        _hasPendingAsyncBreaches = anyPendingAsync;
        LastFrameBreachCommits = breachCommitsThisFrame;

        if (dirtyBucketMask != 0u)
        {
            CommitDirtyStaticBuckets(dirtyBucketMask);
        }
        int maxMortarCommits = stageQueue is null ? int.MaxValue : MaxMortarTileCommitsPerFrame;
        LastFrameMortarTileCommits = CommitDirtyMortarTiles(maxMortarCommits, camPos);
    }

    private uint ApplyStagedBuildingBreach(CachedBuildingBreach entry, StagedBuildingBreach staged)
    {
        uint oldBucketMask = entry.BucketMask;
        StaticStoneCount += staged.StaticStoneCount - entry.StaticStoneCount;
        TalusHeroStoneCount += staged.TalusHeroStoneCount - entry.TalusHeroStoneCount;

        entry.RenderVersion = staged.RenderVersion;
        entry.TerrainVerHash = staged.TerrainVerHash;
        entry.SyncedTerrainTileVers = staged.SyncedTerrainTileVers;
        entry.StaticStoneCount = staged.StaticStoneCount;
        entry.TalusHeroStoneCount = staged.TalusHeroStoneCount;
        entry.BucketMask = staged.BucketMask;
        entry.Stones = staged.Stones;
        entry.MortarRecords = staged.MortarRecords;
        entry.MortarPos = staged.MortarPos;
        entry.MortarNorm = staged.MortarNorm;
        entry.MortarIdx = staged.MortarIdx;

        MarkMortarTileDirty(entry.TileIdx);
        _emittedMortarRecordsDirty = true;
        return oldBucketMask | entry.BucketMask;
    }

    private static CachedBuildingBreach CreateCachedBuildingEntry(
        SionCityDestructionState city,
        TerrainField terrain,
        ushort bId)
    {
        var bm = city.Catalog.Buildings[bId];
        float half = terrain.MapHalfExtent;
        terrain.MapWorldToTile(Math.Clamp(bm.BoundsMin.X - 6f, -half, half), Math.Clamp(bm.BoundsMin.Z - 6f, -half, half), out int minTx, out int minTz);
        terrain.MapWorldToTile(Math.Clamp(bm.BoundsMax.X + 6f, -half, half), Math.Clamp(bm.BoundsMax.Z + 6f, -half, half), out int maxTx, out int maxTz);
        int spanX = Math.Max(1, maxTx - minTx + 1);
        int spanZ = Math.Max(1, maxTz - minTz + 1);
        return new CachedBuildingBreach
        {
            BuildingId = bId,
            TileIdx = bm.Tz * SionCityCatalog.TileGrid + bm.Tx,
            CenterX = 0.5f * (bm.BoundsMin.X + bm.BoundsMax.X),
            CenterZ = 0.5f * (bm.BoundsMin.Z + bm.BoundsMax.Z),
            MinTx = minTx,
            MaxTx = maxTx,
            MinTz = minTz,
            MaxTz = maxTz,
            SyncedTerrainTileVers = new int[spanX * spanZ],
        };
    }

    private static bool HasOverlappingTerrainChanged(CachedBuildingBreach entry, TerrainField terrain)
    {
        var tileVers = terrain.StructuralTileVersions;
        int k = 0;
        for (int tz = entry.MinTz; tz <= entry.MaxTz; tz++)
        {
            for (int tx = entry.MinTx; tx <= entry.MaxTx; tx++)
            {
                if (entry.SyncedTerrainTileVers[k++] != tileVers[tx, tz])
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int[] CaptureOverlappingTerrainVersions(CachedBuildingBreach entry, TerrainField terrain)
    {
        var tileVers = terrain.StructuralTileVersions;
        int spanX = Math.Max(1, entry.MaxTx - entry.MinTx + 1);
        int spanZ = Math.Max(1, entry.MaxTz - entry.MinTz + 1);
        var result = new int[spanX * spanZ];
        int k = 0;
        for (int tz = entry.MinTz; tz <= entry.MaxTz; tz++)
        {
            for (int tx = entry.MinTx; tx <= entry.MaxTx; tx++)
            {
                result[k++] = tileVers[tx, tz];
            }
        }
        return result;
    }

    private static int ComputeOverlappingTerrainHash(CachedBuildingBreach entry, TerrainField terrain)
    {
        var tileVers = terrain.StructuralTileVersions;
        unchecked
        {
            int h = 17;
            for (int tz = entry.MinTz; tz <= entry.MaxTz; tz++)
            {
                for (int tx = entry.MinTx; tx <= entry.MaxTx; tx++)
                {
                    h = h * 31 + tileVers[tx, tz];
                }
            }
            return h;
        }
    }

    private static int HashTerrainVersions(int[] vers)
    {
        unchecked
        {
            int h = 17;
            for (int i = 0; i < vers.Length; i++)
            {
                h = h * 31 + vers[i];
            }
            return h;
        }
    }

    private static BreachBuildingSnapshot CaptureBuildingSnapshot(
        CachedBuildingBreach entry,
        SionCityDestructionState city,
        TerrainField terrain,
        int renderVer,
        int terrainVerHash,
        int[] terrainTileVers)
    {
        var rawCells = city.GetDecomposedCellsForBuilding(entry.BuildingId);
        var decomposedKeys = new HashSet<WallCellKey>(rawCells.Count);
        var cellsList = new List<SnapshotCell>(rawCells.Count);
        HashSet<(ushort QuoinIndex, short CellV)>? activeQuoins = null;
        bool needTerrainHeights = false;

        for (int ci = 0; ci < rawCells.Count; ci++)
        {
            var key = rawCells[ci];
            if (!city.TryGetWallCellState(key, out var cell) || cell is null)
            {
                continue;
            }
            decomposedKeys.Add(key);
            if (key.Kind == ConstructiveMemberKind.CornerQuoinColumn && cell.MissingCount > 0)
            {
                activeQuoins ??= new HashSet<(ushort QuoinIndex, short CellV)>();
                activeQuoins.Add((key.CornerQuoinIndex, key.CellV));
            }
            if (city.IsZoneCollapsed(key.BuildingId, key.ZoneIndex))
            {
                continue;
            }
            float segVisYBot = 0f;
            if (key.Kind == ConstructiveMemberKind.FramedWindowUnit &&
                city.Catalog.TryGetConstructiveZoneData(key.BuildingId, key.ZoneIndex, out var zData) &&
                key.SegIndex < zData.Segments.Length)
            {
                segVisYBot = city.Catalog.GetSegmentVisYBot(in zData.Segments[key.SegIndex], terrain);
            }
            else if (key.Kind == ConstructiveMemberKind.WallCell && cell.MissingCount >= 3)
            {
                needTerrainHeights = true;
            }
            cellsList.Add(new SnapshotCell(key, cell.MissingLo, cell.MissingHi, cell.MissingCount, segVisYBot));
        }

        var bm = city.Catalog.Buildings[entry.BuildingId];
        LocalTerrainHeightSnapshot? terrainHeights = needTerrainHeights
            ? LocalTerrainHeightSnapshot.Capture(terrain, in bm)
            : null;

        return new BreachBuildingSnapshot
        {
            BuildingId = entry.BuildingId,
            RenderVersion = renderVer,
            TerrainVerHash = terrainVerHash,
            TerrainTileVers = terrainTileVers,
            Cells = cellsList.ToArray(),
            DecomposedKeys = decomposedKeys,
            ActiveQuoins = activeQuoins,
            TerrainHeights = terrainHeights,
        };
    }

    private static bool HasAnyActiveQuoinSnapshot(
        ushort[] quoins,
        HashSet<(ushort QuoinIndex, short CellV)>? activeQuoins,
        float cellY0,
        float cellY1)
    {
        if (quoins.Length == 0 || activeQuoins is null)
        {
            return false;
        }
        short minQv = (short)MathF.Floor(cellY0 / ConstructiveGeometryKernel.CellHeightM);
        short maxQv = (short)MathF.Floor((cellY1 - 1e-4f) / ConstructiveGeometryKernel.CellHeightM);
        for (int i = 0; i < quoins.Length; i++)
        {
            ushort qi = quoins[i];
            for (short qv = minQv; qv <= maxQv; qv++)
            {
                if (activeQuoins.Contains((qi, qv)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static StagedBuildingBreach BuildStagedBuildingBreach(
        BreachBuildingSnapshot snap,
        SionCityCatalog catalog,
        WallAssemblyRecipe recipe)
    {
        var staged = new StagedBuildingBreach
        {
            BuildingId = snap.BuildingId,
            RenderVersion = snap.RenderVersion,
            TerrainVerHash = snap.TerrainVerHash,
            SyncedTerrainTileVers = snap.TerrainTileVers,
        };

        var cells = snap.Cells;
        if (cells.Length == 0)
        {
            return staged;
        }

        Span<float> sootByPrim = stackalloc float[WallAssemblyRecipe.ExpectedPrimitiveCount];
        var bZones = catalog.GetZonesForBuilding(snap.BuildingId);
        int staticCount = 0;
        int talusCount = 0;

        for (int ci = 0; ci < cells.Length; ci++)
        {
            ref readonly var cell = ref cells[ci];
            var key = cell.Key;

            CgaMaterialClass zoneMat = key.ZoneIndex < bZones.Length ? bZones[key.ZoneIndex].MaterialClass : CgaMaterialClass.FortressStone;
            int wallPal = catalog.TryResolveZoneWallPaletteId(key.BuildingId, key.ZoneIndex, out byte pal) ? pal : -1;
            if (key.Kind != ConstructiveMemberKind.WallCell)
            {
                staticCount += EmitConstructiveMemberStatic(catalog, snap, staged, in cell, zoneMat, wallPal, bZones);
                continue;
            }

            if (!catalog.TryGetConstructiveZoneData(key.BuildingId, key.ZoneIndex, out var zoneData) ||
                key.SegIndex >= zoneData.Segments.Length)
            {
                continue;
            }
            ref readonly var seg = ref zoneData.Segments[key.SegIndex];
            float cellY0 = MathF.Max(key.CellV * recipe.CellHeightM, seg.YBot);
            float cellY1 = MathF.Min((key.CellV + 1) * recipe.CellHeightM, seg.YTop);
            bool quoinMinActive = HasAnyActiveQuoinSnapshot(zoneData.QuoinIndicesMin[key.SegIndex], snap.ActiveQuoins, cellY0, cellY1);
            bool quoinMaxActive = HasAnyActiveQuoinSnapshot(zoneData.QuoinIndicesMax[key.SegIndex], snap.ActiveQuoins, cellY0, cellY1);
            var matProfile = ConstructiveMaterialProfile.ForClass(zoneMat);
            float wallTint = ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, ConstructivePrimRole.WallStone, wallPal);

            // Precompute per-stone soot from adjacent missing neighbors
            int primCount = Math.Min(recipe.Primitives.Length, WallAssemblyRecipe.ExpectedPrimitiveCount);
            sootByPrim.Clear();
            var bonds = recipe.Bonds;
            for (int bi = 0; bi < bonds.Length; bi++)
            {
                ref readonly var bond = ref bonds[bi];
                bool missA = cell.IsMissing(bond.NodeA);
                bool missB = cell.IsMissing(bond.NodeB);
                if (missA && !missB)
                {
                    sootByPrim[bond.NodeB] = MathF.Max(sootByPrim[bond.NodeB], 0.12f);
                }
                else if (missB && !missA)
                {
                    sootByPrim[bond.NodeA] = MathF.Max(sootByPrim[bond.NodeA], 0.12f);
                }
            }

            // 1. Emit surviving static primitives (!IsMissing(i)) + exposed rebar lattice in spalled/missing Concrete slots
            for (int pid = 0; pid < primCount; pid++)
            {
                ref readonly var prim = ref recipe.Primitives[pid];
                if (cell.IsMissing(pid))
                {
                    if (matProfile.HasRebarCage &&
                        (prim.Role == WallPrimitiveRole.OuterMoellon || prim.Role == WallPrimitiveRole.Boutisse) &&
                        seg.TryClipPrimitive(recipe, pid, key.CellU, key.CellV, out float ru0, out float ru1, out float ry0, out float ry1, out _, out _) &&
                        ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref ru0, ref ru1))
                    {
                        float dMid = -0.5f * seg.WallThicknessM;
                        float rebarHalfD = MathF.Min(0.08f, MathF.Max(0.03f, seg.WallThicknessM * 0.25f));
                        AddStaticStone(staged, BucketRebarGrid, in seg, ru0, ru1, ry0, ry1, dMid - rebarHalfD, dMid + rebarHalfD,
                            flipInnerFace: false,
                            isBlocage: false,
                            soot: 0.25f,
                            blockSeed: prim.BlockSeed,
                            matTintClass: ConstructiveKitCatalog.RebarShaderTintClass);
                        staticCount++;
                    }
                    continue;
                }
                if (!seg.TryClipPrimitive(recipe, pid, key.CellU, key.CellV, out float u0, out float u1, out float y0, out float y1, out float d0, out float d1) ||
                    !ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref u0, ref u1))
                {
                    continue;
                }
                // Subtle 3 mm proud step on anchored teeth overlapping intact neighbor to eliminate coplanar z-fighting
                if (prim.AnchoredToIntactNeighbor)
                {
                    if (prim.Role == WallPrimitiveRole.InnerMoellon)
                    {
                        d0 -= 0.003f;
                    }
                    else
                    {
                        d1 += 0.003f;
                    }
                }

                AddStaticStone(staged, PickWallCellBucket(zoneMat, prim.MeshVariantIndex), in seg, u0, u1, y0, y1, d0, d1,
                    prim.Role == WallPrimitiveRole.InnerMoellon,
                    prim.Role == WallPrimitiveRole.Blocage,
                    sootByPrim[pid],
                    prim.BlockSeed,
                    wallTint);
                staticCount++;
            }

            // 2. Emit anchored protruding teeth from intact right-neighbor cell (cu + 1, cv)
            short rightCu = (short)(key.CellU + 1);
            if (seg.OverlapsCell(rightCu, key.CellV, recipe.CellWidthM, recipe.CellHeightM) &&
                !snap.DecomposedKeys.Contains(new WallCellKey(key.BuildingId, key.ZoneIndex, key.SegIndex, rightCu, key.CellV)) &&
                !snap.DecomposedKeys.Contains(new WallCellKey(key.BuildingId, key.ZoneIndex, key.SegIndex, rightCu, key.CellV, (byte)ConstructiveMemberKind.FramedWindowUnit)))
            {
                for (int pid = 0; pid < primCount; pid++)
                {
                    if (!seg.TryClipRightNeighborTooth(recipe, pid, key.CellU, key.CellV, out float u0, out float clippedU1, out float y0, out float y1, out float d0, out float d1) ||
                        !ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref u0, ref clippedU1))
                    {
                        continue;
                    }
                    ref readonly var prim = ref recipe.Primitives[pid];
                    if (prim.Role == WallPrimitiveRole.InnerMoellon)
                    {
                        d0 -= 0.003f;
                    }
                    else
                    {
                        d1 += 0.003f;
                    }
                    AddStaticStone(staged, PickWallCellBucket(zoneMat, prim.MeshVariantIndex), in seg, u0, clippedU1, y0, y1, d0, d1,
                        prim.Role == WallPrimitiveRole.InnerMoellon,
                        prim.Role == WallPrimitiveRole.Blocage,
                        0.12f,
                        prim.BlockSeed,
                        wallTint);
                    staticCount++;
                }
            }

            // 3. Emit trimmed ChauxMortarMesh strictly for mortar-bearing walls (FortressStone & Masonry)
            //    where BOTH bonded neighbors survive (!IsMissing(a) && !IsMissing(b)). Suppressed on Concrete/Steel/Timber.
            if (matProfile.HasLimeMortar)
            {
                for (int bi = 0; bi < bonds.Length; bi++)
                {
                    ref readonly var bond = ref bonds[bi];
                    if (bond.InterfaceKind == WallBondKind.BlocageCore ||
                        cell.IsMissing(bond.NodeA) ||
                        cell.IsMissing(bond.NodeB))
                    {
                        continue;
                    }
                    recipe.GetAdaptedMortarDepthRange(in bond, seg.WallThicknessM, out float md0, out float md1);
                    if (seg.TryClipMortarBox(bond.MortarMinLocal, bond.MortarMaxLocal, md0, md1, key.CellU, key.CellV, recipe.CellWidthM, recipe.CellHeightM,
                        out float mu0, out float mu1, out float my0, out float my1, out float mcd0, out float mcd1) &&
                        ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref mu0, ref mu1, minWidthM: 0.004f))
                    {
                        // Inset mortar face slightly (-0.014 m) behind stone face so mortar sits authentically recessed
                        if (mcd1 > -0.014f)
                        {
                            mcd1 = -0.014f;
                        }
                        if (mcd1 - mcd0 >= 0.004f)
                        {
                            EmitMortarBox(in seg, mu0, mu1, my0, my1, mcd0, mcd1, staged.MortarPos, staged.MortarNorm, staged.MortarIdx);
                            staged.MortarRecords.Add(new EmittedMortarRecord(key, bi, bond.NodeA, bond.NodeB));
                        }
                    }
                }
            }

            // 4. Deterministic settled static talus hero stones (0 physics replay!)
            int missingHere = cell.MissingCount;
            if (missingHere >= 3 && snap.TerrainHeights is { } terrainHeights)
            {
                uint seed = (uint)(key.BuildingId * 73856093 ^ key.ZoneIndex * 19349663 ^ key.CellU * 83492791 ^ key.CellV * 297121507)
                    ^ (uint)(cell.MissingLo & 0xFFFFFFFFUL)
                    ^ (uint)(cell.MissingLo >> 32)
                    ^ (uint)(cell.MissingHi * 2654435761UL);
                if (seed == 0u) seed = 0x13579BDFu;

                int heroCount = Math.Clamp(missingHere * 3 / 4, 14, 38);
                float cellUMid = Math.Clamp((key.CellU + 0.5f) * recipe.CellWidthM, seg.UMin, seg.UMax);
                const float slopeStep = 0.35f;
                for (int hi = 0; hi < heroCount; hi++)
                {
                    float r0 = NextDetFloat(ref seed);
                    float r1 = NextDetFloat(ref seed);
                    float r2 = NextDetFloat(ref seed);
                    float r3 = NextDetFloat(ref seed);
                    float r4 = NextDetFloat(ref seed);
                    float r5 = NextDetFloat(ref seed);
                    float sizeBucket = NextDetFloat(ref seed);

                    // Spread across full downslope talus cone (0.10 .. 4.50 m), widening smoothly outward
                    float dPos = 0.10f + MathF.Pow(r1, 1.25f) * 4.40f;
                    float dNorm = (dPos - 0.10f) / 4.40f;
                    float uSpan = 1.25f + 1.65f * dNorm;
                    float uMargin = dPos < 0.85f ? 0.05f : -1.55f * dNorm;
                    float uLoBound = seg.UMin + uMargin;
                    float uHiBound = seg.UMax - uMargin;
                    if (uHiBound < uLoBound)
                    {
                        float uMid = 0.5f * (seg.UMin + seg.UMax);
                        uLoBound = uMid;
                        uHiBound = uMid;
                    }
                    float uPos = Math.Clamp(cellUMid + (r0 - 0.5f) * 2f * uSpan, uLoBound, uHiBound);

                    System.Numerics.Vector3 toeW = seg.LocalToWorld(uPos, seg.YBot, dPos);
                    float groundY = terrainHeights.SampleHeight(toeW.X, toeW.Z);
                    float hL = terrainHeights.SampleHeight(toeW.X - slopeStep, toeW.Z);
                    float hR = terrainHeights.SampleHeight(toeW.X + slopeStep, toeW.Z);
                    float hD = terrainHeights.SampleHeight(toeW.X, toeW.Z - slopeStep);
                    float hU = terrainHeights.SampleHeight(toeW.X, toeW.Z + slopeStep);
                    var slopeN = new GdVector3(hL - hR, 2f * slopeStep, hD - hU).Normalized();

                    bool isBlocage = r2 > 0.38f;
                    int bucketIdx = PickWallCellBucket(zoneMat, isBlocage ? (8 + (hi % 4)) : (hi % 6));
                    float talusTint = zoneMat == CgaMaterialClass.Masonry
                        ? ConstructiveKitCatalog.BacksteinBrickShaderTintClass
                        : wallTint;
                    float sx, sy, sz;
                    if (sizeBucket < 0.45f)
                    {
                        // Small angular quarry spalls
                        sx = 0.15f + r3 * 0.13f;
                        sy = 0.10f + r4 * 0.09f;
                        sz = 0.14f + r5 * 0.11f;
                    }
                    else if (sizeBucket < 0.85f || dPos >= 3.0f)
                    {
                        // Medium moellon stones
                        sx = 0.28f + r3 * 0.18f;
                        sy = 0.18f + r4 * 0.12f;
                        sz = 0.24f + r5 * 0.16f;
                    }
                    else
                    {
                        // Large hero limestone blocks (concentrated near toe < 3.0 m)
                        sx = 0.46f + r3 * 0.30f;
                        sy = 0.26f + r4 * 0.16f;
                        sz = 0.36f + r5 * 0.24f;
                    }

                    float yaw = NextDetFloat(ref seed) * MathF.Tau;
                    var yawDir = new GdVector3(MathF.Cos(yaw), 0f, MathF.Sin(yaw));
                    var bX = yawDir - slopeN * yawDir.Dot(slopeN);
                    if (bX.LengthSquared() < 1e-6f)
                    {
                        bX = new GdVector3(1f, 0f, 0f) - slopeN * slopeN.X;
                    }
                    bX = bX.Normalized();
                    var bZ = bX.Cross(slopeN).Normalized();
                    var slopeBasis = new GdBasis(bX, slopeN, bZ);
                    float pitch = (NextDetFloat(ref seed) - 0.5f) * 0.50f;
                    float roll = (NextDetFloat(ref seed) - 0.5f) * 0.50f;
                    var rot = slopeBasis * GdBasis.FromEuler(new GdVector3(pitch, 0f, roll));

                    var stonePos = new GdVector3(toeW.X, groundY, toeW.Z) + slopeN * (sy * (0.34f - 0.06f * dNorm));
                    var xf = new GdTransform3D(
                        ScaleLocal(rot, new GdVector3(sx, sy, sz)),
                        stonePos);
                    float soot = 0.04f + r4 * 0.07f;
                    staged.Stones.Add(new StaticStoneEntry
                    {
                        BucketIndex = bucketIdx,
                        Xform = xf,
                        Custom = new GdColor(soot, isBlocage ? 1.0f : 0.0f, r2, talusTint),
                    });
                    staged.BucketMask |= 1u << bucketIdx;
                    talusCount++;
                }
            }
        }

        staged.StaticStoneCount = staticCount;
        staged.TalusHeroStoneCount = talusCount;
        return staged;
    }

    private int CommitDirtyMortarTiles(int maxCommits, GdVector3 camPos)
    {
        if (_dirtyMortarTileCount <= 0 || maxCommits <= 0)
        {
            return 0;
        }

        int committed = 0;
        const float halfMap = SionCityCatalog.TileGrid * SionCityCatalog.TileSizeMeters * 0.5f;

        while (committed < maxCommits && _dirtyMortarTileCount > 0)
        {
            int bestTile = -1;
            float bestDistSq = float.PositiveInfinity;
            for (int tileIdx = 0; tileIdx < _dirtyMortarTiles.Length; tileIdx++)
            {
                if (!_dirtyMortarTiles[tileIdx])
                {
                    continue;
                }
                if (maxCommits == int.MaxValue)
                {
                    bestTile = tileIdx;
                    break;
                }
                int tx = tileIdx % SionCityCatalog.TileGrid;
                int tz = tileIdx / SionCityCatalog.TileGrid;
                float cx = -halfMap + (tx + 0.5f) * SionCityCatalog.TileSizeMeters;
                float cz = -halfMap + (tz + 0.5f) * SionCityCatalog.TileSizeMeters;
                float dx = cx - camPos.X;
                float dz = cz - camPos.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestTile = tileIdx;
                }
            }

            if (bestTile < 0)
            {
                _dirtyMortarTileCount = 0;
                break;
            }

            _dirtyMortarTiles[bestTile] = false;
            _dirtyMortarTileCount--;

            _tileMortarPosScratch.Clear();
            _tileMortarNormScratch.Clear();
            _tileMortarIdxScratch.Clear();

            var tileBuildings = _buildingsByTile[bestTile];
            if (tileBuildings is not null)
            {
                for (int bi = 0; bi < tileBuildings.Count; bi++)
                {
                    var entry = tileBuildings[bi];
                    if (entry.MortarIdx.Count == 0)
                    {
                        continue;
                    }
                    int vBase = _tileMortarPosScratch.Count;
                    _tileMortarPosScratch.AddRange(entry.MortarPos);
                    _tileMortarNormScratch.AddRange(entry.MortarNorm);
                    for (int ii = 0; ii < entry.MortarIdx.Count; ii++)
                    {
                        _tileMortarIdxScratch.Add(vBase + entry.MortarIdx[ii]);
                    }
                }
            }

            int oldFaces = _mortarTileFaceCounts[bestTile];
            int newFaces;
            if (_tileMortarPosScratch.Count == 0 || _tileMortarIdxScratch.Count == 0)
            {
                newFaces = 0;
                if (_mortarTileMeshes[bestTile] is { } existingMesh)
                {
                    existingMesh.ClearSurfaces();
                }
                if (_mortarTileInstances[bestTile] is { } existingInst)
                {
                    existingInst.Visible = false;
                }
            }
            else
            {
                var (inst, mesh) = EnsureMortarTileSlot(bestTile);
                mesh.ClearSurfaces();
                var arrays = new Godot.Collections.Array();
                arrays.Resize((int)Mesh.ArrayType.Max);
                arrays[(int)Mesh.ArrayType.Vertex] = _tileMortarPosScratch.ToArray();
                arrays[(int)Mesh.ArrayType.Normal] = _tileMortarNormScratch.ToArray();
                arrays[(int)Mesh.ArrayType.Index] = _tileMortarIdxScratch.ToArray();
                mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
                mesh.SurfaceSetMaterial(0, _mortarMaterial);
                inst.Visible = true;
                newFaces = _tileMortarIdxScratch.Count / 3;
            }

            _mortarTileFaceCounts[bestTile] = newFaces;
            TrimmedMortarFaceCount += newFaces - oldFaces;
            committed++;
        }

        return committed;
    }

    private void CommitDirtyStaticBuckets(uint dirtyBucketMask)
    {
        if (dirtyBucketMask == 0u)
        {
            return;
        }

        var buckets = _buckets!;
        for (int bi = 0; bi < buckets.Length; bi++)
        {
            if ((dirtyBucketMask & (1u << bi)) == 0u)
            {
                continue;
            }
            buckets[bi].StaticInstances.Clear();
        }

        foreach (var entry in _cachedBuildings.Values)
        {
            if ((entry.BucketMask & dirtyBucketMask) == 0u)
            {
                continue;
            }
            var stones = entry.Stones;
            for (int si = 0; si < stones.Count; si++)
            {
                var st = stones[si];
                if ((dirtyBucketMask & (1u << st.BucketIndex)) != 0u)
                {
                    buckets[st.BucketIndex].StaticInstances.Add(st);
                }
            }
        }

        for (int bi = 0; bi < buckets.Length; bi++)
        {
            if ((dirtyBucketMask & (1u << bi)) == 0u)
            {
                continue;
            }
            var b = buckets[bi];
            int total = b.StaticInstances.Count;
            b.ActiveCount = total;
            if (total == 0)
            {
                MultiMeshBufferHelper.Commit16(b.MultiMesh, ref b.StagingBuffer, 0);
                b.Node.Visible = false;
                continue;
            }
            if (b.MultiMesh.InstanceCount < total)
            {
                b.MultiMesh.InstanceCount = Math.Max(32, total * 2);
            }
            float[] staging = MultiMeshBufferHelper.EnsureStagingBuffer16(b.MultiMesh, ref b.StagingBuffer);
            for (int i = 0; i < total; i++)
            {
                var st = b.StaticInstances[i];
                MultiMeshBufferHelper.WriteInstance16(staging, i, in st.Xform, in st.Custom);
            }
            MultiMeshBufferHelper.Commit16(b.MultiMesh, ref b.StagingBuffer, total);
            b.Node.Visible = true;
        }
    }

    private void CommitTransientBuckets()
    {
        var tBuckets = _transientBuckets!;
        uint activeMask = 0u;
        for (int bi = 0; bi < tBuckets.Length; bi++)
        {
            tBuckets[bi].ActiveCount = 0;
        }

        for (int ti = 0; ti < _transientStones.Count; ti++)
        {
            int bi = _transientStones[ti].BucketIndex;
            if ((uint)bi < (uint)tBuckets.Length)
            {
                tBuckets[bi].ActiveCount++;
                activeMask |= 1u << bi;
            }
        }

        uint touchedMask = activeMask | _prevTransientBucketMask;
        _prevTransientBucketMask = activeMask;
        if (touchedMask == 0u)
        {
            return;
        }

        for (int bi = 0; bi < tBuckets.Length; bi++)
        {
            if ((touchedMask & (1u << bi)) == 0u)
            {
                continue;
            }
            var b = tBuckets[bi];
            int total = b.ActiveCount;
            if (total == 0)
            {
                MultiMeshBufferHelper.Commit16(b.MultiMesh, ref b.StagingBuffer, 0);
                b.Node.Visible = false;
                continue;
            }
            if (b.MultiMesh.InstanceCount < total)
            {
                b.MultiMesh.InstanceCount = Math.Max(32, total * 2);
            }
            _ = MultiMeshBufferHelper.EnsureStagingBuffer16(b.MultiMesh, ref b.StagingBuffer);
        }

        Span<int> cursors = stackalloc int[TotalBucketCount];
        for (int ti = 0; ti < _transientStones.Count; ti++)
        {
            var ts = _transientStones[ti];
            int bi = ts.BucketIndex;
            if ((uint)bi >= (uint)tBuckets.Length) continue;
            int idx = cursors[bi]++;
            var xf = new GdTransform3D(ScaleLocal(ts.Rotation, ts.Scale), ts.Position);
            MultiMeshBufferHelper.WriteInstance16(tBuckets[bi].StagingBuffer!, idx, in xf, in ts.Custom);
        }

        for (int bi = 0; bi < tBuckets.Length; bi++)
        {
            if ((activeMask & (1u << bi)) == 0u)
            {
                continue;
            }
            var b = tBuckets[bi];
            MultiMeshBufferHelper.Commit16(b.MultiMesh, ref b.StagingBuffer, b.ActiveCount);
            b.Node.Visible = true;
        }
    }

    private static int PickWallCellBucket(CgaMaterialClass zoneMat, int valereBucketIndex) => zoneMat switch
    {
        CgaMaterialClass.FortressStone => valereBucketIndex,
        CgaMaterialClass.Masonry => BucketBrickChunk,
        CgaMaterialClass.Concrete => BucketConcreteSlabChunk,
        CgaMaterialClass.Steel => BucketCorrugatedSteel,
        CgaMaterialClass.TimberOrGlass => BucketTimberBeam,
        _ => valereBucketIndex,
    };

    private static int PickBucketForConstructiveRole(CgaMaterialClass zoneMat, ConstructivePrimRole role, int pid) => role switch
    {
        ConstructivePrimRole.CornerQuoinWingA or ConstructivePrimRole.CornerQuoinWingB =>
            zoneMat == CgaMaterialClass.Concrete ? BucketConcreteSlabChunk :
            zoneMat == CgaMaterialClass.Steel ? BucketCorrugatedSteel :
            zoneMat == CgaMaterialClass.TimberOrGlass ? BucketTimberBeam :
            BucketQuoinBlock,
        ConstructivePrimRole.WindowLintel or ConstructivePrimRole.WindowSill =>
            zoneMat == CgaMaterialClass.Concrete ? BucketConcreteSlabChunk :
            zoneMat == CgaMaterialClass.Steel ? BucketCorrugatedSteel :
            zoneMat == CgaMaterialClass.TimberOrGlass ? BucketTimberBeam :
            BucketLintelStone,
        ConstructivePrimRole.WindowShutter => BucketTimberShutter,
        ConstructivePrimRole.WindowGlass => BucketBrokenWindowGlass,
        ConstructivePrimRole.SlabPlateUpper or ConstructivePrimRole.SlabPlateLower or ConstructivePrimRole.SlabJoistRib =>
            zoneMat == CgaMaterialClass.Steel ? BucketCorrugatedSteel :
            zoneMat == CgaMaterialClass.TimberOrGlass ? BucketTimberBeam :
            BucketConcreteSlabChunk,
        _ => PickWallCellBucket(zoneMat, pid % 6),
    };

    private static int ResolveZoneWallPaletteId(SionCityDestructionState city, ushort buildingId, byte zoneIndex) =>
        city.Catalog.TryResolveZoneWallPaletteId(buildingId, zoneIndex, out byte pal) ? pal : -1;

    private static int EmitConstructiveMemberStatic(
        SionCityCatalog catalog,
        BreachBuildingSnapshot snap,
        StagedBuildingBreach staged,
        in SnapshotCell cell,
        CgaMaterialClass zoneMat,
        int wallPal,
        ReadOnlySpan<CgaZoneMeta> bZones)
    {
        var key = cell.Key;
        int emitted = 0;
        var topo = catalog.GetConstructiveTopology(key.BuildingId);
        var matProfile = ConstructiveMaterialProfile.ForClass(zoneMat);

        if (key.Kind == ConstructiveMemberKind.CornerQuoinColumn)
        {
            if (!topo.TryGetQuoinNode(key.CornerQuoinIndex, out var qNode))
            {
                return 0;
            }
            Span<ConstructiveObb> qBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.CornerQuoinPrimitiveCount];
            int cnt = ConstructiveGeometryKernel.BuildCornerQuoinWorldBoxes(in qNode, key.CellV, ConstructiveGeometryKernel.CellHeightM, qBoxes);
            for (int pid = 0; pid < cnt; pid++)
            {
                if (cell.IsMissing(pid) || !qBoxes[pid].IsValid) continue;
                int bucket = PickBucketForConstructiveRole(zoneMat, qBoxes[pid].Role, pid);
                AddStaticObb(staged, bucket, in qBoxes[pid], 0.14f, (pid * 0.17f) % 1f,
                    ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, qBoxes[pid].Role, wallPal));
                emitted++;
            }
            return emitted;
        }

        if (key.Kind == ConstructiveMemberKind.FloorSlabQuadrant)
        {
            if (key.ZoneIndex >= bZones.Length) return 0;
            var sBoxes = catalog.GetFloorSlabQuadBoxes(key.BuildingId, key.ZoneIndex, key.SegIndex);
            int cnt = sBoxes.Length;
            for (int pid = 0; pid < cnt; pid++)
            {
                if (!sBoxes[pid].IsValid) continue;
                if (cell.IsMissing(pid))
                {
                    if (matProfile.HasRebarCage && sBoxes[pid].Role == ConstructivePrimRole.SlabPlateUpper)
                    {
                        AddStaticObb(staged, BucketRebarGrid, in sBoxes[pid], 0.25f, (pid * 0.23f) % 1f,
                            ConstructiveKitCatalog.RebarShaderTintClass, horizontalRebar: true);
                        emitted++;
                    }
                    continue;
                }
                int bucket = PickBucketForConstructiveRole(zoneMat, sBoxes[pid].Role, pid);
                AddStaticObb(staged, bucket, in sBoxes[pid], 0.18f, (pid * 0.23f) % 1f,
                    ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, sBoxes[pid].Role, wallPal));
                emitted++;
            }
            return emitted;
        }

        if (key.Kind == ConstructiveMemberKind.FramedWindowUnit)
        {
            if (!catalog.TryGetConstructiveZoneData(key.BuildingId, key.ZoneIndex, out var zData) ||
                key.SegIndex >= zData.Segments.Length)
            {
                return 0;
            }
            ref readonly var seg = ref zData.Segments[key.SegIndex];
            var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[key.SegIndex]];
            bool hasWinOvr = topo.TryGetWinOverride(key.ZoneIndex, key.SegIndex, out var winOvr);
            bool allowProcWin = key.ZoneIndex < bZones.Length &&
                catalog.SupportsZoneProceduralWindows(key.BuildingId, key.ZoneIndex, in bZones[key.ZoneIndex]);
            float segVisYBot = cell.SegVisYBot;
            float segTerrainY = segVisYBot - 0.75f;
            var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, segVisYBot, allowProcWin);
            if (!ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                in seg, in prof, hasWinOvr, in winOvr, in grid, key.CellU, key.CellV, out var winSpec, segTerrainY, segVisYBot, allowProcWin))
            {
                return 0;
            }
            grid.GetCellBoundsY(in seg, key.CellV, out float cellY0, out float cellY1);
            bool quoinMinActive = HasAnyActiveQuoinSnapshot(zData.QuoinIndicesMin[key.SegIndex], snap.ActiveQuoins, cellY0, cellY1);
            bool quoinMaxActive = HasAnyActiveQuoinSnapshot(zData.QuoinIndicesMax[key.SegIndex], snap.ActiveQuoins, cellY0, cellY1);
            Span<ConstructiveLocalBox> wBoxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
            int cnt = ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(
                in seg, in winSpec, in grid, key.CellU, key.CellV, wBoxes);
            for (int pid = 0; pid < cnt; pid++)
            {
                if (cell.IsMissing(pid) || !wBoxes[pid].IsValid) continue;
                ref readonly var wb = ref wBoxes[pid];
                float wu0 = wb.U0, wu1 = wb.U1;
                if (!ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref wu0, ref wu1))
                {
                    continue;
                }
                int bucket = PickBucketForConstructiveRole(zoneMat, wb.Role, pid);
                float matTint = ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, wb.Role, wallPal);
                AddStaticStone(staged, bucket, in seg, wu0, wu1, wb.Y0, wb.Y1, wb.D0, wb.D1,
                    flipInnerFace: false, isBlocage: false, soot: 0.12f, blockSeed: (pid * 0.13f) % 1f, matTintClass: matTint);
                emitted++;
            }
            return emitted;
        }

        return 0;
    }

    private void EmitConstructiveTransientBurst(
        SionCityDestructionState city,
        WallBreachEvent wbe,
        ConstructiveMemberKind kind,
        CgaMaterialClass zoneMat,
        ulong newLo)
    {
        var topo = city.Catalog.GetConstructiveTopology(wbe.BuildingId);
        int wallPal = ResolveZoneWallPaletteId(city, wbe.BuildingId, wbe.ZoneIndex);
        int maxBurst = 14;
        int spawned = 0;

        if (kind == ConstructiveMemberKind.CornerQuoinColumn)
        {
            ushort quoinIdx = (ushort)(wbe.SegIndex | (((ushort)wbe.CellU) << 8));
            if (topo.TryGetQuoinNode(quoinIdx, out var qNode))
            {
                Span<ConstructiveObb> qBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.CornerQuoinPrimitiveCount];
                int cnt = ConstructiveGeometryKernel.BuildCornerQuoinWorldBoxes(in qNode, wbe.CellV, ConstructiveGeometryKernel.CellHeightM, qBoxes);
                for (int pid = 0; pid < cnt && spawned < maxBurst; pid++)
                {
                    if (((newLo >> pid) & 1UL) == 0UL || !qBoxes[pid].IsValid) continue;
                    SpawnTransientFromObb(in qBoxes[pid], PickBucketForConstructiveRole(zoneMat, qBoxes[pid].Role, pid),
                        ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, qBoxes[pid].Role, wallPal), wbe.Impulse, dropDownward: false);
                    spawned++;
                }
            }
        }
        else if (kind == ConstructiveMemberKind.FloorSlabQuadrant)
        {
            var bZones = city.Catalog.GetZonesForBuilding(wbe.BuildingId);
            if (wbe.ZoneIndex >= bZones.Length) return;
            var sBoxes = city.Catalog.GetFloorSlabQuadBoxes(wbe.BuildingId, wbe.ZoneIndex, wbe.SegIndex);
            int cnt = sBoxes.Length;
            for (int pid = 0; pid < cnt && spawned < maxBurst; pid++)
            {
                if (((newLo >> pid) & 1UL) == 0UL || !sBoxes[pid].IsValid) continue;
                SpawnTransientFromObb(in sBoxes[pid], PickBucketForConstructiveRole(zoneMat, sBoxes[pid].Role, pid),
                    ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, sBoxes[pid].Role, wallPal), wbe.Impulse, dropDownward: true);
                spawned++;
            }
        }
        else if (kind == ConstructiveMemberKind.FramedWindowUnit &&
                 city.Catalog.TryGetConstructiveZoneData(wbe.BuildingId, wbe.ZoneIndex, out var zData) &&
                 wbe.SegIndex < zData.Segments.Length)
        {
            ref readonly var seg = ref zData.Segments[wbe.SegIndex];
            var prof = city.Catalog.ConstructiveProfiles[zData.ProfileIndices[wbe.SegIndex]];
            bool hasWinOvr = topo.TryGetWinOverride(wbe.ZoneIndex, wbe.SegIndex, out var winOvr);
            var bZones = city.Catalog.GetZonesForBuilding(wbe.BuildingId);
            bool allowProcWin = wbe.ZoneIndex < bZones.Length &&
                city.Catalog.SupportsZoneProceduralWindows(wbe.BuildingId, wbe.ZoneIndex, in bZones[wbe.ZoneIndex]);
            float segVisYBot = city.Catalog.GetSegmentVisYBot(in seg, _boundTerrain);
            float segTerrainY = segVisYBot - 0.75f;
            var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, segVisYBot, allowProcWin);
            if (!ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                in seg, in prof, hasWinOvr, in winOvr, in grid, wbe.CellU, wbe.CellV, out var winSpec, segTerrainY, segVisYBot, allowProcWin))
            {
                return;
            }
            Span<ConstructiveLocalBox> wBoxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
            int cnt = ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(
                in seg, in winSpec, in grid, wbe.CellU, wbe.CellV, wBoxes);
            for (int pid = 0; pid < cnt && spawned < maxBurst; pid++)
            {
                if (((newLo >> pid) & 1UL) == 0UL || !wBoxes[pid].IsValid) continue;
                ref readonly var wb = ref wBoxes[pid];
                var obb = new ConstructiveObb(
                    wb.PrimId, wb.Role,
                    seg.LocalToWorld(wb.U0, wb.Y0, wb.D0),
                    seg.T_U, System.Numerics.Vector3.UnitY, seg.N_Out,
                    wb.U1 - wb.U0, wb.Y1 - wb.Y0, wb.D1 - wb.D0);
                SpawnTransientFromObb(in obb, PickBucketForConstructiveRole(zoneMat, wb.Role, pid),
                    ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, wb.Role, wallPal), wbe.Impulse, dropDownward: false);
                spawned++;
            }
        }
    }

    private void SpawnTransientFromObb(in ConstructiveObb obb, int bucketIdx, float matTintClass, float impulse, bool dropDownward = false)
    {
        var c = obb.Center;
        var bx = new GdVector3(obb.AxisU.X, obb.AxisU.Y, obb.AxisU.Z);
        var by = new GdVector3(obb.AxisV.X, obb.AxisV.Y, obb.AxisV.Z);
        var bz = new GdVector3(obb.AxisW.X, obb.AxisW.Y, obb.AxisW.Z);
        var basis = new GdBasis(bx, by, bz);
        if (basis.Determinant() < 0f)
        {
            basis.X = -basis.X;
        }
        float impScale = Math.Clamp(impulse / 85f, 0.4f, 1.5f);
        var vel = dropDownward
            ? new GdVector3((NextFloat() - 0.5f) * 2.2f, -(1.2f + NextFloat() * 2.4f) * impScale, (NextFloat() - 0.5f) * 2.2f)
            : bz * (2.0f + NextFloat() * 3.0f) * impScale
                + bx * ((NextFloat() - 0.5f) * 2.4f)
                + GdVector3.Up * (0.5f + NextFloat() * 2.0f);
        var angVel = new GdVector3(
            (NextFloat() * 2f - 1f) * 6.0f,
            (NextFloat() * 2f - 1f) * 6.0f,
            (NextFloat() * 2f - 1f) * 6.0f);
        if (_transientStones.Count >= MaxTransientStones)
        {
            _transientStones.RemoveAt(0);
        }
        _transientStones.Add(new TransientFallingStone
        {
            BucketIndex = bucketIdx,
            Position = new GdVector3(c.X, c.Y, c.Z),
            Rotation = basis,
            Scale = new GdVector3(obb.SizeU, obb.SizeV, obb.SizeW),
            Velocity = vel,
            AngularVelocity = angVel,
            Custom = new GdColor(0.28f, 0.0f, NextFloat(), matTintClass),
            Age = 0f,
            Lifetime = 1.55f + NextFloat() * 0.45f,
            Settled = false,
        });
        _transientDirty = true;
    }

    private static void AddStaticObb(
        StagedBuildingBreach entry,
        int bucketIdx,
        in ConstructiveObb obb,
        float soot,
        float blockSeed,
        float matTintClass,
        bool horizontalRebar = false)
    {
        var c = obb.Center;
        GdBasis basis;
        if (horizontalRebar)
        {
            // Map BuildRebarGridMesh local XY onto horizontal slab (AxisU x AxisW), Z onto slab thickness (AxisV)
            basis = new GdBasis(
                new GdVector3(obb.AxisU.X * obb.SizeU, obb.AxisU.Y * obb.SizeU, obb.AxisU.Z * obb.SizeU),
                new GdVector3(obb.AxisW.X * obb.SizeW, obb.AxisW.Y * obb.SizeW, obb.AxisW.Z * obb.SizeW),
                new GdVector3(obb.AxisV.X * obb.SizeV, obb.AxisV.Y * obb.SizeV, obb.AxisV.Z * obb.SizeV));
            if (basis.Determinant() < 0f)
            {
                basis.Z = -basis.Z;
            }
        }
        else
        {
            basis = new GdBasis(
                new GdVector3(obb.AxisU.X * obb.SizeU, obb.AxisU.Y * obb.SizeU, obb.AxisU.Z * obb.SizeU),
                new GdVector3(obb.AxisV.X * obb.SizeV, obb.AxisV.Y * obb.SizeV, obb.AxisV.Z * obb.SizeV),
                new GdVector3(obb.AxisW.X * obb.SizeW, obb.AxisW.Y * obb.SizeW, obb.AxisW.Z * obb.SizeW));
            if (basis.Determinant() < 0f)
            {
                basis.X = -basis.X;
            }
        }
        entry.Stones.Add(new StaticStoneEntry
        {
            BucketIndex = bucketIdx,
            Xform = new GdTransform3D(basis, new GdVector3(c.X, c.Y, c.Z)),
            Custom = new GdColor(soot, 0.0f, blockSeed, matTintClass),
        });
        entry.BucketMask |= 1u << bucketIdx;
    }

    private static void AddStaticStone(
        StagedBuildingBreach entry,
        int bucketIdx,
        in WallBaySegment seg,
        float u0, float u1,
        float y0, float y1,
        float d0, float d1,
        bool flipInnerFace,
        bool isBlocage,
        float soot,
        float blockSeed,
        float matTintClass = 0.0f)
    {
        System.Numerics.Vector3 wc = seg.LocalToWorld(0.5f * (u0 + u1), 0.5f * (y0 + y1), 0.5f * (d0 + d1));
        var basis = BuildCellLocalBasis(in seg, flipInnerFace);
        var scale = new GdVector3(u1 - u0, y1 - y0, d1 - d0);
        var xf = new GdTransform3D(ScaleLocal(basis, scale), new GdVector3(wc.X, wc.Y, wc.Z));
        entry.Stones.Add(new StaticStoneEntry
        {
            BucketIndex = bucketIdx,
            Xform = xf,
            Custom = new GdColor(soot, isBlocage ? 1.0f : 0.0f, blockSeed, matTintClass),
        });
        entry.BucketMask |= 1u << bucketIdx;
    }

    private static GdBasis ScaleLocal(in GdBasis basis, in GdVector3 scale) =>
        new(basis.X * scale.X, basis.Y * scale.Y, basis.Z * scale.Z);

    private static GdBasis BuildCellLocalBasis(in WallBaySegment seg, bool flipInnerFace)
    {
        GdVector3 tu = new(seg.T_U.X, seg.T_U.Y, seg.T_U.Z);
        GdVector3 nOut = new(seg.N_Out.X, seg.N_Out.Y, seg.N_Out.Z);
        return flipInnerFace
            ? new GdBasis(-tu, GdVector3.Up, -nOut)
            : new GdBasis(tu, GdVector3.Up, nOut);
    }

    private static void EmitMortarBox(
        in WallBaySegment seg,
        float u0, float u1,
        float y0, float y1,
        float d0, float d1,
        List<GdVector3> outPos,
        List<GdVector3> outNorm,
        List<int> outIdx)
    {
        GdVector3 ToGd(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);
        GdVector3 p000 = ToGd(seg.LocalToWorld(u0, y0, d0));
        GdVector3 p100 = ToGd(seg.LocalToWorld(u1, y0, d0));
        GdVector3 p110 = ToGd(seg.LocalToWorld(u1, y1, d0));
        GdVector3 p010 = ToGd(seg.LocalToWorld(u0, y1, d0));
        GdVector3 p001 = ToGd(seg.LocalToWorld(u0, y0, d1));
        GdVector3 p101 = ToGd(seg.LocalToWorld(u1, y0, d1));
        GdVector3 p111 = ToGd(seg.LocalToWorld(u1, y1, d1));
        GdVector3 p011 = ToGd(seg.LocalToWorld(u0, y1, d1));

        GdVector3 tu = new(seg.T_U.X, seg.T_U.Y, seg.T_U.Z);
        GdVector3 nOut = new(seg.N_Out.X, seg.N_Out.Y, seg.N_Out.Z);

        EmitCwQuad(p001, p101, p111, p011, nOut, outPos, outNorm, outIdx);   // +n
        EmitCwQuad(p100, p000, p010, p110, -nOut, outPos, outNorm, outIdx);  // -n
        EmitCwQuad(p000, p001, p011, p010, -tu, outPos, outNorm, outIdx);    // -u
        EmitCwQuad(p101, p100, p110, p111, tu, outPos, outNorm, outIdx);     // +u
        EmitCwQuad(p000, p100, p101, p001, GdVector3.Down, outPos, outNorm, outIdx); // -y
        EmitCwQuad(p011, p111, p110, p010, GdVector3.Up, outPos, outNorm, outIdx);   // +y
    }

    private static void EmitCwQuad(
        GdVector3 a, GdVector3 b, GdVector3 c, GdVector3 d,
        GdVector3 normal,
        List<GdVector3> outPos,
        List<GdVector3> outNorm,
        List<int> outIdx)
    {
        int baseV = outPos.Count;
        outPos.Add(a); outPos.Add(b); outPos.Add(c); outPos.Add(d);
        outNorm.Add(normal); outNorm.Add(normal); outNorm.Add(normal); outNorm.Add(normal);
        // CW front-face winding for Godot cull_back
        outIdx.Add(baseV + 0); outIdx.Add(baseV + 2); outIdx.Add(baseV + 1);
        outIdx.Add(baseV + 0); outIdx.Add(baseV + 3); outIdx.Add(baseV + 2);
    }

    private float NextFloat()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FFFFFFu) / 16777216f;
    }

    private static ArrayMesh BuildBrickChunkMesh()
    {
        var pos = new List<GdVector3>(48);
        var norm = new List<GdVector3>(48);
        var uv = new List<Godot.Vector2>(48);
        var col = new List<GdColor>(48);
        var idx = new List<int>(72);
        // Two staggered brick courses forming an authentic toothed Backstein masonry cluster in [-0.5..+0.5]^3
        AddUnitBox(pos, norm, uv, col, idx, -0.50f, 0.34f, -0.50f, 0.02f, -0.50f, 0.50f, 0.86f);
        AddUnitBox(pos, norm, uv, col, idx, -0.34f, 0.50f, -0.02f, 0.50f, -0.46f, 0.46f, 0.96f);
        return CommitProceduralArrayMesh(pos, norm, uv, col, idx);
    }

    private static ArrayMesh BuildRebarGridMesh()
    {
        var pos = new List<GdVector3>(144);
        var norm = new List<GdVector3>(144);
        var uv = new List<Godot.Vector2>(144);
        var col = new List<GdColor>(144);
        var idx = new List<int>(216);
        // Exposed deformed vertical & horizontal reinforcement bars with slight blast bend
        AddUnitBox(pos, norm, uv, col, idx, -0.29f, -0.21f, -0.50f, 0.04f, -0.14f, 0.14f, 0.72f);
        AddUnitBox(pos, norm, uv, col, idx, -0.25f, -0.17f, 0.00f, 0.50f, -0.08f, 0.20f, 0.80f);
        AddUnitBox(pos, norm, uv, col, idx, 0.21f, 0.29f, -0.50f, 0.02f, -0.14f, 0.14f, 0.72f);
        AddUnitBox(pos, norm, uv, col, idx, 0.16f, 0.24f, -0.02f, 0.50f, -0.20f, 0.08f, 0.80f);
        AddUnitBox(pos, norm, uv, col, idx, -0.50f, 0.50f, -0.27f, -0.19f, 0.10f, 0.32f, 0.78f);
        AddUnitBox(pos, norm, uv, col, idx, -0.50f, 0.50f, 0.19f, 0.27f, -0.32f, -0.10f, 0.78f);
        return CommitProceduralArrayMesh(pos, norm, uv, col, idx);
    }

    private static ArrayMesh BuildCorrugatedSteelMesh()
    {
        var pos = new List<GdVector3>(192);
        var norm = new List<GdVector3>(192);
        var uv = new List<Godot.Vector2>(192);
        var col = new List<GdColor>(192);
        var idx = new List<int>(288);
        const int Strips = 8;
        const float HalfD = 0.10f;
        for (int s = 0; s < Strips; s++)
        {
            float t0 = s / (float)Strips;
            float t1 = (s + 1) / (float)Strips;
            float x0 = -0.5f + t0;
            float x1 = -0.5f + t1;
            float z0 = 0.26f * MathF.Sin(t0 * MathF.Tau * 2f);
            float z1 = 0.26f * MathF.Sin(t1 * MathF.Tau * 2f);
            var nFront = new GdVector3(-(z1 - z0), 0f, x1 - x0).Normalized();
            var nBack = -nFront;

            var f00 = new GdVector3(x0, -0.5f, z0 + HalfD);
            var f10 = new GdVector3(x1, -0.5f, z1 + HalfD);
            var f11 = new GdVector3(x1, 0.5f, z1 + HalfD);
            var f01 = new GdVector3(x0, 0.5f, z0 + HalfD);
            var b00 = new GdVector3(x0, -0.5f, z0 - HalfD);
            var b10 = new GdVector3(x1, -0.5f, z1 - HalfD);
            var b11 = new GdVector3(x1, 0.5f, z1 - HalfD);
            var b01 = new GdVector3(x0, 0.5f, z0 - HalfD);

            EmitMeshQuad(f00, f10, f11, f01, nFront, 0.94f, pos, norm, uv, col, idx);
            EmitMeshQuad(b10, b00, b01, b11, nBack, 0.80f, pos, norm, uv, col, idx);
            EmitMeshQuad(f01, f11, b11, b01, GdVector3.Up, 0.88f, pos, norm, uv, col, idx);
            EmitMeshQuad(b00, b10, f10, f00, GdVector3.Down, 0.76f, pos, norm, uv, col, idx);
            if (s == 0)
            {
                EmitMeshQuad(b00, f00, f01, b01, GdVector3.Left, 0.82f, pos, norm, uv, col, idx);
            }
            if (s == Strips - 1)
            {
                EmitMeshQuad(f10, b10, b11, f11, GdVector3.Right, 0.82f, pos, norm, uv, col, idx);
            }
        }
        return CommitProceduralArrayMesh(pos, norm, uv, col, idx);
    }

    private static ArrayMesh BuildTimberBeamMesh()
    {
        var pos = new List<GdVector3>(48);
        var norm = new List<GdVector3>(48);
        var uv = new List<Godot.Vector2>(48);
        var col = new List<GdColor>(48);
        var idx = new List<int>(72);
        // Staggered splintered timber planks/studs in [-0.5..+0.5]^3
        AddUnitBox(pos, norm, uv, col, idx, -0.48f, 0.42f, -0.48f, 0.06f, -0.42f, 0.42f, 0.90f);
        AddUnitBox(pos, norm, uv, col, idx, -0.36f, 0.50f, -0.04f, 0.48f, -0.32f, 0.36f, 0.96f);
        return CommitProceduralArrayMesh(pos, norm, uv, col, idx);
    }

    private static void AddUnitBox(
        List<GdVector3> pos, List<GdVector3> norm, List<Godot.Vector2> uv, List<GdColor> col, List<int> idx,
        float x0, float x1, float y0, float y1, float z0, float z1, float vertAo)
    {
        var p000 = new GdVector3(x0, y0, z0);
        var p100 = new GdVector3(x1, y0, z0);
        var p110 = new GdVector3(x1, y1, z0);
        var p010 = new GdVector3(x0, y1, z0);
        var p001 = new GdVector3(x0, y0, z1);
        var p101 = new GdVector3(x1, y0, z1);
        var p111 = new GdVector3(x1, y1, z1);
        var p011 = new GdVector3(x0, y1, z1);

        EmitMeshQuad(p001, p101, p111, p011, GdVector3.Back, vertAo, pos, norm, uv, col, idx);
        EmitMeshQuad(p100, p000, p010, p110, GdVector3.Forward, vertAo * 0.94f, pos, norm, uv, col, idx);
        EmitMeshQuad(p000, p001, p011, p010, GdVector3.Left, vertAo * 0.90f, pos, norm, uv, col, idx);
        EmitMeshQuad(p101, p100, p110, p111, GdVector3.Right, vertAo * 0.90f, pos, norm, uv, col, idx);
        EmitMeshQuad(p000, p100, p101, p001, GdVector3.Down, vertAo * 0.85f, pos, norm, uv, col, idx);
        EmitMeshQuad(p011, p111, p110, p010, GdVector3.Up, vertAo, pos, norm, uv, col, idx);
    }

    private static void EmitMeshQuad(
        GdVector3 a, GdVector3 b, GdVector3 c, GdVector3 d, GdVector3 n, float vertAo,
        List<GdVector3> pos, List<GdVector3> norm, List<Godot.Vector2> uv, List<GdColor> col, List<int> idx)
    {
        int baseV = pos.Count;
        var aoCol = new GdColor(vertAo, vertAo, vertAo, 1f);
        pos.Add(a); pos.Add(b); pos.Add(c); pos.Add(d);
        norm.Add(n); norm.Add(n); norm.Add(n); norm.Add(n);
        uv.Add(new Godot.Vector2(0f, 0f));
        uv.Add(new Godot.Vector2(1f, 0f));
        uv.Add(new Godot.Vector2(1f, 1f));
        uv.Add(new Godot.Vector2(0f, 1f));
        col.Add(aoCol); col.Add(aoCol); col.Add(aoCol); col.Add(aoCol);
        idx.Add(baseV + 0); idx.Add(baseV + 2); idx.Add(baseV + 1);
        idx.Add(baseV + 0); idx.Add(baseV + 3); idx.Add(baseV + 2);
    }

    private static ArrayMesh CommitProceduralArrayMesh(
        List<GdVector3> pos, List<GdVector3> norm, List<Godot.Vector2> uv, List<GdColor> col, List<int> idx)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = pos.ToArray();
        arrays[(int)Mesh.ArrayType.Normal] = norm.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = uv.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = col.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static float NextDetFloat(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (state & 0x00FFFFFFu) / 16777216f;
    }
}
