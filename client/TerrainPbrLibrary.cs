using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Process-wide cached 8-layer compressed Terrain PBR <see cref="Texture2DArray"/>s
/// (<c>Dxt1</c>/<c>Dxt5</c> albedo sRGB, <c>RgtcRg</c>/BC5 tangent normal, <c>Dxt5</c> ORMH).
/// </summary>
public sealed class TerrainPbrAssets
{
    public const int ExpectedLayerCount = TerrainPbrCodec.ExpectedLayerCount;

    public Texture2DArray AlbedoArray { get; init; } = null!;
    public Texture2DArray NormalArray { get; init; } = null!;
    public Texture2DArray OrmhArray { get; init; } = null!;
    public Vector3[] LayerMeanLinearRgb { get; init; } = new Vector3[ExpectedLayerCount];
    public float[] LayerWorldScales { get; init; } = new float[ExpectedLayerCount];
    public float[] LayerDispAmplitudes { get; init; } = new float[ExpectedLayerCount];
    public bool IsFallback { get; init; }
    public double LoadTimeMs { get; init; }
}

/// <summary>
/// Loads <c>assets/materials/terrain_pbr/</c> into compressed GPU <see cref="Texture2DArray"/>s
/// using fast runtime <c>S3Tc</c> (<c>Dxt1</c>/<c>Dxt5</c>) and <c>S3Tc + Normal</c> (<c>RgtcRg</c>/BC5),
/// delegating manifest & Track C <c>RDLD</c> v1 binary decoding to <see cref="TerrainPbrCodec"/>.
/// </summary>
public static class TerrainPbrLibrary
{
    private sealed class TerrainPbrCpuData
    {
        public required int Resolution { get; init; }
        public required Image[] AlbedoImages { get; init; }
        public required Image[] NormalImages { get; init; }
        public required Image[] OrmhImages { get; init; }
        public required Vector3[] LayerMeanLinearRgb { get; init; }
        public required float[] LayerWorldScales { get; init; }
        public required float[] LayerDispAmplitudes { get; init; }
        public required double DecodeTimeMs { get; init; }
    }

    private static readonly object Gate = new();
    private static TerrainPbrAssets? _cached;
    private static TerrainPbrCpuData? _cpuCached;
    private static Task<TerrainPbrCpuData>? _warmTask;

    public static bool IsWarmed =>
        Volatile.Read(ref _cached) is not null
        || Volatile.Read(ref _cpuCached) is not null
        || (Volatile.Read(ref _warmTask) is { IsCompleted: true });

    /// <summary>
    /// Decodes and mipmaps the 24 terrain PBR PNGs on a background thread so the main thread
    /// only runs <c>Texture2DArray.CreateFromImages</c>. Caller MUST capture
    /// <paramref name="canCompressBc"/> from <c>OS.HasFeature("editor")</c> on the main thread.
    /// </summary>
    public static void StartWarmInBackground(bool canCompressBc)
    {
        if (Volatile.Read(ref _cached) is not null || Volatile.Read(ref _cpuCached) is not null)
        {
            return;
        }

        if (RenderingServer.GetRenderingDevice() is null)
        {
            var fb = CreateFallbackAssets();
            lock (Gate)
            {
                _cached ??= fb;
            }
            return;
        }

        string dir;
        try
        {
            dir = LocatePbrDirectory();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"TerrainPbrLibrary: PBR directory not located ({ex.Message}); using 1x1 fallback arrays.");
            var fb = CreateFallbackAssets();
            lock (Gate)
            {
                _cached ??= fb;
            }
            return;
        }

