using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// CPU-cached compressed mipmapped byte buffers for the 8-layer GroundCover botanical <c>Texture2DArray</c>s,
/// ready for <see cref="RenderingDevice.TextureCreate"/> on any compositor effect instance.
/// </summary>
public sealed class GroundCoverAtlasGpuData
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int LayerCount { get; init; }
    public int Mipmaps { get; init; }
    public RenderingDevice.DataFormat AlbedoFormat { get; init; }
    public RenderingDevice.DataFormat NormalFormat { get; init; }
    public RenderingDevice.DataFormat OrmtFormat { get; init; }
    public byte[][] AlbedoLayers { get; init; } = Array.Empty<byte[]>();
    public byte[][] NormalLayers { get; init; } = Array.Empty<byte[]>();
    public byte[][] OrmtLayers { get; init; } = Array.Empty<byte[]>();
    public bool IsFallback { get; init; }

    public Rid CreateAlbedoArray(RenderingDevice rd)
        => CreateRdArray(rd, AlbedoFormat, Width, Height, Mipmaps, AlbedoLayers);

    public Rid CreateNormalArray(RenderingDevice rd)
        => CreateRdArray(rd, NormalFormat, Width, Height, Mipmaps, NormalLayers);

    public Rid CreateOrmtArray(RenderingDevice rd)
        => CreateRdArray(rd, OrmtFormat, Width, Height, Mipmaps, OrmtLayers);

    private static Rid CreateRdArray(
        RenderingDevice rd,
        RenderingDevice.DataFormat fmt,
        int width,
        int height,
        int mipmaps,
        byte[][] layers)
    {
        var texFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2DArray,
            Format = fmt,
            Width = (uint)width,
            Height = (uint)height,
            Depth = 1,
            Mipmaps = (uint)mipmaps,
            ArrayLayers = (uint)layers.Length,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        var data = new Godot.Collections.Array<byte[]>();
        for (int i = 0; i < layers.Length; i++)
        {
            data.Add(layers[i]);
        }
        return rd.TextureCreate(texFmt, new RDTextureView(), data);
    }
}

/// <summary>
/// Loads <c>assets/materials/ground_cover/foliage_atlas_{albedo,normal,ormt}.png</c>,
/// slices the 4x2 grid into 8 individual <c>256x512</c> array layers, generates mipmaps with
/// Castano alpha-coverage preservation on higher mips, and compresses into <c>Dxt5</c>/<c>RgtcRg</c> (BC3/BC5)
/// ready for Vulkan <c>RenderingDevice</c> <c>Type2DArray</c> upload.
/// </summary>
public static class GroundCoverAtlasLibrary
{
    private static readonly object Gate = new();
    private static GroundCoverAtlasGpuData? _cached;
    private static Task<GroundCoverAtlasGpuData>? _warmTask;

    public static bool IsWarmed => Volatile.Read(ref _cached) is not null;

    /// <summary>
    /// Starts decoding, alpha-coverage mip rescaling, and optional S3TC/BC5 compression
    /// on a background worker during <c>Main._Ready()</c> so Frame 1's Vulkan render callback
    /// hits a warm CPU buffer cache. Caller MUST capture <paramref name="canCompressBc"/> from
    /// <c>OS.HasFeature("editor")</c> on the main thread before invoking.
    /// </summary>
    public static void StartWarmInBackground(bool canCompressBc)
    {
        if (Volatile.Read(ref _cached) is not null)
        {
            return;
        }

        string? dir;
        try
        {
            dir = LocateAtlasDirectory();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"GroundCoverAtlasLibrary: failed to locate botanical atlas ({ex.Message}); using 4x4 fallback array.");
            var fb = CreateFallbackData();
            lock (Gate)
            {
                _cached ??= fb;
            }
            return;
        }

