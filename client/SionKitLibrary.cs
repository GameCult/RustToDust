using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Process-wide cached <see cref="ArrayMesh"/> template library for the 35 Brokkr-authored
/// Sion modular architectural kit pieces (<c>5 kits x 7 roles</c>) plus expansion optional pieces.
/// Decoded directly via <see cref="SionKitGlbDecoder"/> with zero <c>GltfDocument</c> overhead.
/// </summary>
public sealed class SionKitAssets
{
    public SionKitAssets(
        ArrayMesh?[] meshes,
        ArrayMesh?[] lod1Meshes,
        int loadedCount,
        int lod1LoadedCount,
        double loadTimeMs,
        IReadOnlyDictionary<string, ArrayMesh>? optionalMeshes = null,
        IReadOnlyDictionary<string, ArrayMesh>? optionalLod1Meshes = null)
    {
        Meshes = meshes;
        Lod1Meshes = lod1Meshes;
        LoadedCount = loadedCount;
        Lod1LoadedCount = lod1LoadedCount;
        LoadTimeMs = loadTimeMs;
        OptionalMeshes = optionalMeshes;
        OptionalLod1Meshes = optionalLod1Meshes;
    }

    public ArrayMesh?[] Meshes { get; }
    public ArrayMesh?[] Lod1Meshes { get; }
    public IReadOnlyDictionary<string, ArrayMesh>? OptionalMeshes { get; }
    public IReadOnlyDictionary<string, ArrayMesh>? OptionalLod1Meshes { get; }
    public int LoadedCount { get; }
    public int Lod1LoadedCount { get; }
    public double LoadTimeMs { get; }

    public ArrayMesh? GetMesh(int slotIndex) =>
        (uint)slotIndex < (uint)Meshes.Length ? Meshes[slotIndex] : null;

    public ArrayMesh? GetLod1Mesh(int slotIndex)
    {
        if ((uint)slotIndex < (uint)Lod1Meshes.Length && Lod1Meshes[slotIndex] is { } lod1)
        {
            return lod1;
        }
        return GetMesh(slotIndex);
    }

    public ArrayMesh? GetOptionalMesh(string variantKey) =>
        OptionalMeshes is not null && OptionalMeshes.TryGetValue(variantKey, out var mesh) ? mesh : null;

    public ArrayMesh? GetOptionalLod1Mesh(string variantKey)
    {
        if (OptionalLod1Meshes is not null && OptionalLod1Meshes.TryGetValue(variantKey, out var lod1))
        {
            return lod1;
        }
        return GetOptionalMesh(variantKey);
    }
}

public static class SionKitLibrary
{
    private static readonly object Gate = new();
    private static SionKitAssets? _cached;

    public static string LocateKitsDirectory()
    {
        ClientAssets.EnsureAssetsRootRegistered();
        string rel = Path.Combine("kits", "sion");
        return AssetPathResolver.LocateSubdirectory(
            rel,
            dir => File.Exists(Path.Combine(dir, "oldtown_heritage", "oldtown_heritage_ground_shop.glb")),
            "containing 'kits/sion/oldtown_heritage/oldtown_heritage_ground_shop.glb'");
    }

