using System;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Zero-CPU-loop GPU precipitation (<see cref="GpuParticles3D"/>, 16,384 camera-wrapped drops/flakes)
/// with a <c>32x32</c> <c>R32F</c> overhead shelter occlusion mask fed by
/// <see cref="SionCityDestructionState.TryGetActiveRoofAt"/> (Pont de Chandoline, Gare SBB perrons,
/// arcades, intact building roofs). Runs at <c>0.00 ms</c> when dry (<c>AmountRatio = 0</c>).
/// </summary>
public partial class GpuWeatherPrecipitation : Node3D
{
    public const int Capacity = 16_384;
    public const int ShelterGridRes = 32;
    public const float ShelterCellSpacingMeters = 2.25f;
    public const float ShelterGridExtentMeters = ShelterGridRes * ShelterCellSpacingMeters; // 72.0 m
    public const float ShelterLocalOverhangMarginMeters = 88.0f; // covers max Sion building overhang (79.18 m) + safety margin
    public const float ShelterLocalCheckRadiusMeters = ShelterGridExtentMeters * 0.5f + ShelterLocalOverhangMarginMeters; // 124.0 m
    public const float NoRoofSentinelY = -10_000f;

    private static readonly Vector3 PrecipBoxSize = new(64f, 32f, 64f);

    private GpuParticles3D _particles = null!;
    private ShaderMaterial _processMat = null!;
    private ShaderMaterial _drawMat = null!;
    private Image _roofImage = null!;
    private ImageTexture _roofTex = null!;
    private readonly float[] _roofHeights = new float[ShelterGridRes * ShelterGridRes];
    private readonly byte[] _roofBytes = new byte[ShelterGridRes * ShelterGridRes * sizeof(float)];