        lock (Gate)
        {
            if (_cached is not null || _warmTask is not null)
            {
                return;
            }
            _warmTask = Task.Run(() =>
            {
                GroundCoverAtlasGpuData loaded;
                try
                {
                    loaded = LoadFromDirectory(dir, canCompressBc);
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"GroundCoverAtlasLibrary: failed to load botanical atlas ({ex.Message}); using 4x4 fallback array.");
                    loaded = CreateFallbackData();
                }
                lock (Gate)
                {
                    _cached ??= loaded;
                    return _cached;
                }
            });
        }
    }

    public static GroundCoverAtlasGpuData WaitWarmComplete() => LoadOrFallback();

    public static string LocateAtlasDirectory()
    {
        ClientAssets.EnsureAssetsRootRegistered();
        string rel = Path.Combine("materials", "ground_cover");
        return AssetPathResolver.LocateSubdirectory(
            rel,
            dir => File.Exists(Path.Combine(dir, "foliage_atlas_albedo.png"))
                && File.Exists(Path.Combine(dir, "foliage_atlas_normal.png"))
                && File.Exists(Path.Combine(dir, "foliage_atlas_ormt.png")),
            "containing 'materials/ground_cover/foliage_atlas_{albedo,normal,ormt}.png'");
    }

    public static GroundCoverAtlasGpuData LoadOrFallback()
    {
        var existing = Volatile.Read(ref _cached);
        if (existing is not null)
        {
            return existing;
        }

        Task<GroundCoverAtlasGpuData>? warmTask;
        lock (Gate)
        {
            if (_cached is not null)
            {
                return _cached;
            }
            warmTask = _warmTask;
        }

        if (warmTask is not null)
        {
            GroundCoverAtlasGpuData warmed = warmTask.GetAwaiter().GetResult();
            lock (Gate)
            {
                _cached ??= warmed;
                return _cached;
            }
        }

        GroundCoverAtlasGpuData loaded;
        try
        {
            bool canCompressBc = OS.HasFeature("editor");
            string dir = LocateAtlasDirectory();
            loaded = LoadFromDirectory(dir, canCompressBc);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"GroundCoverAtlasLibrary: failed to load botanical atlas ({ex.Message}); using 4x4 fallback array.");
            loaded = CreateFallbackData();
        }

        lock (Gate)
        {
            _cached ??= loaded;
            return _cached;
        }
    }

    public static GroundCoverAtlasGpuData LoadFromDirectory(string dir) =>
        LoadFromDirectory(dir, OS.HasFeature("editor"));

    public static GroundCoverAtlasGpuData LoadFromDirectory(string dir, bool canCompressBc)
    {
        string manifestPath = Path.Combine(dir, "manifest.json");
        GroundCoverAtlasManifest manifest = File.Exists(manifestPath)
            ? GroundCoverLayout.ParseAtlasManifestJson(File.ReadAllText(manifestPath))
            : new GroundCoverAtlasManifest
            {
                Version = 1,
                SheetWidth = GroundCoverLayout.AtlasCols * GroundCoverLayout.AtlasTileWidth,
                SheetHeight = GroundCoverLayout.AtlasRows * GroundCoverLayout.AtlasTileHeight,
                Cols = GroundCoverLayout.AtlasCols,
                Rows = GroundCoverLayout.AtlasRows,
                TileWidth = GroundCoverLayout.AtlasTileWidth,
                TileHeight = GroundCoverLayout.AtlasTileHeight,
                LayerCount = GroundCoverLayout.AtlasLayerCount,
                AlphaCutoff = GroundCoverLayout.AtlasDefaultAlphaCutoff
            };

        using Image albedoSheet = LoadImageOrThrow(Path.Combine(dir, manifest.Files.Albedo), manifest.SheetWidth, manifest.SheetHeight);
        using Image normalSheet = LoadImageOrThrow(Path.Combine(dir, manifest.Files.Normal), manifest.SheetWidth, manifest.SheetHeight);
        using Image ormtSheet = LoadImageOrThrow(Path.Combine(dir, manifest.Files.Ormt), manifest.SheetWidth, manifest.SheetHeight);

        if (albedoSheet.GetFormat() != Image.Format.Rgba8)
        {
            albedoSheet.Convert(Image.Format.Rgba8);
        }
        if (normalSheet.GetFormat() != Image.Format.Rgba8)
        {
            normalSheet.Convert(Image.Format.Rgba8);
        }
        if (ormtSheet.GetFormat() != Image.Format.Rgba8)
        {
            ormtSheet.Convert(Image.Format.Rgba8);
        }

        int layerCount = manifest.LayerCount;
        var albedoLayers = new byte[layerCount][];
        var normalLayers = new byte[layerCount][];
        var ormtLayers = new byte[layerCount][];

        RenderingDevice.DataFormat albFmt = RenderingDevice.DataFormat.Bc3SrgbBlock;
        RenderingDevice.DataFormat normFmt = RenderingDevice.DataFormat.Bc5UnormBlock;
        RenderingDevice.DataFormat ormtFmt = RenderingDevice.DataFormat.Bc3UnormBlock;
        int mipLevels = 1;

        for (int row = 0; row < manifest.Rows; row++)
        {
            for (int col = 0; col < manifest.Cols; col++)
            {
                int layer = row * manifest.Cols + col;
                var rect = new Rect2I(col * manifest.TileWidth, row * manifest.TileHeight, manifest.TileWidth, manifest.TileHeight);

                // 1. Albedo + Alpha (Castano mip-coverage preserving -> Dxt5 / BC3 sRGB in editor, RGBA8 in export)
                using Image albTile = albedoSheet.GetRegion(rect);
                albTile.GenerateMipmaps(renormalize: false);
                int tileMips = albTile.GetMipmapCount() + 1;
                byte[] albMipBytes = albTile.GetData();
                if (GroundCoverLayout.RescaleRgba8MipChainAlphaCoverage(albMipBytes, manifest.TileWidth, manifest.TileHeight, tileMips, manifest.AlphaCutoff))
                {
                    albTile.SetData(manifest.TileWidth, manifest.TileHeight, useMipmaps: true, Image.Format.Rgba8, albMipBytes);
                }
                if (canCompressBc)
                {
                    albTile.Compress(Image.CompressMode.S3Tc);
                }
                albFmt = MapRdFormat(albTile.GetFormat(), isSrgb: true);
                albedoLayers[layer] = albTile.GetData();
                mipLevels = tileMips;

                // 2. Normal (renormalized mips -> RgtcRg / BC5 in editor, RGBA8 in export)
                using Image normTile = normalSheet.GetRegion(rect);
                normTile.GenerateMipmaps(renormalize: true);
                if (canCompressBc)
                {
                    normTile.Compress(Image.CompressMode.S3Tc, Image.CompressSource.Normal);
                }
                normFmt = MapRdFormat(normTile.GetFormat(), isSrgb: false);
                normalLayers[layer] = normTile.GetData();

                // 3. ORMT (linear mips -> Dxt5 / BC3 unorm in editor, RGBA8 in export)
                using Image ormtTile = ormtSheet.GetRegion(rect);
                ormtTile.GenerateMipmaps(renormalize: false);
                if (canCompressBc)
                {
                    ormtTile.Compress(Image.CompressMode.S3Tc);
                }
                ormtFmt = MapRdFormat(ormtTile.GetFormat(), isSrgb: false);
                ormtLayers[layer] = ormtTile.GetData();
            }
        }

        return new GroundCoverAtlasGpuData
        {
            Width = manifest.TileWidth,
            Height = manifest.TileHeight,
            LayerCount = layerCount,
            Mipmaps = mipLevels,
            AlbedoFormat = albFmt,
            NormalFormat = normFmt,
            OrmtFormat = ormtFmt,
            AlbedoLayers = albedoLayers,
            NormalLayers = normalLayers,
            OrmtLayers = ormtLayers,
            IsFallback = false
        };
    }

    private static Image LoadImageOrThrow(string fullPath, int expectedW, int expectedH)
    {
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Missing GroundCover atlas sheet '{fullPath}'.", fullPath);
        }
        byte[] bytes = File.ReadAllBytes(fullPath);
        var img = new Image();
        Error err = img.LoadPngFromBuffer(bytes);
        if (err != Error.Ok)
        {
            img.Dispose();
            throw new InvalidDataException($"Failed to decode GroundCover atlas PNG '{fullPath}': {err}");
        }
        if (img.GetWidth() != expectedW || img.GetHeight() != expectedH)
        {
            int w = img.GetWidth();
            int h = img.GetHeight();
            img.Dispose();
            throw new InvalidDataException($"GroundCover atlas PNG '{fullPath}' has size {w}x{h}; expected {expectedW}x{expectedH}.");
        }
        return img;
    }

    private static RenderingDevice.DataFormat MapRdFormat(Image.Format fmt, bool isSrgb)
    {
        return fmt switch
        {
            Image.Format.Dxt5 => isSrgb ? RenderingDevice.DataFormat.Bc3SrgbBlock : RenderingDevice.DataFormat.Bc3UnormBlock,
            Image.Format.Dxt1 => isSrgb ? RenderingDevice.DataFormat.Bc1RgbSrgbBlock : RenderingDevice.DataFormat.Bc1RgbUnormBlock,
            Image.Format.RgtcRg => RenderingDevice.DataFormat.Bc5UnormBlock,
            Image.Format.Rgba8 => isSrgb ? RenderingDevice.DataFormat.R8G8B8A8Srgb : RenderingDevice.DataFormat.R8G8B8A8Unorm,
            _ => throw new NotSupportedException($"Unsupported GroundCover atlas compressed image format '{fmt}'.")
        };
    }

    private static GroundCoverAtlasGpuData CreateFallbackData()
    {
        const int w = 4;
        const int h = 4;
        var albLayers = new byte[GroundCoverLayout.AtlasLayerCount][];
        var normLayers = new byte[GroundCoverLayout.AtlasLayerCount][];
        var ormtLayers = new byte[GroundCoverLayout.AtlasLayerCount][];
        for (int l = 0; l < GroundCoverLayout.AtlasLayerCount; l++)
        {
            albLayers[l] = new byte[w * h * 4];
            normLayers[l] = new byte[w * h * 4];
            ormtLayers[l] = new byte[w * h * 4];
            for (int p = 0; p < w * h; p++)
            {
                albLayers[l][p * 4 + 0] = 115;
                albLayers[l][p * 4 + 1] = 160;
                albLayers[l][p * 4 + 2] = 70;
                albLayers[l][p * 4 + 3] = 255;

                normLayers[l][p * 4 + 0] = 128;
                normLayers[l][p * 4 + 1] = 128;
                normLayers[l][p * 4 + 2] = 255;
                normLayers[l][p * 4 + 3] = 255;

                ormtLayers[l][p * 4 + 0] = 220;
                ormtLayers[l][p * 4 + 1] = 160;
                ormtLayers[l][p * 4 + 2] = 255;
                ormtLayers[l][p * 4 + 3] = 180;
            }
        }

        return new GroundCoverAtlasGpuData
        {
            Width = w,
            Height = h,
            LayerCount = GroundCoverLayout.AtlasLayerCount,
            Mipmaps = 1,
            AlbedoFormat = RenderingDevice.DataFormat.R8G8B8A8Srgb,
            NormalFormat = RenderingDevice.DataFormat.R8G8B8A8Unorm,
            OrmtFormat = RenderingDevice.DataFormat.R8G8B8A8Unorm,
            AlbedoLayers = albLayers,
            NormalLayers = normLayers,
            OrmtLayers = ormtLayers,
            IsFallback = true
        };
    }
}
