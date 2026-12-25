using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Process-wide cached LOD0 <see cref="ArrayMesh"/> library (used by <see cref="BuildingCollapseRenderer"/>
/// for falling debris) across the 35 Brokkr-authored Sion modular architectural kit slots
/// (<c>5 kits x 7 roles</c>) plus expansion optional pieces.
/// </summary>
public sealed class SionKitAssets
{
    public SionKitAssets(
        ArrayMesh?[] meshes,
        int loadedCount,
        double loadTimeMs,
        IReadOnlyDictionary<string, ArrayMesh>? optionalMeshes = null)
    {
        Meshes = meshes;
        LoadedCount = loadedCount;
        LoadTimeMs = loadTimeMs;
        OptionalMeshes = optionalMeshes;
    }

    public ArrayMesh?[] Meshes { get; }
    public IReadOnlyDictionary<string, ArrayMesh>? OptionalMeshes { get; }
    public int LoadedCount { get; }
    public double LoadTimeMs { get; }

    public ArrayMesh? GetMesh(int slotIndex) =>
        (uint)slotIndex < (uint)Meshes.Length ? Meshes[slotIndex] : null;

    public ArrayMesh? GetOptionalMesh(string variantKey) =>
        OptionalMeshes is not null && OptionalMeshes.TryGetValue(variantKey, out var mesh) ? mesh : null;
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
        var meshCache = new Dictionary<string, ArrayMesh>(48, StringComparer.OrdinalIgnoreCase);
        var surfaceArrays = new Godot.Collections.Array();
        surfaceArrays.Resize((int)Mesh.ArrayType.Max);
        int loadedCount = 0;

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
            string fullPath = Path.GetFullPath(ResolveKitPath(kitsDir, relPath));
            if (!File.Exists(fullPath))
            {
                GD.PushWarning($"SionKitLibrary: missing kit GLB '{fullPath}'.");
                continue;
            }

            try
            {
                if (!meshCache.TryGetValue(fullPath, out var mesh))
                {
                    mesh = DecodeToArrayMesh(fullPath, facadeStyle, surfaceArrays);
                    if (mesh is not null)
                    {
                        meshCache[fullPath] = mesh;
                    }
                }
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
        }

        Dictionary<string, ArrayMesh>? optionalMeshes = null;
        int optLoaded = 0;
        var optionalPieces = SionKitCatalog.OptionalPieces;
        for (int i = 0; i < optionalPieces.Count; i++)
        {
            var spec = optionalPieces[i];
            var facadeStyle = SionKitCatalog.GetFacadeStyle(spec.Kit);
            string optPath = Path.GetFullPath(ResolveKitPath(kitsDir, spec.RelativeGlbPath));
            if (!File.Exists(optPath))
            {
                GD.PushWarning($"SionKitLibrary: missing optional kit GLB '{optPath}'.");
                continue;
            }
            try
            {
                if (!meshCache.TryGetValue(optPath, out var optMesh))
                {
                    optMesh = DecodeToArrayMesh(optPath, facadeStyle, surfaceArrays);
                    if (optMesh is not null)
                    {
                        meshCache[optPath] = optMesh;
                    }
                }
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
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"SionKitLibrary: loaded {loadedCount}/{SionKitCatalog.TotalSlotCount} LOD0 GLBs + {optLoaded}/{optionalPieces.Count} optional LOD0 GLBs ({meshCache.Count} unique) in {ms:F1} ms.");

        var assets = new SionKitAssets(meshes, loadedCount, ms, optionalMeshes);
        lock (Gate)
        {
            _cached ??= assets;
            return _cached;
        }
    }
}
