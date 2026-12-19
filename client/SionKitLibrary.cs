using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Process-wide cached <see cref="ArrayMesh"/> template library for the 28 Brokkr-authored
/// Sion modular architectural kit pieces (<c>4 kits x 7 roles</c>).
/// Decoded directly via <see cref="SionKitGlbDecoder"/> with zero <c>GltfDocument</c> overhead.
/// </summary>
public sealed class SionKitAssets
{
    public SionKitAssets(ArrayMesh?[] meshes, int loadedCount, double loadTimeMs)
    {
        Meshes = meshes;
        LoadedCount = loadedCount;
        LoadTimeMs = loadTimeMs;
    }

    public ArrayMesh?[] Meshes { get; }
    public int LoadedCount { get; }
    public double LoadTimeMs { get; }

    public ArrayMesh? GetMesh(int slotIndex) =>
        (uint)slotIndex < (uint)Meshes.Length ? Meshes[slotIndex] : null;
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
        var surfaceArrays = new Godot.Collections.Array();
        surfaceArrays.Resize((int)Mesh.ArrayType.Max);
        int loadedCount = 0;

        for (int slot = 0; slot < SionKitCatalog.TotalSlotCount; slot++)
        {
            SionKitCatalog.DecodeSlotIndex(slot, out var kit, out var role);
            string folder = SionKitCatalog.GetKitFolderName(kit);
            string suffix = SionKitCatalog.GetRoleFileSuffix(role);
            string fullPath = Path.Combine(kitsDir, folder, $"{folder}_{suffix}.glb");
            if (!File.Exists(fullPath))
            {
                GD.PushWarning($"SionKitLibrary: missing kit GLB '{fullPath}'.");
                continue;
            }

            try
            {
                DecodedKitMesh decoded = SionKitGlbDecoder.DecodeFile(fullPath, SionKitCatalog.GetFacadeStyle(kit));
                if (decoded.IsEmpty)
                {
                    continue;
                }

                var mesh = new ArrayMesh();
                surfaceArrays[(int)Mesh.ArrayType.Vertex] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(decoded.Positions).ToArray();
                surfaceArrays[(int)Mesh.ArrayType.Normal] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(decoded.Normals).ToArray();
                surfaceArrays[(int)Mesh.ArrayType.TexUV] = MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(decoded.Uvs).ToArray();
                surfaceArrays[(int)Mesh.ArrayType.Color] = MemoryMarshal.Cast<System.Numerics.Vector4, Color>(decoded.ColorsRgba).ToArray();
                surfaceArrays[(int)Mesh.ArrayType.Index] = decoded.CwIndices;
                mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, surfaceArrays);
                for (int s = 0; s < surfaceArrays.Count; s++)
                {
                    surfaceArrays[s] = default;
                }

                meshes[slot] = mesh;
                loadedCount++;
            }
            catch (Exception ex)
            {
                GD.PushWarning($"SionKitLibrary: failed decoding '{fullPath}': {ex.Message}");
            }
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"SionKitLibrary: loaded {loadedCount}/{SionKitCatalog.TotalSlotCount} Brokkr kit GLBs in {ms:F1} ms.");

        var assets = new SionKitAssets(meshes, loadedCount, ms);
        lock (Gate)
        {
            _cached ??= assets;
            return _cached;
        }
    }
}
