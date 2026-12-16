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

public enum SdfgiQuality
{
    Off = 0,
    Balanced = 1,
    High = 2
}

public enum TerrainQuality
{
    Medium = 0,
    High = 1,
    Ultra = 2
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
    float CityLod1M,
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
    float TreeImpostorM,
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

public readonly record struct SdfgiSettingsConfig(
    bool Enabled,
    float MinCellSize,
    int Cascades,
    bool HalfResolution,
    int RayCount);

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

public sealed record GraphicsSettingsData
{
    [JsonPropertyName("vfxResolutionScale")]
    public VfxResolutionScale VfxResolution { get; init; } = VfxResolutionScale.Half;

    [JsonPropertyName("volumetricSamples")]
    public VolumetricSamples VolumetricSamples { get; init; } = VolumetricSamples.Medium;

    [JsonPropertyName("sdfgiQuality")]
    public SdfgiQuality SdfgiQuality { get; init; } = SdfgiQuality.Off;

    [JsonPropertyName("borderlessFullscreen")]
    public bool BorderlessFullscreen { get; init; } = true;

    [JsonPropertyName("volumetricCloudsEnabled")]
    public bool VolumetricCloudsEnabled { get; init; } = true;

    [JsonPropertyName("terrainQuality")]
    public TerrainQuality TerrainQuality { get; init; } = TerrainQuality.High;
}

/// <summary>
/// Single persisted authority for live graphics and display settings (<c>user://graphics_settings.json</c>).
/// Pure .NET so unit tests and headless runs share the exact same schema, defaults, and event flow.
/// </summary>
public sealed class GraphicsSettings
{
    public const string DefaultFileName = "graphics_settings.json";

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
    public SdfgiQuality SdfgiQuality { get; private set; }
    public bool BorderlessFullscreen { get; private set; }
    public bool VolumetricCloudsEnabled { get; private set; } = true;
    public TerrainQuality TerrainQuality { get; private set; } = TerrainQuality.High;

    public string? StoragePath => _storagePath;

    public event Action<GraphicsSettings>? Changed;

    public GraphicsSettingsData ToData() => new()
    {
        VfxResolution = VfxResolution,
        VolumetricSamples = VolumetricSamples,
        SdfgiQuality = SdfgiQuality,
        BorderlessFullscreen = BorderlessFullscreen,
        VolumetricCloudsEnabled = VolumetricCloudsEnabled,
        TerrainQuality = TerrainQuality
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
            SdfgiQuality = Enum.IsDefined(parsed.SdfgiQuality)
                ? parsed.SdfgiQuality
                : SdfgiQuality.Off;
            BorderlessFullscreen = parsed.BorderlessFullscreen;
            VolumetricCloudsEnabled = parsed.VolumetricCloudsEnabled;
            TerrainQuality = Enum.IsDefined(parsed.TerrainQuality)
                ? parsed.TerrainQuality
                : TerrainQuality.High;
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
        SdfgiQuality sdfgiQuality,
        bool borderlessFullscreen,
        bool persist = true,
        bool forcePersist = false) =>
        Apply(
            vfxResolution,
            volumetricSamples,
            sdfgiQuality,
            borderlessFullscreen,
            VolumetricCloudsEnabled,
            TerrainQuality,
            persist: persist,
            forcePersist: forcePersist);

    public void Apply(
        VfxResolutionScale vfxResolution,
        VolumetricSamples volumetricSamples,
        SdfgiQuality sdfgiQuality,
        bool borderlessFullscreen,
        bool volumetricCloudsEnabled,
        bool persist = true,
        bool forcePersist = false) =>
        Apply(
            vfxResolution,
            volumetricSamples,
            sdfgiQuality,
            borderlessFullscreen,
            volumetricCloudsEnabled,
            TerrainQuality,
            persist: persist,
            forcePersist: forcePersist);