    public static SionKitAssets? LoadOrNull()
    {
        lock (Gate)
        {
            if (_cached is not null)
            {
                return _cached;
            }
        }

        string kitsDir;
        try
        {
            kitsDir = LocateKitsDirectory();
        }
        catch (Exception ex)
        {
            GD.PushWarning($"SionKitLibrary: kits/sion directory unavailable ({ex.Message}); kit facades disabled.");
            return null;
        }

        long t0 = Stopwatch.GetTimestamp();
        var meshes = new ArrayMesh?[SionKitCatalog.TotalSlotCount];
        var lod1Meshes = new ArrayMesh?[SionKitCatalog.TotalSlotCount];
        var surfaceArrays = new Godot.Collections.Array();
        surfaceArrays.Resize((int)Mesh.ArrayType.Max);
        int loadedCount = 0;
        int lod1LoadedCount = 0;

        static ArrayMesh? DecodeToArrayMesh(string path, ConstructiveFacadeStyle style, Godot.Collections.Array arrays)
        {
            DecodedKitMesh decoded = SionKitGlbDecoder.DecodeFile(path, style);
            if (decoded.IsEmpty)
            {
                return null;
            }
            var mesh = new ArrayMesh();
            arrays[(int)Mesh.ArrayType.Vertex] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(decoded.Positions).ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(decoded.Normals).ToArray();
            arrays[(int)Mesh.ArrayType.TexUV] = MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(decoded.Uvs).ToArray();
            arrays[(int)Mesh.ArrayType.Color] = MemoryMarshal.Cast<System.Numerics.Vector4, Color>(decoded.ColorsRgba).ToArray();
            arrays[(int)Mesh.ArrayType.Index] = decoded.CwIndices;
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            for (int s = 0; s < arrays.Count; s++)
            {
                arrays[s] = default;
            }
            return mesh;
        }

        static string ResolveKitPath(string kitsRoot, string repoRelativePath)
        {
            const string prefix = "assets/kits/sion/";
            string sub = repoRelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? repoRelativePath.Substring(prefix.Length)
                : repoRelativePath;
            return Path.Combine(kitsRoot, sub.Replace('/', Path.DirectorySeparatorChar));
        }

        for (int slot = 0; slot < SionKitCatalog.TotalSlotCount; slot++)
        {
            SionKitCatalog.DecodeSlotIndex(slot, out var kit, out var role);
            var facadeStyle = SionKitCatalog.GetFacadeStyle(kit);
            string relPath = SionKitCatalog.GetRelativeGlbPath(kit, role);
            string fullPath = ResolveKitPath(kitsDir, relPath);
            if (!File.Exists(fullPath))
            {
                GD.PushWarning($"SionKitLibrary: missing kit GLB '{fullPath}'.");
                continue;
            }

            try
            {
                var mesh = DecodeToArrayMesh(fullPath, facadeStyle, surfaceArrays);
                if (mesh is null)
                {
                    continue;
                }
                meshes[slot] = mesh;
                loadedCount++;
            }
            catch (Exception ex)
            {
                GD.PushWarning($"SionKitLibrary: failed decoding '{fullPath}': {ex.Message}");
            }

            string lod1Path = fullPath[..^4] + "_lod1.glb";
            if (File.Exists(lod1Path))
            {
                try
                {
                    var lod1Mesh = DecodeToArrayMesh(lod1Path, facadeStyle, surfaceArrays);
                    if (lod1Mesh is not null)
                    {
                        lod1Meshes[slot] = lod1Mesh;
                        lod1LoadedCount++;
                    }
                }
                catch (Exception ex)
                {
                    GD.PushWarning($"SionKitLibrary: failed decoding LOD1 kit GLB '{lod1Path}': {ex.Message}");
                }
            }
            else
            {
                GD.PushWarning($"SionKitLibrary: missing LOD1 kit GLB '{lod1Path}'.");
            }
        }

        Dictionary<string, ArrayMesh>? optionalMeshes = null;
        Dictionary<string, ArrayMesh>? optionalLod1Meshes = null;
        int optLoaded = 0;
        int optLod1Loaded = 0;
        var optionalPieces = SionKitCatalog.OptionalPieces;
        for (int i = 0; i < optionalPieces.Count; i++)
        {
            var spec = optionalPieces[i];
            var facadeStyle = SionKitCatalog.GetFacadeStyle(spec.Kit);
            string optPath = ResolveKitPath(kitsDir, spec.RelativeGlbPath);
            if (!File.Exists(optPath))
            {
                GD.PushWarning($"SionKitLibrary: missing optional kit GLB '{optPath}'.");
                continue;
            }
            try
            {
                var optMesh = DecodeToArrayMesh(optPath, facadeStyle, surfaceArrays);
                if (optMesh is not null)
                {
                    optionalMeshes ??= new Dictionary<string, ArrayMesh>(optionalPieces.Count, StringComparer.Ordinal);
                    optionalMeshes[spec.VariantKey] = optMesh;
                    optLoaded++;
                }
            }
            catch (Exception ex)
            {
                GD.PushWarning($"SionKitLibrary: failed decoding optional kit GLB '{optPath}': {ex.Message}");
            }

            string optLod1Path = ResolveKitPath(kitsDir, spec.RelativeLod1GlbPath);
            if (File.Exists(optLod1Path))
            {
                try
                {
                    var optLod1Mesh = DecodeToArrayMesh(optLod1Path, facadeStyle, surfaceArrays);
                    if (optLod1Mesh is not null)
                    {
                        optionalLod1Meshes ??= new Dictionary<string, ArrayMesh>(optionalPieces.Count, StringComparer.Ordinal);
                        optionalLod1Meshes[spec.VariantKey] = optLod1Mesh;
                        optLod1Loaded++;
                    }
                }
                catch (Exception ex)
                {
                    GD.PushWarning($"SionKitLibrary: failed decoding optional LOD1 kit GLB '{optLod1Path}': {ex.Message}");
                }
            }
            else
            {
                GD.PushWarning($"SionKitLibrary: missing optional LOD1 kit GLB '{optLod1Path}'.");
            }
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"SionKitLibrary: loaded {loadedCount}/{SionKitCatalog.TotalSlotCount} Brokkr kit GLBs ({lod1LoadedCount} LOD1 proxies) + {optLoaded} optional ({optLod1Loaded} LOD1) in {ms:F1} ms.");

        var assets = new SionKitAssets(meshes, lod1Meshes, loadedCount, lod1LoadedCount, ms, optionalMeshes, optionalLod1Meshes);
        lock (Gate)
        {
            _cached ??= assets;
            return _cached;
        }
    }
}
