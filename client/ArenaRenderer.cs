using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Renders the 3D arena entities from <see cref="IClientArenaSession"/>:
/// cover ruins, shrinking Safe Circle ring, unified <see cref="MultiMeshPartPool"/> for all
/// 15 Brokkr vehicles/mechs, mounted gear, salvage drops, and tumbling debris,
/// live 1-draw-call <see cref="PomDecalPool"/> combat scars, and pooled multi-class weapon VFX.
/// </summary>
public partial class ArenaRenderer : Node3D
{
    private static readonly Color OlivePaint = Color.FromHtml("#9bb06a");
    private static readonly Color TouristGold = Color.FromHtml("#e6b838");
    private static readonly Color CyanSalvage = Color.FromHtml("#44d9e8");
    private static readonly Color CoverRust = Color.FromHtml("#4d433b");
    private static readonly Color BermDark = Color.FromHtml("#2c2723");

    private sealed class ActorVisual
    {
        public required VehicleVisualInstance Visual;
        public MeshInstance3D? HaloMesh;
        public StandardMaterial3D? HaloMat;
        public SpectatorStance? LastHaloStance;
        public float RigDtAccum;
        public int RigSkipFrames;
    }

    private sealed class DropVisualEntry
    {
        public VehicleVisualInstance? ChassisVisual;
        public ArrayMesh? GearMesh;
        public VehicleVisualInstance.ModularWeaponPartBinding[]? ModularParts;
        public float ManufacturerRoleIndex;
        public Color DropBeaconColor;
        public Vector3 GearScale;
        public float GearYOffset;
        public bool IsModule;
        public bool IsImperial;
        public float BaseY;
        public int TileX;
        public int TileZ;
        public int TileVersion;
    }

    private enum VfxShape
    {
        Beam,
        Sphere,
        Ring
    }

    private struct TransientVfx
    {
        public VfxShape Shape;
        public Vector3 Position;
        public Vector3 Velocity;
        public Basis BaseRotation;
        public Vector3 StartScale;
        public Vector3 EndScale;
        public Color ColorStart;
        public Color ColorEnd;
        public float Age;
        public float Lifetime;
    }

    private const int MaxVfxBeams = 512;
    private const int MaxVfxSpheres = 64;
    private const int MaxVfxRings = 128;

    private VehicleAssetCache _assetCache = null!;
    private Node3D _staticGroup = null!;
    private Node3D _actorsGroup = null!;
    private MultiMeshPartPool _partPool = null!;
    private PomDecalPool _pomDecals = null!;
    private DebrisSystem _debris = null!;
    private ParticlePool _particles = null!;
    private readonly VolumetricEmitterPool _volumetrics = new();
    private GpuSparksSystem _gpuSparks = null!;
    private MeshInstance3D _safeRingMesh = null!;
    private ImmediateMesh _safeRingImm = null!;

    // Pooled GroundDrop beacons & pillars
    private MultiMesh _dropDiscMm = null!;
    private MultiMeshInstance3D _dropDiscMmi = null!;
    private MultiMesh _dropPillarMm = null!;
    private MultiMeshInstance3D _dropPillarMmi = null!;

    // Pooled weapon VFX MultiMeshes (analytic volumetric capsule beams, optional spheres, shockwave rings)
    private ShaderMaterial _vfxMat = null!;
    private ShaderMaterial _vfxBeamMat = null!;
    private MultiMesh _vfxBeamMm = null!;
    private MultiMeshInstance3D _vfxBeamMmi = null!;
    private MultiMesh _vfxSphereMm = null!;
    private MultiMeshInstance3D _vfxSphereMmi = null!;
    private MultiMesh _vfxRingMm = null!;
    private MultiMeshInstance3D _vfxRingMmi = null!;
    private readonly List<TransientVfx> _transientVfx = new(128);
    private readonly ClientOrdnanceMirror _ordnanceMirror = new();
    private readonly List<(Transform3D Xf, Color Col)> _mirrorSpheres = new(32);
    private readonly List<(Transform3D Xf, Color Col)> _mirrorRings = new(128);
    private readonly List<ClientOrdnanceMirror.ActiveBeamSpec> _mirrorBeams = new(64);
    private int _activeBeamCount;

    // Continuous emitter rate limiters (keyed by (IsContender, EntityId))
    private readonly Dictionary<(bool IsContender, int Id), float> _tireDustNextTime = new();
    private readonly Dictionary<(bool IsContender, int Id), float> _thermalVentNextTime = new();
    private readonly Dictionary<(bool IsContender, int Id), float> _damageSmokeNextTime = new();
    private readonly Dictionary<int, float> _podStreakNextTime = new();
    private readonly Dictionary<int, float> _podRetroNextTime = new();
    private long _lastPodEventId;
    private float _vfxClock;

    private readonly Dictionary<int, ActorVisual> _contenderVisuals = new();
    private readonly Dictionary<int, ActorVisual> _spectatorVisuals = new();
    private readonly Dictionary<int, DropVisualEntry> _dropVisuals = new();

    private StandardMaterial3D _safeRingMat = null!;
    private StandardMaterial3D _coverMat = null!;
    private StandardMaterial3D _bermMat = null!;
    private StandardMaterial3D _imperialBeaconMat = null!;
    private ArrayMesh? _fallingLogMesh;
    private ArrayMesh? _debrisStoneMesh;
    private ArrayMesh? _debrisBrickMesh;
    private ArrayMesh? _debrisSlateMesh;
    private ArrayMesh? _debrisSteelMesh;
    private uint _cityDebrisRng = 0x7A319D5Bu;
    private MatchState? _builtForState;
    private float _lastSafeRingRadius = -1f;

    public VehicleAssetCache AssetCache => _assetCache;
    public DebrisSystem Debris => _debris;
    public ParticlePool Particles => _particles;
    public VolumetricEmitterPool Volumetrics => _volumetrics;
    public GpuSparksSystem GpuSparks => _gpuSparks;
    internal MultiMeshPartPool PartPool => _partPool;
    internal PomDecalPool PomDecals => _pomDecals;
    internal ClientOrdnanceMirror OrdnanceMirror => _ordnanceMirror;

    public VehicleVisualInstance? GetContenderVisual(int contenderId) =>
        _contenderVisuals.TryGetValue(contenderId, out var vis) ? vis.Visual : null;

    public VehicleVisualInstance? GetSpectatorVisual(int spectatorId) =>
        _spectatorVisuals.TryGetValue(spectatorId, out var vis) ? vis.Visual : null;

    internal float? GetSpectatorHaloLocalY(int spectatorId) =>
        _spectatorVisuals.TryGetValue(spectatorId, out var vis) && vis.HaloMesh is not null
            ? vis.HaloMesh.Position.Y
            : null;

    internal int ActiveDropVisualCount => _dropVisuals.Count;
    internal int TransientVfxCount => _transientVfx.Count;

    internal bool TryGetChassisDropVisual(int dropId, out VehicleVisualInstance? visual, out float baseY)
    {
        if (_dropVisuals.TryGetValue(dropId, out var entry) && entry.ChassisVisual is not null)
        {
            visual = entry.ChassisVisual;
            baseY = entry.BaseY;
            return true;
        }
        visual = null;
        baseY = 0f;
        return false;
    }

    public override void _Ready()
    {
        _assetCache = new VehicleAssetCache();

        _staticGroup = new Node3D { Name = "StaticArena" };
        _actorsGroup = new Node3D { Name = "Actors" };
        _partPool = new MultiMeshPartPool { Name = "PartPool" };
        _pomDecals = new PomDecalPool { Name = "PomDecals" };
        _debris = new DebrisSystem { Name = "Debris" };
        _particles = new ParticlePool { Name = "ParticlePool" };
        _gpuSparks = new GpuSparksSystem { Name = "GpuSparks" };
        _particles.BindTargets(_volumetrics, _gpuSparks);
        AddChild(_staticGroup);
        AddChild(_actorsGroup);
        AddChild(_partPool);
        AddChild(_pomDecals);
        AddChild(_debris);
        AddChild(_particles);
        AddChild(_gpuSparks);

        _coverMat = new StandardMaterial3D { AlbedoColor = CoverRust, Roughness = 0.88f, Metallic = 0.25f };
        _bermMat = new StandardMaterial3D { AlbedoColor = BermDark, Roughness = 0.94f, Metallic = 0.1f };
        _imperialBeaconMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(TouristGold.R, TouristGold.G, TouristGold.B, 0.82f),
            Roughness = 0.35f,
            Metallic = 0.8f,
            EmissionEnabled = true,
            Emission = TouristGold,
            EmissionEnergyMultiplier = 1.4f,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };

