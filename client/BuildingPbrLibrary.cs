using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Process-wide cached 10-layer compressed Building PBR <see cref="Texture2DArray"/>s
/// (<c>Dxt5</c> albedo sRGB, <c>RgtcRg</c>/BC5 tangent normal, <c>Dxt5</c> ORMH).
/// Shared across <see cref="WorldCityRenderer"/> and future multi-material destruction renderers.
/// </summary>
public sealed class BuildingPbrAssets
{
    public const int ExpectedLayerCount = BuildingPbrCodec.ExpectedLayerCount;

    public Texture2DArray AlbedoArray { get; init; } = null!;
    public Texture2DArray NormalArray { get; init; } = null!;
    public Texture2DArray OrmhArray { get; init; } = null!;
    public Vector3[] LayerMeanLinearRgb { get; init; } = new Vector3[ExpectedLayerCount];
    public float[] LayerWorldScales { get; init; } = new float[ExpectedLayerCount];
    public bool IsFallback { get; init; }
    public double LoadTimeMs { get; init; }
}

/// <summary>
/// Loads <c>assets/materials/building_pbr/</c> into compressed GPU <see cref="Texture2DArray"/>s
/// using runtime <c>S3Tc</c> (<c>Dxt5</c>) and <c>S3Tc + Normal</c> (<c>RgtcRg</c>/BC5),
/// delegating manifest validation to <see cref="BuildingPbrCodec"/>.
/// </summary>
public static class BuildingPbrLibrary
{
    private sealed class BuildingPbrCpuData
    {
        public required int Resolution { get; init; }
        public required Image[] AlbedoImages { get; init; }
        public required Image[] NormalImages { get; init; }
        public required Image[] OrmhImages { get; init; }
        public required Vector3[] LayerMeanLinearRgb { get; init; }
        public required float[] LayerWorldScales { get; init; }
        public required double DecodeTimeMs { get; init; }
    }

    private static readonly object Gate = new();
    private static BuildingPbrAssets? _cached;
    private static BuildingPbrCpuData? _cpuCached;
    private static Task<BuildingPbrCpuData>? _warmTask;

    public static bool IsWarmed =>
        Volatile.Read(ref _cached) is not null
        || Volatile.Read(ref _cpuCached) is not null
        || (Volatile.Read(ref _warmTask) is { IsCompleted: true });

