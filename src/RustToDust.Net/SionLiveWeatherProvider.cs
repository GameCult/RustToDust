using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RustToDust.Core;

namespace RustToDust.Net
{
    /// <summary>
    /// Non-blocking async telemetry provider for Sion, Valais (station SIO, 46.2331 N 7.3606 E).
    /// 100% disabled unless explicitly constructed with <c>enableNetwork: true</c> and started,
    /// guaranteeing zero network I/O in deterministic unit tests, benchmarks, and headless smoke runs.
    /// </summary>
    public sealed class SionLiveWeatherProvider : IDisposable
    {
        public const string OpenMeteoUrl =
            "https://api.open-meteo.com/v1/forecast?latitude=46.2331&longitude=7.3606&current=temperature_2m,relative_humidity_2m,precipitation,rain,snowfall,weather_code,cloud_cover,cloud_cover_low,cloud_cover_mid,cloud_cover_high,wind_speed_10m,wind_direction_10m,wind_gusts_10m,is_day&wind_speed_unit=ms&timezone=Europe%2FZurich";
        public const string MeteoSwissCsvUrl =
            "https://data.geo.admin.ch/ch.meteoschweiz.messwerte-aktuell/VQHA80.csv";
        public const string DefaultSummaryText =
            "SION (SIO): --\u00b0C \u2022 --% CLOUD \u2022 -- m/s \u2022 Data: Open-Meteo / MeteoSwiss";

        public const double RefreshIntervalSeconds = 900.0;
        public const double StaleFallbackSeconds = 2700.0;
        public const double RetryBackoffSeconds = 120.0;
        public const double HttpTimeoutSeconds = 2.5;

        private sealed class CacheEnvelope
        {
            public long fetchedAtUnix { get; set; }
            public long observedAtUnix { get; set; }
            public WeatherSourceKind source { get; set; }
            public WeatherState? weatherState { get; set; }
        }

        private static readonly JsonSerializerOptions CacheJsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly string? _cacheFilePath;
        private readonly bool _networkEnabled;
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly object _gate = new();
        private readonly HttpClient? _http;
        private readonly CancellationTokenSource _cts = new();

        private WeatherState? _latestWeather;
        private WeatherState? _pendingUpdate;
        private bool _hasPendingUpdate;
        private DateTimeOffset _lastFetchedAtUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _nextAttemptAllowedUtc = DateTimeOffset.MinValue;
        private int _fetchInFlight;
        private bool _started;
        private bool _disposed;
        private string _summaryText = DefaultSummaryText;

        public SionLiveWeatherProvider(
            string? cacheFilePath = null,
            bool enableNetwork = false,
            Func<DateTimeOffset>? utcNowProvider = null)
        {
            _cacheFilePath = string.IsNullOrWhiteSpace(cacheFilePath) ? null : cacheFilePath;
            _networkEnabled = enableNetwork;
            _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
            if (_networkEnabled)
            {
                _http = new HttpClient
                {
                    Timeout = TimeSpan.FromSeconds(HttpTimeoutSeconds)
                };
                _http.DefaultRequestHeaders.UserAgent.ParseAdd("RustToDust/1.0 (+https://gamecult.org)");
            }
        }

        public bool NetworkEnabled => _networkEnabled;

        public WeatherState? LatestWeather
        {
            get { lock (_gate) return _latestWeather?.Clone(); }
        }

        internal void SeedUpdatedWeatherForTests(WeatherState weather)
        {
            var copy = weather.Clone();
            copy.Sanitize();
            lock (_gate)
            {
                _latestWeather = copy;
                _pendingUpdate = copy.Clone();
                _hasPendingUpdate = true;
                _summaryText = FormatSummary(copy);
            }
        }

        public string CurrentSummaryText
        {
            get { lock (_gate) return _summaryText; }
        }

