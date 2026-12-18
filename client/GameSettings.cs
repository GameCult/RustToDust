using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using RustToDust.Core;

namespace RustToDust.Client;

public enum TacticalRadarMode
{
    PlayerRelative = 0,
    NorthUp = 1
}

public sealed record GameSettingsData
{
    [JsonPropertyName("callsign")]
    public string Callsign { get; init; } = GameSettings.DefaultCallsign;

    [JsonPropertyName("killShotCamEnabled")]
    public bool KillShotCamEnabled { get; init; } = true;

    [JsonPropertyName("radarMode")]
    public TacticalRadarMode RadarMode { get; init; } = TacticalRadarMode.PlayerRelative;

    [JsonPropertyName("showDropBrackets")]
    public bool ShowDropBrackets { get; init; } = true;

    [JsonPropertyName("defaultWeatherMode")]
    public WeatherMode DefaultWeatherMode { get; init; } = WeatherMode.LiveSion;

    [JsonPropertyName("defaultTimeOfDayMode")]
    public TimeOfDayMode DefaultTimeOfDayMode { get; init; } = TimeOfDayMode.Live;

    [JsonPropertyName("cosmetics")]
    public CosmeticLoadout? Cosmetics { get; init; }
}

/// <summary>
/// Single persisted authority for player gameplay, HUD, and identity settings (<c>user://game_settings.json</c>).
/// Pure .NET so unit tests and headless runs share the exact same schema, sanitization, and event flow.
/// </summary>
public sealed class GameSettings
{
    public const string DefaultFileName = "game_settings.json";
    public const string DefaultCallsign = "Pilot";
    public const int MaxCallsignLength = 24;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string? _storagePath;

