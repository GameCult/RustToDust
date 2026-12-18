using System;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using MessagePack;

namespace RustToDust.Core
{
    public enum WeatherMode : byte
    {
        Clear = 0,
        LiveSion = 1,
        OvercastFog = 2,
        RainStorm = 3,
        SnowSquall = 4,
        StormBreak = 5,
        NightClear = 6,
        GoldenHour = 7
    }

    public enum TimeOfDayMode : byte
    {
        Day = 0,
        Live = 1,
        Dawn = 2,
        GoldenHour = 3,
        Dusk = 4,
        Night = 5
    }

    public enum WeatherSourceKind : byte
    {
        Preset = 0,
        OpenMeteo = 1,
        MeteoSwissSio = 2,
        FallbackClear = 3
    }

    [MessagePackObject]
    public sealed class WeatherState
    {
        public const float SionLatitudeDeg = 46.2331f;
        public const float SionLongitudeDeg = 7.3606f;
        public const float SionAltitudeM = 483.4f;

        [Key(0)] public WeatherMode Mode { get; set; } = WeatherMode.Clear;
        [Key(1)] public WeatherSourceKind Source { get; set; } = WeatherSourceKind.Preset;
        [Key(2)] public float CloudCover { get; set; } = 0.14f;
        [Key(3)] public float LowCloudCover { get; set; } = 0.10f;
        [Key(4)] public float HighCloudCover { get; set; } = 0.22f;
        [Key(5)] public float CloudType { get; set; } = 0.40f;
        [Key(6)] public float PrecipitationIntensity { get; set; }
        [Key(7)] public float RainMix { get; set; }
        [Key(8)] public float ValleyFogDensity { get; set; } = 0.12f;
        [Key(9)] public float SurfaceWetness { get; set; }
        [Key(10)] public float SnowCover { get; set; }
        [Key(11)] public float WindSpeedMps { get; set; } = 3.2f;
        [Key(12)] public float WindDirectionDeg { get; set; } = 250f;
        [Key(13)] public float TemperatureC { get; set; } = 15f;
        [Key(14)] public int WmoCode { get; set; }
        [Key(15)] public long ObservedAtUnixSeconds { get; set; }
        [Key(16)] public float SolarElevationDeg { get; set; } = 36f;
        [Key(17)] public float SolarAzimuthDeg { get; set; } = 152f;
        [Key(18)] public TimeOfDayMode TimeOfDay { get; set; } = TimeOfDayMode.Day;

        [IgnoreMember]
        public DateTimeOffset ObservedAtUtc
        {
            get => ObservedAtUnixSeconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(ObservedAtUnixSeconds)
                : DateTimeOffset.UnixEpoch;
            set => ObservedAtUnixSeconds = value.ToUnixTimeSeconds();
        }

        public void Sanitize()
        {
            if (!Enum.IsDefined(Mode)) Mode = WeatherMode.Clear;
            if (!Enum.IsDefined(Source)) Source = WeatherSourceKind.Preset;
            if (!Enum.IsDefined(TimeOfDay)) TimeOfDay = TimeOfDayMode.Day;
            CloudCover = ClampFinite(CloudCover, 0f, 1f, 0.14f);
            LowCloudCover = ClampFinite(LowCloudCover, 0f, 1f, 0.10f);
            HighCloudCover = ClampFinite(HighCloudCover, 0f, 1f, 0.22f);
            CloudType = ClampFinite(CloudType, 0f, 1f, 0.40f);
            PrecipitationIntensity = ClampFinite(PrecipitationIntensity, 0f, 1f, 0f);
            RainMix = ClampFinite(RainMix, 0f, 1f, 0f);
            ValleyFogDensity = ClampFinite(ValleyFogDensity, 0f, 1f, 0.12f);
            SurfaceWetness = ClampFinite(SurfaceWetness, 0f, 1f, 0f);
            SnowCover = ClampFinite(SnowCover, 0f, 1f, 0f);
            WindSpeedMps = ClampFinite(WindSpeedMps, 0f, 35f, 3.2f);
            WindDirectionDeg = WrapDegrees(float.IsFinite(WindDirectionDeg) ? WindDirectionDeg : 250f);
            TemperatureC = ClampFinite(TemperatureC, -40f, 55f, 15f);
            WmoCode = Math.Clamp(WmoCode, 0, 99);
            SolarElevationDeg = ClampFinite(SolarElevationDeg, -90f, 90f, 36f);
            SolarAzimuthDeg = WrapDegrees(float.IsFinite(SolarAzimuthDeg) ? SolarAzimuthDeg : 152f);
        }

