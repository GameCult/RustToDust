using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustToDust.Client;

public enum VfxResolutionScale
{
    Half = 0,
    ThreeQuarter = 1,
    Full = 2
}

public enum VolumetricSamples
{
    Low = 0,
    Medium = 1,
    High = 2,
    Ultra = 3
}

public enum TerrainQuality
{
    Medium = 0,
    High = 1,
    Ultra = 2
}

public enum GeometryDetail
{
    Low = 0,
    Medium = 1,
    High = 2,
    Ultra = 3
}

public enum ShadowFilterQualityLevel
{
    SoftVeryLow = 0,
    SoftLow = 1,
    SoftMedium = 2,
    SoftHigh = 3
}

public enum SsaoQualityLevel
{
    VeryLow = 0,
    Low = 1,
    Medium = 2,
    High = 3
}

public readonly record struct AtmosphereQualityConfig(
    int ShadowAtlasSize,
    ShadowFilterQualityLevel ShadowFilterQuality,
    bool ShadowBlendSplits,
    bool UseFourSplits,
    float MaxShadowDistM,
    bool SsrEnabled,
    int SsrMaxSteps,
    bool SsaoEnabled,
    SsaoQualityLevel SsaoQuality,
    int SsaoBlurPasses);

public readonly record struct WorldLodBudget(
    float CityCullM,
    float CityShadowM,
    float CityArticulationM,
    bool CityArticulationShadow,
    bool ShelterShadow,
    float TreeLod0M,
    bool TreeLod0Shadow,
    bool TreeCharredShadow,
    float TreeLod1M,
    float TreeLod2M,
    float VehicleFarLodM,
    float VehicleFarHysteresisM,
    float VehicleShadowM)
{
    public float MovingWalkerFarLodM => VehicleFarLodM switch
    {
        <= 46f => 220f,
        >= 66f => 306f,
        _ => 234f
    };

    public float MovingWalkerFarHysteresisM => VehicleFarHysteresisM switch
    {
        <= 43f => 205f,
        >= 62f => 288f,
        _ => 216f
    };
}

public readonly record struct TerrainQualityConfig(
    bool VertexDisplacementEnabled,
    float VertexDispScale,
    int PomSteps,
    float DualOctaveMaxDistM,
    bool BiplanarCliffsEnabled,
    bool FullLeadrSggxEnabled,
    float GroundCoverDensityScale,
    float GroundCoverRing1MaxRadiusM,
    float GroundCoverRing2MaxRadiusM);

public readonly record struct GeometryDetailConfig(
    float MainErrorBudgetPx,
    float ShadowErrorBudgetPx,
    float CityKitFadeStartM,
    float CityKitFadeEndM);

public sealed record GraphicsSettingsData
{
    [JsonPropertyName("vfxResolutionScale")]
    public VfxResolutionScale VfxResolution { get; init; } = VfxResolutionScale.Half;

    [JsonPropertyName("volumetricSamples")]
    public VolumetricSamples VolumetricSamples { get; init; } = VolumetricSamples.Medium;

    [JsonPropertyName("borderlessFullscreen")]
    public bool BorderlessFullscreen { get; init; } = true;

    [JsonPropertyName("volumetricCloudsEnabled")]
    public bool VolumetricCloudsEnabled { get; init; } = true;

    [JsonPropertyName("terrainQuality")]
    public TerrainQuality TerrainQuality { get; init; } = TerrainQuality.High;

    [JsonPropertyName("geometryDetail")]
    public GeometryDetail GeometryDetail { get; init; } = GeometryDetail.High;

    [JsonPropertyName("physicsDebrisGarnish")]
    public bool PhysicsDebrisGarnish { get; init; } = GraphicsSettings.DefaultPhysicsDebrisGarnish;
}

/// <summary>
/// Single persisted authority for live graphics and display settings (<c>user://graphics_settings.json</c>).
/// Pure .NET so unit tests and headless runs share the exact same schema, defaults, and event flow.
/// </summary>
public sealed class GraphicsSettings
{
    public const string DefaultFileName = "graphics_settings.json";
    public static bool DefaultPhysicsDebrisGarnish => Environment.ProcessorCount >= 4;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string? _storagePath;

