using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Threading;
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
            int seed = TryParseInt(Environment.GetEnvironmentVariable("RTD_SEED"), 42);
            int maxHumans = MatchState.ContenderCount;
            double autoRestartSec = 8.0;
            double durationSec = 0.0;
            bool allowClientReset = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--bind" && i + 1 < args.Length) bindStr = args[++i];
                else if (a.StartsWith("--bind=", StringComparison.Ordinal)) bindStr = a.Substring("--bind=".Length);
                else if (a == "--port" && i + 1 < args.Length) port = TryParseInt(args[++i], port);
                else if (a.StartsWith("--port=", StringComparison.Ordinal)) port = TryParseInt(a.Substring("--port=".Length), port);
                else if (a == "--map" && i + 1 < args.Length) mapStr = args[++i];
                else if (a.StartsWith("--map=", StringComparison.Ordinal)) mapStr = a.Substring("--map=".Length);
                else if (a == "--seed" && i + 1 < args.Length) seed = TryParseInt(args[++i], seed);
                else if (a.StartsWith("--seed=", StringComparison.Ordinal)) seed = TryParseInt(a.Substring("--seed=".Length), seed);
                else if (a == "--max-humans" && i + 1 < args.Length) maxHumans = TryParseInt(args[++i], maxHumans);
                else if (a.StartsWith("--max-humans=", StringComparison.Ordinal)) maxHumans = TryParseInt(a.Substring("--max-humans=".Length), maxHumans);
                else if (a == "--auto-restart-sec" && i + 1 < args.Length) autoRestartSec = TryParseDouble(args[++i], autoRestartSec);
                else if (a.StartsWith("--auto-restart-sec=", StringComparison.Ordinal)) autoRestartSec = TryParseDouble(a.Substring("--auto-restart-sec=".Length), autoRestartSec);
                else if (a == "--duration-sec" && i + 1 < args.Length) durationSec = TryParseDouble(args[++i], durationSec);
                else if (a.StartsWith("--duration-sec=", StringComparison.Ordinal)) durationSec = TryParseDouble(a.Substring("--duration-sec=".Length), durationSec);
                else if (a == "--allow-client-reset") allowClientReset = true;
                else if (a == "--assets-dir" && i + 1 < args.Length) Environment.SetEnvironmentVariable("RTD_ASSETS_DIR", args[++i]);
                else if (a.StartsWith("--assets-dir=", StringComparison.Ordinal)) Environment.SetEnvironmentVariable("RTD_ASSETS_DIR", a.Substring("--assets-dir=".Length));
            }

            if (!IPAddress.TryParse(bindStr, out var bindIp))
            {
                Console.Error.WriteLine($"Invalid --bind IP address: '{bindStr}'");
                return 2;
            }

            ArenaMapKind mapKind = string.Equals(mapStr, "sion", StringComparison.OrdinalIgnoreCase)
                ? ArenaMapKind.Sion
                : ArenaMapKind.Desert;

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            EventHandler exitHandler = (_, _) => cts.Cancel();
            Console.CancelKeyPress += cancelHandler;
            AppDomain.CurrentDomain.ProcessExit += exitHandler;

            try
            {
                using var host = new ServerMatchHost(
                    bindIp,
                    port,
                    seed,
                    mapKind,
                    maxHumans,
                    autoRestartSec,
                    allowClientReset);
                host.LogMessage += msg => Console.WriteLine(msg);

                Console.WriteLine($"RustToDust.Server listening on {bindIp}:{host.BoundPort} (map={mapKind}, seed={seed}, maxHumans={maxHumans})");

                double tickSec = ArenaSession.FixedDt;
                var sw = Stopwatch.StartNew();
                double nextTickSec = sw.Elapsed.TotalSeconds;
                double endSec = durationSec > 0.0 ? durationSec : double.PositiveInfinity;

                while (!cts.IsCancellationRequested && sw.Elapsed.TotalSeconds < endSec)
                {
                    double nowSec = sw.Elapsed.TotalSeconds;
                    if (nowSec >= nextTickSec)
                    {
                        host.StepOnce(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        nextTickSec += tickSec;
                        if (nowSec - nextTickSec > 0.25)
                        {
                            nextTickSec = nowSec + tickSec;
                        }
                    }
                    else
                    {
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
                Console.CancelKeyPress -= cancelHandler;
                AppDomain.CurrentDomain.ProcessExit -= exitHandler;
            }
        }

        private static int TryParseInt(string? s, int fallback) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        private static double TryParseDouble(string? s, double fallback) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
    }
}