        public WeatherState Clone() => new()
        {
            Mode = Mode,
            Source = Source,
            CloudCover = CloudCover,
            LowCloudCover = LowCloudCover,
            HighCloudCover = HighCloudCover,
            CloudType = CloudType,
            PrecipitationIntensity = PrecipitationIntensity,
            RainMix = RainMix,
            ValleyFogDensity = ValleyFogDensity,
            SurfaceWetness = SurfaceWetness,
            SnowCover = SnowCover,
            WindSpeedMps = WindSpeedMps,
            WindDirectionDeg = WindDirectionDeg,
            TemperatureC = TemperatureC,
            WmoCode = WmoCode,
            ObservedAtUnixSeconds = ObservedAtUnixSeconds,
            SolarElevationDeg = SolarElevationDeg,
            SolarAzimuthDeg = SolarAzimuthDeg,
            TimeOfDay = TimeOfDay
        };

        /// <summary>
        /// Converts meteorological FROM-bearing (0=N, 90=E, 180=S, 270=W) into Sion world-space
        /// blowing-TO unit XZ vector where +X = East and -Z = North (+Z = South).
        /// </summary>
        public Vector2 ComputeWindDirXZ()
        {
            float rad = WrapDegrees(float.IsFinite(WindDirectionDeg) ? WindDirectionDeg : 250f) * (MathF.PI / 180f);
            return new Vector2(-MathF.Sin(rad), MathF.Cos(rad));
        }

        public Vector3 ComputeWindVectorXZ()
        {
            Vector2 dir = ComputeWindDirXZ();
            float speed = ClampFinite(WindSpeedMps, 0f, 35f, 0f);
            return new Vector3(dir.X * speed, 0f, dir.Y * speed);
        }

        /// <summary>
        /// Returns Sion world-Y snowline (arena floor is ~0m Y = ~490m ASL).
        /// </summary>
        public float GetSnowLineWorldY()
        {
            if (SnowCover >= 0.80f)
            {
                return -50f;
            }
            float temp = ClampFinite(TemperatureC, -40f, 55f, 15f);
            float baseSnowLine = Math.Clamp(1650f - MathF.Max(0f, 12f - temp) * 135f, -50f, 2200f);
            if (SnowCover > 0.05f)
            {
                baseSnowLine = Math.Clamp(baseSnowLine - SnowCover * 700f, -50f, 1800f);
            }
            return baseSnowLine;
        }

        /// <summary>
        /// Ruling 2B: Authoritative tactical sensor &amp; lock range multiplier in [0.45, 1.00].
        /// Presets match exact calibrated fractions; LiveSion uses a smooth continuous curve.
        /// </summary>
        public float GetSensorRangeMultiplier()
        {
            switch (Mode)
            {
                case WeatherMode.Clear:
                case WeatherMode.NightClear:
                case WeatherMode.GoldenHour:
                    return 1.00f;
                case WeatherMode.StormBreak:
                    return 0.88f;
                case WeatherMode.RainStorm:
                    return 0.72f;
                case WeatherMode.OvercastFog:
                    return 0.56f;
                case WeatherMode.SnowSquall:
                    return 0.50f;
                default:
                {
                    float fogExcess = Math.Clamp((ClampFinite(ValleyFogDensity, 0f, 1f, 0.12f) - 0.14f) / 0.86f, 0f, 1f);
                    float precip = ClampFinite(PrecipitationIntensity, 0f, 1f, 0f);
                    float snowMix = ClampFinite(RainMix, 0f, 1f, 0f);
                    float mult = 1.00f - fogExcess * 0.44f - precip * (0.28f + 0.14f * snowMix);
                    return Math.Clamp(mult, 0.45f, 1.00f);
                }
            }
        }

        /// <summary>
        /// Deterministic pure-.NET NOAA/Spencer solar elevation &amp; clockwise-from-North azimuth
        /// for Sion, Valais (46.2331 N, 7.3606 E).
        /// </summary>
        public static void ComputeSionSolarAnglesUtc(DateTimeOffset utcTime, out float elevationDeg, out float azimuthDeg)
        {
            DateTimeOffset utc = utcTime.ToUniversalTime();
            int daysInYear = DateTime.IsLeapYear(utc.Year) ? 366 : 365;
            double hourUtc = utc.Hour + utc.Minute / 60.0 + utc.Second / 3600.0;
            double gamma = (2.0 * Math.PI / daysInYear) * (utc.DayOfYear - 1 + (hourUtc - 12.0) / 24.0);

            double eqTime = 229.18 * (
                0.000075
                + 0.001868 * Math.Cos(gamma)
                - 0.032077 * Math.Sin(gamma)
                - 0.014615 * Math.Cos(2.0 * gamma)
                - 0.040849 * Math.Sin(2.0 * gamma));

            double decl =
                0.006918
                - 0.399912 * Math.Cos(gamma)
                + 0.070257 * Math.Sin(gamma)
                - 0.006758 * Math.Cos(2.0 * gamma)
                + 0.000907 * Math.Sin(2.0 * gamma)
                - 0.002697 * Math.Cos(3.0 * gamma)
                + 0.001480 * Math.Sin(3.0 * gamma);

            double utcMinutes = utc.Hour * 60.0 + utc.Minute + utc.Second / 60.0;
            double trueSolarTimeMin = ((utcMinutes + eqTime + 4.0 * SionLongitudeDeg) % 1440.0 + 1440.0) % 1440.0;
            double hourAngleDeg = trueSolarTimeMin / 4.0 - 180.0;
            double haRad = hourAngleDeg * (Math.PI / 180.0);
            double latRad = SionLatitudeDeg * (Math.PI / 180.0);

            double sinZenith = Math.Clamp(
                Math.Sin(latRad) * Math.Sin(decl) + Math.Cos(latRad) * Math.Cos(decl) * Math.Cos(haRad),
                -1.0,
                1.0);
            double elevRad = Math.Asin(sinZenith);
            elevationDeg = (float)(elevRad * (180.0 / Math.PI));

            double cosElev = Math.Cos(elevRad);
            if (Math.Abs(cosElev) < 1e-6)
            {
                azimuthDeg = 180f;
                return;
            }

            double cosAz = Math.Clamp(
                (Math.Sin(decl) - Math.Sin(latRad) * sinZenith) / (Math.Cos(latRad) * cosElev),
                -1.0,
                1.0);
            double azRad = Math.Acos(cosAz);
            double azDeg = hourAngleDeg > 0.0
                ? 360.0 - azRad * (180.0 / Math.PI)
                : azRad * (180.0 / Math.PI);
            azimuthDeg = WrapDegrees((float)azDeg);
        }

