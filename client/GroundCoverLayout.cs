using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustToDust.Client;

/// <summary>
/// Parsed metadata for <c>assets/materials/ground_cover/manifest.json</c>.
/// Pure C# (no Godot runtime dependency) shared between <c>GroundCoverAtlasLibrary</c> and <c>RustToDust.Tests</c>.
/// </summary>
public sealed class GroundCoverAtlasManifest
{
    [JsonPropertyName("version")]
    public int Version { get; init; }

    [JsonPropertyName("sheetWidth")]
    public int SheetWidth { get; init; }

    [JsonPropertyName("sheetHeight")]
    public int SheetHeight { get; init; }

    [JsonPropertyName("cols")]
    public int Cols { get; init; }

    [JsonPropertyName("rows")]
    public int Rows { get; init; }

    [JsonPropertyName("tileWidth")]
    public int TileWidth { get; init; }

    [JsonPropertyName("tileHeight")]
    public int TileHeight { get; init; }

    [JsonPropertyName("layerCount")]
    public int LayerCount { get; init; }

    [JsonPropertyName("alphaCutoff")]
    public float AlphaCutoff { get; init; } = 0.44f;

    [JsonPropertyName("files")]
    public GroundCoverAtlasFiles Files { get; init; } = new();
}

public sealed class GroundCoverAtlasFiles
{
    [JsonPropertyName("albedo")]
    public string Albedo { get; init; } = "foliage_atlas_albedo.png";

    [JsonPropertyName("normal")]
    public string Normal { get; init; } = "foliage_atlas_normal.png";

    [JsonPropertyName("ormt")]
    public string Ormt { get; init; } = "foliage_atlas_ormt.png";
}

/// <summary>
/// Pure-C# layout constants, indirect draw command descriptors, and mesh/SSBO partition math
/// shared between <c>GroundCoverCompositorEffect</c> and <c>RustToDust.Tests</c>.
/// </summary>
public static class GroundCoverLayout
{
    public const string CullShaderPath = "res://shaders/ground_cover_cull.glsl";
    public const string IndirectVertexShaderPath = "res://shaders/ground_cover_indirect_vert.glsl";
    public const string IndirectFragmentShaderPath = "res://shaders/ground_cover_indirect_frag.glsl";

    public const int MaxVisibleInstances = 221_184; // 216k (128k opaque steppe grass/weeds + 80k shrubs + 8k scree rocks)
    public const int Cmd0FirstInstance = 0;
    public const int Cmd0MaxInstances = 131_072;    // 128k (Ring 1 opaque Valais steppe grass/weed/floral tufts)
    public const int Cmd1FirstInstance = 131_072;
    public const int Cmd1MaxInstances = 81_920;     // 80k (Ring 2 shrubs/scrub/vineyard; Ring 3 retired when .clod foliage active)
    public const int Cmd2FirstInstance = 212_992;
    public const int Cmd2MaxInstances = 8_192;      // 8k (Ring 1 close 3D angular scree rocks)

    // Cmd 0: 5 opaque 3-segment curved tapered grass/weed blades per tuft (7 verts, 5 tris = 15 indices per blade)
    public const int Cmd0BladesPerTuft = 5;
    public const int Cmd0VertexOffset = 0;
    public const int Cmd0VertexCount = 35;
    public const int Cmd0FirstIndex = 0;
    public const int Cmd0IndexCount = 75;

    public const int Cmd1VertexOffset = 35;
    public const int Cmd1VertexCount = 20;
    public const int Cmd1FirstIndex = 75;
    public const int Cmd1IndexCount = 30;

    public const int Cmd2VertexOffset = 55;
    public const int Cmd2VertexCount = 8;
    public const int Cmd2FirstIndex = 105;
    public const int Cmd2IndexCount = 36;

    public const int TotalVertexCount = Cmd0VertexCount + Cmd1VertexCount + Cmd2VertexCount; // 63
    public const int TotalIndexCount = Cmd0IndexCount + Cmd1IndexCount + Cmd2IndexCount;    // 141

    public const int VertexStrideBytes = 40;
    public const int InstanceStrideBytes = 32;
    public const int IndirectCommandStrideBytes = 20;
    public const int IndirectCommandCount = 3;
    public const int IndirectBufferBytes = IndirectCommandStrideBytes * IndirectCommandCount; // 60
    public const int FrameUboBytes = 464;
    public const int CullPushConstantBytes = 48;
    public const int DeltaNeighborhoodCount = 4;

