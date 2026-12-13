using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace RustToDust.Core
{
    public sealed record SionCameraPoseSpec(
        string Id,
        float ArenaX,
        float ArenaZ,
        double Lv95E,
        double Lv95N,
        float HeightM,
        float YawDeg,
        float PitchDeg,
        float FovDeg,
        string Source,
        string Note);

    public sealed record TourCaptureRecord(
        string Id,
        string Image,
        float ArenaX,
        float ArenaY,
        float ArenaZ,
        double Lv95E,
        double Lv95N,
        float HeightM,
        float YawDeg,
        float PitchDeg,
        float FovDeg,
        string Source,
        string Note);

    /// <summary>
    /// Shared parser for --map-tour JSON manifests and --geotag-pose JSON arrays or inline CSV.
    /// </summary>
    public static class GeotagPoseParser
    {
        public const float DefaultHeightM = 1.6f;
        public const float DefaultPitchDeg = 0f;
        public const float DefaultFovDeg = 56f;

        public static bool IsDesertTourManifest(string? tourPath, IReadOnlyList<SionCameraPoseSpec>? parsedPoses = null)
        {
            if (parsedPoses is not null && parsedPoses.Count > 0)
            {
                bool anyDesert = false;
                bool anySion = false;
                for (int i = 0; i < parsedPoses.Count; i++)
                {
                    string src = parsedPoses[i].Source;
                    if (src.StartsWith("map-audit:desert", StringComparison.OrdinalIgnoreCase))
                        anyDesert = true;
                    else if (src.StartsWith("map-audit:street", StringComparison.OrdinalIgnoreCase))
                        anySion = true;
                }
                if (anyDesert && !anySion)
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(tourPath) && File.Exists(tourPath))
            {
                try
                {
                    using var fs = File.OpenRead(tourPath);
                    using var doc = JsonDocument.Parse(fs);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("map", out var mapEl) &&
                            string.Equals(mapEl.GetString(), "desert", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                        if ((root.TryGetProperty("poses", out var arr) || root.TryGetProperty("waypoints", out arr)) &&
                            arr.ValueKind == JsonValueKind.Array &&
                            ArrayLooksDesert(arr))
                        {
                            return true;
                        }
                    }
                    else if (root.ValueKind == JsonValueKind.Array && ArrayLooksDesert(root))
                    {
                        return true;
                    }
                }
                catch
                {
                }

                if (tourPath.Contains("desert", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ArrayLooksDesert(JsonElement arr)
        {
            bool anyDesert = false;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? src = TryGetString(item, "source");
                if (!string.IsNullOrEmpty(src))
                {
                    if (src.StartsWith("map-audit:street", StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (src.StartsWith("map-audit:desert", StringComparison.OrdinalIgnoreCase))
                        anyDesert = true;
                }
            }
            return anyDesert;
        }

        public static IReadOnlyList<SionCameraPoseSpec> Parse(string inputOrPath, SionMetadata? metadata = null)
        {
            if (string.IsNullOrWhiteSpace(inputOrPath))
            {
                throw new ArgumentException("Pose specification cannot be empty.", nameof(inputOrPath));
            }

            string trimmed = inputOrPath.Trim();
            double centerE = metadata?.CenterE ?? SionLv95Transform.DefaultCenterE;
            double centerN = metadata?.CenterN ?? SionLv95Transform.DefaultCenterN;

            if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
            {
                return ParseJson(trimmed, centerE, centerN);
            }

            if (File.Exists(trimmed))
            {
                string json = File.ReadAllText(trimmed, Encoding.UTF8);
                return ParseJson(json, centerE, centerN);
            }

            if (trimmed.Contains(',', StringComparison.Ordinal))
            {
                return ParseCsv(trimmed, centerE, centerN);
            }

            throw new FileNotFoundException($"Pose file not found and input is not JSON/CSV: '{trimmed}'.", trimmed);
        }

        public static IReadOnlyList<SionCameraPoseSpec> ParseJson(
            string json,
            double centerE = SionLv95Transform.DefaultCenterE,
            double centerN = SionLv95Transform.DefaultCenterN)
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement arrayElem;
            if (root.ValueKind == JsonValueKind.Array)
            {
                arrayElem = root;
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     (root.TryGetProperty("poses", out arrayElem) || root.TryGetProperty("waypoints", out arrayElem)) &&
                     arrayElem.ValueKind == JsonValueKind.Array)
            {
                // Accepted wrapper object
            }
            else
            {
                throw new FormatException("Expected a JSON array of poses or an object with a 'poses'/'waypoints' array.");
            }

            var poses = new List<SionCameraPoseSpec>(arrayElem.GetArrayLength());
            int index = 0;
            foreach (var elem in arrayElem.EnumerateArray())
            {
                index++;
                if (elem.ValueKind != JsonValueKind.Object)
                {
                    throw new FormatException($"Pose entry #{index} must be a JSON object.");
                }

                bool hasLv95 = TryGetDouble(elem, "lv95E", out double lv95E) &
                               TryGetDouble(elem, "lv95N", out double lv95N);
                if (!hasLv95)
                {
                    hasLv95 = TryGetDouble(elem, "e", out lv95E) &
                              TryGetDouble(elem, "n", out lv95N);
                }

                bool hasArena = TryGetFloat(elem, "arenaX", out float arenaX) &
                                TryGetFloat(elem, "arenaZ", out float arenaZ);
                if (!hasArena)
                {
                    hasArena = TryGetFloat(elem, "x", out arenaX) &
                               TryGetFloat(elem, "z", out arenaZ);
                }

                if (hasLv95)
                {
                    (arenaX, arenaZ) = SionLv95Transform.Lv95ToArena(lv95E, lv95N, centerE, centerN);
                }
                else if (hasArena)
                {
                    (lv95E, lv95N) = SionLv95Transform.ArenaToLv95(arenaX, arenaZ, centerE, centerN);
                }
                else
                {
                    throw new FormatException($"Pose entry #{index} must supply either (lv95E, lv95N) or (arenaX, arenaZ).");
                }

                string rawId = TryGetString(elem, "id") ?? $"pose_{index:D2}";
                string id = SanitizeId(rawId, $"pose_{index:D2}");
                float heightM = TryGetFloat(elem, "heightM", out float hm) ? hm : DefaultHeightM;
                float yawDeg = TryGetFloat(elem, "yawDeg", out float yd) ? yd :
                    (TryGetFloat(elem, "headingDeg", out float hd) ? hd : 0f);
                float pitchDeg = TryGetFloat(elem, "pitchDeg", out float pd) ? pd : DefaultPitchDeg;
                float fovDeg = TryGetFloat(elem, "fovDeg", out float fd) ? Math.Clamp(fd, 15f, 120f) : DefaultFovDeg;
                string source = TryGetString(elem, "source") ?? string.Empty;
                string note = TryGetString(elem, "note") ?? string.Empty;

                poses.Add(new SionCameraPoseSpec(id, arenaX, arenaZ, lv95E, lv95N, heightM, yawDeg, pitchDeg, fovDeg, source, note));
            }

            return poses;
        }

        public static IReadOnlyList<SionCameraPoseSpec> ParseCsv(
            string csv,
            double centerE = SionLv95Transform.DefaultCenterE,
            double centerN = SionLv95Transform.DefaultCenterN)
        {
            if (string.IsNullOrWhiteSpace(csv))
            {
                throw new FormatException("CSV pose string cannot be empty.");
            }

            string[] entries = csv.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var poses = new List<SionCameraPoseSpec>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                string[] parts = entries[i].Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length < 2 || parts.Length > 7)
                {
                    throw new FormatException($"Expected E,N[,heightM,yawDeg,pitchDeg,fovDeg[,id]], got '{entries[i]}'.");
                }

                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lv95E) ||
                    !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lv95N) ||
                    !double.IsFinite(lv95E) || !double.IsFinite(lv95N))
                {
                    throw new FormatException($"Invalid LV95 E/N in '{entries[i]}'.");
                }

                float heightM = parts.Length >= 3 ? ParseFiniteFloat(parts[2], "heightM", entries[i]) : DefaultHeightM;
                float yawDeg = parts.Length >= 4 ? ParseFiniteFloat(parts[3], "yawDeg", entries[i]) : 0f;
                float pitchDeg = parts.Length >= 5 ? ParseFiniteFloat(parts[4], "pitchDeg", entries[i]) : DefaultPitchDeg;
                float fovDeg = parts.Length >= 6 ? Math.Clamp(ParseFiniteFloat(parts[5], "fovDeg", entries[i]), 15f, 120f) : DefaultFovDeg;
                string id = parts.Length >= 7 ? SanitizeId(parts[6], $"geotag_{i + 1:D2}") : $"geotag_{i + 1:D2}";

                var (arenaX, arenaZ) = SionLv95Transform.Lv95ToArena(lv95E, lv95N, centerE, centerN);
                poses.Add(new SionCameraPoseSpec(
                    Id: id,
                    ArenaX: arenaX,
                    ArenaZ: arenaZ,
                    Lv95E: lv95E,
                    Lv95N: lv95N,
                    HeightM: heightM,
                    YawDeg: yawDeg,
                    PitchDeg: pitchDeg,
                    FovDeg: fovDeg,
                    Source: "cli-csv",
                    Note: string.Empty));
            }
            return poses;
        }

        public static string SanitizeId(string? raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }
            var sb = new StringBuilder(raw.Length);
            foreach (char ch in raw.Trim())
            {
                if (char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-')
                {
                    sb.Append(ch);
                }
                else if (ch == ' ' || ch == '.')
                {
                    sb.Append('_');
                }
            }
            return sb.Length > 0 ? sb.ToString() : fallback;
        }

        private static float ParseFiniteFloat(string raw, string name, string row)
        {
            if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
            {
                throw new FormatException($"Invalid {name} '{raw}' in '{row}'.");
            }
            return v;
        }

        private static bool TryGetDouble(JsonElement obj, string prop, out double value)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value) && double.IsFinite(value))
            {
                return true;
            }
            value = 0;
            return false;
        }

        private static bool TryGetFloat(JsonElement obj, string prop, out float value)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out value) && float.IsFinite(value))
            {
                return true;
            }
            value = 0f;
            return false;
        }

        private static string? TryGetString(JsonElement obj, string prop)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
            return null;
        }
    }
}