        private static float ClampFinite(float v, float min, float max, float fallback) =>
            float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

        private static float WrapDegrees(float deg)
        {
            float m = deg % 360f;
            return m < 0f ? m + 360f : m;
        }
    }

    public static class WeatherPresets
    {
        public static WeatherState ClearAlpine => new()
        {
            Mode = WeatherMode.Clear,
            Source = WeatherSourceKind.Preset,
            CloudCover = 0.14f,
            LowCloudCover = 0.10f,
            HighCloudCover = 0.22f,
            CloudType = 0.40f,
            PrecipitationIntensity = 0f,
            RainMix = 0f,
            ValleyFogDensity = 0.12f,
            SurfaceWetness = 0f,
            SnowCover = 0f,
            WindSpeedMps = 3.2f,
            WindDirectionDeg = 250f,
            TemperatureC = 15f,
            WmoCode = 0,
            SolarElevationDeg = 36f,
            SolarAzimuthDeg = 152f
        };

        public static WeatherState ClearDesert => new()
        {
            Mode = WeatherMode.Clear,
            Source = WeatherSourceKind.Preset,
            CloudCover = 0.08f,
            LowCloudCover = 0.05f,
            HighCloudCover = 0.15f,
            CloudType = 0.35f,
            PrecipitationIntensity = 0f,
            RainMix = 0f,
            ValleyFogDensity = 0.06f,
            SurfaceWetness = 0f,
            SnowCover = 0f,
            WindSpeedMps = 5.0f,
            WindDirectionDeg = 225f,
            TemperatureC = 34f,
            WmoCode = 0,
            SolarElevationDeg = 22f,
            SolarAzimuthDeg = 144f
        };

        public static WeatherState StormBreak => new()
        {
            Mode = WeatherMode.StormBreak,
            Source = WeatherSourceKind.Preset,
            CloudCover = 0.64f,
            LowCloudCover = 0.68f,
            HighCloudCover = 0.45f,
            CloudType = 0.96f,
            PrecipitationIntensity = 0.22f,
            RainMix = 0f,
            ValleyFogDensity = 0.42f,
            SurfaceWetness = 0.35f,
            SnowCover = 0f,
            WindSpeedMps = 9.5f,
            WindDirectionDeg = 250f,
            TemperatureC = 11f,
            WmoCode = 80,
            SolarElevationDeg = 28f,
            SolarAzimuthDeg = 155f
        };

        public static WeatherState OvercastFog => new()
        {
            Mode = WeatherMode.OvercastFog,
            Source = WeatherSourceKind.Preset,
            CloudCover = 0.94f,
            LowCloudCover = 0.92f,
            HighCloudCover = 0.60f,
            CloudType = 0.18f,
            PrecipitationIntensity = 0.12f,
            RainMix = 0f,
            ValleyFogDensity = 0.88f,
            SurfaceWetness = 0.48f,
            SnowCover = 0f,
            WindSpeedMps = 2.8f,
            WindDirectionDeg = 235f,
            TemperatureC = 7f,
            WmoCode = 45,
            SolarElevationDeg = 30f,
            SolarAzimuthDeg = 152f
        };

