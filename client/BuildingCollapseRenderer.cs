using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

public readonly record struct AssemblySlamInfo(
    ushort BuildingId,
    ulong ZoneMask,
    CgaMaterialClass MaterialClass,
    Vector3 SlamPosition,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    float ImpactSpeed,
    uint CollapseSeed,
    float EstimatedMassKg = 45000f,
    Vector3 ImpactVelocity = default,
    int DominantPaletteId = 7);

public readonly record struct AssemblyDetachedInfo(
    ushort BuildingId,
    ulong ZoneMask,
    CgaMaterialClass MaterialClass,
    Vector3 SeamPosition,
    float RadiusM,
    float CollapseStrength);

/// <summary>
/// Pooled 16-slot hybrid RCGA + Brokkr-kit collapsing structural assembly renderer (Cut 68b).
/// Replaces winking out collapsing Sion buildings into tiny brown boxes with connected,
/// multi-part tilting/shearing facade + roof assemblies using pure C# analytic kinematics
/// (zero Box3D bodies, zero Godot RigidBody3D, zero synchronous tile rebuilds).
/// </summary>
public partial class BuildingCollapseRenderer : Node3D
{
    public const int MaxActiveAssemblies = 16;
    public const int MaxKitMeshesPerAssembly = 12;
    public const float HandoffFallbackSec = 0.25f;
    public const float HingeDetachAngleRad = 0.42f;
    public const float SlamMinDownwardSpeedMps = 2.2f;
    public const float MaxFallLifetimeSec = 4.5f;

    private struct KitMeshBatch
    {
        public ArrayMesh Mesh;
        public List<StagedKitInstance> Instances;
    }

    private sealed class AssemblySlot
    {
        public int Index;
        public bool Active;
        public bool AwaitingHide;
        public float AwaitElapsedSec;
        public ulong SpawnSeq;
        public int TileIdx;
        public ushort BuildingId;
        public ulong ZoneMask;
        public CgaMaterialClass MaterialClass;
        public uint CollapseSeed;
        public float EstimatedMassKg;
        public int DominantPaletteId;
        public float BuildingGroundY;
        public float Age;

        public Vector3 RestPivot;
        public Vector3 ComOffset;
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public float HeightM;
        public readonly Vector3[] SlamCheckCornersLocal = new Vector3[8];
        public int SlamCheckCornerCount;

        public bool IsHinged;
        public Vector3 HingeAxis;
        public float HingeTheta;
        public float HingeOmega;
        public float HingeRCm;
        public float HingeInertia;

        public Vector3 ComWorld;
        public Vector3 ComVel;
        public Vector3 AngularVel;
        public Vector3 LiveRootPos;
        public Basis LiveRot;

        public int SyncedMaterialVersion = -1;
        public Node3D Root = null!;
        public MeshInstance3D RcgaMeshInstance = null!;
        public ArrayMesh RcgaMesh = null!;
        public ShaderMaterial RcgaMaterial = null!;
        public MultiMeshInstance3D[] KitMultiMeshes = null!;
        public ShaderMaterial KitMaterial = null!;
    }

    private readonly AssemblySlot[] _slots = new AssemblySlot[MaxActiveAssemblies];
    private readonly List<Vector3> _scratchPos = new(1024);
    private readonly List<Vector3> _scratchNorm = new(1024);
    private readonly List<Vector2> _scratchUv = new(1024);
    private readonly List<Vector2> _scratchUv2 = new(1024);
    private readonly List<Color> _scratchCol = new(1024);
    private readonly List<int> _scratchIdx = new(2048);
    private readonly Dictionary<int, int> _scratchVertMap = new(1024);
    private readonly Dictionary<int, List<StagedKitInstance>> _scratchKitBySlot = new(12);
    private readonly Dictionary<string, List<StagedKitInstance>> _scratchKitByOptional = new(8, StringComparer.Ordinal);
    private readonly List<KitMeshBatch> _scratchKitBatches = new(12);
    private readonly Godot.Collections.Array _reusableSurfaceArrays = CreateSurfaceArrayTemplate();

    private Shader? _fallingRcgaShader;
    private Shader? _fallingKitShader;
    private WorldCityRenderer? _worldCity;
    private VolumetricEmitterPool? _volumetrics;
    private GpuSparksSystem? _gpuSparks;
    private bool _poolInitialized;
    private ulong _nextSpawnSeq = 1;

    public event Action<AssemblySlamInfo>? OnAssemblySlam;
    public event Action<AssemblyDetachedInfo>? OnAssemblyDetached;

