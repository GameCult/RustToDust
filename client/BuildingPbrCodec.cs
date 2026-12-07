using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustToDust.Client;

public sealed class BuildingPbrLayerFiles
{
    [JsonPropertyName("albedo")]
    public string Albedo { get; init; } = "";

    [JsonPropertyName("normal")]
    public string Normal { get; init; } = "";

    [JsonPropertyName("ormh")]
    public string Ormh { get; init; } = "";
}

public sealed class BuildingPbrLayerManifest
{
    [JsonPropertyName("index")]
    public int Index { get; init; }

    [JsonPropertyName("slug")]
    public string Slug { get; init; } = "";

    [JsonPropertyName("worldScaleM")]
    public float WorldScaleM { get; init; } = 2.6f;

    [JsonPropertyName("meanLinearRgb")]
    public float[] MeanLinearRgb { get; init; } = Array.Empty<float>();

    [JsonPropertyName("files")]
    public BuildingPbrLayerFiles Files { get; init; } = new();
}

public sealed class BuildingPbrManifest
{
    [JsonPropertyName("version")]
    public int Version { get; init; }

    [JsonPropertyName("resolution")]
    public int Resolution { get; init; }

    [JsonPropertyName("layers")]
    public List<BuildingPbrLayerManifest> Layers { get; init; } = new();
}

/// <summary>
/// Pure-.NET (zero Godot dependencies) codec for Building PBR <c>manifest.json</c>,
/// compiled directly into both <c>RustToDust.Client</c> and <c>RustToDust.Tests</c>.
/// </summary>
public static class BuildingPbrCodec
{
    public const int ExpectedLayerCount = 10;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static BuildingPbrManifest ParseManifestJson(string json)
    {
        var manifest = JsonSerializer.Deserialize<BuildingPbrManifest>(json, ManifestJsonOptions)
            ?? throw new InvalidDataException("Building PBR manifest.json deserialized to null.");
        if (manifest.Version != 1)
        {
            throw new InvalidDataException($"Unsupported building PBR manifest version {manifest.Version}; expected 1.");
        }
        if (manifest.Resolution < 64 || (manifest.Resolution & (manifest.Resolution - 1)) != 0)
        {
            throw new InvalidDataException($"Invalid building PBR resolution {manifest.Resolution}; expected power-of-two >= 64.");
        }
        if (manifest.Layers.Count != ExpectedLayerCount)
        {
            throw new InvalidDataException(
                $"Expected {ExpectedLayerCount} building PBR layers in manifest.json, got {manifest.Layers.Count}.");
        }
        for (int i = 0; i < ExpectedLayerCount; i++)
        {
            var layer = manifest.Layers[i];
            if (layer.Index != i)
            {
                throw new InvalidDataException($"Building PBR layer {i} has mismatched index {layer.Index}.");
            }
            if (string.IsNullOrWhiteSpace(layer.Slug))
            {
                throw new InvalidDataException($"Building PBR layer {i} is missing slug.");
            }
            if (!float.IsFinite(layer.WorldScaleM) || layer.WorldScaleM <= 0.1f)
            {
                throw new InvalidDataException($"Building PBR layer {i} ('{layer.Slug}') has invalid worldScaleM={layer.WorldScaleM}.");
            }
            if (layer.MeanLinearRgb.Length != 3)
            {
                throw new InvalidDataException($"Building PBR layer {i} ('{layer.Slug}') must specify 3 meanLinearRgb channels.");
            }
            for (int c = 0; c < 3; c++)
            {
                if (!float.IsFinite(layer.MeanLinearRgb[c]) || layer.MeanLinearRgb[c] < 0.002f || layer.MeanLinearRgb[c] > 0.99f)
                {
                    throw new InvalidDataException(
                        $"Building PBR layer {i} ('{layer.Slug}') has out-of-range meanLinearRgb[{c}]={layer.MeanLinearRgb[c]}.");
                }
            }
            if (string.IsNullOrWhiteSpace(layer.Files.Albedo)
                || string.IsNullOrWhiteSpace(layer.Files.Normal)
                || string.IsNullOrWhiteSpace(layer.Files.Ormh))
            {
                throw new InvalidDataException($"Building PBR layer {i} ('{layer.Slug}') is missing file entries.");
            }
        }
        return manifest;
    }
}
