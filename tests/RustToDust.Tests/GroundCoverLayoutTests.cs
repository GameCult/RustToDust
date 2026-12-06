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
    public void IndirectCommandsAndBuffers_HaveZeroOverlap_BetweenCmd0AndCmd1()
    {
        Assert.True(GroundCoverLayout.ValidateNonOverlappingLayout());
        Assert.Equal(131_072, GroundCoverLayout.MaxVisibleInstances);
        Assert.Equal(
            GroundCoverLayout.MaxVisibleInstances,
            GroundCoverLayout.Cmd0MaxInstances + GroundCoverLayout.Cmd1MaxInstances);

        Assert.Equal(0, GroundCoverLayout.Cmd0FirstInstance);
        Assert.Equal(GroundCoverLayout.Cmd0MaxInstances, GroundCoverLayout.Cmd1FirstInstance);

        byte[] raw = GroundCoverLayout.BuildInitialIndirectBufferBytes();
        Assert.Equal(GroundCoverLayout.IndirectBufferBytes, raw.Length);
        Assert.Equal(40, raw.Length);

        var cmd0 = MemoryMarshal.Read<GroundCoverLayout.IndirectIndexedCommand>(
            raw.AsSpan(0, GroundCoverLayout.IndirectCommandStrideBytes));
        var cmd1 = MemoryMarshal.Read<GroundCoverLayout.IndirectIndexedCommand>(
            raw.AsSpan(GroundCoverLayout.IndirectCommandStrideBytes, GroundCoverLayout.IndirectCommandStrideBytes));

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

        // Verify vertex and index ranges do not collide
        Assert.True(cmd0.FirstIndex + cmd0.IndexCount <= cmd1.FirstIndex);
        Assert.True(cmd0.VertexOffset + GroundCoverLayout.Cmd0VertexCount <= cmd1.VertexOffset);
        Assert.True(cmd0.FirstInstance + GroundCoverLayout.Cmd0MaxInstances <= cmd1.FirstInstance);
        Assert.True(cmd1.FirstInstance + GroundCoverLayout.Cmd1MaxInstances <= GroundCoverLayout.MaxVisibleInstances);

        // Verify UBO & push constant std140/std430 alignment invariants
        Assert.Equal(0, GroundCoverLayout.FrameUboBytes % 16);
        Assert.Equal(0, GroundCoverLayout.CullPushConstantBytes % 16);
        Assert.True(GroundCoverLayout.MaxWindAmplitudeMeters <= 0.12f);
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

        // Inspect compiled RustToDust.Client.dll PE manifest resources if present
        string[] candidateDlls =
        {
            Path.Combine(clientDir, ".godot", "mono", "temp", "bin", "Release", "RustToDust.Client.dll"),
            Path.Combine(clientDir, ".godot", "mono", "temp", "bin", "Debug", "RustToDust.Client.dll"),
            Path.Combine(clientDir, "bin", "Release", "net8.0", "RustToDust.Client.dll"),
            Path.Combine(clientDir, "bin", "Debug", "net8.0", "RustToDust.Client.dll")
        };

        string? foundDll = null;
        foreach (string candidate in candidateDlls)
        {
            if (File.Exists(candidate))
            {
                foundDll = candidate;
                break;
            }
        }

        if (foundDll is not null)
        {
            var manifestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using FileStream fs = File.OpenRead(foundDll);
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
                    $"Expected embedded GLSL resource '{rel}' in {foundDll}, found: [{string.Join(", ", manifestNames)}]");
            }
        }
    }
}
