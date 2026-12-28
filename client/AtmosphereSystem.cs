using System;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Single authority for Forward+ Vulkan atmospheric skybox, Sky IBL, 4-split PSSM sun light,
/// two-tier volumetric valley fog + aerial perspective, SSR, SSAO, AgX tonemapping,
/// normalized additive HDR bloom, and post-tonemap film grain (<see cref="CanvasLayer"/> Layer 5).
/// </summary>
public partial class AtmosphereSystem : Node
{
    private WorldEnvironment _worldEnv = null!;
    private Godot.Environment _env = null!;
    private Sky _sky = null!;
    private ShaderMaterial _skyMat = null!;
    private DirectionalLight3D _sun = null!;
    private FogVolume _valleyFog = null!;
    private FogMaterial _valleyFogMat = null!;
    private CanvasLayer _filmGrainLayer = null!;
    private ColorRect _filmGrainRect = null!;
    private ShaderMaterial _filmGrainMat = null!;
    private Texture3Drd? _flowTexRd;
    private ImageTexture3D? _dummyFlowTex;
    private bool _flowFieldPromoted;
    private VolumetricCompositorEffect? _volumetricEffect;
    private ClusterHiZCompositorEffect? _clusterHiZEffect;
    private GroundCoverCompositorEffect? _groundCoverEffect;
    private ContactShadowsCompositorEffect? _contactShadowsEffect;
    private Compositor? _compositor;
    private VolumetricEmitterPool _emitterPool = new();
    private readonly SkyVisibilitySystem _skyVis = new();
    private FoliageRenderer? _foliage;
    private ArenaMapKind _currentMapKind = ArenaMapKind.Sion;
    private WeatherState _targetWeather = WeatherPresets.ClearAlpine;
    private WeatherState _visualWeather = WeatherPresets.ClearAlpine;
    private float _elapsedWeatherTime;
    private bool _initialized;
    private Vector3 _liveSunDir = new Vector3(0.45f, 0.55f, 0.70f).Normalized();
    private float _liveSkyExposure = 1.0f;
    private float _tierMaxShadowDistM = 280f;
    private float _lastNightFactor;
    private float _lastOvercastDim = 1.0f;

    public WorldEnvironment WorldEnvironment => _worldEnv;
    public Godot.Environment Environment => _env;
    public DirectionalLight3D Sun => _sun;
    public FogVolume ValleyFogVolume => _valleyFog;
    public CanvasLayer FilmGrainLayer => _filmGrainLayer;
    public AtmosphereLutBaker.BakedAtmosphere? CurrentBaked { get; private set; }
    public ArenaMapKind CurrentMapKind => _currentMapKind;
    public bool HasAppliedMap => _initialized && CurrentBaked is not null;
    public VolumetricCompositorEffect? VolumetricEffect => _volumetricEffect;
    public ClusterHiZCompositorEffect? ClusterHiZEffect => _clusterHiZEffect;
    public GroundCoverCompositorEffect? GroundCoverEffect => _groundCoverEffect;
    public ContactShadowsCompositorEffect? ContactShadowsEffect => _contactShadowsEffect;
    public VolumetricEmitterPool EmitterPool => _emitterPool;
    public SkyVisibilitySystem SkyVisibility => _skyVis;
    public WeatherState CurrentVisualWeather => _visualWeather;
    public float NightFactor { get; private set; }

    // Live single-authority lighting & fog state consumed by PostOpaque GroundCoverCompositorEffect
    public Vector3 LiveSunDirection => _liveSunDir;
    public float LiveSunEnergy => _initialized ? _sun.LightEnergy : (CurrentBaked?.SunLightEnergy ?? 2.5f);
    public Color LiveSunColor => _initialized ? _sun.LightColor : (CurrentBaked?.SunLightColor ?? Colors.White);
    public Color LiveHazeColor => _initialized ? _env.FogLightColor : (CurrentBaked?.HazeColor ?? new Color(0.55f, 0.62f, 0.72f));
    public float LiveDepthFogDensity => _initialized ? (_env.FogEnabled ? _env.FogDensity : 0f) : (CurrentBaked?.Preset.DepthFogDensity ?? 0f);
    public float LiveVolumetricFogDensity => _initialized ? (_env.VolumetricFogEnabled ? _env.VolumetricFogDensity : 0f) : (CurrentBaked?.Preset.VolumetricFogDensity ?? 0f);
    public float LiveVolumetricFogLength => _initialized ? _env.VolumetricFogLength : (CurrentBaked?.Preset.FogMaxLengthMeters ?? 380f);
    public float LiveValleyFogDensity => _initialized ? (_valleyFog.Visible ? _valleyFogMat.Density : 0f) : (CurrentBaked?.Preset.ValleyVolumeDensity ?? 0f);
    public float LiveValleyFogBottomY => _initialized ? (_valleyFog.Position.Y - _valleyFog.Size.Y * 0.5f) : -35f;
    public float LiveValleyFogTopY => _initialized ? (_valleyFog.Position.Y + _valleyFog.Size.Y * 0.5f) : 75f;
    public float LiveValleyFogHeightFalloff => _initialized ? _valleyFogMat.HeightFalloff : (CurrentBaked?.Preset.ValleyVolumeHeightFalloff ?? 1.65f);
    public float LiveSkyExposure => _liveSkyExposure;
    public Vector4 LiveWeatherWind { get; private set; } = new(3.0f, 0f, 1.0f, 3.2f);

    public override void _Ready()
    {
        EnsureInitialized();
    }

    public override void _Process(double delta)
    {
        TryPromoteFlowFieldGlobal();
    }