        public static WeatherState RainStorm => new()
        {
            Mode = WeatherMode.RainStorm,
            Source = WeatherSourceKind.Preset,
            CloudCover = 0.96f,
            LowCloudCover = 0.95f,
            HighCloudCover = 0.70f,
            CloudType = 0.72f,
            PrecipitationIntensity = 0.88f,
            RainMix = 0f,
            ValleyFogDensity = 0.62f,
            SurfaceWetness = 0.95f,
            SnowCover = 0f,
            WindSpeedMps = 14.5f,
            WindDirectionDeg = 265f,
            TemperatureC = 9f,
            WmoCode = 65,
            SolarElevationDeg = 30f,
            SolarAzimuthDeg = 152f
        };

        public static WeatherState SnowSquall => new()
        {
            Mode = WeatherMode.SnowSquall,
            Source = WeatherSourceKind.Preset,
            CloudCover = 0.95f,
            LowCloudCover = 0.94f,
            HighCloudCover = 0.55f,
            CloudType = 0.42f,
            PrecipitationIntensity = 0.92f,
            RainMix = 1.0f,
            ValleyFogDensity = 0.68f,
            SurfaceWetness = 0.15f,
            SnowCover = 0.95f,
            WindSpeedMps = 16.0f,
            WindDirectionDeg = 310f,
            TemperatureC = -2.5f,
            WmoCode = 75,
            SolarElevationDeg = 26f,
            SolarAzimuthDeg = 152f
        };

        public static WeatherState NightClear => new()
        {
            Mode = WeatherMode.NightClear,
            Source = WeatherSourceKind.Preset,
            TimeOfDay = TimeOfDayMode.Night,
            CloudCover = 0.18f,
            LowCloudCover = 0.12f,
            HighCloudCover = 0.25f,
            CloudType = 0.38f,
            PrecipitationIntensity = 0f,
            RainMix = 0f,
            ValleyFogDensity = 0.16f,
            SurfaceWetness = 0f,
            SnowCover = 0f,
            WindSpeedMps = 2.6f,
            WindDirectionDeg = 245f,
            TemperatureC = 6f,
            WmoCode = 0,
            SolarElevationDeg = -28f,
            SolarAzimuthDeg = 15f
        };

        public static WeatherState GoldenHour => new()
        {
            Mode = WeatherMode.GoldenHour,
            Source = WeatherSourceKind.Preset,
            TimeOfDay = TimeOfDayMode.GoldenHour,
            CloudCover = 0.16f,
            LowCloudCover = 0.08f,
            HighCloudCover = 0.28f,
            CloudType = 0.42f,
            PrecipitationIntensity = 0f,
            RainMix = 0f,
            ValleyFogDensity = 0.10f,
            SurfaceWetness = 0f,
            SnowCover = 0f,
            WindSpeedMps = 2.8f,
            WindDirectionDeg = 245f,
            TemperatureC = 14f,
            WmoCode = 0,
            SolarElevationDeg = 12f,
            SolarAzimuthDeg = 240f
        };

        public static (WeatherMode Weather, TimeOfDayMode TimeOfDay) NormalizeEnvironment(
            WeatherMode weatherMode,
            TimeOfDayMode timeOfDayMode)
        {
            TimeOfDayMode safeTod = Enum.IsDefined(timeOfDayMode) ? timeOfDayMode : TimeOfDayMode.Day;
            return weatherMode switch
            {
                WeatherMode.NightClear => (WeatherMode.Clear, TimeOfDayMode.Night),
                WeatherMode.GoldenHour => (WeatherMode.Clear, TimeOfDayMode.GoldenHour),
                _ => (Enum.IsDefined(weatherMode) ? weatherMode : WeatherMode.Clear, safeTod)
            };
        }

        public static void GetSolarAnglesForTimeOfDay(
            TimeOfDayMode timeOfDayMode,
            ArenaMapKind mapKind,
            DateTimeOffset? utcNow,
            out float elevationDeg,
            out float azimuthDeg)
        {
            switch (timeOfDayMode)
            {
                case TimeOfDayMode.Live:
                    WeatherState.ComputeSionSolarAnglesUtc(utcNow ?? DateTimeOffset.UtcNow, out elevationDeg, out azimuthDeg);
                    break;
                case TimeOfDayMode.Dawn:
                    elevationDeg = 7f;
                    azimuthDeg = 80f;
                    break;
                case TimeOfDayMode.GoldenHour:
                    elevationDeg = GoldenHour.SolarElevationDeg;
                    azimuthDeg = GoldenHour.SolarAzimuthDeg;
                    break;
                case TimeOfDayMode.Dusk:
                    elevationDeg = 1.5f;
                    azimuthDeg = 282f;
                    break;
                case TimeOfDayMode.Night:
                    elevationDeg = NightClear.SolarElevationDeg;
                    azimuthDeg = NightClear.SolarAzimuthDeg;
                    break;
                default:
                    if (mapKind == ArenaMapKind.Desert)
                    {
                        elevationDeg = ClearDesert.SolarElevationDeg;
                        azimuthDeg = ClearDesert.SolarAzimuthDeg;
                    }
                    else
                    {
                        elevationDeg = ClearAlpine.SolarElevationDeg;
                        azimuthDeg = ClearAlpine.SolarAzimuthDeg;
                    }
                    break;
            }
        }

