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
        ImageTexture3D coarseVoxTex,
        ImageTexture3D coarsePrefiltNrmTex,
        ImageTexture3D coarsePrefiltWeightsTex,
        ImageTexture3D coarsePrefiltFixedTex,
        ArrayMesh proxyBoxMesh,
        Vector3 boundsMin,
        Vector3 boundsMax,
        Vector3I coarseDims,
        float voxelSize)
    {
        CoarseGridTex = coarseGridTex;
        BrickPoolTex = brickPoolTex;
        CoarseVoxTex = coarseVoxTex;
        CoarsePrefiltNrmTex = coarsePrefiltNrmTex;
        CoarsePrefiltWeightsTex = coarsePrefiltWeightsTex;
        CoarsePrefiltFixedTex = coarsePrefiltFixedTex;
        ProxyBoxMesh = proxyBoxMesh;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        CoarseDims = coarseDims;
        VoxelSize = voxelSize;
    }

    public ImageTexture3D CoarseGridTex { get; }
    public ImageTexture3D BrickPoolTex { get; }
    public ImageTexture3D CoarseVoxTex { get; }
    public ImageTexture3D CoarsePrefiltNrmTex { get; }
    public ImageTexture3D CoarsePrefiltWeightsTex { get; }
    public ImageTexture3D CoarsePrefiltFixedTex { get; }
    public ArrayMesh ProxyBoxMesh { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public Vector3I CoarseDims { get; }
    public float VoxelSize { get; }
}

/// <summary>
/// Process-wide cached 2-level sparse brickmap library (sole intact-bay renderer) and
/// LOD0 <see cref="ArrayMesh"/> library (for damaged/decomposed bays) across the 35 Brokkr-authored
/// Sion modular architectural kit slots (<c>5 kits x 7 roles</c>) plus expansion optional pieces.
/// </summary>
public sealed class SionKitAssets
{
    public SionKitAssets(
        ArrayMesh?[] meshes,
        int loadedCount,
        double loadTimeMs,
        IReadOnlyDictionary<string, ArrayMesh>? optionalMeshes = null,
        SionKitBrickmapAsset?[]? brickmaps = null,
        IReadOnlyDictionary<string, SionKitBrickmapAsset>? optionalBrickmaps = null)
    {
        Meshes = meshes;
        LoadedCount = loadedCount;
        LoadTimeMs = loadTimeMs;
        OptionalMeshes = optionalMeshes;
        Brickmaps = brickmaps ?? new SionKitBrickmapAsset?[SionKitCatalog.TotalSlotCount];
        OptionalBrickmaps = optionalBrickmaps;
    }

    public ArrayMesh?[] Meshes { get; }
    public IReadOnlyDictionary<string, ArrayMesh>? OptionalMeshes { get; }
    public SionKitBrickmapAsset?[] Brickmaps { get; }
    public IReadOnlyDictionary<string, SionKitBrickmapAsset>? OptionalBrickmaps { get; }
    public int LoadedCount { get; }
    public double LoadTimeMs { get; }

    public ArrayMesh? GetMesh(int slotIndex) =>
        (uint)slotIndex < (uint)Meshes.Length ? Meshes[slotIndex] : null;

    public ArrayMesh? GetOptionalMesh(string variantKey) =>
        OptionalMeshes is not null && OptionalMeshes.TryGetValue(variantKey, out var mesh) ? mesh : null;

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
        var brickmaps = new SionKitBrickmapAsset?[SionKitCatalog.TotalSlotCount];
        var meshCache = new Dictionary<string, ArrayMesh>(48, StringComparer.OrdinalIgnoreCase);
        var brickmapCache = new Dictionary<string, SionKitBrickmapAsset>(48, StringComparer.OrdinalIgnoreCase);
        var surfaceArrays = new Godot.Collections.Array();
        surfaceArrays.Resize((int)Mesh.ArrayType.Max);
        int loadedCount = 0;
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

        static ImageTexture3D CreateSingleMipCoarseTexture3D(int w, int h, int d, byte[] zMajorRgba, string label)
        {
            var slices = new Godot.Collections.Array<Image>();
            AppendVolumeSlices(slices, w, h, d, zMajorRgba);
            var tex = new ImageTexture3D();
            var err = tex.Create(Image.Format.Rgba8, w, h, d, false, slices);
            if (err != Error.Ok)
            {
                throw new InvalidOperationException($"ImageTexture3D.Create {label} ({w}x{h}x{d}) failed: {err}");
            }
            return tex;
        }

