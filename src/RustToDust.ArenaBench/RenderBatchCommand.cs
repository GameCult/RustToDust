using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using RustToDust.Core;
using RustToDust.Net.Renderer;
using RustToDust.Ymir;

namespace RustToDust.ArenaBench
{
    internal static class RenderBatchCommand
    {
        private const int DefaultWidth = 640;
        private const int DefaultHeight = 360;
        private const int DefaultTimeoutSeconds = 60;

        private sealed class CaptureManifestDto
        {
            [JsonPropertyName("map")]
            public string? Map { get; set; }

            [JsonPropertyName("seed")]
            public int Seed { get; set; } = 42;

            [JsonPropertyName("width")]
            public int Width { get; set; } = DefaultWidth;

            [JsonPropertyName("height")]
            public int Height { get; set; } = DefaultHeight;

            [JsonPropertyName("poses")]
            public List<CapturePoseDto>? Poses { get; set; }
        }

        private sealed class CapturePoseDto
        {
            [JsonPropertyName("id")]
            public string? Id { get; set; }

            [JsonPropertyName("pos")]
            public float[]? Pos { get; set; }

            [JsonPropertyName("look_at")]
            public float[]? LookAt { get; set; }

            [JsonPropertyName("fov_deg")]
            public float FovDeg { get; set; } = RenderCameraSpec.DefaultFovDeg;

            [JsonPropertyName("out_path")]
            public string? OutPath { get; set; }
        }

        public static int Run(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                PrintUsage();
                return 0;
            }

            string? manifestPath = null;
            string? rendererDaemonUri = null;
            string? rendererRpk = null;
            bool allowInsecureLoopback = false;
            int timeoutSeconds = DefaultTimeoutSeconds;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--manifest":
                        if (!TryReadValue(args, ref i, out manifestPath, out string? eMan))
                        {
                            Console.Error.WriteLine($"Error: {eMan}");
                            return 2;
                        }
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

                    case "--timeout-seconds":
                        if (!TryReadValue(args, ref i, out string tVal, out string? eTimeout))
                        {
                            Console.Error.WriteLine($"Error: {eTimeout}");
                            return 2;
                        }
                        if (!int.TryParse(tVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out timeoutSeconds) || timeoutSeconds < 1)
                        {
                            Console.Error.WriteLine($"Error: Invalid --timeout-seconds '{tVal}'.");
                            return 2;
                        }
                        break;