    // Ring grid parameters (meters) — Ring 1 tightened to 0.60m for dense continuous opaque Valais steppe turf
    public const float Ring1SpacingMeters = 0.60f;
    public const float Ring1MaxRadiusMeters = 185.0f;
    public const float Ring2SpacingMeters = 2.20f;
    public const float Ring2MaxRadiusMeters = 600.0f;
    public const float Ring3SpacingMeters = 5.50f;
    public const float Ring3MinRadiusMeters = 540.0f;
    public const float Ring3MaxRadiusMeters = 1350.0f;

    // Valais dry inner-alpine steppe prevalence thresholds (mirrored in ground_cover_cull.glsl):
    // 80-85% coarse steppe fescue/brome grass, 12-16% shaggy weeds/dry seed stalks, <= 1-2% localized faint floral specks.
    public const float FloraPatchThreshold = 0.68f;
    public const float FloraInPatchChance = 0.10f;
    public const float ShaggyWeedBaseThreshold = 0.145f;
    public const float ShaggyWeedVergeBonus = 0.030f;

    public enum ValaisSteppeSpecies
    {
        DrySteppeGrass = 0,
        ShaggyWeedStalk = 1,
        FaintFloralSpeck = 2
    }

    public static ValaisSteppeSpecies ClassifyValaisSteppeSpecies(float speciesRnd, float floraPatch, bool isRoadOrRockyVerge)
    {
        if (floraPatch > FloraPatchThreshold && speciesRnd < FloraInPatchChance)
        {
            return ValaisSteppeSpecies.FaintFloralSpeck;
        }
        float weedThresh = ShaggyWeedBaseThreshold + (isRoadOrRockyVerge ? ShaggyWeedVergeBonus : 0f);
        if (speciesRnd < weedThresh)
        {
            return ValaisSteppeSpecies.ShaggyWeedStalk;
        }
        return ValaisSteppeSpecies.DrySteppeGrass;
    }

