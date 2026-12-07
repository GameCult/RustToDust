using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class WallAssemblyRecipeTests
{
    private static string LocateRepoRoot()
    {
        string assetsRoot = AssetPathResolver.LocateAssetsRoot();
        return Directory.GetParent(assetsRoot)?.FullName
            ?? throw new DirectoryNotFoundException($"Could not locate repo root from '{assetsRoot}'.");
    }

    private static string LocateValereDir()
    {
        return AssetPathResolver.LocateSubdirectory(
            Path.Combine("materials", "valere_fortress_wall"),
            dir => File.Exists(Path.Combine(dir, "assembly_recipe.json")),
            "containing valere_fortress_wall/assembly_recipe.json");
    }

    private static (int Width, int Height) ReadPngDimensions(string pngPath)
    {
        Span<byte> hdr = stackalloc byte[24];
        using var fs = File.OpenRead(pngPath);
        int read = fs.Read(hdr);
        Assert.Equal(24, read);
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A, followed by IHDR chunk
        Assert.Equal(0x89, hdr[0]);
        Assert.Equal((byte)'P', hdr[1]);
        Assert.Equal((byte)'N', hdr[2]);
        Assert.Equal((byte)'G', hdr[3]);
        int w = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(20, 4));
        return (w, h);
    }

    [Fact]
    public void ValereAssemblyRecipe_Has84PrimitivesExactCourseSumSymmetricBondsAndMatchesDiskBudget()
    {
        string dir = LocateValereDir();
        string[] required512 = { "albedo.png", "normal.png", "orm.png", "height_joint.png" };
        string[] required256 = { "blocage_albedo.png", "blocage_normal.png", "blocage_orm.png" };
        string[] otherFiles = { "valere_moellon_chunk.glb", "assembly_recipe.json" };

        long totalBytes = 0;
        foreach (string f in required512)
        {
            string p = Path.Combine(dir, f);
            Assert.True(File.Exists(p), $"Missing {f}");
            var dims = ReadPngDimensions(p);
            Assert.Equal((512, 512), dims);
            totalBytes += new FileInfo(p).Length;
        }
        foreach (string f in required256)
        {
            string p = Path.Combine(dir, f);
            Assert.True(File.Exists(p), $"Missing {f}");
            var dims = ReadPngDimensions(p);
            Assert.Equal((256, 256), dims);
            totalBytes += new FileInfo(p).Length;
        }
        foreach (string f in otherFiles)
        {
            string p = Path.Combine(dir, f);
            Assert.True(File.Exists(p), $"Missing {f}");
            long len = new FileInfo(p).Length;
            Assert.True(len > 1024, $"Expected non-empty {f}, got {len} B");
            totalBytes += len;
        }

        Assert.True(totalBytes <= 1_572_864L,
            $"Expected assets/materials/valere_fortress_wall <= 1.50 MiB (1,572,864 B), got {totalBytes:N0} B");

        using var fs = File.OpenRead(Path.Combine(dir, "assembly_recipe.json"));
        using var doc = JsonDocument.Parse(fs);
        var root = doc.RootElement;

        Assert.Equal("valere_fortress_wall", root.GetProperty("materialId").GetString());
        Assert.Equal(1, root.GetProperty("paletteId").GetInt32());
        Assert.Equal(2.0f, root.GetProperty("cellWidthM").GetSingle(), precision: 4);
        Assert.Equal(2.0f, root.GetProperty("cellHeightM").GetSingle(), precision: 4);
        Assert.Equal(0.68f, root.GetProperty("defaultWallThicknessM").GetSingle(), precision: 4);
        Assert.Equal(0.38f, root.GetProperty("mortarBondStrength").GetSingle(), precision: 4);

        var courses = root.GetProperty("courseHeightsM");
        Assert.Equal(8, courses.GetArrayLength());
        float courseSum = 0f;
        foreach (var c in courses.EnumerateArray())
        {
            float ch = c.GetSingle();
            Assert.InRange(ch, 0.19f, 0.30f);
            courseSum += ch;
        }
        Assert.Equal(2.000f, courseSum, precision: 4);

        var primitives = root.GetProperty("primitives");
        Assert.Equal(84, primitives.GetArrayLength());

        int outerMoellon = 0, boutisse = 0, innerMoellon = 0, blocage = 0, wrapsUCount = 0;
        var seenIds = new HashSet<int>();
        var primBounds = new (string Role, float U0, float U1, float Y0, float Y1, float D0, float D1)[84];
        foreach (var p in primitives.EnumerateArray())
        {
            int id = p.GetProperty("id").GetInt32();
            Assert.True(seenIds.Add(id), $"Duplicate primitive id {id}");
            Assert.InRange(id, 0, 83);

            string role = p.GetProperty("role").GetString() ?? "";
            string variant = p.GetProperty("meshVariant").GetString() ?? "";
            float uMin = p.GetProperty("uMinM").GetSingle();
            float uMax = p.GetProperty("uMaxM").GetSingle();
            float yMin = p.GetProperty("yMinM").GetSingle();
            float yMax = p.GetProperty("yMaxM").GetSingle();
            float dMin = p.GetProperty("dMinM").GetSingle();
            float dMax = p.GetProperty("dMaxM").GetSingle();
            float mass = p.GetProperty("massKg").GetSingle();
            bool wrapsU = p.GetProperty("wrapsU").GetBoolean();
            bool anchored = p.GetProperty("anchoredToIntactNeighbor").GetBoolean();

            Assert.True(uMax > uMin && yMax > yMin && dMax > dMin, $"Invalid bounds on primitive {id}");
            Assert.True(yMin >= 0f && yMax <= 2.0f, $"Stone {id} crossed vertical cell boundary [{yMin}, {yMax}]");
            Assert.True(dMin >= -0.685f && dMax <= 0.005f, $"Stone {id} outside wall depth [{dMin}, {dMax}]");
            Assert.True(mass > 0f, $"Non-positive mass on {id}");
            Assert.Equal(wrapsU, anchored);
            if (wrapsU) wrapsUCount++;
            primBounds[id] = (role, uMin, uMax, yMin, yMax, dMin, dMax);

            switch (role)
            {
                case "outer_moellon":
                    outerMoellon++;
                    Assert.StartsWith("Moellon_", variant, StringComparison.Ordinal);
                    break;
                case "boutisse":
                    boutisse++;
                    Assert.StartsWith("Boutisse_", variant, StringComparison.Ordinal);
                    Assert.True(dMax - dMin >= 0.485f, $"Boutisse {id} depth too shallow: {dMax - dMin}");
                    break;
                case "inner_moellon":
                    innerMoellon++;
                    Assert.StartsWith("Moellon_", variant, StringComparison.Ordinal);
                    break;
                case "blocage":
                    blocage++;
                    Assert.StartsWith("Blocage_", variant, StringComparison.Ordinal);
                    break;
                default:
                    Assert.Fail($"Unexpected primitive role '{role}'");
                    break;
            }
        }

        Assert.Equal(34, outerMoellon + boutisse);
        Assert.Equal(5, boutisse);
        Assert.Equal(30, innerMoellon);
        Assert.Equal(20, blocage);
        Assert.True(wrapsUCount >= 8, $"Expected periodic wrap stones on odd courses, got {wrapsUCount}");

        // Zero-overlap invariant (<= 1.0 mm) across all 84 primitives, intra-cell and periodic ±2.0m neighbors
        (int Dx, int Dy)[] shifts = { (0, 0), (-1, 0), (1, 0), (0, -1), (0, 1) };
        float max3dOverlap = 0f;
        foreach (var sh in shifts)
        {
            float du = sh.Dx * 2.0f;
            float dy = sh.Dy * 2.0f;
            for (int i = 0; i < 84; i++)
            {
                var a = primBounds[i];
                for (int j = 0; j < 84; j++)
                {
                    if (sh.Dx == 0 && sh.Dy == 0 && j <= i) continue;
                    var b = primBounds[j];
                    float ovU = MathF.Min(a.U1, b.U1 + du) - MathF.Max(a.U0, b.U0 + du);
                    float ovY = MathF.Min(a.Y1, b.Y1 + dy) - MathF.Max(a.Y0, b.Y0 + dy);
                    float ovD = MathF.Min(a.D1, b.D1) - MathF.Max(a.D0, b.D0);
                    if (ovU > 0f && ovY > 0f && ovD > 0f)
                    {
                        float ovMin = MathF.Min(ovU, MathF.Min(ovY, ovD));
                        max3dOverlap = MathF.Max(max3dOverlap, ovMin);
                    }
                }
            }
        }
        Assert.True(max3dOverlap <= 0.001f, $"Expected max 3D primitive overlap <= 1.0mm, got {max3dOverlap * 1000f:F3}mm");

        var bonds = root.GetProperty("bonds");
        Assert.True(bonds.GetArrayLength() >= 250, $"Expected >= 250 bond edges, got {bonds.GetArrayLength()}");
        var edgePairs = new HashSet<(int, int)>();
        int boutisseTieCount = 0;
        foreach (var e in bonds.EnumerateArray())
        {
            int a = e.GetProperty("nodeA").GetInt32();
            int b = e.GetProperty("nodeB").GetInt32();
            string kind = e.GetProperty("interfaceKind").GetString() ?? "";
            float area = e.GetProperty("contactAreaM2").GetSingle();
            float factor = e.GetProperty("interfaceFactor").GetSingle();
            Assert.InRange(a, 0, 83);
            Assert.InRange(b, 0, 83);
            Assert.True(a < b, $"Bond edge ({a}, {b}) must be canonical undirected a < b");
            Assert.True(edgePairs.Add((a, b)), $"Duplicate bond edge ({a}, {b})");
            Assert.True(area > 0f, $"Non-positive contactAreaM2 on bond ({a}, {b})");
            Assert.True(factor > 0f, $"Non-positive interfaceFactor on bond ({a}, {b})");

            string ra = primBounds[a].Role;
            string rb = primBounds[b].Role;
            bool shouldBeBoutisseTie = (ra == "boutisse" && rb is "inner_moellon" or "blocage")
                || (rb == "boutisse" && ra is "inner_moellon" or "blocage");
            if (shouldBeBoutisseTie)
            {
                Assert.Equal("boutisse_tie", kind);
                Assert.Equal(1.35f, factor, precision: 4);
                boutisseTieCount++;
            }

            var mMin = e.GetProperty("mortarMinLocal");
            var mMax = e.GetProperty("mortarMaxLocal");
            float tU = mMax[0].GetSingle() - mMin[0].GetSingle();
            float tY = mMax[1].GetSingle() - mMin[1].GetSingle();
            float tD = mMax[2].GetSingle() - mMin[2].GetSingle();
            Assert.True(tU >= -1e-4f && tY >= -1e-4f && tD >= -1e-4f, $"Inverted mortar pocket on bond ({a}, {b})");
            float minThickness = MathF.Min(tU, MathF.Min(tY, tD));
            Assert.True(minThickness <= 0.0251f, $"Mortar pocket thickness {minThickness:F4}m > 0.025m on bond ({a}, {b})");
        }
        Assert.True(boutisseTieCount >= 10, $"Expected >= 10 boutisse_tie bonds, got {boutisseTieCount}");

        var boundaryLinks = root.GetProperty("boundaryLinks");
        Assert.True(boundaryLinks.GetArrayLength() >= 32, $"Expected >= 32 periodic boundary links, got {boundaryLinks.GetArrayLength()}");
        var linkSet = new HashSet<(int Dx, int Dy, int Local, int Neighbor, string Kind)>();
        foreach (var l in boundaryLinks.EnumerateArray())
        {
            int dx = l.GetProperty("neighborDx").GetInt32();
            int dy = l.GetProperty("neighborDy").GetInt32();
            int nl = l.GetProperty("nodeLocal").GetInt32();
            int nn = l.GetProperty("nodeNeighbor").GetInt32();
            string kind = l.GetProperty("interfaceKind").GetString() ?? "";
            float area = l.GetProperty("contactAreaM2").GetSingle();
            Assert.True(Math.Abs(dx) + Math.Abs(dy) == 1, $"Invalid neighbor shift ({dx}, {dy})");
            Assert.InRange(nl, 0, 83);
            Assert.InRange(nn, 0, 83);
            Assert.True(area > 0f);
            Assert.True(linkSet.Add((dx, dy, nl, nn, kind)), $"Duplicate boundary link ({dx},{dy},{nl}->{nn})");
        }
        foreach (var lk in linkSet)
        {
            Assert.True(linkSet.Contains((-lk.Dx, -lk.Dy, lk.Neighbor, lk.Local, lk.Kind)),
                $"Missing symmetric reverse boundary link for ({lk.Dx},{lk.Dy},{lk.Local}->{lk.Neighbor},{lk.Kind})");
        }

        // Verify GLB contains all 12 canonical atomic mesh names
        byte[] glbBytes = File.ReadAllBytes(Path.Combine(dir, "valere_moellon_chunk.glb"));
        Assert.True(glbBytes.Length > 20 && BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.AsSpan(0, 4)) == 0x46546C67u);
        int jsonChunkLen = BinaryPrimitives.ReadInt32LittleEndian(glbBytes.AsSpan(12, 4));
        using var glbDoc = JsonDocument.Parse(glbBytes.AsMemory(20, jsonChunkLen));
        var glbNodeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in glbDoc.RootElement.GetProperty("nodes").EnumerateArray())
        {
            if (node.TryGetProperty("name", out var nProp) && nProp.GetString() is { } nm)
            {
                glbNodeNames.Add(nm);
            }
        }
        for (int i = 0; i < 6; i++) Assert.Contains($"Moellon_{i}", glbNodeNames);
        for (int i = 0; i < 2; i++) Assert.Contains($"Boutisse_{i}", glbNodeNames);
        for (int i = 0; i < 4; i++) Assert.Contains($"Blocage_{i}", glbNodeNames);
    }

    [Fact]
    public void ReleaseScriptAndShaders_StageMaterialsAndDropProceduralFortressStone()
    {
        string repoRoot = LocateRepoRoot();
        string buildScript = File.ReadAllText(Path.Combine(repoRoot, "tools", "build_release.ps1"));
        Assert.Contains("\"materials\"", buildScript, StringComparison.Ordinal);

        string intactShader = File.ReadAllText(Path.Combine(repoRoot, "client", "sion_building_intact.gdshader"));
        string dmgShader = File.ReadAllText(Path.Combine(repoRoot, "client", "sion_building.gdshader"));

        foreach (string shader in new[] { intactShader, dmgShader })
        {
            Assert.Contains("valere_albedo_tex", shader, StringComparison.Ordinal);
            Assert.Contains("valere_normal_tex", shader, StringComparison.Ordinal);
            Assert.Contains("valere_orm_tex", shader, StringComparison.Ordinal);
            Assert.DoesNotContain("v_pal_id == 0 || v_pal_id == 1 || v_pal_id == 10 || v_pal_id == 19 || v_pal_id == 26", shader, StringComparison.Ordinal);
            Assert.DoesNotContain("v_pal_id == 1 || v_pal_id == 19 ||", shader, StringComparison.Ordinal);
        }
        Assert.Contains("valere_height_joint_tex", dmgShader, StringComparison.Ordinal);

        string mainCs = File.ReadAllText(Path.Combine(repoRoot, "client", "Main.cs"));
        Assert.DoesNotContain("\"oldtown_breach\" or \"valere_breach\"", mainCs, StringComparison.Ordinal);
        Assert.Contains("--ref-pose", mainCs, StringComparison.Ordinal);
        Assert.Contains("valere_wall_intact", mainCs, StringComparison.Ordinal);
        Assert.Contains("valere_daylight", mainCs, StringComparison.Ordinal);
    }
}