        lock (Gate)
        {
            if (_cached is not null || _cpuCached is not null || _warmTask is not null)
            {
                return;
            }
            _warmTask = Task.Run(() =>
            {
                TerrainPbrCpuData cpu = DecodeCpuFromDirectory(dir, canCompressBc);
                lock (Gate)
                {
                    _cpuCached ??= cpu;
                }
                return cpu;
            });
        }
    }

    private static readonly Vector3[] DefaultLayerMeans =
    {
        new(0.140f, 0.132f, 0.118f), // 00_valais_cliff
        new(0.085f, 0.145f, 0.036f), // 01_alpine_turf
        new(0.175f, 0.165f, 0.148f), // 02_scree_rubble
        new(0.220f, 0.212f, 0.198f), // 03_urban_paver
        new(0.058f, 0.060f, 0.066f), // 04_asphalt
        new(0.148f, 0.138f, 0.122f), // 05_river_shingle
        new(0.760f, 0.810f, 0.870f), // 06_alpine_snow
        new(0.415f, 0.205f, 0.075f)  // 07_desert_sand
    };

    private static readonly float[] DefaultLayerScales = { 4.2f, 3.2f, 2.8f, 2.6f, 3.0f, 2.4f, 4.0f, 3.6f };
    private static readonly float[] DefaultLayerDisps = { 0.14f, 0.06f, 0.14f, 0.0f, 0.0f, 0.05f, 0.06f, 0.09f };

    public static string LocatePbrDirectory()
    {
        ClientAssets.EnsureAssetsRootRegistered();
        string rel = Path.Combine("materials", "terrain_pbr");
        return AssetPathResolver.LocateSubdirectory(
            rel,
            dir => File.Exists(Path.Combine(dir, "manifest.json")),
            "containing 'materials/terrain_pbr/manifest.json'");
    }

    public static TerrainPbrAssets LoadOrFallback()
    {
        TerrainPbrAssets? existing = Volatile.Read(ref _cached);
        if (existing is not null)
        {
            return existing;
        }

        TerrainPbrCpuData? cpuReady;
        Task<TerrainPbrCpuData>? warmTask;
        lock (Gate)
        {
            if (_cached is not null)
            {
                return _cached;
            }
            cpuReady = _cpuCached;
            warmTask = _warmTask;
        }

        if (cpuReady is null && warmTask is not null)
        {
            cpuReady = warmTask.GetAwaiter().GetResult();
        }

        if (cpuReady is not null)
        {
            TerrainPbrAssets uploaded = FinalizeGpuAssets(cpuReady, Stopwatch.GetTimestamp());
            lock (Gate)
            {
                _cached ??= uploaded;
                _cpuCached = null;
                return _cached;
            }
        }

        TerrainPbrAssets loaded;
        if (RenderingServer.GetRenderingDevice() is null)
        {
            loaded = CreateFallbackAssets();
        }
        else
        {
            string? dir = null;
            try
            {
                dir = LocatePbrDirectory();
            }
            catch (Exception ex)
            {
                GD.PrintErr($"TerrainPbrLibrary: PBR directory not located ({ex.Message}); using 1x1 fallback arrays.");
                loaded = CreateFallbackAssets();
                lock (Gate)
                {
                    _cached ??= loaded;
                    return _cached;
                }
            }

            // Once the directory is found on disk, corrupt/missing layer files throw loudly.
            loaded = LoadFromDirectory(dir);
        }

        lock (Gate)
        {
            _cached ??= loaded;
            return _cached;
        }
    }

    public static TerrainPbrAssets LoadFromDirectory(string dir)
    {
        long t0 = Stopwatch.GetTimestamp();
        TerrainPbrCpuData cpu = DecodeCpuFromDirectory(dir, OS.HasFeature("editor"));
        return FinalizeGpuAssets(cpu, t0);
    }

    private static TerrainPbrCpuData DecodeCpuFromDirectory(string dir, bool canCompressBc)
    {
        long t0 = Stopwatch.GetTimestamp();
        string manifestPath = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Missing terrain PBR manifest '{manifestPath}'.", manifestPath);
        }

        TerrainPbrManifest manifest = ParseManifestJson(File.ReadAllText(manifestPath));
        int res = manifest.Resolution;
        int layerCount = TerrainPbrAssets.ExpectedLayerCount;

        var means = new Vector3[layerCount];
        var scales = new float[layerCount];
        var disps = new float[layerCount];
        var albPaths = new string[layerCount];
        var norPaths = new string[layerCount];
        var ormhPaths = new string[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            TerrainPbrLayerManifest layer = manifest.Layers[i];
            means[i] = layer.MeanLinearRgb.Length == 3
                ? new Vector3(layer.MeanLinearRgb[0], layer.MeanLinearRgb[1], layer.MeanLinearRgb[2])
                : DefaultLayerMeans[i];
            scales[i] = layer.WorldScaleM > 0.1f ? layer.WorldScaleM : DefaultLayerScales[i];
            disps[i] = MathF.Max(0f, layer.DispAmplitudeM);
            albPaths[i] = Path.Combine(dir, layer.Files.Albedo);
            norPaths[i] = Path.Combine(dir, layer.Files.Normal);
            ormhPaths[i] = Path.Combine(dir, layer.Files.Ormh);
        }

        var albDecoded = new Image[layerCount];
        var norDecoded = new Image[layerCount];
        var ormhDecoded = new Image[layerCount];
        var errors = new Exception?[layerCount];

        Parallel.For(0, layerCount, i =>
        {
            Image? alb = null;
            Image? nor = null;
            Image? ormh = null;
            try
            {
                alb = LoadImageFromBufferOrThrow(albPaths[i], res, res);
                if (alb.GetFormat() != Image.Format.Rgba8)
                {
                    alb.Convert(Image.Format.Rgba8);
                }
                alb.GenerateMipmaps(renormalize: false);
                if (canCompressBc)
                {
                    alb.Compress(Image.CompressMode.S3Tc);
                }

                nor = LoadImageFromBufferOrThrow(norPaths[i], res, res);
                if (nor.GetFormat() != Image.Format.Rgba8)
                {
                    nor.Convert(Image.Format.Rgba8);
                }
                nor.GenerateMipmaps(renormalize: true);
                if (canCompressBc)
                {
                    nor.Compress(Image.CompressMode.S3Tc, Image.CompressSource.Normal);
                }

                ormh = LoadImageFromBufferOrThrow(ormhPaths[i], res, res);
                if (ormh.GetFormat() != Image.Format.Rgba8)
                {
                    ormh.Convert(Image.Format.Rgba8);
                }
                ormh.GenerateMipmaps(renormalize: false);
                if (canCompressBc)
                {
                    ormh.Compress(Image.CompressMode.S3Tc);
                }

                albDecoded[i] = alb;
                norDecoded[i] = nor;
                ormhDecoded[i] = ormh;
                alb = null;
                nor = null;
                ormh = null;
            }
            catch (Exception ex)
            {
                alb?.Dispose();
                nor?.Dispose();
                ormh?.Dispose();
                errors[i] = ex;
            }
        });

        for (int i = 0; i < layerCount; i++)
        {
            if (errors[i] is not null)
            {
                for (int k = 0; k < layerCount; k++)
                {
                    albDecoded[k]?.Dispose();
                    norDecoded[k]?.Dispose();
                    ormhDecoded[k]?.Dispose();
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[i]!).Throw();
            }
        }

        double decodeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        return new TerrainPbrCpuData
        {
            Resolution = res,
            AlbedoImages = albDecoded,
            NormalImages = norDecoded,
            OrmhImages = ormhDecoded,
            LayerMeanLinearRgb = means,
            LayerWorldScales = scales,
            LayerDispAmplitudes = disps,
            DecodeTimeMs = decodeMs
        };
    }

    private static TerrainPbrAssets FinalizeGpuAssets(TerrainPbrCpuData cpu, long t0)
    {
        int layerCount = TerrainPbrAssets.ExpectedLayerCount;
        var albedoImgs = new Godot.Collections.Array<Image>();
        var normalImgs = new Godot.Collections.Array<Image>();
        var ormhImgs = new Godot.Collections.Array<Image>();
        for (int i = 0; i < layerCount; i++)
        {
            albedoImgs.Add(cpu.AlbedoImages[i]);
            normalImgs.Add(cpu.NormalImages[i]);
            ormhImgs.Add(cpu.OrmhImages[i]);
        }
        Image.Format albFmt = cpu.AlbedoImages[layerCount - 1].GetFormat();
        Image.Format norFmt = cpu.NormalImages[layerCount - 1].GetFormat();
        Image.Format ormhFmt = cpu.OrmhImages[layerCount - 1].GetFormat();

        var albedoArr = new Texture2DArray();
        Error errA = albedoArr.CreateFromImages(albedoImgs);
        var normalArr = new Texture2DArray();
        Error errN = normalArr.CreateFromImages(normalImgs);
        var ormhArr = new Texture2DArray();
        Error errO = ormhArr.CreateFromImages(ormhImgs);

        for (int i = 0; i < albedoImgs.Count; i++) albedoImgs[i].Dispose();
        for (int i = 0; i < normalImgs.Count; i++) normalImgs[i].Dispose();
        for (int i = 0; i < ormhImgs.Count; i++) ormhImgs[i].Dispose();

        if (errA != Error.Ok || errN != Error.Ok || errO != Error.Ok)
        {
            throw new InvalidOperationException(
                $"TerrainPbrLibrary: Texture2DArray.CreateFromImages failed (albedo={errA}, normal={errN}, ormh={errO}).");
        }

        double ms = cpu.DecodeTimeMs + (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"TerrainPbrLibrary: loaded {TerrainPbrAssets.ExpectedLayerCount}x{cpu.Resolution}x{cpu.Resolution} PBR arrays in {ms:F1} ms (albedo={albFmt}, normal={norFmt}, ormh={ormhFmt})");

        return new TerrainPbrAssets
        {
            AlbedoArray = albedoArr,
            NormalArray = normalArr,
            OrmhArray = ormhArr,
            LayerMeanLinearRgb = cpu.LayerMeanLinearRgb,
            LayerWorldScales = cpu.LayerWorldScales,
            LayerDispAmplitudes = cpu.LayerDispAmplitudes,
            IsFallback = false,
            LoadTimeMs = ms
        };
    }

    public static TerrainPbrManifest ParseManifestJson(string json) =>
        TerrainPbrCodec.ParseManifestJson(json);

    public static bool TryLoadRdldV1(string path, out RdldLeadrData? data, out string? error) =>
        TerrainPbrCodec.TryLoadRdldV1(path, out data, out error);

    public static bool TryParseRdldV1(ReadOnlySpan<byte> fileBytes, out RdldLeadrData? data, out string? error) =>
        TerrainPbrCodec.TryParseRdldV1(fileBytes, out data, out error);

    private static Image LoadImageFromBufferOrThrow(string fullPath, int expectedW, int expectedH)
    {
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Missing terrain PBR texture '{fullPath}'.", fullPath);
        }
        byte[] pngBytes = File.ReadAllBytes(fullPath);
        var img = new Image();
        Error err = img.LoadPngFromBuffer(pngBytes);
        if (err != Error.Ok)
        {
            img.Dispose();
            throw new InvalidDataException($"Failed to decode terrain PBR PNG '{fullPath}': {err}");
        }
        if (img.GetWidth() != expectedW || img.GetHeight() != expectedH)
        {
            int w = img.GetWidth();
            int h = img.GetHeight();
            img.Dispose();
            throw new InvalidDataException(
                $"Terrain PBR PNG '{fullPath}' has size {w}x{h}; expected {expectedW}x{expectedH}.");
        }
        return img;
    }

    private static TerrainPbrAssets CreateFallbackAssets()
    {
        var albedoImgs = new Godot.Collections.Array<Image>();
        var normalImgs = new Godot.Collections.Array<Image>();
        var ormhImgs = new Godot.Collections.Array<Image>();

        for (int i = 0; i < TerrainPbrAssets.ExpectedLayerCount; i++)
        {
            Vector3 lin = DefaultLayerMeans[i];
            float sr = LinearToSrgbScalar(lin.X);
            float sg = LinearToSrgbScalar(lin.Y);
            float sb = LinearToSrgbScalar(lin.Z);

            var alb = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8);
            alb.Fill(new Color(sr, sg, sb, 1f));
            albedoImgs.Add(alb);

            var nor = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8);
            nor.Fill(new Color(0.5f, 0.5f, 1.0f, 1f));
            normalImgs.Add(nor);

            var ormh = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8);
            ormh.Fill(new Color(1.0f, 0.84f, 0.42f, 0.5f));
            ormhImgs.Add(ormh);
        }

        var albedoArr = new Texture2DArray();
        albedoArr.CreateFromImages(albedoImgs);
        var normalArr = new Texture2DArray();
        normalArr.CreateFromImages(normalImgs);
        var ormhArr = new Texture2DArray();
        ormhArr.CreateFromImages(ormhImgs);

        for (int i = 0; i < albedoImgs.Count; i++) albedoImgs[i].Dispose();
        for (int i = 0; i < normalImgs.Count; i++) normalImgs[i].Dispose();
        for (int i = 0; i < ormhImgs.Count; i++) ormhImgs[i].Dispose();

        return new TerrainPbrAssets
        {
            AlbedoArray = albedoArr,
            NormalArray = normalArr,
            OrmhArray = ormhArr,
            LayerMeanLinearRgb = (Vector3[])DefaultLayerMeans.Clone(),
            LayerWorldScales = (float[])DefaultLayerScales.Clone(),
            LayerDispAmplitudes = (float[])DefaultLayerDisps.Clone(),
            IsFallback = true,
            LoadTimeMs = 0.0
        };
    }

    private static float LinearToSrgbScalar(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }
}
