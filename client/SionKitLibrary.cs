using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// GPU-uploaded 2-level sparse 8^3 brickmap asset for a single Brokkr kit piece.
/// </summary>
public sealed class SionKitBrickmapAsset
{
    public SionKitBrickmapAsset(
        ImageTexture3D coarseGridTex,
        ImageTexture3D brickPoolTex,
        ArrayMesh proxyBoxMesh,
        Vector3 boundsMin,
        Vector3 boundsMax,
        Vector3I coarseDims,
        float voxelSize)
    {
        CoarseGridTex = coarseGridTex;
        BrickPoolTex = brickPoolTex;
        ProxyBoxMesh = proxyBoxMesh;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        CoarseDims = coarseDims;
        VoxelSize = voxelSize;
    }

    public ImageTexture3D CoarseGridTex { get; }
    public ImageTexture3D BrickPoolTex { get; }
    public ArrayMesh ProxyBoxMesh { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public Vector3I CoarseDims { get; }
    public float VoxelSize { get; }
}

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
        IReadOnlyDictionary<string, ArrayMesh>? optionalLod1Meshes = null,
        SionKitBrickmapAsset?[]? brickmaps = null,
        IReadOnlyDictionary<string, SionKitBrickmapAsset>? optionalBrickmaps = null)
    {
        Meshes = meshes;
        Lod1Meshes = lod1Meshes;
        LoadedCount = loadedCount;
        Lod1LoadedCount = lod1LoadedCount;
        LoadTimeMs = loadTimeMs;
        OptionalMeshes = optionalMeshes;
        OptionalLod1Meshes = optionalLod1Meshes;
        Brickmaps = brickmaps ?? new SionKitBrickmapAsset?[SionKitCatalog.TotalSlotCount];
        OptionalBrickmaps = optionalBrickmaps;
    }

    public ArrayMesh?[] Meshes { get; }
    public ArrayMesh?[] Lod1Meshes { get; }
    public IReadOnlyDictionary<string, ArrayMesh>? OptionalMeshes { get; }
    public IReadOnlyDictionary<string, ArrayMesh>? OptionalLod1Meshes { get; }
    public SionKitBrickmapAsset?[] Brickmaps { get; }
    public IReadOnlyDictionary<string, SionKitBrickmapAsset>? OptionalBrickmaps { get; }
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

    public SionKitBrickmapAsset? GetBrickmap(int slotIndex) =>
        (uint)slotIndex < (uint)Brickmaps.Length ? Brickmaps[slotIndex] : null;

    public SionKitBrickmapAsset? GetOptionalBrickmap(string variantKey) =>
        OptionalBrickmaps is not null && OptionalBrickmaps.TryGetValue(variantKey, out var bm) ? bm : null;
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
        var brickmaps = new SionKitBrickmapAsset?[SionKitCatalog.TotalSlotCount];
        var surfaceArrays = new Godot.Collections.Array();
        surfaceArrays.Resize((int)Mesh.ArrayType.Max);
        int loadedCount = 0;
        int lod1LoadedCount = 0;
        int brickmapLoadedCount = 0;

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

        static ImageTexture3D CreateCoarseTexture3D(DecodedKitBrickmap bm)
        {
            int w = bm.CoarseX;
            int h = bm.CoarseY;
            int d = bm.CoarseZ;
            int sliceBytes = w * h * 4;
            var slices = new Godot.Collections.Array<Image>();
            for (int z = 0; z < d; z++)
            {
                var slice = new byte[sliceBytes];
                Buffer.BlockCopy(bm.CoarseGridRgba, z * sliceBytes, slice, 0, sliceBytes);
                slices.Add(Image.CreateFromData(w, h, false, Image.Format.Rgba8, slice));
            }
            var tex = new ImageTexture3D();
            var err = tex.Create(Image.Format.Rgba8, w, h, d, false, slices);
            if (err != Error.Ok)
            {
                throw new InvalidOperationException($"ImageTexture3D.Create coarse ({w}x{h}x{d}) failed: {err}");
            }
            return tex;
        }

        static void AppendVolumeSlices(Godot.Collections.Array<Image> dst, int w, int h, int d, byte[] zMajorRgba)
        {
            int sliceBytes = w * h * 4;
            for (int z = 0; z < d; z++)
            {
                var slice = new byte[sliceBytes];
                Buffer.BlockCopy(zMajorRgba, z * sliceBytes, slice, 0, sliceBytes);
                dst.Add(Image.CreateFromData(w, h, false, Image.Format.Rgba8, slice));
            }
        }

        static ImageTexture3D CreateBrickPoolTexture3D(DecodedKitBrickmap bm)
        {
            int w0 = bm.PoolTexWidth;
            int h0 = bm.PoolTexHeight;
            int d0 = bm.PoolTexDepth;
            var slices = new Godot.Collections.Array<Image>();

            AppendVolumeSlices(slices, w0, h0, d0, bm.Mip0Rgba);

            int w = Math.Max(1, w0 >> 1);
            int h = Math.Max(1, h0 >> 1);
            int d = Math.Max(1, d0 >> 1);
            AppendVolumeSlices(slices, w, h, d, bm.Mip1Rgba);

            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
            d = Math.Max(1, d >> 1);
            AppendVolumeSlices(slices, w, h, d, bm.Mip2Rgba);

            // Fill mips 3..max with zeroed slices to satisfy Godot's full mip chain requirement.
            while (w > 1 || h > 1 || d > 1)
            {
                w = Math.Max(1, w >> 1);
                h = Math.Max(1, h >> 1);
                d = Math.Max(1, d >> 1);
                var zeroSlice = new byte[w * h * 4];
                for (int z = 0; z < d; z++)
                {
                    slices.Add(Image.CreateFromData(w, h, false, Image.Format.Rgba8, zeroSlice));
                }
            }

            var tex = new ImageTexture3D();
            var err = tex.Create(Image.Format.Rgba8, w0, h0, d0, true, slices);
            if (err != Error.Ok)
            {
                throw new InvalidOperationException($"ImageTexture3D.Create pool ({w0}x{h0}x{d0}) failed: {err}");
            }
            return tex;
        }

        static ArrayMesh CreateProxyBoxMesh(Vector3 bmin, Vector3 bmax, Godot.Collections.Array arrays)
        {
            var verts = new[]
            {
                new Vector3(bmin.X, bmin.Y, bmin.Z),
                new Vector3(bmax.X, bmin.Y, bmin.Z),
                new Vector3(bmax.X, bmax.Y, bmin.Z),
                new Vector3(bmin.X, bmax.Y, bmin.Z),
                new Vector3(bmin.X, bmin.Y, bmax.Z),
                new Vector3(bmax.X, bmin.Y, bmax.Z),
                new Vector3(bmax.X, bmax.Y, bmax.Z),
                new Vector3(bmin.X, bmax.Y, bmax.Z),
            };
            // 12-triangle Godot CW front-facing box (renders back faces under render_mode cull_front).
            var indices = new[]
            {
                4, 6, 5, 4, 7, 6, // +Z
                1, 3, 0, 1, 2, 3, // -Z
                5, 2, 1, 5, 6, 2, // +X
                0, 7, 4, 0, 3, 7, // -X
                7, 2, 6, 7, 3, 2, // +Y
                0, 5, 1, 0, 4, 5, // -Y
            };
            var mesh = new ArrayMesh();
            arrays[(int)Mesh.ArrayType.Vertex] = verts;
            arrays[(int)Mesh.ArrayType.Index] = indices;
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            for (int s = 0; s < arrays.Count; s++)
            {
                arrays[s] = default;
            }
            mesh.CustomAabb = new Aabb(bmin, bmax - bmin);
            return mesh;
        }

        static SionKitBrickmapAsset? DecodeToBrickmapAsset(string rbrkPath, Godot.Collections.Array arrays)
        {
            var decoded = SionKitBrickmapDecoder.DecodeFile(rbrkPath);
            if (decoded is null)
            {
                return null;
            }
            var bmin = new Vector3(decoded.BoundsMin.X, decoded.BoundsMin.Y, decoded.BoundsMin.Z);
            var bmax = new Vector3(decoded.BoundsMax.X, decoded.BoundsMax.Y, decoded.BoundsMax.Z);
            var coarseTex = CreateCoarseTexture3D(decoded);
            var poolTex = CreateBrickPoolTexture3D(decoded);
            var proxyMesh = CreateProxyBoxMesh(bmin, bmax, arrays);
            return new SionKitBrickmapAsset(
                coarseTex,
                poolTex,
                proxyMesh,
                bmin,
                bmax,
                new Vector3I(decoded.CoarseX, decoded.CoarseY, decoded.CoarseZ),
                decoded.VoxelSize);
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

            string rbrkPath = Path.ChangeExtension(fullPath, ".rbrk");
            if (File.Exists(rbrkPath))
            {
                try
                {
                    var bmAsset = DecodeToBrickmapAsset(rbrkPath, surfaceArrays);
                    if (bmAsset is not null)
                    {
                        brickmaps[slot] = bmAsset;
                        brickmapLoadedCount++;
                    }
                }
                catch (Exception ex)
                {
                    GD.PushWarning($"SionKitLibrary: failed decoding brickmap '{rbrkPath}': {ex.Message}");
                }
            }
        }

        Dictionary<string, ArrayMesh>? optionalMeshes = null;
        Dictionary<string, ArrayMesh>? optionalLod1Meshes = null;
        Dictionary<string, SionKitBrickmapAsset>? optionalBrickmaps = null;
        int optLoaded = 0;
        int optLod1Loaded = 0;
        int optBrickmapLoaded = 0;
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

            string optRbrkPath = Path.ChangeExtension(optPath, ".rbrk");
            if (File.Exists(optRbrkPath))
            {
                try
                {
                    var optBm = DecodeToBrickmapAsset(optRbrkPath, surfaceArrays);
                    if (optBm is not null)
                    {
                        optionalBrickmaps ??= new Dictionary<string, SionKitBrickmapAsset>(optionalPieces.Count, StringComparer.Ordinal);
                        optionalBrickmaps[spec.VariantKey] = optBm;
                        optBrickmapLoaded++;
                    }
                }
                catch (Exception ex)
                {
                    GD.PushWarning($"SionKitLibrary: failed decoding optional brickmap '{optRbrkPath}': {ex.Message}");
                }
            }
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"SionKitLibrary: loaded {loadedCount}/{SionKitCatalog.TotalSlotCount} Brokkr kit GLBs ({lod1LoadedCount} LOD1 proxies, {brickmapLoadedCount} brickmaps) + {optLoaded} optional ({optLod1Loaded} LOD1, {optBrickmapLoaded} brickmaps) in {ms:F1} ms.");

        var assets = new SionKitAssets(
            meshes, lod1Meshes, loadedCount, lod1LoadedCount, ms,
            optionalMeshes, optionalLod1Meshes,
            brickmaps, optionalBrickmaps);
        lock (Gate)
        {
            _cached ??= assets;
            return _cached;
        }
    }
}
