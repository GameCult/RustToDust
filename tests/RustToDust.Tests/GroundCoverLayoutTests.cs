using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class GroundCoverLayoutTests
{
    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (Directory.Exists(Path.Combine(dir, "client")) &&
                Directory.Exists(Path.Combine(dir, "tests")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir) ?? string.Empty;
        }
        throw new DirectoryNotFoundException("Unable to locate RustToDust repo root from test base directory.");
    }

    [Fact]
    public void IndirectCommandsAndBuffers_HaveZeroOverlap_BetweenCmd0Cmd1AndCmd2()
    {
        Assert.True(GroundCoverLayout.ValidateNonOverlappingLayout());
        Assert.Equal(221_184, GroundCoverLayout.MaxVisibleInstances);
        Assert.Equal(131_072, GroundCoverLayout.Cmd0MaxInstances);
        Assert.Equal(8_192, GroundCoverLayout.Cmd2MaxInstances);
        Assert.Equal(3, GroundCoverLayout.IndirectCommandCount);
        Assert.Equal(60, GroundCoverLayout.IndirectBufferBytes);
        Assert.Equal(
            GroundCoverLayout.MaxVisibleInstances,
            GroundCoverLayout.Cmd0MaxInstances + GroundCoverLayout.Cmd1MaxInstances + GroundCoverLayout.Cmd2MaxInstances);

        Assert.Equal(0, GroundCoverLayout.Cmd0FirstInstance);
        Assert.Equal(GroundCoverLayout.Cmd0MaxInstances, GroundCoverLayout.Cmd1FirstInstance);
        Assert.Equal(GroundCoverLayout.Cmd1FirstInstance + GroundCoverLayout.Cmd1MaxInstances, GroundCoverLayout.Cmd2FirstInstance);
        Assert.Equal(464, GroundCoverLayout.FrameUboBytes);
        Assert.Equal(32, GroundCoverLayout.InstanceStrideBytes);
        Assert.Equal(4, GroundCoverLayout.DeltaNeighborhoodCount);

        // cut-nat2 mesh partitions: Cmd0 5-blade opaque curved tapered tuft (35v/75i), Cmd1 5-card woody crown (20v/30i), Cmd2 scree rock (8v/36i)
        Assert.Equal(0, GroundCoverLayout.Cmd0VertexOffset);
        Assert.Equal(35, GroundCoverLayout.Cmd0VertexCount);
        Assert.Equal(0, GroundCoverLayout.Cmd0FirstIndex);
        Assert.Equal(75, GroundCoverLayout.Cmd0IndexCount);

        Assert.Equal(35, GroundCoverLayout.Cmd1VertexOffset);
        Assert.Equal(20, GroundCoverLayout.Cmd1VertexCount);
        Assert.Equal(75, GroundCoverLayout.Cmd1FirstIndex);
        Assert.Equal(30, GroundCoverLayout.Cmd1IndexCount);

        Assert.Equal(55, GroundCoverLayout.Cmd2VertexOffset);
        Assert.Equal(8, GroundCoverLayout.Cmd2VertexCount);
        Assert.Equal(105, GroundCoverLayout.Cmd2FirstIndex);
        Assert.Equal(36, GroundCoverLayout.Cmd2IndexCount);

        Assert.Equal(63, GroundCoverLayout.TotalVertexCount);
        Assert.Equal(141, GroundCoverLayout.TotalIndexCount);
        Assert.InRange(GroundCoverLayout.Ring1SpacingMeters, 0.55f, 0.65f);

        byte[] raw = GroundCoverLayout.BuildInitialIndirectBufferBytes();
        Assert.Equal(GroundCoverLayout.IndirectBufferBytes, raw.Length);
        Assert.Equal(60, raw.Length);

        var cmd0 = MemoryMarshal.Read<GroundCoverLayout.IndirectIndexedCommand>(
            raw.AsSpan(0, GroundCoverLayout.IndirectCommandStrideBytes));
        var cmd1 = MemoryMarshal.Read<GroundCoverLayout.IndirectIndexedCommand>(
            raw.AsSpan(GroundCoverLayout.IndirectCommandStrideBytes, GroundCoverLayout.IndirectCommandStrideBytes));
        var cmd2 = MemoryMarshal.Read<GroundCoverLayout.IndirectIndexedCommand>(
            raw.AsSpan(GroundCoverLayout.IndirectCommandStrideBytes * 2, GroundCoverLayout.IndirectCommandStrideBytes));

        Assert.Equal((uint)GroundCoverLayout.Cmd0IndexCount, cmd0.IndexCount);
        Assert.Equal(0u, cmd0.InstanceCount);
        Assert.Equal((uint)GroundCoverLayout.Cmd0FirstIndex, cmd0.FirstIndex);
        Assert.Equal(GroundCoverLayout.Cmd0VertexOffset, cmd0.VertexOffset);
        Assert.Equal((uint)GroundCoverLayout.Cmd0FirstInstance, cmd0.FirstInstance);

        Assert.Equal((uint)GroundCoverLayout.Cmd1IndexCount, cmd1.IndexCount);
        Assert.Equal(0u, cmd1.InstanceCount);
        Assert.Equal((uint)GroundCoverLayout.Cmd1FirstIndex, cmd1.FirstIndex);
        Assert.Equal(GroundCoverLayout.Cmd1VertexOffset, cmd1.VertexOffset);
        Assert.Equal((uint)GroundCoverLayout.Cmd1FirstInstance, cmd1.FirstInstance);

        Assert.Equal((uint)GroundCoverLayout.Cmd2IndexCount, cmd2.IndexCount);
        Assert.Equal(0u, cmd2.InstanceCount);
        Assert.Equal((uint)GroundCoverLayout.Cmd2FirstIndex, cmd2.FirstIndex);
        Assert.Equal(GroundCoverLayout.Cmd2VertexOffset, cmd2.VertexOffset);
        Assert.Equal((uint)GroundCoverLayout.Cmd2FirstInstance, cmd2.FirstInstance);

        Assert.True(cmd0.FirstIndex + cmd0.IndexCount <= cmd1.FirstIndex);
        Assert.True(cmd1.FirstIndex + cmd1.IndexCount <= cmd2.FirstIndex);
        Assert.True(cmd2.FirstIndex + cmd2.IndexCount <= GroundCoverLayout.TotalIndexCount);
        Assert.True(cmd0.VertexOffset + GroundCoverLayout.Cmd0VertexCount <= cmd1.VertexOffset);
        Assert.True(cmd1.VertexOffset + GroundCoverLayout.Cmd1VertexCount <= cmd2.VertexOffset);
        Assert.True(cmd2.VertexOffset + GroundCoverLayout.Cmd2VertexCount <= GroundCoverLayout.TotalVertexCount);
        Assert.True(cmd0.FirstInstance + GroundCoverLayout.Cmd0MaxInstances <= cmd1.FirstInstance);
        Assert.True(cmd1.FirstInstance + GroundCoverLayout.Cmd1MaxInstances <= cmd2.FirstInstance);
        Assert.True(cmd2.FirstInstance + GroundCoverLayout.Cmd2MaxInstances <= GroundCoverLayout.MaxVisibleInstances);

        Assert.Equal(0, GroundCoverLayout.FrameUboBytes % 16);
        Assert.Equal(0, GroundCoverLayout.CullPushConstantBytes % 16);
        Assert.True(GroundCoverLayout.MaxWindAmplitudeMeters <= 0.12f);
    }

    [Fact]
    public void ResolveSurfaceHeight_HandlesDesertAbsoluteAndSionAdditiveDeltas()
    {
        // Desert canyon (-12m base, unscarred delta_height.r == -12m): MUST stay -12m with craterDelta == 0 (never -24m / never culled)
        float hCanyon = GroundCoverLayout.ResolveSurfaceHeight(isSion: false, baseH: -12.0f, hasDelta: true, deltaSample: -12.0f, out float cdCanyon);
        Assert.Equal(-12.0f, hCanyon, 1e-4f);
        Assert.Equal(0.0f, cdCanyon, 1e-4f);

        // Desert mesa (+35m base, unscarred delta_height.r == +35m): MUST stay +35m (never doubled to +70m!)
        float hMesa = GroundCoverLayout.ResolveSurfaceHeight(isSion: false, baseH: 35.0f, hasDelta: true, deltaSample: 35.0f, out float cdMesa);
        Assert.Equal(35.0f, hMesa, 1e-4f);
        Assert.Equal(0.0f, cdMesa, 1e-4f);

        // Desert crater (-1.5m crater on +10m dune -> delta_height.r == +8.5m)
        float hDesertCrater = GroundCoverLayout.ResolveSurfaceHeight(isSion: false, baseH: 10.0f, hasDelta: true, deltaSample: 8.5f, out float cdDesertCrater);
        Assert.Equal(8.5f, hDesertCrater, 1e-4f);
        Assert.Equal(-1.5f, cdDesertCrater, 1e-4f);

        // Sion crater (-0.5m additive delta on 120m hillside)
        float hSionCrater = GroundCoverLayout.ResolveSurfaceHeight(isSion: true, baseH: 120.0f, hasDelta: true, deltaSample: -0.5f, out float cdSionCrater);
        Assert.Equal(119.5f, hSionCrater, 1e-4f);
        Assert.Equal(-0.5f, cdSionCrater, 1e-4f);

        // Unbaked tile fallback
        float hUnbaked = GroundCoverLayout.ResolveSurfaceHeight(isSion: true, baseH: 48.0f, hasDelta: false, deltaSample: -99.0f, out float cdUnbaked);
        Assert.Equal(48.0f, hUnbaked, 1e-4f);
        Assert.Equal(0.0f, cdUnbaked, 1e-4f);
    }

    [Fact]
    public void ComputeDeltaNeighborhoodOrigin_CoversTileCornersAndArenaEdges()
    {
        // Desert 8x8 (halfExtent=768, tileSize=192): border at (0, 0) between tiles [3,4]
        GroundCoverLayout.ComputeDeltaNeighborhoodOrigin(0f, 0f, 768f, 192f, 8, out int tx0, out int tz0);
        Assert.Equal(3, tx0);
        Assert.Equal(3, tz0);

        // 5m inside tile 4 near border (5, -5) still selects [3..4]x[3..4] covering both sides of the boundary
        GroundCoverLayout.ComputeDeltaNeighborhoodOrigin(5f, -5f, 768f, 192f, 8, out tx0, out tz0);
        Assert.Equal(3, tx0);
        Assert.Equal(3, tz0);

        // Negative corner clamp
        GroundCoverLayout.ComputeDeltaNeighborhoodOrigin(-755f, -755f, 768f, 192f, 8, out tx0, out tz0);
        Assert.Equal(0, tx0);
        Assert.Equal(0, tz0);

        // Positive corner clamp
        GroundCoverLayout.ComputeDeltaNeighborhoodOrigin(755f, 755f, 768f, 192f, 8, out tx0, out tz0);
        Assert.Equal(6, tx0);
        Assert.Equal(6, tz0);

        // Sion 16x16 (halfExtent=1536, tileSize=192): near (192, -384)
        GroundCoverLayout.ComputeDeltaNeighborhoodOrigin(192f, -384f, 1536f, 192f, 16, out tx0, out tz0);
        Assert.Equal(8, tx0);
        Assert.Equal(5, tz0);
    }

    [Fact]
    public void GlslShaders_ExistOnDisk_AndAreEmbeddedInClientManifestWhenBuilt()
    {
        string repoRoot = FindRepoRoot();
        string clientDir = Path.Combine(repoRoot, "client");

        string[] expectedRelPaths =
        {
            "shaders/ground_cover_cull.glsl",
            "shaders/ground_cover_indirect_vert.glsl",
            "shaders/ground_cover_indirect_frag.glsl"
        };

        foreach (string rel in expectedRelPaths)
        {
            string fullPath = Path.Combine(clientDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing GLSL shader on disk: {fullPath}");
            string text = File.ReadAllText(fullPath);
            Assert.Contains("#version 450", text, StringComparison.Ordinal);
        }

        string obsoleteShader = Path.Combine(clientDir, "ground_cover.gdshader");
        Assert.False(File.Exists(obsoleteShader), $"Obsolete shader still exists: {obsoleteShader}");

        // Negative check: obsolete procedural shrub blob cutout must be deleted; Cmd 0 opaque blades never invoke discard (only isShrub branch)
        string fragText = File.ReadAllText(Path.Combine(clientDir, "shaders", "ground_cover_indirect_frag.glsl"));
        Assert.DoesNotContain("evalShrubAlpha", fragText, StringComparison.Ordinal);
        Assert.Contains("if (isShrub)", fragText, StringComparison.Ordinal);
        Assert.Contains("isOpaqueBlade", fragText, StringComparison.Ordinal);
        Assert.Contains("sampler2DArray u_foliageAlbedoArr", fragText, StringComparison.Ordinal);
        Assert.Contains("sampler2DArray u_foliageNormalArr", fragText, StringComparison.Ordinal);
        Assert.Contains("sampler2DArray u_foliageOrmtArr", fragText, StringComparison.Ordinal);

        string cullText = File.ReadAllText(Path.Combine(clientDir, "shaders", "ground_cover_cull.glsl"));
        Assert.Contains("u_vegDensityTex", cullText, StringComparison.Ordinal);

        string csprojText = File.ReadAllText(Path.Combine(clientDir, "RustToDust.Client.csproj"));
        Assert.Contains("Include=\"**\\*.glsl\"", csprojText, StringComparison.OrdinalIgnoreCase);

        // Inspect newest compiled RustToDust.Client.dll PE manifest resources if present
        string[] candidateDlls =
        {
            Path.Combine(clientDir, ".godot", "mono", "temp", "bin", "Release", "RustToDust.Client.dll"),
            Path.Combine(clientDir, ".godot", "mono", "temp", "bin", "Debug", "RustToDust.Client.dll"),
            Path.Combine(clientDir, "bin", "Release", "net8.0", "RustToDust.Client.dll"),
            Path.Combine(clientDir, "bin", "Debug", "net8.0", "RustToDust.Client.dll")
        };

        var existingDlls = new List<string>();
        foreach (string candidate in candidateDlls)
        {
            if (File.Exists(candidate))
            {
                existingDlls.Add(candidate);
            }
        }
        existingDlls.Sort((a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));

        if (existingDlls.Count > 0)
        {
            string newestDll = existingDlls[0];
            var manifestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using FileStream fs = File.OpenRead(newestDll);
            using var pe = new PEReader(fs);
            MetadataReader md = pe.GetMetadataReader();
            foreach (ManifestResourceHandle handle in md.ManifestResources)
            {
                ManifestResource res = md.GetManifestResource(handle);
                string name = md.GetString(res.Name).Replace('\\', '/');
                manifestNames.Add(name);
            }

            foreach (string rel in expectedRelPaths)
            {
                Assert.True(
                    manifestNames.Contains(rel),
                    $"Expected embedded GLSL resource '{rel}' in {newestDll}, found: [{string.Join(", ", manifestNames)}]");
            }
        }
    }

    [Fact]
    public void GetTierRingParams_EnforcesMonotonicQualityTiers_AndClampsOutOfRange()
    {
        var med = GroundCoverLayout.GetTierRingParams(0);
        var high = GroundCoverLayout.GetTierRingParams(1);
        var ultra = GroundCoverLayout.GetTierRingParams(2);

        Assert.Equal((0.65f, 135f, 480f, 1150f), med);
        Assert.Equal((1.00f, 185f, 600f, 1350f), high);
        Assert.Equal((1.20f, 210f, 720f, 1450f), ultra);

        Assert.True(med.DensityKeep < high.DensityKeep && high.DensityKeep <= ultra.DensityKeep);
        Assert.True(med.Ring1MaxM < high.Ring1MaxM && high.Ring1MaxM <= ultra.Ring1MaxM);
        Assert.True(med.Ring2MaxM < high.Ring2MaxM && high.Ring2MaxM <= ultra.Ring2MaxM);
        Assert.True(med.Ring3MaxM < high.Ring3MaxM && high.Ring3MaxM <= ultra.Ring3MaxM);

        // Clamping guard
        Assert.Equal(med, GroundCoverLayout.GetTierRingParams(-5));
        Assert.Equal(ultra, GroundCoverLayout.GetTierRingParams(99));
    }

    [Fact]
    public void BotanicalAtlasAssets_ExistWithValidManifest_AndRescaleMipAlphaPreservesCoverage()
    {
        string repoRoot = FindRepoRoot();
        string atlasDir = Path.Combine(repoRoot, "assets", "materials", "ground_cover");
        string manifestPath = Path.Combine(atlasDir, "manifest.json");
        Assert.True(File.Exists(manifestPath), $"Missing botanical atlas manifest: {manifestPath}");

        GroundCoverAtlasManifest manifest = GroundCoverLayout.ParseAtlasManifestJson(File.ReadAllText(manifestPath));
        Assert.Equal(1, manifest.Version);
        Assert.Equal(1024, manifest.SheetWidth);
        Assert.Equal(1024, manifest.SheetHeight);
        Assert.Equal(4, manifest.Cols);
        Assert.Equal(2, manifest.Rows);
        Assert.Equal(256, manifest.TileWidth);
        Assert.Equal(512, manifest.TileHeight);
        Assert.Equal(8, manifest.LayerCount);

        string[] files = { manifest.Files.Albedo, manifest.Files.Normal, manifest.Files.Ormt };
        long totalBytes = new FileInfo(manifestPath).Length;
        foreach (string f in files)
        {
            string full = Path.Combine(atlasDir, f);
            Assert.True(File.Exists(full), $"Missing botanical atlas PNG: {full}");
            totalBytes += new FileInfo(full).Length;
        }
        Assert.True(totalBytes <= 4L * 1024 * 1024, $"Botanical atlas exceeds 4 MiB budget: {totalBytes} bytes");

        Assert.Throws<InvalidDataException>(() => GroundCoverLayout.ParseAtlasManifestJson("{\"version\":99}"));

        // Synthetic 4x4 mip 0 (50% opaque vertical blades) + averaged 2x2 mip 1 (all alpha=80 < cutoff 112)
        // Castano rescaler must lift mip 1 alpha so blades do not vanish at mid-range
        byte[] mipBytes = new byte[(4 * 4 + 2 * 2 + 1 * 1) * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int idx = (y * 4 + x) * 4;
                mipBytes[idx + 3] = (x % 2 == 0) ? (byte)220 : (byte)0;
            }
        }
        int mip1Off = 4 * 4 * 4;
        for (int i = 0; i < 4; i++)
        {
            mipBytes[mip1Off + i * 4 + 3] = (byte)(i < 2 ? 96 : 48);
        }
        mipBytes[(4 * 4 + 2 * 2) * 4 + 3] = 72;

        bool changed = GroundCoverLayout.RescaleRgba8MipChainAlphaCoverage(mipBytes, 4, 4, 3, 0.44f);
        Assert.True(changed);
        Assert.True(mipBytes[mip1Off + 3] >= 112, $"Expected rescaled mip-1 blade texel >= 112, got {mipBytes[mip1Off + 3]}");
    }

    [Fact]
    public void ValaisSteppeSpeciesPrevalence_MatchesOperatorBotanicalRuling()
    {
        int grass = 0;
        int weeds = 0;
        int floral = 0;
        const int n = 10_000;
        var rng = new Random(20261224);

        for (int i = 0; i < n; i++)
        {
            float speciesRnd = (float)rng.NextDouble();
            // Simulate 2-octave valueNoise distribution (~mean 0.50, std ~0.16): ~12% above 0.68
            float floraPatch = ((float)rng.NextDouble() + (float)rng.NextDouble() + (float)rng.NextDouble()) / 3.0f;
            bool isVerge = (i % 5 == 0); // 20% rocky/roadside verge
            var sp = GroundCoverLayout.ClassifyValaisSteppeSpecies(speciesRnd, floraPatch, isVerge);
            switch (sp)
            {
                case GroundCoverLayout.ValaisSteppeSpecies.DrySteppeGrass: grass++; break;
                case GroundCoverLayout.ValaisSteppeSpecies.ShaggyWeedStalk: weeds++; break;
                case GroundCoverLayout.ValaisSteppeSpecies.FaintFloralSpeck: floral++; break;
            }
        }

        double grassPct = grass * 100.0 / n;
        double weedPct = weeds * 100.0 / n;
        double floralPct = floral * 100.0 / n;

        Assert.InRange(grassPct, 80.0, 86.0);
        Assert.InRange(weedPct, 12.0, 16.5);
        Assert.InRange(floralPct, 0.3, 2.0);
    }

    [Fact]
    public void CuratedFoliageMaterialTaming_TargetsOnlyBotanicalMaterials_AndClampsToValaisRange()
    {
        // Botanical foliage materials MUST match
        Assert.True(GroundCoverLayout.IsCuratedFoliageMaterial("MidiPlaneLeaf"));
        Assert.True(GroundCoverLayout.IsCuratedFoliageMaterial("WeepingBirchTip"));
        Assert.True(GroundCoverLayout.IsCuratedFoliageMaterial("DeodarCedarMid"));
        Assert.True(GroundCoverLayout.IsCuratedFoliageMaterial("VissigenLindenLeaf"));
        Assert.True(GroundCoverLayout.IsCuratedFoliageMaterial("BoxwoodHedge"));
        Assert.True(GroundCoverLayout.IsCuratedFoliageMaterial("foliage_shrub"));
        Assert.True(GroundCoverLayout.IsCuratedFoliageMaterial("ornamental_grass"));

        // Non-foliage stone, bark, glass, metal, lamps, cars, gold leaf MUST NOT match
        Assert.False(GroundCoverLayout.IsCuratedFoliageMaterial("hdv_gold_leaf"));
        Assert.False(GroundCoverLayout.IsCuratedFoliageMaterial("CedarBark"));
        Assert.False(GroundCoverLayout.IsCuratedFoliageMaterial("ValaisGranite"));
        Assert.False(GroundCoverLayout.IsCuratedFoliageMaterial("window_glass"));
        Assert.False(GroundCoverLayout.IsCuratedFoliageMaterial("lamp_glow"));
        Assert.False(GroundCoverLayout.IsCuratedFoliageMaterial("signal_green"));
        Assert.False(GroundCoverLayout.IsCuratedFoliageMaterial("SwissWroughtIron"));
        Assert.False(GroundCoverLayout.IsCuratedFoliageMaterial("gare_canopy_glass"));

        // Bright neon WeepingBirchTip [0.34, 0.44, 0.068] must compress into sunlit matte Valais [0.038..0.145] linear
        var (r, g, b) = GroundCoverLayout.TameValaisFoliageLinearColor(0.34f, 0.44f, 0.068f, hasEmbeddedAlbedoTexture: false);
        Assert.InRange(r, 0.038f, 0.135f);
        Assert.InRange(g, 0.048f, 0.145f);
        Assert.InRange(b, 0.026f, 0.096f);
    }
}