        public static WeatherState Resolve(
            WeatherMode weatherMode,
            TimeOfDayMode timeOfDayMode,
            ArenaMapKind mapKind,
            WeatherState? liveObservation = null,
            DateTimeOffset? utcNow = null)
        {
            WeatherMode safeWeather = Enum.IsDefined(weatherMode) ? weatherMode : WeatherMode.Clear;
            TimeOfDayMode effectiveTod = Enum.IsDefined(timeOfDayMode) ? timeOfDayMode : TimeOfDayMode.Day;
            if (safeWeather == WeatherMode.NightClear)
            {
                effectiveTod = TimeOfDayMode.Night;
            }
            else if (safeWeather == WeatherMode.GoldenHour)
            {
                effectiveTod = TimeOfDayMode.GoldenHour;
            }

            WeatherState resolved;
            if (mapKind == ArenaMapKind.Desert && safeWeather == WeatherMode.LiveSion)
            {
                resolved = ClearDesert.Clone();
            }
            else if (safeWeather == WeatherMode.LiveSion)
            {
                resolved = liveObservation is not null
                    ? liveObservation.Clone()
                    : ForMode(WeatherMode.LiveSion, mapKind).Clone();
                resolved.Mode = WeatherMode.LiveSion;
            }
            else
            {
                resolved = ForMode(safeWeather, mapKind).Clone();
            }

            resolved.TimeOfDay = effectiveTod;
            if (effectiveTod == TimeOfDayMode.Day)
            {
                if (safeWeather == WeatherMode.LiveSion && mapKind == ArenaMapKind.Sion)
                {
                    resolved.SolarElevationDeg = ClearAlpine.SolarElevationDeg;
                    resolved.SolarAzimuthDeg = ClearAlpine.SolarAzimuthDeg;
                }
            }
            else
            {
                GetSolarAnglesForTimeOfDay(effectiveTod, mapKind, utcNow, out float elevDeg, out float azDeg);
                resolved.SolarElevationDeg = elevDeg;
                resolved.SolarAzimuthDeg = azDeg;
            }

            resolved.Sanitize();
            return resolved;
        }

        public static WeatherState ForMode(WeatherMode mode, ArenaMapKind mapKind)
        {
            if (mapKind == ArenaMapKind.Desert && mode == WeatherMode.LiveSion)
            {
                return ClearDesert;
            }

            return mode switch
            {
                WeatherMode.Clear => mapKind == ArenaMapKind.Desert ? ClearDesert : ClearAlpine,
                WeatherMode.LiveSion => new WeatherState
                {
                    Mode = WeatherMode.LiveSion,
                    Source = WeatherSourceKind.FallbackClear,
                    CloudCover = ClearAlpine.CloudCover,
                    LowCloudCover = ClearAlpine.LowCloudCover,
                    HighCloudCover = ClearAlpine.HighCloudCover,
                    CloudType = ClearAlpine.CloudType,
                    PrecipitationIntensity = 0f,
                    RainMix = 0f,
                    ValleyFogDensity = ClearAlpine.ValleyFogDensity,
                    SurfaceWetness = 0f,
                    SnowCover = 0f,
                    WindSpeedMps = ClearAlpine.WindSpeedMps,
                    WindDirectionDeg = ClearAlpine.WindDirectionDeg,
                    TemperatureC = ClearAlpine.TemperatureC,
                    WmoCode = 0,
                    SolarElevationDeg = ClearAlpine.SolarElevationDeg,
                    SolarAzimuthDeg = ClearAlpine.SolarAzimuthDeg
                },
                WeatherMode.OvercastFog => OvercastFog,
                WeatherMode.RainStorm => RainStorm,
                WeatherMode.SnowSquall => SnowSquall,
                WeatherMode.StormBreak => StormBreak,
                WeatherMode.NightClear => NightClear,
                WeatherMode.GoldenHour => GoldenHour,
                _ => mapKind == ArenaMapKind.Desert ? ClearDesert : ClearAlpine
            };
        }
    }