        _safeRingImm = new ImmediateMesh();
        _safeRingMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(1.0f, 0.38f, 0.14f, 0.78f),
            EmissionEnabled = true,
            Emission = new Color(1.0f, 0.32f, 0.08f),
            EmissionEnergyMultiplier = 1.6f,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };
        _safeRingMesh = new MeshInstance3D
        {
            Name = "SafeRing",
            Mesh = _safeRingImm,
            MaterialOverride = _safeRingMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_safeRingMesh);

        InitPooledVfxAndBeacons();
    }

    private void InitPooledVfxAndBeacons()
    {
        var vfxShader = new Shader
        {
            Code = """
                   shader_type spatial;
                   render_mode unshaded, cull_back, blend_mix, depth_draw_never;
                   varying vec4 v_inst;
                   void vertex() {
                       v_inst = INSTANCE_CUSTOM;
                   }
                   void fragment() {
                       ALBEDO = max(v_inst.rgb, vec3(0.0));
                       ALPHA = clamp(v_inst.a, 0.0, 1.0);
                   }
                   """
        };
        _vfxMat = new ShaderMaterial { Shader = vfxShader };

        Shader beamShader = GD.Load<Shader>("res://volumetric_capsule_beam.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://volumetric_capsule_beam.gdshader");
        _vfxBeamMat = new ShaderMaterial { Shader = beamShader };

        _vfxBeamMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            Mesh = new BoxMesh { Size = Vector3.One },
            InstanceCount = MaxVfxBeams,
            VisibleInstanceCount = 0
        };
        _vfxBeamMmi = new MultiMeshInstance3D
        {
            Name = "VfxBeams",
            Multimesh = _vfxBeamMm,
            MaterialOverride = _vfxBeamMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_vfxBeamMmi);

        _vfxSphereMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true,
            Mesh = new SphereMesh { Radius = 0.5f, Height = 1.0f, RadialSegments = 10, Rings = 5 },
            InstanceCount = MaxVfxSpheres,
            VisibleInstanceCount = 0
        };
        _vfxSphereMmi = new MultiMeshInstance3D
        {
            Name = "VfxSpheres",
            Multimesh = _vfxSphereMm,
            MaterialOverride = _vfxMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_vfxSphereMmi);

        _vfxRingMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true,
            Mesh = new TorusMesh { InnerRadius = 0.38f, OuterRadius = 0.50f, Rings = 16, RingSegments = 6 },
            InstanceCount = MaxVfxRings,
            VisibleInstanceCount = 0
        };
        _vfxRingMmi = new MultiMeshInstance3D
        {
            Name = "VfxRings",
            Multimesh = _vfxRingMm,
            MaterialOverride = _vfxMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_vfxRingMmi);

        _dropDiscMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true,
            Mesh = new CylinderMesh { TopRadius = 0.72f, BottomRadius = 0.85f, Height = 0.14f, RadialSegments = 14 },
            InstanceCount = 128,
            VisibleInstanceCount = 0
        };
        _dropDiscMmi = new MultiMeshInstance3D
        {
            Name = "DropBeaconDiscs",
            Multimesh = _dropDiscMm,
            MaterialOverride = _vfxMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_dropDiscMmi);

        _dropPillarMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = false,
            Mesh = new CylinderMesh { TopRadius = 0.06f, BottomRadius = 0.22f, Height = 5.5f, RadialSegments = 8 },
            InstanceCount = 64,
            VisibleInstanceCount = 0
        };
        _dropPillarMmi = new MultiMeshInstance3D
        {
            Name = "ImperialDropPillars",
            Multimesh = _dropPillarMm,
            MaterialOverride = _imperialBeaconMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_dropPillarMmi);
    }

    public override void _ExitTree()
    {
        _assetCache?.Dispose();
    }

    public void Sync(IClientArenaSession session, float elapsedSeconds, float dt = 1f / 60f, float alpha = 1f)
    {
        var state = session.ViewState;
        if (!ReferenceEquals(_builtForState, state))
        {
            RebuildStaticArena(state);
            ClearDynamicVisuals();
            _builtForState = state;
        }

        Camera3D? cam = GetViewport()?.GetCamera3D();
        bool hasCam = cam is not null && cam.IsInsideTree();
        Vector3 camPos = hasCam ? cam!.GlobalPosition : Vector3.Zero;

        _partPool.BeginFrame(hasCam ? cam : null);
        UpdateSafeCircleRing(state.Terrain, state.Spectators.SafeRadius);
        SyncContenders(session, dt, alpha, hasCam, camPos);
        SyncSpectators(session, elapsedSeconds, dt, alpha, hasCam, camPos);
        SyncGroundDrops(state, elapsedSeconds, hasCam, camPos);
        SyncOrbitalPods(session, alpha, hasCam, camPos);
        _mirrorSpheres.Clear();
        _mirrorRings.Clear();
        _mirrorBeams.Clear();
        _ordnanceMirror.StepAndSubmit(
            dt,
            session,
            _assetCache,
            _partPool,
            _particles,
            _volumetrics,
            state.Terrain,
            hasCam,
            camPos,
            (xf, col) => _mirrorRings.Add((xf, col)),
            beam => _mirrorBeams.Add(beam));
        _debris.Step(dt, state.Terrain);
        _debris.SubmitToPool(_partPool);
        _partPool.EndFrame();

        SyncTracerBeams(state);
    }

    public void ConsumeEvents(
        IClientArenaSession session,
        IReadOnlyList<ISimEvent> events,
        IReadOnlyList<FootstepPulse> footsteps,
        float dt,
        Func<float, float, Color> sampleGroundTint)
    {
        Camera3D? cam = GetViewport()?.GetCamera3D();
        bool hasCam = cam is not null && cam.IsInsideTree();
        Vector3 camPos = hasCam ? cam!.GlobalPosition : Vector3.Zero;

        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;
        _vfxClock += stepDt;

        var state = session.ViewState;
        _pomDecals.ConsumeEvents(session, events, stepDt, ResolveEntityVisual);
        _particles.ConsumeEvents(session, events, camPos, hasCam, sampleGroundTint);
        _ordnanceMirror.ConsumeEvents(
            events,
            _assetCache,
            _debris,
            _particles,
            _volumetrics,
            hasCam,
            camPos,
            spec => AddTransient(new TransientVfx
            {
                Shape = spec.IsSphere ? VfxShape.Sphere : VfxShape.Ring,
                Position = spec.Position,
                Velocity = spec.Velocity,
                BaseRotation = spec.Rotation,
                StartScale = spec.StartScale,
                EndScale = spec.EndScale,
                ColorStart = spec.ColorStart,
                ColorEnd = spec.ColorEnd,
                Age = 0f,
                Lifetime = spec.Lifetime
            }));

        for (int i = 0; i < footsteps.Count; i++)
        {
            FootstepPulse pulse = footsteps[i];
            Color gTint = sampleGroundTint(pulse.WorldPos.X, pulse.WorldPos.Z);
            _particles.EmitFootstepDust(in pulse, gTint, camPos, hasCam);
        }

        EmitContinuousActorParticles(session, hasCam, camPos, sampleGroundTint);
        ConsumeDropPodEvents(session, events, camPos, hasCam);
        ConsumeBuildingFractureEvents(state, events, camPos, hasCam);
        ConsumeTreeEvents(state, events, camPos, hasCam);
        UpdateExplosiveRingsAndCores(events, stepDt);
        _particles.AdvanceAndCommit(stepDt);
        _volumetrics.Step(stepDt);
    }

    private void ConsumeBuildingFractureEvents(MatchState state, IReadOnlyList<ISimEvent> events, Vector3 camPos, bool hasCam)
    {
        if (state.SionCity is null)
        {
            return;
        }
        var bldgs = state.SionCity.Catalog.Buildings;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not BuildingFractureEvent bfe || bfe.BuildingId >= bldgs.Count)
            {
                continue;
            }
            var b = bldgs[bfe.BuildingId];
            Vector3 impactPos = new(bfe.ImpactX, bfe.ImpactY, bfe.ImpactZ);
            if (hasCam && impactPos.DistanceSquaredTo(camPos) > 480f * 480f)
            {
                continue;
            }

            var matClass = (CgaMaterialClass)bfe.MaterialClass;
            int newlyCount = System.Numerics.BitOperations.PopCount(bfe.NewlyCollapsedMask);
            float radiusM = Math.Clamp(0.5f * MathF.Max(b.BoundsMax.X - b.BoundsMin.X, b.BoundsMax.Z - b.BoundsMin.Z), 3.5f, 14.0f);

            _particles.EmitBuildingFractureBurst(impactPos, matClass, newlyCount, radiusM, camPos, hasCam);

            if (newlyCount > 0)
            {
                _pomDecals.StampBuildingCollapseDecal(
                    new Vector3(impactPos.X, state.Terrain.SampleHeight(impactPos.X, impactPos.Z), impactPos.Z),
                    Math.Clamp(radiusM * 0.9f, 3.2f, 9.0f));

                int chunkCount = Math.Clamp(6 + newlyCount * 2, 6, 14);
                ArrayMesh primaryMesh = ResolveArchitecturalDebrisMesh(matClass);
                ArrayMesh secondaryMesh = matClass == CgaMaterialClass.FortressStone
                    ? ResolveArchitecturalDebrisMesh(CgaMaterialClass.Masonry)
                    : ResolveArchitecturalDebrisMesh(CgaMaterialClass.TimberOrGlass);

                for (int k = 0; k < chunkCount; k++)
                {
                    ArrayMesh chunkMesh = (k % 3 == 0) ? secondaryMesh : primaryMesh;
                    Vector3 off = new(
                        (NextCityDebrisFloat() - 0.5f) * 4.2f,
                        0.4f + NextCityDebrisFloat() * 3.5f,
                        (NextCityDebrisFloat() - 0.5f) * 4.2f);
                    float sx = 0.45f + NextCityDebrisFloat() * 0.85f;
                    float sy = 0.25f + NextCityDebrisFloat() * 0.65f;
                    float sz = 0.45f + NextCityDebrisFloat() * 0.85f;
                    Basis rot = Basis.FromEuler(new Vector3(
                        NextCityDebrisFloat() * MathF.Tau,
                        NextCityDebrisFloat() * MathF.Tau,
                        NextCityDebrisFloat() * MathF.Tau)).Scaled(new Vector3(sx, sy, sz));
                    Transform3D xf = new(rot, impactPos + off);
                    _debris.SpawnDetachedPart(
                        chunkMesh,
                        xf,
                        impactPos,
                        Vector3.Up * (2.2f + NextCityDebrisFloat() * 2.5f),
                        roleIndex: 2f,
                        impulseScale: 1.05f,
                        applyScorch: true,
                        lifetime: 5.5f);
                }
            }
            else if (bfe.DamagedMask != 0UL)
            {
                ArrayMesh chipMesh = ResolveArchitecturalDebrisMesh(matClass);
                for (int k = 0; k < 3; k++)
                {
                    Vector3 off = new(
                        (NextCityDebrisFloat() - 0.5f) * 1.6f,
                        NextCityDebrisFloat() * 1.2f,
                        (NextCityDebrisFloat() - 0.5f) * 1.6f);
                    float s = 0.25f + NextCityDebrisFloat() * 0.35f;
                    Basis rot = Basis.FromEuler(new Vector3(
                        NextCityDebrisFloat() * MathF.Tau,
                        NextCityDebrisFloat() * MathF.Tau,
                        NextCityDebrisFloat() * MathF.Tau)).Scaled(new Vector3(s, s * 0.65f, s));
                    _debris.SpawnDetachedPart(
                        chipMesh,
                        new Transform3D(rot, impactPos + off),
                        impactPos,
                        Vector3.Up * 1.4f,
                        roleIndex: 2f,
                        impulseScale: 0.75f,
                        applyScorch: true,
                        lifetime: 3.5f);
                }
            }
        }
    }

    private ArrayMesh ResolveArchitecturalDebrisMesh(CgaMaterialClass matClass) => matClass switch
    {
        CgaMaterialClass.FortressStone => _debrisStoneMesh ??= BuildArchitecturalChunkMesh(new Color(0.14f, 0.12f, 0.10f), roughness: 0.92f, flatSlab: false),
        CgaMaterialClass.Concrete => _debrisStoneMesh ??= BuildArchitecturalChunkMesh(new Color(0.28f, 0.27f, 0.25f), roughness: 0.88f, flatSlab: false),
        CgaMaterialClass.Masonry => _debrisBrickMesh ??= BuildArchitecturalChunkMesh(new Color(0.36f, 0.19f, 0.12f), roughness: 0.86f, flatSlab: false),
        CgaMaterialClass.Steel => _debrisSteelMesh ??= BuildArchitecturalChunkMesh(new Color(0.20f, 0.22f, 0.24f), roughness: 0.52f, flatSlab: true),
        _ => _debrisSlateMesh ??= BuildArchitecturalChunkMesh(new Color(0.08f, 0.10f, 0.12f), roughness: 0.80f, flatSlab: true)
    };

    private static ArrayMesh BuildArchitecturalChunkMesh(Color linearAlbedo, float roughness, bool flatSlab)
    {
        var box = new BoxMesh
        {
            Size = flatSlab ? new Vector3(1.1f, 0.22f, 0.85f) : new Vector3(0.85f, 0.65f, 0.72f)
        };
        var src = box.GetMeshArrays();
        var verts = src[(int)Mesh.ArrayType.Vertex].AsVector3Array();
        var norms = src[(int)Mesh.ArrayType.Normal].AsVector3Array();
        var idx = src[(int)Mesh.ArrayType.Index].AsInt32Array();
        var uvs = new Vector2[verts.Length];
        var uv2s = new Vector2[verts.Length];
        var cols = new Color[verts.Length];
        var uv0 = new Vector2(linearAlbedo.R, linearAlbedo.G);
        var uv1 = new Vector2(linearAlbedo.B, roughness);
        var col = new Color(0.85f, 0.5f, 0.3f, 0.5f);
        for (int i = 0; i < verts.Length; i++)
        {
            uvs[i] = uv0;
            uv2s[i] = uv1;
            cols[i] = col;
        }
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.Normal] = norms;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.TexUV2] = uv2s;
        arrays[(int)Mesh.ArrayType.Color] = cols;
        arrays[(int)Mesh.ArrayType.Index] = idx;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private float NextCityDebrisFloat()
    {
        uint x = _cityDebrisRng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _cityDebrisRng = x;
        return (x & 0x00FFFFFFu) / 16777216f;
    }

    private void ConsumeTreeEvents(MatchState state, IReadOnlyList<ISimEvent> events, Vector3 camPos, bool hasCam)
    {
        if (state.SionTrees is null)
        {
            return;
        }
        var trees = state.SionTrees.Catalog;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not TreeStateEvent te || te.TreeId >= trees.Count)
            {
                continue;
            }
            var placement = trees.Trees[te.TreeId];
            Vector3 canopyPos = new(placement.X, placement.Y + placement.HeightM * 0.55f, placement.Z);
            var st = (SionTreeState)te.State;
            if (st == SionTreeState.Snapped)
            {
                _fallingLogMesh ??= BuildFallingLogMesh();
                float trunkLen = Math.Clamp(placement.HeightM * 0.48f, 2.2f, 6.5f);
                float trunkW = Math.Clamp(placement.TrunkRadiusM * 2.0f, 0.28f, 1.4f);
                Basis rot = Basis.FromEuler(new Vector3(0.25f, placement.Yaw, 0.18f))
                    .Scaled(new Vector3(trunkW, trunkLen, trunkW));
                Transform3D xf = new(rot, new Vector3(placement.X, placement.Y + 2.6f, placement.Z));
                _debris.SpawnDetachedPart(
                    _fallingLogMesh,
                    xf,
                    new Vector3(te.ImpactX, te.ImpactY, te.ImpactZ),
                    Vector3.Up * 2.5f,
                    roleIndex: 2f,
                    impulseScale: 0.75f,
                    applyScorch: true,
                    lifetime: 5.0f);
                _particles.EmitTreeImpactBurst(canopyPos, placement.HeightM, isChar: false, camPos, hasCam);
            }
            else if (st == SionTreeState.Charred)
            {
                _particles.EmitTreeImpactBurst(canopyPos, placement.HeightM, isChar: true, camPos, hasCam);
            }
        }
    }

    private static ArrayMesh BuildFallingLogMesh()
    {
        var cyl = new CylinderMesh
        {
            TopRadius = 0.36f,
            BottomRadius = 0.52f,
            Height = 1.0f,
            RadialSegments = 6,
            Rings = 1
        };
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        st.AppendFrom(cyl, 0, Transform3D.Identity);
        return st.Commit();
    }

    private VehicleVisualInstance? ResolveEntityVisual(bool isContender, int id) =>
        isContender ? GetContenderVisual(id) : GetSpectatorVisual(id);

    private void RebuildStaticArena(MatchState state)
    {
        ClearChildren(_staticGroup);

        var quadArrays = new SurfaceTool[4];
        for (int i = 0; i < state.ArenaCoverBoxes.Count; i++)
        {
            var b = state.ArenaCoverBoxes[i];
            int qIdx = (b.X >= 0f ? 1 : 0) | (b.Z >= 0f ? 2 : 0);
            var st = quadArrays[qIdx];
            if (st is null)
            {
                st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                quadArrays[qIdx] = st;
            }
            AppendBoxToSurfaceTool(st, new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX * 2f, b.HalfY * 2f, b.HalfZ * 2f));
        }

        for (int q = 0; q < 4; q++)
        {
            if (quadArrays[q] is null) continue;
            quadArrays[q].GenerateNormals();
            _staticGroup.AddChild(new MeshInstance3D
            {
                Name = $"CoverQuad_{q}",
                Mesh = quadArrays[q].Commit(),
                MaterialOverride = _coverMat
            });
        }

        if (state.ArenaBoundaryBoxes.Count > 0)
        {
            var bermSt = new SurfaceTool();
            bermSt.Begin(Mesh.PrimitiveType.Triangles);
            for (int i = 0; i < state.ArenaBoundaryBoxes.Count; i++)
            {
                var b = state.ArenaBoundaryBoxes[i];
                AppendBoxToSurfaceTool(bermSt, new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX * 2f, b.HalfY * 2f, b.HalfZ * 2f));
            }
            bermSt.GenerateNormals();
            _staticGroup.AddChild(new MeshInstance3D
            {
                Name = "BoundaryBerms",
                Mesh = bermSt.Commit(),
                MaterialOverride = _bermMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            });
        }
    }

    private static void AppendBoxToSurfaceTool(SurfaceTool st, Vector3 center, Vector3 size)
    {
        Vector3 h = size * 0.5f;
        Vector3 p000 = center + new Vector3(-h.X, -h.Y, -h.Z);
        Vector3 p100 = center + new Vector3( h.X, -h.Y, -h.Z);
        Vector3 p110 = center + new Vector3( h.X,  h.Y, -h.Z);
        Vector3 p010 = center + new Vector3(-h.X,  h.Y, -h.Z);
        Vector3 p001 = center + new Vector3(-h.X, -h.Y,  h.Z);
        Vector3 p101 = center + new Vector3( h.X, -h.Y,  h.Z);
        Vector3 p111 = center + new Vector3( h.X,  h.Y,  h.Z);
        Vector3 p011 = center + new Vector3(-h.X,  h.Y,  h.Z);

        AddQuad(st, p001, p101, p111, p011);
        AddQuad(st, p100, p000, p010, p110);
        AddQuad(st, p101, p100, p110, p111);
        AddQuad(st, p000, p001, p011, p010);
        AddQuad(st, p011, p111, p110, p010);
        AddQuad(st, p000, p100, p101, p001);
    }

    private static void AddQuad(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        st.AddVertex(a); st.AddVertex(b); st.AddVertex(c);
        st.AddVertex(a); st.AddVertex(c); st.AddVertex(d);
    }

    private void ClearDynamicVisuals()
    {
        ClearChildren(_actorsGroup);
        _partPool.ClearAll();
        _pomDecals.ClearAll();
        _debris.ClearAll();
        _particles.ClearAll();
        _volumetrics.ClearAll();
        _gpuSparks.ClearAll();
        _transientVfx.Clear();
        _ordnanceMirror.Clear();
        _mirrorSpheres.Clear();
        _mirrorRings.Clear();
        _mirrorBeams.Clear();
        _tireDustNextTime.Clear();
        _thermalVentNextTime.Clear();
        _damageSmokeNextTime.Clear();
        _podStreakNextTime.Clear();
        _podRetroNextTime.Clear();
        _lastPodEventId = 0;
        _vfxClock = 0f;
        _activeBeamCount = 0;
        if (_vfxBeamMm is not null)
        {
            _vfxBeamMm.VisibleInstanceCount = 0;
            _vfxBeamMmi.Visible = false;
        }
        if (_vfxSphereMm is not null)
        {
            _vfxSphereMm.VisibleInstanceCount = 0;
            _vfxSphereMmi.Visible = false;
        }
        if (_vfxRingMm is not null)
        {
            _vfxRingMm.VisibleInstanceCount = 0;
            _vfxRingMmi.Visible = false;
        }
        _contenderVisuals.Clear();
        _spectatorVisuals.Clear();
        foreach (var kv in _dropVisuals)
        {
            if (kv.Value.ChassisVisual is { } cv && GodotObject.IsInstanceValid(cv.Root))
            {
                cv.Root.QueueFree();
            }
        }
        _dropVisuals.Clear();
        _lastSafeRingRadius = -1f;
    }

    private void UpdateSafeCircleRing(TerrainField terrain, float safeRadius)
    {
        if (_lastSafeRingRadius >= 0f && MathF.Abs(safeRadius - _lastSafeRingRadius) < 0.15f)
        {
            return;
        }
        _lastSafeRingRadius = safeRadius;

        _safeRingImm.ClearSurfaces();
        _safeRingImm.SurfaceBegin(Mesh.PrimitiveType.Triangles);

        const int segments = 160;
        float halfThick = terrain.MapSize > 2000f ? 2.2f : 1.1f;
        float rInner = MathF.Max(2f, safeRadius - halfThick);
        float rOuter = safeRadius + halfThick;

        for (int i = 0; i < segments; i++)
        {
            float a0 = (i / (float)segments) * MathF.Tau;
            float a1 = ((i + 1) / (float)segments) * MathF.Tau;
            float c0 = MathF.Cos(a0), s0 = MathF.Sin(a0);
            float c1 = MathF.Cos(a1), s1 = MathF.Sin(a1);

            float x0i = c0 * rInner, z0i = s0 * rInner;
            float x0o = c0 * rOuter, z0o = s0 * rOuter;
            float x1i = c1 * rInner, z1i = s1 * rInner;
            float x1o = c1 * rOuter, z1o = s1 * rOuter;

            float y0 = terrain.SampleHeight(c0 * safeRadius, s0 * safeRadius) + 0.42f;
            float y1 = terrain.SampleHeight(c1 * safeRadius, s1 * safeRadius) + 0.42f;

            var p0i = new Vector3(x0i, y0, z0i);
            var p0o = new Vector3(x0o, y0, z0o);
            var p1i = new Vector3(x1i, y1, z1i);
            var p1o = new Vector3(x1o, y1, z1o);

            _safeRingImm.SurfaceAddVertex(p0i);
            _safeRingImm.SurfaceAddVertex(p0o);
            _safeRingImm.SurfaceAddVertex(p1o);

            _safeRingImm.SurfaceAddVertex(p0i);
            _safeRingImm.SurfaceAddVertex(p1o);
            _safeRingImm.SurfaceAddVertex(p1i);
        }

        _safeRingImm.SurfaceEnd();
    }

    private void SyncContenders(IClientArenaSession session, float dt, float alpha, bool hasCam, Vector3 camPos)
    {
        var contenders = session.ViewState.Contenders;
        int localId = session.LocalContenderId;

        for (int i = 0; i < contenders.Count; i++)
        {
            var c = contenders[i];
            if (!c.IsGroundedActive || !session.IsContenderVisible(c.Id))
            {
                if (_contenderVisuals.TryGetValue(c.Id, out var hiddenVis))
                {
                    if (!c.IsGroundedActive)
                    {
                        hiddenVis.Visual.SyncDamageAndHeat(c.Grid, _debris, Vector3.Zero);
                    }
                    hiddenVis.Visual.Root.Visible = false;
                }
                continue;
            }

            if (!_contenderVisuals.TryGetValue(c.Id, out var vis) || vis.Visual.ChassisId != c.Grid.Spec.Id)
            {
                if (vis is not null)
                {
                    vis.Visual.Root.QueueFree();
                }

                var role = c.Id == localId ? VehicleVisualRole.Player : VehicleVisualRole.Rival;
                var instance = VehicleVisualInstance.Create(
                    _assetCache,
                    c.Grid.Spec.Id,
                    role,
                    visualScale: 1f,
                    targetHalfHeight: c.Grid.Spec.HalfHeight);
                instance.SyncMountedGear(c.Grid);
                _actorsGroup.AddChild(instance.Root);
                vis = new ActorVisual { Visual = instance };
                _contenderVisuals[c.Id] = vis;
            }

            vis.Visual.Root.Visible = true;

            var (interpPos, interpRot, interpVel) = session.GetInterpolatedContenderPose(c.Id, alpha);
            Vector3 pos = new Vector3(interpPos.X, interpPos.Y, interpPos.Z);
            Vector3 vel = new Vector3(interpVel.X, interpVel.Y, interpVel.Z);
            var q = new Quaternion(interpRot.X, interpRot.Y, interpRot.Z, interpRot.W);
            vis.Visual.Root.Transform = new Transform3D(new Basis(q), pos);

            float distSq = hasCam ? pos.DistanceSquaredTo(camPos) : 0f;
            bool castShadows = !hasCam || c.Id == localId || distSq <= 120f * 120f;
            bool useStaticLod = hasCam && c.Id != localId && !vis.Visual.HasAnyStrippedCell &&
                (vis.Visual.IsStaticLod ? distSq > 64f * 64f : distSq > 68f * 68f);
            vis.Visual.SetLodState(useStaticLod, castShadows);

            vis.Visual.SyncMountedGear(c.Grid);
            if (!useStaticLod)
            {
                if (!hasCam || c.Id == localId || distSq <= 55f * 55f)
                {
                    vis.RigDtAccum = 0f;
                    vis.RigSkipFrames = 0;
                    if (c.Grid.Spec.IsWalker && session.TrySampleInterpolatedWalkerPose(true, c.Id, alpha, out var walkerSnap))
                    {
                        VehicleRigAnimator.Update(vis.Visual, c, vel, vis.Visual.Root.Basis, dt, in walkerSnap);
                    }
                    else
                    {
                        VehicleRigAnimator.Update(vis.Visual, c, vel, vis.Visual.Root.Basis, dt);
                    }
                }
                else
                {
                    vis.RigDtAccum += dt;
                    vis.RigSkipFrames++;
                    if (vis.RigSkipFrames >= 2)
                    {
                        if (c.Grid.Spec.IsWalker && session.TrySampleInterpolatedWalkerPose(true, c.Id, alpha, out var walkerSnap))
                        {
                            VehicleRigAnimator.Update(vis.Visual, c, vel, vis.Visual.Root.Basis, vis.RigDtAccum, in walkerSnap);
                        }
                        else
                        {
                            VehicleRigAnimator.Update(vis.Visual, c, vel, vis.Visual.Root.Basis, vis.RigDtAccum);
                        }
                        vis.RigDtAccum = 0f;
                        vis.RigSkipFrames = 0;
                    }
                }
            }
            vis.Visual.SyncDamageAndHeat(c.Grid, _debris, vel);
            vis.Visual.SubmitToPool(_partPool);
        }
    }

    private void SyncSpectators(IClientArenaSession session, float elapsedSeconds, float dt, float alpha, bool hasCam, Vector3 camPos)
    {
        var specs = session.ViewState.Spectators.Spectators;

        for (int i = 0; i < specs.Count; i++)
        {
            var s = specs[i];
            if (!s.Alive || !session.IsSpectatorVisible(s.Id))
            {
                if (_spectatorVisuals.TryGetValue(s.Id, out var hiddenVis))
                {
                    if (!s.Alive)
                    {
                        hiddenVis.Visual.SyncDamageAndHeat(s.Grid, _debris, Vector3.Zero);
                    }
                    hiddenVis.Visual.Root.Visible = false;
                }
                continue;
            }

            if (!_spectatorVisuals.TryGetValue(s.Id, out var vis))
            {
                var role = s.Tier switch
                {
                    SpectatorTier.Tourist => VehicleVisualRole.SpectatorTourist,
                    SpectatorTier.Patron => VehicleVisualRole.SpectatorPatron,
                    _ => VehicleVisualRole.SpectatorExemplar
                };
                var instance = VehicleVisualInstance.Create(
                    _assetCache,
                    s.Grid.Spec.Id,
                    role,
                    visualScale: 1f,
                    targetHalfHeight: s.Grid.Spec.HalfHeight);
                instance.SyncMountedGear(s.Grid);
                _actorsGroup.AddChild(instance.Root);
                vis = CreateSpectatorVisualWrapper(instance);
                _spectatorVisuals[s.Id] = vis;
            }

            vis.Visual.Root.Visible = true;
            var (interpPos, interpRot, interpVel) = session.GetInterpolatedSpectatorPose(s.Id, alpha);
            Vector3 specPos = new Vector3(interpPos.X, interpPos.Y, interpPos.Z);
            Vector3 vel = new Vector3(interpVel.X, interpVel.Y, interpVel.Z);
            var q = new Quaternion(interpRot.X, interpRot.Y, interpRot.Z, interpRot.W);
            vis.Visual.Root.Transform = new Transform3D(new Basis(q), specPos);

            vis.Visual.SyncDamageAndHeat(s.Grid, _debris, vel);

            bool useStaticLod = false;
            bool castShadows = true;
            if (hasCam)
            {
                float distSq = specPos.DistanceSquaredTo(camPos);
                castShadows = distSq <= 120f * 120f;
                if (!vis.Visual.HasAnyStrippedCell)
                {
                    useStaticLod = vis.Visual.IsStaticLod ? distSq > 50f * 50f : distSq > 55f * 55f;
                }
            }
            vis.Visual.SetLodState(useStaticLod, castShadows);

            ContenderState? target = s.TargetContenderId.HasValue &&
                                    s.TargetContenderId.Value >= 0 &&
                                    s.TargetContenderId.Value < session.ViewState.Contenders.Count
                ? session.ViewState.Contenders[s.TargetContenderId.Value]
                : null;

            if (!useStaticLod)
            {
                float aimYawWorld = s.Yaw;
                float aimPitchDeg = 0f;
                if (s.Stance != SpectatorStance.Neutral && target is { Alive: true } &&
                    (target.Id == session.LocalContenderId || session.IsContenderVisible(target.Id)))
                {
                    float tdx = target.X - s.X;
                    float tdz = target.Z - s.Z;
                    if (tdx * tdx + tdz * tdz > 0.01f)
                    {
                        aimYawWorld = MathF.Atan2(tdx, tdz);
                        float horiz = MathF.Sqrt(tdx * tdx + tdz * tdz);
                        float eyeY = MatchRules.GetObserverEyeY(s.Y, s.Grid.Spec);
                        float targetY = MatchRules.GetTargetAimY(target.Y, target.Grid.Spec);
                        aimPitchDeg = Mathf.RadToDeg(MathF.Atan2(targetY - eyeY, horiz));
                    }
                }

                var rigInput = new VehicleRigDriveInput(
                    Velocity: vel,
                    Yaw: s.Yaw,
                    AimYawWorld: aimYawWorld,
                    AimPitchDeg: aimPitchDeg,
                    SteerCmd: 0f,
                    ThrottleCmd: vel.Length() > 0.5f ? 0.6f : 0f,
                    VerticalThrottleCmd: 0f,
                    EngineThermalPerf: s.Grid.ComputeEngineThermalPerformance(),
                    DeltaTime: dt,
                    IsGrounded: !s.Grid.Spec.IsVtol);

                vis.Visual.SyncMountedGear(s.Grid);
                if (s.Grid.Spec.IsWalker && session.TrySampleInterpolatedWalkerPose(false, s.Id, alpha, out var walkerSnap))
                {
                    VehicleRigAnimator.Update(vis.Visual, in rigInput, vis.Visual.Root.Basis, in walkerSnap);
                }
                else
                {
                    VehicleRigAnimator.Update(vis.Visual, in rigInput, vis.Visual.Root.Basis);
                }
            }

            vis.Visual.SubmitToPool(_partPool);

            // Status halo
            if (vis.HaloMat is not null && vis.HaloMesh is not null &&
                (vis.LastHaloStance != s.Stance || s.Stance == SpectatorStance.Provoked))
            {
                vis.LastHaloStance = s.Stance;
                if (s.Stance == SpectatorStance.Neutral)
                {
                    vis.HaloMat.AlbedoColor = new Color(0.88f, 0.65f, 0.25f, 0.45f);
                    vis.HaloMat.Emission = new Color(0.88f, 0.65f, 0.25f);
                    vis.HaloMat.EmissionEnergyMultiplier = 0.6f;
                }
                else if (s.Stance == SpectatorStance.Cleared)
                {
                    vis.HaloMat.AlbedoColor = new Color(1.8f, 0.32f, 0.24f, 0.9f);
                    vis.HaloMat.Emission = new Color(1.0f, 0.2f, 0.15f);
                    vis.HaloMat.EmissionEnergyMultiplier = 2.0f;
                }
                else
                {
                    float pulse = 1.6f + 1.2f * MathF.Sin(elapsedSeconds * 10f);
                    vis.HaloMat.AlbedoColor = new Color(pulse, 0.14f, 0.12f, 0.95f);
                    vis.HaloMat.Emission = new Color(1.0f, 0.08f, 0.08f);
                    vis.HaloMat.EmissionEnergyMultiplier = pulse;
                }
            }
        }
    }

    private ActorVisual CreateSpectatorVisualWrapper(VehicleVisualInstance instance)
    {
        float haloY = MathF.Max(2.4f, instance.ComputeMountedMaxY() + 1.15f);
        var haloMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            EmissionEnabled = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };
        var halo = new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = 2.4f, BottomRadius = 2.4f, Height = 0.1f, RadialSegments = 16 },
            MaterialOverride = haloMat,
            Position = new Vector3(0f, haloY, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        instance.Root.AddChild(halo);

        return new ActorVisual
        {
            Visual = instance,
            HaloMesh = halo,
            HaloMat = haloMat
        };
    }

    private void SyncGroundDrops(MatchState state, float elapsedSeconds, bool hasCam, Vector3 camPos)
    {
        int discCount = 0;
        int pillarCount = 0;

        for (int i = 0; i < state.GroundDrops.Count; i++)
        {
            var d = state.GroundDrops[i];
            if (d.PickedUp)
            {
                if (_dropVisuals.TryGetValue(d.Id, out var pickedEntry))
                {
                    if (pickedEntry.ChassisVisual is { } cv && GodotObject.IsInstanceValid(cv.Root))
                    {
                        cv.Root.GetParent()?.RemoveChild(cv.Root);
                        cv.Root.QueueFree();
                    }
                    _dropVisuals.Remove(d.Id);
                }
                continue;
            }

            if (!_dropVisuals.TryGetValue(d.Id, out var entry))
            {
                state.Terrain.MapWorldToTile(d.X, d.Z, out int tx, out int tz);
                float baseY = state.Terrain.SampleHeight(d.X, d.Z);
                if (d.Module is { } mod)
                {
                    if (mod.Procedural is { } proc)
                    {
                        VehicleVisualInstance.BuildModularWeaponAssembly(
                            _assetCache,
                            proc.Assembly,
                            out var modParts,
                            out _,
                            out _,
                            out float minY);
                        float sc = proc.Assembly.VisualScale * 1.45f;
                        entry = new DropVisualEntry
                        {
                            IsModule = true,
                            IsImperial = mod.IsImperial,
                            ModularParts = modParts,
                            ManufacturerRoleIndex = 10f + (float)proc.Manufacturer,
                            DropBeaconColor = ResolveManufacturerBeaconColor(proc.Manufacturer),
                            GearScale = Vector3.One * sc,
                            GearYOffset = -minY * sc + 0.35f,
                            BaseY = baseY,
                            TileX = tx,
                            TileZ = tz,
                            TileVersion = state.Terrain.TileVersions[tx, tz]
                        };
                    }
                    else
                    {
                        VehicleVisualInstance.ResolveDropGearVisual(_assetCache, mod, out ArrayMesh gMesh, out Vector3 gScale, out float gYOff);
                        entry = new DropVisualEntry
                        {
                            IsModule = true,
                            IsImperial = mod.IsImperial,
                            GearMesh = gMesh,
                            DropBeaconColor = mod.IsImperial ? TouristGold * 2.2f : OlivePaint * 1.5f,
                            GearScale = gScale * 1.45f,
                            GearYOffset = gYOff * 1.45f + 0.35f,
                            BaseY = baseY,
                            TileX = tx,
                            TileZ = tz,
                            TileVersion = state.Terrain.TileVersions[tx, tz]
                        };
                    }
                }
                else
                {
                    var spec = d.Chassis!;
                    var vis = VehicleVisualInstance.Create(
                        _assetCache,
                        spec.Id,
                        VehicleVisualRole.SalvageDrop,
                        visualScale: 0.72f);
                    vis.Root.Position = new Vector3(d.X, baseY + spec.HalfHeight * 0.72f, d.Z);
                    _actorsGroup.AddChild(vis.Root);
                    entry = new DropVisualEntry
                    {
                        IsModule = false,
                        ChassisVisual = vis,
                        BaseY = baseY,
                        TileX = tx,
                        TileZ = tz,
                        TileVersion = state.Terrain.TileVersions[tx, tz]
                    };
                }
                _dropVisuals[d.Id] = entry;
            }
            else
            {
                int ver = state.Terrain.TileVersions[entry.TileX, entry.TileZ];
                if (ver != entry.TileVersion)
                {
                    entry.TileVersion = ver;
                    entry.BaseY = state.Terrain.SampleHeight(d.X, d.Z);
                    if (entry.ChassisVisual is { } cv)
                    {
                        cv.Root.Position = new Vector3(d.X, entry.BaseY + d.Chassis!.HalfHeight * 0.72f, d.Z);
                    }
                }
            }

            float distSq = hasCam ? new Vector3(d.X, entry.BaseY, d.Z).DistanceSquaredTo(camPos) : 0f;
            if (entry.IsModule)
            {
                if (hasCam && distSq > 240f * 240f)
                {
                    continue;
                }

                float bob = MathF.Sin(elapsedSeconds * 2.5f + d.Id) * 0.12f;
                float yaw = elapsedSeconds * 0.9f + d.Id;

                var gearXf = new Transform3D(
                    new Basis(Vector3.Up, yaw) * Basis.FromScale(entry.GearScale),
                    new Vector3(d.X, entry.BaseY + bob + entry.GearYOffset, d.Z));
                if (entry.ModularParts is { } modParts)
                {
                    Color custom = new(0f, 0f, entry.ManufacturerRoleIndex, 1f);
                    for (int p = 0; p < modParts.Length; p++)
                    {
                        Transform3D partXf = gearXf * modParts[p].LocalToGearPivot;
                        _partPool.Submit(modParts[p].Mesh, in partXf, in custom, wantsShadow: false);
                    }
                }
                else if (entry.GearMesh is not null)
                {
                    _partPool.Submit(entry.GearMesh, in gearXf, new Color(0f, 0f, 5f, 1f), wantsShadow: false);
                }

                if (discCount < _dropDiscMm.InstanceCount)
                {
                    _dropDiscMm.SetInstanceTransform(discCount, new Transform3D(Basis.Identity, new Vector3(d.X, entry.BaseY + bob + 0.08f, d.Z)));
                    Color beaconLin = entry.DropBeaconColor.SrgbToLinear();
                    float boost = entry.IsImperial ? 2.2f : 1.35f;
                    Color dCol = new(beaconLin.R * boost, beaconLin.G * boost, beaconLin.B * boost, entry.IsImperial ? 0.82f : 0.72f);
                    _dropDiscMm.SetInstanceCustomData(discCount, dCol);
                    discCount++;
                }

                if (entry.IsImperial && pillarCount < _dropPillarMm.InstanceCount)
                {
                    _dropPillarMm.SetInstanceTransform(pillarCount, new Transform3D(Basis.Identity, new Vector3(d.X, entry.BaseY + bob + 2.9f, d.Z)));
                    pillarCount++;
                }
            }
            else if (entry.ChassisVisual is { } cv)
            {
                bool useFarLod = false;
                bool castShadows = true;
                if (hasCam)
                {
                    useFarLod = cv.IsStaticLod ? distSq > 50f * 50f : distSq > 55f * 55f;
                    castShadows = distSq <= 120f * 120f;
                }
                cv.SetLodState(useFarLod, castShadows);
                cv.SubmitToPool(_partPool);

                if (discCount < _dropDiscMm.InstanceCount)
                {
                    _dropDiscMm.SetInstanceTransform(discCount, new Transform3D(Basis.FromScale(new Vector3(2.4f, 1f, 2.4f)), new Vector3(d.X, entry.BaseY + 0.06f, d.Z)));
                    Color cyanLin = CyanSalvage.SrgbToLinear();
                    _dropDiscMm.SetInstanceCustomData(discCount, new Color(cyanLin.R * 1.8f, cyanLin.G * 1.8f, cyanLin.B * 1.8f, 0.65f));
                    discCount++;
                }
            }
        }

        _dropDiscMm.VisibleInstanceCount = discCount;
        _dropDiscMmi.Visible = discCount > 0;
        _dropPillarMm.VisibleInstanceCount = pillarCount;
        _dropPillarMmi.Visible = pillarCount > 0;
    }

    private void SyncOrbitalPods(IClientArenaSession session, float alpha, bool hasCam, Vector3 camPos)
    {
        var pods = session.ActivePods;
        if (pods.Count == 0)
        {
            return;
        }

        var podTpl = _assetCache.GetOrLoadDropPod();
        int localId = session.LocalContenderId;

        for (int i = 0; i < pods.Count; i++)
        {
            var pod = pods[i];
            if (pod.Phase == OrbitalPodPhase.Popped)
            {
                continue;
            }

            Vector3 pos = new Vector3(
                Mathf.Lerp(pod.PrevX, pod.X, alpha),
                Mathf.Lerp(pod.PrevY, pod.Y, alpha),
                Mathf.Lerp(pod.PrevZ, pod.Z, alpha));

            var qPrev = new Quaternion(pod.PrevRotX, pod.PrevRotY, pod.PrevRotZ, pod.PrevRotW).Normalized();
            var qCurr = new Quaternion(pod.CurrRotX, pod.CurrRotY, pod.CurrRotZ, pod.CurrRotW).Normalized();
            Quaternion q = qPrev.Slerp(qCurr, alpha);

            Transform3D podXf = BuildPodTransform(pos, q, pod.VelX, pod.VelZ, pod.PodKind);
            float roleIdx = ResolvePodRoleIndex(pod.PodKind, pod.ContenderId, localId, pod.WaveIndex, pod.Module?.IsImperial == true);
            float heat = pod.Phase == OrbitalPodPhase.RetroBurn
                ? 0.28f
                : Math.Clamp(pod.HeatGlow * 0.16f, 0f, 0.18f);
            float scorch = Math.Clamp(pod.Scorch * 0.7f, 0f, 0.55f);
            Color custom = new(scorch, heat, roleIdx, 1f);

            bool wantsShadow = !hasCam || pos.DistanceSquaredTo(camPos) <= 160f * 160f;
            _partPool.Submit(podTpl.CoreMesh, in podXf, in custom, wantsShadow);

            for (int p = 0; p < 4; p++)
            {
                Transform3D petalXf = podXf * podTpl.PetalLocalTransforms[p];
                _partPool.Submit(podTpl.PetalMesh, in petalXf, in custom, wantsShadow: false);
            }
        }
    }

    private static Transform3D BuildPodTransform(
        Vector3 pos,
        Quaternion baseRot,
        float velX,
        float velZ,
        OrbitalPodKind podKind)
    {
        Basis basis = new(baseRot);
        float horizSpeed = MathF.Sqrt(velX * velX + velZ * velZ);
        if (horizSpeed > 0.5f)
        {
            Vector3 horizDir = new Vector3(velX / horizSpeed, 0f, velZ / horizSpeed);
            Vector3 tiltAxis = Vector3.Up.Cross(horizDir);
            if (tiltAxis.LengthSquared() > 1e-4f)
            {
                float tiltRad = Math.Clamp(horizSpeed * 0.0085f, 0f, Mathf.DegToRad(14f));
                basis = new Basis(tiltAxis.Normalized(), tiltRad) * basis;
            }
        }
        float scale = podKind == OrbitalPodKind.Contender ? 1.0f : 0.72f;
        if (MathF.Abs(scale - 1.0f) > 1e-3f)
        {
            basis *= Basis.FromScale(Vector3.One * scale);
        }
        return new Transform3D(basis, pos);
    }

    private static float ResolvePodRoleIndex(
        OrbitalPodKind podKind,
        int contenderId,
        int localId,
        int waveIndex,
        bool isImperialGear)
    {
        if (podKind == OrbitalPodKind.Contender)
        {
            return contenderId == localId ? 0f : 1f;
        }
        return (waveIndex > 0 || isImperialGear) ? 2f : 5f;
    }

    private void ConsumeDropPodEvents(
        IClientArenaSession session,
        IReadOnlyList<ISimEvent> events,
        Vector3 camPos,
        bool hasCam)
    {
        var state = session.ViewState;
        int localId = session.LocalContenderId;
        VehicleAssetCache.DropPodTemplate? podTpl = null;

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not DropPodEvent dpe)
            {
                continue;
            }
            if (dpe.EventId <= _lastPodEventId)
            {
                continue;
            }
            _lastPodEventId = dpe.EventId;

            if ((DropPodEventKind)dpe.Kind != DropPodEventKind.PodTouchdownBlowPetals)
            {
                continue;
            }

            bool isContender = dpe.PodKind == (byte)OrbitalPodKind.Contender;
            bool isLocal = isContender && dpe.ContenderId == localId;
            if (isContender && !isLocal && !session.IsContenderVisible(dpe.ContenderId))
            {
                continue;
            }

            Vector3 pos = new(dpe.X, dpe.Y, dpe.Z);
            if (!isLocal && hasCam && pos.DistanceSquaredTo(camPos) > 420f * 420f)
            {
                continue;
            }

            Vector3 normal = new(dpe.NormalX, dpe.NormalY, dpe.NormalZ);
            if (normal.LengthSquared() < 1e-4f) normal = Vector3.Up;
            normal = normal.Normalized();

            podTpl ??= _assetCache.GetOrLoadDropPod();
            float yaw = isContender && dpe.ContenderId >= 0 && dpe.ContenderId < state.Contenders.Count
                ? state.Contenders[dpe.ContenderId].Yaw
                : (dpe.PodId * 1.17f);
            Quaternion q = Quaternion.FromEuler(new Vector3(0f, yaw, 0f));
            Transform3D podXf = BuildPodTransform(pos, q, 0f, 0f, (OrbitalPodKind)dpe.PodKind);

            bool isImperial = dpe.WaveIndex > 0
                || (dpe.ModuleId is not null && Catalog.ModulesById.TryGetValue(dpe.ModuleId, out var ms) && ms.IsImperial);
            float roleIdx = ResolvePodRoleIndex((OrbitalPodKind)dpe.PodKind, dpe.ContenderId, localId, dpe.WaveIndex, isImperial);

            Vector3 blastOrigin = pos + normal * (isContender ? 1.4f : 1.0f);
            float impulseScale = isContender ? 1.15f : 1.65f;
            float petalLife = isContender ? 8.0f : 4.5f;

            for (int p = 0; p < 4; p++)
            {
                Transform3D petalXf = podXf * podTpl.PetalLocalTransforms[p];
                _debris.SpawnDetachedPart(
                    podTpl.PetalMesh,
                    petalXf,
                    blastOrigin,
                    Vector3.Zero,
                    roleIdx,
                    impulseScale: impulseScale,
                    applyScorch: true,
                    lifetime: petalLife);
            }

            // Touchdown retro shockwave ring (fireball & radial dust handled by VolumetricEmitterPool + GpuSparksSystem)
            Vector3 upRef = MathF.Abs(normal.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
            Vector3 right = upRef.Cross(normal).Normalized();
            Vector3 fwd = normal.Cross(right).Normalized();
            Basis ringBasis = new(right, normal, fwd);
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.Ring,
                Position = pos + normal * 0.22f,
                Velocity = Vector3.Zero,
                BaseRotation = ringBasis,
                StartScale = new Vector3(1.4f, 1.0f, 1.4f),
                EndScale = new Vector3(isContender ? 11.5f : 6.8f, 0.5f, isContender ? 11.5f : 6.8f),
                ColorStart = new Color(3.4f, 1.85f, 0.55f, 0.94f),
                ColorEnd = new Color(1.1f, 0.45f, 0.16f, 0.0f),
                Age = 0f,
                Lifetime = isContender ? 0.42f : 0.30f
            });
        }
    }

    private void SyncTracerBeams(MatchState state)
    {
        int beamIdx = 0;
        var tracers = state.Tracers;
        for (int i = 0; i < tracers.Count; i++)
        {
            var t = tracers[i];
            Vector3 start = new(t.StartX, t.StartY, t.StartZ);
            Vector3 end = new(t.EndX, t.EndY, t.EndZ);
            if (start.DistanceSquaredTo(end) < 0.01f)
            {
                continue;
            }

            switch (t.WeaponClass)
            {
                case WeaponVisualClass.KineticLight:
                {
                    bool isPd = string.Equals(t.WeaponId, "pd_flak", StringComparison.Ordinal);
                    Color col = isPd
                        ? new Color(3.2f, 1.55f, 0.42f, 0.94f)
                        : new Color(3.0f, 2.55f, 1.25f, 0.92f);
                    SubmitCapsuleBeam(ref beamIdx, start, end, isPd ? 0.075f : 0.055f, col, coreSharpness: 3.0f, coreRadiusFrac: 0.36f, tailFade: 1.0f);
                    break;
                }

                case WeaponVisualClass.Autocannon:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.14f, new Color(3.4f, 1.35f, 0.28f, 0.96f), coreSharpness: 2.8f, coreRadiusFrac: 0.36f, tailFade: 1.0f);
                    break;

                case WeaponVisualClass.Explosive:
                {
                    bool isRecoilless = string.Equals(t.WeaponId, "recoilless", StringComparison.Ordinal);
                    SubmitCapsuleBeam(ref beamIdx, start, end, isRecoilless ? 0.17f : 0.10f, new Color(3.6f, 1.45f, 0.32f, 0.96f), coreSharpness: 2.6f, coreRadiusFrac: 0.34f, tailFade: 1.0f);
                    break;
                }

                case WeaponVisualClass.ThermalBeam:
                {
                    bool isLance = string.Equals(t.WeaponId, "gilded_lance", StringComparison.Ordinal);
                    float outerR = isLance ? 0.24f : 0.15f;
                    Color beamCol = isLance
                        ? new Color(3.4f, 2.35f, 0.55f, 0.96f)
                        : new Color(0.55f, 2.80f, 3.60f, 0.96f);
                    SubmitCapsuleBeam(ref beamIdx, start, end, outerR, beamCol, coreSharpness: 3.2f, coreRadiusFrac: 0.38f, tailFade: 0.0f, pulsePhase: 12f);
                    break;
                }

                case WeaponVisualClass.GaussRail:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.22f, new Color(0.42f, 2.45f, 3.80f, 0.98f), coreSharpness: 3.6f, coreRadiusFrac: 0.34f, tailFade: 0.0f, pulsePhase: 18f);
                    break;

                case WeaponVisualClass.PlasmaPpc:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.25f, new Color(0.28f, 2.85f, 3.40f, 0.96f), coreSharpness: 2.6f, coreRadiusFrac: 0.40f, tailFade: 0.0f, pulsePhase: 14f);
                    break;

                case WeaponVisualClass.RocketSalvo:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.16f, new Color(3.6f, 1.65f, 0.38f, 0.94f), coreSharpness: 2.6f, coreRadiusFrac: 0.36f, tailFade: 1.0f);
                    break;

                case WeaponVisualClass.SwarmSmart:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.12f, new Color(1.65f, 3.20f, 0.58f, 0.95f), coreSharpness: 2.8f, coreRadiusFrac: 0.36f, tailFade: 1.0f);
                    break;
            }
        }

        for (int i = 0; i < _mirrorBeams.Count; i++)
        {
            var b = _mirrorBeams[i];
            SubmitCapsuleBeam(ref beamIdx, b.Start, b.End, b.Radius, b.HdrTint, b.CoreSharpness, b.CoreRadiusFrac, b.TailFade);
        }

        _activeBeamCount = beamIdx;
        _vfxBeamMm.VisibleInstanceCount = beamIdx;
        _vfxBeamMmi.Visible = beamIdx > 0;
    }

    private void UpdateExplosiveRingsAndCores(IReadOnlyList<ISimEvent> events, float stepDt)
    {
        for (int i = _transientVfx.Count - 1; i >= 0; i--)
        {
            TransientVfx v = _transientVfx[i];
            v.Age += stepDt;
            if (v.Age >= v.Lifetime)
            {
                _transientVfx.RemoveAt(i);
                continue;
            }
            v.Position += v.Velocity * stepDt;
            _transientVfx[i] = v;
        }

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not HitImpactEvent ev)
            {
                continue;
            }
            var wClass = (WeaponVisualClass)ev.WeaponClass;
            if (ev.IsAirburst || wClass is not (WeaponVisualClass.Explosive or WeaponVisualClass.RocketSalvo or WeaponVisualClass.PlasmaPpc or WeaponVisualClass.SwarmSmart))
            {
                continue;
            }

            Vector3 pos = new(ev.HitX, ev.HitY, ev.HitZ);
            Vector3 normal = new(ev.NormalX, ev.NormalY, ev.NormalZ);
            if (normal.LengthSquared() < 1e-4f) normal = Vector3.Up;
            normal = normal.Normalized();

            bool isRecoilless = string.Equals(ev.WeaponId, "recoilless", StringComparison.Ordinal);
            float ringSize = isRecoilless || wClass == WeaponVisualClass.RocketSalvo ? 6.2f : 3.4f;
            Color coreStart = wClass switch
            {
                WeaponVisualClass.PlasmaPpc => new Color(0.35f, 3.2f, 3.6f, 0.92f),
                WeaponVisualClass.SwarmSmart => new Color(1.9f, 3.2f, 0.6f, 0.90f),
                _ => new Color(3.6f, 2.0f, 0.55f, 0.92f)
            };
            Color coreEnd = wClass switch
            {
                WeaponVisualClass.PlasmaPpc => new Color(0.10f, 0.55f, 0.85f, 0f),
                WeaponVisualClass.SwarmSmart => new Color(0.55f, 0.25f, 0.85f, 0f),
                _ => new Color(0.85f, 0.28f, 0.08f, 0f)
            };

            Vector3 upRef = MathF.Abs(normal.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
            Vector3 right = upRef.Cross(normal).Normalized();
            Vector3 fwd = normal.Cross(right).Normalized();
            Basis ringBasis = new(right, normal, fwd);
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.Ring,
                Position = pos + normal * 0.18f,
                Velocity = Vector3.Zero,
                BaseRotation = ringBasis,
                StartScale = new Vector3(0.7f, 1.0f, 0.7f),
                EndScale = new Vector3(ringSize, 0.4f, ringSize),
                ColorStart = coreStart,
                ColorEnd = coreEnd,
                Age = 0f,
                Lifetime = isRecoilless ? 0.32f : 0.24f
            });
        }

        int sphereIdx = 0;
        int ringIdx = 0;
        for (int i = 0; i < _mirrorSpheres.Count && sphereIdx < MaxVfxSpheres; i++)
        {
            _vfxSphereMm.SetInstanceTransform(sphereIdx, _mirrorSpheres[i].Xf);
            _vfxSphereMm.SetInstanceCustomData(sphereIdx, _mirrorSpheres[i].Col);
            sphereIdx++;
        }
        for (int i = 0; i < _mirrorRings.Count && ringIdx < MaxVfxRings; i++)
        {
            _vfxRingMm.SetInstanceTransform(ringIdx, _mirrorRings[i].Xf);
            _vfxRingMm.SetInstanceCustomData(ringIdx, _mirrorRings[i].Col);
            ringIdx++;
        }

        for (int i = 0; i < _transientVfx.Count; i++)
        {
            TransientVfx v = _transientVfx[i];
            float frac = Math.Clamp(v.Age / MathF.Max(0.01f, v.Lifetime), 0f, 1f);
            Vector3 sc = v.StartScale.Lerp(v.EndScale, frac);
            Color col = v.ColorStart.Lerp(v.ColorEnd, frac);
            Transform3D xf = new(v.BaseRotation * Basis.FromScale(sc), v.Position);

            if (v.Shape == VfxShape.Sphere && sphereIdx < MaxVfxSpheres)
            {
                _vfxSphereMm.SetInstanceTransform(sphereIdx, xf);
                _vfxSphereMm.SetInstanceCustomData(sphereIdx, col);
                sphereIdx++;
            }
            else if (v.Shape == VfxShape.Ring && ringIdx < MaxVfxRings)
            {
                _vfxRingMm.SetInstanceTransform(ringIdx, xf);
                _vfxRingMm.SetInstanceCustomData(ringIdx, col);
                ringIdx++;
            }
        }

        _vfxSphereMm.VisibleInstanceCount = sphereIdx;
        _vfxSphereMmi.Visible = sphereIdx > 0;
        _vfxRingMm.VisibleInstanceCount = ringIdx;
        _vfxRingMmi.Visible = ringIdx > 0;
    }

    private void EmitContinuousActorParticles(
        IClientArenaSession session,
        bool hasCam,
        Vector3 camPos,
        Func<float, float, Color> sampleGroundTint)
    {
        var state = session.ViewState;
        var contenders = state.Contenders;
        for (int i = 0; i < contenders.Count; i++)
        {
            var c = contenders[i];
            if (!c.IsGroundedActive || !session.IsContenderVisible(c.Id))
            {
                continue;
            }

            Vector3 pos = _contenderVisuals.TryGetValue(c.Id, out var av)
                ? av.Visual.Root.GlobalPosition
                : new Vector3(c.X, c.Y, c.Z);
            if (hasCam && pos.DistanceSquaredTo(camPos) > 125f * 125f)
            {
                continue;
            }

            var key = (true, c.Id);
            float coreHpRatio = c.Grid.MaxCoreHp > 0f ? c.Grid.CoreHp / c.Grid.MaxCoreHp : 1f;
            float thermalRatio = c.MaxThermalRatio > 0f ? c.MaxThermalRatio : c.Grid.ComputeMaxThermalRatio();

            if ((c.Grid.Spec.Mobility == MobilityKind.Wheeled || c.Grid.Spec.Mobility == MobilityKind.Tracked) &&
                c.Speed > 8.5f)
            {
                float nextDust = _tireDustNextTime.GetValueOrDefault(key);
                if (_vfxClock >= nextDust)
                {
                    _tireDustNextTime[key] = _vfxClock + 0.09f; // ~11 Hz
                    float sinY = MathF.Sin(c.Yaw);
                    float cosY = MathF.Cos(c.Yaw);
                    Vector3 rearPos = pos - new Vector3(sinY, 0f, cosY) * (c.Grid.Spec.HalfLength * 0.72f);
                    rearPos.Y = state.Terrain.SampleHeight(rearPos.X, rearPos.Z) + 0.12f;
                    Vector3 vel = new(c.VelX, 0f, c.VelZ);
                    _particles.EmitTireDust(
                        rearPos,
                        vel,
                        sampleGroundTint(rearPos.X, rearPos.Z),
                        Math.Clamp(c.Speed / 16f, 0.7f, 1.35f),
                        camPos,
                        hasCam);
                }
            }

            if (thermalRatio >= 0.85f)
            {
                float nextVent = _thermalVentNextTime.GetValueOrDefault(key);
                if (_vfxClock >= nextVent)
                {
                    _thermalVentNextTime[key] = _vfxClock + 0.13f; // ~7.7 Hz
                    Vector3 ventPos = ResolveHotAnchorWorld(av?.Visual, c.Grid, pos, c.Grid.Spec.HalfHeight);
                    _particles.EmitThermalVent(ventPos, thermalRatio, camPos, hasCam);
                }
            }

            if (coreHpRatio < 0.35f)
            {
                float nextSmoke = _damageSmokeNextTime.GetValueOrDefault(key);
                if (_vfxClock >= nextSmoke)
                {
                    _damageSmokeNextTime[key] = _vfxClock + 0.13f; // ~7.7 Hz
                    Vector3 dmgPos = pos + new Vector3(0f, c.Grid.Spec.HalfHeight * 0.6f, 0f);
                    _particles.EmitDamageSmokeAndFire(dmgPos, coreHpRatio, camPos, hasCam);
                }
            }
        }

        var specs = state.Spectators.Spectators;
        for (int i = 0; i < specs.Count; i++)
        {
            var s = specs[i];
            if (!s.Alive || !session.IsSpectatorVisible(s.Id))
            {
                continue;
            }

            Vector3 pos = _spectatorVisuals.TryGetValue(s.Id, out var av)
                ? av.Visual.Root.GlobalPosition
                : new Vector3(s.X, s.Y, s.Z);
            if (hasCam && pos.DistanceSquaredTo(camPos) > 125f * 125f)
            {
                continue;
            }

            var key = (false, s.Id);
            float coreHpRatio = s.Grid.MaxCoreHp > 0f ? s.Grid.CoreHp / s.Grid.MaxCoreHp : 1f;
            float thermalRatio = s.Grid.ComputeMaxThermalRatio();

            if (thermalRatio >= 0.85f)
            {
                float nextVent = _thermalVentNextTime.GetValueOrDefault(key);
                if (_vfxClock >= nextVent)
                {
                    _thermalVentNextTime[key] = _vfxClock + 0.11f;
                    Vector3 ventPos = ResolveHotAnchorWorld(av?.Visual, s.Grid, pos, s.Grid.Spec.HalfHeight);
                    _particles.EmitThermalVent(ventPos, thermalRatio, camPos, hasCam);
                }
            }

            if (coreHpRatio < 0.35f)
            {
                float nextSmoke = _damageSmokeNextTime.GetValueOrDefault(key);
                if (_vfxClock >= nextSmoke)
                {
                    _damageSmokeNextTime[key] = _vfxClock + 0.11f;
                    Vector3 dmgPos = pos + new Vector3(0f, s.Grid.Spec.HalfHeight * 0.6f, 0f);
                    _particles.EmitDamageSmokeAndFire(dmgPos, coreHpRatio, camPos, hasCam);
                }
            }
        }

        var pods = session.ActivePods;
        int localId = session.LocalContenderId;
        for (int i = 0; i < pods.Count; i++)
        {
            var pod = pods[i];
            if (pod.Phase == OrbitalPodPhase.Popped)
            {
                continue;
            }
            bool isContender = pod.PodKind == OrbitalPodKind.Contender;
            bool isLocal = isContender && pod.ContenderId == localId;
            Vector3 podPos = new(pod.X, pod.Y, pod.Z);
            if (pod.Phase == OrbitalPodPhase.RetroBurn)
            {
                float nextBurn = _podRetroNextTime.GetValueOrDefault(pod.PodId);
                if (_vfxClock >= nextBurn)
                {
                    _podRetroNextTime[pod.PodId] = _vfxClock + (isLocal ? 0.045f : 0.065f);
                    _particles.EmitPodRetroBurn(
                        podPos,
                        pod.LastAgl,
                        sampleGroundTint(pod.X, pod.Z),
                        isContender,
                        isLocal,
                        camPos,
                        hasCam);
                }
            }
            else if (pod.HeatGlow > 0.12f)
            {
                float nextStreak = _podStreakNextTime.GetValueOrDefault(pod.PodId);
                if (_vfxClock >= nextStreak)
                {
                    _podStreakNextTime[pod.PodId] = _vfxClock + 0.085f;
                    Vector3 podVel = new(pod.VelX, pod.VelY, pod.VelZ);
                    _particles.EmitPodReentryStreak(podPos, podVel, pod.HeatGlow, isContender, camPos, hasCam);
                }
            }
        }
    }

    private static Vector3 ResolveHotAnchorWorld(VehicleVisualInstance? vis, ChassisGrid grid, Vector3 fallbackPos, float halfHeight)
    {
        if (vis is not null && !vis.IsStaticLod)
        {
            var hps = grid.Spec.Hardpoints;
            for (int i = 0; i < hps.Length; i++)
            {
                if (hps[i].Kind == HardpointKind.Radiator || hps[i].Kind == HardpointKind.Engine)
                {
                    Node3D? anchor = vis.GetHardpointAnchorNode(hps[i].Id);
                    if (anchor is not null && GodotObject.IsInstanceValid(anchor) && anchor.IsInsideTree())
                    {
                        return anchor.GlobalPosition;
                    }
                }
            }
        }
        return fallbackPos + new Vector3(0f, halfHeight * 0.7f, 0f);
    }

    private void SubmitCapsuleBeam(
        ref int beamIdx,
        Vector3 start,
        Vector3 end,
        float outerRadius,
        Color hdrTint,
        float coreSharpness,
        float coreRadiusFrac,
        float tailFade,
        float pulsePhase = 0f)
    {
        if (beamIdx >= MaxVfxBeams)
        {
            return;
        }

        Vector3 delta = end - start;
        float len = delta.Length();
        Vector3 dir = len > 0.01f ? delta / len : Vector3.Forward;
        Vector3 up = MathF.Abs(dir.Dot(Vector3.Up)) > 0.95f ? Vector3.Right : Vector3.Up;
        Basis lookBasis = Basis.LookingAt(dir, up);
        Vector3 mid = (start + end) * 0.5f;
        float r = MathF.Max(0.01f, outerRadius);
        Vector3 scale = new(2f * r, 2f * r, len + 2f * r);

        _vfxBeamMm.SetInstanceTransform(beamIdx, new Transform3D(lookBasis * Basis.FromScale(scale), mid));
        _vfxBeamMm.SetInstanceColor(beamIdx, hdrTint);
        _vfxBeamMm.SetInstanceCustomData(beamIdx, new Color(coreSharpness, coreRadiusFrac, tailFade, pulsePhase));
        beamIdx++;
    }

    private void AddTransient(in TransientVfx vfx)
    {
        if (_transientVfx.Count >= 256)
        {
            _transientVfx.RemoveAt(0);
        }
        _transientVfx.Add(vfx);
    }

    private static Color ResolveManufacturerBeaconColor(ManufacturerId mfg) => mfg switch
    {
        ManufacturerId.ScrapFrontier => new Color(2.1f, 1.35f, 0.40f, 0.82f),
        ManufacturerId.KorrathiIronworks => new Color(2.6f, 1.15f, 0.22f, 0.86f),
        ManufacturerId.AuralianOptics => new Color(0.55f, 2.25f, 2.65f, 0.86f),
        ManufacturerId.VexNineCollective => new Color(1.45f, 2.55f, 0.45f, 0.86f),
        ManufacturerId.ThalassanForge => new Color(0.35f, 1.95f, 2.85f, 0.86f),
        _ => TouristGold * 2.2f
    };

    private static void ClearChildren(Node parent)
    {
        for (int i = parent.GetChildCount() - 1; i >= 0; i--)
        {
            Node ch = parent.GetChild(i);
            parent.RemoveChild(ch);
            ch.QueueFree();
        }
    }
}