        public void Start()
        {
            if (_disposed || !_networkEnabled)
            {
                return;
            }

            lock (_gate)
            {
                if (_started)
                {
                    return;
                }
                _started = true;
            }

            bool needsRefresh = true;
            DateTimeOffset now = _utcNow();
            if (!string.IsNullOrWhiteSpace(_cacheFilePath) && File.Exists(_cacheFilePath))
            {
                try
                {
                    string json = File.ReadAllText(_cacheFilePath);
                    if (TryEvaluateCacheJson(json, now, out WeatherState cachedWeather, out needsRefresh, out DateTimeOffset fetchedAt))
                    {
                        WeatherState.ComputeSionSolarAnglesUtc(now, out float el, out float az);
                        cachedWeather.ObservedAtUtc = now;
                        cachedWeather.SolarElevationDeg = el;
                        cachedWeather.SolarAzimuthDeg = az;
                        lock (_gate)
                        {
                            _latestWeather = cachedWeather;
                            _pendingUpdate = cachedWeather.Clone();
                            _hasPendingUpdate = true;
                            _lastFetchedAtUtc = fetchedAt;
                            _summaryText = FormatSummary(cachedWeather);
                        }
                    }
                }
                catch
                {
                    needsRefresh = true;
                }
            }

            if (needsRefresh)
            {
                TriggerBackgroundFetch();
            }
        }

        public bool TryTakeUpdatedWeather(out WeatherState weather)
        {
            if (_disposed)
            {
                weather = WeatherPresets.ClearAlpine;
                return false;
            }

            if (_networkEnabled && _started)
            {
                DateTimeOffset now = _utcNow();
                bool shouldFetch = false;
                bool staleCleared = false;
                WeatherState? staleFallback = null;

                lock (_gate)
                {
                    if (_lastFetchedAtUtc != DateTimeOffset.MinValue)
                    {
                        double ageSec = (now - _lastFetchedAtUtc).TotalSeconds;
                        if (ageSec > StaleFallbackSeconds &&
                            _latestWeather is { Source: not WeatherSourceKind.FallbackClear })
                        {
                            var fb = WeatherPresets.ForMode(WeatherMode.LiveSion, ArenaMapKind.Sion);
                            fb.Source = WeatherSourceKind.FallbackClear;
                            WeatherState.ComputeSionSolarAnglesUtc(now, out float el, out float az);
                            fb.ObservedAtUtc = now;
                            fb.SolarElevationDeg = el;
                            fb.SolarAzimuthDeg = az;
                            _latestWeather = fb;
                            _pendingUpdate = fb.Clone();
                            _hasPendingUpdate = true;
                            _summaryText = DefaultSummaryText;
                            staleCleared = true;
                            staleFallback = fb;
                        }
                        if (ageSec >= RefreshIntervalSeconds && now >= _nextAttemptAllowedUtc)
                        {
                            shouldFetch = true;
                        }
                    }
                    else if (now >= _nextAttemptAllowedUtc)
                    {
                        shouldFetch = true;
                    }
                }

                if (shouldFetch)
                {
                    TriggerBackgroundFetch();
                }

                if (staleCleared && staleFallback is not null)
                {
                    lock (_gate)
                    {
                        _hasPendingUpdate = false;
                    }
                    weather = staleFallback.Clone();
                    return true;
                }
            }

            lock (_gate)
            {
                if (_hasPendingUpdate && _pendingUpdate is not null)
                {
                    _hasPendingUpdate = false;
                    weather = _pendingUpdate.Clone();
                    return true;
                }
            }

            weather = WeatherPresets.ClearAlpine;
            return false;
        }

        public static string FormatSummary(WeatherState w)
        {
            if (w.Source == WeatherSourceKind.FallbackClear)
            {
                return DefaultSummaryText;
            }
            string tempStr = MathF.Round(w.TemperatureC).ToString("F0", CultureInfo.InvariantCulture);
            string cloudStr = MathF.Round(Math.Clamp(w.CloudCover, 0f, 1f) * 100f).ToString("F0", CultureInfo.InvariantCulture);
            string windStr = w.WindSpeedMps.ToString("F1", CultureInfo.InvariantCulture);
            return $"SION (SIO): {tempStr}\u00b0C \u2022 {cloudStr}% CLOUD \u2022 {windStr} m/s \u2022 Data: Open-Meteo / MeteoSwiss";
        }