    private void TryPromoteFlowFieldGlobal()
    {
        if (!_flowFieldPromoted &&
            _flowTexRd is not null &&
            _flowTexRd.TextureRdRid.IsValid &&
            RenderingServer.Singleton is not null)
        {
            _flowFieldPromoted = true;
            RenderingServer.GlobalShaderParameterSet("rtd_flow_field", _flowTexRd);
        }
    }

    public void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;

        Shader skyShader = GD.Load<Shader>("res://sky_atmosphere.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://sky_atmosphere.gdshader");
        _skyMat = new ShaderMaterial { Shader = skyShader };

        _sky = new Sky
        {
            SkyMaterial = _skyMat,
            ProcessMode = Sky.ProcessModeEnum.Quality,
            RadianceSize = Sky.RadianceSizeEnum.Size128
        };

        _env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = _sky,
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightSkyContribution = 0.78f,
            AmbientLightEnergy = 0.68f,

            // SDFGI permanently disabled; SkyVisibilitySystem + clamped sky cubemap is the single GI/ambient authority
            SdfgiEnabled = false,

            // Natural Valais AgX tonemapping: crisp sunlit limestone/snow with lifted cool-sky shadow detail
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapAgxWhite = 6.0f,
            TonemapAgxContrast = 1.34f,
            TonemapExposure = 1.02f,

            // Restrained post-tonemap grading for high-altitude Valais clarity without shadow crush
            AdjustmentEnabled = true,
            AdjustmentBrightness = 1.0f,
            AdjustmentContrast = 1.00f,
            AdjustmentSaturation = 1.03f,

            // Normalized additive bloom strictly above GlowHdrThreshold=1.0 (zero diffuse screen smear)
            GlowEnabled = true,
            GlowNormalized = true,
            GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Additive,
            GlowHdrThreshold = 1.0f,
            GlowHdrScale = 1.8f,
            GlowHdrLuminanceCap = 12.0f,
            GlowBloom = 0.0f,
            GlowIntensity = 0.40f,
            GlowStrength = 0.72f,

            // Screen-space reflections for visors, optics, bare steel, and Sion window_glass (tier-controlled)
            SsrEnabled = false,
            SsrMaxSteps = 16,
            SsrFadeIn = 0.15f,
            SsrFadeOut = 2.0f,
            SsrDepthTolerance = 0.22f,

            // Screen-space ambient occlusion for mech foot & building contact grounding
            SsaoEnabled = true,
            SsaoRadius = 1.15f,
            SsaoIntensity = 1.35f,
            SsaoPower = 1.25f,
            SsaoDetail = 0.45f,
            SsaoHorizon = 0.06f,
            SsaoSharpness = 0.98f,
            SsaoLightAffect = 0.12f,
            SsaoAOChannelAffect = 0.42f,

            // Tier 1: Froxel volumetric fog (enabled strictly for storm/mist presets; 0ms in clear weather)
            VolumetricFogEnabled = false,
            VolumetricFogTemporalReprojectionEnabled = true,
            VolumetricFogTemporalReprojectionAmount = 0.88f,
            VolumetricFogAmbientInject = 0.0f,
            VolumetricFogSkyAffect = 0.10f,

