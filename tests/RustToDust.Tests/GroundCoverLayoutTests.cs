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
        Assert.Equal(139_264, GroundCoverLayout.MaxVisibleInstances);
        Assert.Equal(8_192, GroundCoverLayout.Cmd2MaxInstances);
        Assert.Equal(3, GroundCoverLayout.IndirectCommandCount);
        Assert.Equal(60, GroundCoverLayout.IndirectBufferBytes);
        Assert.Equal(
            GroundCoverLayout.MaxVisibleInstances,
            GroundCoverLayout.Cmd0MaxInstances + GroundCoverLayout.Cmd1MaxInstances + GroundCoverLayout.Cmd2MaxInstances);

        Assert.Equal(0, GroundCoverLayout.Cmd0FirstInstance);
        Assert.Equal(GroundCoverLayout.Cmd0MaxInstances, GroundCoverLayout.Cmd1FirstInstance);
        Assert.Equal(GroundCoverLayout.Cmd1FirstInstance + GroundCoverLayout.Cmd1MaxInstances, GroundCoverLayout.Cmd2FirstInstance);
        Assert.Equal(416, GroundCoverLayout.FrameUboBytes);
        Assert.Equal(4, GroundCoverLayout.DeltaNeighborhoodCount);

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
}
