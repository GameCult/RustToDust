using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

public sealed class TerrainPbrLayerFiles
{
    [JsonPropertyName("albedo")]
    public string Albedo { get; init; } = "";

    [JsonPropertyName("normal")]
    public string Normal { get; init; } = "";

    [JsonPropertyName("ormh")]
    public string Ormh { get; init; } = "";
}

public sealed class TerrainPbrLayerManifest
{
    [JsonPropertyName("index")]
    public int Index { get; init; }

    [JsonPropertyName("slug")]
    public string Slug { get; init; } = "";

    [JsonPropertyName("worldScaleM")]
    public float WorldScaleM { get; init; } = 3.0f;

    [JsonPropertyName("dispAmplitudeM")]
    public float DispAmplitudeM { get; init; }

    [JsonPropertyName("meanLinearRgb")]
    public float[] MeanLinearRgb { get; init; } = Array.Empty<float>();

    [JsonPropertyName("files")]
    public TerrainPbrLayerFiles Files { get; init; } = new();
}

public sealed class TerrainPbrManifest
{
    [JsonPropertyName("version")]
    public int Version { get; init; }

    [JsonPropertyName("resolution")]
    public int Resolution { get; init; }

    [JsonPropertyName("layers")]
    public List<TerrainPbrLayerManifest> Layers { get; init; } = new();
}

/// <summary>
/// Process-wide cached 8-layer compressed Terrain PBR <see cref="Texture2DArray"/>s
/// (<c>Dxt5</c> albedo sRGB, <c>RgtcRg</c>/BC5 tangent normal, <c>Dxt5</c> ORMH).
/// </summary>
public sealed class TerrainPbrAssets
{
    public const int ExpectedLayerCount = 8;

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
/// Decompressed Track C <c>RDLD</c> v1 LiDAR LEADR moment buffers ready for zero-repack
/// Vulkan upload to mip 0 (<c>R16G16Sfloat</c> M1 + <c>R16G16B16A16Sfloat</c> M2).
/// </summary>
public sealed class RdldLeadrData
{
    public const int HeaderBytes = 24;
    public const uint ExpectedVersion = 1u;