    public void Apply(
        VfxResolutionScale vfxResolution,
        VolumetricSamples volumetricSamples,
        SdfgiQuality sdfgiQuality,
        bool borderlessFullscreen,
        bool volumetricCloudsEnabled,
        TerrainQuality terrainQuality,
        bool persist = true,
        bool forcePersist = false)
    {
        VfxResolutionScale safeRes = Enum.IsDefined(vfxResolution) ? vfxResolution : VfxResolutionScale.Half;
        VolumetricSamples safeSamples = Enum.IsDefined(volumetricSamples) ? volumetricSamples : VolumetricSamples.Medium;
        SdfgiQuality safeSdfgi = Enum.IsDefined(sdfgiQuality) ? sdfgiQuality : SdfgiQuality.Off;
        TerrainQuality safeTerrain = Enum.IsDefined(terrainQuality) ? terrainQuality : TerrainQuality.High;

        bool changed = VfxResolution != safeRes
            || VolumetricSamples != safeSamples
            || SdfgiQuality != safeSdfgi
            || BorderlessFullscreen != borderlessFullscreen
            || VolumetricCloudsEnabled != volumetricCloudsEnabled
            || TerrainQuality != safeTerrain;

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
        SdfgiQuality = safeSdfgi;
        BorderlessFullscreen = borderlessFullscreen;
        VolumetricCloudsEnabled = volumetricCloudsEnabled;
        TerrainQuality = safeTerrain;

        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);
    }

    public void SetVfxResolution(VfxResolutionScale value, bool persist = true) =>
        Apply(value, VolumetricSamples, SdfgiQuality, BorderlessFullscreen, VolumetricCloudsEnabled, TerrainQuality, persist: persist);

    public void SetVolumetricSamples(VolumetricSamples value, bool persist = true) =>
        Apply(VfxResolution, value, SdfgiQuality, BorderlessFullscreen, VolumetricCloudsEnabled, TerrainQuality, persist: persist);

    public void SetSdfgiQuality(SdfgiQuality value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, value, BorderlessFullscreen, VolumetricCloudsEnabled, TerrainQuality, persist: persist);

    public void SetBorderlessFullscreen(bool value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, SdfgiQuality, value, VolumetricCloudsEnabled, TerrainQuality, persist: persist);

    public void SetVolumetricCloudsEnabled(bool value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, SdfgiQuality, BorderlessFullscreen, value, TerrainQuality, persist: persist);

    public void SetTerrainQuality(TerrainQuality value, bool persist = true) =>
        Apply(VfxResolution, VolumetricSamples, SdfgiQuality, BorderlessFullscreen, VolumetricCloudsEnabled, value, persist: persist);

    public void ResetToDefaults(bool persist = true) =>
        Apply(
            VfxResolutionScale.Half,
            VolumetricSamples.Medium,
            SdfgiQuality.Off,
            borderlessFullscreen: true,
            volumetricCloudsEnabled: true,
            terrainQuality: TerrainQuality.High,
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

    public static SdfgiSettingsConfig GetSdfgiConfig(SdfgiQuality quality) => quality switch
    {
        SdfgiQuality.Off => new SdfgiSettingsConfig(false, 0.8f, 3, true, 4),
        SdfgiQuality.Balanced => new SdfgiSettingsConfig(true, 0.8f, 3, true, 4),
        SdfgiQuality.High => new SdfgiSettingsConfig(true, 0.4f, 4, false, 8),
        _ => new SdfgiSettingsConfig(false, 0.8f, 3, true, 4)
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
            ShadowAtlasSize: 2048,
            ShadowFilterQuality: ShadowFilterQualityLevel.SoftLow,
            ShadowBlendSplits: false,
            UseFourSplits: true,
            MaxShadowDistM: 280f,
            SsrEnabled: false,
            SsrMaxSteps: 16,
            SsaoEnabled: true,
            SsaoQuality: SsaoQualityLevel.Low,
            SsaoBlurPasses: 1)
    };

    public static WorldLodBudget GetWorldLodBudget(TerrainQuality quality) => quality switch
    {
        TerrainQuality.Medium => new WorldLodBudget(
            CityLod1M: 280f,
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
            TreeImpostorM: 1600f,
            VehicleFarLodM: 45f,
            VehicleFarHysteresisM: 42f,
            VehicleShadowM: 75f),
        TerrainQuality.Ultra => new WorldLodBudget(
            CityLod1M: 450f,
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
            TreeImpostorM: 2200f,
            VehicleFarLodM: 68f,
            VehicleFarHysteresisM: 64f,
            VehicleShadowM: 120f),
        _ => new WorldLodBudget(
            CityLod1M: 340f,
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
            TreeImpostorM: 2000f,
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

    private void ResetFieldsToDefaults()
    {
        VfxResolution = VfxResolutionScale.Half;
        VolumetricSamples = VolumetricSamples.Medium;
        SdfgiQuality = SdfgiQuality.Off;
        BorderlessFullscreen = true;
        VolumetricCloudsEnabled = true;
        TerrainQuality = TerrainQuality.High;
    }
}
