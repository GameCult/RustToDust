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
        public int DynamicOffset;
        public int ActiveCount;
    }

    private const float Gravity = -20f;
    private const int MaxTransientStones = 320;
    private const int BucketLintelStone = WallAssemblyRecipe.AtomicMeshBucketCount + 0;     // 12
    private const int BucketQuoinBlock = WallAssemblyRecipe.AtomicMeshBucketCount + 1;      // 13
    private const int BucketConcreteSlabChunk = WallAssemblyRecipe.AtomicMeshBucketCount + 2; // 14
    private const int BucketTimberShutter = WallAssemblyRecipe.AtomicMeshBucketCount + 3;   // 15
    private const int BucketBrokenWindowGlass = WallAssemblyRecipe.AtomicMeshBucketCount + 4; // 16
    private const int TotalBucketCount = WallAssemblyRecipe.AtomicMeshBucketCount + 5;      // 17

    private WallAssemblyAssets? _assets;
    private ShaderMaterial? _stoneMaterial;
    private StandardMaterial3D? _mortarMaterial;
    private BucketSlot[]? _buckets;
    private MeshInstance3D? _mortarInstance;
    private ArrayMesh? _mortarMesh;
    private readonly List<TransientFallingStone> _transientStones = new(64);
    private readonly List<EmittedMortarRecord> _emittedMortarRecords = new(256);
    private readonly Dictionary<uint, int> _zoneWallPaletteCache = new();

    private SionCityDestructionState? _boundCity;
    private int _syncedRenderVersion = -1;
    private long _syncedTerrainVersion = -1;
    private bool _transientDirty;
    private uint _rngState = 0x51A9F321u;

    public int StaticStoneCount { get; private set; }
    public int TalusHeroStoneCount { get; private set; }
    public int TransientStoneCount => _transientStones.Count;
    public int TrimmedMortarFaceCount { get; private set; }
    public IReadOnlyList<EmittedMortarRecord> EmittedMortarRecords => _emittedMortarRecords;

    public int TotalVisibleMultiMeshInstances
    {
        get
        {
            if (_buckets is null) return 0;
            int sum = 0;
            for (int i = 0; i < _buckets.Length; i++)
            {
                sum += _buckets[i].MultiMesh.VisibleInstanceCount;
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
        Shader shader = GD.Load<Shader>("res://fortress_breach_stone.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://fortress_breach_stone.gdshader");
        _stoneMaterial = new ShaderMaterial { Shader = shader };
        _stoneMaterial.SetShaderParameter("valere_albedo_tex", _assets.AlbedoTex);
        _stoneMaterial.SetShaderParameter("valere_normal_tex", _assets.NormalTex);
        _stoneMaterial.SetShaderParameter("valere_orm_tex", _assets.OrmTex);
        _stoneMaterial.SetShaderParameter("blocage_albedo_tex", _assets.BlocageAlbedoTex);
        _stoneMaterial.SetShaderParameter("blocage_normal_tex", _assets.BlocageNormalTex);
        _stoneMaterial.SetShaderParameter("blocage_orm_tex", _assets.BlocageOrmTex);

        _mortarMaterial = new StandardMaterial3D
        {
            // Bramois air-lime mortar: linear ~(0.225, 0.206, 0.175) -> sRGB ~(0.51, 0.49, 0.45)
            AlbedoColor = new GdColor(0.51f, 0.49f, 0.45f, 1.0f),
            Roughness = 0.96f,
            Metallic = 0.00f,
            CullMode = BaseMaterial3D.CullModeEnum.Back,
        };

        _mortarMesh = new ArrayMesh();
        _mortarInstance = new MeshInstance3D
        {
            Name = "ChauxMortarMesh",
            Mesh = _mortarMesh,
            MaterialOverride = _mortarMaterial,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
            Visible = false,
        };
        AddChild(_mortarInstance);

        var aabb = new Aabb(new GdVector3(-1600f, -60f, -1600f), new GdVector3(3200f, 450f, 3200f));
        _buckets = new BucketSlot[TotalBucketCount];
        var unitBoxMesh = new BoxMesh { Size = new GdVector3(1f, 1f, 1f) };
        for (int i = 0; i < _buckets.Length; i++)
        {
            Mesh bucketMesh = i < WallAssemblyRecipe.AtomicMeshBucketCount
                ? _assets.ChunkMeshes[i]
                : unitBoxMesh;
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
        }

        Visible = false;
    }

    public void ConsumeEvents(MatchState state, IReadOnlyList<ISimEvent> events, ParticlePool? particles, GdVector3 camPos, bool hasCam)
    {
        if (state.SionCity is not { } city || events.Count == 0)
        {
            return;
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
            float wallTint = ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, ConstructivePrimRole.WallStone);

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
                    BucketIndex = prim.MeshVariantIndex,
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
            _boundCity = city;
            _syncedRenderVersion = -1;
            _syncedTerrainVersion = -1;
            _transientStones.Clear();
            _transientDirty = false;
        }

        bool hasCells = city.ActiveDecomposedCellCount > 0;
        if (!hasCells && _syncedRenderVersion >= 0 && _syncedRenderVersion != city.RenderVersion)
        {
            ClearVisuals();
            return;
        }
        bool hasTransient = _transientStones.Count > 0;
        if (!hasCells && !hasTransient)
        {
            if (Visible)
            {
                ClearVisuals();
            }
            return;
        }

        EnsureInitialized();
        Visible = true;

        bool stepTransient = hasTransient && dt > 0f && float.IsFinite(dt);
        if (stepTransient)
        {
            StepTransientStones(Math.Clamp(dt, 0f, 0.05f), state.Terrain);
        }

        long curTerrainVer = hasCells ? ComputeTerrainStructuralChecksum(state.Terrain) : -1;
        bool needStaticRebuild = _syncedRenderVersion != city.RenderVersion ||
            (hasCells && _syncedTerrainVersion != curTerrainVer);
        if (needStaticRebuild)
        {
            RebuildStaticFromMissingMasks(city, state.Terrain);
            _syncedRenderVersion = city.RenderVersion;
            _syncedTerrainVersion = curTerrainVer;
        }

        if (needStaticRebuild || stepTransient || _transientDirty)
        {
            CommitMultiMeshBuckets();
            _transientDirty = false;
        }
    }

    public void ClearVisuals()
    {
        Visible = false;
        StaticStoneCount = 0;
        TalusHeroStoneCount = 0;
        TrimmedMortarFaceCount = 0;
        _emittedMortarRecords.Clear();
        _transientStones.Clear();
        _transientDirty = false;
        _syncedRenderVersion = -1;
        _syncedTerrainVersion = -1;
        if (_mortarInstance is not null)
        {
            _mortarInstance.Visible = false;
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

    private void RebuildStaticFromMissingMasks(SionCityDestructionState city, TerrainField terrain)
    {
        var buckets = _buckets!;
        for (int i = 0; i < buckets.Length; i++)
        {
            buckets[i].StaticInstances.Clear();
        }
        _emittedMortarRecords.Clear();

        var recipe = _assets!.Recipe;
        var mortarPos = new List<GdVector3>(1024);
        var mortarNorm = new List<GdVector3>(1024);
        var mortarIdx = new List<int>(1536);

        int staticCount = 0;
        int talusCount = 0;
        Span<float> sootByPrim = stackalloc float[WallAssemblyRecipe.ExpectedPrimitiveCount];

        foreach (var kv in city.DecomposedWallCells)
        {
            var key = kv.Key;
            var cell = kv.Value;
            if (city.IsZoneCollapsed(key.BuildingId, key.ZoneIndex))
            {
                continue;
            }

            var bZones = city.Catalog.GetZonesForBuilding(key.BuildingId);
            CgaMaterialClass zoneMat = key.ZoneIndex < bZones.Length ? bZones[key.ZoneIndex].MaterialClass : CgaMaterialClass.FortressStone;
            int wallPal = ResolveZoneWallPaletteId(city, key.BuildingId, key.ZoneIndex);
            if (key.Kind != ConstructiveMemberKind.WallCell)
            {
                staticCount += EmitConstructiveMemberStatic(city, buckets, in key, cell, zoneMat, wallPal, bZones);
                continue;
            }

            if (!city.Catalog.TryGetConstructiveZoneData(key.BuildingId, key.ZoneIndex, out var zoneData) ||
                key.SegIndex >= zoneData.Segments.Length)
            {
                continue;
            }
            ref readonly var seg = ref zoneData.Segments[key.SegIndex];
            float cellY0 = MathF.Max(key.CellV * recipe.CellHeightM, seg.YBot);
            float cellY1 = MathF.Min((key.CellV + 1) * recipe.CellHeightM, seg.YTop);
            bool quoinMinActive = zoneData.HasAnyActiveQuoinMin(key.SegIndex, city, key.BuildingId, cellY0, cellY1);
            bool quoinMaxActive = zoneData.HasAnyActiveQuoinMax(key.SegIndex, city, key.BuildingId, cellY0, cellY1);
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

            // 1. Emit surviving static stones (!IsMissing(i))
            for (int pid = 0; pid < primCount; pid++)
            {
                if (cell.IsMissing(pid))
                {
                    continue;
                }
                if (!seg.TryClipPrimitive(recipe, pid, key.CellU, key.CellV, out float u0, out float u1, out float y0, out float y1, out float d0, out float d1) ||
                    !ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref u0, ref u1))
                {
                    continue;
                }
                ref readonly var prim = ref recipe.Primitives[pid];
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

                AddStaticStone(buckets, prim.MeshVariantIndex, in seg, u0, u1, y0, y1, d0, d1,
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
                !city.TryGetWallCellState(new WallCellKey(key.BuildingId, key.ZoneIndex, key.SegIndex, rightCu, key.CellV), out _) &&
                !city.TryGetWallCellState(new WallCellKey(key.BuildingId, key.ZoneIndex, key.SegIndex, rightCu, key.CellV, (byte)ConstructiveMemberKind.FramedWindowUnit), out _))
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
                    AddStaticStone(buckets, prim.MeshVariantIndex, in seg, u0, clippedU1, y0, y1, d0, d1,
                        prim.Role == WallPrimitiveRole.InnerMoellon,
                        prim.Role == WallPrimitiveRole.Blocage,
                        0.12f,
                        prim.BlockSeed,
                        wallTint);
                    staticCount++;
                }
            }

            // 3. Emit trimmed ChauxMortarMesh strictly where BOTH bonded neighbors survive (!IsMissing(a) && !IsMissing(b))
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
                    ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref mu0, ref mu1))
                {
                    // Inset mortar face slightly (-0.014 m) behind stone face so mortar sits authentically recessed
                    if (mcd1 > -0.014f)
                    {
                        mcd1 = -0.014f;
                    }
                    if (mcd1 - mcd0 >= 0.004f)
                    {
                        EmitMortarBox(in seg, mu0, mu1, my0, my1, mcd0, mcd1, mortarPos, mortarNorm, mortarIdx);
                        _emittedMortarRecords.Add(new EmittedMortarRecord(key, bi, bond.NodeA, bond.NodeB));
                    }
                }
            }

            // 4. Deterministic settled static talus hero stones (0 physics replay!)
            int missingHere = cell.MissingCount;
            if (missingHere >= 3)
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
                    float groundY = terrain.SampleHeight(toeW.X, toeW.Z);
                    float hL = terrain.SampleHeight(toeW.X - slopeStep, toeW.Z);
                    float hR = terrain.SampleHeight(toeW.X + slopeStep, toeW.Z);
                    float hD = terrain.SampleHeight(toeW.X, toeW.Z - slopeStep);
                    float hU = terrain.SampleHeight(toeW.X, toeW.Z + slopeStep);
                    var slopeN = new GdVector3(hL - hR, 2f * slopeStep, hD - hU).Normalized();

                    bool isBlocage = r2 > 0.38f;
                    int bucketIdx = isBlocage ? (8 + (hi % 4)) : (hi % 6);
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
                    buckets[bucketIdx].StaticInstances.Add(new StaticStoneEntry
                    {
                        BucketIndex = bucketIdx,
                        Xform = xf,
                        Custom = new GdColor(soot, isBlocage ? 1.0f : 0.0f, r2, wallTint),
                    });
                    talusCount++;
                }
            }
        }

        StaticStoneCount = staticCount;
        TalusHeroStoneCount = talusCount;
        TrimmedMortarFaceCount = mortarIdx.Count / 3;

        _mortarMesh!.ClearSurfaces();
        if (mortarPos.Count > 0 && mortarIdx.Count > 0)
        {
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = mortarPos.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = mortarNorm.ToArray();
            arrays[(int)Mesh.ArrayType.Index] = mortarIdx.ToArray();
            _mortarMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            _mortarMesh.SurfaceSetMaterial(0, _mortarMaterial);
            _mortarInstance!.Visible = true;
        }
        else
        {
            _mortarInstance!.Visible = false;
        }
    }

    private void CommitMultiMeshBuckets()
    {
        var buckets = _buckets!;
        for (int bi = 0; bi < buckets.Length; bi++)
        {
            buckets[bi].DynamicOffset = buckets[bi].StaticInstances.Count;
            buckets[bi].ActiveCount = buckets[bi].StaticInstances.Count;
        }

        for (int ti = 0; ti < _transientStones.Count; ti++)
        {
            int bi = _transientStones[ti].BucketIndex;
            if ((uint)bi < (uint)buckets.Length)
            {
                buckets[bi].ActiveCount++;
            }
        }

        for (int bi = 0; bi < buckets.Length; bi++)
        {
            var b = buckets[bi];
            int total = b.ActiveCount;
            if (total == 0)
            {
                b.MultiMesh.VisibleInstanceCount = 0;
                b.Node.Visible = false;
                continue;
            }
            if (b.MultiMesh.InstanceCount < total)
            {
                b.MultiMesh.InstanceCount = Math.Max(32, total * 2);
            }
            for (int i = 0; i < b.StaticInstances.Count; i++)
            {
                var st = b.StaticInstances[i];
                b.MultiMesh.SetInstanceTransform(i, st.Xform);
                b.MultiMesh.SetInstanceCustomData(i, st.Custom);
            }
        }

        Span<int> dynCursors = stackalloc int[TotalBucketCount];
        for (int bi = 0; bi < buckets.Length; bi++)
        {
            dynCursors[bi] = buckets[bi].DynamicOffset;
        }
        for (int ti = 0; ti < _transientStones.Count; ti++)
        {
            var ts = _transientStones[ti];
            int bi = ts.BucketIndex;
            if ((uint)bi >= (uint)buckets.Length) continue;
            int idx = dynCursors[bi]++;
            var xf = new GdTransform3D(ScaleLocal(ts.Rotation, ts.Scale), ts.Position);
            buckets[bi].MultiMesh.SetInstanceTransform(idx, xf);
            buckets[bi].MultiMesh.SetInstanceCustomData(idx, ts.Custom);
        }

        for (int bi = 0; bi < buckets.Length; bi++)
        {
            var b = buckets[bi];
            if (b.ActiveCount > 0)
            {
                b.MultiMesh.VisibleInstanceCount = b.ActiveCount;
                b.Node.Visible = true;
            }
        }
    }

    private static int PickBucketForConstructiveRole(ConstructivePrimRole role, int pid) => role switch
    {
        ConstructivePrimRole.CornerQuoinWingA or ConstructivePrimRole.CornerQuoinWingB => BucketQuoinBlock,
        ConstructivePrimRole.WindowLintel or ConstructivePrimRole.WindowSill => BucketLintelStone,
        ConstructivePrimRole.WindowShutter => BucketTimberShutter,
        ConstructivePrimRole.WindowGlass => BucketBrokenWindowGlass,
        ConstructivePrimRole.SlabPlateUpper or ConstructivePrimRole.SlabPlateLower or ConstructivePrimRole.SlabJoistRib => BucketConcreteSlabChunk,
        _ => pid % 6,
    };

    private int ResolveZoneWallPaletteId(SionCityDestructionState city, ushort buildingId, byte zoneIndex)
    {
        uint cacheKey = ((uint)buildingId << 8) | zoneIndex;
        if (_zoneWallPaletteCache.TryGetValue(cacheKey, out int cached))
        {
            return cached;
        }
        int resolved = -1;
        if (buildingId < city.Catalog.Buildings.Count)
        {
            var b = city.Catalog.Buildings[buildingId];
            if (city.Catalog.TryGetTileGeometry(b.Tx, b.Tz, out var tile) && tile is not null && b.LocalSlot < tile.Buildings.Length)
            {
                ref readonly var bh = ref tile.Buildings[b.LocalSlot];
                if (zoneIndex < bh.ZoneCount)
                {
                    ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zoneIndex];
                    for (int vi = 0; vi < sl.RenderVertCount; vi++)
                    {
                        int pal = tile.Vertices[sl.RenderVertOffset + vi].MaterialPaletteId & 31;
                        if (pal == 1 || (pal >= 2 && pal <= 10) || pal == 25 || pal == 26)
                        {
                            resolved = pal;
                            break;
                        }
                    }
                }
            }
        }
        _zoneWallPaletteCache[cacheKey] = resolved;
        return resolved;
    }

    private static int EmitConstructiveMemberStatic(
        SionCityDestructionState city,
        BucketSlot[] buckets,
        in WallCellKey key,
        WallCellState cell,
        CgaMaterialClass zoneMat,
        int wallPal,
        ReadOnlySpan<CgaZoneMeta> bZones)
    {
        int emitted = 0;
        var topo = city.Catalog.GetConstructiveTopology(key.BuildingId);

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
                AddStaticObb(buckets, BucketQuoinBlock, in qBoxes[pid], 0.14f, (pid * 0.17f) % 1f,
                    ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, qBoxes[pid].Role, wallPal));
                emitted++;
            }
            return emitted;
        }

        if (key.Kind == ConstructiveMemberKind.FloorSlabQuadrant)
        {
            if (key.ZoneIndex >= bZones.Length) return 0;
            Span<ConstructiveObb> sBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount];
            int cnt = ConstructiveGeometryKernel.BuildFloorSlabQuadWorldBoxes(in bZones[key.ZoneIndex], key.SegIndex, sBoxes);
            for (int pid = 0; pid < cnt; pid++)
            {
                if (cell.IsMissing(pid) || !sBoxes[pid].IsValid) continue;
                AddStaticObb(buckets, BucketConcreteSlabChunk, in sBoxes[pid], 0.18f, (pid * 0.23f) % 1f,
                    ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.Concrete, sBoxes[pid].Role));
                emitted++;
            }
            return emitted;
        }

        if (key.Kind == ConstructiveMemberKind.FramedWindowUnit)
        {
            if (!city.Catalog.TryGetConstructiveZoneData(key.BuildingId, key.ZoneIndex, out var zData) ||
                key.SegIndex >= zData.Segments.Length)
            {
                return 0;
            }
            ref readonly var seg = ref zData.Segments[key.SegIndex];
            var prof = city.Catalog.ConstructiveProfiles[zData.ProfileIndices[key.SegIndex]];
            bool hasWinOvr = topo.TryGetWinOverride(key.ZoneIndex, key.SegIndex, out var winOvr);
            var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr);
            float bldgTerrainY = city.Catalog.Buildings[key.BuildingId].GroundY + 4.0f;
            if (!ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                in seg, in prof, hasWinOvr, in winOvr, in grid, key.CellU, key.CellV, out var winSpec, bldgTerrainY))
            {
                return 0;
            }
            grid.GetCellBoundsY(in seg, key.CellV, out float cellY0, out float cellY1);
            bool quoinMinActive = zData.HasAnyActiveQuoinMin(key.SegIndex, city, key.BuildingId, cellY0, cellY1);
            bool quoinMaxActive = zData.HasAnyActiveQuoinMax(key.SegIndex, city, key.BuildingId, cellY0, cellY1);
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
                int bucket = PickBucketForConstructiveRole(wb.Role, pid);
                float matTint = ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, wb.Role, wallPal);
                AddStaticStone(buckets, bucket, in seg, wu0, wu1, wb.Y0, wb.Y1, wb.D0, wb.D1,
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
                    SpawnTransientFromObb(in qBoxes[pid], BucketQuoinBlock,
                        ConstructiveKitCatalog.GetShaderMaterialTintClass(zoneMat, qBoxes[pid].Role, wallPal), wbe.Impulse, dropDownward: false);
                    spawned++;
                }
            }
        }
        else if (kind == ConstructiveMemberKind.FloorSlabQuadrant)
        {
            var bZones = city.Catalog.GetZonesForBuilding(wbe.BuildingId);
            if (wbe.ZoneIndex >= bZones.Length) return;
            Span<ConstructiveObb> sBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount];
            int cnt = ConstructiveGeometryKernel.BuildFloorSlabQuadWorldBoxes(in bZones[wbe.ZoneIndex], wbe.SegIndex, sBoxes);
            for (int pid = 0; pid < cnt && spawned < maxBurst; pid++)
            {
                if (((newLo >> pid) & 1UL) == 0UL || !sBoxes[pid].IsValid) continue;
                SpawnTransientFromObb(in sBoxes[pid], BucketConcreteSlabChunk, 0.50f, wbe.Impulse, dropDownward: true);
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
            var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr);
            float bldgTerrainY = city.Catalog.Buildings[wbe.BuildingId].GroundY + 4.0f;
            if (!ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                in seg, in prof, hasWinOvr, in winOvr, in grid, wbe.CellU, wbe.CellV, out var winSpec, bldgTerrainY))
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
                SpawnTransientFromObb(in obb, PickBucketForConstructiveRole(wb.Role, pid),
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
        BucketSlot[] buckets,
        int bucketIdx,
        in ConstructiveObb obb,
        float soot,
        float blockSeed,
        float matTintClass)
    {
        var c = obb.Center;
        var basis = new GdBasis(
            new GdVector3(obb.AxisU.X * obb.SizeU, obb.AxisU.Y * obb.SizeU, obb.AxisU.Z * obb.SizeU),
            new GdVector3(obb.AxisV.X * obb.SizeV, obb.AxisV.Y * obb.SizeV, obb.AxisV.Z * obb.SizeV),
            new GdVector3(obb.AxisW.X * obb.SizeW, obb.AxisW.Y * obb.SizeW, obb.AxisW.Z * obb.SizeW));
        if (basis.Determinant() < 0f)
        {
            basis.X = -basis.X;
        }
        buckets[bucketIdx].StaticInstances.Add(new StaticStoneEntry
        {
            BucketIndex = bucketIdx,
            Xform = new GdTransform3D(basis, new GdVector3(c.X, c.Y, c.Z)),
            Custom = new GdColor(soot, 0.0f, blockSeed, matTintClass),
        });
    }

    private static void AddStaticStone(
        BucketSlot[] buckets,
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
        buckets[bucketIdx].StaticInstances.Add(new StaticStoneEntry
        {
            BucketIndex = bucketIdx,
            Xform = xf,
            Custom = new GdColor(soot, isBlocage ? 1.0f : 0.0f, blockSeed, matTintClass),
        });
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

    private static long ComputeTerrainStructuralChecksum(TerrainField terrain)
    {
        var versions = terrain.StructuralTileVersions;
        int w = versions.GetLength(0);
        int h = versions.GetLength(1);
        ulong hash = 14695981039346656037UL;
        for (int tx = 0; tx < w; tx++)
        {
            for (int tz = 0; tz < h; tz++)
            {
                hash ^= (uint)versions[tx, tz];
                hash *= 1099511628211UL;
            }
        }
        return (long)(hash & 0x7FFFFFFFFFFFFFFFUL);
    }

    private static float NextDetFloat(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (state & 0x00FFFFFFu) / 16777216f;
    }
}
