using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;

namespace RustToDust.Server
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            string bindStr = Environment.GetEnvironmentVariable("RTD_BIND") ?? "127.0.0.1";
            int port = TryParseInt(Environment.GetEnvironmentVariable("RTD_PORT"), 3076);
            string mapStr = Environment.GetEnvironmentVariable("RTD_MAP") ?? "desert";
            string? envSeedRaw = Environment.GetEnvironmentVariable("RTD_SEED");
            bool seedPinned = int.TryParse(envSeedRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed);
            if (!seedPinned)
            {
                seed = 42;
            }
            int maxHumans = MatchState.ContenderCount;
            double autoRestartSec = 8.0;
            bool autoRestartSecSpecified = false;
            double durationSec = 0.0;
            bool allowClientReset = false;
            string? directoryUrl = Environment.GetEnvironmentVariable("RTD_DIRECTORY_URL");
            string serverName = Environment.GetEnvironmentVariable("RTD_SERVER_NAME") ?? "Rust to Dust";
            string publicHost = Environment.GetEnvironmentVariable("RTD_PUBLIC_HOST") ?? "auto";
            bool startInLobby = TryParseBool(Environment.GetEnvironmentVariable("RTD_LOBBY"), false);
            int minHumansToStart = TryParseInt(Environment.GetEnvironmentVariable("RTD_MIN_HUMANS"), 1);
            bool? restartToLobbyOverride = TryParseNullableBool(Environment.GetEnvironmentVariable("RTD_RESTART_TO_LOBBY"));
            int squadSize = Math.Clamp(TryParseInt(Environment.GetEnvironmentVariable("RTD_SQUAD_SIZE"), 3), 1, 4);
            string? scarFilePath = Environment.GetEnvironmentVariable("RTD_SCAR_FILE");
            bool persistScars = TryParseBool(Environment.GetEnvironmentVariable("RTD_PERSIST_SCARS"), true);
            bool repairScars = false;
            bool? liveWeatherOverride = TryParseNullableBool(Environment.GetEnvironmentVariable("RTD_LIVE_WEATHER"));
            string? weatherStr = Environment.GetEnvironmentVariable("RTD_WEATHER");
            string? timeOfDayStr = Environment.GetEnvironmentVariable("RTD_TIME_OF_DAY");
            string? botTierStr = Environment.GetEnvironmentVariable("RTD_BOT_TIER");
            bool allowAllCosmetics = TryParseBool(Environment.GetEnvironmentVariable("RTD_ALLOW_ALL_COSMETICS"), false);
            string? cosmeticIssuerKeysEnv = Environment.GetEnvironmentVariable("RTD_COSMETIC_ISSUER_KEYS");
            string? bifrostUrlRaw = Environment.GetEnvironmentVariable("RTD_BIFROST_URL") ?? BifrostCosmeticsClient.DefaultBaseUrl;
            string? rpkKeyFilePath = Environment.GetEnvironmentVariable("RTD_RPK_KEY_FILE");
            int? pingPort = TryParseOptionalInt(Environment.GetEnvironmentVariable("RTD_PING_PORT"));
            var cosmeticIssuerKeyArgs = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--bind" && i + 1 < args.Length) bindStr = args[++i];
                else if (a.StartsWith("--bind=", StringComparison.Ordinal)) bindStr = a.Substring("--bind=".Length);
                else if (a == "--port" && i + 1 < args.Length) port = TryParseInt(args[++i], port);
                else if (a.StartsWith("--port=", StringComparison.Ordinal)) port = TryParseInt(a.Substring("--port=".Length), port);
                else if (a == "--map" && i + 1 < args.Length) mapStr = args[++i];
                else if (a.StartsWith("--map=", StringComparison.Ordinal)) mapStr = a.Substring("--map=".Length);
                else if (a == "--seed" && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSeed))
                    {
                        seed = parsedSeed;
                        seedPinned = true;
                    }
                }
                else if (a.StartsWith("--seed=", StringComparison.Ordinal))
                {
                    if (int.TryParse(a.Substring("--seed=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSeed))
                    {
                        seed = parsedSeed;
                        seedPinned = true;
                    }
                }
                else if (a == "--max-humans" && i + 1 < args.Length) maxHumans = TryParseInt(args[++i], maxHumans);
                else if (a.StartsWith("--max-humans=", StringComparison.Ordinal)) maxHumans = TryParseInt(a.Substring("--max-humans=".Length), maxHumans);
                else if (a == "--auto-restart-sec" && i + 1 < args.Length) { autoRestartSec = TryParseDouble(args[++i], autoRestartSec); autoRestartSecSpecified = true; }
                else if (a.StartsWith("--auto-restart-sec=", StringComparison.Ordinal)) { autoRestartSec = TryParseDouble(a.Substring("--auto-restart-sec=".Length), autoRestartSec); autoRestartSecSpecified = true; }
                else if (a == "--duration-sec" && i + 1 < args.Length) durationSec = TryParseDouble(args[++i], durationSec);
                else if (a.StartsWith("--duration-sec=", StringComparison.Ordinal)) durationSec = TryParseDouble(a.Substring("--duration-sec=".Length), durationSec);
                else if (a == "--allow-client-reset") allowClientReset = true;
                else if (a == "--assets-dir" && i + 1 < args.Length) Environment.SetEnvironmentVariable("RTD_ASSETS_DIR", args[++i]);
                else if (a.StartsWith("--assets-dir=", StringComparison.Ordinal)) Environment.SetEnvironmentVariable("RTD_ASSETS_DIR", a.Substring("--assets-dir=".Length));
                else if (a == "--directory-url" && i + 1 < args.Length) directoryUrl = args[++i];
                else if (a.StartsWith("--directory-url=", StringComparison.Ordinal)) directoryUrl = a.Substring("--directory-url=".Length);
                else if (a == "--server-name" && i + 1 < args.Length) serverName = args[++i];
                else if (a.StartsWith("--server-name=", StringComparison.Ordinal)) serverName = a.Substring("--server-name=".Length);
                else if (a == "--public-host" && i + 1 < args.Length) publicHost = args[++i];
                else if (a.StartsWith("--public-host=", StringComparison.Ordinal)) publicHost = a.Substring("--public-host=".Length);
                else if (a == "--lobby") startInLobby = true;
                else if (a == "--min-humans" && i + 1 < args.Length) minHumansToStart = TryParseInt(args[++i], minHumansToStart);
                else if (a.StartsWith("--min-humans=", StringComparison.Ordinal)) minHumansToStart = TryParseInt(a.Substring("--min-humans=".Length), minHumansToStart);
                else if (a == "--restart-to-lobby") restartToLobbyOverride = true;
                else if (a == "--no-restart-to-lobby") restartToLobbyOverride = false;
                else if (a == "--squad-size" && i + 1 < args.Length) squadSize = Math.Clamp(TryParseInt(args[++i], squadSize), 1, 4);
                else if (a.StartsWith("--squad-size=", StringComparison.Ordinal)) squadSize = Math.Clamp(TryParseInt(a.Substring("--squad-size=".Length), squadSize), 1, 4);
                else if (a == "--scar-file" && i + 1 < args.Length) scarFilePath = args[++i];
                else if (a.StartsWith("--scar-file=", StringComparison.Ordinal)) scarFilePath = a.Substring("--scar-file=".Length);
                else if (a == "--no-persist-scars") persistScars = false;
                else if (a == "--repair-scars") repairScars = true;
                else if (a == "--live-weather") liveWeatherOverride = true;
                else if (a.StartsWith("--live-weather=", StringComparison.Ordinal)) liveWeatherOverride = TryParseNullableBool(a.Substring("--live-weather=".Length)) ?? true;
                else if (a == "--weather" && i + 1 < args.Length) weatherStr = args[++i];
                else if (a.StartsWith("--weather=", StringComparison.Ordinal)) weatherStr = a.Substring("--weather=".Length);
                else if (a == "--time-of-day" && i + 1 < args.Length) timeOfDayStr = args[++i];
                else if (a.StartsWith("--time-of-day=", StringComparison.Ordinal)) timeOfDayStr = a.Substring("--time-of-day=".Length);
                else if (a == "--bot-tier" && i + 1 < args.Length) botTierStr = args[++i];
                else if (a.StartsWith("--bot-tier=", StringComparison.Ordinal)) botTierStr = a.Substring("--bot-tier=".Length);
                else if (a == "--allow-all-cosmetics") allowAllCosmetics = true;
                else if (a.StartsWith("--allow-all-cosmetics=", StringComparison.Ordinal)) allowAllCosmetics = TryParseBool(a.Substring("--allow-all-cosmetics=".Length), true);
                else if (a == "--cosmetic-issuer-key" && i + 1 < args.Length) cosmeticIssuerKeyArgs.Add(args[++i]);
                else if (a.StartsWith("--cosmetic-issuer-key=", StringComparison.Ordinal)) cosmeticIssuerKeyArgs.Add(a.Substring("--cosmetic-issuer-key=".Length));
                else if (a == "--bifrost-url" && i + 1 < args.Length) bifrostUrlRaw = args[++i];
                else if (a.StartsWith("--bifrost-url=", StringComparison.Ordinal)) bifrostUrlRaw = a.Substring("--bifrost-url=".Length);
                else if (a == "--rpk-key-file" && i + 1 < args.Length) rpkKeyFilePath = args[++i];
                else if (a.StartsWith("--rpk-key-file=", StringComparison.Ordinal)) rpkKeyFilePath = a.Substring("--rpk-key-file=".Length);
                else if (a == "--ping-port" && i + 1 < args.Length) pingPort = TryParseOptionalInt(args[++i]) ?? pingPort;
                else if (a.StartsWith("--ping-port=", StringComparison.Ordinal)) pingPort = TryParseOptionalInt(a.Substring("--ping-port=".Length)) ?? pingPort;
            }

            bool restartToLobby = restartToLobbyOverride ?? startInLobby;
            if (restartToLobby && !autoRestartSecSpecified)
            {
                autoRestartSec = 12.0;
            }

            if (!CosmeticTrustedKeys.TryParseAndMerge(
                    null,
                    cosmeticIssuerKeysEnv,
                    cosmeticIssuerKeyArgs,
                    out IReadOnlyDictionary<string, byte[]> explicitIssuerKeys,
                    out string? issuerKeyError))
            {
                Console.Error.WriteLine($"Invalid cosmetic issuer key configuration: {issuerKeyError}");
                return 2;
            }
            IReadOnlyDictionary<string, byte[]> trustedIssuerKeys = CosmeticTrustedKeys.TryMergeKeys(
                CosmeticTrustedKeys.DefaultKeys,
                fetchedKeys: null,
                explicitKeys: explicitIssuerKeys);
            string normalizedBifrostUrl = BifrostCosmeticsClient.NormalizeBaseUrl(bifrostUrlRaw);

            BotDifficultyTier botTier = LiveBotRoster.TryParseTier(botTierStr, out var parsedTier)
                ? parsedTier
                : BotDifficultyTier.Mixed;

            if (!IPAddress.TryParse(bindStr, out var bindIp))
            {
                Console.Error.WriteLine($"Invalid --bind IP address: '{bindStr}'");
                return 2;
            }

            ArenaMapKind mapKind = string.Equals(mapStr, "sion", StringComparison.OrdinalIgnoreCase)
                ? ArenaMapKind.Sion
                : ArenaMapKind.Desert;

            (WeatherMode weatherMode, TimeOfDayMode timeOfDayMode) = ResolveStartupEnvironment(
                mapKind,
                startInLobby,
                weatherStr,
                timeOfDayStr,
                liveWeatherOverride);

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            EventHandler exitHandler = (_, _) => cts.Cancel();
            Console.CancelKeyPress += cancelHandler;
            AppDomain.CurrentDomain.ProcessExit += exitHandler;

            if (!seedPinned)
            {
                seed = MatchRules.RollFreshRandomSeed();
            }

            string resolvedRpkKeyPath = ResolveRpkKeyFilePath(rpkKeyFilePath, scarFilePath);
            byte[] rpkSeed = ServerRpkKeyStore.LoadOrCreateSeed(resolvedRpkKeyPath);

            DirectoryReporter? reporter = null;
            BifrostTrustedKeysRefresher? keyRefresher = null;
            try
            {
                using var host = new ServerMatchHost(
                    bindIp,
                    port,
                    seed,
                    mapKind,
                    maxHumans,
                    autoRestartSec,
                    allowClientReset,
                    hostContenderId: null,
                    startInLobby: startInLobby,
                    serverName: serverName,
                    minHumansToStart: minHumansToStart,
                    restartToLobby: restartToLobby,
                    squadSize: (byte)squadSize,
                    scarFilePath: scarFilePath,
                    persistScars: persistScars,
                    repairScarsOnStart: repairScars,
                    botTier: botTier,
                    allowAllCosmetics: allowAllCosmetics,
                    trustedIssuerPublicKeys: trustedIssuerKeys,
                    randomizeRestartSeed: !seedPinned,
                    rpkSeed: rpkSeed,
                    pingPort: pingPort);
                host.LogMessage += msg => Console.WriteLine(msg);
                if (!allowAllCosmetics && !string.IsNullOrEmpty(normalizedBifrostUrl))
                {
                    keyRefresher = new BifrostTrustedKeysRefresher(
                        normalizedBifrostUrl,
                        explicitIssuerKeys,
                        keys => host.UpdateTrustedIssuerKeys(keys),
                        msg => Console.WriteLine(msg));
                }
                if (weatherMode == WeatherMode.LiveSion ||
                    (startInLobby && mapKind == ArenaMapKind.Sion && liveWeatherOverride != false))
                {
                    var provider = new SionLiveWeatherProvider(enableNetwork: true);
                    provider.Start();
                    host.AttachLiveWeatherProvider(provider, takeOwnership: true);
                }
                host.SetEnvironment(weatherMode, timeOfDayMode);

                static DirectoryHeartbeatSnapshot BuildSnapshot(ServerMatchHost h, string hostAddr) =>
                    new(
                        h.ServerName,
                        hostAddr,
                        h.BoundPort,
                        h.Session.State.MapKind == ArenaMapKind.Sion ? "sion" : "desert",
                        h.Session.State.Seed,
                        h.ConnectedHumanCount,
                        h.MaxHumans,
                        h.Session.State.Phase.ToString(),
                        h.Session.State.OrbitalDrop.CurrentWaveIndex,
                        ServerMatchHost.ProtocolVersion,
                        HasPassword: false,
                        ServerPeerId: h.LocalPeerId.ToHex(),
                        PingPort: h.PingPort);

                object dirSnapGate = new();
                DirectoryHeartbeatSnapshot cachedDirSnap = BuildSnapshot(host, publicHost);

                if (!string.IsNullOrWhiteSpace(directoryUrl))
                {
                    reporter = new DirectoryReporter(
                        directoryUrl,
                        () =>
                        {
                            lock (dirSnapGate)
                            {
                                return cachedDirSnap;
                            }
                        });
                }

                string displayHost = !string.IsNullOrWhiteSpace(publicHost) && !string.Equals(publicHost, "auto", StringComparison.OrdinalIgnoreCase)
                    ? publicHost.Trim()
                    : bindIp.ToString();
                Console.WriteLine($"RustToDust.Server listening on {bindIp}:{host.BoundPort} (ping={host.PingPort}/udp, name=\"{host.ServerName}\", map={mapKind}, seed={seed}, maxHumans={maxHumans}, lobby={startInLobby}, weather={weatherMode}, tod={timeOfDayMode}, cosmetics={(allowAllCosmetics ? "allow-all" : $"strict(keys={trustedIssuerKeys.Count})")})");
                Console.WriteLine($"RustToDust.Server QUIC PeerId={host.LocalPeerId.ToHex()} ConnectUri={displayHost}:{host.BoundPort}@{host.LocalPeerId.ToHex()} (keyFile={resolvedRpkKeyPath})");

                double tickSec = ArenaSession.FixedDt;
                var sw = Stopwatch.StartNew();
                double nextTickSec = sw.Elapsed.TotalSeconds;
                double endSec = durationSec > 0.0 ? durationSec : double.PositiveInfinity;
                int lastReportedHumans = host.ConnectedHumanCount;
                MatchPhase lastReportedPhase = host.Session.State.Phase;
                ArenaMapKind lastReportedMap = host.Session.State.MapKind;
                int lastReportedSeed = host.Session.State.Seed;
                int lastReportedWave = host.Session.State.OrbitalDrop.CurrentWaveIndex;

                while (!cts.IsCancellationRequested && sw.Elapsed.TotalSeconds < endSec)
                {
                    double nowSec = sw.Elapsed.TotalSeconds;
                    if (nowSec >= nextTickSec)
                    {
                        host.StepOnce(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        if (reporter is not null)
                        {
                            var state = host.Session.State;
                            int curHumans = host.ConnectedHumanCount;
                            int curWave = state.OrbitalDrop.CurrentWaveIndex;
                            if (curHumans != lastReportedHumans ||
                                state.Phase != lastReportedPhase ||
                                state.MapKind != lastReportedMap ||
                                state.Seed != lastReportedSeed ||
                                curWave != lastReportedWave)
                            {
                                lastReportedHumans = curHumans;
                                lastReportedPhase = state.Phase;
                                lastReportedMap = state.MapKind;
                                lastReportedSeed = state.Seed;
                                lastReportedWave = curWave;
                                DirectoryHeartbeatSnapshot updated = BuildSnapshot(host, publicHost);
                                lock (dirSnapGate)
                                {
                                    cachedDirSnap = updated;
                                }
                                reporter.NotifyChanged();
                            }
                        }

                        nextTickSec += tickSec;
                        if (nowSec - nextTickSec > 0.25)
                        {
                            nextTickSec = nowSec + tickSec;
                        }
                    }
                    else
                    {
                        host.PollStatelessPings();
                        double remainingMs = (nextTickSec - nowSec) * 1000.0;
                        if (remainingMs > 2.0)
                        {
                            Thread.Sleep(1);
                        }
                        else
                        {
                            Thread.Yield();
                        }
                    }
                }

                Console.WriteLine($"RustToDust.Server shutting down cleanly after {host.SimTick} ticks.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"RustToDust.Server fatal error: {ex}");
                return 1;
            }
            finally
            {
                keyRefresher?.Dispose();
                reporter?.Dispose();
                Console.CancelKeyPress -= cancelHandler;
                AppDomain.CurrentDomain.ProcessExit -= exitHandler;
            }
        }

        private static string ResolveRpkKeyFilePath(string? configuredKeyFile, string? scarFilePath)
        {
            if (!string.IsNullOrWhiteSpace(configuredKeyFile))
            {
                return configuredKeyFile.Trim();
            }

            if (!string.IsNullOrWhiteSpace(scarFilePath))
            {
                string trimmedScar = scarFilePath.Trim();
                if (trimmedScar.EndsWith(Path.DirectorySeparatorChar) ||
                    trimmedScar.EndsWith(Path.AltDirectorySeparatorChar) ||
                    Directory.Exists(trimmedScar))
                {
                    return Path.Combine(trimmedScar, ServerRpkKeyStore.DefaultServerFileName);
                }
                string? scarDir = Path.GetDirectoryName(trimmedScar);
                if (!string.IsNullOrWhiteSpace(scarDir))
                {
                    return Path.Combine(scarDir, ServerRpkKeyStore.DefaultServerFileName);
                }
            }

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string stateRoot = !string.IsNullOrWhiteSpace(localApp)
                ? Path.Combine(localApp, "RustToDust")
                : Path.Combine(Path.GetTempPath(), "RustToDust");
            return Path.Combine(stateRoot, ServerRpkKeyStore.DefaultServerFileName);
        }

        private static int? TryParseOptionalInt(string? s) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;

        private static int TryParseInt(string? s, int fallback) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        private static double TryParseDouble(string? s, double fallback) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;

        private static bool TryParseBool(string? s, bool fallback)
        {
            if (string.IsNullOrWhiteSpace(s)) return fallback;
            if (s == "1") return true;
            if (s == "0") return false;
            return bool.TryParse(s, out bool v) ? v : fallback;
        }

        private static bool? TryParseNullableBool(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            string trimmed = s.Trim();
            if (trimmed == "1") return true;
            if (trimmed == "0") return false;
            return bool.TryParse(trimmed, out bool v) ? v : null;
        }

        internal static (WeatherMode Weather, TimeOfDayMode TimeOfDay) ResolveStartupEnvironment(
            ArenaMapKind mapKind,
            bool startInLobby,
            string? weatherRaw,
            string? timeOfDayRaw,
            bool? liveWeatherOverride)
        {
            bool defaultLobbyLive = startInLobby && mapKind == ArenaMapKind.Sion && liveWeatherOverride != false;
            WeatherMode weatherMode;
            if (!string.IsNullOrWhiteSpace(weatherRaw))
            {
                weatherMode = ParseWeatherMode(weatherRaw, liveWeatherOverride == true);
            }
            else if (liveWeatherOverride == true || defaultLobbyLive)
            {
                weatherMode = WeatherMode.LiveSion;
            }
            else
            {
                weatherMode = WeatherMode.Clear;
            }

            TimeOfDayMode todMode;
            if (TryParseTimeOfDayMode(timeOfDayRaw, out var parsedTod))
            {
                todMode = parsedTod;
            }
            else if (weatherMode == WeatherMode.NightClear)
            {
                todMode = TimeOfDayMode.Night;
            }
            else if (weatherMode == WeatherMode.GoldenHour)
            {
                todMode = TimeOfDayMode.GoldenHour;
            }
            else if (liveWeatherOverride == true || (defaultLobbyLive && string.IsNullOrWhiteSpace(weatherRaw)))
            {
                todMode = TimeOfDayMode.Live;
            }
            else
            {
                todMode = TimeOfDayMode.Day;
            }

            return WeatherPresets.NormalizeEnvironment(weatherMode, todMode);
        }

        internal static bool TryParseTimeOfDayMode(string? raw, out TimeOfDayMode mode)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                mode = TimeOfDayMode.Day;
                return false;
            }
            switch (raw.Trim().ToLowerInvariant())
            {
                case "live":
                    mode = TimeOfDayMode.Live;
                    return true;
                case "dawn":
                case "sunrise":
                    mode = TimeOfDayMode.Dawn;
                    return true;
                case "day":
                case "daylight":
                    mode = TimeOfDayMode.Day;
                    return true;
                case "golden":
                case "golden_hour":
                case "goldenhour":
                    mode = TimeOfDayMode.GoldenHour;
                    return true;
                case "dusk":
                case "sunset":
                    mode = TimeOfDayMode.Dusk;
                    return true;
                case "night":
                    mode = TimeOfDayMode.Night;
                    return true;
                default:
                    mode = TimeOfDayMode.Day;
                    return false;
            }
        }

        private static WeatherMode ParseWeatherMode(string? raw, bool liveWeatherFlag)
        {
            if (liveWeatherFlag && string.IsNullOrWhiteSpace(raw))
            {
                return WeatherMode.LiveSion;
            }
            if (string.IsNullOrWhiteSpace(raw))
            {
                return WeatherMode.Clear;
            }
            return raw.Trim().ToLowerInvariant() switch
            {
                "live" or "live_sion" or "livesion" => WeatherMode.LiveSion,
                "fog" or "overcast" or "overcast_fog" or "overcastfog" => WeatherMode.OvercastFog,
                "rain" or "storm" or "rain_storm" or "rainstorm" => WeatherMode.RainStorm,
                "snow" or "squall" or "snow_squall" or "snowsquall" => WeatherMode.SnowSquall,
                "storm_break" or "stormbreak" or "break" => WeatherMode.StormBreak,
                "night" or "night_clear" or "nightclear" => WeatherMode.NightClear,
                "golden" or "golden_hour" or "goldenhour" => WeatherMode.GoldenHour,
                _ => WeatherMode.Clear
            };
        }
    }
}