    private bool _initialized;
    private bool _hasMaskCenter;
    private Vector2 _lastMaskCenterXZ;
    private int _lastCityRenderVersion = -1;
    private SionCityDestructionState? _lastCityRef;
    private readonly int[] _lastCityTileVers = new int[SionCityCatalog.TileCount];
    private Func<float, float, float?>? _shelterOverride;
    private float _densityTierScale = 1.0f;

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _densityTierScale = settings.TerrainQuality switch
        {
            TerrainQuality.Medium => 0.35f,
            TerrainQuality.High => 0.65f,
            _ => 1.00f
        };
    }

    public GpuParticles3D ParticlesNode => _particles;
    public int ShelterMaskUpdates { get; private set; }
    public Vector2 LastShelterOriginXZ { get; private set; }

    public override void _Ready()
    {
        EnsureInitialized();
    }

    public void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;

        Array.Fill(_roofHeights, NoRoofSentinelY);
        Buffer.BlockCopy(_roofHeights, 0, _roofBytes, 0, _roofBytes.Length);
        _roofImage = Image.CreateFromData(ShelterGridRes, ShelterGridRes, false, Image.Format.Rf, _roofBytes);
        _roofTex = ImageTexture.CreateFromImage(_roofImage);

        Shader processShader = GD.Load<Shader>("res://shaders/weather_precip_process.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://shaders/weather_precip_process.gdshader");
        Shader drawShader = GD.Load<Shader>("res://shaders/weather_precip_draw.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://shaders/weather_precip_draw.gdshader");

        _processMat = new ShaderMaterial { Shader = processShader };
        _processMat.SetShaderParameter("precip_box_size", PrecipBoxSize);
        _processMat.SetShaderParameter("precip_intensity", 0f);
        _processMat.SetShaderParameter("precip_rain_mix", 0f);

        _drawMat = new ShaderMaterial { Shader = drawShader };
        _drawMat.SetShaderParameter("weather_roof_tex", _roofTex);
        _drawMat.SetShaderParameter("weather_roof_bounds", new Vector4(-36f, -36f, ShelterGridExtentMeters, 1f / ShelterGridExtentMeters));
        _drawMat.SetShaderParameter("precip_intensity", 0f);
        _drawMat.SetShaderParameter("precip_rain_mix", 0f);

        var quad = new QuadMesh
        {
            Size = Vector2.One,
            Material = _drawMat
        };

        _particles = new GpuParticles3D
        {
            Name = "GpuWeatherPrecip3D",
            Amount = Capacity,
            LocalCoords = false,
            Emitting = false,
            AmountRatio = 0.0f,
            Lifetime = 2.0f,
            Preprocess = 0.0f,
            FixedFps = 0,
            Explosiveness = 0.0f,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            VisibilityAabb = new Aabb(new Vector3(-4000f, -500f, -4000f), new Vector3(8000f, 3500f, 8000f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            ProcessMaterial = _processMat,
            DrawPass1 = quad
        };
        AddChild(_particles);
    }

    public void SetShelterOverride(Func<float, float, float?>? sampler)
    {
        _shelterOverride = sampler;
        _hasMaskCenter = false;
    }

    public void ResetShelterMask()
    {
        _hasMaskCenter = false;
        _lastCityRenderVersion = -1;
        _lastCityRef = null;
        Array.Fill(_lastCityTileVers, -1);
    }

    public float SampleShelterCellY(int gx, int gz)
    {
        if ((uint)gx >= ShelterGridRes || (uint)gz >= ShelterGridRes)
        {
            return NoRoofSentinelY;
        }
        return _roofHeights[gz * ShelterGridRes + gx];
    }

    public void UpdateWeather(
        WeatherState weather,
        Vector3 camPos,
        Vector3 camFwd,
        SionCityDestructionState? sionCity,
        float nightFactor = 0f)
    {
        EnsureInitialized();
        ArgumentNullException.ThrowIfNull(weather);

        float intensity = Math.Clamp(weather.PrecipitationIntensity, 0f, 1f);
        if (intensity < 0.02f)
        {
            if (_particles.Emitting || _particles.AmountRatio > 0f)
            {
                _particles.AmountRatio = 0.0f;
                _particles.Emitting = false;
                _processMat.SetShaderParameter("precip_intensity", 0f);
                _drawMat.SetShaderParameter("precip_intensity", 0f);
            }
            return;
        }

        Vector2 fwdXZ = new(camFwd.X, camFwd.Z);
        if (fwdXZ.LengthSquared() > 1e-4f)
        {
            fwdXZ = fwdXZ.Normalized();
        }
        else
        {
            fwdXZ = new Vector2(0f, -1f);
        }

        Vector3 boxCenter = new(
            camPos.X + fwdXZ.X * 14f,
            camPos.Y + 6f,
            camPos.Z + fwdXZ.Y * 14f);

        System.Numerics.Vector3 wind = weather.ComputeWindVectorXZ();
        Vector3 windVec = new(wind.X, 0f, wind.Z);
        float rainMix = Math.Clamp(weather.RainMix, 0f, 1f);

        if (!_particles.Emitting)
        {
            _particles.Emitting = true;
        }
        _particles.AmountRatio = Math.Clamp((0.08f + intensity * 0.92f) * _densityTierScale, 0f, 1f);

        _processMat.SetShaderParameter("precip_box_center", boxCenter);
        _processMat.SetShaderParameter("precip_wind_xz", windVec);
        _processMat.SetShaderParameter("precip_intensity", intensity);
        _processMat.SetShaderParameter("precip_rain_mix", rainMix);

        Color dayRainTint = new(0.76f, 0.84f, 0.94f);
        Color daySnowTint = new(0.92f, 0.95f, 1.0f);
        Color tint = dayRainTint.Lerp(daySnowTint, rainMix);
        tint = tint.Lerp(new Color(0.24f, 0.30f, 0.42f), nightFactor * 0.82f);

        _drawMat.SetShaderParameter("precip_intensity", intensity);
        _drawMat.SetShaderParameter("precip_rain_mix", rainMix);
        _drawMat.SetShaderParameter("precip_tint", new Vector3(tint.R, tint.G, tint.B));

        Vector2 boxXZ = new(boxCenter.X, boxCenter.Z);
        int cityVer = sionCity?.RenderVersion ?? 0;
        bool citySwapped = !ReferenceEquals(_lastCityRef, sionCity);
        bool movedFar = !_hasMaskCenter || citySwapped || boxXZ.DistanceSquaredTo(_lastMaskCenterXZ) >= 4.0f;
        bool localCityChanged = false;
        if (!movedFar && cityVer != _lastCityRenderVersion)
        {
            if (sionCity is not null)
            {
                localCityChanged = sionCity.HasLocalRoofChangeSince(boxXZ.X, boxXZ.Y, ShelterLocalCheckRadiusMeters, _lastCityTileVers);
            }
            else
            {
                localCityChanged = true;
            }
            _lastCityRenderVersion = cityVer;
        }
        if (movedFar || localCityChanged)
        {
            UpdateShelterMask(boxXZ, sionCity, cityVer);
        }
    }

    private void UpdateShelterMask(Vector2 centerXZ, SionCityDestructionState? sionCity, int cityVer)
    {
        _hasMaskCenter = true;
        _lastMaskCenterXZ = centerXZ;
        _lastCityRenderVersion = cityVer;
        _lastCityRef = sionCity;
        if (sionCity is not null)
        {
            sionCity.TileRenderVersions.AsSpan().CopyTo(_lastCityTileVers);
        }
        else
        {
            Array.Fill(_lastCityTileVers, 0);
        }

        float originX = centerXZ.X - ShelterGridExtentMeters * 0.5f;
        float originZ = centerXZ.Y - ShelterGridExtentMeters * 0.5f;
        LastShelterOriginXZ = new Vector2(originX, originZ);

        if (sionCity is null && _shelterOverride is null)
        {
            Array.Fill(_roofHeights, NoRoofSentinelY);
        }
        else
        {
            for (int gz = 0; gz < ShelterGridRes; gz++)
            {
                float wz = originZ + (gz + 0.5f) * ShelterCellSpacingMeters;
                int rowOff = gz * ShelterGridRes;
                for (int gx = 0; gx < ShelterGridRes; gx++)
                {
                    float wx = originX + (gx + 0.5f) * ShelterCellSpacingMeters;
                    float roofY = NoRoofSentinelY;
                    if (sionCity is not null && sionCity.TryGetActiveRoofAt(wx, wz, 0.25f, out _, out float activeRoofY))
                    {
                        roofY = activeRoofY;
                    }
                    if (_shelterOverride is not null)
                    {
                        float? extraY = _shelterOverride(wx, wz);
                        if (extraY.HasValue && extraY.Value > roofY)
                        {
                            roofY = extraY.Value;
                        }
                    }
                    _roofHeights[rowOff + gx] = roofY;
                }
            }
        }

        Buffer.BlockCopy(_roofHeights, 0, _roofBytes, 0, _roofBytes.Length);
        _roofImage.SetData(ShelterGridRes, ShelterGridRes, false, Image.Format.Rf, _roofBytes);
        _roofTex.Update(_roofImage);
        _drawMat.SetShaderParameter(
            "weather_roof_bounds",
            new Vector4(originX, originZ, ShelterGridExtentMeters, 1f / ShelterGridExtentMeters));
        ShelterMaskUpdates++;
    }
}