    public int ActiveCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i] is { Active: true }) count++;
            }
            return count;
        }
    }

    public int VisibleActiveCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i] is { Active: true, AwaitingHide: false }) count++;
            }
            return count;
        }
    }

    public int AwaitingHideCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i] is { Active: true, AwaitingHide: true }) count++;
            }
            return count;
        }
    }

    public int TotalSpawnedCount { get; private set; }
    public int TotalSlamCount { get; private set; }
    public int TotalEvictedCount { get; private set; }

    public void BindWorldCityRenderer(WorldCityRenderer worldCity) => _worldCity = worldCity;
    public void BindVolumetrics(VolumetricEmitterPool volumetrics) => _volumetrics = volumetrics;
    public void BindGpuSparks(GpuSparksSystem gpuSparks) => _gpuSparks = gpuSparks;

    public override void _Ready()
    {
        EnsurePoolInitialized();
    }

    public void ClearAll()
    {
        if (!_poolInitialized)
        {
            return;
        }
        for (int i = 0; i < _slots.Length; i++)
        {
            RetireSlot(_slots[i]);
        }
    }

    public void SpawnFromFractureEvent(MatchState state, BuildingFractureEvent ev)
    {
        if (ev.NewlyCollapsedMask == 0UL || state.SionCity is null)
        {
            return;
        }
        var catalog = state.SionCity.Catalog;
        if (ev.BuildingId >= catalog.Buildings.Count)
        {
            return;
        }

        EnsurePoolInitialized();
        if (_fallingRcgaShader is null || _fallingKitShader is null)
        {
            return;
        }

        var bm = catalog.Buildings[ev.BuildingId];
        if (!catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null)
        {
            return;
        }
        int tileIdx = bm.Tz * SionCityCatalog.TileGrid + bm.Tx;

        var leanDir = new System.Numerics.Vector3(ev.LeanDirX, 0f, ev.LeanDirZ);
        float leanLenSq = leanDir.LengthSquared();
        if (leanLenSq > 1e-6f)
        {
            leanDir /= MathF.Sqrt(leanLenSq);
        }
        else
        {
            uint h = HashU32(ev.CollapseSeed ^ ((uint)ev.BuildingId * 0x9E3779B9u));
            float ang = (h % 360u) * (MathF.PI / 180f);
            leanDir = new System.Numerics.Vector3(MathF.Sin(ang), 0f, MathF.Cos(ang));
        }

        Span<CollapsedZoneCluster> clusters = stackalloc CollapsedZoneCluster[4];
        int clusterCount = SionTileMeshStaging.ClusterCollapsedZones(
            catalog,
            ev.BuildingId,
            ev.NewlyCollapsedMask,
            leanDir,
            ev.CollapseSeed,
            clusters);
        if (clusterCount <= 0)
        {
            return;
        }

        ulong prevCollapsedMask = ev.CollapsedMask & ~ev.NewlyCollapsedMask;
        float collapseStrength = Math.Clamp(ev.CollapseStrength > 0.01f ? ev.CollapseStrength : 0.45f, 0.05f, 1.0f);
        bool eventHasBaseTopple = (ev.CollapseFlags & (byte)BuildingCollapseFlags.BaseFailureTopple) != 0;

        for (int ci = 0; ci < clusterCount; ci++)
        {
            ref readonly var cluster = ref clusters[ci];
            uint clusterSeed = HashU32(ev.CollapseSeed ^ ((uint)ci * 0x85EBCA6Bu) ^ ((uint)ev.BuildingId * 2654435761u));
            SpawnClusterSlot(
                state,
                catalog,
                tile,
                tileIdx,
                in bm,
                in cluster,
                prevCollapsedMask,
                ev.NewlyCollapsedMask,
                (CgaMaterialClass)ev.MaterialClass,
                new Vector3(leanDir.X, 0f, leanDir.Z),
                collapseStrength,
                eventHasBaseTopple && cluster.IsBaseCluster,
                clusterSeed);
        }
    }

    public void Step(float dt, TerrainField? terrain)
    {
        if (!_poolInitialized)
        {
            return;
        }
        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;

        for (int i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (!slot.Active)
            {
                continue;
            }

            if (slot.AwaitingHide)
            {
                slot.AwaitElapsedSec += stepDt;
                bool hidden = _worldCity is null ||
                    _worldCity.IsBuildingCollapsedMaskHidden(slot.TileIdx, slot.BuildingId, slot.ZoneMask) ||
                    slot.AwaitElapsedSec >= HandoffFallbackSec;
                if (!hidden)
                {
                    if (slot.Root.Visible)
                    {
                        slot.Root.Visible = false;
                    }
                    continue;
                }

                slot.AwaitingHide = false;
                slot.Root.Visible = true;
            }

            if (stepDt <= 0f)
            {
                continue;
            }

            slot.Age += stepDt;

            if (slot.IsHinged)
            {
                float effSin = MathF.Sin(MathF.Max(slot.HingeTheta, 0.14f));
                float angAccel = (9.81f * slot.HingeRCm / MathF.Max(0.5f, slot.HingeInertia)) * effSin;
                slot.HingeOmega += angAccel * stepDt;
                slot.HingeTheta += slot.HingeOmega * stepDt;

                Basis rot = new Basis(slot.HingeAxis, slot.HingeTheta).Orthonormalized();
                slot.LiveRot = rot;
                slot.LiveRootPos = slot.RestPivot;
                Vector3 rCom = rot * slot.ComOffset;
                slot.ComWorld = slot.RestPivot + rCom;
                slot.AngularVel = slot.HingeAxis * slot.HingeOmega;
                slot.ComVel = slot.AngularVel.Cross(rCom);

                if (slot.HingeTheta >= HingeDetachAngleRad)
                {
                    slot.IsHinged = false;
                    uint h = HashU32(slot.CollapseSeed ^ 0xA341316Cu);
                    float rollJitter = ((h & 255u) / 255f - 0.5f) * 0.25f;
                    slot.AngularVel += new Vector3(slot.HingeAxis.Z, 0.15f * rollJitter, -slot.HingeAxis.X) * rollJitter;
                }
            }
            else
            {
                slot.ComVel.Y -= 9.81f * stepDt;
                slot.ComWorld += slot.ComVel * stepDt;
                float angSpeed = slot.AngularVel.Length();
                if (angSpeed > 1e-4f)
                {
                    Basis dRot = new(slot.AngularVel / angSpeed, angSpeed * stepDt);
                    slot.LiveRot = (dRot * slot.LiveRot).Orthonormalized();
                }
                slot.LiveRootPos = slot.ComWorld - slot.LiveRot * slot.ComOffset;
            }

            ApplySlotTransformAndUniforms(slot);

            if (CheckAndHandleGroundSlam(slot, terrain))
            {
                continue;
            }

            if (slot.Age >= MaxFallLifetimeSec)
            {
                float groundY = terrain is not null
                    ? terrain.SampleHeight(slot.ComWorld.X, slot.ComWorld.Z)
                    : slot.BuildingGroundY;
                SlamAndRetireSlot(slot, new Vector3(slot.ComWorld.X, groundY, slot.ComWorld.Z), MathF.Max(SlamMinDownwardSpeedMps, MathF.Abs(slot.ComVel.Y)));
            }
        }
    }

    internal bool TryGetSlotDebugPose(int index, out Vector3 position, out Basis basis, out bool visible, out bool awaitingHide)
    {
        if (!_poolInitialized || (uint)index >= (uint)_slots.Length || !_slots[index].Active)
        {
            position = Vector3.Zero;
            basis = Basis.Identity;
            visible = false;
            awaitingHide = false;
            return false;
        }
        var s = _slots[index];
        position = s.LiveRootPos;
        basis = s.LiveRot;
        visible = s.Root.Visible;
        awaitingHide = s.AwaitingHide;
        return true;
    }

    private void EnsurePoolInitialized()
    {
        if (_poolInitialized)
        {
            return;
        }

        _fallingRcgaShader = GD.Load<Shader>("res://sion_building_falling.gdshader");
        _fallingKitShader = GD.Load<Shader>("res://sion_building_kit_falling.gdshader");
        if (_fallingRcgaShader is null || _fallingKitShader is null)
        {
            GD.PushWarning("BuildingCollapseRenderer: failed to load falling assembly shaders.");
            return;
        }

        for (int i = 0; i < MaxActiveAssemblies; i++)
        {
            var root = new Node3D
            {
                Name = $"CollapsingAssembly_{i}",
                Visible = false,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
            };
            AddChild(root);

            var rcgaMat = new ShaderMaterial { Shader = _fallingRcgaShader };
            rcgaMat.SetShaderParameter("use_local_space_coords", true);
            rcgaMat.SetShaderParameter("chunk_rest_offset", Vector3.Zero);
            rcgaMat.SetShaderParameter("assembly_inv_rot", Basis.Identity);

            var rcgaMesh = new ArrayMesh();
            var rcgaInst = new MeshInstance3D
            {
                Name = "RcgaSlice",
                Mesh = rcgaMesh,
                MaterialOverride = rcgaMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
                Visible = false,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
            };
            root.AddChild(rcgaInst);

            var kitMat = new ShaderMaterial { Shader = _fallingKitShader };
            kitMat.SetShaderParameter("use_local_space_coords", true);
            kitMat.SetShaderParameter("chunk_rest_offset", Vector3.Zero);
            kitMat.SetShaderParameter("assembly_live_pos", Vector3.Zero);
            kitMat.SetShaderParameter("assembly_inv_rot", Basis.Identity);

            var kitMmis = new MultiMeshInstance3D[MaxKitMeshesPerAssembly];
            for (int k = 0; k < MaxKitMeshesPerAssembly; k++)
            {
                var mm = new MultiMesh
                {
                    TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                    UseCustomData = true
                };
                var mmi = new MultiMeshInstance3D
                {
                    Name = $"KitBatch_{k}",
                    Multimesh = mm,
                    MaterialOverride = kitMat,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
                    Visible = false,
                    PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
                };
                root.AddChild(mmi);
                kitMmis[k] = mmi;
            }

            _slots[i] = new AssemblySlot
            {
                Index = i,
                Root = root,
                RcgaMeshInstance = rcgaInst,
                RcgaMesh = rcgaMesh,
                RcgaMaterial = rcgaMat,
                KitMultiMeshes = kitMmis,
                KitMaterial = kitMat,
                LiveRot = Basis.Identity
            };
        }

        _poolInitialized = true;
    }

    private AssemblySlot AcquireSlot(TerrainField? terrain)
    {
        AssemblySlot? oldest = null;
        for (int i = 0; i < _slots.Length; i++)
        {
            var s = _slots[i];
            if (!s.Active)
            {
                return s;
            }
            if (oldest is null || s.SpawnSeq < oldest.SpawnSeq)
            {
                oldest = s;
            }
        }

        TotalEvictedCount++;
        float groundY = terrain is not null
            ? terrain.SampleHeight(oldest!.ComWorld.X, oldest.ComWorld.Z)
            : oldest!.BuildingGroundY;
        SlamAndRetireSlot(oldest, new Vector3(oldest.ComWorld.X, groundY, oldest.ComWorld.Z), MathF.Max(SlamMinDownwardSpeedMps, MathF.Abs(oldest.ComVel.Y)));
        return oldest;
    }

    private void SpawnClusterSlot(
        MatchState state,
        SionCityCatalog catalog,
        RcgaTileGeometry tile,
        int tileIdx,
        in CgaBuildingMeta bm,
        in CollapsedZoneCluster cluster,
        ulong prevCollapsedMask,
        ulong newlyCollapsedTotalMask,
        CgaMaterialClass materialClass,
        Vector3 leanDir,
        float collapseStrength,
        bool isBaseTopple,
        uint clusterSeed)
    {
        // 1. Extract RCGA triangles for this cluster (respecting kit-covered segment masking)
        ExtractRcgaClusterGeometry(catalog, tile, in bm, cluster.ZoneMask);

        // 2. Extract Brokkr-kit instances via the single-authority SionTileMeshStaging helper
        ExtractKitClusterBatches(
            catalog,
            bm.BuildingId,
            cluster.ZoneMask,
            state.Terrain,
            state.SionCity,
            prevCollapsedMask,
            newlyCollapsedTotalMask);

        if (_scratchIdx.Count < 3 && _scratchKitBatches.Count == 0)
        {
            return;
        }

        // 3. Compute exact world bounds from extracted geometry (falling back to zone bounds if needed)
        Vector3 worldMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        Vector3 worldMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        for (int i = 0; i < _scratchPos.Count; i++)
        {
            Vector3 p = _scratchPos[i];
            worldMin = worldMin.Min(p);
            worldMax = worldMax.Max(p);
        }
        for (int b = 0; b < _scratchKitBatches.Count; b++)
        {
            var batch = _scratchKitBatches[b];
            Aabb meshAabb = batch.Mesh.GetAabb();
            Vector3 localCenter = meshAabb.Position + meshAabb.Size * 0.5f;
            Vector3 localHalf = meshAabb.Size * 0.5f;
            for (int k = 0; k < batch.Instances.Count; k++)
            {
                var inst = batch.Instances[k];
                float c = MathF.Cos(inst.YawRad);
                float s = MathF.Sin(inst.YawRad);
                var basis = new Basis(
                    new Vector3(c * inst.Scale.X, 0f, -s * inst.Scale.X),
                    new Vector3(0f, inst.Scale.Y, 0f),
                    new Vector3(s * inst.Scale.Z, 0f, c * inst.Scale.Z));
                var ip = new Vector3(inst.Position.X, inst.Position.Y, inst.Position.Z);
                Vector3 wc = ip + basis * localCenter;
                Vector3 wh = new(
                    MathF.Abs(basis.X.X) * localHalf.X + MathF.Abs(basis.Y.X) * localHalf.Y + MathF.Abs(basis.Z.X) * localHalf.Z,
                    MathF.Abs(basis.X.Y) * localHalf.X + MathF.Abs(basis.Y.Y) * localHalf.Y + MathF.Abs(basis.Z.Y) * localHalf.Z,
                    MathF.Abs(basis.X.Z) * localHalf.X + MathF.Abs(basis.Y.Z) * localHalf.Y + MathF.Abs(basis.Z.Z) * localHalf.Z);
                worldMin = worldMin.Min(wc - wh);
                worldMax = worldMax.Max(wc + wh);
            }
        }
        if (!float.IsFinite(worldMin.X))
        {
            worldMin = new Vector3(cluster.BoundsMin.X, cluster.BoundsMin.Y, cluster.BoundsMin.Z);
            worldMax = new Vector3(cluster.BoundsMax.X, cluster.BoundsMax.Y, cluster.BoundsMax.Z);
        }

        Vector3 center = 0.5f * (worldMin + worldMax);
        Vector3 halfExt = (worldMax - worldMin) * 0.5f;
        float heightM = MathF.Max(1.0f, worldMax.Y - worldMin.Y);
        float halfAlongLean = MathF.Abs(leanDir.X) * halfExt.X + MathF.Abs(leanDir.Z) * halfExt.Z;

        Vector3 restPivot = isBaseTopple
            ? new Vector3(
                center.X + leanDir.X * halfAlongLean * 0.92f,
                worldMin.Y,
                center.Z + leanDir.Z * halfAlongLean * 0.92f)
            : center;
        Vector3 comOffset = center - restPivot;

        // 4. Acquire pooled slot & sync shared material textures/DEM/quality
        var slot = AcquireSlot(state.Terrain);
        SyncSlotMaterialParams(slot);

        slot.Active = true;
        slot.AwaitingHide = true;
        slot.AwaitElapsedSec = 0f;
        slot.SpawnSeq = _nextSpawnSeq++;
        slot.TileIdx = tileIdx;
        slot.BuildingId = bm.BuildingId;
        slot.ZoneMask = cluster.ZoneMask;
        slot.MaterialClass = materialClass;
        slot.CollapseSeed = clusterSeed;
        slot.EstimatedMassKg = ComputeClusterMassKg(catalog, bm.BuildingId, cluster.ZoneMask, worldMin, worldMax);
        slot.DominantPaletteId = InferDominantPaletteId(materialClass);
        slot.BuildingGroundY = bm.GroundY;
        slot.Age = 0f;
        slot.RestPivot = restPivot;
        slot.ComOffset = comOffset;
        slot.BoundsMin = worldMin;
        slot.BoundsMax = worldMax;
        slot.HeightM = heightM;

        Vector3 minRel = worldMin - restPivot;
        Vector3 maxRel = worldMax - restPivot;
        Span<Vector3> botWorld = stackalloc Vector3[4]
        {
            new Vector3(worldMin.X, worldMin.Y, worldMin.Z),
            new Vector3(worldMax.X, worldMin.Y, worldMin.Z),
            new Vector3(worldMin.X, worldMin.Y, worldMax.Z),
            new Vector3(worldMax.X, worldMin.Y, worldMax.Z),
        };
        Span<Vector3> topWorld = stackalloc Vector3[4]
        {
            new Vector3(worldMin.X, worldMax.Y, worldMin.Z),
            new Vector3(worldMax.X, worldMax.Y, worldMin.Z),
            new Vector3(worldMin.X, worldMax.Y, worldMax.Z),
            new Vector3(worldMax.X, worldMax.Y, worldMax.Z),
        };
        int slamCornerCount = 0;
        for (int c = 0; c < 4; c++)
        {
            float gy = state.Terrain is not null ? state.Terrain.SampleHeight(botWorld[c].X, botWorld[c].Z) : bm.GroundY;
            if (botWorld[c].Y > gy + 0.8f)
            {
                slot.SlamCheckCornersLocal[slamCornerCount++] = botWorld[c] - restPivot;
            }
        }
        for (int c = 0; c < 4; c++)
        {
            float gy = state.Terrain is not null ? state.Terrain.SampleHeight(topWorld[c].X, topWorld[c].Z) : bm.GroundY;
            if (topWorld[c].Y > gy + 1.8f)
            {
                slot.SlamCheckCornersLocal[slamCornerCount++] = topWorld[c] - restPivot;
            }
        }
        if (slamCornerCount == 0)
        {
            for (int c = 0; c < 4; c++)
            {
                slot.SlamCheckCornersLocal[slamCornerCount++] = topWorld[c] - restPivot;
            }
        }
        slot.SlamCheckCornerCount = slamCornerCount;

        // 5. Populate RCGA MeshInstance3D re-centered around restPivot
        slot.RcgaMesh.ClearSurfaces();
        if (_scratchIdx.Count >= 3 && _scratchPos.Count >= 3)
        {
            var posArr = new Vector3[_scratchPos.Count];
            for (int i = 0; i < posArr.Length; i++)
            {
                posArr[i] = _scratchPos[i] - restPivot;
            }
            _reusableSurfaceArrays[(int)Mesh.ArrayType.Vertex] = posArr;
            _reusableSurfaceArrays[(int)Mesh.ArrayType.Normal] = _scratchNorm.ToArray();
            _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV] = _scratchUv.ToArray();
            _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV2] = _scratchUv2.ToArray();
            _reusableSurfaceArrays[(int)Mesh.ArrayType.Color] = _scratchCol.ToArray();
            _reusableSurfaceArrays[(int)Mesh.ArrayType.Index] = _scratchIdx.ToArray();
            slot.RcgaMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableSurfaceArrays);
            for (int s = 0; s < _reusableSurfaceArrays.Count; s++)
            {
                _reusableSurfaceArrays[s] = default;
            }
            slot.RcgaMeshInstance.CustomAabb = new Aabb(minRel - Vector3.One, (maxRel - minRel) + Vector3.One * 2f);
            slot.RcgaMeshInstance.Visible = true;
        }
        else
        {
            slot.RcgaMeshInstance.Visible = false;
        }

        // 6. Populate reusable Brokkr-kit MultiMeshInstance3D children re-centered around restPivot
        int batchCount = Math.Min(_scratchKitBatches.Count, MaxKitMeshesPerAssembly);
        for (int k = 0; k < MaxKitMeshesPerAssembly; k++)
        {
            var mmi = slot.KitMultiMeshes[k];
            var mm = mmi.Multimesh!;
            if (k >= batchCount)
            {
                mm.VisibleInstanceCount = 0;
                mmi.Visible = false;
                continue;
            }

            var batch = _scratchKitBatches[k];
            int count = batch.Instances.Count;
            if (!ReferenceEquals(mm.Mesh, batch.Mesh))
            {
                mm.Mesh = batch.Mesh;
            }
            if (mm.InstanceCount < count)
            {
                mm.InstanceCount = count;
            }
            mm.VisibleInstanceCount = count;

            for (int j = 0; j < count; j++)
            {
                var inst = batch.Instances[j];
                float c = MathF.Cos(inst.YawRad);
                float s = MathF.Sin(inst.YawRad);
                var basis = new Basis(
                    new Vector3(c * inst.Scale.X, 0f, -s * inst.Scale.X),
                    new Vector3(0f, inst.Scale.Y, 0f),
                    new Vector3(s * inst.Scale.Z, 0f, c * inst.Scale.Z));
                var relPos = new Vector3(inst.Position.X, inst.Position.Y, inst.Position.Z) - restPivot;
                mm.SetInstanceTransform(j, new Transform3D(basis, relPos));
                mm.SetInstanceCustomData(j, new Color(inst.CustomData.X, inst.CustomData.Y, inst.CustomData.Z, inst.CustomData.W));
            }

            var padAabb = new Aabb(minRel - Vector3.One, (maxRel - minRel) + Vector3.One * 2f);
            mm.CustomAabb = padAabb;
            mmi.CustomAabb = padAabb;
            mmi.Visible = true;
        }

        // 7. Seed initial kinematics
        Vector3 hingeAxis = Vector3.Up.Cross(leanDir);
        if (hingeAxis.LengthSquared() < 1e-6f)
        {
            hingeAxis = Vector3.Forward;
        }
        hingeAxis = hingeAxis.Normalized();

        if (isBaseTopple)
        {
            float rCm = MathF.Max(1.8f, comOffset.Length());
            float inertia = rCm * rCm + (1f / 12f) * heightM * heightM + (1f / 3f) * halfAlongLean * halfAlongLean;
            slot.IsHinged = true;
            slot.HingeAxis = hingeAxis;
            slot.HingeTheta = 0.035f;
            slot.HingeOmega = 0.18f + 0.26f * collapseStrength;
            slot.HingeRCm = rCm;
            slot.HingeInertia = MathF.Max(1.2f, inertia);

            Basis rot0 = new Basis(hingeAxis, slot.HingeTheta).Orthonormalized();
            slot.LiveRot = rot0;
            slot.LiveRootPos = restPivot;
            slot.ComWorld = restPivot + rot0 * comOffset;
            slot.AngularVel = hingeAxis * slot.HingeOmega;
            slot.ComVel = slot.AngularVel.Cross(rot0 * comOffset);
        }
        else
        {
            float hShear = (clusterSeed & 1023u) / 1023f;
            float hPerp = ((clusterSeed >> 10) & 1023u) / 1023f - 0.5f;
            float hOmega = ((clusterSeed >> 20) & 1023u) / 1023f;
            Vector3 perpDir = new(-leanDir.Z, 0f, leanDir.X);
            float shearSpeed = (1.5f + 2.8f * collapseStrength) * (0.85f + 0.30f * hShear);
            Vector3 tumbleAxis = (hingeAxis + perpDir * (hPerp * 0.45f) + Vector3.Up * (hPerp * 0.25f)).Normalized();
            float omega = 0.35f + 0.75f * hOmega;

            slot.IsHinged = false;
            slot.LiveRot = Basis.Identity;
            slot.LiveRootPos = restPivot;
            slot.ComWorld = center;
            slot.ComVel = leanDir * shearSpeed + perpDir * (hPerp * 2.2f) + new Vector3(0f, -0.45f, 0f);
            slot.AngularVel = tumbleAxis * omega;
        }

        slot.RcgaMaterial.SetShaderParameter("chunk_rest_offset", restPivot);
        slot.KitMaterial.SetShaderParameter("chunk_rest_offset", restPivot);
        ApplySlotTransformAndUniforms(slot);

        // Start invisible in AwaitingHide unless static city already hid these zones (e.g. synchronous flush)
        bool alreadyHidden = _worldCity is null ||
            _worldCity.IsBuildingCollapsedMaskHidden(slot.TileIdx, slot.BuildingId, slot.ZoneMask);
        slot.AwaitingHide = !alreadyHidden;
        slot.Root.Visible = alreadyHidden;
        TotalSpawnedCount++;

        float seamRadiusM = Math.Clamp(0.5f * MathF.Max(worldMax.X - worldMin.X, worldMax.Z - worldMin.Z), 3.0f, 12.0f);
        Vector3 seamPos = new(center.X, MathF.Max(bm.GroundY + 0.4f, worldMin.Y + 0.6f), center.Z);
        _volumetrics?.EmitBuildingCollapseDust(
            seamPos,
            seamRadiusM,
            materialClass,
            isFullCollapse: false,
            isDetachmentStage: true,
            impactMomentum: 0f,
            gpuSparks: _gpuSparks);
        OnAssemblyDetached?.Invoke(new AssemblyDetachedInfo(
            bm.BuildingId,
            cluster.ZoneMask,
            materialClass,
            seamPos,
            seamRadiusM,
            collapseStrength));
    }

    private static float ComputeClusterMassKg(SionCityCatalog catalog, ushort buildingId, ulong zoneMask, Vector3 min, Vector3 max)
    {
        float sum = 0f;
        var zones = catalog.GetZonesForBuilding(buildingId);
        for (int z = 0; z < zones.Length && z < 64; z++)
        {
            if ((zoneMask & (1UL << z)) != 0UL)
            {
                sum += MathF.Max(1000f, zones[z].MassKg);
            }
        }
        if (sum > 0f)
        {
            return sum;
        }
        Vector3 sz = (max - min).Max(Vector3.One);
        return Math.Clamp(sz.X * sz.Y * sz.Z * 180f, 8000f, 450000f);
    }

    private int InferDominantPaletteId(CgaMaterialClass materialClass)
    {
        if (_scratchCol.Count > 0)
        {
            Span<int> counts = stackalloc int[32];
            int step = Math.Max(1, _scratchCol.Count / 192);
            for (int i = 0; i < _scratchCol.Count; i += step)
            {
                int pal = (int)MathF.Round(_scratchCol[i].G * 255f) & 31;
                if (pal != 11 && (uint)pal < 32u)
                {
                    counts[pal]++;
                }
            }
            int bestPal = -1;
            int bestCount = 0;
            for (int p = 0; p < 29; p++)
            {
                if (counts[p] > bestCount)
                {
                    bestCount = counts[p];
                    bestPal = p;
                }
            }
            if (bestPal >= 0)
            {
                return bestPal;
            }
        }

        return materialClass switch
        {
            CgaMaterialClass.FortressStone => 26,
            CgaMaterialClass.Concrete => 7,
            CgaMaterialClass.Masonry => 3,
            CgaMaterialClass.Steel => 9,
            CgaMaterialClass.TimberOrGlass => 1,
            _ => 7
        };
    }

    private void ExtractRcgaClusterGeometry(
        SionCityCatalog catalog,
        RcgaTileGeometry tile,
        in CgaBuildingMeta bm,
        ulong clusterZoneMask)
    {
        _scratchPos.Clear();
        _scratchNorm.Clear();
        _scratchUv.Clear();
        _scratchUv2.Clear();
        _scratchCol.Clear();
        _scratchIdx.Clear();
        _scratchVertMap.Clear();

        int bi = -1;
        for (int i = 0; i < tile.Buildings.Length; i++)
        {
            if (tile.Buildings[i].BuildingId == bm.BuildingId)
            {
                bi = i;
                break;
            }
        }
        if (bi < 0)
        {
            return;
        }

        var replacedBids = SionKitCatalog.GetReplacedLandmarkBids();
        if (replacedBids.Contains(bm.BuildingId))
        {
            return;
        }

        var unpacked = tile.GetOrBuildUnpackedRenderTile();
        ref readonly var bh = ref tile.Buildings[bi];
        var zones = catalog.GetZonesForBuilding(bm.BuildingId);
        var coveredSegments = SionTileMeshStaging.ComputeKitCoveredSegments(catalog, tile, replacedBids);

        int bldgVBase = unpacked.BldgVertOffsets[bi];
        int cursor = unpacked.BldgIdxOffsets[bi];

        for (int z = 0; z < bh.ZoneCount; z++)
        {
            int iCnt = tile.Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
            if (iCnt >= 3 && (clusterZoneMask & (1UL << z)) != 0UL)
            {
                SionCityCatalog.FortressWallZoneData? zData = null;
                bool hasZoneSegMap = coveredSegments.Count > 0 &&
                    catalog.TryGetConstructiveZoneData(bm.BuildingId, z, out zData) &&
                    zData is not null &&
                    zData.Segments.Length > 0 &&
                    zData.RenderTriSegIndex.Length == iCnt / 3;

                CgaMaterialClass zoneMat = z < zones.Length ? zones[z].MaterialClass : CgaMaterialClass.Masonry;
                int triCount = iCnt / 3;
                for (int t = 0; t < triCount; t++)
                {
                    if (hasZoneSegMap)
                    {
                        int sIdx = zData!.RenderTriSegIndex[t];
                        if ((uint)sIdx < (uint)zData.Segments.Length &&
                            coveredSegments.Contains(SionTileMeshStaging.PackCoveredSegmentKey(bm.BuildingId, (byte)z, (ushort)sIdx)))
                        {
                            continue;
                        }
                    }

                    int triBase = cursor + t * 3;
                    int g0 = bldgVBase + unpacked.CwBldgRelativeIndices[triBase];
                    int g1 = bldgVBase + unpacked.CwBldgRelativeIndices[triBase + 1];
                    int g2 = bldgVBase + unpacked.CwBldgRelativeIndices[triBase + 2];
                    if (g0 == g1 || g1 == g2 || g0 == g2)
                    {
                        continue;
                    }

                    _scratchIdx.Add(AddOrGetMappedVertex(g0, in bm, zoneMat, unpacked));
                    _scratchIdx.Add(AddOrGetMappedVertex(g1, in bm, zoneMat, unpacked));
                    _scratchIdx.Add(AddOrGetMappedVertex(g2, in bm, zoneMat, unpacked));
                }
            }
            cursor += iCnt;
        }

        NormalizeExtractedGlassWindowChannels();
    }

    private void NormalizeExtractedGlassWindowChannels()
    {
        if (_scratchIdx.Count < 3 || _scratchPos.Count == 0)
        {
            return;
        }
        bool anyGlass = false;
        for (int v = 0; v < _scratchCol.Count; v++)
        {
            int pal = (int)MathF.Round(_scratchCol[v].G * 255f) & 31;
            if (pal == 11 && MathF.Abs(_scratchNorm[v].Y) < 0.35f)
            {
                anyGlass = true;
                break;
            }
        }
        if (!anyGlass)
        {
            return;
        }

        var triDu = new float[_scratchPos.Count];
        var triDv = new float[_scratchPos.Count];
        for (int t = 0; t + 2 < _scratchIdx.Count; t += 3)
        {
            int i0 = _scratchIdx[t];
            int i1 = _scratchIdx[t + 1];
            int i2 = _scratchIdx[t + 2];
            if (MathF.Abs(_scratchNorm[i0].Y) >= 0.35f ||
                MathF.Abs(_scratchNorm[i1].Y) >= 0.35f ||
                MathF.Abs(_scratchNorm[i2].Y) >= 0.35f)
            {
                continue;
            }
            int p0 = (int)MathF.Round(_scratchCol[i0].G * 255f) & 31;
            int p1 = (int)MathF.Round(_scratchCol[i1].G * 255f) & 31;
            int p2 = (int)MathF.Round(_scratchCol[i2].G * 255f) & 31;
            if (p0 == 11 && p1 == 11 && p2 == 11)
            {
                float du = MathF.Max(_scratchUv[i0].X, MathF.Max(_scratchUv[i1].X, _scratchUv[i2].X));
                float dv = MathF.Max(_scratchUv[i0].Y, MathF.Max(_scratchUv[i1].Y, _scratchUv[i2].Y));
                if (du >= 0.35f && dv >= 0.45f)
                {
                    triDu[i0] = MathF.Max(triDu[i0], du);
                    triDu[i1] = MathF.Max(triDu[i1], du);
                    triDu[i2] = MathF.Max(triDu[i2], du);
                    triDv[i0] = MathF.Max(triDv[i0], dv);
                    triDv[i1] = MathF.Max(triDv[i1], dv);
                    triDv[i2] = MathF.Max(triDv[i2], dv);
                }
            }
        }

        for (int v = 0; v < _scratchPos.Count; v++)
        {
            float du = triDu[v];
            if (du <= 0f)
            {
                continue;
            }
            var col = _scratchCol[v];
            int pal = (int)MathF.Round(col.G * 255f) & 31;
            if (pal == 11 && triDv[v] >= 0.45f)
            {
                int glassCols = Math.Max(1, (int)MathF.Round(du / 1.15f));
                _scratchUv[v] = new Vector2(
                    Math.Clamp(_scratchUv[v].X / du, 0f, 1f) * glassCols,
                    Math.Clamp(_scratchUv[v].Y / triDv[v], 0f, 1f));
                int packedRaw = (int)MathF.Round(col.G * 255f);
                var style = (ConstructiveFacadeStyle)((packedRaw >> 6) & 3);
                col.G = ConstructiveKitCatalog.PackPaletteColorG(11, hasWindows: true, style);
                _scratchCol[v] = col;
            }
        }
    }

    private int AddOrGetMappedVertex(int globalVertIdx, in CgaBuildingMeta bm, CgaMaterialClass zoneMat, UnpackedRcgaRenderTile unpacked)
    {
        if (_scratchVertMap.TryGetValue(globalVertIdx, out int localIdx))
        {
            return localIdx;
        }

        localIdx = _scratchPos.Count;
        _scratchVertMap[globalVertIdx] = localIdx;

        var p = unpacked.Positions[globalVertIdx];
        var n = unpacked.Normals[globalVertIdx];
        var uv = unpacked.Uvs[globalVertIdx];
        var c = unpacked.ColorsRgba[globalVertIdx];

        int pal = (int)MathF.Round(c.Y * 255f) & 31;
        var style = ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, pal);
        float packedG = ConstructiveKitCatalog.PackPaletteColorG(pal, hasWindows: false, style);

        _scratchPos.Add(new Vector3(p.X, p.Y, p.Z));
        _scratchNorm.Add(new Vector3(n.X, n.Y, n.Z));
        _scratchUv.Add(new Vector2(uv.X, uv.Y));
        ushort packedRgb = bm.PackedRoofRgb555;
        if (packedRgb != 0)
        {
            int hasOrtho = (packedRgb & 0x8000) != 0 ? 1 : 0;
            int r5 = (packedRgb >> 10) & 0x1F;
            int g5 = (packedRgb >> 5) & 0x1F;
            int b5 = packedRgb & 0x1F;
            _scratchUv2.Add(new Vector2(((r5 << 5) | g5) / 1023f, ((b5 << 1) | hasOrtho) / 63f));
        }
        else
        {
            _scratchUv2.Add(Vector2.Zero);
        }
        _scratchCol.Add(new Color(c.X, packedG, c.Z, c.W));
        return localIdx;
    }

    private void ExtractKitClusterBatches(
        SionCityCatalog catalog,
        ushort buildingId,
        ulong clusterZoneMask,
        TerrainField? terrain,
        SionCityDestructionState? destruction,
        ulong prevCollapsedMask,
        ulong newlyCollapsedTotalMask)
    {
        _scratchKitBySlot.Clear();
        _scratchKitByOptional.Clear();
        _scratchKitBatches.Clear();

        var kitAssets = _worldCity?.KitAssets;
        if (kitAssets is null)
        {
            return;
        }

        SionTileMeshStaging.StageBuildingZoneKitInstances(
            catalog,
            buildingId,
            clusterZoneMask,
            terrain,
            (int slotIndex, in StagedKitInstance inst) =>
            {
                if (!_scratchKitBySlot.TryGetValue(slotIndex, out var list))
                {
                    list = new List<StagedKitInstance>(16);
                    _scratchKitBySlot[slotIndex] = list;
                }
                list.Add(inst);
            },
            (string optKey, in StagedKitInstance inst) =>
            {
                if (!_scratchKitByOptional.TryGetValue(optKey, out var list))
                {
                    list = new List<StagedKitInstance>(8);
                    _scratchKitByOptional[optKey] = list;
                }
                list.Add(inst);
            },
            destruction,
            prevCollapsedMask,
            newlyCollapsedTotalMask);

        foreach (var kv in _scratchKitBySlot)
        {
            if (kv.Value.Count > 0 && kitAssets.GetMesh(kv.Key) is { } mesh)
            {
                _scratchKitBatches.Add(new KitMeshBatch { Mesh = mesh, Instances = kv.Value });
            }
        }
        foreach (var kv in _scratchKitByOptional)
        {
            if (kv.Value.Count > 0 && kitAssets.GetOptionalMesh(kv.Key) is { } mesh)
            {
                _scratchKitBatches.Add(new KitMeshBatch { Mesh = mesh, Instances = kv.Value });
            }
        }

        if (_scratchKitBatches.Count > MaxKitMeshesPerAssembly)
        {
            _scratchKitBatches.Sort(static (a, b) => b.Instances.Count.CompareTo(a.Instances.Count));
        }
    }

    private void SyncSlotMaterialParams(AssemblySlot slot)
    {
        if (_worldCity is null)
        {
            return;
        }
        int ver = _worldCity.MaterialContextVersion;
        if (slot.SyncedMaterialVersion == ver)
        {
            return;
        }
        _worldCity.PopulateFallingMaterialParams(slot.RcgaMaterial, includeDamageNeutral: false);
        _worldCity.PopulateFallingMaterialParams(slot.KitMaterial, includeDamageNeutral: true);
        slot.SyncedMaterialVersion = ver;
    }

    private static void ApplySlotTransformAndUniforms(AssemblySlot slot)
    {
        slot.Root.Position = slot.LiveRootPos;
        slot.Root.Basis = slot.LiveRot;
        Basis invRot = slot.LiveRot.Transposed();
        slot.RcgaMaterial.SetShaderParameter("assembly_inv_rot", invRot);
        slot.KitMaterial.SetShaderParameter("assembly_inv_rot", invRot);
        slot.KitMaterial.SetShaderParameter("assembly_live_pos", slot.LiveRootPos);
    }

    private bool CheckAndHandleGroundSlam(AssemblySlot slot, TerrainField? terrain)
    {
        if (slot.IsHinged || slot.Age < 0.16f)
        {
            return false;
        }

        for (int c = 0; c < slot.SlamCheckCornerCount; c++)
        {
            Vector3 worldCorner = slot.LiveRootPos + slot.LiveRot * slot.SlamCheckCornersLocal[c];
            Vector3 cornerVel = slot.ComVel + slot.AngularVel.Cross(worldCorner - slot.ComWorld);
            if (cornerVel.Y > -SlamMinDownwardSpeedMps)
            {
                continue;
            }
            float groundY = terrain is not null
                ? terrain.SampleHeight(worldCorner.X, worldCorner.Z)
                : slot.BuildingGroundY;
            if (worldCorner.Y <= groundY + 0.12f)
            {
                SlamAndRetireSlot(slot, new Vector3(worldCorner.X, groundY, worldCorner.Z), -cornerVel.Y);
                return true;
            }
        }

        if (slot.ComVel.Y <= -SlamMinDownwardSpeedMps)
        {
            float comGroundY = terrain is not null
                ? terrain.SampleHeight(slot.ComWorld.X, slot.ComWorld.Z)
                : slot.BuildingGroundY;
            float comSlamFloor = comGroundY + MathF.Max(1.0f, 0.22f * slot.HeightM);
            if (slot.ComWorld.Y <= comSlamFloor)
            {
                SlamAndRetireSlot(slot, new Vector3(slot.ComWorld.X, comGroundY, slot.ComWorld.Z), -slot.ComVel.Y);
                return true;
            }
        }

        return false;
    }

    private void SlamAndRetireSlot(AssemblySlot slot, Vector3 slamPos, float impactSpeed)
    {
        float radiusM = Math.Clamp(0.5f * MathF.Max(slot.BoundsMax.X - slot.BoundsMin.X, slot.BoundsMax.Z - slot.BoundsMin.Z), 3.0f, 12.0f);
        var info = new AssemblySlamInfo(
            slot.BuildingId,
            slot.ZoneMask,
            slot.MaterialClass,
            slamPos,
            slot.BoundsMin,
            slot.BoundsMax,
            impactSpeed,
            slot.CollapseSeed,
            slot.EstimatedMassKg,
            slot.ComVel,
            slot.DominantPaletteId);

        RetireSlot(slot);
        TotalSlamCount++;

        _volumetrics?.EmitBuildingCollapseDust(
            slamPos,
            radiusM,
            info.MaterialClass,
            isFullCollapse: System.Numerics.BitOperations.PopCount(info.ZoneMask) >= 4,
            isDetachmentStage: false,
            impactMomentum: info.EstimatedMassKg * MathF.Max(1f, info.ImpactSpeed),
            gpuSparks: _gpuSparks);
        OnAssemblySlam?.Invoke(info);
    }

    private static void RetireSlot(AssemblySlot slot)
    {
        slot.Active = false;
        slot.AwaitingHide = false;
        slot.Root.Visible = false;
        slot.RcgaMesh.ClearSurfaces();
        slot.RcgaMeshInstance.Visible = false;
        for (int k = 0; k < slot.KitMultiMeshes.Length; k++)
        {
            var mmi = slot.KitMultiMeshes[k];
            if (mmi.Multimesh is not null)
            {
                mmi.Multimesh.VisibleInstanceCount = 0;
            }
            mmi.Visible = false;
        }
    }

    private static Godot.Collections.Array CreateSurfaceArrayTemplate()
    {
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        return arr;
    }

    private static uint HashU32(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }
}
