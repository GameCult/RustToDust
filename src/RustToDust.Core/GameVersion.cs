using System;
using System.Reflection;

namespace RustToDust.Core;

public static class GameVersion
{
    public static string DisplayText { get; } = FormatDisplayText(typeof(GameVersion).Assembly);

    public static string FormatDisplayText(Assembly assembly)
    {
        string? raw = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? fallback = assembly.GetName().Version?.ToString(3);
        return FormatInformationalVersion(raw, fallback);
    }

    public static string FormatInformationalVersion(string? raw, string? fallback = null)
    {
        string text = string.IsNullOrWhiteSpace(raw) ? (fallback ?? "0.0.0") : raw;
        text = text.Trim().TrimStart('v', 'V');
        int plus = text.IndexOf('+');
        if (plus < 0)
        {
            return $"v{text}";
        }

        string semver = text[..plus];
        string meta = text[(plus + 1)..].Trim();
        int dot = meta.IndexOf('.');
        if (dot >= 0)
        {
            meta = meta[..dot];
        }
        string shortSha = meta.Length > 7 ? meta[..7] : meta;
        return string.IsNullOrEmpty(shortSha) ? $"v{semver}" : $"v{semver} ({shortSha})";
    }
}