    /// <summary>
    /// Identifies curated Sion prop materials representing botanical tree canopies, hedges, ivy,
    /// shrubs, or ornamental grass (excluding bark, stone, concrete, metal, glass, shutters, cars,
    /// lanterns, benches, and gilded <c>gold_leaf</c>) so they can be tamed to the dark, desaturated,
    /// matte Valais PBR palette matching <c>.clod</c> foliage.
    /// </summary>
    public static bool IsCuratedFoliageMaterial(string? materialName)
    {
        if (string.IsNullOrWhiteSpace(materialName))
        {
            return false;
        }
        if (materialName.Contains("gold_leaf", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("bark", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("soil", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("stone", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("concrete", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("iron", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("metal", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("glass", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("water", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("shutter", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("copper", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("kiosk", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("signal", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("lamp", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("led", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("screen", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("book", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("bottle", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("fence", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("windscreen", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("thermos", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("bike", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("sign", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("awning", StringComparison.OrdinalIgnoreCase) ||
            materialName.Contains("canopy", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return materialName.Contains("foliage", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("leaf", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("leaves", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("hedge", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("boxwood", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("ivy", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("sedge", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("grass", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("deodarcedar", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("weepingbirch", StringComparison.OrdinalIgnoreCase) ||
               materialName.Contains("shrub", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Desaturates and calibrates linear RGB foliage albedo into the sunlit Valais matte linear target
    /// (<c>~0.055..0.118</c> linear for untextured factors, or a <c>~0.50</c> desaturated linear
    /// multiplier for embedded sRGB leaf textures) so curated boulevard/park prop trees blend
    /// seamlessly with <c>.clod</c> Valais trees.
    /// </summary>
    public static (float R, float G, float B) TameValaisFoliageLinearColor(
        float lr,
        float lg,
        float lb,
        bool hasEmbeddedAlbedoTexture)
    {
        lr = Math.Clamp(lr, 0f, 1f);
        lg = Math.Clamp(lg, 0f, 1f);
        lb = Math.Clamp(lb, 0f, 1f);

        if (hasEmbeddedAlbedoTexture)
        {
            return (lr * 0.62f, lg * 0.56f, lb * 0.50f);
        }

        float lum = lr * 0.2126f + lg * 0.7152f + lb * 0.0722f;
        float dr = lr + (lum - lr) * 0.44f;
        float dg = (lg + (lum - lg) * 0.44f) * 0.93f;
        float db = (lb + (lum - lb) * 0.44f) * 0.86f;

        float dLum = dr * 0.2126f + dg * 0.7152f + db * 0.0722f;
        if (dLum > 1e-4f)
        {
            float targetLum = 0.064f + 0.066f * (dLum / (dLum + 0.10f));
            float scale = targetLum / dLum;
            dr *= scale;
            dg *= scale;
            db *= scale;
        }
        else
        {
            dr = 0.066f;
            dg = 0.086f;
            db = 0.046f;
        }

        return (Math.Clamp(dr, 0.038f, 0.135f), Math.Clamp(dg, 0.048f, 0.145f), Math.Clamp(db, 0.026f, 0.096f));
    }

    public const float MaxWindAmplitudeMeters = 0.12f;

    // 8-layer botanical atlas contract (4x2 grid of 256x512 cells inside 1024x1024 PNGs)
    public const int AtlasLayerCount = 8;
    public const int AtlasCols = 4;
    public const int AtlasRows = 2;
    public const int AtlasTileWidth = 256;
    public const int AtlasTileHeight = 512;
    public const float AtlasDefaultAlphaCutoff = 0.44f;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct IndirectIndexedCommand
    {
        public uint IndexCount;
        public uint InstanceCount;
        public uint FirstIndex;
        public int VertexOffset;
        public uint FirstInstance;
    }

    public static IndirectIndexedCommand CreateCmd0Template() => new()
    {
        IndexCount = Cmd0IndexCount,
        InstanceCount = 0u,
        FirstIndex = Cmd0FirstIndex,
        VertexOffset = Cmd0VertexOffset,
        FirstInstance = Cmd0FirstInstance
    };

    public static IndirectIndexedCommand CreateCmd1Template() => new()
    {
        IndexCount = Cmd1IndexCount,
        InstanceCount = 0u,
        FirstIndex = Cmd1FirstIndex,
        VertexOffset = Cmd1VertexOffset,
        FirstInstance = Cmd1FirstInstance
    };

    public static IndirectIndexedCommand CreateCmd2Template() => new()
    {
        IndexCount = Cmd2IndexCount,
        InstanceCount = 0u,
        FirstIndex = Cmd2FirstIndex,
        VertexOffset = Cmd2VertexOffset,
        FirstInstance = Cmd2FirstInstance
    };

    public static byte[] BuildInitialIndirectBufferBytes()
    {
        byte[] bytes = new byte[IndirectBufferBytes];
        IndirectIndexedCommand cmd0 = CreateCmd0Template();
        IndirectIndexedCommand cmd1 = CreateCmd1Template();
        IndirectIndexedCommand cmd2 = CreateCmd2Template();
        MemoryMarshal.Write(bytes.AsSpan(0, IndirectCommandStrideBytes), in cmd0);
        MemoryMarshal.Write(bytes.AsSpan(IndirectCommandStrideBytes, IndirectCommandStrideBytes), in cmd1);
        MemoryMarshal.Write(bytes.AsSpan(IndirectCommandStrideBytes * 2, IndirectCommandStrideBytes), in cmd2);
        return bytes;
    }

    public static int ComputeGridHalfCells(float maxRadiusMeters, float spacingMeters)
    {
        return (int)MathF.Ceiling(maxRadiusMeters / MathF.Max(0.1f, spacingMeters)) + 1;
    }

    /// <summary>
    /// Resolves terrain surface elevation and crater offset from base DEM height and an optional
    /// baked <c>delta_height_tex.r</c> sample.
    /// On Sion (<paramref name="isSion"/> == true), <paramref name="deltaSample"/> is additive.
    /// On Desert (<paramref name="isSion"/> == false), <c>terrain_tile_bake.glsl</c> writes full absolute
    /// height into <c>delta_height_tex.r</c>, so <paramref name="deltaSample"/> replaces <paramref name="baseH"/>
    /// and <paramref name="craterDelta"/> is <c>deltaSample - baseH</c>.
    /// </summary>
    public static float ResolveSurfaceHeight(
        bool isSion,
        float baseH,
        bool hasDelta,
        float deltaSample,
        out float craterDelta)
    {
        if (!hasDelta)
        {
            craterDelta = 0f;
            return baseH;
        }
        if (isSion)
        {
            craterDelta = deltaSample;
            return baseH + deltaSample;
        }
        craterDelta = deltaSample - baseH;
        return deltaSample;
    }

    /// <summary>
    /// Computes the top-left tile index <c>(tx0, tz0)</c> of the 2x2 delta-tile neighborhood
    /// centered around <paramref name="camX"/>, <paramref name="camZ"/> so Ring 1 (&lt;= 185m)
    /// stays covered across 192m tile boundaries.
    /// </summary>
    public static void ComputeDeltaNeighborhoodOrigin(
        float camX,
        float camZ,
        float arenaHalfExtent,
        float tileSize,
        int tileGridCount,
        out int tx0,
        out int tz0)
    {
        if (tileGridCount <= 1 || tileSize <= 0.01f)
        {
            tx0 = 0;
            tz0 = 0;
            return;
        }
        int maxOrigin = Math.Max(0, tileGridCount - 2);
        tx0 = Math.Clamp((int)MathF.Floor((camX + arenaHalfExtent) / tileSize - 0.5f), 0, maxOrigin);
        tz0 = Math.Clamp((int)MathF.Floor((camZ + arenaHalfExtent) / tileSize - 0.5f), 0, maxOrigin);
    }

    /// <summary>
    /// Returns per-quality-tier GroundCover density keep multiplier and Ring 1/2/3 outer radii
    /// matching <c>GraphicsSettings.TerrainQuality</c> (<c>0 = Medium</c>, <c>1 = High</c>, <c>2 = Ultra</c>).
    /// </summary>
    public static (float DensityKeep, float Ring1MaxM, float Ring2MaxM, float Ring3MaxM) GetTierRingParams(int qualityTier)
    {
        return Math.Clamp(qualityTier, 0, 2) switch
        {
            0 => (0.65f, 135f, 480f, 1150f),
            2 => (1.20f, 210f, 720f, 1450f),
            _ => (1.00f, 185f, 600f, 1350f),
        };
    }

    /// <summary>
    /// Parses and validates <c>assets/materials/ground_cover/manifest.json</c>.
    /// </summary>
    public static GroundCoverAtlasManifest ParseAtlasManifestJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("GroundCover atlas manifest JSON is empty.");
        }

        var manifest = JsonSerializer.Deserialize<GroundCoverAtlasManifest>(json)
            ?? throw new InvalidDataException("Failed to deserialize GroundCover atlas manifest JSON.");

        if (manifest.Version != 1)
        {
            throw new InvalidDataException($"Unsupported GroundCover atlas manifest version {manifest.Version}; expected 1.");
        }
        if (manifest.LayerCount != AtlasLayerCount || manifest.Cols != AtlasCols || manifest.Rows != AtlasRows)
        {
            throw new InvalidDataException(
                $"Invalid GroundCover atlas grid {manifest.Cols}x{manifest.Rows} ({manifest.LayerCount} layers); expected {AtlasCols}x{AtlasRows} ({AtlasLayerCount}).");
        }
        if (manifest.TileWidth != AtlasTileWidth || manifest.TileHeight != AtlasTileHeight)
        {
            throw new InvalidDataException(
                $"Invalid GroundCover atlas tile size {manifest.TileWidth}x{manifest.TileHeight}; expected {AtlasTileWidth}x{AtlasTileHeight}.");
        }
        if (manifest.SheetWidth != manifest.Cols * manifest.TileWidth || manifest.SheetHeight != manifest.Rows * manifest.TileHeight)
        {
            throw new InvalidDataException(
                $"GroundCover atlas sheet size {manifest.SheetWidth}x{manifest.SheetHeight} does not match grid {manifest.Cols}x{manifest.Rows} of {manifest.TileWidth}x{manifest.TileHeight}.");
        }
        return manifest;
    }

    /// <summary>
    /// Castano (2010) mipmap alpha-coverage preservation on raw <c>RGBA8</c> mipmap chain bytes:
    /// scales alpha in mips <c>&gt;= 1</c> so the fraction of texels passing <paramref name="alphaCutoff"/>
    /// matches mip 0 coverage, preventing grass blades &amp; shrub twigs from thinning out at 25..150 m.
    /// </summary>
    public static bool RescaleRgba8MipChainAlphaCoverage(
        byte[] mipBytes,
        int baseWidth,
        int baseHeight,
        int mipLevels,
        float alphaCutoff = AtlasDefaultAlphaCutoff)
    {
        if (mipLevels <= 1 || baseWidth <= 0 || baseHeight <= 0)
        {
            return false;
        }

        int expectedLen = 0;
        for (int m = 0; m < mipLevels; m++)
        {
            int mw = Math.Max(1, baseWidth >> m);
            int mh = Math.Max(1, baseHeight >> m);
            expectedLen += mw * mh * 4;
        }
        if (mipBytes.Length != expectedLen)
        {
            return false;
        }

        byte cutoffByte = (byte)Math.Clamp((int)MathF.Round(alphaCutoff * 255f), 1, 254);
        int mip0Pixels = baseWidth * baseHeight;
        int mip0Pass = 0;
        for (int i = 0; i < mip0Pixels; i++)
        {
            if (mipBytes[i * 4 + 3] >= cutoffByte)
            {
                mip0Pass++;
            }
        }
        float targetCoverage = mip0Pass / (float)Math.Max(1, mip0Pixels);
        if (targetCoverage <= 0.001f || targetCoverage >= 0.999f)
        {
            return false;
        }

        int offset = mip0Pixels * 4;
        for (int m = 1; m < mipLevels; m++)
        {
            int mw = Math.Max(1, baseWidth >> m);
            int mh = Math.Max(1, baseHeight >> m);
            int count = mw * mh;

            float lo = 0.75f;
            float hi = 4.0f;
            float bestScale = 1.0f;
            for (int iter = 0; iter < 10; iter++)
            {
                float mid = 0.5f * (lo + hi);
                int pass = 0;
                for (int i = 0; i < count; i++)
                {
                    float a = mipBytes[offset + i * 4 + 3] * mid;
                    if (a >= cutoffByte)
                    {
                        pass++;
                    }
                }
                float cov = pass / (float)count;
                bestScale = mid;
                if (cov < targetCoverage)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }

            if (MathF.Abs(bestScale - 1.0f) > 0.01f)
            {
                for (int i = 0; i < count; i++)
                {
                    int idx = offset + i * 4 + 3;
                    int scaled = (int)MathF.Round(mipBytes[idx] * bestScale);
                    mipBytes[idx] = (byte)Math.Clamp(scaled, 0, 255);
                }
            }

            offset += count * 4;
        }

        return true;
    }

    public static bool ValidateNonOverlappingLayout()
    {
        return ValidateNonOverlappingLayout(
            Cmd0FirstInstance,
            Cmd0MaxInstances,
            Cmd1FirstInstance,
            Cmd1MaxInstances,
            Cmd2FirstInstance,
            Cmd2MaxInstances,
            MaxVisibleInstances,
            Cmd0FirstIndex,
            Cmd0IndexCount,
            Cmd1FirstIndex,
            Cmd1IndexCount,
            Cmd2FirstIndex,
            Cmd2IndexCount,
            TotalIndexCount,
            Cmd0VertexOffset,
            Cmd0VertexCount,
            Cmd1VertexOffset,
            Cmd1VertexCount,
            Cmd2VertexOffset,
            Cmd2VertexCount,
            TotalVertexCount);
    }

    public static bool ValidateNonOverlappingLayout(
        int cmd0FirstInst,
        int cmd0MaxInst,
        int cmd1FirstInst,
        int cmd1MaxInst,
        int cmd2FirstInst,
        int cmd2MaxInst,
        int maxVisibleInst,
        int cmd0FirstIdx,
        int cmd0IdxCount,
        int cmd1FirstIdx,
        int cmd1IdxCount,
        int cmd2FirstIdx,
        int cmd2IdxCount,
        int totalIdxCount,
        int cmd0VtxOff,
        int cmd0VtxCount,
        int cmd1VtxOff,
        int cmd1VtxCount,
        int cmd2VtxOff,
        int cmd2VtxCount,
        int totalVtxCount)
    {
        return cmd0FirstInst >= 0
            && cmd0MaxInst > 0
            && cmd1FirstInst >= 0
            && cmd1MaxInst > 0
            && cmd2FirstInst >= 0
            && cmd2MaxInst > 0
            && cmd0FirstInst + cmd0MaxInst <= cmd1FirstInst
            && cmd1FirstInst + cmd1MaxInst <= cmd2FirstInst
            && cmd2FirstInst + cmd2MaxInst <= maxVisibleInst
            && cmd0FirstIdx + cmd0IdxCount <= cmd1FirstIdx
            && cmd1FirstIdx + cmd1IdxCount <= cmd2FirstIdx
            && cmd2FirstIdx + cmd2IdxCount <= totalIdxCount
            && cmd0VtxOff + cmd0VtxCount <= cmd1VtxOff
            && cmd1VtxOff + cmd1VtxCount <= cmd2VtxOff
            && cmd2VtxOff + cmd2VtxCount <= totalVtxCount;
    }
}