    public static class SionWeatherMapper
    {
        public static WeatherState MapObservation(
            WeatherSourceKind source,
            DateTimeOffset observedAtUtc,
            float tempC,
            float humidityPct,
            float precipMm,
            float snowfallCm,
            int wmoCode,
            float cloudTotalPct,
            float cloudLowPct,
            float cloudMidPct,
            float cloudHighPct,
            float windSpeedMps,
            float windGustsMps,
            float windDirDeg)
        {
            float safeTemp = float.IsFinite(tempC) ? Math.Clamp(tempC, -40f, 55f) : 12f;
            float safeRh = float.IsFinite(humidityPct) ? Math.Clamp(humidityPct, 0f, 100f) : 55f;
            float safePrecip = float.IsFinite(precipMm) ? Math.Max(0f, precipMm) : 0f;
            float safeSnow = float.IsFinite(snowfallCm) ? Math.Max(0f, snowfallCm) : 0f;
            int safeWmo = Math.Clamp(wmoCode, 0, 99);

            float lowCover = Math.Clamp(MathF.Max(cloudLowPct, cloudMidPct * 0.75f) / 100f, 0f, 1f);
            if (safeWmo >= 45)
            {
                lowCover = MathF.Max(lowCover, safeWmo is 45 or 48 ? 0.85f : 0.78f);
            }
            float highCover = Math.Clamp(cloudHighPct / 100f, 0f, 1f);
            float totalCover = Math.Clamp(MathF.Max(cloudTotalPct / 100f, MathF.Max(lowCover, highCover * 0.45f)), 0f, 1f);

            float cloudType;
            if (safeWmo >= 95 || (safeWmo >= 80 && safeWmo <= 86))
            {
                cloudType = safeWmo >= 95 ? 0.98f : 0.88f;
            }
            else if ((safeWmo >= 51 && safeWmo <= 77) || safeWmo == 45 || safeWmo == 48)
            {
                cloudType = 0.20f;
            }
            else
            {
                float t = lowCover > 0.1f ? SmoothStep(0.1f, 0.7f, lowCover) : 0.4f;
                cloudType = 0.35f + 0.45f * t;
            }

            float wmoPrecip = safeWmo switch
            {
                >= 51 and <= 57 => 0.30f,
                61 => 0.35f,
                63 => 0.65f,
                65 or 66 or 67 => 0.95f,
                71 => 0.38f,
                73 => 0.68f,
                75 or 77 => 0.98f,
                80 => 0.48f,
                81 => 0.72f,
                82 => 0.90f,
                85 => 0.62f,
                86 => 0.92f,
                >= 95 and <= 99 => 1.00f,
                _ => 0f
            };
            float precipIntensity = Math.Clamp(MathF.Max(wmoPrecip, Math.Clamp(safePrecip / 4.5f, 0f, 1f)), 0f, 1f);

            float rainMix = 0f;
            if (safeSnow > 0.02f || (safeWmo >= 71 && safeWmo <= 77) || safeWmo == 85 || safeWmo == 86)
            {
                rainMix = MathF.Max(0.85f, Math.Clamp((2.2f - safeTemp) / 2.2f, 0f, 1f));
            }
            else if (precipIntensity > 0.01f)
            {
                rainMix = Math.Clamp((2.2f - safeTemp) / 2.2f, 0f, 1f);
            }

            float valleyFog = 0.12f;
            if (safeWmo == 45 || safeWmo == 48)
            {
                valleyFog = 0.88f;
            }
            else if (safeRh >= 85f || precipIntensity > 0.05f)
            {
                float rhFactor = Math.Clamp((safeRh - 82f) / 18f, 0f, 1f);
                valleyFog = Math.Clamp(0.24f + rhFactor * 0.36f + precipIntensity * 0.28f, 0.12f, 0.72f);
            }

            float rhDamp = Math.Clamp((safeRh - 86f) / 14f, 0f, 0.30f);
            float wetFromPrecip = precipIntensity * (1f - rainMix * 0.8f);
            if (precipIntensity > 0.08f && rainMix < 0.5f)
            {
                wetFromPrecip = MathF.Max(wetFromPrecip, 0.55f);
            }
            float surfaceWetness = Math.Clamp(MathF.Max(wetFromPrecip, rhDamp), 0f, 1f);

            float snowCover = 0f;
            if (rainMix > 0.65f && precipIntensity > 0.15f)
            {
                snowCover = 1.0f;
            }
            else if (safeTemp <= 1.5f && safeRh >= 70f)
            {
                snowCover = Math.Clamp(0.35f + (1.5f - safeTemp) * 0.12f, 0.35f, 0.75f);
            }

            float effWindSpeed = float.IsFinite(windSpeedMps) ? Math.Max(0f, windSpeedMps) : 2.5f;
            float effGusts = float.IsFinite(windGustsMps) ? Math.Max(effWindSpeed, windGustsMps) : effWindSpeed;
            effWindSpeed = Math.Clamp(effWindSpeed + 0.25f * MathF.Max(0f, effGusts - effWindSpeed), 1.0f, 28.0f);

            WeatherState.ComputeSionSolarAnglesUtc(observedAtUtc, out float elevDeg, out float azDeg);

            var state = new WeatherState
            {
                Mode = WeatherMode.LiveSion,
                Source = source,
                CloudCover = totalCover,
                LowCloudCover = lowCover,
                HighCloudCover = highCover,
                CloudType = cloudType,
                PrecipitationIntensity = precipIntensity,
                RainMix = rainMix,
                ValleyFogDensity = valleyFog,
                SurfaceWetness = surfaceWetness,
                SnowCover = snowCover,
                WindSpeedMps = effWindSpeed,
                WindDirectionDeg = windDirDeg,
                TemperatureC = safeTemp,
                WmoCode = safeWmo,
                ObservedAtUtc = observedAtUtc,
                SolarElevationDeg = elevDeg,
                SolarAzimuthDeg = azDeg
            };
            state.Sanitize();
            return state;
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }
    }