                    default:
                        Console.Error.WriteLine($"Error: Unknown render-batch argument '{arg}'.");
                        PrintUsage();
                        return 2;
                }
            }

            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                Console.Error.WriteLine("Error: --manifest <capture_manifest.json> is required.");
                PrintUsage();
                return 2;
            }

            if (string.IsNullOrWhiteSpace(rendererDaemonUri))
            {
                Console.Error.WriteLine("Error: --renderer-daemon <host:port[@64-hex-rpk]> is required.");
                PrintUsage();
                return 2;
            }

            string fullManifestPath = Path.GetFullPath(manifestPath);
            if (!File.Exists(fullManifestPath))
            {
                Console.Error.WriteLine($"Error: Manifest file not found: '{fullManifestPath}'.");
                return 2;
            }

            CaptureManifestDto? manifest;
            try
            {
                string json = File.ReadAllText(fullManifestPath);
                manifest = JsonSerializer.Deserialize<CaptureManifestDto>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: Failed to parse manifest '{fullManifestPath}': {ex.Message}");
                return 2;
            }

            if (manifest is null || manifest.Poses is null || manifest.Poses.Count == 0)
            {
                Console.Error.WriteLine("Error: Manifest contains no poses.");
                return 2;
            }

            ArenaMapKind mapKind;
            string mapName = (manifest.Map ?? "sion").Trim().ToLowerInvariant();
            switch (mapName)
            {
                case "sion":
                    mapKind = ArenaMapKind.Sion;
                    break;
                case "desert":
                    mapKind = ArenaMapKind.Desert;
                    break;
                default:
                    Console.Error.WriteLine($"Error: Unknown manifest map '{manifest.Map}'. Expected sion|desert.");
                    return 2;
            }

            var outputSpec = new RenderOutputSpec
            {
                Width = manifest.Width > 0 ? manifest.Width : DefaultWidth,
                Height = manifest.Height > 0 ? manifest.Height : DefaultHeight,
                Format = RenderOutputFormat.Png
            };
            if (!outputSpec.TryValidate(out string? outErr))
            {
                Console.Error.WriteLine($"Error: Invalid render output dimensions: {outErr}");
                return 2;
            }

            // Validate every pose before opening network/sim resources
            for (int pIdx = 0; pIdx < manifest.Poses.Count; pIdx++)
            {
                CapturePoseDto pose = manifest.Poses[pIdx];
                string poseLabel = string.IsNullOrWhiteSpace(pose.Id) ? $"pose[{pIdx}]" : pose.Id;
                if (pose.Pos is not { Length: 3 } || pose.LookAt is not { Length: 3 })
                {
                    Console.Error.WriteLine($"Error: Pose '{poseLabel}' must have 3-element 'pos' and 'look_at' arrays.");
                    return 2;
                }
                if (string.IsNullOrWhiteSpace(pose.OutPath))
                {
                    Console.Error.WriteLine($"Error: Pose '{poseLabel}' is missing 'out_path'.");
                    return 2;
                }
                var checkSpec = RenderCameraSpec.FreePose(
                    cameraSlot: 0,
                    posX: pose.Pos[0],
                    posY: pose.Pos[1],
                    posZ: pose.Pos[2],
                    lookX: pose.LookAt[0],
                    lookY: pose.LookAt[1],
                    lookZ: pose.LookAt[2],
                    fovDeg: pose.FovDeg > 0f ? pose.FovDeg : RenderCameraSpec.DefaultFovDeg,
                    overlay: RenderOverlayMode.Clean,
                    forceTemporalReset: true);
                if (!checkSpec.TryValidate(out string? camErr))
                {
                    Console.Error.WriteLine($"Error: Invalid pose '{poseLabel}': {camErr}");
                    return 2;
                }
            }

            RendererDaemonClientOptions daemonOptions;
            try
            {
                daemonOptions = RendererDaemonClientOptions.FromEndpoint(
                    rendererDaemonUri,
                    explicitRpkHex: rendererRpk,
                    allowInsecureLoopback: allowInsecureLoopback,
                    requestTimeout: TimeSpan.FromSeconds(timeoutSeconds));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: Invalid renderer daemon configuration: {ex.Message}");
                return 2;
            }

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;

            LocalArenaSession? session = null;
            RendererDaemonClient? daemonClient = null;
            try
            {
                session = new LocalArenaSession(manifest.Seed, mapKind, skipInitialDrop: true);
                RenderSnapshotSource snapshotSource = RenderSnapshotSource.FromSession(
                    session,
                    matchGeneration: 1,
                    recentEvents: null,
                    includeGroundDrops: false);

                daemonClient = new RendererDaemonClient(daemonOptions);
                daemonClient.ConnectAsync(cts.Token).GetAwaiter().GetResult();

                StreamId streamId = StreamId.FromName($"render-batch:{fullManifestPath}:{Guid.NewGuid():N}");
                RendererStreamHandle streamHandle = daemonClient.OpenStream(streamId);

                int totalPoses = manifest.Poses.Count;
                int maxPerBatch = RenderBatchRequest.MaxCamerasPerBatch;
                int batchCount = (totalPoses + maxPerBatch - 1) / maxPerBatch;
                int written = 0;

                for (int batchIdx = 0; batchIdx < batchCount; batchIdx++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    int start = batchIdx * maxPerBatch;
                    int count = Math.Min(maxPerBatch, totalPoses - start);

                    var camBatch = new List<RenderCameraSpec>(count);
                    for (int slot = 0; slot < count; slot++)
                    {
                        CapturePoseDto pose = manifest.Poses[start + slot];
                        float fov = pose.FovDeg > 0f ? pose.FovDeg : RenderCameraSpec.DefaultFovDeg;
                        camBatch.Add(RenderCameraSpec.FreePose(
                            cameraSlot: slot,
                            posX: pose.Pos![0],
                            posY: pose.Pos![1],
                            posZ: pose.Pos![2],
                            lookX: pose.LookAt![0],
                            lookY: pose.LookAt![1],
                            lookZ: pose.LookAt![2],
                            fovDeg: fov,
                            overlay: RenderOverlayMode.Clean,
                            forceTemporalReset: true));
                    }

                    RenderBatchResponse response = streamHandle
                        .RenderBatchAsync(snapshotSource, camBatch, outputSpec, cts.Token)
                        .GetAwaiter()
                        .GetResult();

                    if (response.Status != RenderStatus.Ok)
                    {
                        Console.Error.WriteLine(
                            $"[RenderBatch] Batch {batchIdx + 1}/{batchCount} failed: status={response.Status} error='{response.Error}'.");
                        return 1;
                    }

                    if (response.Frames.Count != count)
                    {
                        Console.Error.WriteLine(
                            $"[RenderBatch] Batch {batchIdx + 1}/{batchCount} returned {response.Frames.Count} frames, expected {count}.");
                        return 1;
                    }

                    long batchBytes = 0;
                    float totalRenderMs = 0f;
                    float totalEncodeMs = 0f;

                    for (int f = 0; f < response.Frames.Count; f++)
                    {
                        RenderedFrameDto frame = response.Frames[f];
                        int slot = frame.CameraSlot >= 0 && frame.CameraSlot < count ? frame.CameraSlot : f;
                        CapturePoseDto pose = manifest.Poses[start + slot];

                        if (frame.Payload is null || frame.Payload.Length == 0)
                        {
                            Console.Error.WriteLine(
                                $"[RenderBatch] Empty PNG payload for pose '{pose.Id ?? slot.ToString(CultureInfo.InvariantCulture)}'.");
                            return 1;
                        }

                        WriteBytesAtomic(pose.OutPath!, frame.Payload);
                        batchBytes += frame.Payload.Length;
                        totalRenderMs += frame.RenderMs;
                        totalEncodeMs += frame.EncodeMs;
                        written++;
                    }

                    Console.WriteLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "[RenderBatch] Batch {0}/{1}: {2} frames ({3} B, sync={4:F1}ms, render={5:F1}ms, encode={6:F1}ms)",
                        batchIdx + 1,
                        batchCount,
                        count,
                        batchBytes,
                        response.WorldSyncMs,
                        totalRenderMs,
                        totalEncodeMs));
                }

                Console.WriteLine($"[RenderBatch] Done: wrote {written}/{totalPoses} PNGs ({outputSpec.Width}x{outputSpec.Height}).");
                return 0;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Console.Error.WriteLine("[RenderBatch] Cancelled.");
                return 130;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[RenderBatch] Fatal error: {ex.Message}");
                return 1;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                session?.Dispose();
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

        private static void WriteBytesAtomic(string outPath, byte[] payload)
        {
            string fullOutPath = Path.GetFullPath(outPath);
            string? dir = Path.GetDirectoryName(fullOutPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = $"{fullOutPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tmpPath, payload);
                File.Move(tmpPath, fullOutPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                }
                throw;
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
                "Usage: arenabench render-batch --manifest <capture_manifest.json> " +
                "--renderer-daemon <host:port[@64-hex-rpk]> [--renderer-rpk <64-hex-rpk>] " +
                "[--allow-insecure-loopback] [--timeout-seconds <60>]");
        }
    }
}