    public GameSettings(string? storagePath = null)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : storagePath;
        ResetFieldsToDefaults();
    }

    public string Callsign { get; private set; } = DefaultCallsign;
    public bool KillShotCamEnabled { get; private set; }
    public TacticalRadarMode RadarMode { get; private set; }
    public bool ShowDropBrackets { get; private set; }
    public WeatherMode DefaultWeatherMode { get; private set; } = WeatherMode.LiveSion;
    public TimeOfDayMode DefaultTimeOfDayMode { get; private set; } = TimeOfDayMode.Live;
    public CosmeticLoadout Cosmetics { get; private set; } = CosmeticLoadout.Default;

    public string? StoragePath => _storagePath;

    public event Action<GameSettings>? Changed;

    public static string SanitizeCallsign(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultCallsign;
        }

        Span<char> buffer = raw.Length <= 128 ? stackalloc char[raw.Length] : new char[raw.Length];
        int len = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (!char.IsControl(c))
            {
                buffer[len++] = c;
            }
        }

        ReadOnlySpan<char> trimmed = buffer[..len].Trim();
        if (trimmed.IsEmpty)
        {
            return DefaultCallsign;
        }

        if (trimmed.Length > MaxCallsignLength)
        {
            trimmed = trimmed[..MaxCallsignLength].TrimEnd();
            if (trimmed.IsEmpty)
            {
                return DefaultCallsign;
            }
        }

        return new string(trimmed);
    }

    public GameSettingsData ToData() => new()
    {
        Callsign = Callsign,
        KillShotCamEnabled = KillShotCamEnabled,
        RadarMode = RadarMode,
        ShowDropBrackets = ShowDropBrackets,
        DefaultWeatherMode = DefaultWeatherMode,
        DefaultTimeOfDayMode = DefaultTimeOfDayMode,
        Cosmetics = Cosmetics
    };

    public static GameSettings Load(
        string? storagePath,
        string? legacyGraphicsSettingsPath = null,
        bool persistMigrated = false)
    {
        var settings = new GameSettings(storagePath);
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
                return settings;
            }

            if (TryReadLegacyKillShotCam(legacyGraphicsSettingsPath, out bool legacyKillCam))
            {
                settings.KillShotCamEnabled = legacyKillCam;
                if (persistMigrated)
                {
                    settings.Save();
                }
            }
        }
        catch
        {
            settings.ResetFieldsToDefaults();
        }
        return settings;
    }

    private static bool TryReadLegacyKillShotCam(string? legacyGraphicsSettingsPath, out bool killShotCamEnabled)
    {
        killShotCamEnabled = true;
        if (string.IsNullOrWhiteSpace(legacyGraphicsSettingsPath) || !File.Exists(legacyGraphicsSettingsPath))
        {
            return false;
        }

        try
        {
            string json = File.ReadAllText(legacyGraphicsSettingsPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "killShotCamEnabled", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    killShotCamEnabled = prop.Value.GetBoolean();
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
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
            var parsed = JsonSerializer.Deserialize<GameSettingsData>(json, JsonOptions);
            if (parsed is null)
            {
                ResetFieldsToDefaults();
                return false;
            }

            Callsign = SanitizeCallsign(parsed.Callsign);
            KillShotCamEnabled = parsed.KillShotCamEnabled;
            RadarMode = Enum.IsDefined(parsed.RadarMode)
                ? parsed.RadarMode
                : TacticalRadarMode.PlayerRelative;
            ShowDropBrackets = parsed.ShowDropBrackets;
            DefaultWeatherMode = Enum.IsDefined(parsed.DefaultWeatherMode)
                ? parsed.DefaultWeatherMode
                : WeatherMode.LiveSion;
            DefaultTimeOfDayMode = Enum.IsDefined(parsed.DefaultTimeOfDayMode)
                ? parsed.DefaultTimeOfDayMode
                : TimeOfDayMode.Live;
            (DefaultWeatherMode, DefaultTimeOfDayMode) = WeatherPresets.NormalizeEnvironment(DefaultWeatherMode, DefaultTimeOfDayMode);
            Cosmetics = CosmeticCatalog.Sanitize(parsed.Cosmetics);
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
        string? callsign,
        bool killShotCamEnabled,
        TacticalRadarMode radarMode,
        bool showDropBrackets,
        bool persist = true,
        bool forcePersist = false) =>
        Apply(
            callsign,
            killShotCamEnabled,
            radarMode,
            showDropBrackets,
            DefaultWeatherMode,
            persist: persist,
            forcePersist: forcePersist);

    public void Apply(
        string? callsign,
        bool killShotCamEnabled,
        TacticalRadarMode radarMode,
        bool showDropBrackets,
        WeatherMode defaultWeatherMode,
        bool persist = true,
        bool forcePersist = false) =>
        Apply(
            callsign,
            killShotCamEnabled,
            radarMode,
            showDropBrackets,
            defaultWeatherMode,
            DefaultTimeOfDayMode,
            persist: persist,
            forcePersist: forcePersist);

    public void Apply(
        string? callsign,
        bool killShotCamEnabled,
        TacticalRadarMode radarMode,
        bool showDropBrackets,
        WeatherMode defaultWeatherMode,
        TimeOfDayMode defaultTimeOfDayMode,
        bool persist = true,
        bool forcePersist = false)
    {
        string safeCallsign = SanitizeCallsign(callsign);
        TacticalRadarMode safeRadar = Enum.IsDefined(radarMode)
            ? radarMode
            : TacticalRadarMode.PlayerRelative;
        (WeatherMode safeWeather, TimeOfDayMode safeTod) = WeatherPresets.NormalizeEnvironment(
            defaultWeatherMode,
            Enum.IsDefined(defaultTimeOfDayMode) ? defaultTimeOfDayMode : TimeOfDayMode.Live);

        bool changed = !string.Equals(Callsign, safeCallsign, StringComparison.Ordinal)
            || KillShotCamEnabled != killShotCamEnabled
            || RadarMode != safeRadar
            || ShowDropBrackets != showDropBrackets
            || DefaultWeatherMode != safeWeather
            || DefaultTimeOfDayMode != safeTod;

        if (!changed)
        {
            if (persist && forcePersist)
            {
                Save();
            }
            return;
        }

        Callsign = safeCallsign;
        KillShotCamEnabled = killShotCamEnabled;
        RadarMode = safeRadar;
        ShowDropBrackets = showDropBrackets;
        DefaultWeatherMode = safeWeather;
        DefaultTimeOfDayMode = safeTod;

        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);
    }

    public void SetCallsign(string? value, bool persist = true) =>
        Apply(value, KillShotCamEnabled, RadarMode, ShowDropBrackets, DefaultWeatherMode, DefaultTimeOfDayMode, persist: persist);

    public void SetKillShotCamEnabled(bool value, bool persist = true) =>
        Apply(Callsign, value, RadarMode, ShowDropBrackets, DefaultWeatherMode, DefaultTimeOfDayMode, persist: persist);

    public void SetRadarMode(TacticalRadarMode value, bool persist = true) =>
        Apply(Callsign, KillShotCamEnabled, value, ShowDropBrackets, DefaultWeatherMode, DefaultTimeOfDayMode, persist: persist);

    public void SetShowDropBrackets(bool value, bool persist = true) =>
        Apply(Callsign, KillShotCamEnabled, RadarMode, value, DefaultWeatherMode, DefaultTimeOfDayMode, persist: persist);

    public void SetDefaultWeatherMode(WeatherMode value, bool persist = true) =>
        Apply(Callsign, KillShotCamEnabled, RadarMode, ShowDropBrackets, value, DefaultTimeOfDayMode, persist: persist);

    public void SetDefaultTimeOfDayMode(TimeOfDayMode value, bool persist = true) =>
        Apply(Callsign, KillShotCamEnabled, RadarMode, ShowDropBrackets, DefaultWeatherMode, value, persist: persist);

    public void SetCosmetics(CosmeticLoadout? value, bool persist = true, bool forcePersist = false)
    {
        CosmeticLoadout safe = CosmeticCatalog.Sanitize(value);
        if (Equals(Cosmetics, safe))
        {
            if (persist && forcePersist)
            {
                Save();
            }
            return;
        }

        Cosmetics = safe;
        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);
    }

    public void ResetToDefaults(bool persist = true)
    {
        bool cosmeticsChanged = !Equals(Cosmetics, CosmeticLoadout.Default);
        bool otherChanged = !string.Equals(Callsign, DefaultCallsign, StringComparison.Ordinal)
            || !KillShotCamEnabled
            || RadarMode != TacticalRadarMode.PlayerRelative
            || !ShowDropBrackets
            || DefaultWeatherMode != WeatherMode.LiveSion
            || DefaultTimeOfDayMode != TimeOfDayMode.Live;

        if (!cosmeticsChanged && !otherChanged)
        {
            if (persist)
            {
                Save();
            }
            return;
        }

        ResetFieldsToDefaults();
        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);
    }

    private void ResetFieldsToDefaults()
    {
        Callsign = DefaultCallsign;
        KillShotCamEnabled = true;
        RadarMode = TacticalRadarMode.PlayerRelative;
        ShowDropBrackets = true;
        DefaultWeatherMode = WeatherMode.LiveSion;
        DefaultTimeOfDayMode = TimeOfDayMode.Live;
        Cosmetics = CosmeticLoadout.Default;
    }
}