        public static bool TryEvaluateCacheJson(
            string? json,
            DateTimeOffset nowUtc,
            out WeatherState weather,
            out bool needsRefresh,
            out DateTimeOffset fetchedAtUtc)
        {
            weather = WeatherPresets.ForMode(WeatherMode.LiveSion, ArenaMapKind.Sion);
            weather.Source = WeatherSourceKind.FallbackClear;
            needsRefresh = true;
            fetchedAtUtc = DateTimeOffset.MinValue;

            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                var env = JsonSerializer.Deserialize<CacheEnvelope>(json, CacheJsonOptions);
                if (env is null || env.weatherState is null || env.fetchedAtUnix <= 0)
                {
                    return false;
                }

                fetchedAtUtc = DateTimeOffset.FromUnixTimeSeconds(env.fetchedAtUnix);
                DateTimeOffset observedAt = env.observedAtUnix > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(env.observedAtUnix)
                    : fetchedAtUtc;

                double fetchAge = (nowUtc - fetchedAtUtc).TotalSeconds;
                double obsAge = (nowUtc - observedAt).TotalSeconds;
                double effectiveAge = Math.Max(fetchAge, obsAge);

                if (effectiveAge > StaleFallbackSeconds || fetchAge < -300.0)
                {
                    weather = WeatherPresets.ForMode(WeatherMode.LiveSion, ArenaMapKind.Sion);
                    weather.Source = WeatherSourceKind.FallbackClear;
                    needsRefresh = true;
                    return true;
                }

                var hydrated = env.weatherState.Clone();
                hydrated.Mode = WeatherMode.LiveSion;
                hydrated.Sanitize();
                weather = hydrated;
                needsRefresh = fetchAge >= RefreshIntervalSeconds;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static string SerializeCacheJson(WeatherState state, DateTimeOffset fetchedAtUtc)
        {
            var env = new CacheEnvelope
            {
                fetchedAtUnix = fetchedAtUtc.ToUnixTimeSeconds(),
                observedAtUnix = state.ObservedAtUnixSeconds > 0 ? state.ObservedAtUnixSeconds : fetchedAtUtc.ToUnixTimeSeconds(),
                source = state.Source,
                weatherState = state
            };
            return JsonSerializer.Serialize(env, CacheJsonOptions);
        }

        private void TriggerBackgroundFetch()
        {
            if (_disposed || !_networkEnabled || _http is null)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _fetchInFlight, 1, 0) != 0)
            {
                return;
            }

            _ = Task.Run(FetchLoopOnceAsync);
        }

        private async Task FetchLoopOnceAsync()
        {
            try
            {
                if (_disposed || _http is null)
                {
                    return;
                }

                DateTimeOffset now = _utcNow();
                WeatherState? parsed = null;

                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, OpenMeteoUrl);
                    using HttpResponseMessage resp = await _http.SendAsync(req, _cts.Token).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        string json = await resp.Content.ReadAsStringAsync(_cts.Token).ConfigureAwait(false);
                        if (SionWeatherParser.TryParseOpenMeteoJson(json, out WeatherState om, now))
                        {
                            parsed = om;
                        }
                    }
                }
                catch
                {
                }

                if (parsed is null && !_cts.IsCancellationRequested)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, MeteoSwissCsvUrl);
                        using HttpResponseMessage resp = await _http.SendAsync(req, _cts.Token).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            string csv = await resp.Content.ReadAsStringAsync(_cts.Token).ConfigureAwait(false);
                            if (SionWeatherParser.TryParseMeteoSwissSioCsv(csv, out WeatherState ms, now))
                            {
                                parsed = ms;
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                DateTimeOffset doneUtc = _utcNow();
                if (parsed is not null)
                {
                    WeatherState.ComputeSionSolarAnglesUtc(doneUtc, out float el, out float az);
                    parsed.ObservedAtUtc = doneUtc;
                    parsed.SolarElevationDeg = el;
                    parsed.SolarAzimuthDeg = az;

                    lock (_gate)
                    {
                        _latestWeather = parsed.Clone();
                        _pendingUpdate = parsed.Clone();
                        _hasPendingUpdate = true;
                        _lastFetchedAtUtc = doneUtc;
                        _nextAttemptAllowedUtc = doneUtc.AddSeconds(RefreshIntervalSeconds);
                        _summaryText = FormatSummary(parsed);
                    }

                    TryWriteCache(parsed, doneUtc);
                }
                else
                {
                    lock (_gate)
                    {
                        _nextAttemptAllowedUtc = doneUtc.AddSeconds(RetryBackoffSeconds);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _fetchInFlight, 0);
            }
        }

        private void TryWriteCache(WeatherState state, DateTimeOffset fetchedAtUtc)
        {
            if (string.IsNullOrWhiteSpace(_cacheFilePath))
            {
                return;
            }

            try
            {
                string? dir = Path.GetDirectoryName(_cacheFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string tmp = _cacheFilePath + ".tmp";
                File.WriteAllText(tmp, SerializeCacheJson(state, fetchedAtUtc));
                File.Move(tmp, _cacheFilePath, overwrite: true);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            try
            {
                _cts.Cancel();
            }
            catch
            {
            }
            _cts.Dispose();
            _http?.Dispose();
        }
    }
}