    public GraphicsSettings(string? storagePath = null)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : storagePath;
        ResetFieldsToDefaults();
    }

    public VfxResolutionScale VfxResolution { get; private set; }
    public VolumetricSamples VolumetricSamples { get; private set; }
    public bool BorderlessFullscreen { get; private set; }
    public bool VolumetricCloudsEnabled { get; private set; } = true;
    public TerrainQuality TerrainQuality { get; private set; } = TerrainQuality.High;
    public GeometryDetail GeometryDetail { get; private set; } = GeometryDetail.High;
    public bool PhysicsDebrisGarnish { get; private set; } = DefaultPhysicsDebrisGarnish;

    public string? StoragePath => _storagePath;

    public event Action<GraphicsSettings>? Changed;

    public GraphicsSettingsData ToData() => new()
    {
        VfxResolution = VfxResolution,
        VolumetricSamples = VolumetricSamples,
        BorderlessFullscreen = BorderlessFullscreen,
        VolumetricCloudsEnabled = VolumetricCloudsEnabled,
        TerrainQuality = TerrainQuality,
        GeometryDetail = GeometryDetail,
        PhysicsDebrisGarnish = PhysicsDebrisGarnish
    };

    public static GraphicsSettings Load(string? storagePath)
    {
        var settings = new GraphicsSettings(storagePath);
        if (string.IsNullOrWhiteSpace(storagePath))
        {
            return settings;
        }

        try
        {
            if (File.Exists(storagePath))
            {
                string json = File.ReadAllText(storagePath);
                settings.LoadFromJson(json);
            }
        }
        catch
        {
            settings.ResetFieldsToDefaults();
        }
        return settings;
    }

    public bool LoadFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            ResetFieldsToDefaults();
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<GraphicsSettingsData>(json, JsonOptions);
            if (parsed is null)
            {
                ResetFieldsToDefaults();
                return false;
            }

            VfxResolution = Enum.IsDefined(parsed.VfxResolution)
                ? parsed.VfxResolution
                : VfxResolutionScale.Half;
            VolumetricSamples = Enum.IsDefined(parsed.VolumetricSamples)
                ? parsed.VolumetricSamples
                : VolumetricSamples.Medium;
            BorderlessFullscreen = parsed.BorderlessFullscreen;
            VolumetricCloudsEnabled = parsed.VolumetricCloudsEnabled;
            TerrainQuality = Enum.IsDefined(parsed.TerrainQuality)
                ? parsed.TerrainQuality
                : TerrainQuality.High;
            GeometryDetail = Enum.IsDefined(parsed.GeometryDetail)
                ? parsed.GeometryDetail
                : GeometryDetail.High;
            PhysicsDebrisGarnish = parsed.PhysicsDebrisGarnish;
            return true;
        }
        catch
        {
            ResetFieldsToDefaults();
            return false;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(ToData(), JsonOptions);

    public bool Save()
    {
        if (string.IsNullOrWhiteSpace(_storagePath))
        {
            return false;
        }

        try
        {
            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = ToJson();
            string tempPath = _storagePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _storagePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Apply(
        VfxResolutionScale vfxResolution,
        VolumetricSamples volumetricSamples,
        bool borderlessFullscreen,
        bool persist = true,
        bool forcePersist = false) =>
        Apply(
            vfxResolution,
            volumetricSamples,
            borderlessFullscreen,
            VolumetricCloudsEnabled,
            TerrainQuality,
            persist: persist,
            forcePersist: forcePersist);

    public void Apply(
        VfxResolutionScale vfxResolution,
        VolumetricSamples volumetricSamples,
        bool borderlessFullscreen,
        bool volumetricCloudsEnabled,
        bool persist = true,
        bool forcePersist = false) =>
        Apply(
            vfxResolution,
            volumetricSamples,
            borderlessFullscreen,
            volumetricCloudsEnabled,
            TerrainQuality,
            persist: persist,
            forcePersist: forcePersist);

    public void Apply(
        VfxResolutionScale vfxResolution,
        VolumetricSamples volumetricSamples,
        bool borderlessFullscreen,
        bool volumetricCloudsEnabled,
        TerrainQuality terrainQuality,
        bool persist = true,
        bool forcePersist = false) =>
        Apply(
            vfxResolution,
            volumetricSamples,
            borderlessFullscreen,
            volumetricCloudsEnabled,
            terrainQuality,
            PhysicsDebrisGarnish,
            persist: persist,
            forcePersist: forcePersist);

    public void Apply(
        VfxResolutionScale vfxResolution,
        VolumetricSamples volumetricSamples,
        bool borderlessFullscreen,
        bool volumetricCloudsEnabled,
        TerrainQuality terrainQuality,
        bool physicsDebrisGarnish,
        bool persist = true,
        bool forcePersist = false) =>
        Apply(
            vfxResolution,
            volumetricSamples,
            borderlessFullscreen,
            volumetricCloudsEnabled,
            terrainQuality,
            GeometryDetail,
            physicsDebrisGarnish,
            persist: persist,
            forcePersist: forcePersist);

    public void Apply(
        VfxResolutionScale vfxResolution,
        VolumetricSamples volumetricSamples,
        bool borderlessFullscreen,
        bool volumetricCloudsEnabled,
        TerrainQuality terrainQuality,
        GeometryDetail geometryDetail,
        bool physicsDebrisGarnish,
        bool persist = true,
        bool forcePersist = false)
    {
        VfxResolutionScale safeRes = Enum.IsDefined(vfxResolution) ? vfxResolution : VfxResolutionScale.Half;
        VolumetricSamples safeSamples = Enum.IsDefined(volumetricSamples) ? volumetricSamples : VolumetricSamples.Medium;
        TerrainQuality safeTerrain = Enum.IsDefined(terrainQuality) ? terrainQuality : TerrainQuality.High;
        GeometryDetail safeGeometry = Enum.IsDefined(geometryDetail) ? geometryDetail : GeometryDetail.High;

        bool changed = VfxResolution != safeRes
            || VolumetricSamples != safeSamples
            || BorderlessFullscreen != borderlessFullscreen
            || VolumetricCloudsEnabled != volumetricCloudsEnabled
            || TerrainQuality != safeTerrain
            || GeometryDetail != safeGeometry
            || PhysicsDebrisGarnish != physicsDebrisGarnish;

        if (!changed)
        {
            if (persist && forcePersist)
            {
                Save();
            }
            return;
        }

        VfxResolution = safeRes;
        VolumetricSamples = safeSamples;
        BorderlessFullscreen = borderlessFullscreen;
        VolumetricCloudsEnabled = volumetricCloudsEnabled;
        TerrainQuality = safeTerrain;
        GeometryDetail = safeGeometry;
        PhysicsDebrisGarnish = physicsDebrisGarnish;

        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);
    }

    public void SetVfxResolution(VfxResolutionScale value, bool persist = true) =>
        Apply(value, VolumetricSamples, BorderlessFullscreen, VolumetricCloudsEnabled, TerrainQuality, GeometryDetail, PhysicsDebrisGarnish, persist: persist);

    public void SetVolumetricSamples(VolumetricSamples value, bool persist = true) =>
        Apply(VfxResolution, value, BorderlessFullscreen, VolumetricCloudsEnabled, TerrainQuality, GeometryDetail, PhysicsDebrisGarnish, persist: persist);

    public void SetBorderlessFullscreen(bool value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, value, VolumetricCloudsEnabled, TerrainQuality, GeometryDetail, PhysicsDebrisGarnish, persist: persist);

    public void SetVolumetricCloudsEnabled(bool value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, BorderlessFullscreen, value, TerrainQuality, GeometryDetail, PhysicsDebrisGarnish, persist: persist);

    public void SetTerrainQuality(TerrainQuality value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, BorderlessFullscreen, VolumetricCloudsEnabled, value, GeometryDetail, PhysicsDebrisGarnish, persist: persist);

    public void SetGeometryDetail(GeometryDetail value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, BorderlessFullscreen, VolumetricCloudsEnabled, TerrainQuality, value, PhysicsDebrisGarnish, persist: persist);

    public void SetPhysicsDebrisGarnish(bool value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, BorderlessFullscreen, VolumetricCloudsEnabled, TerrainQuality, GeometryDetail, value, persist: persist);

    public void ResetToDefaults(bool persist = true) =>
        Apply(
            VfxResolutionScale.Half,
            VolumetricSamples.Medium,
            borderlessFullscreen: true,
            volumetricCloudsEnabled: true,
            terrainQuality: TerrainQuality.High,
            geometryDetail: GeometryDetail.High,
            physicsDebrisGarnish: DefaultPhysicsDebrisGarnish,
            persist: persist,
            forcePersist: persist);

    public static float GetResolutionScaleFactor(VfxResolutionScale scale) => scale switch
    {
        VfxResolutionScale.Half => 0.50f,
        VfxResolutionScale.ThreeQuarter => 0.75f,
        VfxResolutionScale.Full => 1.00f,
        _ => 0.50f
    };

    public static (int MaxSteps, int MaxIter) GetVolumetricStepBudget(VolumetricSamples samples) => samples switch
    {
        VolumetricSamples.Low => (8, 12),
        VolumetricSamples.Medium => (10, 15),
        VolumetricSamples.High => (16, 24),
        VolumetricSamples.Ultra => (24, 36),
        _ => (10, 15)
    };

    public static AtmosphereQualityConfig GetAtmosphereQualityConfig(TerrainQuality quality) => quality switch
    {
        TerrainQuality.Medium => new AtmosphereQualityConfig(
            ShadowAtlasSize: 2048,
            ShadowFilterQuality: ShadowFilterQualityLevel.SoftLow,
            ShadowBlendSplits: false,
            UseFourSplits: false,
            MaxShadowDistM: 220f,
            SsrEnabled: false,
            SsrMaxSteps: 12,
            SsaoEnabled: false,
            SsaoQuality: SsaoQualityLevel.VeryLow,
            SsaoBlurPasses: 1),
        TerrainQuality.Ultra => new AtmosphereQualityConfig(
            ShadowAtlasSize: 4096,
            ShadowFilterQuality: ShadowFilterQualityLevel.SoftHigh,
            ShadowBlendSplits: true,
            UseFourSplits: true,
            MaxShadowDistM: 320f,
            SsrEnabled: true,
            SsrMaxSteps: 32,
            SsaoEnabled: true,
            SsaoQuality: SsaoQualityLevel.Medium,
            SsaoBlurPasses: 2),
        _ => new AtmosphereQualityConfig(
            ShadowAtlasSize: 4096,
            ShadowFilterQuality: ShadowFilterQualityLevel.SoftLow,
            ShadowBlendSplits: false,
            UseFourSplits: true,
            MaxShadowDistM: 280f,
            SsrEnabled: false,
            SsrMaxSteps: 20,
            SsaoEnabled: true,
            SsaoQuality: SsaoQualityLevel.Low,
            SsaoBlurPasses: 1)
    };

    public static WorldLodBudget GetWorldLodBudget(TerrainQuality quality) => quality switch
    {
        TerrainQuality.Medium => new WorldLodBudget(
            CityCullM: 1200f,
            CityShadowM: 100f,
            CityArticulationM: 0f,
            CityArticulationShadow: false,
            ShelterShadow: false,
            TreeLod0M: 20f,
            TreeLod0Shadow: false,
            TreeCharredShadow: false,
            TreeLod1M: 50f,
            TreeLod2M: 150f,
            VehicleFarLodM: 45f,
            VehicleFarHysteresisM: 42f,
            VehicleShadowM: 75f),
        TerrainQuality.Ultra => new WorldLodBudget(
            CityCullM: 1550f,
            CityShadowM: 180f,
            CityArticulationM: 240f,
            CityArticulationShadow: true,
            ShelterShadow: true,
            TreeLod0M: 28f,
            TreeLod0Shadow: true,
            TreeCharredShadow: true,
            TreeLod1M: 76f,
            TreeLod2M: 230f,
            VehicleFarLodM: 68f,
            VehicleFarHysteresisM: 64f,
            VehicleShadowM: 120f),
        _ => new WorldLodBudget(
            CityCullM: 1350f,
            CityShadowM: 140f,
            CityArticulationM: 85f,
            CityArticulationShadow: false,
            ShelterShadow: false,
            TreeLod0M: 24f,
            TreeLod0Shadow: false,
            TreeCharredShadow: false,
            TreeLod1M: 60f,
            TreeLod2M: 170f,
            VehicleFarLodM: 52f,
            VehicleFarHysteresisM: 48f,
            VehicleShadowM: 85f)
    };

    public static TerrainQualityConfig GetTerrainQualityConfig(TerrainQuality quality) => quality switch
    {
        TerrainQuality.Medium => new TerrainQualityConfig(
            VertexDisplacementEnabled: false,
            VertexDispScale: 0.0f,
            PomSteps: 0,
            DualOctaveMaxDistM: 0f,
            BiplanarCliffsEnabled: false,
            FullLeadrSggxEnabled: false,
            GroundCoverDensityScale: 0.65f,
            GroundCoverRing1MaxRadiusM: 135f,
            GroundCoverRing2MaxRadiusM: 480f),
        TerrainQuality.Ultra => new TerrainQualityConfig(
            VertexDisplacementEnabled: true,
            VertexDispScale: 1.4f,
            PomSteps: 10,
            DualOctaveMaxDistM: 90f,
            BiplanarCliffsEnabled: true,
            FullLeadrSggxEnabled: true,
            GroundCoverDensityScale: 1.20f,
            GroundCoverRing1MaxRadiusM: 210f,
            GroundCoverRing2MaxRadiusM: 720f),
        _ => new TerrainQualityConfig(
            VertexDisplacementEnabled: true,
            VertexDispScale: 1.0f,
            PomSteps: 4,
            DualOctaveMaxDistM: 45f,
            BiplanarCliffsEnabled: true,
            FullLeadrSggxEnabled: true,
            GroundCoverDensityScale: 1.00f,
            GroundCoverRing1MaxRadiusM: 185f,
            GroundCoverRing2MaxRadiusM: 600f)
    };

    public static GeometryDetailConfig GetGeometryDetailConfig(GeometryDetail detail) => detail switch
    {
        GeometryDetail.Low => new GeometryDetailConfig(
            MainErrorBudgetPx: 2.25f,
            ShadowErrorBudgetPx: 6.5f,
            CityKitFadeStartM: 55f,
            CityKitFadeEndM: 68f),
        GeometryDetail.Medium => new GeometryDetailConfig(
            MainErrorBudgetPx: 1.5f,
            ShadowErrorBudgetPx: 5.0f,
            CityKitFadeStartM: 72f,
            CityKitFadeEndM: 86f),
        GeometryDetail.Ultra => new GeometryDetailConfig(
            MainErrorBudgetPx: 0.75f,
            ShadowErrorBudgetPx: 3.0f,
            CityKitFadeStartM: 105f,
            CityKitFadeEndM: 120f),
        _ => new GeometryDetailConfig(
            MainErrorBudgetPx: 1.0f,
            ShadowErrorBudgetPx: 4.0f,
            CityKitFadeStartM: 88f,
            CityKitFadeEndM: 102f)
    };

    private void ResetFieldsToDefaults()
    {
        VfxResolution = VfxResolutionScale.Half;
        VolumetricSamples = VolumetricSamples.Medium;
        BorderlessFullscreen = true;
        VolumetricCloudsEnabled = true;
        TerrainQuality = TerrainQuality.High;
        GeometryDetail = GeometryDetail.High;
        PhysicsDebrisGarnish = DefaultPhysicsDebrisGarnish;
    }
}
