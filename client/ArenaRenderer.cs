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
    private sealed class ActorVisual
    {
        public required VehicleVisualInstance Visual;
        public float RigDtAccum;
        public int RigSkipFrames;
        public float PrevYaw;
        public bool HasPrevYaw;
    }

    private sealed class DropVisualEntry
    {
        public VehicleVisualInstance? ChassisVisual;
        public ArrayMesh? GearMesh;
        public VehicleVisualInstance.ModularWeaponPartBinding[]? ModularParts;
        public float ManufacturerRoleIndex;
        public float DropRoleIndex = 5f;
        public Vector3 GearScale;
        public float GearYOffset;
        public bool IsModule;
        public float BaseY;
        public int TileX;
        public int TileZ;
        public int TileVersion;
        public float FirstSeenAt;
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

    private struct FallingTreeEntry
    {
        public MeshInstance3D MeshInstance;
        public Basis BaseBasis;
        public Vector3 BasePos;
        public Vector3 FallAxis;
        public Vector3 FallDir;
        public float TreeHeightM;
        public float TrunkRadiusM;
        public float Age;
        public bool Active;
        public bool ThumpEmitted;
    }

    private const int MaxFallingTrees = 24;
    private const float TreeFallDuration = 1.15f;
    private const float TreeBounceDuration = 0.23f;
    private const float TreeHoldDuration = 2.00f;
    private const float TreeSinkDuration = 1.00f;
    private const float TreeTotalToppleDuration = TreeFallDuration + TreeBounceDuration + TreeHoldDuration + TreeSinkDuration;
    private static readonly float TreeMaxFallAngleRad = Mathf.DegToRad(86f);
    private static readonly float TreeBounceAngleRad = Mathf.DegToRad(4.5f);

    private const int MaxVfxBeams = 512;
    private const int MaxVfxSpheres = 64;
    private const int MaxVfxRings = 128;
    private const int MaxPodBowShocks = 64;

    private VehicleAssetCache _assetCache = null!;
    private Node3D _staticGroup = null!;
    private Node3D _actorsGroup = null!;
    private MultiMeshPartPool _partPool = null!;
    private PomDecalPool _pomDecals = null!;
    private DebrisSystem _debris = null!;
    private ParticlePool _particles = null!;
    private readonly VolumetricEmitterPool _volumetrics = new();
    private GpuSparksSystem _gpuSparks = null!;
    private FloodlightRenderer _floodlights = null!;
    private CameraDroneRenderer _cameraDrones = null!;
    private MeshInstance3D _safeRingMesh = null!;
    private ImmediateMesh _safeRingImm = null!;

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
    private int _vfxBeamWarmupFrames;
    private int _vfxTransientWarmupFrames;
    private int _podBowShockWarmupFrames;
    private ShaderMaterial _podBowShockMat = null!;
    private MultiMesh _podBowShockMm = null!;
    private MultiMeshInstance3D _podBowShockMmi = null!;
    private readonly List<(Transform3D Xf, Color Custom)> _pendingPodBowShocks = new(MaxPodBowShocks);
    private Vector3 _vfxWarmupPos;
    private bool _hasPrewarmedVfx;

    // Continuous emitter rate limiters (keyed by (IsContender, EntityId))
    private readonly Dictionary<(bool IsContender, int Id), float> _tireDustNextTime = new();
    private readonly Dictionary<(bool IsContender, int Id), float> _waterSplashNextTime = new();
    private readonly Dictionary<(bool IsContender, int Id), float> _thermalVentNextTime = new();
    private readonly Dictionary<(bool IsContender, int Id), float> _damageSmokeNextTime = new();
    private readonly Dictionary<int, float> _podStreakNextTime = new();
    private readonly Dictionary<int, float> _podRetroNextTime = new();
    private readonly Dictionary<int, float> _dropShimmerNextTime = new();
    private long _lastPodEventId;
    private float _vfxClock;
    private float _lastSyncElapsed;
    private float _lastSyncAlpha = 1f;

    private readonly Dictionary<int, ActorVisual> _contenderVisuals = new();
    private readonly Dictionary<int, ActorVisual> _spectatorVisuals = new();
    private readonly Dictionary<int, DropVisualEntry> _dropVisuals = new();
    private readonly Dictionary<int, Vector3> _snappedTracerOrigins = new(32);
    private readonly List<int> _staleTracerOriginIds = new();
    private readonly Func<ShotFiredEvent, Vector3?> _resolveMuzzleDelegate;
    private MatchState? _activeConsumeState;
    private readonly HashSet<int> _seenActiveDropIds = new();
    private readonly List<int> _staleDropIds = new();
    private readonly HashSet<int> _seenActiveSpectatorIds = new();
    private readonly List<int> _staleSpectatorIds = new();

    private ShaderMaterial _safeRingMat = null!;
    private DesertOutpostRenderer _desertOutposts = null!;
    private FoliageRenderer? _foliage;
    private Node3D _fallingTreesGroup = null!;
    private readonly FallingTreeEntry[] _fallingTrees = new FallingTreeEntry[MaxFallingTrees];
    private ArrayMesh? _debrisFortressStoneMesh;
    private ArrayMesh? _debrisStoneMesh;
    private ArrayMesh? _debrisBrickMesh;
    private ArrayMesh? _debrisSlateMesh;
    private ArrayMesh? _debrisSteelMesh;
    private ArrayMesh? _dropBeaconCapMesh;
    private ArrayMesh? _dropBeaconRingMesh;
    private ArrayMesh? _dropBeaconColumnMesh;
    private uint _cityDebrisRng = 0x7A319D5Bu;
    private MatchState? _builtForState;
    private float _lastSafeRingRadius = -1f;
    private float _lastSafeRingCenterX;
    private float _lastSafeRingCenterZ;
    private SpotLight3D _playerHeadlight = null!;
    private OmniLight3D _playerHeadlightBounce = null!;
    private OmniLight3D _playerHeadlightSpill = null!;
    private System.Numerics.Vector3 _bouncePos;
    private float _bounceEnergy;
    private bool _bouncePrimed;
    private float _nightFactor;

    public ArenaRenderer()
    {
        _resolveMuzzleDelegate = ResolveVisualMuzzleForShot;
    }

    public VehicleAssetCache AssetCache => _assetCache;
    public DebrisSystem Debris => _debris;
    public ParticlePool Particles => _particles;
    public VolumetricEmitterPool Volumetrics => _volumetrics;
    public GpuSparksSystem GpuSparks => _gpuSparks;
    public FloodlightRenderer Floodlights => _floodlights;
    public CameraDroneRenderer CameraDrones => _cameraDrones;
    internal MultiMeshPartPool PartPool => _partPool;
    internal MultiMesh? PodBowShockMultimesh => _podBowShockMm;
    internal (ArrayMesh CoreMesh, ArrayMesh PetalMesh) GetDropPodMeshesForTest()
    {
        var tpl = _assetCache.GetOrLoadDropPod();
        return (tpl.CoreMesh, tpl.PetalMesh);
    }
    internal PomDecalPool PomDecals => _pomDecals;
    internal ClientOrdnanceMirror OrdnanceMirror => _ordnanceMirror;
    internal SpotLight3D PlayerHeadlight => _playerHeadlight;
    internal OmniLight3D PlayerHeadlightBounce => _playerHeadlightBounce;
    internal OmniLight3D PlayerHeadlightSpill => _playerHeadlightSpill;

    public void SetNightFactor(float nightFactor)
    {
        _nightFactor = Math.Clamp(nightFactor, 0f, 1f);
        if (HeadlampBounceMath.ComputeNightStrength(_nightFactor) <= 0.001f)
        {
            HideHeadlightRig();
        }
        _floodlights?.SetAtmosphereLighting(_nightFactor, weather: null);
        _cameraDrones?.SetAtmosphereLighting(_nightFactor, weather: null);
    }

    public void SetAtmosphereLighting(float nightFactor, WeatherState? weather)
    {
        _nightFactor = Math.Clamp(nightFactor, 0f, 1f);
        if (HeadlampBounceMath.ComputeNightStrength(_nightFactor) <= 0.001f)
        {
            HideHeadlightRig();
        }
        _floodlights?.SetAtmosphereLighting(_nightFactor, weather);
        _cameraDrones?.SetAtmosphereLighting(_nightFactor, weather);
    }

    private void HideHeadlightRig()
    {
        if (_playerHeadlight is not null)
        {
            _playerHeadlight.Visible = false;
        }
        if (_playerHeadlightBounce is not null)
        {
            _playerHeadlightBounce.Visible = false;
        }
        if (_playerHeadlightSpill is not null)
        {
            _playerHeadlightSpill.Visible = false;
        }
        _bounceEnergy = 0f;
        _bouncePrimed = false;
    }

    private WorldLodBudget _lodBudget = GraphicsSettings.GetWorldLodBudget(TerrainQuality.High);

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _lodBudget = GraphicsSettings.GetWorldLodBudget(settings.TerrainQuality);
        _floodlights?.ApplyGraphicsSettings(settings);
        _cameraDrones?.ApplyGraphicsSettings(settings);
        _gpuSparks?.ApplyGraphicsSettings(settings);
    }

    public VehicleVisualInstance? GetContenderVisual(int contenderId) =>
        _contenderVisuals.TryGetValue(contenderId, out var vis) ? vis.Visual : null;

    public VehicleVisualInstance? GetSpectatorVisual(int spectatorId) =>
        _spectatorVisuals.TryGetValue(spectatorId, out var vis) ? vis.Visual : null;

    internal int ActiveDropVisualCount => _dropVisuals.Count;
    internal int TransientVfxCount => _transientVfx.Count;
    internal int ActiveFallingTreeCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _fallingTrees.Length; i++)
            {
                if (_fallingTrees[i].Active) count++;
            }
            return count;
        }
    }

    public void BindFoliageRenderer(FoliageRenderer foliage) => _foliage = foliage;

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
        _fallingTreesGroup = new Node3D { Name = "FallingTrees" };
        _partPool = new MultiMeshPartPool { Name = "PartPool" };
        _pomDecals = new PomDecalPool { Name = "PomDecals" };
        _debris = new DebrisSystem { Name = "Debris" };
        _particles = new ParticlePool { Name = "ParticlePool" };
        _gpuSparks = new GpuSparksSystem { Name = "GpuSparks" };
        _floodlights = new FloodlightRenderer { Name = "Floodlights" };
        _cameraDrones = new CameraDroneRenderer { Name = "CameraDrones" };
        _desertOutposts = new DesertOutpostRenderer { Name = "DesertOutposts" };
        _particles.BindTargets(_volumetrics, _gpuSparks);
        AddChild(_staticGroup);
        AddChild(_actorsGroup);
        AddChild(_fallingTreesGroup);
        AddChild(_partPool);
        AddChild(_pomDecals);
        AddChild(_debris);
        AddChild(_particles);
        AddChild(_gpuSparks);
        AddChild(_floodlights);
        AddChild(_cameraDrones);
        AddChild(_desertOutposts);

        for (int i = 0; i < _fallingTrees.Length; i++)
        {
            var mi = new MeshInstance3D
            {
                Name = $"FallingTree_{i}",
                Visible = false,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
            };
            _fallingTreesGroup.AddChild(mi);
            _fallingTrees[i].MeshInstance = mi;
        }

        Shader safeRingShader = GD.Load<Shader>("res://safe_ring_veil.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://safe_ring_veil.gdshader");
        _safeRingImm = new ImmediateMesh();
        _safeRingMat = new ShaderMaterial { Shader = safeRingShader };
        _safeRingMesh = new MeshInstance3D
        {
            Name = "SafeRing",
            Mesh = _safeRingImm,
            MaterialOverride = _safeRingMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_safeRingMesh);

        _playerHeadlight = new SpotLight3D
        {
            Name = "PlayerMechHeadlight",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            LightColor = new Color(0.96f, 0.95f, 0.90f),
            LightEnergy = 0f,
            SpotRange = 88f,
            SpotAngle = 44f,
            SpotAttenuation = 1.35f,
            ShadowEnabled = false,
            LightVolumetricFogEnergy = 0f,
            Visible = false
        };
        AddChild(_playerHeadlight);

        _playerHeadlightBounce = new OmniLight3D
        {
            Name = "PlayerMechHeadlightBounce",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            LightColor = new Color(0.95f, 0.86f, 0.72f),
            LightEnergy = 0f,
            OmniRange = HeadlampBounceMath.MinBounceRangeM,
            OmniAttenuation = 1.65f,
            LightSpecular = 0.25f,
            ShadowEnabled = false,
            LightVolumetricFogEnergy = 0f,
            Visible = false
        };
        AddChild(_playerHeadlightBounce);

        _playerHeadlightSpill = new OmniLight3D
        {
            Name = "PlayerMechHeadlightSpill",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            LightColor = new Color(0.96f, 0.94f, 0.88f),
            LightEnergy = 0f,
            OmniRange = 13f,
            OmniAttenuation = 1.8f,
            LightSpecular = 0.15f,
            ShadowEnabled = false,
            LightVolumetricFogEnergy = 0f,
            Visible = false
        };
        AddChild(_playerHeadlightSpill);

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

        Shader bowShockShader = GD.Load<Shader>("res://pod_bow_shock.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://pod_bow_shock.gdshader");
        _podBowShockMat = new ShaderMaterial { Shader = bowShockShader };
        _podBowShockMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true,
            Mesh = BuildPodBowShockMesh(),
            InstanceCount = MaxPodBowShocks,
            VisibleInstanceCount = 0
        };
        _podBowShockMmi = new MultiMeshInstance3D
        {
            Name = "PodBowShocks",
            Multimesh = _podBowShockMm,
            MaterialOverride = _podBowShockMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 1600f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_podBowShockMmi);
    }

    private static ArrayMesh BuildPodBowShockMesh()
    {
        const int radialSegments = 28;
        const int axialRings = 20;
        int stride = radialSegments + 1;
        int vertCount = (axialRings + 1) * stride;
        var verts = new Vector3[vertCount];
        var norms = new Vector3[vertCount];
        var uvs = new Vector2[vertCount];

        int idxWrite = 0;
        for (int iy = 0; iy <= axialRings; iy++)
        {
            float v = iy / (float)axialRings;
            float y = -0.22f + 3.42f * MathF.Pow(v, 1.85f);
            float r = 2.85f * (1f - MathF.Pow(1f - v, 2.25f));
            float drdv = 2.85f * 2.25f * MathF.Pow(MathF.Max(0f, 1f - v), 1.25f);
            float dydv = v > 1e-4f ? 3.42f * 1.85f * MathF.Pow(v, 0.85f) : 0f;

            for (int ix = 0; ix <= radialSegments; ix++)
            {
                float u = ix / (float)radialSegments;
                float theta = u * MathF.Tau;
                float cosT = MathF.Cos(theta);
                float sinT = MathF.Sin(theta);
                verts[idxWrite] = new Vector3(r * cosT, y, r * sinT);
                Vector3 n = new(dydv * cosT, -drdv, dydv * sinT);
                norms[idxWrite] = n.LengthSquared() > 1e-8f ? n.Normalized() : Vector3.Down;
                uvs[idxWrite] = new Vector2(u, v);
                idxWrite++;
            }
        }

        var indices = new int[axialRings * radialSegments * 6];
        int t = 0;
        for (int iy = 0; iy < axialRings; iy++)
        {
            for (int ix = 0; ix < radialSegments; ix++)
            {
                int a = iy * stride + ix;
                int b = a + 1;
                int c = a + stride;
                int d = c + 1;
                indices[t++] = a;
                indices[t++] = c;
                indices[t++] = b;
                indices[t++] = b;
                indices[t++] = c;
                indices[t++] = d;
            }
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.Normal] = norms;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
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
        UpdateSafeCircleRing(state.Terrain, state.Spectators.SafeCenterX, state.Spectators.SafeCenterZ, state.Spectators.SafeRadius);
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
        StepFallingTrees(dt, camPos, hasCam);
        _floodlights.Sync(state, dt, camPos, hasCam);
        _cameraDrones.Sync(session, dt, alpha, cam, hasCam, camPos, _gpuSparks);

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
        _activeConsumeState = state;
        try
        {
            _particles.ConsumeEvents(
                session,
                events,
                camPos,
                hasCam,
                sampleGroundTint,
                _resolveMuzzleDelegate);
        }
        finally
        {
            _activeConsumeState = null;
        }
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

        EmitContinuousActorParticles(session, _lastSyncAlpha, hasCam, camPos, sampleGroundTint);
        ConsumeDropPodEvents(session, events, camPos, hasCam);
        ConsumeBuildingFractureEvents(state, events, camPos, hasCam);
        ConsumeTreeEvents(state, events, camPos, hasCam);
        ConsumeFloodlightEvents(state, events, camPos, hasCam);
        ConsumeCameraDroneEvents(events, camPos, hasCam);
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is ArenaRepairEvent)
            {
                ClearFallingTrees();
                break;
            }
        }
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
        CgaMaterialClass.FortressStone => _debrisFortressStoneMesh ??= BuildValereMoellonDebrisMesh(),
        CgaMaterialClass.Concrete => _debrisStoneMesh ??= BuildArchitecturalChunkMesh(new Color(0.28f, 0.27f, 0.25f), roughness: 0.88f, flatSlab: false),
        CgaMaterialClass.Masonry => _debrisBrickMesh ??= BuildArchitecturalChunkMesh(new Color(0.36f, 0.19f, 0.12f), roughness: 0.86f, flatSlab: false),
        CgaMaterialClass.Steel => _debrisSteelMesh ??= BuildArchitecturalChunkMesh(new Color(0.20f, 0.22f, 0.24f), roughness: 0.52f, flatSlab: true),
        _ => _debrisSlateMesh ??= BuildArchitecturalChunkMesh(new Color(0.08f, 0.10f, 0.12f), roughness: 0.80f, flatSlab: true)
    };

    private static ArrayMesh BuildValereMoellonDebrisMesh()
    {
        var moellonSrc = WallAssemblyLibrary.LoadValereOrThrow().ChunkMeshes[0];
        var src = moellonSrc.SurfaceGetArrays(0);
        var verts = src[(int)Mesh.ArrayType.Vertex].AsVector3Array();
        var norms = src[(int)Mesh.ArrayType.Normal].AsVector3Array();
        var idx = src[(int)Mesh.ArrayType.Index].AsInt32Array();
        var srcCols = src[(int)Mesh.ArrayType.Color].VariantType != Variant.Type.Nil
            ? src[(int)Mesh.ArrayType.Color].AsColorArray()
            : null;
        var uvs = new Vector2[verts.Length];
        var uv2s = new Vector2[verts.Length];
        var cols = new Color[verts.Length];
        var uv0 = new Vector2(0.142f, 0.132f);
        var uv1 = new Vector2(0.116f, 14.88f); // band == 7 (matte limestone), roughness == 0.88
        for (int i = 0; i < verts.Length; i++)
        {
            uvs[i] = uv0;
            uv2s[i] = uv1;
            float occ = srcCols is not null && i < srcCols.Length ? srcCols[i].R : 0.85f;
            cols[i] = new Color(occ, 0.5f, 0.3f, 0.5f);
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
        string? sionDir = state.SionMap?.DirectoryPath;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not TreeStateEvent te || te.TreeId >= trees.Count)
            {
                continue;
            }
            var placement = trees.Trees[te.TreeId];
            Vector3 canopyPos = new(placement.X, placement.Y + placement.HeightM * 0.55f, placement.Z);
            if (te.IsCrackOnly)
            {
                _particles.EmitTreeImpactBurst(canopyPos, placement.HeightM, isChar: false, camPos, hasCam, isCrackOnly: true);
                continue;
            }

            var st = (SionTreeState)te.State;
            if (st == SionTreeState.Snapped)
            {
                bool spawnedMesh = TrySpawnFallingTree(in placement, te.ImpactX, te.ImpactZ, sionDir, camPos, hasCam);
                _particles.EmitTreeImpactBurst(
                    canopyPos,
                    placement.HeightM,
                    isChar: false,
                    camPos,
                    hasCam,
                    isCrackOnly: spawnedMesh);
            }
            else if (st == SionTreeState.Charred)
            {
                _particles.EmitTreeImpactBurst(canopyPos, placement.HeightM, isChar: true, camPos, hasCam);
            }
        }
    }

    private void ConsumeFloodlightEvents(MatchState state, IReadOnlyList<ISimEvent> events, Vector3 camPos, bool hasCam)
    {
        if (state.SionFloodlights is null)
        {
            return;
        }
        var towers = state.SionFloodlights.Catalog;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not FloodlightStateEvent fe || fe.TowerId >= towers.Count)
            {
                continue;
            }
            _floodlights.NotifyTowerStateEvent(fe);
            var placement = towers.Towers[fe.TowerId];
            bool isCollapse = (FloodlightState)fe.State == FloodlightState.Collapsed;
            Vector3 burstPos = isCollapse
                ? new Vector3(placement.X, placement.GroundY + placement.HingeY + 0.4f, placement.Z)
                : new Vector3(placement.LampHeadWorldPos.X, placement.LampHeadWorldPos.Y, placement.LampHeadWorldPos.Z);
            _particles.EmitFloodlightDamageBurst(burstPos, isCollapse, camPos, hasCam);
        }
    }

    private void ConsumeCameraDroneEvents(IReadOnlyList<ISimEvent> events, Vector3 camPos, bool hasCam)
    {
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not DroneDestroyedEvent dde)
            {
                continue;
            }

            Vector3 pos = new(dde.X, dde.Y, dde.Z);
            if (!pos.IsFinite() || (hasCam && pos.DistanceSquaredTo(camPos) > 460f * 460f))
            {
                continue;
            }

            Vector3 impulse = new(dde.ImpulseX, dde.ImpulseY, dde.ImpulseZ);
            Vector3 impDir = impulse.IsFinite() && impulse.LengthSquared() > 1e-4f
                ? impulse.Normalized()
                : Vector3.Up;
            Vector3 blastOrigin = pos - impDir * 1.4f;
            Vector3 inheritedVel = impulse.IsFinite() ? impulse * 0.65f : Vector3.Up * 3.5f;

            ArrayMesh hullMesh = _cameraDrones.HullMesh;
            Basis primaryRot = Basis.FromEuler(new Vector3(
                NextCityDebrisFloat() * MathF.Tau,
                NextCityDebrisFloat() * MathF.Tau,
                NextCityDebrisFloat() * MathF.Tau)).Scaled(new Vector3(0.95f, 0.95f, 0.95f));
            _debris.SpawnDetachedPart(
                hullMesh,
                new Transform3D(primaryRot, pos),
                blastOrigin,
                inheritedVel,
                roleIndex: 4f,
                impulseScale: 1.05f,
                applyScorch: true,
                lifetime: 5.0f);

            for (int f = 0; f < 2; f++)
            {
                Vector3 off = new(
                    (NextCityDebrisFloat() - 0.5f) * 0.9f,
                    (NextCityDebrisFloat() - 0.5f) * 0.6f,
                    (NextCityDebrisFloat() - 0.5f) * 0.9f);
                float sx = 0.36f + NextCityDebrisFloat() * 0.24f;
                float sy = 0.30f + NextCityDebrisFloat() * 0.22f;
                float sz = 0.36f + NextCityDebrisFloat() * 0.26f;
                Basis fragRot = Basis.FromEuler(new Vector3(
                    NextCityDebrisFloat() * MathF.Tau,
                    NextCityDebrisFloat() * MathF.Tau,
                    NextCityDebrisFloat() * MathF.Tau)).Scaled(new Vector3(sx, sy, sz));
                _debris.SpawnDetachedPart(
                    hullMesh,
                    new Transform3D(fragRot, pos + off),
                    pos,
                    inheritedVel * 0.8f,
                    roleIndex: 4f,
                    impulseScale: 1.35f,
                    applyScorch: true,
                    lifetime: 4.2f);
            }

            _gpuSparks.EmitSparkBurst(
                pos,
                impDir,
                count: 22,
                hdrColor: new Color(3.6f, 4.9f, 6.4f, 0.96f),
                speed: 12.5f,
                widthM: 0.030f);
            _gpuSparks.EmitEmberBurst(
                pos,
                count: 10,
                hdrColor: new Color(5.2f, 2.2f, 0.55f, 0.96f),
                spreadSpeed: 6.5f,
                widthM: 0.036f);

            AddTransient(new TransientVfx
            {
                Shape = VfxShape.Sphere,
                Position = pos,
                Velocity = inheritedVel * 0.25f,
                BaseRotation = Basis.Identity,
                StartScale = new Vector3(0.45f, 0.45f, 0.45f),
                EndScale = new Vector3(2.6f, 2.6f, 2.6f),
                ColorStart = new Color(4.5f, 2.9f, 1.4f, 0.92f),
                ColorEnd = new Color(1.6f, 0.38f, 0.08f, 0.0f),
                Age = 0f,
                Lifetime = 0.22f
            });
        }
    }

    private bool TrySpawnFallingTree(
        in SionTreePlacement placement,
        float impactX,
        float impactZ,
        string? sionDir,
        Vector3 camPos,
        bool hasCam)
    {
        Vector3 basePos = new(placement.X, placement.Y, placement.Z);
        if (hasCam && basePos.DistanceSquaredTo(camPos) > 280f * 280f)
        {
            return false;
        }

        if (_foliage is null ||
            !_foliage.TryGetToppleVisual(
                (byte)placement.Species,
                placement.Variant,
                out ArrayMesh mesh,
                out _,
                out _,
                out float canonicalHeightM,
                out int resolvedVariant,
                sionDir))
        {
            return false;
        }

        int slot = -1;
        float oldestAge = -1f;
        int oldestSlot = 0;
        for (int i = 0; i < _fallingTrees.Length; i++)
        {
            if (!_fallingTrees[i].Active)
            {
                slot = i;
                break;
            }
            if (_fallingTrees[i].Age > oldestAge)
            {
                oldestAge = _fallingTrees[i].Age;
                oldestSlot = i;
            }
        }
        if (slot < 0)
        {
            slot = oldestSlot;
        }

        Vector3 fallDir = new(placement.X - impactX, 0f, placement.Z - impactZ);
        if (fallDir.LengthSquared() < 1e-5f)
        {
            fallDir = new Vector3(MathF.Sin(placement.Yaw), 0f, MathF.Cos(placement.Yaw));
        }
        fallDir = fallDir.Normalized();
        Vector3 fallAxis = Vector3.Up.Cross(fallDir);
        if (fallAxis.LengthSquared() < 1e-5f)
        {
            fallAxis = Vector3.Right;
        }
        else
        {
            fallAxis = fallAxis.Normalized();
        }

        float scaleY = Math.Clamp(placement.HeightM / MathF.Max(1f, canonicalHeightM), 0.35f, 2.2f);
        float scaleXZ = resolvedVariant == 2 ? MathF.Max(scaleY, 0.72f) : scaleY;
        Basis baseBasis = Basis.FromEuler(new Vector3(0f, placement.Yaw, 0f))
            .Scaled(new Vector3(scaleXZ, scaleY, scaleXZ));

        ref FallingTreeEntry entry = ref _fallingTrees[slot];
        entry.BaseBasis = baseBasis;
        entry.BasePos = basePos;
        entry.FallAxis = fallAxis;
        entry.FallDir = fallDir;
        entry.TreeHeightM = placement.HeightM;
        entry.TrunkRadiusM = placement.TrunkRadiusM;
        entry.Age = 0f;
        entry.Active = true;
        entry.ThumpEmitted = false;
        entry.MeshInstance.Mesh = mesh;
        entry.MeshInstance.Transform = new Transform3D(baseBasis, basePos);
        entry.MeshInstance.Visible = true;
        return true;
    }

    private void StepFallingTrees(float dt, Vector3 camPos, bool hasCam)
    {
        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;
        const float bounceEnd = TreeFallDuration + TreeBounceDuration;
        const float holdEnd = bounceEnd + TreeHoldDuration;

        for (int i = 0; i < _fallingTrees.Length; i++)
        {
            ref FallingTreeEntry entry = ref _fallingTrees[i];
            if (!entry.Active)
            {
                continue;
            }

            if (stepDt > 0f)
            {
                entry.Age += stepDt;
            }

            if (entry.Age >= TreeTotalToppleDuration)
            {
                entry.Active = false;
                entry.MeshInstance.Visible = false;
                entry.MeshInstance.Mesh = null;
                continue;
            }

            if (!entry.ThumpEmitted && entry.Age >= TreeFallDuration)
            {
                entry.ThumpEmitted = true;
                Vector3 canopyImpactPos = entry.BasePos + entry.FallDir * (entry.TreeHeightM * 0.62f) + Vector3.Up * 1.1f;
                _particles.EmitTreeImpactBurst(canopyImpactPos, entry.TreeHeightM, isChar: false, camPos, hasCam);
            }

            float theta;
            float sinkY = 0f;
            if (entry.Age < TreeFallDuration)
            {
                float u = entry.Age / TreeFallDuration;
                theta = TreeMaxFallAngleRad * (u * u);
            }
            else if (entry.Age < bounceEnd)
            {
                float bu = (entry.Age - TreeFallDuration) / TreeBounceDuration;
                theta = TreeMaxFallAngleRad - TreeBounceAngleRad * MathF.Sin(bu * MathF.PI) * (1f - bu);
            }
            else if (entry.Age < holdEnd)
            {
                theta = TreeMaxFallAngleRad;
            }
            else
            {
                float su = (entry.Age - holdEnd) / TreeSinkDuration;
                theta = TreeMaxFallAngleRad;
                float sinkDepth = Math.Clamp(entry.TrunkRadiusM * 4.5f + 1.4f, 1.8f, 3.8f);
                sinkY = -su * sinkDepth;
            }

            Basis fallRot = new(entry.FallAxis, theta);
            entry.MeshInstance.Transform = new Transform3D(fallRot * entry.BaseBasis, entry.BasePos + new Vector3(0f, sinkY, 0f));
        }
    }

    private VehicleVisualInstance? ResolveEntityVisual(bool isContender, int id) =>
        isContender ? GetContenderVisual(id) : GetSpectatorVisual(id);

    private void RebuildStaticArena(MatchState state)
    {
        ClearChildren(_staticGroup);
        if (state.MapKind == ArenaMapKind.Desert && state.DesertOutpostPieces.Count > 0)
        {
            _desertOutposts.Rebuild(state);
        }
        else
        {
            _desertOutposts.Clear();
        }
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
        _cameraDrones?.Clear();
        _transientVfx.Clear();
        _ordnanceMirror.Clear();
        _mirrorSpheres.Clear();
        _mirrorRings.Clear();
        _mirrorBeams.Clear();
        _tireDustNextTime.Clear();
        _waterSplashNextTime.Clear();
        _thermalVentNextTime.Clear();
        _damageSmokeNextTime.Clear();
        _podStreakNextTime.Clear();
        _podRetroNextTime.Clear();
        _dropShimmerNextTime.Clear();
        _snappedTracerOrigins.Clear();
        _staleTracerOriginIds.Clear();
        _lastPodEventId = 0;
        _vfxClock = 0f;
        _lastSyncElapsed = 0f;
        _activeBeamCount = 0;
        _vfxBeamWarmupFrames = 0;
        _vfxTransientWarmupFrames = 0;
        _podBowShockWarmupFrames = 0;
        _pendingPodBowShocks.Clear();
        if (_podBowShockMm is not null)
        {
            _podBowShockMm.VisibleInstanceCount = 0;
            _podBowShockMmi.Visible = false;
        }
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
        _seenActiveSpectatorIds.Clear();
        _staleSpectatorIds.Clear();
        foreach (var kv in _dropVisuals)
        {
            if (kv.Value.ChassisVisual is { } cv && GodotObject.IsInstanceValid(cv.Root))
            {
                cv.Root.QueueFree();
            }
        }
        _dropVisuals.Clear();
        _seenActiveDropIds.Clear();
        _staleDropIds.Clear();
        _lastSafeRingRadius = -1f;
        _lastSafeRingCenterX = 0f;
        _lastSafeRingCenterZ = 0f;
        ClearFallingTrees();
    }

    private void ClearFallingTrees()
    {
        for (int i = 0; i < _fallingTrees.Length; i++)
        {
            _fallingTrees[i].Active = false;
            _fallingTrees[i].ThumpEmitted = false;
            _fallingTrees[i].Age = 0f;
            if (_fallingTrees[i].MeshInstance is { } mi && GodotObject.IsInstanceValid(mi))
            {
                mi.Visible = false;
                mi.Mesh = null;
            }
        }
    }

    private void UpdateSafeCircleRing(TerrainField terrain, float centerX, float centerZ, float safeRadius)
    {
        if (_lastSafeRingRadius >= 0f &&
            MathF.Abs(safeRadius - _lastSafeRingRadius) < 0.15f &&
            MathF.Abs(centerX - _lastSafeRingCenterX) < 0.15f &&
            MathF.Abs(centerZ - _lastSafeRingCenterZ) < 0.15f)
        {
            return;
        }
        _lastSafeRingRadius = safeRadius;
        _lastSafeRingCenterX = centerX;
        _lastSafeRingCenterZ = centerZ;

        _safeRingImm.ClearSurfaces();
        _safeRingImm.SurfaceBegin(Mesh.PrimitiveType.Triangles);

        const int segments = 192;
        const float curtainBottomOffset = -0.5f;
        const float curtainTopOffset = 13.5f;

        for (int i = 0; i < segments; i++)
        {
            float u0 = i / (float)segments;
            float u1 = (i + 1) / (float)segments;
            float a0 = u0 * MathF.Tau;
            float a1 = u1 * MathF.Tau;
            float c0 = MathF.Cos(a0), s0 = MathF.Sin(a0);
            float c1 = MathF.Cos(a1), s1 = MathF.Sin(a1);

            float x0 = centerX + c0 * safeRadius, z0 = centerZ + s0 * safeRadius;
            float x1 = centerX + c1 * safeRadius, z1 = centerZ + s1 * safeRadius;
            float y0 = terrain.SampleHeight(x0, z0);
            float y1 = terrain.SampleHeight(x1, z1);

            var p0b = new Vector3(x0, y0 + curtainBottomOffset, z0);
            var p0t = new Vector3(x0, y0 + curtainTopOffset, z0);
            var p1b = new Vector3(x1, y1 + curtainBottomOffset, z1);
            var p1t = new Vector3(x1, y1 + curtainTopOffset, z1);

            _safeRingImm.SurfaceSetUV(new Vector2(u0, 0f));
            _safeRingImm.SurfaceAddVertex(p0b);
            _safeRingImm.SurfaceSetUV(new Vector2(u1, 0f));
            _safeRingImm.SurfaceAddVertex(p1b);
            _safeRingImm.SurfaceSetUV(new Vector2(u1, 1f));
            _safeRingImm.SurfaceAddVertex(p1t);

            _safeRingImm.SurfaceSetUV(new Vector2(u0, 0f));
            _safeRingImm.SurfaceAddVertex(p0b);
            _safeRingImm.SurfaceSetUV(new Vector2(u1, 1f));
            _safeRingImm.SurfaceAddVertex(p1t);
            _safeRingImm.SurfaceSetUV(new Vector2(u0, 1f));
            _safeRingImm.SurfaceAddVertex(p0t);
        }

        _safeRingImm.SurfaceEnd();
    }

    private void SyncContenders(IClientArenaSession session, float dt, float alpha, bool hasCam, Vector3 camPos)
    {
        var contenders = session.ViewState.Contenders;
        int localId = session.LocalContenderId;
        bool updatedLocalHeadlight = false;

        for (int i = 0; i < contenders.Count; i++)
        {
            var c = contenders[i];
            if (_contenderVisuals.TryGetValue(c.Id, out var existingVis) &&
                (existingVis.Visual.ChassisId != c.Grid.Spec.Id || c.Lifecycle == ContenderLifecycle.Deploying))
            {
                if (GodotObject.IsInstanceValid(existingVis.Visual.Root))
                {
                    existingVis.Visual.Root.QueueFree();
                }
                _contenderVisuals.Remove(c.Id);
            }

            if (!c.IsGroundedActive || !session.IsContenderVisible(c.Id))
            {
                if (_contenderVisuals.TryGetValue(c.Id, out var hiddenVis))
                {
                    if (!c.IsGroundedActive && hiddenVis.Visual.ChassisId == c.Grid.Spec.Id)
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
                    targetHalfHeight: c.Grid.Spec.HalfHeight,
                    cosmetics: c.Cosmetics);
                instance.SyncMountedGear(c.Grid);
                _actorsGroup.AddChild(instance.Root);
                vis = new ActorVisual { Visual = instance };
                _contenderVisuals[c.Id] = vis;
            }
            else if (!Equals(vis.Visual.AppliedCosmetics, c.Cosmetics))
            {
                vis.Visual.ApplyCosmetics(c.Cosmetics);
            }

            vis.Visual.Root.Visible = true;

            var (interpPos, interpRot, interpVel) = session.GetInterpolatedContenderPose(c.Id, alpha);
            Vector3 pos = new Vector3(interpPos.X, interpPos.Y, interpPos.Z);
            Vector3 vel = new Vector3(interpVel.X, interpVel.Y, interpVel.Z);
            var q = new Quaternion(interpRot.X, interpRot.Y, interpRot.Z, interpRot.W);
            vis.Visual.Root.Transform = new Transform3D(new Basis(q), pos);

            float distSq = hasCam ? pos.DistanceSquaredTo(camPos) : 0f;
            float shadowDist = _lodBudget.VehicleShadowM;
            bool castShadows = !hasCam || c.Id == localId || distSq <= shadowDist * shadowDist;
            bool useStaticLod = hasCam && ShouldUseStaticLod(
                _lodBudget,
                vis.Visual,
                c.Grid.Spec.IsWalker,
                vel.LengthSquared(),
                distSq,
                c.Id == localId);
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

            float nightStrength = HeadlampBounceMath.ComputeNightStrength(_nightFactor);
            if (c.Id == localId && nightStrength > 0.001f && Visible)
            {
                float headH = MathF.Max(1.2f, c.Grid.Spec.HalfHeight * 0.78f);
                Vector3 fwd = new Basis(q).Z;
                Vector3 origin = pos + new Vector3(0f, headH, 0f) + fwd * 0.9f;
                Vector3 aimTarget = origin + fwd * 28f + new Vector3(0f, -2.2f, 0f);
                Vector3 beamDir = (aimTarget - origin).Normalized();

                _playerHeadlight.GlobalPosition = origin;
                _playerHeadlight.LookAt(aimTarget, Vector3.Up);
                _playerHeadlight.LightEnergy = 16.0f * nightStrength;
                _playerHeadlight.Visible = true;

                MatchState viewState = session.ViewState;
                HeadlampBounceTarget bounceTarget = HeadlampBounceMath.ComputeTarget(
                    new System.Numerics.Vector3(origin.X, origin.Y, origin.Z),
                    new System.Numerics.Vector3(beamDir.X, beamDir.Y, beamDir.Z),
                    _nightFactor,
                    viewState.Terrain,
                    viewState.SionCity,
                    viewState.ArenaCoverBoxes);
                HeadlampBounceMath.StepDamped(ref _bouncePos, ref _bounceEnergy, ref _bouncePrimed, in bounceTarget, dt);

                if (_bounceEnergy > 0.005f)
                {
                    _playerHeadlightBounce.GlobalPosition = new Vector3(_bouncePos.X, _bouncePos.Y, _bouncePos.Z);
                    _playerHeadlightBounce.LightEnergy = _bounceEnergy;
                    if (bounceTarget.HasHit)
                    {
                        _playerHeadlightBounce.OmniRange = bounceTarget.TargetRange;
                    }
                    _playerHeadlightBounce.Visible = true;
                }
                else
                {
                    _playerHeadlightBounce.Visible = false;
                }

                _playerHeadlightSpill.GlobalPosition = origin + beamDir * HeadlampBounceMath.SpillAheadMeters;
                _playerHeadlightSpill.LightEnergy = HeadlampBounceMath.SpillEnergy * nightStrength;
                _playerHeadlightSpill.Visible = true;
                updatedLocalHeadlight = true;
            }
        }
        if (!updatedLocalHeadlight)
        {
            HideHeadlightRig();
        }
    }

    private void SyncSpectators(IClientArenaSession session, float elapsedSeconds, float dt, float alpha, bool hasCam, Vector3 camPos)
    {
        var specs = session.ViewState.Spectators.Spectators;

        if (_spectatorVisuals.Count > 0)
        {
            _seenActiveSpectatorIds.Clear();
            for (int i = 0; i < specs.Count; i++)
            {
                _seenActiveSpectatorIds.Add(specs[i].Id);
            }
            _staleSpectatorIds.Clear();
            foreach (var kv in _spectatorVisuals)
            {
                if (!_seenActiveSpectatorIds.Contains(kv.Key))
                {
                    _staleSpectatorIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < _staleSpectatorIds.Count; i++)
            {
                int staleId = _staleSpectatorIds[i];
                if (_spectatorVisuals.Remove(staleId, out var staleVis) &&
                    GodotObject.IsInstanceValid(staleVis.Visual.Root))
                {
                    staleVis.Visual.Root.QueueFree();
                }
            }
        }

        for (int i = 0; i < specs.Count; i++)
        {
            var s = specs[i];
            if (_spectatorVisuals.TryGetValue(s.Id, out var existingVis) &&
                existingVis.Visual.ChassisId != s.Grid.Spec.Id)
            {
                if (GodotObject.IsInstanceValid(existingVis.Visual.Root))
                {
                    existingVis.Visual.Root.QueueFree();
                }
                _spectatorVisuals.Remove(s.Id);
            }

            if (!s.Alive || !session.IsSpectatorVisible(s.Id))
            {
                if (_spectatorVisuals.TryGetValue(s.Id, out var hiddenVis))
                {
                    if (!s.Alive && hiddenVis.Visual.ChassisId == s.Grid.Spec.Id)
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
            var rootBasis = new Basis(q);
            vis.Visual.Root.Transform = new Transform3D(rootBasis, specPos);

            float specYaw = MathF.Atan2(rootBasis.Z.X, rootBasis.Z.Z);
            float derivedYawRate = vis.HasPrevYaw && dt > 1e-4f
                ? MatchRules.NormalizeAngle(specYaw - vis.PrevYaw) / dt
                : 0f;
            vis.PrevYaw = specYaw;
            vis.HasPrevYaw = true;
            float derivedSteer = Math.Clamp(-derivedYawRate / MathF.Max(0.5f, s.Grid.ComputeTurnRate()), -1f, 1f);
            float specSteerCmd = MathF.Abs(s.SteerCmd) > MathF.Abs(derivedSteer) ? s.SteerCmd : derivedSteer;

            vis.Visual.SyncDamageAndHeat(s.Grid, _debris, vel);

            float distSq = hasCam ? specPos.DistanceSquaredTo(camPos) : 0f;
            float shadowDist = _lodBudget.VehicleShadowM;
            bool castShadows = !hasCam || distSq <= shadowDist * shadowDist;
            float lodDriveSq = MathF.Max(vel.LengthSquared(), MathF.Abs(derivedYawRate) > 0.12f ? 1f : 0f);
            bool useStaticLod = hasCam && ShouldUseStaticLod(
                _lodBudget,
                vis.Visual,
                s.Grid.Spec.IsWalker,
                lodDriveSq,
                distSq,
                isLocal: false);
            vis.Visual.SetLodState(useStaticLod, castShadows);

            ContenderState? target = s.TargetContenderId.HasValue &&
                                    s.TargetContenderId.Value >= 0 &&
                                    s.TargetContenderId.Value < session.ViewState.Contenders.Count
                ? session.ViewState.Contenders[s.TargetContenderId.Value]
                : null;

            vis.Visual.SyncMountedGear(s.Grid);
            if (!useStaticLod)
            {
                bool shouldUpdateRig = !hasCam || distSq <= 55f * 55f;
                float rigDt = dt;
                if (!shouldUpdateRig)
                {
                    vis.RigDtAccum += dt;
                    vis.RigSkipFrames++;
                    if (vis.RigSkipFrames >= 2)
                    {
                        shouldUpdateRig = true;
                        rigDt = vis.RigDtAccum;
                        vis.RigDtAccum = 0f;
                        vis.RigSkipFrames = 0;
                    }
                }
                else
                {
                    vis.RigDtAccum = 0f;
                    vis.RigSkipFrames = 0;
                }

                if (shouldUpdateRig)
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
                        SteerCmd: specSteerCmd,
                        ThrottleCmd: vel.Length() > 0.5f ? 0.6f : 0f,
                        VerticalThrottleCmd: 0f,
                        EngineThermalPerf: s.Grid.ComputeEngineThermalPerformance(),
                        DeltaTime: rigDt,
                        IsGrounded: !s.Grid.Spec.IsVtol);

                    if (s.Grid.Spec.IsWalker && session.TrySampleInterpolatedWalkerPose(false, s.Id, alpha, out var walkerSnap))
                    {
                        VehicleRigAnimator.Update(vis.Visual, in rigInput, vis.Visual.Root.Basis, in walkerSnap);
                    }
                    else
                    {
                        VehicleRigAnimator.Update(vis.Visual, in rigInput, vis.Visual.Root.Basis);
                    }
                }
            }

            vis.Visual.SubmitToPool(_partPool);
        }
    }

    internal static bool ShouldUseStaticLod(
        WorldLodBudget lodBudget,
        VehicleVisualInstance visual,
        bool isWalker,
        float speedSq,
        float distSq,
        bool isLocal)
    {
        if (isLocal || visual.HasAnyStrippedCell)
        {
            return false;
        }
        bool movingWalker = isWalker && (speedSq > 0.04f || visual.RigState.WalkBlend > 0.05f);
        float farLodDist = movingWalker ? lodBudget.MovingWalkerFarLodM : lodBudget.VehicleFarLodM;
        float farHystDist = movingWalker ? lodBudget.MovingWalkerFarHysteresisM : lodBudget.VehicleFarHysteresisM;
        return visual.IsStaticLod
            ? distSq > farHystDist * farHystDist
            : distSq > farLodDist * farLodDist;
    }

    private ActorVisual CreateSpectatorVisualWrapper(VehicleVisualInstance instance)
    {
        return new ActorVisual
        {
            Visual = instance
        };
    }

    private void SyncGroundDrops(MatchState state, float elapsedSeconds, bool hasCam, Vector3 camPos)
    {
        _lastSyncElapsed = elapsedSeconds;
        _seenActiveDropIds.Clear();
        for (int i = 0; i < state.GroundDrops.Count; i++)
        {
            var d = state.GroundDrops[i];
            if (d.PickedUp || !d.HasPayload)
            {
                continue;
            }
            _seenActiveDropIds.Add(d.Id);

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
                            ModularParts = modParts,
                            ManufacturerRoleIndex = 10f + (float)proc.Manufacturer,
                            GearScale = Vector3.One * sc,
                            GearYOffset = -minY * sc + 0.35f,
                            BaseY = baseY,
                            TileX = tx,
                            TileZ = tz,
                            TileVersion = state.Terrain.TileVersions[tx, tz],
                            FirstSeenAt = elapsedSeconds
                        };
                    }
                    else
                    {
                        VehicleVisualInstance.ResolveDropGearVisual(_assetCache, mod, out ArrayMesh gMesh, out Vector3 gScale, out float gYOff);
                        entry = new DropVisualEntry
                        {
                            IsModule = true,
                            GearMesh = gMesh,
                            DropRoleIndex = 5f,
                            GearScale = gScale * 1.45f,
                            GearYOffset = gYOff * 1.45f + 0.35f,
                            BaseY = baseY,
                            TileX = tx,
                            TileZ = tz,
                            TileVersion = state.Terrain.TileVersions[tx, tz],
                            FirstSeenAt = elapsedSeconds
                        };
                    }
                }
                else if (d.RepairKind != FieldRepairKind.None)
                {
                    VehicleVisualInstance.ResolveRepairDropVisual(
                        _assetCache,
                        d.RepairKind,
                        out ArrayMesh rMesh,
                        out Vector3 rScale,
                        out float rYOff,
                        out float rRole);
                    entry = new DropVisualEntry
                    {
                        IsModule = true,
                        GearMesh = rMesh,
                        DropRoleIndex = rRole,
                        GearScale = rScale * 1.35f,
                        GearYOffset = rYOff * 1.35f + 0.32f,
                        BaseY = baseY,
                        TileX = tx,
                        TileZ = tz,
                        TileVersion = state.Terrain.TileVersions[tx, tz],
                        FirstSeenAt = elapsedSeconds
                    };
                }
                else if (d.Chassis is { } spec)
                {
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
                        TileVersion = state.Terrain.TileVersions[tx, tz],
                        FirstSeenAt = elapsedSeconds
                    };
                }
                else
                {
                    continue;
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
                    if (entry.ChassisVisual is { } cv && d.Chassis is { } chSpec)
                    {
                        cv.Root.Position = new Vector3(d.X, entry.BaseY + chSpec.HalfHeight * 0.72f, d.Z);
                    }
                }
            }

            float distSq = hasCam ? new Vector3(d.X, entry.BaseY, d.Z).DistanceSquaredTo(camPos) : 0f;
            float beaconRole = ResolveDropBeaconRole(d);
            Vector3 beaconPos;
            if (entry.IsModule)
            {
                float maxMeshDistSq = d.IsContested ? 520f * 520f : 240f * 240f;
                float bob = MathF.Sin(elapsedSeconds * 2.5f + d.Id) * 0.12f;
                if (!hasCam || distSq <= maxMeshDistSq)
                {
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
                        float heatGlow = d.RepairKind == FieldRepairKind.InstantCoreKit ? 0.35f : 0f;
                        _partPool.Submit(entry.GearMesh, in gearXf, new Color(0f, heatGlow, entry.DropRoleIndex, 1f), wantsShadow: false);
                    }
                }
                else if (!d.IsContested)
                {
                    continue;
                }
                beaconPos = new Vector3(d.X, entry.BaseY + bob + entry.GearYOffset + 0.56f, d.Z);
            }
            else if (entry.ChassisVisual is { } cv && d.Chassis is { } chSpec)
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
                beaconPos = new Vector3(d.X, entry.BaseY + chSpec.HalfHeight * 1.44f + 0.14f, d.Z);
            }
            else
            {
                continue;
            }

            float maxBeaconDistSq = d.IsContested ? 900f * 900f : 200f * 200f;
            if (!hasCam || distSq <= maxBeaconDistSq)
            {
                SubmitDropBeaconCue(d.Id, beaconPos, beaconRole, elapsedSeconds, entry.FirstSeenAt, d.IsContested);
            }
        }

        if (_dropVisuals.Count > 0)
        {
            _staleDropIds.Clear();
            foreach (int existingId in _dropVisuals.Keys)
            {
                if (!_seenActiveDropIds.Contains(existingId))
                {
                    _staleDropIds.Add(existingId);
                }
            }
            for (int i = 0; i < _staleDropIds.Count; i++)
            {
                int staleId = _staleDropIds[i];
                if (_dropVisuals.TryGetValue(staleId, out var staleEntry))
                {
                    if (staleEntry.ChassisVisual is { } cv && GodotObject.IsInstanceValid(cv.Root))
                    {
                        cv.Root.GetParent()?.RemoveChild(cv.Root);
                        cv.Root.QueueFree();
                    }
                    _dropVisuals.Remove(staleId);
                }
                _dropShimmerNextTime.Remove(staleId);
            }
        }
    }

    private void SubmitDropBeaconCue(int id, Vector3 capPos, float beaconRole, float elapsedSeconds, float firstSeenAt, bool isContested)
    {
        float pulse = 0.5f + 0.5f * MathF.Sin(elapsedSeconds * 4.2f + id * 1.13f);
        float capScale = (0.88f + 0.22f * pulse) * (isContested ? 1.35f : 1.0f);
        Color capCustom = new(0f, (isContested ? 0.35f : 0.12f) + 0.36f * pulse, beaconRole, 1f);
        var capXf = new Transform3D(Basis.FromScale(Vector3.One * capScale), capPos);
        _partPool.Submit(GetOrBuildDropBeaconCapMesh(), in capXf, in capCustom, wantsShadow: false);

        bool isFresh = isContested || (elapsedSeconds - firstSeenAt) <= 25f;
        float ringRate = isFresh ? 0.72f : 0.42f;
        float ringPhase = ((elapsedSeconds * ringRate + id * 0.37f) % 1.0f + 1.0f) % 1.0f;
        float thickScale = MathF.Sin(ringPhase * MathF.PI);
        if (thickScale > 0.04f)
        {
            float contestedMult = isContested ? 1.55f : 1.0f;
            float radScale = ((isFresh ? 0.45f : 0.38f) + (isFresh ? 0.75f : 0.45f) * ringPhase) * contestedMult;
            float ringY = capPos.Y + 0.08f + ringPhase * (isFresh ? 0.28f : 0.16f);
            var ringXf = new Transform3D(
                Basis.FromScale(new Vector3(radScale, thickScale * (isContested ? 1.25f : 1.0f), radScale)),
                new Vector3(capPos.X, ringY, capPos.Z));
            Color ringCustom = new(0f, isContested ? 0.65f : (isFresh ? 0.45f : 0.22f), beaconRole, 1f);
            _partPool.Submit(GetOrBuildDropBeaconRingMesh(), in ringXf, in ringCustom, wantsShadow: false);
        }

        if (isContested)
        {
            float colRadius = 0.85f + 0.25f * pulse;
            var colXf = new Transform3D(
                Basis.FromScale(new Vector3(colRadius, 1.0f, colRadius)),
                new Vector3(capPos.X, capPos.Y + 8.0f, capPos.Z));
            Color colCustom = new(0f, 0.52f + 0.28f * pulse, beaconRole, 1f);
            _partPool.Submit(GetOrBuildDropBeaconColumnMesh(), in colXf, in colCustom, wantsShadow: false);
        }
    }

    private static float ResolveDropBeaconRole(GroundDrop d)
    {
        if (d.RepairKind == FieldRepairKind.InstantCoreKit) return 16f; // Radiant Aqua-Mint
        if (d.RepairKind == FieldRepairKind.SlowPatch) return 15f; // Emerald
        if (d.Chassis is not null) return 12f; // Cyan
        if (d.Module is { IsImperial: true }) return 11f; // Gold
        if (d.Module is { Kind: HardpointKind.Weapon }) return 10f; // Warm Amber
        return 13f; // Cool Sage/Mint
    }

    private static Color ResolveDropBeaconShimmerColor(GroundDrop d)
    {
        if (d.RepairKind == FieldRepairKind.InstantCoreKit) return new Color(0.35f, 1.00f, 0.88f);
        if (d.RepairKind == FieldRepairKind.SlowPatch) return new Color(0.24f, 0.88f, 0.56f);
        if (d.Chassis is not null) return new Color(0.24f, 0.86f, 0.96f);
        if (d.Module is { IsImperial: true }) return new Color(0.95f, 0.76f, 0.22f);
        if (d.Module is { Kind: HardpointKind.Weapon }) return new Color(0.94f, 0.68f, 0.24f);
        return new Color(0.48f, 0.90f, 0.68f);
    }

    private ArrayMesh GetOrBuildDropBeaconCapMesh()
    {
        if (_dropBeaconCapMesh is not null)
        {
            return _dropBeaconCapMesh;
        }
        var cyl = new CylinderMesh
        {
            TopRadius = 0.12f,
            BottomRadius = 0.18f,
            Height = 0.11f,
            RadialSegments = 8,
            Rings = 1
        };
        _dropBeaconCapMesh = BuildEmissiveBeaconArrayMesh(cyl);
        return _dropBeaconCapMesh;
    }

    private ArrayMesh GetOrBuildDropBeaconRingMesh()
    {
        if (_dropBeaconRingMesh is not null)
        {
            return _dropBeaconRingMesh;
        }
        var torus = new TorusMesh
        {
            InnerRadius = 0.40f,
            OuterRadius = 0.48f,
            Rings = 16,
            RingSegments = 6
        };
        _dropBeaconRingMesh = BuildEmissiveBeaconArrayMesh(torus);
        return _dropBeaconRingMesh;
    }

    private ArrayMesh GetOrBuildDropBeaconColumnMesh()
    {
        if (_dropBeaconColumnMesh is not null)
        {
            return _dropBeaconColumnMesh;
        }
        var cyl = new CylinderMesh
        {
            TopRadius = 0.09f,
            BottomRadius = 0.20f,
            Height = 16.0f,
            RadialSegments = 8,
            Rings = 1
        };
        _dropBeaconColumnMesh = BuildEmissiveBeaconArrayMesh(cyl);
        return _dropBeaconColumnMesh;
    }

    private static ArrayMesh BuildEmissiveBeaconArrayMesh(PrimitiveMesh prim)
    {
        var src = prim.GetMeshArrays();
        var verts = src[(int)Mesh.ArrayType.Vertex].AsVector3Array();
        var norms = src[(int)Mesh.ArrayType.Normal].AsVector3Array();
        var idx = src[(int)Mesh.ArrayType.Index].AsInt32Array();
        var uvs = new Vector2[verts.Length];
        var uv2s = new Vector2[verts.Length];
        var cols = new Color[verts.Length];
        var uv0 = new Vector2(0.85f, 0.85f);
        var uv1 = new Vector2(0.85f, 5f * 2.0f + 0.25f); // band=5 emissive role glow
        var col = new Color(0.9f, 0.5f, 0.5f, 0.8f);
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

    private void SyncOrbitalPods(IClientArenaSession session, float alpha, bool hasCam, Vector3 camPos)
    {
        _lastSyncAlpha = Math.Clamp(alpha, 0f, 1f);
        _pendingPodBowShocks.Clear();
        var pods = session.ActivePods;

        if (pods.Count > 0)
        {
            var podTpl = _assetCache.GetOrLoadDropPod();
            int localId = session.LocalContenderId;

            for (int i = 0; i < pods.Count; i++)
            {
                var pod = pods[i];
                if (pod.Phase == OrbitalPodPhase.Popped)
                {
                    continue;
                }

                if (!session.TryGetInterpolatedPodPose(pod.PodId, alpha, out var sysPos, out var sysRot, out var sysVel))
                {
                    continue;
                }

                Vector3 pos = new(sysPos.X, sysPos.Y, sysPos.Z);
                Quaternion q = new(sysRot.X, sysRot.Y, sysRot.Z, sysRot.W);
                Vector3 podVel = new(sysVel.X, sysVel.Y, sysVel.Z);
                Vector3 podUp = ResolvePodVisualUp(pod.Phase, pod.BurnElapsed, pod.LastAgl, podVel);
                Quaternion visualRot = ComputePodVisualRotation(q, pod.Yaw, podUp);

                Transform3D podXf = BuildPodTransform(pos, visualRot, pod.PodKind);
                CosmeticLoadout? podCosmetics = pod.PodKind == OrbitalPodKind.Contender &&
                                                pod.ContenderId >= 0 &&
                                                pod.ContenderId < session.ViewState.Contenders.Count
                    ? session.ViewState.Contenders[pod.ContenderId].Cosmetics
                    : null;
                float roleIdx = ResolvePodRoleIndex(pod.PodKind, pod.ContenderId, localId, pod.WaveIndex, pod.Module?.IsImperial == true, podCosmetics);

                float speed = MathF.Sqrt(sysVel.X * sysVel.X + sysVel.Y * sysVel.Y + sysVel.Z * sysVel.Z);
                float speedFrac = Math.Clamp((speed - 12f) / 76f, 0f, 1f);
                float reentryHeat01;
                float bowIntensity;
                if (pod.Phase == OrbitalPodPhase.RetroBurn)
                {
                    float burnCool = MathF.Exp(-MathF.Max(0f, pod.BurnElapsed) * 1.55f);
                    reentryHeat01 = Math.Clamp(burnCool * (0.55f + 0.45f * speedFrac), 0.04f, 0.95f);
                    bowIntensity = Math.Clamp(MathF.Exp(-MathF.Max(0f, pod.BurnElapsed) * 9.0f) * speedFrac, 0f, 1f);
                }
                else
                {
                    reentryHeat01 = Math.Clamp(MathF.Max(pod.HeatGlow * 1.15f, speedFrac), 0f, 1f);
                    bowIntensity = Math.Clamp(speedFrac * 1.05f * Math.Clamp(pod.HeatGlow * 1.4f + 0.25f, 0f, 1f), 0f, 1f);
                }

                float scorch = Math.Clamp(pod.Scorch * 0.7f, 0f, 0.55f);
                Color custom = new(scorch, 2.0f + reentryHeat01, roleIdx, 1f);

                bool wantsShadow = !hasCam || pos.DistanceSquaredTo(camPos) <= 160f * 160f;
                _partPool.Submit(podTpl.CoreMesh, in podXf, in custom, wantsShadow);

                for (int p = 0; p < 4; p++)
                {
                    Transform3D petalXf = podXf * podTpl.PetalLocalTransforms[p];
                    _partPool.Submit(podTpl.PetalMesh, in petalXf, in custom, wantsShadow: false);
                }

                if (bowIntensity > 0.01f && _pendingPodBowShocks.Count < MaxPodBowShocks)
                {
                    float phaseSeed = (pod.PodId % 97) * 0.618f;
                    _pendingPodBowShocks.Add((podXf, new Color(bowIntensity, phaseSeed, speedFrac, 1f)));
                }

                if (pod.PodKind != OrbitalPodKind.Contender)
                {
                    float podRole = (pod.WaveIndex > 0 || pod.Module?.IsImperial == true) ? 11f : 10f;
                    float pulse = 0.5f + 0.5f * MathF.Sin(_lastSyncElapsed * 5.2f + pod.PodId);
                    Transform3D podBeaconXf = podXf * new Transform3D(Basis.FromScale(Vector3.One * (0.85f + 0.25f * pulse)), new Vector3(0f, 1.45f, 0f));
                    _partPool.Submit(GetOrBuildDropBeaconCapMesh(), in podBeaconXf, new Color(0f, 0.25f + 0.35f * pulse, podRole, 1f), wantsShadow: false);
                }
            }
        }

        if (_podBowShockMm is not null)
        {
            if (_podBowShockWarmupFrames > 0)
            {
                if (_pendingPodBowShocks.Count == 0)
                {
                    Transform3D warmupXf = new(Basis.FromScale(new Vector3(0.001f, 0.001f, 0.001f)), _vfxWarmupPos);
                    _pendingPodBowShocks.Add((warmupXf, new Color(0f, 0f, 0f, 0f)));
                }
                _podBowShockWarmupFrames--;
            }

            int bowCount = Math.Min(_pendingPodBowShocks.Count, MaxPodBowShocks);
            for (int i = 0; i < bowCount; i++)
            {
                _podBowShockMm.SetInstanceTransform(i, _pendingPodBowShocks[i].Xf);
                _podBowShockMm.SetInstanceCustomData(i, _pendingPodBowShocks[i].Custom);
            }
            _podBowShockMm.VisibleInstanceCount = bowCount;
            _podBowShockMmi.Visible = bowCount > 0;
        }
    }

    private static Transform3D BuildPodTransform(
        Vector3 pos,
        Quaternion baseRot,
        OrbitalPodKind podKind)
    {
        Basis basis = new(baseRot);
        float scale = podKind == OrbitalPodKind.Contender ? 1.0f : 0.72f;
        if (MathF.Abs(scale - 1.0f) > 1e-3f)
        {
            basis *= Basis.FromScale(Vector3.One * scale);
        }
        return new Transform3D(basis, pos);
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float denom = edge1 - edge0;
        if (MathF.Abs(denom) < 1e-6f)
        {
            return x >= edge1 ? 1f : 0f;
        }
        float t = Math.Clamp((x - edge0) / denom, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    internal static Vector3 ResolvePodVisualUp(
        OrbitalPodPhase phase,
        float burnElapsed,
        float lastAgl,
        Vector3 podVel)
    {
        float speed = podVel.Length();
        Vector3 upTrail = (float.IsFinite(speed) && speed > 1f && podVel.Y < -0.5f)
            ? -podVel / speed
            : Vector3.Up;

        if (phase == OrbitalPodPhase.Freefall)
        {
            return upTrail;
        }
        if (phase == OrbitalPodPhase.RetroBurn)
        {
            float rightT = MathF.Max(
                SmoothStep(0f, 0.42f, burnElapsed),
                SmoothStep(6f, 1.5f, lastAgl) * Math.Clamp(burnElapsed / 0.12f, 0f, 1f));
            return SlerpDirection(upTrail, Vector3.Up, rightT);
        }
        return Vector3.Up;
    }

    internal static Quaternion ComputePodVisualRotation(
        Quaternion simRot,
        float fallbackYaw,
        Vector3 podUp)
    {
        Vector3 up = podUp.LengthSquared() > 1e-6f ? podUp.Normalized() : Vector3.Up;
        Quaternion normSim = simRot.LengthSquared() > 1e-6f ? simRot.Normalized() : Quaternion.Identity;
        Vector3 fwd = new Basis(normSim).Z;
        float xzLenSq = fwd.X * fwd.X + fwd.Z * fwd.Z;
        float yaw = xzLenSq > 1e-6f ? MathF.Atan2(fwd.X, fwd.Z) : fallbackYaw;
        Quaternion yawQ = new(Vector3.Up, yaw);
        return (ShortestArcQuat(Vector3.Up, up) * yawQ).Normalized();
    }

    internal static Vector3 SlerpDirection(Vector3 from, Vector3 to, float t)
    {
        float clampedT = Math.Clamp(t, 0f, 1f);
        Vector3 a = from.LengthSquared() > 1e-6f ? from.Normalized() : Vector3.Up;
        Vector3 b = to.LengthSquared() > 1e-6f ? to.Normalized() : Vector3.Up;
        if (clampedT <= 0f) return a;
        if (clampedT >= 1f) return b;

        float dot = Math.Clamp(a.Dot(b), -1f, 1f);
        if (dot > 0.9999f)
        {
            Vector3 lerp = a.Lerp(b, clampedT);
            return lerp.LengthSquared() > 1e-6f ? lerp.Normalized() : b;
        }
        if (dot < -0.9999f)
        {
            Vector3 ortho = MathF.Abs(a.X) < 0.9f ? Vector3.Right : Vector3.Forward;
            Vector3 perp = a.Cross(ortho).Normalized();
            float ang = clampedT * MathF.PI;
            return (a * MathF.Cos(ang) + perp * MathF.Sin(ang)).Normalized();
        }

        float theta = MathF.Acos(dot);
        float sinTheta = MathF.Sin(theta);
        float wA = MathF.Sin((1f - clampedT) * theta) / sinTheta;
        float wB = MathF.Sin(clampedT * theta) / sinTheta;
        return (a * wA + b * wB).Normalized();
    }

    internal static Quaternion ShortestArcQuat(Vector3 from, Vector3 to)
    {
        Vector3 a = from.LengthSquared() > 1e-6f ? from.Normalized() : Vector3.Up;
        Vector3 b = to.LengthSquared() > 1e-6f ? to.Normalized() : Vector3.Up;
        float dot = Math.Clamp(a.Dot(b), -1f, 1f);
        if (dot > 0.999999f)
        {
            return Quaternion.Identity;
        }
        if (dot < -0.999999f)
        {
            Vector3 ortho = MathF.Abs(a.X) < 0.9f ? Vector3.Right : Vector3.Forward;
            Vector3 axis = a.Cross(ortho).Normalized();
            return new Quaternion(axis, MathF.PI);
        }
        Vector3 cross = a.Cross(b);
        return new Quaternion(cross.X, cross.Y, cross.Z, 1f + dot).Normalized();
    }

    internal static float ResolvePodRoleIndex(
        OrbitalPodKind podKind,
        int contenderId,
        int localId,
        int waveIndex,
        bool isImperialGear,
        CosmeticLoadout? contenderCosmetics = null)
    {
        if (podKind == OrbitalPodKind.Contender)
        {
            float fallback = contenderId == localId ? 0f : 1f;
            return CosmeticCatalog.ResolvePodRoleIndex(contenderCosmetics, fallback);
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
            Transform3D podXf = BuildPodTransform(pos, q, (OrbitalPodKind)dpe.PodKind);

            bool isImperial = dpe.WaveIndex > 0
                || (dpe.ModuleId is not null && Catalog.ModulesById.TryGetValue(dpe.ModuleId, out var ms) && ms.IsImperial);
            CosmeticLoadout? podCosmetics = isContender &&
                                            dpe.ContenderId >= 0 &&
                                            dpe.ContenderId < state.Contenders.Count
                ? state.Contenders[dpe.ContenderId].Cosmetics
                : null;
            float roleIdx = ResolvePodRoleIndex((OrbitalPodKind)dpe.PodKind, dpe.ContenderId, localId, dpe.WaveIndex, isImperial, podCosmetics);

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

    private Vector3? ResolveVisualMuzzleForShot(ShotFiredEvent shot)
    {
        var state = _activeConsumeState;
        if (state is null || shot.IsSpectatorShooter)
        {
            return null;
        }
        return ResolveAndRecordTailMuzzle(state, shot.ShooterId, shot.WeaponId, shot.TracerId);
    }

    private Vector3? ResolveAndRecordTailMuzzle(MatchState state, int contenderId, string weaponId, int tracerId)
    {
        if (contenderId < 0 || contenderId >= state.Contenders.Count)
        {
            return null;
        }

        var c = state.Contenders[contenderId];
        if (!string.Equals(c.Grid.Spec.Id, "manticore", StringComparison.Ordinal))
        {
            return null;
        }

        bool mountedOnTail = false;
        for (int i = 0; i < c.Grid.Mounted.Count; i++)
        {
            var m = c.Grid.Mounted[i];
            if (string.Equals(m.HardpointId, "hp.weapon.tail", StringComparison.Ordinal) &&
                string.Equals(m.Spec.Id, weaponId, StringComparison.Ordinal))
            {
                mountedOnTail = true;
                break;
            }
        }
        if (!mountedOnTail)
        {
            return null;
        }

        var vis = GetContenderVisual(contenderId);
        if (vis is null || !vis.TryGetMountedWeaponMuzzleWorld("hp.weapon.tail", out Vector3 muzzle))
        {
            return null;
        }

        if (tracerId != 0)
        {
            if (_snappedTracerOrigins.Count >= 128)
            {
                _snappedTracerOrigins.Clear();
            }
            _snappedTracerOrigins[tracerId] = muzzle;
        }
        return muzzle;
    }

    private Vector3? TryResolveFrame0TailTracerOrigin(MatchState state, in TracerEvent t)
    {
        if (t.Id != 0 && _snappedTracerOrigins.TryGetValue(t.Id, out Vector3 cached))
        {
            return cached;
        }

        int bestContenderId = -1;
        float bestHorizDistSq = float.MaxValue;
        for (int i = 0; i < state.Contenders.Count; i++)
        {
            var c = state.Contenders[i];
            if (!c.IsGroundedActive || !string.Equals(c.Grid.Spec.Id, "manticore", StringComparison.Ordinal))
            {
                continue;
            }

            float expectedY = c.Y + c.Grid.Spec.HalfHeight * 0.25f;
            if (MathF.Abs(t.StartY - expectedY) > 0.75f)
            {
                continue;
            }

            float dx = t.StartX - c.X;
            float dz = t.StartZ - c.Z;
            float horizSq = dx * dx + dz * dz;
            float maxRadius = MathF.Sqrt(c.Grid.Spec.HalfWidth * c.Grid.Spec.HalfWidth + c.Grid.Spec.HalfLength * c.Grid.Spec.HalfLength) + 1.0f;
            if (horizSq <= maxRadius * maxRadius && horizSq < bestHorizDistSq)
            {
                bestHorizDistSq = horizSq;
                bestContenderId = c.Id;
            }
        }

        return bestContenderId >= 0
            ? ResolveAndRecordTailMuzzle(state, bestContenderId, t.WeaponId, t.Id)
            : null;
    }

    private void SyncTracerBeams(MatchState state)
    {
        int beamIdx = 0;
        var tracers = state.Tracers;
        for (int i = 0; i < tracers.Count; i++)
        {
            var t = tracers[i];
            Vector3 start = TryResolveFrame0TailTracerOrigin(state, in t)
                ?? new Vector3(t.StartX, t.StartY, t.StartZ);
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
                    SubmitCapsuleBeam(ref beamIdx, start, end, isPd ? 0.042f : 0.032f, col, coreSharpness: 3.4f, coreRadiusFrac: 0.14f, tailFade: 1.0f);
                    break;
                }

                case WeaponVisualClass.Autocannon:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.042f, new Color(3.4f, 1.35f, 0.28f, 0.96f), coreSharpness: 3.4f, coreRadiusFrac: 0.14f, tailFade: 1.0f);
                    break;

                case WeaponVisualClass.Explosive:
                {
                    bool isRecoilless = string.Equals(t.WeaponId, "recoilless", StringComparison.Ordinal);
                    SubmitCapsuleBeam(ref beamIdx, start, end, isRecoilless ? 0.055f : 0.038f, new Color(3.6f, 1.45f, 0.32f, 0.96f), coreSharpness: 3.2f, coreRadiusFrac: 0.16f, tailFade: 1.0f);
                    break;
                }

                case WeaponVisualClass.ThermalBeam:
                {
                    bool isLance = string.Equals(t.WeaponId, "gilded_lance", StringComparison.Ordinal);
                    float outerR = isLance ? 0.085f : 0.055f;
                    Color beamCol = isLance
                        ? new Color(3.4f, 2.35f, 0.55f, 0.96f)
                        : new Color(0.55f, 2.80f, 3.60f, 0.96f);
                    SubmitCapsuleBeam(ref beamIdx, start, end, outerR, beamCol, coreSharpness: 3.6f, coreRadiusFrac: 0.16f, tailFade: 0.0f, pulsePhase: 12f);
                    break;
                }

                case WeaponVisualClass.GaussRail:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.065f, new Color(0.42f, 2.45f, 3.80f, 0.98f), coreSharpness: 3.8f, coreRadiusFrac: 0.14f, tailFade: 0.0f, pulsePhase: 18f);
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.14f, new Color(0.32f, 1.45f, 2.40f, 0.24f), coreSharpness: 4.5f, coreRadiusFrac: 0.10f, tailFade: 0.35f, pulsePhase: 24f);
                    break;

                case WeaponVisualClass.PlasmaPpc:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.095f, new Color(0.28f, 2.85f, 3.40f, 0.96f), coreSharpness: 3.0f, coreRadiusFrac: 0.18f, tailFade: 0.0f, pulsePhase: 14f);
                    break;

                case WeaponVisualClass.RocketSalvo:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.052f, new Color(3.6f, 1.65f, 0.38f, 0.94f), coreSharpness: 3.2f, coreRadiusFrac: 0.16f, tailFade: 1.0f);
                    break;

                case WeaponVisualClass.SwarmSmart:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.042f, new Color(1.65f, 3.20f, 0.58f, 0.95f), coreSharpness: 3.4f, coreRadiusFrac: 0.14f, tailFade: 1.0f);
                    break;
            }
        }

        for (int i = 0; i < _mirrorBeams.Count; i++)
        {
            var b = _mirrorBeams[i];
            SubmitCapsuleBeam(ref beamIdx, b.Start, b.End, b.Radius, b.HdrTint, b.CoreSharpness, b.CoreRadiusFrac, b.TailFade);
        }

        if (_vfxBeamWarmupFrames > 0)
        {
            if (beamIdx == 0)
            {
                _vfxBeamMm.SetInstanceTransform(0, new Transform3D(Basis.FromScale(new Vector3(0.001f, 0.001f, 0.001f)), _vfxWarmupPos));
                _vfxBeamMm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0f));
                _vfxBeamMm.SetInstanceCustomData(0, new Color(3.4f, 0.14f, 1.0f, 0f));
                beamIdx = 1;
            }
            _vfxBeamWarmupFrames--;
        }

        _activeBeamCount = beamIdx;
        _vfxBeamMm.VisibleInstanceCount = beamIdx;
        _vfxBeamMmi.Visible = beamIdx > 0;

        if (_snappedTracerOrigins.Count > 0)
        {
            if (tracers.Count == 0)
            {
                _snappedTracerOrigins.Clear();
            }
            else
            {
                _staleTracerOriginIds.Clear();
                foreach (int id in _snappedTracerOrigins.Keys)
                {
                    bool alive = false;
                    for (int i = 0; i < tracers.Count; i++)
                    {
                        if (tracers[i].Id == id)
                        {
                            alive = true;
                            break;
                        }
                    }
                    if (!alive)
                    {
                        _staleTracerOriginIds.Add(id);
                    }
                }
                for (int i = 0; i < _staleTracerOriginIds.Count; i++)
                {
                    _snappedTracerOrigins.Remove(_staleTracerOriginIds[i]);
                }
            }
        }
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

        if (_vfxTransientWarmupFrames > 0)
        {
            Transform3D warmupXf = new(Basis.FromScale(new Vector3(0.001f, 0.001f, 0.001f)), _vfxWarmupPos);
            if (sphereIdx == 0)
            {
                _vfxSphereMm.SetInstanceTransform(0, warmupXf);
                _vfxSphereMm.SetInstanceCustomData(0, new Color(0f, 0f, 0f, 0f));
                sphereIdx = 1;
            }
            if (ringIdx == 0)
            {
                _vfxRingMm.SetInstanceTransform(0, warmupXf);
                _vfxRingMm.SetInstanceCustomData(0, new Color(0f, 0f, 0f, 0f));
                ringIdx = 1;
            }
            _vfxTransientWarmupFrames--;
        }

        _vfxSphereMm.VisibleInstanceCount = sphereIdx;
        _vfxSphereMmi.Visible = sphereIdx > 0;
        _vfxRingMm.VisibleInstanceCount = ringIdx;
        _vfxRingMmi.Visible = ringIdx > 0;
    }

    /// <summary>
    /// Pre-warms <c>volumetric_capsule_beam.gdshader</c> and <see cref="_vfxMat"/> for 2 cold frames
    /// using tiny 0.001-scale alpha-0 instances before combat begins.
    /// </summary>
    public void PrewarmVfxShaders(Vector3 nearPos, Vector3 camForward)
    {
        if (_hasPrewarmedVfx)
        {
            return;
        }
        _hasPrewarmedVfx = true;
        Vector3 fwd = camForward.LengthSquared() > 1e-4f ? camForward.Normalized() : Vector3.Forward;
        _vfxWarmupPos = nearPos + fwd * 4f + new Vector3(0f, 1.5f, 0f);
        _vfxBeamWarmupFrames = 2;
        _vfxTransientWarmupFrames = 2;
        _podBowShockWarmupFrames = 2;

        Transform3D warmupXf = new(Basis.FromScale(new Vector3(0.001f, 0.001f, 0.001f)), _vfxWarmupPos);
        if (_podBowShockMm is not null && _podBowShockMm.VisibleInstanceCount == 0)
        {
            _podBowShockMm.SetInstanceTransform(0, warmupXf);
            _podBowShockMm.SetInstanceCustomData(0, new Color(0f, 0f, 0f, 0f));
            _podBowShockMm.VisibleInstanceCount = 1;
            _podBowShockMmi.Visible = true;
        }
        if (_vfxBeamMm is not null && _vfxBeamMm.VisibleInstanceCount == 0)
        {
            _vfxBeamMm.SetInstanceTransform(0, warmupXf);
            _vfxBeamMm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0f));
            _vfxBeamMm.SetInstanceCustomData(0, new Color(3.4f, 0.14f, 1.0f, 0f));
            _vfxBeamMm.VisibleInstanceCount = 1;
            _vfxBeamMmi.Visible = true;
        }
        if (_vfxSphereMm is not null && _vfxSphereMm.VisibleInstanceCount == 0)
        {
            _vfxSphereMm.SetInstanceTransform(0, warmupXf);
            _vfxSphereMm.SetInstanceCustomData(0, new Color(0f, 0f, 0f, 0f));
            _vfxSphereMm.VisibleInstanceCount = 1;
            _vfxSphereMmi.Visible = true;
        }
        if (_vfxRingMm is not null && _vfxRingMm.VisibleInstanceCount == 0)
        {
            _vfxRingMm.SetInstanceTransform(0, warmupXf);
            _vfxRingMm.SetInstanceCustomData(0, new Color(0f, 0f, 0f, 0f));
            _vfxRingMm.VisibleInstanceCount = 1;
            _vfxRingMmi.Visible = true;
        }
    }

    private void EmitContinuousActorParticles(
        IClientArenaSession session,
        float alpha,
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

            if (state.IsContenderWadingInWater(c) && c.Speed > 2.0f)
            {
                float nextSplash = _waterSplashNextTime.GetValueOrDefault(key);
                if (_vfxClock >= nextSplash)
                {
                    _waterSplashNextTime[key] = _vfxClock + 0.08f; // ~12.5 Hz
                    Vector3 splashPos = pos;
                    splashPos.Y = state.Terrain.SampleHeight(pos.X, pos.Z) + 0.14f;
                    Vector3 vel = new(c.VelX, 0f, c.VelZ);
                    _particles.EmitWaterSplash(
                        splashPos,
                        vel,
                        Math.Clamp(c.Speed / 12f, 0.6f, 1.5f),
                        camPos,
                        hasCam);
                }
            }
            else if ((c.Grid.Spec.Mobility == MobilityKind.Wheeled || c.Grid.Spec.Mobility == MobilityKind.Tracked) &&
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

            if (thermalRatio >= 0.72f)
            {
                float nextVent = _thermalVentNextTime.GetValueOrDefault(key);
                if (_vfxClock >= nextVent)
                {
                    _thermalVentNextTime[key] = _vfxClock + (thermalRatio >= 0.90f ? 0.09f : 0.13f);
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

            if (thermalRatio >= 0.72f)
            {
                float nextVent = _thermalVentNextTime.GetValueOrDefault(key);
                if (_vfxClock >= nextVent)
                {
                    _thermalVentNextTime[key] = _vfxClock + (thermalRatio >= 0.90f ? 0.08f : 0.11f);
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
                _particles.RetirePodReentryRibbon(pod.PodId);
                continue;
            }
            if (!session.TryGetInterpolatedPodPose(pod.PodId, alpha, out var sysPos, out _, out var sysVel))
            {
                _particles.RetirePodReentryRibbon(pod.PodId);
                continue;
            }
            bool isContender = pod.PodKind == OrbitalPodKind.Contender;
            bool isLocal = isContender && pod.ContenderId == localId;
            Vector3 podPos = new(sysPos.X, sysPos.Y, sysPos.Z);
            Vector3 podVel = new(sysVel.X, sysVel.Y, sysVel.Z);
            Vector3 podUp = ResolvePodVisualUp(pod.Phase, pod.BurnElapsed, pod.LastAgl, podVel);
            float speed = podVel.Length();
            if (pod.Phase == OrbitalPodPhase.RetroBurn)
            {
                _particles.RetirePodReentryRibbon(pod.PodId);
                float nextBurn = _podRetroNextTime.GetValueOrDefault(pod.PodId);
                if (_vfxClock >= nextBurn)
                {
                    _podRetroNextTime[pod.PodId] = _vfxClock + (isLocal ? 0.045f : 0.065f);
                    _particles.EmitPodRetroBurn(
                        podPos,
                        pod.LastAgl,
                        sampleGroundTint(podPos.X, podPos.Z),
                        podUp,
                        isContender,
                        isLocal,
                        camPos,
                        hasCam);
                }
            }
            else if (pod.HeatGlow > 0.08f && speed > 18f)
            {
                float nextStreak = _podStreakNextTime.GetValueOrDefault(pod.PodId);
                bool emitSparks = _vfxClock >= nextStreak;
                if (emitSparks)
                {
                    _podStreakNextTime[pod.PodId] = _vfxClock + 0.085f;
                }
                _particles.EmitPodReentryRibbon(pod.PodId, podPos, podVel, podUp, pod.HeatGlow, isContender, camPos, hasCam, emitSparks);
            }
            else
            {
                _particles.RetirePodReentryRibbon(pod.PodId);
            }
        }

        // Subtle rising flare shimmer on fresh GroundDrops
        var drops = state.GroundDrops;
        for (int i = 0; i < drops.Count; i++)
        {
            var d = drops[i];
            if (d.PickedUp || !d.HasPayload)
            {
                continue;
            }
            if (!_dropVisuals.TryGetValue(d.Id, out var dEntry))
            {
                continue;
            }
            if (!d.IsContested && (_lastSyncElapsed - dEntry.FirstSeenAt) > 25f)
            {
                continue;
            }
            Vector3 dropPos = new(d.X, dEntry.BaseY + (dEntry.IsModule ? dEntry.GearYOffset + 0.56f : d.Chassis!.HalfHeight * 1.44f + 0.14f), d.Z);
            float maxShimmerSq = d.IsContested ? 360f * 360f : 140f * 140f;
            if (hasCam && dropPos.DistanceSquaredTo(camPos) > maxShimmerSq)
            {
                continue;
            }
            float nextShim = _dropShimmerNextTime.GetValueOrDefault(d.Id);
            if (_vfxClock >= nextShim)
            {
                _dropShimmerNextTime[d.Id] = _vfxClock + 0.42f;
                _gpuSparks.EmitDropFlareShimmer(dropPos, ResolveDropBeaconShimmerColor(d));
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