    /// <summary>
    /// Decodes and mipmaps the 30 building PBR PNGs on a background thread so the main thread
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
            GD.PrintErr($"BuildingPbrLibrary: PBR directory not located ({ex.Message}); using 4x4 fallback arrays.");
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
                BuildingPbrCpuData cpu = DecodeCpuFromDirectory(dir, canCompressBc);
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
        new(0.520f, 0.480f, 0.420f), // 00_crepis_plaster
        new(0.170f, 0.150f, 0.120f), // 01_valais_moellons
        new(0.340f, 0.300f, 0.240f), // 02_limestone_ashlar
        new(0.360f, 0.140f, 0.080f), // 03_backstein_brick
        new(0.260f, 0.250f, 0.250f), // 04_board_concrete
        new(0.220f, 0.240f, 0.270f), // 05_corrugated_metal
        new(0.180f, 0.055f, 0.025f), // 06_clay_roof_tiles
        new(0.055f, 0.068f, 0.082f), // 07_slate_roof_lauzes
        new(0.085f, 0.090f, 0.098f), // 08_bitumen_roof
        new(0.240f, 0.190f, 0.140f)  // 09_weathered_timber
    };

    private static readonly float[] DefaultLayerScales = { 3.2f, 2.6f, 2.4f, 2.0f, 3.0f, 2.0f, 2.2f, 2.4f, 3.6f, 1.8f };

    public static string LocatePbrDirectory()
    {
        ClientAssets.EnsureAssetsRootRegistered();
        string rel = Path.Combine("materials", "building_pbr");
        return AssetPathResolver.LocateSubdirectory(
            rel,
            dir => File.Exists(Path.Combine(dir, "manifest.json")),
            "containing 'materials/building_pbr/manifest.json'");
    }

    public static BuildingPbrAssets LoadOrFallback()
    {
        BuildingPbrAssets? existing = Volatile.Read(ref _cached);
        if (existing is not null)
        {
            return existing;
        }

        BuildingPbrCpuData? cpuReady;
        Task<BuildingPbrCpuData>? warmTask;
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
            BuildingPbrAssets uploaded = FinalizeGpuAssets(cpuReady, Stopwatch.GetTimestamp());
            lock (Gate)
            {
                _cached ??= uploaded;
                _cpuCached = null;
                return _cached;
            }
        }

        BuildingPbrAssets loaded;
        if (RenderingServer.GetRenderingDevice() is null)
        {
            loaded = CreateFallbackAssets();
        }
        else
        {
            string? dir;
            try
            {
                dir = LocatePbrDirectory();
            }
            catch (Exception ex)
            {
                GD.PrintErr($"BuildingPbrLibrary: PBR directory not located ({ex.Message}); using 4x4 fallback arrays.");
                loaded = CreateFallbackAssets();
                lock (Gate)
                {
                    _cached ??= loaded;
                    return _cached;
                }
            }

            // Once the directory exists on disk, corrupt/missing layer files fail loudly.
            loaded = LoadFromDirectory(dir);
        }

        lock (Gate)
        {
            _cached ??= loaded;
            return _cached;
        }
    }

    public static BuildingPbrAssets LoadFromDirectory(string dir)
    {
        long t0 = Stopwatch.GetTimestamp();
        BuildingPbrCpuData cpu = DecodeCpuFromDirectory(dir, OS.HasFeature("editor"));
        return FinalizeGpuAssets(cpu, t0);
    }

    private static BuildingPbrCpuData DecodeCpuFromDirectory(string dir, bool canCompressBc)
    {
        long t0 = Stopwatch.GetTimestamp();
        if (!Directory.Exists(dir))
        {
            throw new DirectoryNotFoundException($"Missing building PBR directory '{dir}'.");
        }
        string manifestPath = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Missing building PBR manifest '{manifestPath}'.", manifestPath);
        }

        BuildingPbrManifest manifest = ParseManifestJson(File.ReadAllText(manifestPath));
        int res = manifest.Resolution;
        int layerCount = BuildingPbrAssets.ExpectedLayerCount;

        var means = new Vector3[layerCount];
        var scales = new float[layerCount];
        var albPaths = new string[layerCount];
        var norPaths = new string[layerCount];
        var ormhPaths = new string[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            BuildingPbrLayerManifest layer = manifest.Layers[i];
            means[i] = layer.MeanLinearRgb.Length == 3
                ? new Vector3(layer.MeanLinearRgb[0], layer.MeanLinearRgb[1], layer.MeanLinearRgb[2])
                : DefaultLayerMeans[i];
            scales[i] = layer.WorldScaleM > 0.1f ? layer.WorldScaleM : DefaultLayerScales[i];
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
        return new BuildingPbrCpuData
        {
            Resolution = res,
            AlbedoImages = albDecoded,
            NormalImages = norDecoded,
            OrmhImages = ormhDecoded,
            LayerMeanLinearRgb = means,
            LayerWorldScales = scales,
            DecodeTimeMs = decodeMs
        };
    }

    private static BuildingPbrAssets FinalizeGpuAssets(BuildingPbrCpuData cpu, long t0)
    {
        int layerCount = BuildingPbrAssets.ExpectedLayerCount;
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
                $"BuildingPbrLibrary: Texture2DArray.CreateFromImages failed (albedo={errA}, normal={errN}, ormh={errO}).");
        }

        double ms = cpu.DecodeTimeMs + (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"BuildingPbrLibrary: loaded {BuildingPbrAssets.ExpectedLayerCount}x{cpu.Resolution}x{cpu.Resolution} PBR arrays in {ms:F1} ms (albedo={albFmt}, normal={norFmt}, ormh={ormhFmt})");

        return new BuildingPbrAssets
        {
            AlbedoArray = albedoArr,
            NormalArray = normalArr,
            OrmhArray = ormhArr,
            LayerMeanLinearRgb = cpu.LayerMeanLinearRgb,
            LayerWorldScales = cpu.LayerWorldScales,
            IsFallback = false,
            LoadTimeMs = ms
        };
    }

    public static BuildingPbrManifest ParseManifestJson(string json) =>
        BuildingPbrCodec.ParseManifestJson(json);

    private static Image LoadImageFromBufferOrThrow(string fullPath, int expectedW, int expectedH)
    {
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Missing building PBR texture '{fullPath}'.", fullPath);
        }
        byte[] pngBytes = File.ReadAllBytes(fullPath);
        var img = new Image();
        Error err = img.LoadPngFromBuffer(pngBytes);
        if (err != Error.Ok)
        {
            img.Dispose();
            throw new InvalidDataException($"Failed to decode building PBR PNG '{fullPath}': {err}");
        }
        if (img.GetWidth() != expectedW || img.GetHeight() != expectedH)
        {
            int w = img.GetWidth();
            int h = img.GetHeight();
            img.Dispose();
            throw new InvalidDataException(
                $"Building PBR PNG '{fullPath}' has size {w}x{h}; expected {expectedW}x{expectedH}.");
        }
        return img;
    }

    private static BuildingPbrAssets CreateFallbackAssets()
    {
        var albedoImgs = new Godot.Collections.Array<Image>();
        var normalImgs = new Godot.Collections.Array<Image>();
        var ormhImgs = new Godot.Collections.Array<Image>();

        for (int i = 0; i < BuildingPbrAssets.ExpectedLayerCount; i++)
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
            ormh.Fill(new Color(1.0f, 0.85f, 0.42f, 0.5f));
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

        return new BuildingPbrAssets
        {
            AlbedoArray = albedoArr,
            NormalArray = normalArr,
            OrmhArray = ormhArr,
            LayerMeanLinearRgb = (Vector3[])DefaultLayerMeans.Clone(),
            LayerWorldScales = (float[])DefaultLayerScales.Clone(),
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