    public int Resolution { get; init; }
    public uint Flags { get; init; }
    public byte[] M1Bytes { get; init; } = Array.Empty<byte>();
    public byte[] M2Bytes { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Loads <c>assets/materials/terrain_pbr/</c> into compressed GPU <see cref="Texture2DArray"/>s
/// using fast runtime <c>S3Tc</c> (<c>Dxt5</c>) and <c>S3Tc + Normal</c> (<c>RgtcRg</c>/BC5),
/// and decodes Track C <c>RDLD</c> v1 LiDAR LEADR pyramids (<c>terrain_leadr_inner.u16z</c>).
/// </summary>
public static class TerrainPbrLibrary
{
    private static readonly object Gate = new();
    private static TerrainPbrAssets? _cached;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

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
        lock (Gate)
        {
            if (_cached is not null)
            {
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
        string manifestPath = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Missing terrain PBR manifest '{manifestPath}'.", manifestPath);
        }

        TerrainPbrManifest manifest = ParseManifestJson(File.ReadAllText(manifestPath));
        int res = manifest.Resolution;

        var albedoImgs = new Godot.Collections.Array<Image>();
        var normalImgs = new Godot.Collections.Array<Image>();
        var ormhImgs = new Godot.Collections.Array<Image>();
        var means = new Vector3[TerrainPbrAssets.ExpectedLayerCount];
        var scales = new float[TerrainPbrAssets.ExpectedLayerCount];
        var disps = new float[TerrainPbrAssets.ExpectedLayerCount];

        Image.Format albFmt = Image.Format.Rgba8;
        Image.Format norFmt = Image.Format.Rgba8;
        Image.Format ormhFmt = Image.Format.Rgba8;

        for (int i = 0; i < TerrainPbrAssets.ExpectedLayerCount; i++)
        {
            TerrainPbrLayerManifest layer = manifest.Layers[i];
            means[i] = layer.MeanLinearRgb.Length == 3
                ? new Vector3(layer.MeanLinearRgb[0], layer.MeanLinearRgb[1], layer.MeanLinearRgb[2])
                : DefaultLayerMeans[i];
            scales[i] = layer.WorldScaleM > 0.1f ? layer.WorldScaleM : DefaultLayerScales[i];
            disps[i] = MathF.Max(0f, layer.DispAmplitudeM);

            // 1. Albedo (sRGB -> Dxt5 via S3Tc, ~1.77 ms/layer)
            Image alb = LoadImageOrThrow(Path.Combine(dir, layer.Files.Albedo), res, res);
            if (alb.GetFormat() != Image.Format.Rgba8)
            {
                alb.Convert(Image.Format.Rgba8);
            }
            alb.GenerateMipmaps(renormalize: false);
            alb.Compress(Image.CompressMode.S3Tc);
            albFmt = alb.GetFormat();
            albedoImgs.Add(alb);

            // 2. Normal (OpenGL tangent -> RgtcRg / BC5 via S3Tc + CompressSource.Normal, ~1.25 ms/layer)
            Image nor = LoadImageOrThrow(Path.Combine(dir, layer.Files.Normal), res, res);
            if (nor.GetFormat() != Image.Format.Rgba8)
            {
                nor.Convert(Image.Format.Rgba8);
            }
            nor.GenerateMipmaps(renormalize: true);
            nor.Compress(Image.CompressMode.S3Tc, Image.CompressSource.Normal);
            norFmt = nor.GetFormat();
            normalImgs.Add(nor);

            // 3. ORMH (R=AO, G=Roughness, B=Specular, A=Height -> Dxt5 via S3Tc, independent BC4 alpha block!)
            Image ormh = LoadImageOrThrow(Path.Combine(dir, layer.Files.Ormh), res, res);
            if (ormh.GetFormat() != Image.Format.Rgba8)
            {
                ormh.Convert(Image.Format.Rgba8);
            }
            ormh.GenerateMipmaps(renormalize: false);
            ormh.Compress(Image.CompressMode.S3Tc);
            ormhFmt = ormh.GetFormat();
            ormhImgs.Add(ormh);
        }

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

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"TerrainPbrLibrary: loaded {TerrainPbrAssets.ExpectedLayerCount}x{res}x{res} PBR arrays in {ms:F1} ms (albedo={albFmt}, normal={norFmt}, ormh={ormhFmt})");

        return new TerrainPbrAssets
        {
            AlbedoArray = albedoArr,
            NormalArray = normalArr,
            OrmhArray = ormhArr,
            LayerMeanLinearRgb = means,
            LayerWorldScales = scales,
            LayerDispAmplitudes = disps,
            IsFallback = false,
            LoadTimeMs = ms
        };
    }

    public static TerrainPbrManifest ParseManifestJson(string json)
    {
        var manifest = JsonSerializer.Deserialize<TerrainPbrManifest>(json, ManifestJsonOptions)
            ?? throw new InvalidDataException("Terrain PBR manifest.json deserialized to null.");
        if (manifest.Version != 1)
        {
            throw new InvalidDataException($"Unsupported terrain PBR manifest version {manifest.Version}; expected 1.");
        }
        if (manifest.Resolution < 64 || (manifest.Resolution & (manifest.Resolution - 1)) != 0)
        {
            throw new InvalidDataException($"Invalid terrain PBR resolution {manifest.Resolution}; expected power-of-two >= 64.");
        }
        if (manifest.Layers.Count != TerrainPbrAssets.ExpectedLayerCount)
        {
            throw new InvalidDataException(
                $"Expected {TerrainPbrAssets.ExpectedLayerCount} terrain PBR layers in manifest.json, got {manifest.Layers.Count}.");
        }
        for (int i = 0; i < TerrainPbrAssets.ExpectedLayerCount; i++)
        {
            var layer = manifest.Layers[i];
            if (layer.Index != i)
            {
                throw new InvalidDataException($"Terrain PBR layer {i} has mismatched index {layer.Index}.");
            }
            if (string.IsNullOrWhiteSpace(layer.Files.Albedo)
                || string.IsNullOrWhiteSpace(layer.Files.Normal)
                || string.IsNullOrWhiteSpace(layer.Files.Ormh))
            {
                throw new InvalidDataException($"Terrain PBR layer {i} ('{layer.Slug}') is missing file entries.");
            }
        }
        return manifest;
    }

    /// <summary>
    /// Decodes Track C <c>RDLD</c> v1 LiDAR LEADR file (<c>assets/maps/sion/terrain_leadr_inner.u16z</c>)
    /// directly into zero-repack GPU upload buffers (<c>R16G16Sfloat</c> M1 + <c>R16G16B16A16Sfloat</c> M2).
    /// </summary>
    public static bool TryLoadRdldV1(string path, out RdldLeadrData? data, out string? error)
    {
        data = null;
        error = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "File not found.";
            return false;
        }

        try
        {
            byte[] fileBytes = File.ReadAllBytes(path);
            return TryParseRdldV1(fileBytes, out data, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryParseRdldV1(ReadOnlySpan<byte> fileBytes, out RdldLeadrData? data, out string? error)
    {
        data = null;
        error = null;
        if (fileBytes.Length < RdldLeadrData.HeaderBytes + 2)
        {
            error = $"RDLD buffer too short ({fileBytes.Length} bytes).";
            return false;
        }

        if (fileBytes[0] != (byte)'R' || fileBytes[1] != (byte)'D' || fileBytes[2] != (byte)'L' || fileBytes[3] != (byte)'D')
        {
            error = "Invalid RDLD magic header.";
            return false;
        }

        uint version = BitConverter.ToUInt32(fileBytes.Slice(4, 4));
        uint res = BitConverter.ToUInt32(fileBytes.Slice(8, 4));
        uint flags = BitConverter.ToUInt32(fileBytes.Slice(12, 4));
        uint covBytesOffset = BitConverter.ToUInt32(fileBytes.Slice(16, 4));
        uint uncompressedBytes = BitConverter.ToUInt32(fileBytes.Slice(20, 4));

        if (version != RdldLeadrData.ExpectedVersion)
        {
            error = $"Unsupported RDLD version {version}.";
            return false;
        }
        if (res < 64 || res > 4096 || (res & (res - 1)) != 0)
        {
            error = $"Invalid RDLD resolution {res}.";
            return false;
        }

        ulong expectedM1Bytes = (ulong)res * res * 4UL;
        ulong expectedM2Bytes = (ulong)res * res * 8UL;
        ulong expectedTotal = expectedM1Bytes + expectedM2Bytes;
        if (covBytesOffset != expectedM1Bytes || uncompressedBytes != expectedTotal)
        {
            error = $"RDLD byte layout mismatch (covOffset={covBytesOffset}, total={uncompressedBytes}, expected={expectedM1Bytes}/{expectedTotal}).";
            return false;
        }

        byte[] m1Bytes = new byte[(int)expectedM1Bytes];
        byte[] m2Bytes = new byte[(int)expectedM2Bytes];

        using var ms = new MemoryStream(fileBytes.Slice(RdldLeadrData.HeaderBytes).ToArray(), writable: false);
        using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
        if (!ReadExact(zlib, m1Bytes) || !ReadExact(zlib, m2Bytes))
        {
            error = "Truncated RDLD zlib payload.";
            return false;
        }

        data = new RdldLeadrData
        {
            Resolution = (int)res,
            Flags = flags,
            M1Bytes = m1Bytes,
            M2Bytes = m2Bytes
        };
        return true;
    }

    private static bool ReadExact(Stream stream, byte[] dst)
    {
        int offset = 0;
        while (offset < dst.Length)
        {
            int n = stream.Read(dst, offset, dst.Length - offset);
            if (n <= 0)
            {
                return false;
            }
            offset += n;
        }
        return true;
    }

    private static Image LoadImageOrThrow(string fullPath, int expectedW, int expectedH)
    {
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Missing terrain PBR texture '{fullPath}'.", fullPath);
        }
        var img = new Image();
        Error err = img.Load(fullPath);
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