            // Tier 2: Far aerial perspective owned by volumetric_composite.glsl (disabled on Forward+ Vulkan)
            FogEnabled = false,
            FogMode = Godot.Environment.FogModeEnum.Depth,
            FogSkyAffect = 0.0f
        };

        _env.SetGlowLevel(0, 0.0f);
        _env.SetGlowLevel(1, 0.25f);
        _env.SetGlowLevel(2, 0.55f);
        _env.SetGlowLevel(3, 0.85f);
        _env.SetGlowLevel(4, 0.65f);
        _env.SetGlowLevel(5, 0.35f);
        _env.SetGlowLevel(6, 0.15f);

        _worldEnv = new WorldEnvironment
        {
            Name = "WorldEnv",
            Environment = _env
        };

        Vector3 defaultInvExtent = new(
            1f / (VolumetricCompositorEffect.FlowDimX * VolumetricCompositorEffect.FlowVoxelSizeMeters),
            1f / (VolumetricCompositorEffect.FlowDimY * VolumetricCompositorEffect.FlowVoxelSizeMeters),
            1f / (VolumetricCompositorEffect.FlowDimZ * VolumetricCompositorEffect.FlowVoxelSizeMeters));
        RegisterGlobalParamIfMissing("rtd_flow_origin", RenderingServer.GlobalShaderParameterType.Vec3, Vector3.Zero);
        RegisterGlobalParamIfMissing("rtd_flow_inv_extent", RenderingServer.GlobalShaderParameterType.Vec3, defaultInvExtent);
        RegisterGlobalParamIfMissing("rtd_weather_surface", RenderingServer.GlobalShaderParameterType.Vec4, new Vector4(0f, 0f, 1650f, 0f));
        RegisterGlobalParamIfMissing("rtd_weather_wind", RenderingServer.GlobalShaderParameterType.Vec4, new Vector4(3.0f, 0f, 1.0f, 3.2f));
        RegisterGlobalParamIfMissing("rtd_lighting_env", RenderingServer.GlobalShaderParameterType.Vec4, new Vector4(0f, 1f, 0f, 0f));
        _skyVis.EnsureInitialized(RegisterGlobalParamIfMissing);

        _dummyFlowTex ??= CreateDummyFlowTexture();
        RegisterGlobalParamIfMissing("rtd_flow_field", RenderingServer.GlobalShaderParameterType.Sampler3D, _dummyFlowTex);
        _flowFieldPromoted = false;

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            _flowTexRd = new Texture3Drd();
            _volumetricEffect = new VolumetricCompositorEffect(_flowTexRd, _emitterPool);
            _clusterHiZEffect = new ClusterHiZCompositorEffect();
            _groundCoverEffect = new GroundCoverCompositorEffect(_flowTexRd, _volumetricEffect);
            _contactShadowsEffect = new ContactShadowsCompositorEffect
            {
                RayLengthMeters = 0.50f,
                BaseMaxThicknessMeters = 0.28f,
                Strength = 0.42f,
                MaxDistanceMeters = 3200f
            };
            _compositor = new Compositor
            {
                // Order: ClusterHiZ (PostOpaque Hi-Z build + Phase 2 disocclusion)
                // -> GroundCover (depth-tests & shadows against cliffs) -> ContactShadows
                // -> Transparent (PomDecalPool, SionWater w/ depth_draw_always) -> Volumetric (PostTransparent).
                CompositorEffects = new Godot.Collections.Array<CompositorEffect> { _clusterHiZEffect, _groundCoverEffect, _contactShadowsEffect, _volumetricEffect }
            };
            _worldEnv.Compositor = _compositor;
        }

        AddChild(_worldEnv);

        _sun = new DirectionalLight3D
        {
            Name = "SunLight",
            ShadowEnabled = true,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits,
            DirectionalShadowMaxDistance = 280f,
            DirectionalShadowSplit1 = 0.055f,
            DirectionalShadowSplit2 = 0.19f,
            DirectionalShadowSplit3 = 0.48f,
            DirectionalShadowBlendSplits = false,
            DirectionalShadowFadeStart = 0.85f,
            DirectionalShadowPancakeSize = 20f,
            ShadowBlur = 1.25f,
            ShadowBias = 0.06f,
            ShadowNormalBias = 0.75f,
            LightAngularDistance = 0.53f
        };
        AddChild(_sun);
        ApplyAtmosphereConfig(GraphicsSettings.GetAtmosphereQualityConfig(TerrainQuality.High));

        _valleyFogMat = new FogMaterial
        {
            Density = 0.0f,
            HeightFalloff = 1.65f,
            EdgeFade = 0.12f
        };
        _valleyFog = new FogVolume
        {
            Name = "ValleyMistVolume",
            Shape = RenderingServer.FogVolumeShape.Box,
            Material = _valleyFogMat,
            Visible = false
        };
        AddChild(_valleyFog);

        Shader grainShader = GD.Load<Shader>("res://film_grain.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://film_grain.gdshader");
        _filmGrainMat = new ShaderMaterial { Shader = grainShader };
        _filmGrainMat.SetShaderParameter("grain_strength", 0.0045f);
        _filmGrainMat.SetShaderParameter("rcas_sharpness", 0.02f);

        _filmGrainLayer = new CanvasLayer
        {
            Name = "FilmGrainLayer",
            Layer = 5
        };
        _filmGrainRect = new ColorRect
        {
            Name = "FilmGrainRect",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Material = _filmGrainMat,
            Color = Colors.White,
            AnchorLeft = 0f,
            AnchorTop = 0f,
            AnchorRight = 1f,
            AnchorBottom = 1f,
            OffsetLeft = 0f,
            OffsetTop = 0f,
            OffsetRight = 0f,
            OffsetBottom = 0f
        };
        _filmGrainLayer.AddChild(_filmGrainRect);
        AddChild(_filmGrainLayer);
    }

    public void BindFoliageRenderer(FoliageRenderer foliage)
    {
        _foliage = foliage;
    }

    public void RebuildSkyVisibility(
        ArenaMapKind mapKind,
        TerrainField terrain,
        SionCityCatalog? cityCatalog,
        SionCityDestructionState? destruction,
        System.Collections.Generic.IReadOnlyList<ArenaBoxSpec>? arenaCoverBoxes)
    {
        EnsureInitialized();
        _skyVis.RebuildForMap(mapKind, terrain, cityCatalog, destruction, arenaCoverBoxes);
    }

    public void SyncSkyVisibility(MatchState? state)
    {
        _skyVis.Sync(state);
    }

    public void ApplyMap(ArenaMapKind mapKind)
    {
        EnsureInitialized();
        _currentMapKind = mapKind;

        AtmosphereLutBaker.BakedAtmosphere baked = AtmosphereLutBaker.GetOrBake(mapKind);
        AtmosphereLutBaker.AtmospherePreset preset = baked.Preset;
        CurrentBaked = baked;

        _skyMat.SetShaderParameter("skyview_lut", baked.SkyViewTexture);
        _skyMat.SetShaderParameter("sun_dir", baked.SunDirection);
        _skyMat.SetShaderParameter("sun_transmittance", baked.SunTransmittance);
        _skyMat.SetShaderParameter("horizon_elev", baked.HorizonElevationRad);
        _skyMat.SetShaderParameter("sun_disc_intensity", preset.SunDiscIntensity);
        _skyMat.SetShaderParameter("mie_aureole_strength", preset.MieAureoleStrength);
        _skyMat.SetShaderParameter("sky_exposure", 1.0f);

        _sun.DirectionalShadowMaxDistance = MathF.Min(preset.ShadowMaxDistance, _tierMaxShadowDistM);

        _env.VolumetricFogLength = preset.FogMaxLengthMeters;
        _env.VolumetricFogDetailSpread = preset.VolumetricFogDetailSpread;
        _env.VolumetricFogAnisotropy = preset.VolumetricFogAnisotropy;
        _env.VolumetricFogEmissionEnergy = 0f;
        _env.VolumetricFogEmission = Colors.Black;

        _valleyFog.Size = preset.ValleyVolumeSize;
        _valleyFog.Position = preset.ValleyVolumePosition;
        _valleyFogMat.HeightFalloff = preset.ValleyVolumeHeightFalloff;
        _valleyFogMat.EdgeFade = preset.ValleyVolumeEdgeFade;
        _valleyFogMat.Emission = Colors.Black;

        _env.FogDepthBegin = preset.DepthFogBegin;
        _env.FogDepthEnd = preset.DepthFogEnd;
        _env.FogDepthCurve = preset.DepthFogCurve;
        _env.FogAerialPerspective = preset.DepthFogAerialPerspective;
        _env.FogSunScatter = preset.DepthFogSunScatter;

        WeatherState defaultWeather = WeatherPresets.ForMode(WeatherMode.Clear, mapKind);
        _volumetricEffect?.SetSkyViewImage(baked.SkyViewImage);
        _volumetricEffect?.ResetCloudHistory();
        SnapWeather(defaultWeather);
    }

    public void SetTargetWeather(WeatherState next)
    {
        ArgumentNullException.ThrowIfNull(next);
        EnsureInitialized();
        var sanitized = next.Clone();
        sanitized.Sanitize();
        if (_currentMapKind == ArenaMapKind.Desert && sanitized.Mode == WeatherMode.LiveSion)
        {
            sanitized = WeatherPresets.ClearDesert;
        }
        _targetWeather = sanitized;
        _visualWeather.Mode = sanitized.Mode;
        _visualWeather.Source = sanitized.Source;
        _visualWeather.TimeOfDay = sanitized.TimeOfDay;
        _visualWeather.WmoCode = sanitized.WmoCode;
        _visualWeather.ObservedAtUnixSeconds = sanitized.ObservedAtUnixSeconds;
        _visualWeather.SolarElevationDeg = sanitized.SolarElevationDeg;
        _visualWeather.SolarAzimuthDeg = sanitized.SolarAzimuthDeg;
    }

    public bool MatchesVisualWeather(WeatherState next)
    {
        if (next is null || !_initialized || CurrentBaked is null)
        {
            return false;
        }
        return _visualWeather.Mode == next.Mode &&
               _visualWeather.TimeOfDay == next.TimeOfDay &&
               MathF.Abs(_visualWeather.SolarElevationDeg - next.SolarElevationDeg) <= 0.1f &&
               MathF.Abs(_visualWeather.SolarAzimuthDeg - next.SolarAzimuthDeg) <= 0.1f &&
               MathF.Abs(_visualWeather.CloudCover - next.CloudCover) <= 1e-3f &&
               MathF.Abs(_visualWeather.LowCloudCover - next.LowCloudCover) <= 1e-3f &&
               MathF.Abs(_visualWeather.HighCloudCover - next.HighCloudCover) <= 1e-3f &&
               MathF.Abs(_visualWeather.CloudType - next.CloudType) <= 1e-3f &&
               MathF.Abs(_visualWeather.PrecipitationIntensity - next.PrecipitationIntensity) <= 1e-3f &&
               MathF.Abs(_visualWeather.RainMix - next.RainMix) <= 1e-3f &&
               MathF.Abs(_visualWeather.ValleyFogDensity - next.ValleyFogDensity) <= 1e-3f &&
               MathF.Abs(_visualWeather.SurfaceWetness - next.SurfaceWetness) <= 1e-3f &&
               MathF.Abs(_visualWeather.SnowCover - next.SnowCover) <= 1e-3f &&
               MathF.Abs(_visualWeather.WindSpeedMps - next.WindSpeedMps) <= 0.05f &&
               MathF.Abs(_visualWeather.WindDirectionDeg - next.WindDirectionDeg) <= 0.25f;
    }

    public void SnapWeather(WeatherState next)
    {
        ArgumentNullException.ThrowIfNull(next);
        EnsureInitialized();
        var sanitized = next.Clone();
        sanitized.Sanitize();
        if (_currentMapKind == ArenaMapKind.Desert && sanitized.Mode == WeatherMode.LiveSion)
        {
            sanitized = WeatherPresets.ClearDesert;
        }
        _targetWeather = sanitized.Clone();
        _visualWeather = sanitized;
        _volumetricEffect?.ResetCloudHistory();
        ApplyVisualWeatherToScene();
    }

    public void UpdateWeather(float dt)
    {
        if (!_initialized)
        {
            return;
        }
        TryPromoteFlowFieldGlobal();

        float clampedDt = float.IsFinite(dt) ? Math.Clamp(dt, 0f, 0.25f) : 0f;
        float alpha = 1f - MathF.Exp(-clampedDt / 5.0f);
        _elapsedWeatherTime += clampedDt * (0.25f + _visualWeather.PrecipitationIntensity);

        _visualWeather.Mode = _targetWeather.Mode;
        _visualWeather.Source = _targetWeather.Source;
        _visualWeather.TimeOfDay = _targetWeather.TimeOfDay;
        _visualWeather.WmoCode = _targetWeather.WmoCode;
        _visualWeather.ObservedAtUnixSeconds = _targetWeather.ObservedAtUnixSeconds;
        _visualWeather.SolarElevationDeg = Mathf.Lerp(_visualWeather.SolarElevationDeg, _targetWeather.SolarElevationDeg, alpha);
        _visualWeather.SolarAzimuthDeg = LerpAngleDeg(_visualWeather.SolarAzimuthDeg, _targetWeather.SolarAzimuthDeg, alpha);

        _visualWeather.CloudCover = Mathf.Lerp(_visualWeather.CloudCover, _targetWeather.CloudCover, alpha);
        _visualWeather.LowCloudCover = Mathf.Lerp(_visualWeather.LowCloudCover, _targetWeather.LowCloudCover, alpha);
        _visualWeather.HighCloudCover = Mathf.Lerp(_visualWeather.HighCloudCover, _targetWeather.HighCloudCover, alpha);
        _visualWeather.CloudType = Mathf.Lerp(_visualWeather.CloudType, _targetWeather.CloudType, alpha);
        _visualWeather.PrecipitationIntensity = Mathf.Lerp(_visualWeather.PrecipitationIntensity, _targetWeather.PrecipitationIntensity, alpha);
        _visualWeather.RainMix = Mathf.Lerp(_visualWeather.RainMix, _targetWeather.RainMix, alpha);
        _visualWeather.ValleyFogDensity = Mathf.Lerp(_visualWeather.ValleyFogDensity, _targetWeather.ValleyFogDensity, alpha);
        _visualWeather.SurfaceWetness = Mathf.Lerp(_visualWeather.SurfaceWetness, _targetWeather.SurfaceWetness, alpha);
        _visualWeather.SnowCover = Mathf.Lerp(_visualWeather.SnowCover, _targetWeather.SnowCover, alpha);
        _visualWeather.TemperatureC = Mathf.Lerp(_visualWeather.TemperatureC, _targetWeather.TemperatureC, alpha);

        System.Numerics.Vector3 curWind = _visualWeather.ComputeWindVectorXZ();
        System.Numerics.Vector3 tgtWind = _targetWeather.ComputeWindVectorXZ();
        System.Numerics.Vector3 nextWind = System.Numerics.Vector3.Lerp(curWind, tgtWind, alpha);
        float speed = nextWind.Length();
        _visualWeather.WindSpeedMps = speed;
        if (speed > 0.05f)
        {
            float rad = MathF.Atan2(-nextWind.X, nextWind.Z);
            float deg = rad * (180f / MathF.PI);
            _visualWeather.WindDirectionDeg = deg < 0f ? deg + 360f : deg;
        }
        else
        {
            _visualWeather.WindDirectionDeg = LerpAngleDeg(_visualWeather.WindDirectionDeg, _targetWeather.WindDirectionDeg, alpha);
        }

        ApplyVisualWeatherToScene();
    }

    private void ApplyVisualWeatherToScene()
    {
        if (CurrentBaked is not { } baked)
        {
            return;
        }
        AtmosphereLutBaker.AtmospherePreset preset = baked.Preset;

        bool useDynamicSolar = _visualWeather.TimeOfDay != TimeOfDayMode.Day ||
            _visualWeather.Mode == WeatherMode.GoldenHour ||
            _visualWeather.Mode == WeatherMode.NightClear ||
            (_currentMapKind == ArenaMapKind.Sion &&
             (_visualWeather.Mode == WeatherMode.LiveSion ||
              MathF.Abs(_visualWeather.SolarElevationDeg - 36f) > 0.5f));

        float solarElevDeg = useDynamicSolar ? _visualWeather.SolarElevationDeg : -preset.SunPitchDeg;
        float solarAzDeg = _visualWeather.SolarAzimuthDeg;
        float nightFactor = useDynamicSolar ? SmoothStep(2.0f, -2.0f, solarElevDeg) : 0f;
        NightFactor = nightFactor;

        float cloudSoft = Math.Clamp(_visualWeather.LowCloudCover * 0.75f + _visualWeather.ValleyFogDensity * 0.25f, 0f, 1f);
        float overcastDim = Mathf.Lerp(1.0f, 0.34f, _visualWeather.LowCloudCover * (0.45f + 0.55f * _visualWeather.PrecipitationIntensity));
        float twilightDip = useDynamicSolar ? (1.0f - 0.85f * MathF.Exp(-(solarElevDeg * solarElevDeg) / 6.0f)) : 1.0f;
        float dayElevAtten = useDynamicSolar ? Math.Clamp(SmoothStep(-1.0f, 22.0f, solarElevDeg) * 0.65f + 0.35f, 0.35f, 1.0f) : 1.0f;

        float dayPitchDeg = useDynamicSolar ? -Math.Clamp(solarElevDeg, 3.0f, 82.0f) : preset.SunPitchDeg;
        float dayYawDeg = useDynamicSolar ? AzimuthToLightYawDeg(solarAzDeg) : preset.SunYawDeg;

        float moonElevDeg = Math.Clamp(-solarElevDeg + 18f, 28f, 38f);
        float moonAzDeg = (solarAzDeg + 165f) % 360f;
        float moonPitchDeg = -moonElevDeg;
        float moonYawDeg = AzimuthToLightYawDeg(moonAzDeg);

        float activePitch = nightFactor >= 0.5f ? moonPitchDeg : dayPitchDeg;
        float activeYaw = nightFactor >= 0.5f ? moonYawDeg : dayYawDeg;
        Vector3 activeLightDir = AtmosphereLutBaker.ComputeSunDirection(activePitch, activeYaw);
        _liveSunDir = activeLightDir;

        Color moonLightColor = new(0.70f, 0.82f, 1.0f);
        float goldenWarmth = (useDynamicSolar && solarElevDeg < 22f && nightFactor < 0.5f)
            ? SmoothStep(22.0f, 10.0f, solarElevDeg) * (1.0f - nightFactor * 2.0f)
            : 0f;
        Color goldenSunColor = new(1.0f, 0.74f, 0.42f);
        Color daySunColor = baked.SunLightColor.Lerp(goldenSunColor, goldenWarmth);
        if (_currentMapKind == ArenaMapKind.Sion && nightFactor < 0.5f && goldenWarmth < 0.25f)
        {
            daySunColor = daySunColor.Lerp(new Color(1.0f, 0.91f, 0.76f), 0.16f);
        }
        float dayEnergy = baked.SunLightEnergy * overcastDim * twilightDip * dayElevAtten;
        float moonEnergy = 0.44f * (1.0f - 0.30f * _visualWeather.PrecipitationIntensity);
        float sunCrossoverFade = useDynamicSolar ? SmoothStep(0.5f, 0.18f, nightFactor) : 1.0f;
        float moonCrossoverFade = useDynamicSolar ? SmoothStep(0.5f, 0.82f, nightFactor) : 0.0f;

        _sun.RotationDegrees = new Vector3(activePitch, activeYaw, 0f);
        _sun.LightColor = daySunColor.Lerp(moonLightColor, nightFactor);
        _sun.LightEnergy = nightFactor >= 0.5f
            ? moonEnergy * moonCrossoverFade
            : dayEnergy * sunCrossoverFade;
        _sun.ShadowBlur = Mathf.Lerp(1.25f, 2.6f, cloudSoft);

        float fogMix = Math.Clamp((_visualWeather.ValleyFogDensity - 0.12f) / 0.88f, 0f, 1f);
        float overcastT = Math.Clamp((1.0f - overcastDim) / 0.66f, 0f, 1f);
        float sionSkyScale = _currentMapKind == ArenaMapKind.Sion ? Mathf.Lerp(1.02f, 0.98f, overcastT) : 1.0f;
        float skyExp = Mathf.Lerp(1.0f, 0.62f, _visualWeather.LowCloudCover * (0.40f + 0.60f * _visualWeather.PrecipitationIntensity)) * sionSkyScale;
        skyExp *= Mathf.Lerp(1.0f, 0.20f, nightFactor);
        _liveSkyExposure = skyExp;
        float sionAureoleScale = _currentMapKind == ArenaMapKind.Sion ? Mathf.Lerp(0.55f, 1.0f, fogMix) : 1.0f;
        _skyMat.SetShaderParameter("sun_dir", activeLightDir);
        _skyMat.SetShaderParameter("sky_exposure", skyExp);
        _skyMat.SetShaderParameter("sun_disc_intensity", preset.SunDiscIntensity * (1.0f - nightFactor) * (1.0f - _visualWeather.LowCloudCover * 0.7f));
        _skyMat.SetShaderParameter("mie_aureole_strength", preset.MieAureoleStrength * sionAureoleScale * Mathf.Lerp(1.0f, 0.25f, nightFactor));

        _lastNightFactor = nightFactor;
        _lastOvercastDim = overcastDim;
        _contactShadowsEffect?.SetSunState(activeLightDir, _sun.LightEnergy, nightFactor);
        UpdateAmbientLight();
        _skyVis.UpdateSunBounce(_liveSunDir, _sun.LightEnergy, _sun.LightColor, nightFactor, overcastDim, _currentMapKind);

        Color stormHaze = new(0.36f, 0.42f, 0.49f);
        Color haze = baked.HazeColor.Lerp(stormHaze, fogMix * 0.75f);
        if (goldenWarmth > 0.01f)
        {
            haze = haze.Lerp(new Color(0.95f, 0.68f, 0.42f), goldenWarmth * (1.0f - fogMix * 0.7f) * 0.55f);
        }
        if (nightFactor > 0.01f)
        {
            haze = haze.Lerp(new Color(0.085f, 0.125f, 0.195f), nightFactor * 0.90f);
        }

        bool stormOrMist = fogMix > 0.01f;
        _env.VolumetricFogEnabled = stormOrMist;
        _env.VolumetricFogDensity = stormOrMist ? Mathf.Lerp(0.0004f, 0.0055f, fogMix) : 0f;
        _env.VolumetricFogAlbedo = haze;
        _valleyFog.Visible = stormOrMist;
        _valleyFogMat.Density = stormOrMist ? Mathf.Lerp(0f, 0.018f, fogMix) : 0f;
        _valleyFogMat.Albedo = haze;
        // Single chromatic aerial-perspective owner is volumetric_composite.glsl on Forward+ Vulkan.
        _env.FogEnabled = _volumetricEffect is null;
        _env.FogLightColor = haze;
        _env.FogDensity = _volumetricEffect is null
            ? Mathf.Lerp(preset.DepthFogDensity, Math.Min(0.95f, preset.DepthFogDensity + 0.48f), fogMix)
            : 0f;

        System.Numerics.Vector3 windVelNum = _visualWeather.ComputeWindVectorXZ();
        Vector3 windVel = new(windVelNum.X, 0f, windVelNum.Z);
        Vector4 windVec4 = new(windVel.X, 0f, windVel.Z, _visualWeather.WindSpeedMps);
        LiveWeatherWind = windVec4;
        if (AreWeatherGlobalsRegistered && RenderingServer.Singleton is not null)
        {
            RenderingServer.GlobalShaderParameterSet(
                "rtd_weather_surface",
                new Vector4(_visualWeather.SurfaceWetness, _visualWeather.SnowCover, _visualWeather.GetSnowLineWorldY(), _elapsedWeatherTime));
            RenderingServer.GlobalShaderParameterSet(
                "rtd_weather_wind",
                windVec4);
            RenderingServer.GlobalShaderParameterSet(
                "rtd_lighting_env",
                new Vector4(nightFactor, overcastDim, fogMix, _visualWeather.PrecipitationIntensity));
        }

        _foliage?.SetWeatherWind(windVel, _visualWeather.WindSpeedMps);

        if (_volumetricEffect is not null)
        {
            Color ambCol = _currentMapKind == ArenaMapKind.Sion
                ? new Color(
                    MathF.Max(0.10f, haze.R * 0.65f),
                    MathF.Max(0.13f, haze.G * 0.68f),
                    MathF.Max(0.18f, haze.B * 0.76f))
                : new Color(
                    MathF.Max(0.05f, haze.R * 0.55f),
                    MathF.Max(0.06f, haze.G * 0.55f),
                    MathF.Max(0.08f, haze.B * 0.58f));
            _volumetricEffect.SetAtmosphere(
                activeLightDir,
                MathF.Max(0.08f, _sun.LightEnergy),
                _sun.LightColor,
                ambCol,
                extinctionScale: _currentMapKind == ArenaMapKind.Sion ? 0.95f : 0.85f,
                nightFactor: nightFactor);

            bool isSionClearDay = _currentMapKind == ArenaMapKind.Sion &&
                                  _visualWeather.Mode == WeatherMode.Clear &&
                                  nightFactor < 0.2f;
            float farFogDensity = _currentMapKind == ArenaMapKind.Sion
                ? Mathf.Lerp(0.000158f, 0.0019f, fogMix)
                : Mathf.Lerp(0.00008f, 0.0012f, fogMix);
            float farFogHeightFalloff = _currentMapKind == ArenaMapKind.Sion
                ? Mathf.Lerp(0.00080f, 0.0042f, fogMix)
                : 0.0075f;
            float farFogBaseY = _currentMapKind == ArenaMapKind.Sion ? Mathf.Lerp(-48f, -20f, fogMix) : -8f;
            float farFogStrength = _currentMapKind == ArenaMapKind.Sion
                ? Math.Clamp(Mathf.Lerp(0.80f, 0.96f, fogMix), 0f, 1f)
                : Mathf.Lerp(0.32f, 0.85f, fogMix);
            float effCloudCover = isSionClearDay ? MathF.Max(_visualWeather.CloudCover, 0.06f) : _visualWeather.CloudCover;
            float effLowCover = isSionClearDay ? _visualWeather.LowCloudCover : _visualWeather.LowCloudCover;
            float effHighCover = isSionClearDay ? MathF.Max(_visualWeather.HighCloudCover, 0.96f) : _visualWeather.HighCloudCover;
            float effCloudType = isSionClearDay ? MathF.Max(_visualWeather.CloudType, 0.48f) : _visualWeather.CloudType;
            float cloudShadowStrength = (isSionClearDay ? 0.08f : 0.88f) * (1.0f - 0.55f * nightFactor);
            _volumetricEffect.SetWeather(
                windVel,
                farFogDensity,
                farFogHeightFalloff: farFogHeightFalloff,
                farFogBaseY: farFogBaseY,
                farFogStrength,
                haze,
                effCloudCover,
                effLowCover,
                effHighCover,
                effCloudType,
                _visualWeather.PrecipitationIntensity,
                cloudShadowStrength);
        }
    }

    private static float AzimuthToLightYawDeg(float azDeg)
    {
        float rad = azDeg * (MathF.PI / 180f);
        float dx = MathF.Sin(rad);
        float dz = -MathF.Cos(rad);
        return MathF.Atan2(dx, dz) * (180f / MathF.PI);
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float LerpAngleDeg(float a, float b, float t)
    {
        float diff = ((b - a + 540f) % 360f) - 180f;
        float res = (a + diff * t) % 360f;
        return res < 0f ? res + 360f : res;
    }

    public void BindEmitterPool(VolumetricEmitterPool pool)
    {
        _emitterPool = pool ?? throw new ArgumentNullException(nameof(pool));
        _volumetricEffect?.SetEmitterPool(pool);
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        EnsureInitialized();

        _volumetricEffect?.ApplyGraphicsSettings(settings);
        _contactShadowsEffect?.SetActive(true);
        ApplyAtmosphereConfig(GraphicsSettings.GetAtmosphereQualityConfig(settings.TerrainQuality));

        UpdateAmbientLight();
        _skyVis.UpdateSunBounce(_liveSunDir, _sun.LightEnergy, _sun.LightColor, _lastNightFactor, _lastOvercastDim, _currentMapKind);
    }

    private void UpdateAmbientLight()
    {
        if (!_initialized)
        {
            return;
        }

        // Supply clamped sky-hemisphere + cool mineral ground-bounce fill so shadowed
        // canyon facades, streets, and rain banks lift off #000000 with warm-sun vs cool-shade contrast.
        float overcastT = Math.Clamp((1.0f - _lastOvercastDim) / 0.66f, 0f, 1f);
        float skyContrib = _currentMapKind == ArenaMapKind.Sion
            ? Mathf.Lerp(0.85f, 0.86f, overcastT)
            : Mathf.Lerp(0.72f, 0.76f, overcastT);
        float daySkyEnergy = _currentMapKind == ArenaMapKind.Sion
            ? Mathf.Lerp(0.86f, 0.74f, overcastT)
            : Mathf.Lerp(0.46f, 0.54f, overcastT);
        Color clearGroundBounce = _currentMapKind == ArenaMapKind.Desert
            ? new Color(0.64f, 0.47f, 0.32f)
            : new Color(0.50f, 0.60f, 0.75f);
        Color overcastGroundBounce = new(0.42f, 0.44f, 0.48f);
        Color nightFill = new(0.14f, 0.22f, 0.40f);
        Color groundBounce = clearGroundBounce.Lerp(overcastGroundBounce, overcastT).Lerp(nightFill, _lastNightFactor);

        _skyMat.SetShaderParameter("cubemap_horizon_clamp", 1.0f);
        _env.AmbientLightSource = Godot.Environment.AmbientSource.Sky;
        _env.AmbientLightColor = groundBounce;
        _env.AmbientLightSkyContribution = Mathf.Lerp(skyContrib, 0.65f, _lastNightFactor);
        _env.AmbientLightEnergy = Mathf.Lerp(daySkyEnergy, 0.18f, _lastNightFactor);
        _skyVis.SetStrength(Mathf.Lerp(1.0f, 0.45f, _lastNightFactor));
    }

    private void ApplyAtmosphereConfig(AtmosphereQualityConfig atmoCfg)
    {
        _tierMaxShadowDistM = atmoCfg.MaxShadowDistM;
        _env.SsrEnabled = atmoCfg.SsrEnabled;
        _env.SsrMaxSteps = atmoCfg.SsrMaxSteps;
        _env.SsaoEnabled = atmoCfg.SsaoEnabled;

        _sun.DirectionalShadowMode = atmoCfg.UseFourSplits
            ? DirectionalLight3D.ShadowMode.Parallel4Splits
            : DirectionalLight3D.ShadowMode.Parallel2Splits;
        _sun.DirectionalShadowBlendSplits = atmoCfg.ShadowBlendSplits;
        _sun.DirectionalShadowMaxDistance = MathF.Min(CurrentBaked?.Preset.ShadowMaxDistance ?? atmoCfg.MaxShadowDistM, atmoCfg.MaxShadowDistM);

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            RenderingServer.DirectionalShadowAtlasSetSize(atmoCfg.ShadowAtlasSize, true);
            var godotShadowFilter = atmoCfg.ShadowFilterQuality switch
            {
                ShadowFilterQualityLevel.SoftVeryLow => RenderingServer.ShadowQuality.SoftVeryLow,
                ShadowFilterQualityLevel.SoftLow => RenderingServer.ShadowQuality.SoftLow,
                ShadowFilterQualityLevel.SoftMedium => RenderingServer.ShadowQuality.SoftMedium,
                _ => RenderingServer.ShadowQuality.SoftHigh
            };
            RenderingServer.DirectionalSoftShadowFilterSetQuality(godotShadowFilter);
            var godotSsaoQuality = atmoCfg.SsaoQuality switch
            {
                SsaoQualityLevel.VeryLow => RenderingServer.EnvironmentSsaoQuality.VeryLow,
                SsaoQualityLevel.Low => RenderingServer.EnvironmentSsaoQuality.Low,
                SsaoQualityLevel.Medium => RenderingServer.EnvironmentSsaoQuality.Medium,
                _ => RenderingServer.EnvironmentSsaoQuality.High
            };
            RenderingServer.EnvironmentSetSsaoQuality(godotSsaoQuality, true, 0.5f, atmoCfg.SsaoBlurPasses, 50f, 220f);
        }
    }

    public override void _ExitTree()
    {
        _flowFieldPromoted = false;
        if (_worldEnv is not null && GodotObject.IsInstanceValid(_worldEnv))
        {
            _worldEnv.Compositor = null;
        }
        if (AreFlowGlobalsRegistered && RenderingServer.Singleton is not null)
        {
            _dummyFlowTex ??= CreateDummyFlowTexture();
            RenderingServer.GlobalShaderParameterSet("rtd_flow_field", _dummyFlowTex);
        }
        if (_flowTexRd is not null)
        {
            _flowTexRd.TextureRdRid = new Rid();
        }
        if (_contactShadowsEffect is not null)
        {
            _contactShadowsEffect.Enabled = false;
            _contactShadowsEffect.SetActive(false);
            if (RenderingServer.GetRenderingDevice() is not null)
            {
                RenderingServer.CallOnRenderThread(Callable.From(_contactShadowsEffect.DisposeRdResources));
            }
        }
        if (_groundCoverEffect is not null)
        {
            _groundCoverEffect.Enabled = false;
            _groundCoverEffect.SetActive(false);
            if (RenderingServer.GetRenderingDevice() is not null)
            {
                RenderingServer.CallOnRenderThread(Callable.From(_groundCoverEffect.DisposeRdResources));
            }
        }
        if (_clusterHiZEffect is not null)
        {
            _clusterHiZEffect.Enabled = false;
            _clusterHiZEffect.SetCliffActive(false);
            _clusterHiZEffect.SetRcgaActive(false);
            if (RenderingServer.GetRenderingDevice() is not null)
            {
                RenderingServer.CallOnRenderThread(Callable.From(_clusterHiZEffect.DisposeRdResources));
            }
        }
        _skyVis.Dispose();
        if (_volumetricEffect is not null)
        {
            _volumetricEffect.Enabled = false;
            if (RenderingServer.GetRenderingDevice() is not null)
            {
                RenderingServer.CallOnRenderThread(Callable.From(_volumetricEffect.DisposeRdResources));
                RenderingServer.ForceSync();
            }
        }
        else if (RenderingServer.GetRenderingDevice() is not null)
        {
            RenderingServer.ForceSync();
        }
    }

    private static ImageTexture3D CreateDummyFlowTexture()
    {
        var dummyImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgbah);
        dummyImg.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
        var tex = new ImageTexture3D();
        tex.Create(Image.Format.Rgbah, 1, 1, 1, false, new Godot.Collections.Array<Image> { dummyImg });
        return tex;
    }

    private static readonly System.Collections.Generic.HashSet<string> RegisteredGlobals = new();
    public static bool AreFlowGlobalsRegistered =>
        RegisteredGlobals.Contains("rtd_flow_field") &&
        RegisteredGlobals.Contains("rtd_flow_origin") &&
        RegisteredGlobals.Contains("rtd_flow_inv_extent");

    public static bool AreWeatherGlobalsRegistered =>
        RegisteredGlobals.Contains("rtd_weather_surface") &&
        RegisteredGlobals.Contains("rtd_weather_wind") &&
        RegisteredGlobals.Contains("rtd_lighting_env");

    private static void RegisterGlobalParamIfMissing(
        StringName name,
        RenderingServer.GlobalShaderParameterType type,
        Variant defaultValue)
    {
        string key = name.ToString();
        if (RegisteredGlobals.Contains(key))
        {
            RenderingServer.GlobalShaderParameterSet(name, defaultValue);
            return;
        }
        RegisteredGlobals.Add(key);
        RenderingServer.GlobalShaderParameterAdd(name, type, defaultValue);
    }
}
