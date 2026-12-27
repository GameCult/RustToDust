using System;
using System.IO;
using System.Numerics;
using System.Text.Json;
using RustToDust.Client;
using RustToDust.Core;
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

        // Verify assets/maps/sion stays <= 360.00 MiB (per ruling sion-300mib-disk-budget-post-clod-v3)
        string sionDir = Path.Combine(repoRoot, "assets", "maps", "sion");
        if (Directory.Exists(sionDir))
        {
            long sionBytes = 0;
            foreach (string file in Directory.GetFiles(sionDir, "*", SearchOption.AllDirectories))
            {
                sionBytes += new FileInfo(file).Length;
            }
            Assert.True(sionBytes <= 360L * 1024L * 1024L,
                $"assets/maps/sion size {sionBytes / (1024.0 * 1024.0):F3} MiB exceeds 360.00 MiB budget");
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
        Assert.Contains("p_blind.y < 0.99", common, StringComparison.Ordinal);
        Assert.Contains("p_hit.z >= 0.08", common, StringComparison.Ordinal);
    }

    [Fact]
    public void ClodBuildingShaders_PreserveEarlyZAndAnalyticalInteriorMappingContracts()
    {
        string repoRoot = FindRepoRoot();
        string rcgaPath = Path.Combine(repoRoot, "client", "shaders", "clod_cluster_rcga.gdshader");
        string kitPath = Path.Combine(repoRoot, "client", "shaders", "clod_cluster_kit.gdshader");
        string commonPath = Path.Combine(repoRoot, "client", "sion_building_common.gdshaderinc");

        string rcga = File.ReadAllText(rcgaPath);
        string kit = File.ReadAllText(kitPath);
        string common = File.ReadAllText(commonPath);

        // Hard Pascal GTX 1070 Early-Z invariant: ZERO discard statements in RCGA or shared common include
        Assert.DoesNotContain("discard;", rcga, StringComparison.Ordinal);
        Assert.DoesNotContain("discard;", common, StringComparison.Ordinal);

        // Single reflection & interior-mapping authority in sion_building_common (no duplicated far_glass_w override)
        Assert.DoesNotContain("far_glass_w", rcga, StringComparison.Ordinal);
        Assert.DoesNotContain("far_glass_w", kit, StringComparison.Ordinal);

        // Continuous per-bay room coordinates + true building ID passed from CityKit & CityRcga
        Assert.Contains("v_bldg_id", rcga, StringComparison.Ordinal);
        Assert.Contains("v_bldg_id", kit, StringComparison.Ordinal);
        Assert.Contains("v_bay_uv", kit, StringComparison.Ordinal);
        Assert.Contains("v_bay_center_w", kit, StringComparison.Ordinal);

        // Analytical 1/dir ray-box intersection, world room-cell hash, and 600-year Valais weathering contracts
        Assert.Contains("eval_valais_glass_reflection", common, StringComparison.Ordinal);
        Assert.Contains("cell_key", common, StringComparison.Ordinal);
        Assert.Contains("inv_x", common, StringComparison.Ordinal);
        Assert.Contains("inv_z", common, StringComparison.Ordinal);
        Assert.Contains("windward_nw", common, StringComparison.Ordinal);
        Assert.Contains("efflor_band", common, StringComparison.Ordinal);
        Assert.Contains("bldg_age", common, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiStoryWallBay_545cmHeightEmitsTwoNormalizedFullStoryApertureRows()
    {
        // A 5.45m WallBay (e.g. OldTown bldg=180 z[5], 4 window cols) normalizes to
        // ComputeProceduralStoryCount(5.45) = 2 equal stories of effStoryH = 2.725m each
        // (zero leftover 3.1m-remainder chopped stub row), matching UV normalization in WorldCityRenderer.
        var profile = new ConstructiveWallProfile(
            OutAx: 0f,
            OutAz: 0f,
            OutBx: 10.0f,
            OutBz: 0f,
            UMinInnerDelta: 0f,
            UMaxInnerDelta: 0f,
            WallThickM: 0.45f,
            CornerMinVertexId: ConstructiveKitCatalog.CornerVertexUnmappedIntact,
            CornerMaxVertexId: ConstructiveKitCatalog.CornerVertexUnmappedIntact,
            ProcWinCols: 4,
            StructuralFlags: ConstructiveStructuralFlags.IsExterior);
        var seg = ConstructiveGeometryKernel.BuildWallBaySegment(0, in profile, yBot: 10.0f, yTop: 15.45f);
        var grid = SegmentCellGrid.ForSegment(in seg, in profile, hasWinOverride: false);
        Assert.True(grid.IsProcWindowAligned);
        Assert.Equal(2.725f, grid.CellH, precision: 4);

        Span<WindowApertureSpec> apertures = stackalloc WindowApertureSpec[32];
        int count = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
            in seg, in profile, hasWinOverride: false, default, apertures, terrainGroundY: 10.0f);

        Assert.Equal(8, count); // 2 complete normalized stories x 4 columns
        const float effStoryH = 5.45f / 2f;

        // Both stories use uniform [0.24..0.76] x [0.26..0.80] proportions (zero h_local=3.35m step/notch)
        Assert.InRange(apertures[0].Y0, 10.0f + 0.26f * effStoryH - 0.005f, 10.0f + 0.26f * effStoryH + 0.005f);
        Assert.InRange(apertures[0].Y1, 10.0f + 0.80f * effStoryH - 0.005f, 10.0f + 0.80f * effStoryH + 0.005f);

        // Story 1 (upper, storyY0 = 12.725m, zero top-edge clip)
        Assert.InRange(apertures[4].Y0, 12.725f + 0.26f * effStoryH - 0.005f, 12.725f + 0.26f * effStoryH + 0.005f);
        Assert.InRange(apertures[4].Y1, 12.725f + 0.80f * effStoryH - 0.005f, 12.725f + 0.80f * effStoryH + 0.005f);
        Assert.True((apertures[4].Y1 - apertures[4].Y0) / effStoryH >= 0.53f);
        Assert.True(apertures[4].Y1 <= seg.YTop - 0.10f * effStoryH);
    }
}
