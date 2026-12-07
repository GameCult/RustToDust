using System;
using System.IO;
using System.Text.Json;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class BuildingPbrTests
{
    private static string FindRepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(cur))
        {
            if (Directory.Exists(Path.Combine(cur, "assets")) && Directory.Exists(Path.Combine(cur, "client")))
            {
                return cur;
            }
            cur = Directory.GetParent(cur)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate RustToDust repository root containing assets/ and client/.");
    }

    [Fact]
    public void BuildingPbrAssets_ManifestAttributionAndSizeBudgetAreValid()
    {
        string repoRoot = FindRepoRoot();
        string pbrDir = Path.Combine(repoRoot, "assets", "materials", "building_pbr");
        string manifestPath = Path.Combine(pbrDir, "manifest.json");
        string attrPath = Path.Combine(pbrDir, "ATTRIBUTION.md");

        Assert.True(File.Exists(manifestPath), $"Missing {manifestPath}");
        Assert.True(File.Exists(attrPath), $"Missing {attrPath}");

        string manifestJson = File.ReadAllText(manifestPath);
        BuildingPbrManifest manifest = BuildingPbrCodec.ParseManifestJson(manifestJson);
        Assert.Equal(1, manifest.Version);
        Assert.Equal(1024, manifest.Resolution);
        Assert.Equal(BuildingPbrCodec.ExpectedLayerCount, manifest.Layers.Count);

        string[] expectedSlugs =
        {
            "00_crepis_plaster",
            "01_valais_moellons",
            "02_limestone_ashlar",
            "03_backstein_brick",
            "04_board_concrete",
            "05_corrugated_metal",
            "06_clay_roof_tiles",
            "07_slate_roof_lauzes",
            "08_bitumen_roof",
            "09_weathered_timber"
        };

        string attrText = File.ReadAllText(attrPath);
        Assert.Contains("CC0 1.0", attrText, StringComparison.Ordinal);

        using JsonDocument doc = JsonDocument.Parse(manifestJson);
        JsonElement rawLayers = doc.RootElement.GetProperty("layers");

        for (int i = 0; i < BuildingPbrCodec.ExpectedLayerCount; i++)
        {
            BuildingPbrLayerManifest layer = manifest.Layers[i];
            Assert.Equal(i, layer.Index);
            Assert.Equal(expectedSlugs[i], layer.Slug);
            Assert.True(layer.WorldScaleM > 0.5f, $"Layer {i} worldScaleM too small: {layer.WorldScaleM}");
            Assert.Equal(3, layer.MeanLinearRgb.Length);
            for (int c = 0; c < 3; c++)
            {
                Assert.InRange(layer.MeanLinearRgb[c], 0.005f, 0.98f);
            }

            foreach (string fileName in new[] { layer.Files.Albedo, layer.Files.Normal, layer.Files.Ormh })
            {
                string fullPath = Path.Combine(pbrDir, fileName);
                Assert.True(File.Exists(fullPath), $"Missing building PBR texture '{fullPath}'");
                Assert.True(new FileInfo(fullPath).Length > 4096, $"Building PBR texture '{fullPath}' unexpectedly tiny");
            }

            string assetId = rawLayers[i].GetProperty("provenance").GetProperty("assetId").GetString()!;
            Assert.Contains(assetId, attrText, StringComparison.Ordinal);
        }

        // Strict disk budget: <= 38 MiB total directory size, exact 32 files (30 PNGs + manifest + ATTRIBUTION), zero .uid/.import
        long totalBytes = 0;
        int pngCount = 0;
        foreach (string file in Directory.GetFiles(pbrDir))
        {
            string ext = Path.GetExtension(file);
            Assert.DoesNotContain(".uid", ext, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".import", ext, StringComparison.OrdinalIgnoreCase);
            if (string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase))
            {
                pngCount++;
            }
            totalBytes += new FileInfo(file).Length;
        }
        Assert.Equal(30, pngCount);
        Assert.True(totalBytes <= 38L * 1024L * 1024L,
            $"building_pbr directory size {totalBytes / (1024.0 * 1024.0):F2} MiB exceeds 38 MiB cap");

        // Verify assets/maps/sion stayed strictly <= 96.00 MiB
        string sionDir = Path.Combine(repoRoot, "assets", "maps", "sion");
        if (Directory.Exists(sionDir))
        {
            long sionBytes = 0;
            foreach (string file in Directory.GetFiles(sionDir, "*", SearchOption.AllDirectories))
            {
                sionBytes += new FileInfo(file).Length;
            }
            Assert.True(sionBytes <= 96L * 1024L * 1024L,
                $"assets/maps/sion size {sionBytes / (1024.0 * 1024.0):F3} MiB exceeds 96.00 MiB budget");
        }
    }

    [Fact]
    public void BuildingPbrCodec_RejectsMalformedManifests()
    {
        Assert.Throws<InvalidDataException>(() =>
            BuildingPbrCodec.ParseManifestJson("""{"version":2,"resolution":1024,"layers":[]}"""));
        Assert.Throws<InvalidDataException>(() =>
            BuildingPbrCodec.ParseManifestJson("""{"version":1,"resolution":300,"layers":[]}"""));
        Assert.Throws<InvalidDataException>(() =>
            BuildingPbrCodec.ParseManifestJson("""{"version":1,"resolution":1024,"layers":[]}"""));
    }

    [Fact]
    public void BuildingShaders_CollapseDuplicationIntoSharedIncludeAndZeroWarmWindowGlow()
    {
        string repoRoot = FindRepoRoot();
        string commonPath = Path.Combine(repoRoot, "client", "sion_building_common.gdshaderinc");
        string dmgPath = Path.Combine(repoRoot, "client", "sion_building.gdshader");
        string intactPath = Path.Combine(repoRoot, "client", "sion_building_intact.gdshader");

        Assert.True(File.Exists(commonPath));
        string common = File.ReadAllText(commonPath);
        string dmg = File.ReadAllText(dmgPath);
        string intact = File.ReadAllText(intactPath);

        Assert.Contains("#include \"res://sion_building_common.gdshaderinc\"", dmg, StringComparison.Ordinal);
        Assert.Contains("#include \"res://sion_building_common.gdshaderinc\"", intact, StringComparison.Ordinal);
        Assert.DoesNotContain("void get_palette_pbr(", dmg, StringComparison.Ordinal);
        Assert.DoesNotContain("void get_palette_pbr(", intact, StringComparison.Ordinal);
        Assert.DoesNotContain("voronoi_stone(", common, StringComparison.Ordinal);
        // Fork #1 Option A: cold metal-halide stadium floodlight head, zero legacy warm yellow lamp
        Assert.DoesNotContain("vec3(1.85, 1.65, 1.10)", common, StringComparison.Ordinal);
        Assert.Contains("vec3(2.2, 2.7, 3.4)", common, StringComparison.Ordinal);
        Assert.Contains("rtd_lighting_env", common, StringComparison.Ordinal);
    }
}
