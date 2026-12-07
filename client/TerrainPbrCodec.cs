using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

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
/// Pure-.NET (zero Godot dependencies) codec for Terrain PBR <c>manifest.json</c> and
/// Track C <c>RDLD</c> v1 LiDAR LEADR binary files, shared directly between
/// <c>RustToDust.Client</c> and <c>RustToDust.Tests</c>.
/// </summary>
public static class TerrainPbrCodec
{
    public const int ExpectedLayerCount = 8;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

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
        if (manifest.Layers.Count != ExpectedLayerCount)
        {
            throw new InvalidDataException(
                $"Expected {ExpectedLayerCount} terrain PBR layers in manifest.json, got {manifest.Layers.Count}.");
        }
        for (int i = 0; i < ExpectedLayerCount; i++)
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

        try
        {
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
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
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
}
