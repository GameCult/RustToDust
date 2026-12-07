using System;
using System.IO;
using System.Text.Json;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Loads baked atomic masonry PBR texture sheets, GLB primitive chunks, and
/// <c>assembly_recipe.json</c> from <c>assets/materials/&lt;materialId&gt;/</c>.
/// </summary>
public sealed class WallAssemblyAssets
{
    public string MaterialId { get; init; } = string.Empty;
    public string DirectoryPath { get; init; } = string.Empty;
    public string RecipeJsonPath { get; init; } = string.Empty;
    public string ChunksGlbPath { get; init; } = string.Empty;
    public Texture2D AlbedoTex { get; init; } = null!;
    public Texture2D NormalTex { get; init; } = null!;
    public Texture2D OrmTex { get; init; } = null!;
    public Texture2D HeightJointTex { get; init; } = null!;
    public Texture2D BlocageAlbedoTex { get; init; } = null!;
    public Texture2D BlocageNormalTex { get; init; } = null!;
    public Texture2D BlocageOrmTex { get; init; } = null!;
    public WallAssemblyRecipe Recipe { get; init; } = null!;
    public ArrayMesh[] ChunkMeshes { get; init; } = null!;
}

public static class WallAssemblyLibrary
{
    public const string ValereMaterialId = "valere_fortress_wall";

    private static readonly string[] RequiredFiles =
    {
        "albedo.png",
        "normal.png",
        "orm.png",
        "height_joint.png",
        "blocage_albedo.png",
        "blocage_normal.png",
        "blocage_orm.png",
        "valere_moellon_chunk.glb",
        "assembly_recipe.json",
    };

    private static readonly object Gate = new();
    private static WallAssemblyAssets? _cachedValere;

    public static string LocateMaterialDirectory(string materialId = ValereMaterialId)
    {
        ClientAssets.EnsureAssetsRootRegistered();
        string rel = Path.Combine("materials", materialId);
        return AssetPathResolver.LocateSubdirectory(
            rel,
            dir => File.Exists(Path.Combine(dir, "assembly_recipe.json")),
            $"containing '{materialId}/assembly_recipe.json'");
    }

    public static WallAssemblyAssets LoadValereOrThrow()
    {
        lock (Gate)
        {
            if (_cachedValere is not null)
            {
                return _cachedValere;
            }
        }

        string dir = LocateMaterialDirectory(ValereMaterialId);
        var loaded = LoadFromDirectory(dir, ValereMaterialId);
        lock (Gate)
        {
            _cachedValere ??= loaded;
            return _cachedValere;
        }
    }

    public static bool TryLoadValere(out WallAssemblyAssets? assets, out string? error)
    {
        try
        {
            assets = LoadValereOrThrow();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            assets = null;
            error = ex.Message;
            return false;
        }
    }

    public static WallAssemblyAssets LoadFromDirectory(string materialDir, string materialId = ValereMaterialId)
    {
        if (string.IsNullOrWhiteSpace(materialDir) || !Directory.Exists(materialDir))
        {
            throw new DirectoryNotFoundException($"Wall assembly directory does not exist: '{materialDir}'.");
        }

        foreach (string file in RequiredFiles)
        {
            string full = Path.Combine(materialDir, file);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"Missing required wall assembly asset '{file}' in '{materialDir}'.", full);
            }
        }

        string recipePath = Path.Combine(materialDir, "assembly_recipe.json");
        var recipe = WallAssemblyRecipe.LoadFromFile(recipePath);
        if (recipe.Primitives.Length == 0)
        {
            throw new InvalidDataException($"Wall assembly recipe '{recipePath}' contains no primitives.");
        }

        string glbPath = Path.Combine(materialDir, "valere_moellon_chunk.glb");
        var chunkMeshes = LoadAtomicChunkMeshes(glbPath);

        return new WallAssemblyAssets
        {
            MaterialId = materialId,
            DirectoryPath = materialDir,
            RecipeJsonPath = recipePath,
            ChunksGlbPath = glbPath,
            AlbedoTex = LoadMipmappedPng(Path.Combine(materialDir, "albedo.png")),
            NormalTex = LoadMipmappedPng(Path.Combine(materialDir, "normal.png")),
            OrmTex = LoadMipmappedPng(Path.Combine(materialDir, "orm.png")),
            HeightJointTex = LoadMipmappedPng(Path.Combine(materialDir, "height_joint.png")),
            BlocageAlbedoTex = LoadMipmappedPng(Path.Combine(materialDir, "blocage_albedo.png")),
            BlocageNormalTex = LoadMipmappedPng(Path.Combine(materialDir, "blocage_normal.png")),
            BlocageOrmTex = LoadMipmappedPng(Path.Combine(materialDir, "blocage_orm.png")),
            Recipe = recipe,
            ChunkMeshes = chunkMeshes,
        };
    }

    private static ArrayMesh[] LoadAtomicChunkMeshes(string glbPath)
    {
        var doc = new GltfDocument();
        var state = new GltfState();
        Error err = doc.AppendFromFile(glbPath, state);
        if (err != Error.Ok)
        {
            throw new InvalidDataException($"Failed to parse GLB '{glbPath}': {err}");
        }

        Node? root = doc.GenerateScene(state);
        if (root is null)
        {
            throw new InvalidDataException($"GltfDocument.GenerateScene returned null for '{glbPath}'.");
        }

        var found = new ArrayMesh?[WallAssemblyRecipe.AtomicMeshBucketCount];
        try
        {
            CollectNamedMeshes(root, found);
        }
        finally
        {
            root.Free();
        }

        var result = new ArrayMesh[WallAssemblyRecipe.AtomicMeshBucketCount];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = found[i] ?? throw new InvalidDataException(
                $"Missing atomic mesh bucket index {i} in '{glbPath}'.");
        }
        return result;
    }

    private static void CollectNamedMeshes(Node node, ArrayMesh?[] dst)
    {
        if (node is MeshInstance3D mi && mi.Mesh is not null)
        {
            string name = mi.Name.ToString();
            try
            {
                int idx = WallAssemblyRecipe.ParseMeshVariantIndex(name, "valere_moellon_chunk.glb");
                var am = new ArrayMesh();
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                {
                    am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, mi.Mesh.SurfaceGetArrays(s));
                }
                if (am.GetSurfaceCount() > 0)
                {
                    dst[idx] = am;
                }
            }
            catch (InvalidDataException)
            {
            }
        }

        for (int i = 0; i < node.GetChildCount(); i++)
        {
            CollectNamedMeshes(node.GetChild(i), dst);
        }
    }

    private static ImageTexture LoadMipmappedPng(string path)
    {
        var img = Image.LoadFromFile(path);
        if (img is null || img.IsEmpty())
        {
            throw new InvalidDataException($"Failed to decode PNG texture '{path}'.");
        }
        img.GenerateMipmaps();
        var tex = ImageTexture.CreateFromImage(img);
        if (tex is null)
        {
            throw new InvalidOperationException($"ImageTexture.CreateFromImage returned null for '{path}'.");
        }
        return tex;
    }
}
