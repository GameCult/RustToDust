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
        Dome,
        Ring,
        MachRing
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
        public float Seed;
        public float Intensity;
    }

    private struct MuzzlePetalEntry
    {
        public Transform3D AnchorXf;
        public Vector3 Scale;
        public Color Tint;
        public float Seed;
        public float Intensity;
        public float TempBias;
        public float Age;
        public float Lifetime;
    }

    private struct TracerFlightState
    {
        public float Age;
        public float FlightDuration;
        public float Ttl;
        public float DistM;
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

    private struct FallingLanternEntry
    {
        public MeshInstance3D MeshInstance;
        public Basis BaseBasis;
        public Vector3 BasePos;
        public Vector3 FallAxis;
        public Vector3 FallDir;
        public float PoleHeightM;
        public float Age;
        public bool Active;
        public bool GroundHitEmitted;
    }

    private const int MaxFallingLanterns = 16;
    private const float LanternFallDuration = 0.75f;
    private const float LanternBounceDuration = 0.18f;
    private const float LanternHoldDuration = 3.00f;
    private const float LanternSinkDuration = 0.85f;
    private const float LanternTotalToppleDuration = LanternFallDuration + LanternBounceDuration + LanternHoldDuration + LanternSinkDuration;
    private static readonly float LanternMaxFallAngleRad = Mathf.DegToRad(84f);
    private static readonly float LanternBounceAngleRad = Mathf.DegToRad(4.0f);

    private const int MaxVfxBeams = 512;
    private const int MaxVfxDomes = 64;
    private const int MaxVfxRings = 192;
    private const int MaxMuzzlePetals = 192;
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
    private BuildingCollapseRenderer _buildingCollapse = null!;
    private PersistentRubblePool _rubblePool = null!;
    private MeshInstance3D _safeRingMesh = null!;
    private ImmediateMesh _safeRingImm = null!;
    private MeshInstance3D? _stadiumFootballMeshNode;

    // Pooled weapon VFX MultiMeshes (analytic volumetric capsule beams, 3D muzzle flash petals, shockwave domes/skirts/Mach rings)
    private ShaderMaterial _shockwaveMat = null!;
    private ShaderMaterial _muzzlePetalMat = null!;
    private ShaderMaterial _vfxBeamMat = null!;
    private MultiMesh _vfxBeamMm = null!;
    private MultiMeshInstance3D _vfxBeamMmi = null!;
    private MultiMesh _shockDomeMm = null!;
    private MultiMeshInstance3D _shockDomeMmi = null!;
    private MultiMesh _shockRingMm = null!;
    private MultiMeshInstance3D _shockRingMmi = null!;
    private MultiMesh _muzzlePetalMm = null!;
    private MultiMeshInstance3D _muzzlePetalMmi = null!;
    private readonly List<TransientVfx> _transientVfx = new(192);
    private readonly List<MuzzlePetalEntry> _muzzlePetals = new(MaxMuzzlePetals);
    private readonly Dictionary<int, TracerFlightState> _tracerFlights = new(64);
    private readonly List<int> _staleTracerFlightIds = new();
    private readonly ClientOrdnanceMirror _ordnanceMirror = new();
    private readonly List<(Transform3D Xf, Color Col)> _mirrorSpheres = new(32);
    private readonly List<(Transform3D Xf, Color Col)> _mirrorRings = new(128);
    private readonly List<ClientOrdnanceMirror.ActiveBeamSpec> _mirrorBeams = new(64);
    private int _activeBeamCount;
    private int _vfxBeamWarmupFrames;
    private int _vfxTransientWarmupFrames;
    private int _vfxPetalWarmupFrames;
    private uint _vfxSeedRng = 0x51F3A71Cu;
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
    private WorldPropRenderer? _worldPropRenderer;
    private ArenaAudioSystem? _audio;
    private CameraJuiceState? _cameraJuice;
    private Func<System.Numerics.Vector3>? _getCameraShakeListenerPos;
    private TerrainField? _activeTerrain;
    private bool _physicsDebrisGarnishEnabled = GraphicsSettings.DefaultPhysicsDebrisGarnish;
    private Node3D _fallingTreesGroup = null!;
    private readonly FallingTreeEntry[] _fallingTrees = new FallingTreeEntry[MaxFallingTrees];
    private Node3D _fallingLanternsGroup = null!;
    private readonly FallingLanternEntry[] _fallingLanterns = new FallingLanternEntry[MaxFallingLanterns];
    private ArrayMesh? _debrisFortressStoneMesh;
    private ArrayMesh? _debrisStoneMesh;
    private ArrayMesh? _debrisBrickMesh;
    private ArrayMesh? _debrisSlateMesh;
    private ArrayMesh? _debrisSteelMesh;
    private ArrayMesh? _debrisWoodMesh;
    private ArrayMesh? _debrisPaintedMetalMesh;
    private ArrayMesh? _debrisDarkChunkMesh;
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
    private bool _cleanCaptureMode;

    public bool CleanCaptureMode => _cleanCaptureMode;

    public void SetCleanCaptureMode(bool enabled)
    {
        if (_cleanCaptureMode == enabled)
        {
            return;
        }
        _cleanCaptureMode = enabled;
        ApplyCleanCaptureVisibility();
    }

    private void ApplyCleanCaptureVisibility()
    {
        bool showGameplay = !_cleanCaptureMode;
        if (_floodlights is not null)
        {
            if (!showGameplay)
            {
                _floodlights.Clear();
            }
            _floodlights.Visible = showGameplay;
        }
        if (_cameraDrones is not null)
        {
            if (!showGameplay)
            {
                _cameraDrones.Clear();
            }
            _cameraDrones.Visible = showGameplay;
        }
        if (_safeRingMesh is not null)
        {
            _safeRingMesh.Visible = showGameplay;
            if (showGameplay)
            {
                _lastSafeRingRadius = -1f;
            }
        }
        if (_actorsGroup is not null)
        {
            _actorsGroup.Visible = showGameplay;
        }
        if (_partPool is not null)
        {
            _partPool.Visible = showGameplay;
        }
        if (_stadiumFootballMeshNode is not null)
        {
            _stadiumFootballMeshNode.Visible = showGameplay;
        }
        if (!showGameplay)
        {
            HideHeadlightRig();
        }
    }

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
    public BuildingCollapseRenderer BuildingCollapse => _buildingCollapse;
    public PersistentRubblePool RubblePool => _rubblePool;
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
        _physicsDebrisGarnishEnabled = settings.PhysicsDebrisGarnish;
        _floodlights?.ApplyGraphicsSettings(settings);
        _cameraDrones?.ApplyGraphicsSettings(settings);
        _gpuSparks?.ApplyGraphicsSettings(settings);
    }

    public VehicleVisualInstance? GetContenderVisual(int contenderId) =>
        _contenderVisuals.TryGetValue(contenderId, out var vis) ? vis.Visual : null;

    public VehicleVisualInstance? GetSpectatorVisual(int spectatorId) =>
        _spectatorVisuals.TryGetValue(spectatorId, out var vis) ? vis.Visual : null;

    public bool TryGetSnappedTracerOrigin(int tracerId, out Vector3 originWorld)
    {
        if (tracerId != 0 && _snappedTracerOrigins.TryGetValue(tracerId, out originWorld))
        {
            return true;
        }
        originWorld = default;
        return false;
    }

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

    internal int ActiveFallingLanternCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _fallingLanterns.Length; i++)
            {
                if (_fallingLanterns[i].Active) count++;
            }
            return count;
        }
    }

    public void BindFoliageRenderer(FoliageRenderer foliage) => _foliage = foliage;
    public void BindWorldPropRenderer(WorldPropRenderer worldPropRenderer) => _worldPropRenderer = worldPropRenderer;
    public void BindAudioSystem(ArenaAudioSystem audio) => _audio = audio;
    public void BindCameraJuice(CameraJuiceState cameraJuice, Func<System.Numerics.Vector3>? getListenerPos = null)
    {
        _cameraJuice = cameraJuice;
        _getCameraShakeListenerPos = getListenerPos;
    }
    public void BindWorldCityRenderer(WorldCityRenderer worldCity) => _buildingCollapse?.BindWorldCityRenderer(worldCity);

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
        _fallingLanternsGroup = new Node3D { Name = "FallingLanterns" };
        _partPool = new MultiMeshPartPool { Name = "PartPool" };
        _pomDecals = new PomDecalPool { Name = "PomDecals" };
        _debris = new DebrisSystem { Name = "Debris" };
        _particles = new ParticlePool { Name = "ParticlePool" };
        _gpuSparks = new GpuSparksSystem { Name = "GpuSparks" };
        _floodlights = new FloodlightRenderer { Name = "Floodlights" };
        _cameraDrones = new CameraDroneRenderer { Name = "CameraDrones" };
        _desertOutposts = new DesertOutpostRenderer { Name = "DesertOutposts" };
        _buildingCollapse = new BuildingCollapseRenderer { Name = "BuildingCollapse" };
        _buildingCollapse.BindVolumetrics(_volumetrics);
        _buildingCollapse.BindGpuSparks(_gpuSparks);
        _buildingCollapse.OnAssemblyDetached += OnBuildingAssemblyDetached;
        _buildingCollapse.OnAssemblySlam += OnBuildingAssemblySlam;
        _rubblePool = new PersistentRubblePool { Name = "PersistentRubblePool" };
        _particles.BindTargets(_volumetrics, _gpuSparks);
        AddChild(_staticGroup);
        AddChild(_actorsGroup);
        AddChild(_fallingTreesGroup);
        AddChild(_fallingLanternsGroup);
        AddChild(_partPool);
        AddChild(_pomDecals);
        AddChild(_debris);
        AddChild(_particles);
        AddChild(_gpuSparks);
        AddChild(_floodlights);
        AddChild(_cameraDrones);
        AddChild(_desertOutposts);
        AddChild(_buildingCollapse);
        AddChild(_rubblePool);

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

        for (int i = 0; i < _fallingLanterns.Length; i++)
        {
            var mi = new MeshInstance3D
            {
                Name = $"FallingLantern_{i}",
                Visible = false,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
            };
            _fallingLanternsGroup.AddChild(mi);
            _fallingLanterns[i].MeshInstance = mi;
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
        Shader shockShader = GD.Load<Shader>("res://shockwave_cone.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://shockwave_cone.gdshader");
        _shockwaveMat = new ShaderMaterial { Shader = shockShader };

        Shader petalShader = GD.Load<Shader>("res://muzzle_flash_petal.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://muzzle_flash_petal.gdshader");
        _muzzlePetalMat = new ShaderMaterial { Shader = petalShader };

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

        _shockDomeMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            Mesh = BuildShockDomeMesh(),
            InstanceCount = MaxVfxDomes,
            VisibleInstanceCount = 0
        };
        _shockDomeMmi = new MultiMeshInstance3D
        {
            Name = "VfxShockDomes",
            Multimesh = _shockDomeMm,
            MaterialOverride = _shockwaveMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_shockDomeMmi);

        _shockRingMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            Mesh = BuildShockRingMesh(),
            InstanceCount = MaxVfxRings,
            VisibleInstanceCount = 0
        };
        _shockRingMmi = new MultiMeshInstance3D
        {
            Name = "VfxShockRings",
            Multimesh = _shockRingMm,
            MaterialOverride = _shockwaveMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_shockRingMmi);

        _muzzlePetalMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            Mesh = BuildMuzzlePetalMesh(),
            InstanceCount = MaxMuzzlePetals,
            VisibleInstanceCount = 0
        };
        _muzzlePetalMmi = new MultiMeshInstance3D
        {
            Name = "VfxMuzzlePetals",
            Multimesh = _muzzlePetalMm,
            MaterialOverride = _muzzlePetalMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_muzzlePetalMmi);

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

        Shader ballShader = GD.Load<Shader>("res://soccer_ball.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://soccer_ball.gdshader");
        var ballMat = new ShaderMaterial { Shader = ballShader };
        var ballMesh = new SphereMesh
        {
            Radius = SionStadiumFootball.BallRadius,
            Height = SionStadiumFootball.BallRadius * 2f,
            RadialSegments = 36,
            Rings = 20
        };
        _stadiumFootballMeshNode = new MeshInstance3D
        {
            Name = "StadeTourbillonFootball",
            Mesh = ballMesh,
            MaterialOverride = ballMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_stadiumFootballMeshNode);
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

    public void Sync(IClientArenaSession session, float elapsedSeconds, float dt = 1f / 60f, float alpha = 1f, int excludedDroneId = -1)
    {
        var state = session.ViewState;
        _activeTerrain = state.Terrain;
        if (!ReferenceEquals(_builtForState, state))
        {
            RebuildStaticArena(state);
            ClearDynamicVisuals();
            _worldPropRenderer?.SyncCuratedPropStates(state.SionCuratedProps);
            _worldPropRenderer?.SyncStreetLanternStates(state.SionCuratedProps);
            if (state.SionCity is not null)
            {
                var buildings = state.SionCity.Catalog.Buildings;
                for (int i = 0; i < buildings.Count; i++)
                {
                    ushort bId = buildings[i].BuildingId;
                    ulong mask = state.SionCity.GetCollapsedMask(bId);
                    if (mask != 0UL)
                    {
                        _rubblePool.SeedLateJoinCollapsedBuilding(state.SionCity.Catalog, bId, mask, state.Terrain);
                    }
                }
            }
            _builtForState = state;
        }

        Camera3D? cam = GetViewport()?.GetCamera3D();
        bool hasCam = cam is not null && cam.IsInsideTree();
        Vector3 camPos = hasCam ? cam!.GlobalPosition : Vector3.Zero;

        _partPool.BeginFrame(hasCam ? cam : null);
        if (_cleanCaptureMode)
        {
            _partPool.EndFrame();
            ApplyCleanCaptureVisibility();
            return;
        }
        UpdateSafeCircleRing(state.Terrain, state.Spectators.SafeCenterX, state.Spectators.SafeCenterZ, state.Spectators.SafeRadius);
        SyncContenders(session, dt, alpha, hasCam, camPos);
        SyncSpectators(session, elapsedSeconds, dt, alpha, hasCam, camPos);
        SyncGroundDrops(state, elapsedSeconds, hasCam, camPos);
        SyncStadiumFootball(state, alpha);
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
        StepFallingLanterns(dt, camPos, hasCam);
        _buildingCollapse.Step(dt, state.Terrain);
        _rubblePool.Step(dt, state.Terrain, camPos, hasCam);
        _floodlights.Sync(state, dt, camPos, hasCam);
        _cameraDrones.Sync(session, dt, alpha, cam, hasCam, camPos, _gpuSparks, excludedDroneId);

        SyncTracerBeams(state, dt);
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
        bool hadShotEvent = false;
        try
        {
            _particles.ConsumeEvents(
                session,
                events,
                camPos,
                hasCam,
                sampleGroundTint,
                _resolveMuzzleDelegate);

            for (int i = 0; i < events.Count; i++)
            {
                if (events[i] is ShotFiredEvent)
                {
                    hadShotEvent = true;
                    break;
                }
            }
        }
        finally
        {
            _activeConsumeState = null;
        }
        if (hadShotEvent)
        {
            SyncTracerBeams(state, 0f);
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
                Shape = spec.IsSphere ? VfxShape.Dome : VfxShape.Ring,
                Position = spec.Position,
                Velocity = spec.Velocity,
                BaseRotation = spec.Rotation,
                StartScale = spec.StartScale,
                EndScale = spec.EndScale,
                ColorStart = spec.ColorStart,
                ColorEnd = spec.ColorEnd,
                Age = 0f,
                Lifetime = spec.Lifetime,
                Seed = NextVfxSeed(),
                Intensity = 1.6f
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
        if (!_cleanCaptureMode)
        {
            ConsumeFloodlightEvents(state, events, camPos, hasCam);
        }
        ConsumeCuratedPropEvents(state, events, camPos, hasCam);
        if (!_cleanCaptureMode)
        {
            ConsumeCameraDroneEvents(events, camPos, hasCam);
        }
        ConsumeStadiumGoalEvents(events, camPos, hasCam);
        bool repairedThisBatch = false;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is ArenaRepairEvent && !repairedThisBatch)
            {
                repairedThisBatch = true;
                ClearFallingTrees();
                ClearFallingLanterns();
                _buildingCollapse.ClearAll();
                _rubblePool.ClearAll();
                _worldPropRenderer?.RepairAllCuratedProps();
                _worldPropRenderer?.RepairAllStreetLanterns();
            }
            if (events[i] is MatchResetEvent)
            {
                ClearFallingLanterns();
                _buildingCollapse.ClearAll();
                _rubblePool.ClearAll();
                _worldPropRenderer?.SyncCuratedPropStates(state.SionCuratedProps);
                _worldPropRenderer?.SyncStreetLanternStates(state.SionCuratedProps);
            }
        }
        UpdateExplosiveRingsAndCores(events, stepDt);
        _particles.AdvanceAndCommit(stepDt);
        _volumetrics.Step(stepDt);
    }

    private void OnBuildingAssemblyDetached(AssemblyDetachedInfo info)
    {
        _audio?.PlayBuildingCollapseGroan(info.SeamPosition, info.CollapseStrength);
    }

    private void OnBuildingAssemblySlam(AssemblySlamInfo info)
    {
        Camera3D? cam = GetViewport()?.GetCamera3D();
        bool hasCam = cam is not null && cam.IsInsideTree();
        Vector3 camPos = hasCam ? cam!.GlobalPosition : Vector3.Zero;

        _rubblePool.SpawnSecondaryFracture(in info, _activeTerrain, camPos, hasCam);

        float momentumStrength = Math.Clamp((info.EstimatedMassKg * info.ImpactSpeed) / 180_000f, 0.35f, 1.45f);
        _audio?.PlayBuildingCollapseImpact(info.SlamPosition, momentumStrength);

        if (_cameraJuice is not null)
        {
            var listenerPos = _getCameraShakeListenerPos is not null
                ? _getCameraShakeListenerPos()
                : new System.Numerics.Vector3(camPos.X, camPos.Y, camPos.Z);
            _cameraJuice.ApplyBuildingSlamShake(
                new System.Numerics.Vector3(info.SlamPosition.X, info.SlamPosition.Y, info.SlamPosition.Z),
                listenerPos,
                info.EstimatedMassKg,
                info.ImpactSpeed);
        }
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

                _buildingCollapse.SpawnFromFractureEvent(state, bfe);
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

    private static ArrayMesh BuildArchitecturalChunkMesh(Color linearAlbedo, float roughness, bool flatSlab, float bandOffset = 0f)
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
        var uv1 = new Vector2(linearAlbedo.B, bandOffset + roughness);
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

    private void ConsumeCuratedPropEvents(MatchState state, IReadOnlyList<ISimEvent> events, Vector3 camPos, bool hasCam)
    {
        const int MaxVfxBurstsPerFrame = 6;
        const int MaxDebrisChunksPerFrame = 40;
        int vfxBursts = 0;
        int debrisChunks = 0;

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not CuratedPropStateEvent ev)
            {
                continue;
            }

            bool isStreetLantern = SionCuratedPropDestructionState.IsStreetLanternPropId(ev.PropId);
            var newState = (CuratedPropState)ev.State;
            bool isDestroyed = !ev.IsCrackOnly && newState == CuratedPropState.Destroyed;
            if (isDestroyed)
            {
                // Always hide destroyed props/lanterns in O(1) regardless of distance or VFX budget.
                if (isStreetLantern)
                {
                    _worldPropRenderer?.ApplyStreetLanternDestroyed(
                        SionCuratedPropDestructionState.GetStreetLanternIndex(ev.PropId));
                }
                else
                {
                    _worldPropRenderer?.ApplyCuratedPropState(ev.PropId, CuratedPropState.Destroyed);
                }
            }

            var matClass = (CuratedPropMaterial)ev.Material;
            if (matClass == CuratedPropMaterial.Indestructible)
            {
                continue;
            }

            Vector3 burstPos = new(ev.ImpactX, ev.ImpactY, ev.ImpactZ);
            Vector3 sparkHeadPos = Vector3.Zero;
            bool hasSparkHead = false;
            bool spawnedTopplePole = false;
            float scaleHint = 1.0f;

            if (isStreetLantern)
            {
                int lanternIdx = SionCuratedPropDestructionState.GetStreetLanternIndex(ev.PropId);
                if (_worldPropRenderer is not null &&
                    _worldPropRenderer.TryGetStreetLanternTransform(lanternIdx, out var lanternXf, out float lanternH))
                {
                    burstPos = lanternXf.Origin + Vector3.Up * 0.65f;
                    sparkHeadPos = lanternXf.Origin + Vector3.Up * (lanternH * 0.96f);
                    hasSparkHead = true;
                    if (isDestroyed &&
                        _worldPropRenderer.GetStreetLanternMesh() is { } lanternMesh)
                    {
                        spawnedTopplePole = TrySpawnFallingPoleMesh(
                            lanternMesh,
                            _worldPropRenderer.GetStreetLanternMaterial(),
                            lanternXf,
                            lanternH,
                            ev.ImpactX,
                            ev.ImpactZ,
                            camPos,
                            hasCam);
                    }
                }
            }
            else if (_worldPropRenderer is not null &&
                     _worldPropRenderer.TryGetCuratedPropMeta(ev.PropId, out var meta, out var propWorldPos))
            {
                if (!ev.IsCrackOnly || ev.IsTrample)
                {
                    burstPos = propWorldPos + Vector3.Up * MathF.Min(meta.HeightY * 0.45f, 1.35f);
                }
                scaleHint = Math.Clamp(MathF.Max(meta.BoundingRadiusXZ, meta.HeightY * 0.5f) * 0.45f, 0.55f, 1.65f);

                if (isDestroyed &&
                    _worldPropRenderer.TryGetCuratedPropToppleVisual(
                        ev.PropId,
                        out var poleMesh,
                        out var poleXf,
                        out float poleHeightY,
                        out _) &&
                    poleMesh is not null)
                {
                    spawnedTopplePole = TrySpawnFallingPoleMesh(
                        poleMesh,
                        materialOverride: null,
                        poleXf,
                        poleHeightY,
                        ev.ImpactX,
                        ev.ImpactZ,
                        camPos,
                        hasCam);
                    sparkHeadPos = poleXf.Origin + Vector3.Up * (MathF.Max(2.5f, poleHeightY) * 0.92f);
                    hasSparkHead = true;
                }
            }

            if (!burstPos.IsFinite())
            {
                continue;
            }

            _audio?.PlayCuratedPropShatter(burstPos, matClass, ev.IsExplosive, ev.IsCrackOnly);

            if (hasCam && burstPos.DistanceSquaredTo(camPos) > 260f * 260f)
            {
                continue;
            }

            if (vfxBursts < MaxVfxBurstsPerFrame)
            {
                vfxBursts++;
                if (isStreetLantern || spawnedTopplePole)
                {
                    // Crisp yellow-white electric sparks at lamp head + base snap
                    _particles.EmitStreetLanternSparkBurst(
                        burstPos,
                        sparkHeadPos,
                        hasSparkHead,
                        ev.IsCrackOnly,
                        camPos,
                        hasCam);
                }
                else
                {
                    _particles.EmitCuratedPropBurst(burstPos, matClass, ev.IsExplosive, ev.IsCrackOnly, camPos, hasCam);
                }

                if (!ev.IsCrackOnly && ev.IsExplosive)
                {
                    float blastScale = Math.Clamp(scaleHint * 2.2f, 2.0f, 4.2f);
                    AddTransient(new TransientVfx
                    {
                        Shape = VfxShape.Dome,
                        Position = burstPos,
                        Velocity = Vector3.Up * 1.4f,
                        BaseRotation = Basis.Identity,
                        StartScale = new Vector3(0.5f, 0.5f, 0.5f),
                        EndScale = new Vector3(blastScale, blastScale * 0.85f, blastScale),
                        ColorStart = new Color(4.8f, 2.7f, 0.95f, 0.92f),
                        ColorEnd = new Color(1.4f, 0.32f, 0.06f, 0.0f),
                        Age = 0f,
                        Lifetime = 0.28f,
                        Seed = NextVfxSeed(),
                        Intensity = 1.6f
                    });
                    AddTransient(new TransientVfx
                    {
                        Shape = VfxShape.Ring,
                        Position = burstPos + Vector3.Up * 0.15f,
                        Velocity = Vector3.Zero,
                        BaseRotation = Basis.Identity,
                        StartScale = new Vector3(0.6f, 0.6f, 0.6f),
                        EndScale = new Vector3(blastScale * 1.35f, 1.0f, blastScale * 1.35f),
                        ColorStart = new Color(3.6f, 2.1f, 0.85f, 0.82f),
                        ColorEnd = new Color(0.8f, 0.25f, 0.08f, 0.0f),
                        Age = 0f,
                        Lifetime = 0.34f,
                        Seed = NextVfxSeed(),
                        Intensity = 1.3f
                    });
                }
            }

            if (isStreetLantern || spawnedTopplePole)
            {
                continue;
            }

            float propImpulseScale = ev.IsCrackOnly
                ? 0.65f
                : (matClass is CuratedPropMaterial.Vehicle or CuratedPropMaterial.Industrial
                    ? (ev.IsExplosive ? 1.35f : 1.10f)
                    : (matClass == CuratedPropMaterial.HeavyStone ? 0.90f : 1.05f));

            bool launchedPropParts = false;
            if (isDestroyed &&
                _physicsDebrisGarnishEnabled &&
                _worldPropRenderer is not null &&
                _worldPropRenderer.TryExtractPropComponentMeshes(ev.PropId, out var propParts, out var propBaseXf))
            {
                _rubblePool.SpawnPropComponentDebris(
                    propParts,
                    propBaseXf,
                    burstPos,
                    Vector3.Up * (ev.IsExplosive ? 2.6f : 1.3f),
                    propImpulseScale);
                launchedPropParts = true;
            }

            int remainingChunks = MaxDebrisChunksPerFrame - debrisChunks;
            if (remainingChunks <= 0)
            {
                continue;
            }

            int desiredChunks = ev.IsCrackOnly
                ? 4
                : (launchedPropParts
                    ? 6
                    : matClass switch
                    {
                        CuratedPropMaterial.LightStreet => 6,
                        CuratedPropMaterial.TimberMarket => 9,
                        CuratedPropMaterial.Vehicle => ev.IsExplosive ? 11 : 9,
                        CuratedPropMaterial.HeavyStone => 9,
                        CuratedPropMaterial.Industrial => ev.IsExplosive ? 11 : 9,
                        _ => 5
                    });
            int spawnCount = Math.Min(desiredChunks, remainingChunks);
            debrisChunks += spawnCount;

            (ArrayMesh primaryMesh, ArrayMesh secondaryMesh) = ResolveCuratedPropDebrisMeshes(matClass);
            float impulseScale = propImpulseScale;
            bool scorch = !ev.IsCrackOnly && (ev.IsExplosive || matClass is CuratedPropMaterial.Vehicle or CuratedPropMaterial.Industrial);
            float spreadXz = ev.IsCrackOnly ? 0.85f : 1.55f * scaleHint;

            for (int k = 0; k < spawnCount; k++)
            {
                ArrayMesh chunkMesh = (k % 3 == 0) ? secondaryMesh : primaryMesh;
                Vector3 off = new(
                    (NextCityDebrisFloat() - 0.5f) * spreadXz,
                    0.15f + NextCityDebrisFloat() * (ev.IsCrackOnly ? 0.7f : 1.3f * scaleHint),
                    (NextCityDebrisFloat() - 0.5f) * spreadXz);
                float baseScale = ev.IsCrackOnly
                    ? (0.18f + NextCityDebrisFloat() * 0.16f)
                    : (0.28f + NextCityDebrisFloat() * 0.42f) * Math.Clamp(scaleHint, 0.75f, 1.35f);
                float sx = baseScale * (0.85f + NextCityDebrisFloat() * 0.5f);
                float sy = baseScale * (matClass == CuratedPropMaterial.TimberMarket ? 0.45f : 0.70f);
                float sz = baseScale * (0.85f + NextCityDebrisFloat() * 0.5f);
                Basis rot = Basis.FromEuler(new Vector3(
                    NextCityDebrisFloat() * MathF.Tau,
                    NextCityDebrisFloat() * MathF.Tau,
                    NextCityDebrisFloat() * MathF.Tau)).Scaled(new Vector3(sx, sy, sz));
                _debris.SpawnDetachedPart(
                    chunkMesh,
                    new Transform3D(rot, burstPos + off),
                    burstPos,
                    Vector3.Up * (ev.IsCrackOnly ? 1.2f : (ev.IsExplosive ? 3.8f : 2.2f)),
                    roleIndex: 2f,
                    impulseScale: impulseScale,
                    applyScorch: scorch,
                    lifetime: ev.IsCrackOnly ? 2.6f : 4.6f);
            }
        }
    }

    private (ArrayMesh Primary, ArrayMesh Secondary) ResolveCuratedPropDebrisMeshes(CuratedPropMaterial material) => material switch
    {
        CuratedPropMaterial.TimberMarket => (
            _debrisWoodMesh ??= BuildArchitecturalChunkMesh(new Color(0.42f, 0.25f, 0.12f), roughness: 0.86f, flatSlab: true, bandOffset: 14f),
            _debrisBrickMesh ??= BuildArchitecturalChunkMesh(new Color(0.36f, 0.19f, 0.12f), roughness: 0.86f, flatSlab: false)),
        CuratedPropMaterial.Vehicle => (
            _debrisPaintedMetalMesh ??= BuildArchitecturalChunkMesh(new Color(0.26f, 0.32f, 0.38f), roughness: 0.26f, flatSlab: true, bandOffset: 16f),
            _debrisDarkChunkMesh ??= BuildArchitecturalChunkMesh(new Color(0.06f, 0.06f, 0.07f), roughness: 0.88f, flatSlab: false, bandOffset: 14f)),
        CuratedPropMaterial.HeavyStone => (
            _debrisStoneMesh ??= BuildArchitecturalChunkMesh(new Color(0.28f, 0.27f, 0.25f), roughness: 0.88f, flatSlab: false),
            _debrisFortressStoneMesh ??= BuildValereMoellonDebrisMesh()),
        CuratedPropMaterial.Industrial => (
            _debrisSteelMesh ??= BuildArchitecturalChunkMesh(new Color(0.20f, 0.22f, 0.24f), roughness: 0.52f, flatSlab: true),
            _debrisDarkChunkMesh ??= BuildArchitecturalChunkMesh(new Color(0.06f, 0.06f, 0.07f), roughness: 0.88f, flatSlab: false, bandOffset: 14f)),
        _ => (
            _debrisPaintedMetalMesh ??= BuildArchitecturalChunkMesh(new Color(0.26f, 0.32f, 0.38f), roughness: 0.26f, flatSlab: true, bandOffset: 16f),
            _debrisSteelMesh ??= BuildArchitecturalChunkMesh(new Color(0.20f, 0.22f, 0.24f), roughness: 0.52f, flatSlab: true))
    };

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
                Shape = VfxShape.Dome,
                Position = pos,
                Velocity = inheritedVel * 0.25f,
                BaseRotation = Basis.Identity,
                StartScale = new Vector3(0.45f, 0.45f, 0.45f),
                EndScale = new Vector3(2.8f, 2.2f, 2.8f),
                ColorStart = new Color(4.5f, 2.9f, 1.4f, 0.92f),
                ColorEnd = new Color(1.6f, 0.38f, 0.08f, 0.0f),
                Age = 0f,
                Lifetime = 0.24f,
                Seed = NextVfxSeed(),
                Intensity = 1.7f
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

    private bool TrySpawnFallingPoleMesh(
        ArrayMesh mesh,
        Material? materialOverride,
        Transform3D worldXform,
        float poleHeightM,
        float impactX,
        float impactZ,
        Vector3 camPos,
        bool hasCam)
    {
        Vector3 basePos = worldXform.Origin;
        if (hasCam && basePos.DistanceSquaredTo(camPos) > 280f * 280f)
        {
            return false;
        }

        int slot = -1;
        float oldestAge = -1f;
        int oldestSlot = 0;
        for (int i = 0; i < _fallingLanterns.Length; i++)
        {
            if (!_fallingLanterns[i].Active)
            {
                slot = i;
                break;
            }
            if (_fallingLanterns[i].Age > oldestAge)
            {
                oldestAge = _fallingLanterns[i].Age;
                oldestSlot = i;
            }
        }
        if (slot < 0)
        {
            slot = oldestSlot;
        }

        Vector3 fallDir = new(basePos.X - impactX, 0f, basePos.Z - impactZ);
        if (fallDir.LengthSquared() < 1e-5f)
        {
            Vector3 fwd = worldXform.Basis.Z;
            fallDir = new Vector3(fwd.X, 0f, fwd.Z);
            if (fallDir.LengthSquared() < 1e-5f)
            {
                fallDir = Vector3.Back;
            }
        }
        fallDir = fallDir.Normalized();
        Vector3 fallAxis = Vector3.Up.Cross(fallDir);
        fallAxis = fallAxis.LengthSquared() < 1e-5f ? Vector3.Right : fallAxis.Normalized();

        ref FallingLanternEntry entry = ref _fallingLanterns[slot];
        entry.BaseBasis = worldXform.Basis;
        entry.BasePos = basePos;
        entry.FallAxis = fallAxis;
        entry.FallDir = fallDir;
        entry.PoleHeightM = MathF.Max(2.5f, poleHeightM);
        entry.Age = 0f;
        entry.Active = true;
        entry.GroundHitEmitted = false;
        entry.MeshInstance.Mesh = mesh;
        entry.MeshInstance.MaterialOverride = materialOverride;
        entry.MeshInstance.Transform = worldXform;
        entry.MeshInstance.Visible = true;
        return true;
    }

    private void StepFallingLanterns(float dt, Vector3 camPos, bool hasCam)
    {
        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;
        const float bounceEnd = LanternFallDuration + LanternBounceDuration;
        const float holdEnd = bounceEnd + LanternHoldDuration;

        for (int i = 0; i < _fallingLanterns.Length; i++)
        {
            ref FallingLanternEntry entry = ref _fallingLanterns[i];
            if (!entry.Active)
            {
                continue;
            }

            if (stepDt > 0f)
            {
                entry.Age += stepDt;
            }

            if (entry.Age >= LanternTotalToppleDuration)
            {
                entry.Active = false;
                entry.MeshInstance.Visible = false;
                entry.MeshInstance.Mesh = null;
                entry.MeshInstance.MaterialOverride = null;
                continue;
            }

            if (!entry.GroundHitEmitted && entry.Age >= LanternFallDuration)
            {
                entry.GroundHitEmitted = true;
                Vector3 headLandingPos = entry.BasePos + entry.FallDir * (entry.PoleHeightM * 0.92f) + Vector3.Up * 0.25f;
                if (!hasCam || headLandingPos.DistanceSquaredTo(camPos) <= 260f * 260f)
                {
                    _gpuSparks.EmitSparkBurst(
                        headLandingPos,
                        Vector3.Up,
                        count: 14,
                        hdrColor: new Color(5.2f, 4.4f, 1.8f, 0.96f),
                        speed: 7.5f,
                        widthM: 0.022f);
                    _volumetrics.EmitFootstepOrTirePuff(headLandingPos, new Color(0.45f, 0.44f, 0.41f, 1f), 0.85f);
                }
            }

            float theta;
            float sinkY = 0f;
            if (entry.Age < LanternFallDuration)
            {
                float u = entry.Age / LanternFallDuration;
                theta = LanternMaxFallAngleRad * (u * u);
            }
            else if (entry.Age < bounceEnd)
            {
                float bu = (entry.Age - LanternFallDuration) / LanternBounceDuration;
                theta = LanternMaxFallAngleRad - LanternBounceAngleRad * MathF.Sin(bu * MathF.PI) * (1f - bu);
            }
            else if (entry.Age < holdEnd)
            {
                theta = LanternMaxFallAngleRad;
            }
            else
            {
                float su = (entry.Age - holdEnd) / LanternSinkDuration;
                theta = LanternMaxFallAngleRad;
                sinkY = -su * 1.15f;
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
        _buildingCollapse.ClearAll();
        _rubblePool.ClearAll();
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
        _vfxPetalWarmupFrames = 0;
        _muzzlePetals.Clear();
        _tracerFlights.Clear();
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
        if (_shockDomeMm is not null)
        {
            _shockDomeMm.VisibleInstanceCount = 0;
            _shockDomeMmi.Visible = false;
        }
        if (_shockRingMm is not null)
        {
            _shockRingMm.VisibleInstanceCount = 0;
            _shockRingMmi.Visible = false;
        }
        if (_muzzlePetalMm is not null)
        {
            _muzzlePetalMm.VisibleInstanceCount = 0;
            _muzzlePetalMmi.Visible = false;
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
        ClearFallingLanterns();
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

    private void ClearFallingLanterns()
    {
        for (int i = 0; i < _fallingLanterns.Length; i++)
        {
            _fallingLanterns[i].Active = false;
            _fallingLanterns[i].GroundHitEmitted = false;
            _fallingLanterns[i].Age = 0f;
            if (_fallingLanterns[i].MeshInstance is { } mi && GodotObject.IsInstanceValid(mi))
            {
                mi.Visible = false;
                mi.Mesh = null;
                mi.MaterialOverride = null;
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
                if (state.MapKind == ArenaMapKind.Sion && SionStadiumFootball.IsInsidePitchFootprint(d.X, d.Z))
                {
                    baseY = MathF.Max(baseY, SionStadiumFootball.PitchSurfaceY);
                }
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
                EndScale = new Vector3(isContender ? 11.5f : 6.8f, 0.55f, isContender ? 11.5f : 6.8f),
                ColorStart = new Color(3.4f, 1.85f, 0.55f, 0.94f),
                ColorEnd = new Color(1.1f, 0.45f, 0.16f, 0.0f),
                Age = 0f,
                Lifetime = isContender ? 0.42f : 0.30f,
                Seed = NextVfxSeed(),
                Intensity = 1.65f
            });
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.Dome,
                Position = pos + normal * 0.05f,
                Velocity = Vector3.Zero,
                BaseRotation = ringBasis,
                StartScale = new Vector3(1.1f, 0.85f, 1.1f),
                EndScale = new Vector3(isContender ? 9.2f : 5.4f, isContender ? 6.2f : 3.8f, isContender ? 9.2f : 5.4f),
                ColorStart = new Color(3.6f, 2.2f, 0.85f, 0.80f),
                ColorEnd = new Color(1.2f, 0.52f, 0.18f, 0.0f),
                Age = 0f,
                Lifetime = isContender ? 0.36f : 0.26f,
                Seed = NextVfxSeed(),
                Intensity = 1.45f
            });
        }
    }

    private float NextVfxSeed()
    {
        uint x = _vfxSeedRng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _vfxSeedRng = x;
        return (x & 0x00FFFFFFu) / 16777216f;
    }

    private static ArrayMesh BuildMuzzlePetalMesh()
    {
        const int radialSegments = 14;
        const int axialRings = 8;
        int stride = radialSegments + 1;
        var verts = new Vector3[(axialRings + 1) * stride];
        var norms = new Vector3[(axialRings + 1) * stride];
        var uvs = new Vector2[(axialRings + 1) * stride];

        int w = 0;
        for (int iy = 0; iy <= axialRings; iy++)
        {
            float v = iy / (float)axialRings;
            // Tapered fluted flame spindle: narrow throat at z=0, swelling belly near v=0.28, sharp tip at z=1.0
            float rBase = MathF.Sin(v * MathF.PI * 0.92f) * (1f - 0.35f * v);
            if (iy == 0) rBase = 0.14f;
            if (iy == axialRings) rBase = 0.02f;

            for (int ix = 0; ix <= radialSegments; ix++)
            {
                float u = ix / (float)radialSegments;
                float theta = u * MathF.Tau;
                float flute = 1f + 0.18f * MathF.Sin(theta * 4f);
                float r = rBase * flute;
                float x = MathF.Cos(theta) * r;
                float y = MathF.Sin(theta) * r;
                verts[w] = new Vector3(x, y, v);
                Vector3 n = new(MathF.Cos(theta), MathF.Sin(theta), 0.25f * (v - 0.35f));
                norms[w] = n.LengthSquared() > 1e-6f ? n.Normalized() : Vector3.Up;
                uvs[w] = new Vector2(u, v);
                w++;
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

    private static ArrayMesh BuildShockDomeMesh()
    {
        const int radialSegments = 24;
        const int latRings = 12;
        int stride = radialSegments + 1;
        var verts = new Vector3[(latRings + 1) * stride];
        var norms = new Vector3[(latRings + 1) * stride];
        var uvs = new Vector2[(latRings + 1) * stride];

        int w = 0;
        for (int iy = 0; iy <= latRings; iy++)
        {
            float v = iy / (float)latRings;
            float phi = v * (MathF.PI * 0.5f); // 0 = ground equator, pi/2 = top pole
            float cosP = MathF.Cos(phi);
            float sinP = MathF.Sin(phi);
            for (int ix = 0; ix <= radialSegments; ix++)
            {
                float u = ix / (float)radialSegments;
                float theta = u * MathF.Tau;
                float cosT = MathF.Cos(theta);
                float sinT = MathF.Sin(theta);
                Vector3 n = new(cosP * cosT, sinP, cosP * sinT);
                verts[w] = n * 0.5f;
                norms[w] = n;
                uvs[w] = new Vector2(u, v);
                w++;
            }
        }

        var indices = new int[latRings * radialSegments * 6];
        int t = 0;
        for (int iy = 0; iy < latRings; iy++)
        {
            for (int ix = 0; ix < radialSegments; ix++)
            {
                int a = iy * stride + ix;
                int b = a + 1;
                int c = a + stride;
                int d = c + 1;
                indices[t++] = a;
                indices[t++] = b;
                indices[t++] = c;
                indices[t++] = b;
                indices[t++] = d;
                indices[t++] = c;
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

    private static ArrayMesh BuildShockRingMesh()
    {
        // Slightly lifted tapered skirt annulus in XZ plane (r from 0.22 to 0.50, slight crown lift for 3D grazing legibility)
        const int radialSegments = 28;
        const int radRings = 4;
        int stride = radialSegments + 1;
        var verts = new Vector3[(radRings + 1) * stride];
        var norms = new Vector3[(radRings + 1) * stride];
        var uvs = new Vector2[(radRings + 1) * stride];

        int w = 0;
        for (int iy = 0; iy <= radRings; iy++)
        {
            float v = iy / (float)radRings;
            float r = Mathf.Lerp(0.20f, 0.50f, v);
            float y = MathF.Sin(v * MathF.PI) * 0.14f;
            for (int ix = 0; ix <= radialSegments; ix++)
            {
                float u = ix / (float)radialSegments;
                float theta = u * MathF.Tau;
                float cosT = MathF.Cos(theta);
                float sinT = MathF.Sin(theta);
                verts[w] = new Vector3(r * cosT, y, r * sinT);
                Vector3 n = new(cosT * 0.35f, 1.0f, sinT * 0.35f);
                norms[w] = n.Normalized();
                uvs[w] = new Vector2(u, v);
                w++;
            }
        }

        var indices = new int[radRings * radialSegments * 6];
        int t = 0;
        for (int iy = 0; iy < radRings; iy++)
        {
            for (int ix = 0; ix < radialSegments; ix++)
            {
                int a = iy * stride + ix;
                int b = a + 1;
                int c = a + stride;
                int d = c + 1;
                indices[t++] = a;
                indices[t++] = b;
                indices[t++] = c;
                indices[t++] = b;
                indices[t++] = d;
                indices[t++] = c;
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

    private Vector3? ResolveVisualMuzzleForShot(ShotFiredEvent shot)
    {
        var state = _activeConsumeState;
        if (state is null)
        {
            return null;
        }

        Vector3 startFallback = new(shot.StartX, shot.StartY, shot.StartZ);
        Vector3 end = new(shot.EndX, shot.EndY, shot.EndZ);
        Vector3 shotDelta = end - startFallback;
        float dist = shotDelta.Length();
        Vector3 shotDir = dist > 1e-3f ? shotDelta / dist : Vector3.Forward;

        var wClass = (WeaponVisualClass)shot.WeaponClass;
        bool isRecoilless = string.Equals(shot.WeaponId, "recoilless", StringComparison.Ordinal);
        bool isLance = string.Equals(shot.WeaponId, "gilded_lance", StringComparison.Ordinal);
        bool isPd = string.Equals(shot.WeaponId, "pd_flak", StringComparison.Ordinal);
        bool isVuvuzela = string.Equals(shot.WeaponId, "vuvuzela", StringComparison.Ordinal);

        Vector3 resolvedMuzzle = startFallback;
        Vector3 resolvedBreech = startFallback - shotDir * 0.85f;
        Vector3 upHint = MathF.Abs(shotDir.Y) > 0.92f ? Vector3.Right : Vector3.Up;
        Vector3 brakeRight = upHint.Cross(shotDir);
        brakeRight = brakeRight.LengthSquared() > 1e-5f ? brakeRight.Normalized() : Vector3.Right;
        Vector3 shooterVel = Vector3.Zero;
        bool anchored = false;

        if (TryResolveHardpointAnchorForWeapon(
                state,
                shot.IsSpectatorShooter,
                shot.ShooterId,
                shot.WeaponId,
                startFallback,
                out VehicleVisualInstance? vis,
                out string hardpointId,
                out Transform3D muzzleXf,
                out Transform3D breechXf,
                out Vector3 brakeRightWorld,
                out shooterVel))
        {
            resolvedMuzzle = muzzleXf.Origin;
            resolvedBreech = breechXf.Origin;
            brakeRight = brakeRightWorld.LengthSquared() > 1e-5f ? brakeRightWorld.Normalized() : brakeRight;
            anchored = true;

            if (shot.TracerId != 0)
            {
                if (_snappedTracerOrigins.Count >= 128)
                {
                    _snappedTracerOrigins.Clear();
                }
                _snappedTracerOrigins[shot.TracerId] = resolvedMuzzle;
            }

            Vector3 aimDelta = end - resolvedMuzzle;
            if (aimDelta.LengthSquared() > 1e-3f)
            {
                shotDir = aimDelta.Normalized();
            }

            // Display-only barrel kickback + hull suspension rock
            float recoilImpulse = wClass switch
            {
                WeaponVisualClass.Explosive => isRecoilless ? 0.52f : 0.90f,
                WeaponVisualClass.GaussRail => 0.85f,
                WeaponVisualClass.PlasmaPpc => 0.62f,
                WeaponVisualClass.Autocannon => 0.48f,
                WeaponVisualClass.ThermalBeam => isLance ? 0.42f : 0.28f,
                WeaponVisualClass.RocketSalvo or WeaponVisualClass.SwarmSmart => 0.36f,
                _ => isPd ? 0.26f : 0.20f
            };
            vis?.TriggerWeaponRecoil(hardpointId, recoilImpulse, shotDir);

            // Eject spinning hot brass casings from live breech transform
            if (wClass is WeaponVisualClass.KineticLight or WeaponVisualClass.Autocannon ||
                (wClass == WeaponVisualClass.Explosive && !isRecoilless))
            {
                float casingScale = wClass switch
                {
                    WeaponVisualClass.Explosive => 1.45f,
                    WeaponVisualClass.Autocannon => 1.15f,
                    _ => isPd ? 0.85f : 0.65f
                };
                Vector3 ejectDir = (brakeRight * 0.85f + Vector3.Up * 0.55f).Normalized();
                _debris.EmitBrassCasing(breechXf, ejectDir, shooterVel, scale: casingScale, lifetime: 3.2f);
            }
        }

        // Track ballistic flight duration for head-to-tail progression
        if (shot.TracerId != 0)
        {
            if (_tracerFlights.Count >= 256)
            {
                _tracerFlights.Clear();
            }
            float flightDist = MathF.Max(0.5f, resolvedMuzzle.DistanceTo(end));
            float slugSpeed = wClass switch
            {
                WeaponVisualClass.KineticLight => isPd ? 300f : 340f,
                WeaponVisualClass.Autocannon => 260f,
                WeaponVisualClass.Explosive => isRecoilless ? 195f : 220f,
                WeaponVisualClass.RocketSalvo => 125f,
                WeaponVisualClass.SwarmSmart => 115f,
                _ => 2000f
            };
            float maxFlight = MathF.Max(0.045f, shot.Ttl * 0.72f);
            _tracerFlights[shot.TracerId] = new TracerFlightState
            {
                Age = 0f,
                FlightDuration = Math.Clamp(flightDist / slugSpeed, 0.032f, maxFlight),
                Ttl = MathF.Max(0.06f, shot.Ttl),
                DistM = flightDist
            };
        }

        if (isVuvuzela)
        {
            // Streams of cacophonous discord: wobbling chromatic acoustic shock-rings from the horn bell
            SpawnVuvuzelaDiscordRings(resolvedMuzzle, shotDir, brakeRight);
        }
        else
        {
            // Spawn oriented 3D muzzle flash petals (axial core + side baffle-port V-jets + recoilless backblast)
            SpawnMuzzleFlashPetals(resolvedMuzzle, resolvedBreech, shotDir, brakeRight, wClass, isRecoilless, isLance, isPd);
        }

        // Spawn supersonic toroidal Mach / Wilson vapor rings along GaussRail and gilded_lance shots
        if (!isVuvuzela && (wClass == WeaponVisualClass.GaussRail || isLance))
        {
            SpawnGaussMachRings(resolvedMuzzle, end, wClass, isLance);
        }

        return anchored ? resolvedMuzzle : null;
    }

    private bool TryResolveHardpointAnchorForWeapon(
        MatchState state,
        bool isSpectator,
        int shooterId,
        string weaponId,
        Vector3 hintWorld,
        out VehicleVisualInstance? vis,
        out string bestHardpointId,
        out Transform3D bestMuzzleXf,
        out Transform3D bestBreechXf,
        out Vector3 bestBrakeRight,
        out Vector3 shooterVel)
    {
        vis = null;
        bestHardpointId = string.Empty;
        bestMuzzleXf = Transform3D.Identity;
        bestBreechXf = Transform3D.Identity;
        bestBrakeRight = Vector3.Right;
        shooterVel = Vector3.Zero;

        IReadOnlyList<MountedModule> mounted;
        if (isSpectator)
        {
            vis = GetSpectatorVisual(shooterId);
            if (vis is null)
            {
                return false;
            }
            SpectatorState? sp = null;
            for (int i = 0; i < state.Spectators.Spectators.Count; i++)
            {
                if (state.Spectators.Spectators[i].Id == shooterId)
                {
                    sp = state.Spectators.Spectators[i];
                    break;
                }
            }
            if (sp is null)
            {
                return false;
            }
            mounted = sp.Grid.Mounted;
            shooterVel = new Vector3(sp.VelX, sp.VelY, sp.VelZ);
        }
        else
        {
            if (shooterId < 0 || shooterId >= state.Contenders.Count)
            {
                return false;
            }
            var c = state.Contenders[shooterId];
            vis = GetContenderVisual(shooterId);
            if (vis is null)
            {
                return false;
            }
            mounted = c.Grid.Mounted;
            shooterVel = new Vector3(c.VelX, c.VelY, c.VelZ);
        }

        // Pass 1: exact weapon ID match across all hardpoints (closest muzzle wins on dual-mounts).
        float bestExactDistSq = float.MaxValue;
        bool foundExact = false;
        // Pass 2: fallback to nearest live weapon hardpoint within hull envelope (handles mixed probe/secondary fires).
        float bestFallbackDistSq = 6.5f * 6.5f;
        bool foundFallback = false;
        string fbHp = string.Empty;
        Transform3D fbMuzzle = Transform3D.Identity;
        Transform3D fbBreech = Transform3D.Identity;
        Vector3 fbRight = Vector3.Right;

        for (int i = 0; i < mounted.Count; i++)
        {
            var m = mounted[i];
            if (!m.HardpointId.StartsWith("hp.weapon.", StringComparison.Ordinal))
            {
                continue;
            }
            if (!vis.TryGetMountedWeaponAnchors(m.HardpointId, out Transform3D mXf, out Transform3D bXf, out Vector3 bRight))
            {
                continue;
            }
            float dSq = mXf.Origin.DistanceSquaredTo(hintWorld);
            if (string.Equals(m.Spec.Id, weaponId, StringComparison.Ordinal))
            {
                if (dSq < bestExactDistSq)
                {
                    bestExactDistSq = dSq;
                    bestHardpointId = m.HardpointId;
                    bestMuzzleXf = mXf;
                    bestBreechXf = bXf;
                    bestBrakeRight = bRight;
                    foundExact = true;
                }
            }
            else if (dSq < bestFallbackDistSq)
            {
                bestFallbackDistSq = dSq;
                fbHp = m.HardpointId;
                fbMuzzle = mXf;
                fbBreech = bXf;
                fbRight = bRight;
                foundFallback = true;
            }
        }

        if (foundExact)
        {
            return true;
        }
        if (foundFallback)
        {
            bestHardpointId = fbHp;
            bestMuzzleXf = fbMuzzle;
            bestBreechXf = fbBreech;
            bestBrakeRight = fbRight;
            return true;
        }
        return false;
    }

    private static Basis BuildBasisFromZ(Vector3 forwardZ, Vector3 upHint)
    {
        Vector3 z = forwardZ.LengthSquared() > 1e-6f ? forwardZ.Normalized() : Vector3.Forward;
        Vector3 up = MathF.Abs(z.Dot(upHint)) > 0.94f
            ? (MathF.Abs(z.Y) < 0.9f ? Vector3.Up : Vector3.Right)
            : upHint;
        Vector3 x = up.Cross(z);
        x = x.LengthSquared() > 1e-6f ? x.Normalized() : Vector3.Right;
        Vector3 y = z.Cross(x).Normalized();
        return new Basis(x, y, z);
    }

    private void AddMuzzlePetal(in MuzzlePetalEntry entry)
    {
        if (_muzzlePetals.Count >= MaxMuzzlePetals)
        {
            _muzzlePetals.RemoveAt(0);
        }
        _muzzlePetals.Add(entry);
    }

    private void SpawnMuzzleFlashPetals(
        Vector3 muzzlePos,
        Vector3 breechPos,
        Vector3 fwdDir,
        Vector3 brakeRight,
        WeaponVisualClass wClass,
        bool isRecoilless,
        bool isLance,
        bool isPd)
    {
        Vector3 upHint = brakeRight.Cross(fwdDir);
        upHint = upHint.LengthSquared() > 1e-6f ? upHint.Normalized() : Vector3.Up;
        Basis fwdBasis = BuildBasisFromZ(fwdDir, upHint);

        Color tint;
        float tempBias;
        float axialLen;
        float axialRad;
        float life;
        float intensity;
        bool hasBrakePorts = true;

        switch (wClass)
        {
            case WeaponVisualClass.KineticLight:
                tint = isPd ? new Color(3.2f, 1.85f, 0.52f, 0.95f) : new Color(3.4f, 2.25f, 0.72f, 0.94f);
                tempBias = 0.05f;
                axialLen = isPd ? 1.35f : 0.95f;
                axialRad = isPd ? 0.34f : 0.24f;
                life = isPd ? 0.055f : 0.042f;
                intensity = 1.9f;
                break;

            case WeaponVisualClass.Autocannon:
                tint = new Color(3.6f, 1.75f, 0.42f, 0.96f);
                tempBias = 0.04f;
                axialLen = 1.85f;
                axialRad = 0.46f;
                life = 0.064f;
                intensity = 2.15f;
                break;

            case WeaponVisualClass.Explosive:
                tint = new Color(4.0f, 1.65f, 0.34f, 0.98f);
                tempBias = 0.02f;
                axialLen = isRecoilless ? 2.45f : 2.15f;
                axialRad = isRecoilless ? 0.68f : 0.58f;
                life = isRecoilless ? 0.075f : 0.068f;
                intensity = 2.35f;
                break;

            case WeaponVisualClass.GaussRail:
                tint = new Color(0.75f, 2.9f, 4.2f, 0.98f);
                tempBias = 0.95f;
                axialLen = 2.65f;
                axialRad = 0.44f;
                life = 0.070f;
                intensity = 2.45f;
                break;

            case WeaponVisualClass.ThermalBeam:
                tint = isLance
                    ? new Color(3.8f, 2.6f, 0.65f, 0.96f)
                    : new Color(0.65f, 2.9f, 3.8f, 0.95f);
                tempBias = isLance ? 0.42f : 0.90f;
                axialLen = isLance ? 2.25f : 1.75f;
                axialRad = isLance ? 0.42f : 0.32f;
                life = 0.075f;
                intensity = 2.2f;
                hasBrakePorts = false;
                break;

            case WeaponVisualClass.PlasmaPpc:
                tint = new Color(0.45f, 3.2f, 4.2f, 0.98f);
                tempBias = 0.92f;
                axialLen = 2.05f;
                axialRad = 0.62f;
                life = 0.078f;
                intensity = 2.35f;
                break;

            case WeaponVisualClass.RocketSalvo:
                tint = new Color(3.8f, 1.8f, 0.42f, 0.96f);
                tempBias = 0.05f;
                axialLen = 1.95f;
                axialRad = 0.52f;
                life = 0.072f;
                intensity = 2.1f;
                hasBrakePorts = false;
                break;

            default: // SwarmSmart
                tint = new Color(1.9f, 3.4f, 0.78f, 0.95f);
                tempBias = 0.45f;
                axialLen = 1.45f;
                axialRad = 0.40f;
                life = 0.064f;
                intensity = 1.95f;
                hasBrakePorts = false;
                break;
        }

        // 1. Axial core flame cone
        AddMuzzlePetal(new MuzzlePetalEntry
        {
            AnchorXf = new Transform3D(fwdBasis, muzzlePos),
            Scale = new Vector3(axialRad, axialRad, axialLen),
            Tint = tint,
            Seed = NextVfxSeed(),
            Intensity = intensity,
            TempBias = tempBias,
            Age = 0f,
            Lifetime = life
        });

        // 2. Side baffle-port gas petals (±brakeRight with slight forward sweep)
        if (hasBrakePorts)
        {
            float sideLen = axialLen * 0.68f;
            float sideRad = axialRad * 0.66f;
            for (int side = -1; side <= 1; side += 2)
            {
                Vector3 portDir = (brakeRight * (side * 0.90f) + fwdDir * 0.42f).Normalized();
                Basis portBasis = BuildBasisFromZ(portDir, upHint);
                AddMuzzlePetal(new MuzzlePetalEntry
                {
                    AnchorXf = new Transform3D(portBasis, muzzlePos + fwdDir * 0.06f),
                    Scale = new Vector3(sideRad, sideRad * 0.85f, sideLen),
                    Tint = tint * 0.92f,
                    Seed = 1.0f + NextVfxSeed(),
                    Intensity = intensity * 0.88f,
                    TempBias = Math.Clamp(tempBias * 0.75f, 0f, 1f),
                    Age = 0f,
                    Lifetime = life * 1.15f
                });
            }
        }

        // 3. Signature rearward backblast flame cone on recoilless rifles
        if (isRecoilless)
        {
            Vector3 backDir = -fwdDir;
            Basis backBasis = BuildBasisFromZ(backDir, upHint);
            AddMuzzlePetal(new MuzzlePetalEntry
            {
                AnchorXf = new Transform3D(backBasis, breechPos - fwdDir * 0.12f),
                Scale = new Vector3(1.25f, 1.15f, 4.6f),
                Tint = new Color(4.0f, 1.85f, 0.42f, 0.96f),
                Seed = 2.0f + NextVfxSeed(),
                Intensity = 2.55f,
                TempBias = 0.02f,
                Age = 0f,
                Lifetime = 0.115f
            });
            // Expanding rear backblast pressure ring
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.Ring,
                Position = breechPos - fwdDir * 0.45f,
                Velocity = backDir * 9.5f,
                BaseRotation = BuildBasisFromY(backDir),
                StartScale = new Vector3(0.75f, 0.9f, 0.75f),
                EndScale = new Vector3(4.8f, 0.6f, 4.8f),
                ColorStart = new Color(3.8f, 2.0f, 0.65f, 0.90f),
                ColorEnd = new Color(1.4f, 0.45f, 0.12f, 0.0f),
                Age = 0f,
                Lifetime = 0.18f,
                Seed = NextVfxSeed(),
                Intensity = 1.65f
            });
        }
    }

    private static Basis BuildBasisFromY(Vector3 axisY)
    {
        Vector3 n = axisY.LengthSquared() > 1e-6f ? axisY.Normalized() : Vector3.Up;
        Vector3 upRef = MathF.Abs(n.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
        Vector3 right = upRef.Cross(n).Normalized();
        Vector3 fwd = n.Cross(right).Normalized();
        return new Basis(right, n, fwd);
    }

    private void SpawnGaussMachRings(Vector3 start, Vector3 end, WeaponVisualClass wClass, bool isLance)
    {
        Vector3 delta = end - start;
        float dist = delta.Length();
        if (dist < 3.0f)
        {
            return;
        }
        Vector3 dir = delta / dist;
        Basis ringBasis = BuildBasisFromY(dir);
        Color startCol = isLance
            ? new Color(3.8f, 2.6f, 0.72f, 0.95f)
            : new Color(0.85f, 2.95f, 4.4f, 0.96f);
        Color endCol = isLance
            ? new Color(1.6f, 0.85f, 0.18f, 0.0f)
            : new Color(0.22f, 0.95f, 2.2f, 0.0f);

        const int ringCount = 5;
        for (int i = 0; i < ringCount; i++)
        {
            float frac = 0.12f + 0.72f * (i / (float)(ringCount - 1));
            Vector3 p = start + dir * (dist * frac);
            float baseScale = isLance ? 1.8f : 2.35f;
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.MachRing,
                Position = p,
                Velocity = dir * (isLance ? 2.5f : 5.5f),
                BaseRotation = ringBasis,
                StartScale = new Vector3(0.28f, 1.0f, 0.28f),
                EndScale = new Vector3(baseScale + i * 0.22f, 0.85f, baseScale + i * 0.22f),
                ColorStart = startCol,
                ColorEnd = endCol,
                Age = 0f,
                Lifetime = 0.20f + i * 0.032f,
                Seed = NextVfxSeed(),
                Intensity = isLance ? 1.85f : 2.15f
            });
        }
    }

    private void SyncTracerBeams(MatchState state, float stepDt)
    {
        if (stepDt > 0f && _tracerFlights.Count > 0)
        {
            _staleTracerFlightIds.Clear();
            foreach (var kv in _tracerFlights)
            {
                TracerFlightState fs = kv.Value;
                fs.Age += stepDt;
                if (fs.Age > fs.Ttl + 0.5f)
                {
                    _staleTracerFlightIds.Add(kv.Key);
                }
                else
                {
                    _tracerFlights[kv.Key] = fs;
                }
            }
            for (int i = 0; i < _staleTracerFlightIds.Count; i++)
            {
                _tracerFlights.Remove(_staleTracerFlightIds[i]);
            }
        }

        int beamIdx = 0;
        var tracers = state.Tracers;
        for (int i = 0; i < tracers.Count; i++)
        {
            var t = tracers[i];
            Vector3 start = (t.Id != 0 && _snappedTracerOrigins.TryGetValue(t.Id, out Vector3 cached))
                ? cached
                : new Vector3(t.StartX, t.StartY, t.StartZ);
            Vector3 end = new(t.EndX, t.EndY, t.EndZ);
            float dist = start.DistanceTo(end);
            if (dist < 0.1f)
            {
                continue;
            }

            // Compute traveling head-to-tail segment for ballistic/rocket classes
            Vector3 segStart = start;
            Vector3 segEnd = end;
            bool isBallistic = t.WeaponClass is WeaponVisualClass.KineticLight or WeaponVisualClass.Autocannon or WeaponVisualClass.Explosive or WeaponVisualClass.RocketSalvo or WeaponVisualClass.SwarmSmart;
            if (isBallistic)
            {
                if (t.Id != 0 && !_tracerFlights.ContainsKey(t.Id))
                {
                    float speed = t.WeaponClass switch
                    {
                        WeaponVisualClass.KineticLight => 340f,
                        WeaponVisualClass.Autocannon => 260f,
                        WeaponVisualClass.Explosive => 195f,
                        WeaponVisualClass.RocketSalvo => 125f,
                        _ => 115f
                    };
                    float maxFlight = MathF.Max(0.045f, t.Ttl * 0.72f);
                    _tracerFlights[t.Id] = new TracerFlightState
                    {
                        Age = 0f,
                        FlightDuration = Math.Clamp(dist / speed, 0.032f, maxFlight),
                        Ttl = MathF.Max(0.06f, t.Ttl),
                        DistM = dist
                    };
                }

                float age = 0f;
                float flightDur = 0.06f;
                float ttl = MathF.Max(0.08f, t.Ttl);
                if (t.Id != 0 && _tracerFlights.TryGetValue(t.Id, out TracerFlightState fs))
                {
                    age = fs.Age;
                    flightDur = MathF.Max(0.02f, fs.FlightDuration);
                    ttl = MathF.Max(flightDur + 0.02f, fs.Ttl);
                }

                float slugLenM = t.WeaponClass switch
                {
                    WeaponVisualClass.KineticLight => 3.2f,
                    WeaponVisualClass.Autocannon => 4.2f,
                    WeaponVisualClass.Explosive => 3.8f,
                    WeaponVisualClass.RocketSalvo => 5.6f,
                    _ => 4.2f
                };
                float headFrac = Math.Clamp(age / flightDur, 0.06f, 1.0f);
                float tailOffset = Math.Clamp(slugLenM / dist, 0.08f, 0.55f);
                float tailFrac = headFrac - tailOffset;
                if (age > flightDur)
                {
                    float settle = Math.Clamp((age - flightDur) / MathF.Max(0.02f, ttl - flightDur), 0f, 1f);
                    tailFrac = Mathf.Lerp(1f - tailOffset, 0.96f, settle);
                }
                tailFrac = Math.Clamp(tailFrac, 0f, headFrac - 0.02f);
                segStart = start.Lerp(end, tailFrac);
                segEnd = start.Lerp(end, headFrac);
            }

            switch (t.WeaponClass)
            {
                case WeaponVisualClass.KineticLight:
                {
                    bool isPd = string.Equals(t.WeaponId, "pd_flak", StringComparison.Ordinal);
                    Color col = isPd
                        ? new Color(3.4f, 1.65f, 0.44f, 0.96f)
                        : new Color(3.2f, 2.65f, 1.25f, 0.94f);
                    SubmitCapsuleBeam(ref beamIdx, segStart, segEnd, isPd ? 0.052f : 0.042f, col, coreSharpness: 3.0f, coreRadiusFrac: 0.16f, tailFade: 1.0f, pulsePhase: 0f);
                    break;
                }

                case WeaponVisualClass.Autocannon:
                    SubmitCapsuleBeam(ref beamIdx, segStart, segEnd, 0.062f, new Color(3.6f, 1.45f, 0.30f, 0.98f), coreSharpness: 3.0f, coreRadiusFrac: 0.16f, tailFade: 1.0f, pulsePhase: 0f);
                    break;

                case WeaponVisualClass.Explosive:
                {
                    bool isRecoilless = string.Equals(t.WeaponId, "recoilless", StringComparison.Ordinal);
                    SubmitCapsuleBeam(ref beamIdx, segStart, segEnd, isRecoilless ? 0.085f : 0.055f, new Color(3.8f, 1.55f, 0.34f, 0.98f), coreSharpness: 2.9f, coreRadiusFrac: 0.18f, tailFade: 1.0f, pulsePhase: 0f);
                    break;
                }

                case WeaponVisualClass.ThermalBeam:
                {
                    if (string.Equals(t.WeaponId, "vuvuzela", StringComparison.Ordinal))
                    {
                        int phaseIdx = Math.Abs(t.Id) % 3;
                        Color discordCol = phaseIdx switch
                        {
                            0 => new Color(4.2f, 0.55f, 3.4f, 0.96f), // Magenta screech
                            1 => new Color(0.45f, 3.6f, 4.1f, 0.96f), // Cyan warble
                            _ => new Color(4.4f, 2.85f, 0.40f, 0.96f) // Brass amber horn
                        };
                        float wobble = 0.24f + 0.14f * MathF.Sin(_vfxClock * 38f + t.Id * 1.7f);
                        SubmitCapsuleBeam(ref beamIdx, start, end, wobble, discordCol, coreSharpness: 1.8f, coreRadiusFrac: 0.28f, tailFade: 0.65f, pulsePhase: 32f);
                    }
                    else
                    {
                        bool isLance = string.Equals(t.WeaponId, "gilded_lance", StringComparison.Ordinal);
                        float outerR = isLance ? 0.095f : 0.060f;
                        Color beamCol = isLance
                            ? new Color(3.6f, 2.45f, 0.58f, 0.98f)
                            : new Color(0.55f, 2.80f, 3.60f, 0.96f);
                        SubmitCapsuleBeam(ref beamIdx, start, end, outerR, beamCol, coreSharpness: 3.4f, coreRadiusFrac: 0.16f, tailFade: 0.0f, pulsePhase: 14f);
                    }
                    break;
                }

                case WeaponVisualClass.GaussRail:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.072f, new Color(0.42f, 2.55f, 3.95f, 0.98f), coreSharpness: 3.6f, coreRadiusFrac: 0.14f, tailFade: 0.0f, pulsePhase: 18f);
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.18f, new Color(0.32f, 1.55f, 2.60f, 0.28f), coreSharpness: 4.2f, coreRadiusFrac: 0.10f, tailFade: 0.35f, pulsePhase: 24f);
                    break;

                case WeaponVisualClass.PlasmaPpc:
                    SubmitCapsuleBeam(ref beamIdx, start, end, 0.115f, new Color(0.28f, 2.95f, 3.65f, 0.96f), coreSharpness: 2.9f, coreRadiusFrac: 0.18f, tailFade: 0.0f, pulsePhase: 16f);
                    break;

                case WeaponVisualClass.RocketSalvo:
                    SubmitCapsuleBeam(ref beamIdx, segStart, segEnd, 0.155f, new Color(3.8f, 1.75f, 0.42f, 0.96f), coreSharpness: 2.8f, coreRadiusFrac: 0.18f, tailFade: 1.0f, pulsePhase: 116f);
                    break;

                case WeaponVisualClass.SwarmSmart:
                    SubmitCapsuleBeam(ref beamIdx, segStart, segEnd, 0.095f, new Color(1.75f, 3.40f, 0.65f, 0.96f), coreSharpness: 3.0f, coreRadiusFrac: 0.16f, tailFade: 1.0f, pulsePhase: 114f);
                    break;
            }
        }

        for (int i = 0; i < _mirrorBeams.Count; i++)
        {
            var b = _mirrorBeams[i];
            SubmitCapsuleBeam(ref beamIdx, b.Start, b.End, b.Radius, b.HdrTint, b.CoreSharpness, b.CoreRadiusFrac, b.TailFade, b.PulsePhase);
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

        for (int i = _muzzlePetals.Count - 1; i >= 0; i--)
        {
            MuzzlePetalEntry p = _muzzlePetals[i];
            p.Age += stepDt;
            if (p.Age >= p.Lifetime)
            {
                _muzzlePetals.RemoveAt(i);
                continue;
            }
            _muzzlePetals[i] = p;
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
            float ringSize = isRecoilless || wClass == WeaponVisualClass.RocketSalvo ? 7.2f : 4.2f;
            Color coreStart = wClass switch
            {
                WeaponVisualClass.PlasmaPpc => new Color(0.45f, 3.3f, 4.0f, 0.94f),
                WeaponVisualClass.SwarmSmart => new Color(1.9f, 3.4f, 0.65f, 0.92f),
                _ => new Color(3.8f, 2.1f, 0.60f, 0.94f)
            };
            Color coreEnd = wClass switch
            {
                WeaponVisualClass.PlasmaPpc => new Color(0.10f, 0.55f, 1.05f, 0f),
                WeaponVisualClass.SwarmSmart => new Color(0.55f, 0.25f, 0.85f, 0f),
                _ => new Color(0.95f, 0.30f, 0.08f, 0f)
            };

            Basis ringBasis = BuildBasisFromY(normal);
            float life = isRecoilless ? 0.34f : 0.26f;

            // Ground-skimming shock skirt ring (fast-out / slow-drag easing)
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.Ring,
                Position = pos + normal * 0.16f,
                Velocity = Vector3.Zero,
                BaseRotation = ringBasis,
                StartScale = new Vector3(0.65f, 1.0f, 0.65f),
                EndScale = new Vector3(ringSize, 0.65f, ringSize),
                ColorStart = coreStart,
                ColorEnd = coreEnd,
                Age = 0f,
                Lifetime = life,
                Seed = NextVfxSeed(),
                Intensity = 1.75f
            });

            // Expanding translucent hemispherical blast pressure-wave dome
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.Dome,
                Position = pos + normal * 0.04f,
                Velocity = Vector3.Zero,
                BaseRotation = ringBasis,
                StartScale = new Vector3(0.55f, 0.50f, 0.55f),
                EndScale = new Vector3(ringSize * 0.82f, ringSize * 0.62f, ringSize * 0.82f),
                ColorStart = coreStart * new Color(1.05f, 1.05f, 1.05f, 0.82f),
                ColorEnd = coreEnd,
                Age = 0f,
                Lifetime = life * 0.88f,
                Seed = NextVfxSeed(),
                Intensity = 1.50f
            });
        }

        int domeIdx = 0;
        int ringIdx = 0;
        for (int i = 0; i < _mirrorSpheres.Count && domeIdx < MaxVfxDomes; i++)
        {
            _shockDomeMm.SetInstanceTransform(domeIdx, _mirrorSpheres[i].Xf);
            _shockDomeMm.SetInstanceColor(domeIdx, _mirrorSpheres[i].Col);
            _shockDomeMm.SetInstanceCustomData(domeIdx, new Color(0.20f, 0.3f, 1.4f, 0.0f));
            domeIdx++;
        }
        for (int i = 0; i < _mirrorRings.Count && ringIdx < MaxVfxRings; i++)
        {
            _shockRingMm.SetInstanceTransform(ringIdx, _mirrorRings[i].Xf);
            _shockRingMm.SetInstanceColor(ringIdx, _mirrorRings[i].Col);
            _shockRingMm.SetInstanceCustomData(ringIdx, new Color(0.22f, (i * 0.37f) % 1.0f, 1.5f, 1.0f));
            ringIdx++;
        }

        for (int i = 0; i < _transientVfx.Count; i++)
        {
            TransientVfx v = _transientVfx[i];
            float frac = Math.Clamp(v.Age / MathF.Max(0.01f, v.Lifetime), 0f, 1f);
            float ease = v.Shape == VfxShape.Ring
                ? MathF.Pow(frac, 0.38f)
                : (1f - MathF.Pow(1f - frac, 3f));
            Vector3 sc = v.StartScale.Lerp(v.EndScale, ease);
            Color col = v.ColorStart.Lerp(v.ColorEnd, frac);
            Transform3D xf = new(v.BaseRotation * Basis.FromScale(sc), v.Position);
            float intensity = v.Intensity > 0f ? v.Intensity : 1.5f;

            if (v.Shape == VfxShape.Dome && domeIdx < MaxVfxDomes)
            {
                _shockDomeMm.SetInstanceTransform(domeIdx, xf);
                _shockDomeMm.SetInstanceColor(domeIdx, col);
                _shockDomeMm.SetInstanceCustomData(domeIdx, new Color(frac, v.Seed, intensity, 0.0f));
                domeIdx++;
            }
            else if (v.Shape is VfxShape.Ring or VfxShape.MachRing && ringIdx < MaxVfxRings)
            {
                float mode = v.Shape == VfxShape.MachRing ? 2.0f : 1.0f;
                _shockRingMm.SetInstanceTransform(ringIdx, xf);
                _shockRingMm.SetInstanceColor(ringIdx, col);
                _shockRingMm.SetInstanceCustomData(ringIdx, new Color(frac, v.Seed, intensity, mode));
                ringIdx++;
            }
        }

        int petalIdx = 0;
        for (int i = 0; i < _muzzlePetals.Count && petalIdx < MaxMuzzlePetals; i++)
        {
            MuzzlePetalEntry p = _muzzlePetals[i];
            float ageNorm = Math.Clamp(p.Age / MathF.Max(0.01f, p.Lifetime), 0f, 1f);
            Transform3D xf = new(p.AnchorXf.Basis * Basis.FromScale(p.Scale), p.AnchorXf.Origin);
            _muzzlePetalMm.SetInstanceTransform(petalIdx, xf);
            _muzzlePetalMm.SetInstanceColor(petalIdx, p.Tint);
            _muzzlePetalMm.SetInstanceCustomData(petalIdx, new Color(ageNorm, p.Seed, p.Intensity, p.TempBias));
            petalIdx++;
        }

        if (_vfxTransientWarmupFrames > 0)
        {
            Transform3D warmupXf = new(Basis.FromScale(new Vector3(0.001f, 0.001f, 0.001f)), _vfxWarmupPos);
            if (domeIdx == 0)
            {
                _shockDomeMm.SetInstanceTransform(0, warmupXf);
                _shockDomeMm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0f));
                _shockDomeMm.SetInstanceCustomData(0, new Color(0.5f, 0f, 0f, 0f));
                domeIdx = 1;
            }
            if (ringIdx == 0)
            {
                _shockRingMm.SetInstanceTransform(0, warmupXf);
                _shockRingMm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0f));
                _shockRingMm.SetInstanceCustomData(0, new Color(0.5f, 0f, 0f, 1f));
                ringIdx = 1;
            }
            _vfxTransientWarmupFrames--;
        }

        if (_vfxPetalWarmupFrames > 0)
        {
            if (petalIdx == 0)
            {
                Transform3D warmupXf = new(Basis.FromScale(new Vector3(0.001f, 0.001f, 0.001f)), _vfxWarmupPos);
                _muzzlePetalMm.SetInstanceTransform(0, warmupXf);
                _muzzlePetalMm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0f));
                _muzzlePetalMm.SetInstanceCustomData(0, new Color(0.5f, 0f, 0f, 0f));
                petalIdx = 1;
            }
            _vfxPetalWarmupFrames--;
        }

        _shockDomeMm.VisibleInstanceCount = domeIdx;
        _shockDomeMmi.Visible = domeIdx > 0;
        _shockRingMm.VisibleInstanceCount = ringIdx;
        _shockRingMmi.Visible = ringIdx > 0;
        _muzzlePetalMm.VisibleInstanceCount = petalIdx;
        _muzzlePetalMmi.Visible = petalIdx > 0;
    }

    /// <summary>
    /// Pre-warms <c>volumetric_capsule_beam.gdshader</c>, <c>shockwave_cone.gdshader</c>, and
    /// <c>muzzle_flash_petal.gdshader</c> for 2 cold frames using tiny 0.001-scale alpha-0 instances.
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
        _vfxPetalWarmupFrames = 2;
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
        if (_shockDomeMm is not null && _shockDomeMm.VisibleInstanceCount == 0)
        {
            _shockDomeMm.SetInstanceTransform(0, warmupXf);
            _shockDomeMm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0f));
            _shockDomeMm.SetInstanceCustomData(0, new Color(0.5f, 0f, 0f, 0f));
            _shockDomeMm.VisibleInstanceCount = 1;
            _shockDomeMmi.Visible = true;
        }
        if (_shockRingMm is not null && _shockRingMm.VisibleInstanceCount == 0)
        {
            _shockRingMm.SetInstanceTransform(0, warmupXf);
            _shockRingMm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0f));
            _shockRingMm.SetInstanceCustomData(0, new Color(0.5f, 0f, 0f, 1f));
            _shockRingMm.VisibleInstanceCount = 1;
            _shockRingMmi.Visible = true;
        }
        if (_muzzlePetalMm is not null && _muzzlePetalMm.VisibleInstanceCount == 0)
        {
            _muzzlePetalMm.SetInstanceTransform(0, warmupXf);
            _muzzlePetalMm.SetInstanceColor(0, new Color(0f, 0f, 0f, 0f));
            _muzzlePetalMm.SetInstanceCustomData(0, new Color(0.5f, 0f, 0f, 0f));
            _muzzlePetalMm.VisibleInstanceCount = 1;
            _muzzlePetalMmi.Visible = true;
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
                    _thermalVentNextTime[key] = _vfxClock + (thermalRatio >= 0.90f ? 0.14f : 0.20f);
                    Vector3 ventPos = ResolveHotAnchorWorld(av?.Visual, c.Grid, pos, c.Grid.Spec.HalfHeight);
                    Vector3 rearDir = new(-MathF.Sin(c.Yaw), 0f, -MathF.Cos(c.Yaw));
                    _particles.EmitThermalVent(ventPos, thermalRatio, camPos, hasCam, rearDir);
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
                    _thermalVentNextTime[key] = _vfxClock + (thermalRatio >= 0.90f ? 0.14f : 0.20f);
                    Vector3 ventPos = ResolveHotAnchorWorld(av?.Visual, s.Grid, pos, s.Grid.Spec.HalfHeight);
                    Vector3 rearDir = new(-MathF.Sin(s.Yaw), 0f, -MathF.Cos(s.Yaw));
                    _particles.EmitThermalVent(ventPos, thermalRatio, camPos, hasCam, rearDir);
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

    private void SyncStadiumFootball(MatchState state, float alpha)
    {
        if (_stadiumFootballMeshNode is null || !GodotObject.IsInstanceValid(_stadiumFootballMeshNode))
        {
            return;
        }
        var sf = state.StadiumFootball;
        if (!sf.Enabled)
        {
            _stadiumFootballMeshNode.Visible = false;
            return;
        }

        float a = Math.Clamp(alpha, 0f, 1f);
        Vector3 prevPos = new(sf.PrevPosX, sf.PrevPosY, sf.PrevPosZ);
        Vector3 currPos = new(sf.PosX, sf.PosY, sf.PosZ);
        Quaternion prevRot = new Quaternion(sf.PrevRotX, sf.PrevRotY, sf.PrevRotZ, sf.PrevRotW);
        Quaternion currRot = new Quaternion(sf.RotX, sf.RotY, sf.RotZ, sf.RotW);
        if (prevRot.LengthSquared() < 1e-6f) prevRot = Quaternion.Identity;
        else prevRot = prevRot.Normalized();
        if (currRot.LengthSquared() < 1e-6f) currRot = Quaternion.Identity;
        else currRot = currRot.Normalized();

        _stadiumFootballMeshNode.Position = prevPos.Lerp(currPos, a);
        _stadiumFootballMeshNode.Basis = new Basis(prevRot.Slerp(currRot, a));
        _stadiumFootballMeshNode.Visible = true;
    }

    private void SpawnVuvuzelaDiscordRings(Vector3 muzzlePos, Vector3 shotDir, Vector3 brakeRight)
    {
        Basis ringBasis = BuildBasisFromY(shotDir);
        Color c0 = new(4.4f, 0.60f, 3.6f, 0.94f);
        Color c1 = new(0.55f, 3.8f, 4.4f, 0.92f);
        Color c2 = new(4.6f, 3.1f, 0.45f, 0.92f);

        for (int r = 0; r < 3; r++)
        {
            Color startCol = r == 0 ? c0 : (r == 1 ? c1 : c2);
            float jitterU = (NextVfxSeed() - 0.5f) * 2.4f;
            Vector3 up = brakeRight.Cross(shotDir);
            Vector3 wobbleVel = shotDir * (34f + r * 14f) + brakeRight * jitterU + up * (jitterU * 0.6f);
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.MachRing,
                Position = muzzlePos + shotDir * (0.4f + r * 1.1f),
                Velocity = wobbleVel,
                BaseRotation = ringBasis,
                StartScale = new Vector3(0.42f + r * 0.14f, 0.28f, 0.42f + r * 0.14f),
                EndScale = new Vector3(2.4f + r * 0.7f, 0.55f, 2.4f + r * 0.7f),
                ColorStart = startCol,
                ColorEnd = startCol with { A = 0f },
                Age = 0f,
                Lifetime = 0.22f + r * 0.06f,
                Seed = NextVfxSeed(),
                Intensity = 1.9f
            });
        }
    }

    private void ConsumeStadiumGoalEvents(IReadOnlyList<ISimEvent> events, Vector3 camPos, bool hasCam)
    {
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not StadiumGoalEvent sg)
            {
                continue;
            }

            Vector3 goalPos = new(sg.GoalX, sg.GoalY, sg.GoalZ);
            // Celebratory golden confetti & Valais red/white spark fountain at goalmouth
            _gpuSparks.EmitSparkBurst(goalPos, Vector3.Up, 140, new Color(5.2f, 3.8f, 0.55f, 0.98f), 21f, 0.048f);
            _gpuSparks.EmitSparkBurst(goalPos, Vector3.Up, 70, new Color(4.6f, 0.45f, 0.45f, 0.98f), 17f, 0.045f);
            _gpuSparks.EmitSparkBurst(goalPos, Vector3.Up, 60, new Color(4.2f, 4.2f, 4.2f, 0.98f), 16f, 0.042f);
            _gpuSparks.EmitEmberBurst(goalPos, 95, new Color(5.0f, 3.5f, 0.50f, 0.96f), 11f, 0.055f);

            Basis ringBasis = BuildBasisFromY(Vector3.Up);
            AddTransient(new TransientVfx
            {
                Shape = VfxShape.Ring,
                Position = new Vector3(sg.GoalX, SionStadiumFootball.PitchSurfaceY + 0.25f, sg.GoalZ),
                Velocity = Vector3.Zero,
                BaseRotation = ringBasis,
                StartScale = new Vector3(1.2f, 1.0f, 1.2f),
                EndScale = new Vector3(18.0f, 1.4f, 18.0f),
                ColorStart = new Color(4.8f, 3.4f, 0.50f, 0.95f),
                ColorEnd = new Color(1.2f, 0.8f, 0.15f, 0f),
                Age = 0f,
                Lifetime = 0.75f,
                Seed = NextVfxSeed(),
                Intensity = 2.0f
            });
        }
    }
}
