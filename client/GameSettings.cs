using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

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
        ShowDropBrackets = ShowDropBrackets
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
        bool forcePersist = false)
    {
        string safeCallsign = SanitizeCallsign(callsign);
        TacticalRadarMode safeRadar = Enum.IsDefined(radarMode)
            ? radarMode
            : TacticalRadarMode.PlayerRelative;

        bool changed = !string.Equals(Callsign, safeCallsign, StringComparison.Ordinal)
            || KillShotCamEnabled != killShotCamEnabled
            || RadarMode != safeRadar
            || ShowDropBrackets != showDropBrackets;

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

        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);
    }

    public void SetCallsign(string? value, bool persist = true) =>
        Apply(value, KillShotCamEnabled, RadarMode, ShowDropBrackets, persist: persist);

    public void SetKillShotCamEnabled(bool value, bool persist = true) =>
        Apply(Callsign, value, RadarMode, ShowDropBrackets, persist: persist);

    public void SetRadarMode(TacticalRadarMode value, bool persist = true) =>
        Apply(Callsign, KillShotCamEnabled, value, ShowDropBrackets, persist: persist);

    public void SetShowDropBrackets(bool value, bool persist = true) =>
        Apply(Callsign, KillShotCamEnabled, RadarMode, value, persist: persist);

    public void ResetToDefaults(bool persist = true) =>
        Apply(
            DefaultCallsign,
            killShotCamEnabled: true,
            TacticalRadarMode.PlayerRelative,
            showDropBrackets: true,
            persist: persist,
            forcePersist: persist);

    private void ResetFieldsToDefaults()
    {
        Callsign = DefaultCallsign;
        KillShotCamEnabled = true;
        RadarMode = TacticalRadarMode.PlayerRelative;
        ShowDropBrackets = true;
    }
}