    public static class SionWeatherParser
    {
        public static bool TryParseOpenMeteoJson(string? json, out WeatherState state, DateTimeOffset? fallbackUtc = null)
        {
            state = WeatherPresets.ClearAlpine;
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("current", out JsonElement cur) ||
                    cur.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                int utcOffsetSec = ReadInt(doc.RootElement, "utc_offset_seconds", 0);
                DateTimeOffset observedUtc = ParseOpenMeteoTime(cur, utcOffsetSec, fallbackUtc ?? DateTimeOffset.UtcNow);

                float tempC = ReadFloat(cur, "temperature_2m", 14f);
                float rh = ReadFloat(cur, "relative_humidity_2m", 55f);
                float precip = ReadFloat(cur, "precipitation", 0f);
                float rain = ReadFloat(cur, "rain", 0f);
                float snowfall = ReadFloat(cur, "snowfall", 0f);
                int wmo = ReadInt(cur, "weather_code", 0);
                float cloudTotal = ReadFloat(cur, "cloud_cover", 15f);
                float cloudLow = ReadFloat(cur, "cloud_cover_low", cloudTotal);
                float cloudMid = ReadFloat(cur, "cloud_cover_mid", cloudTotal * 0.5f);
                float cloudHigh = ReadFloat(cur, "cloud_cover_high", 20f);
                float windSpd = ReadFloat(cur, "wind_speed_10m", 3.0f);
                float windGust = ReadFloat(cur, "wind_gusts_10m", windSpd);
                float windDir = ReadFloat(cur, "wind_direction_10m", 250f);

                float effPrecip = MathF.Max(precip, rain);
                state = SionWeatherMapper.MapObservation(
                    WeatherSourceKind.OpenMeteo,
                    observedUtc,
                    tempC,
                    rh,
                    effPrecip,
                    snowfall,
                    wmo,
                    cloudTotal,
                    cloudLow,
                    cloudMid,
                    cloudHigh,
                    windSpd,
                    windGust,
                    windDir);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryParseMeteoSwissSioCsv(string? csv, out WeatherState state, DateTimeOffset? fallbackUtc = null)
        {
            state = WeatherPresets.ClearAlpine;
            if (string.IsNullOrWhiteSpace(csv))
            {
                return false;
            }

            try
            {
                string[] lines = csv.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length < 2)
                {
                    return false;
                }

                int idxStation = -1, idxDate = -1, idxTemp = -1, idxPrecip = -1, idxSun = -1,
                    idxRad = -1, idxRh = -1, idxWindDir = -1, idxWindSpd = -1, idxWindGust = -1;

                string[]? sioCols = null;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0) continue;

                    if (idxStation < 0 && line.StartsWith("Station", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] headers = line.Split(';');
                        for (int c = 0; c < headers.Length; c++)
                        {
                            string h = headers[c].Trim();
                            if (h.Equals("Station/Location", StringComparison.OrdinalIgnoreCase)) idxStation = c;
                            else if (h.Equals("Date", StringComparison.OrdinalIgnoreCase)) idxDate = c;
                            else if (h.Equals("tre200s0", StringComparison.OrdinalIgnoreCase)) idxTemp = c;
                            else if (h.Equals("rre150z0", StringComparison.OrdinalIgnoreCase)) idxPrecip = c;
                            else if (h.Equals("sre000z0", StringComparison.OrdinalIgnoreCase)) idxSun = c;
                            else if (h.Equals("gre000z0", StringComparison.OrdinalIgnoreCase)) idxRad = c;
                            else if (h.Equals("ure200s0", StringComparison.OrdinalIgnoreCase)) idxRh = c;
                            else if (h.Equals("dkl010z0", StringComparison.OrdinalIgnoreCase)) idxWindDir = c;
                            else if (h.Equals("fu3010z0", StringComparison.OrdinalIgnoreCase)) idxWindSpd = c;
                            else if (h.Equals("fu3010z1", StringComparison.OrdinalIgnoreCase)) idxWindGust = c;
                        }
                        continue;
                    }

                    if (line.StartsWith("SIO;", StringComparison.OrdinalIgnoreCase))
                    {
                        sioCols = line.Split(';');
                        break;
                    }
                }

                if (sioCols is null || sioCols.Length < 4)
                {
                    return false;
                }

