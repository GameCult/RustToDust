using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using GameCult.Hamr;
using RustToDust.Core;
using RustToDust.Net.Renderer;
using RustToDust.Ymir;
using RustToDust.Ymir.Hamr;

namespace RustToDust.ArenaBench
{
    internal static class HamrCommand
    {
        private const int DefaultWidth = 960;
        private const int DefaultHeight = 540;

        public static int Run(string[] args)
        {
            if (args.Length > 0 && args[0] is "-h" or "--help")
            {
                PrintUsage();
                return 0;
            }

            ArenaMapKind mapKind = ArenaMapKind.Sion;
            int seed = 42;
            string? hamrDir = null;
            string? hull = null;
            float? spawnX = null;
            float? spawnZ = null;
            HamrCaptureMode? explicitCapture = null;
            string? rendererDaemonUri = null;
            string? rendererRpk = null;
            bool allowInsecureLoopback = false;
            int width = DefaultWidth;
            int height = DefaultHeight;
            bool hud = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--map":
                        if (!TryReadValue(args, ref i, out string mapVal, out string? eMap))
                        {
                            Console.Error.WriteLine($"Error: {eMap}");
                            return 2;
                        }
                        switch (mapVal.Trim().ToLowerInvariant())
                        {
                            case "sion":
                                mapKind = ArenaMapKind.Sion;
                                break;
                            case "desert":
                                mapKind = ArenaMapKind.Desert;
                                break;
                            default:
                                Console.Error.WriteLine($"Error: Unknown --map '{mapVal}'. Expected sion|desert.");
                                return 2;
                        }
                        break;

                    case "--seed":
                        if (!TryReadValue(args, ref i, out string seedVal, out string? eSeed))
                        {
                            Console.Error.WriteLine($"Error: {eSeed}");
                            return 2;
                        }
                        if (!int.TryParse(seedVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed))
                        {
                            Console.Error.WriteLine($"Error: Invalid --seed '{seedVal}'.");
                            return 2;
                        }
                        break;

                    case "--hamr":
                        if (!TryReadValue(args, ref i, out hamrDir, out string? eHamr))
                        {
                            Console.Error.WriteLine($"Error: {eHamr}");
                            return 2;
                        }
                        break;

                    case "--hull":
                        if (!TryReadValue(args, ref i, out hull, out string? eHull))
                        {
                            Console.Error.WriteLine($"Error: {eHull}");
                            return 2;
                        }
                        break;

                    case "--spawn-x":
                        if (!TryReadValue(args, ref i, out string sxVal, out string? eSx))
                        {
                            Console.Error.WriteLine($"Error: {eSx}");
                            return 2;
                        }
                        if (!float.TryParse(sxVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedSx) || !float.IsFinite(parsedSx))
                        {
                            Console.Error.WriteLine($"Error: Invalid --spawn-x '{sxVal}'.");
                            return 2;
                        }
                        spawnX = parsedSx;
                        break;

                    case "--spawn-z":
                        if (!TryReadValue(args, ref i, out string szVal, out string? eSz))
                        {
                            Console.Error.WriteLine($"Error: {eSz}");
                            return 2;
                        }
                        if (!float.TryParse(szVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedSz) || !float.IsFinite(parsedSz))
                        {
                            Console.Error.WriteLine($"Error: Invalid --spawn-z '{szVal}'.");
                            return 2;
                        }
                        spawnZ = parsedSz;
                        break;

                    case "--capture":
                        if (!TryReadValue(args, ref i, out string capVal, out string? eCap))
                        {
                            Console.Error.WriteLine($"Error: {eCap}");
                            return 2;
                        }
                        if (!TryParseCaptureMode(capVal, out HamrCaptureMode parsedCap))
                        {
                            Console.Error.WriteLine($"Error: Unknown --capture '{capVal}'. Expected none|frame_only|video_and_frame.");
                            return 2;
                        }
                        explicitCapture = parsedCap;
                        break;

                    case "--renderer-daemon":
                        if (!TryReadValue(args, ref i, out rendererDaemonUri, out string? eDaemon))
                        {
                            Console.Error.WriteLine($"Error: {eDaemon}");
                            return 2;
                        }
                        break;

                    case "--renderer-rpk":
                        if (!TryReadValue(args, ref i, out rendererRpk, out string? eRpk))
                        {
                            Console.Error.WriteLine($"Error: {eRpk}");
                            return 2;
                        }
                        break;

                    case "--allow-insecure-loopback":
                        allowInsecureLoopback = true;
                        break;

                    case "--width":
                        if (!TryReadValue(args, ref i, out string wVal, out string? eW))
                        {
                            Console.Error.WriteLine($"Error: {eW}");
                            return 2;
                        }
                        if (!int.TryParse(wVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out width))
                        {
                            Console.Error.WriteLine($"Error: Invalid --width '{wVal}'.");
                            return 2;
                        }
                        break;

                    case "--height":
                        if (!TryReadValue(args, ref i, out string hVal, out string? eH))
                        {
                            Console.Error.WriteLine($"Error: {eH}");
                            return 2;
                        }
                        if (!int.TryParse(hVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out height))
                        {
                            Console.Error.WriteLine($"Error: Invalid --height '{hVal}'.");
                            return 2;
                        }
                        break;

                    case "--hud":
                        hud = true;
                        break;

                    default:
                        Console.Error.WriteLine($"Error: Unknown hamr argument '{arg}'.");
                        PrintUsage();
                        return 2;
                }
            }

            if (string.IsNullOrWhiteSpace(hamrDir))
            {
                Console.Error.WriteLine("Error: --hamr <dir> is required.");
                PrintUsage();
                return 2;
            }