        static ImageTexture3D CreateFullMipCoarseTexture3D(int w0, int h0, int d0, byte[][] mips, string label)
        {
            var dims = SionKitBrickmapDecoder.ComputeCoarseMipDims(w0, h0, d0);
            if (mips.Length != dims.Length)
            {
                throw new InvalidOperationException($"ImageTexture3D {label} mip count {mips.Length} != expected {dims.Length}.");
            }
            var slices = new Godot.Collections.Array<Image>();
            for (int m = 0; m < dims.Length; m++)
            {
                AppendVolumeSlices(slices, dims[m].W, dims[m].H, dims[m].D, mips[m]);
            }
            var tex = new ImageTexture3D();
            var err = tex.Create(Image.Format.Rgba8, w0, h0, d0, true, slices);
            if (err != Error.Ok)
            {
                throw new InvalidOperationException($"ImageTexture3D.Create {label} ({w0}x{h0}x{d0}, {mips.Length} mips) failed: {err}");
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
            // 12-triangle Godot CW front-facing box (renders under render_mode cull_front, depth_greater).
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
            var coarseTex = CreateSingleMipCoarseTexture3D(decoded.CoarseX, decoded.CoarseY, decoded.CoarseZ, decoded.CoarseGridRgba, "coarse_grid");
            var poolTex = CreateBrickPoolTexture3D(decoded);
            var coarseVoxTex = CreateSingleMipCoarseTexture3D(decoded.CoarseX, decoded.CoarseY, decoded.CoarseZ, decoded.CoarseVoxRgba, "coarse_vox");
            var prefiltNrmTex = CreateFullMipCoarseTexture3D(decoded.CoarseX, decoded.CoarseY, decoded.CoarseZ, decoded.CoarsePrefiltNrmMips, "coarse_prefilt_nrm");
            var prefiltWeightsTex = CreateFullMipCoarseTexture3D(decoded.CoarseX, decoded.CoarseY, decoded.CoarseZ, decoded.CoarsePrefiltWeightsMips, "coarse_prefilt_weights");
            var prefiltFixedTex = CreateFullMipCoarseTexture3D(decoded.CoarseX, decoded.CoarseY, decoded.CoarseZ, decoded.CoarsePrefiltFixedMips, "coarse_prefilt_fixed");
            var proxyMesh = CreateProxyBoxMesh(bmin, bmax, arrays);
            return new SionKitBrickmapAsset(
                coarseTex,
                poolTex,
                coarseVoxTex,
                prefiltNrmTex,
                prefiltWeightsTex,
                prefiltFixedTex,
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

            string rbrkPath = Path.ChangeExtension(fullPath, ".rbrk");
            if (File.Exists(rbrkPath))
            {
                try
                {
                    if (!brickmapCache.TryGetValue(rbrkPath, out var bmAsset))
                    {
                        bmAsset = DecodeToBrickmapAsset(rbrkPath, surfaceArrays);
                        if (bmAsset is not null)
                        {
                            brickmapCache[rbrkPath] = bmAsset;
                        }
                    }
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
            else
            {
                GD.PushWarning($"SionKitLibrary: missing kit brickmap '{rbrkPath}'.");
            }
        }

        Dictionary<string, ArrayMesh>? optionalMeshes = null;
        Dictionary<string, SionKitBrickmapAsset>? optionalBrickmaps = null;
        int optLoaded = 0;
        int optBrickmapLoaded = 0;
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

            string optRbrkPath = Path.ChangeExtension(optPath, ".rbrk");
            if (File.Exists(optRbrkPath))
            {
                try
                {
                    if (!brickmapCache.TryGetValue(optRbrkPath, out var optBm))
                    {
                        optBm = DecodeToBrickmapAsset(optRbrkPath, surfaceArrays);
                        if (optBm is not null)
                        {
                            brickmapCache[optRbrkPath] = optBm;
                        }
                    }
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
            else
            {
                GD.PushWarning($"SionKitLibrary: missing optional kit brickmap '{optRbrkPath}'.");
            }
        }

        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        GD.Print($"SionKitLibrary: loaded {brickmapLoadedCount}/{SionKitCatalog.TotalSlotCount} Brokkr brickmaps ({loadedCount} LOD0 damage GLBs) + {optBrickmapLoaded}/{optionalPieces.Count} optional brickmaps ({optLoaded} LOD0 GLBs, {brickmapCache.Count} unique .rbrk) in {ms:F1} ms.");

        var assets = new SionKitAssets(
            meshes, loadedCount, ms,
            optionalMeshes,
            brickmaps, optionalBrickmaps);
        lock (Gate)
        {
            _cached ??= assets;
            return _cached;
        }
    }
}