                // Default positional indices matching VQHA80.csv if header omitted or standard
                int iDate = idxDate >= 0 ? idxDate : 1;
                int iTemp = idxTemp >= 0 ? idxTemp : 2;
                int iPrecip = idxPrecip >= 0 ? idxPrecip : 3;
                int iSun = idxSun >= 0 ? idxSun : 4;
                int iRad = idxRad >= 0 ? idxRad : 5;
                int iRh = idxRh >= 0 ? idxRh : 6;
                int iWDir = idxWindDir >= 0 ? idxWindDir : 8;
                int iWSpd = idxWindSpd >= 0 ? idxWindSpd : 9;
                int iWGust = idxWindGust >= 0 ? idxWindGust : 10;

                DateTimeOffset observedUtc = fallbackUtc ?? DateTimeOffset.UtcNow;
                if (iDate < sioCols.Length &&
                    DateTimeOffset.TryParseExact(
                        sioCols[iDate].Trim(),
                        "yyyyMMddHHmm",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var parsedDt))
                {
                    observedUtc = parsedDt;
                }

                float tempC = ParseCsvFloat(sioCols, iTemp, 12f);
                float precipMm = ParseCsvFloat(sioCols, iPrecip, 0f);
                float sunMin = ParseCsvFloat(sioCols, iSun, -1f);
                float radWm2 = ParseCsvFloat(sioCols, iRad, 0f);
                float rhPct = ParseCsvFloat(sioCols, iRh, 60f);
                float windDirDeg = ParseCsvFloat(sioCols, iWDir, 250f);
                float windKmh = ParseCsvFloat(sioCols, iWSpd, 10.8f);
                float gustKmh = ParseCsvFloat(sioCols, iWGust, windKmh);

                float windMps = windKmh / 3.6f;
                float gustMps = gustKmh / 3.6f;

                // Ratatoskr-style cloud & fog derivation from solar radiation/sunshine + nighttime RH
                float cloudPct;
                if (radWm2 > 15f && sunMin >= 0f)
                {
                    float sunDeficit = 1f - Math.Clamp(sunMin / 10f, 0f, 1f);
                    float radDeficit = 1f - Math.Clamp(radWm2 / 650f, 0f, 1f);
                    cloudPct = Math.Clamp(sunDeficit * 0.70f + radDeficit * 0.30f, 0f, 1f) * 100f;
                }
                else
                {
                    cloudPct = Math.Clamp((rhPct - 60f) / 35f, 0f, 1f) * 100f;
                }

                int inferredWmo = 0;
                if (precipMm > 0.05f)
                {
                    inferredWmo = tempC <= 1.2f ? (precipMm >= 1.5f ? 75 : 71) : (precipMm >= 2.0f ? 65 : 61);
                }
                else if (rhPct >= 92f)
                {
                    inferredWmo = 45;
                }
                else if (cloudPct >= 80f)
                {
                    inferredWmo = 3;
                }
                else if (cloudPct >= 45f)
                {
                    inferredWmo = 2;
                }

                float snowfallCm = (precipMm > 0.05f && tempC <= 1.2f) ? precipMm * 0.8f : 0f;
                state = SionWeatherMapper.MapObservation(
                    WeatherSourceKind.MeteoSwissSio,
                    observedUtc,
                    tempC,
                    rhPct,
                    precipMm,
                    snowfallCm,
                    inferredWmo,
                    cloudPct,
                    cloudPct * 0.90f,
                    cloudPct * 0.65f,
                    cloudPct * 0.45f,
                    windMps,
                    gustMps,
                    windDirDeg);
                if (rhPct >= 92f && state.ValleyFogDensity < 0.72f)
                {
                    state.ValleyFogDensity = 0.78f;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static DateTimeOffset ParseOpenMeteoTime(JsonElement cur, int utcOffsetSec, DateTimeOffset fallbackUtc)
        {
            if (!cur.TryGetProperty("time", out JsonElement tEl) || tEl.ValueKind != JsonValueKind.String)
            {
                return fallbackUtc;
            }
            string? raw = tEl.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallbackUtc;
            }

            if (raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
                (raw.Length > 6 && (raw[^6] == '+' || raw[^6] == '-')))
            {
                if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedZ))
                {
                    return parsedZ;
                }
            }

            if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDt))
            {
                var offset = TimeSpan.FromSeconds(Math.Clamp(utcOffsetSec, -43200, 50400));
                return new DateTimeOffset(localDt, offset).ToUniversalTime();
            }
            return fallbackUtc;
        }

        private static float ReadFloat(JsonElement obj, string prop, float fallback)
        {
            if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float v) && float.IsFinite(v))
            {
                return v;
            }
            return fallback;
        }

        private static int ReadInt(JsonElement obj, string prop, int fallback)
        {
            if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
            {
                return v;
            }
            return fallback;
        }

        private static float ParseCsvFloat(string[] cols, int idx, float fallback)
        {
            if (idx < 0 || idx >= cols.Length)
            {
                return fallback;
            }
            string raw = cols[idx].Trim();
            if (raw.Length == 0 || raw == "-")
            {
                return fallback;
            }
            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v)
                ? v
                : fallback;
        }
    }
}