            bool hasRendererDaemon = !string.IsNullOrWhiteSpace(rendererDaemonUri);
            HamrCaptureMode captureMode = explicitCapture ?? (hasRendererDaemon ? HamrCaptureMode.FrameOnly : HamrCaptureMode.None);

            if (captureMode != HamrCaptureMode.None && !hasRendererDaemon)
            {
                Console.Error.WriteLine(
                    $"Error: --capture {captureMode} requires --renderer-daemon <host:port[@64-hex-rpk]> (fail-closed; use --capture none for visionless runs).");
                return 2;
            }

            var outputSpec = new RenderOutputSpec
            {
                Width = width,
                Height = height,
                Format = RenderOutputFormat.Png
            };
            if (!outputSpec.TryValidate(out string? outErr))
            {
                Console.Error.WriteLine($"Error: Invalid render output dimensions: {outErr}");
                return 2;
            }

            RendererDaemonClientOptions? daemonOptions = null;
            if (captureMode != HamrCaptureMode.None)
            {
                try
                {
                    daemonOptions = RendererDaemonClientOptions.FromEndpoint(
                        rendererDaemonUri!,
                        explicitRpkHex: rendererRpk,
                        allowInsecureLoopback: allowInsecureLoopback);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Error: Invalid renderer daemon configuration: {ex.Message}");
                    return 2;
                }
            }

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;

            RendererDaemonClient? daemonClient = null;
            IHamrHostBackend? backend = null;
            IDisposable? disposableBackend = null;
            RustToDustHamrHost? host = null;

            try
            {
                if (captureMode != HamrCaptureMode.None)
                {
                    daemonClient = new RendererDaemonClient(daemonOptions!);
                    StreamId streamId = StreamId.FromName($"hamr:{Path.GetFullPath(hamrDir)}:{Guid.NewGuid():N}");
                    RendererStreamHandle streamHandle = daemonClient.OpenStream(streamId);
                    var daemonBackend = new RendererDaemonHamrBackend(
                        seed,
                        mapKind,
                        streamHandle,
                        outputSpec,
                        overlayMode: hud ? RenderOverlayMode.PlayerHud : RenderOverlayMode.Clean,
                        ct: cts.Token);
                    backend = daemonBackend;
                    disposableBackend = daemonBackend;
                }
                else
                {
                    var nullBackend = new NullHamrHostBackend(seed, mapKind);
                    backend = nullBackend;
                    disposableBackend = nullBackend;
                }

                bool headlessTelemetry = captureMode == HamrCaptureMode.None;
                host = new RustToDustHamrHost(
                    backend,
                    hamrDir,
                    hull,
                    spawnX,
                    spawnZ,
                    headlessTelemetry: headlessTelemetry);

                var hamrOptions = new HamrSessionOptions(host.SessionDir)
                {
                    DefaultCaptureMode = captureMode,
                    LeftHandedCoordinates = false,
                    InitialSettleFrames = 0,
                    WindowEndSettleFrames = 0
                };
                var hamrSession = new HamrSession(host, hamrOptions);

                if (!host.SetupSession())
                {
                    return host.ExitCode != 0 ? host.ExitCode : 1;
                }

                hamrSession.BeginSession();

                var physicsEvents = new List<ISimEvent>(64);
                var zeroInput = new PlayerInput(0f, 0f, 0f, 0f, false, false, false);

                while (!host.QuitRequested && !cts.IsCancellationRequested)
                {
                    if (!hamrSession.IsSimulationPaused && backend.Session is LocalArenaSession local)
                    {
                        hamrSession.StepSimulationTick(ArenaSession.FixedDt);
                        local.SubmitLocalInput(in zeroInput, isPhysicsTick: true);
                        physicsEvents.Clear();
                        local.DrainSimEvents(physicsEvents);
                        if (physicsEvents.Count > 0)
                        {
                            host.RecordSimEvents(physicsEvents);
                        }
                        host.CollectAfterPhysicsStep();
                    }

                    hamrSession.StepProcessFrame(ArenaSession.FixedDt);

                    if (hamrSession.IsSimulationPaused && !host.QuitRequested && !cts.IsCancellationRequested)
                    {
                        Thread.Sleep(10);
                    }
                }

                return host.QuitRequested ? host.ExitCode : 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Hamr] Fatal error: {ex.Message}");
                return 1;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                host?.Dispose();
                disposableBackend?.Dispose();
                if (daemonClient is not null)
                {
                    try
                    {
                        daemonClient.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static bool TryParseCaptureMode(string? raw, out HamrCaptureMode mode)
        {
            mode = HamrCaptureMode.None;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }
            switch (raw.Trim().ToLowerInvariant().Replace('-', '_'))
            {
                case "none":
                    mode = HamrCaptureMode.None;
                    return true;
                case "frame_only":
                case "frameonly":
                    mode = HamrCaptureMode.FrameOnly;
                    return true;
                case "video_and_frame":
                case "videoandframe":
                    mode = HamrCaptureMode.VideoAndFrame;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryReadValue(string[] args, ref int index, out string value, out string? error)
        {
            if (index + 1 >= args.Length)
            {
                value = string.Empty;
                error = $"Missing value after '{args[index]}'.";
                return false;
            }
            value = args[++index];
            error = null;
            return true;
        }

        private static void PrintUsage()
        {
            Console.WriteLine(
                "Usage: arenabench hamr --hamr <dir> [--map <sion|desert>] [--seed <int>] " +
                "[--hull <chassisId>] [--spawn-x <float>] [--spawn-z <float>] " +
                "[--capture <none|frame_only|video_and_frame>] " +
                "[--renderer-daemon <host:port[@64-hex-rpk]>] [--renderer-rpk <64-hex-rpk>] " +
                "[--allow-insecure-loopback] [--width <int>] [--height <int>] [--hud]");
        }
    }
}
