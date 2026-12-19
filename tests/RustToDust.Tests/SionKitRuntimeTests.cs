using System;
using System.IO;
using System.Linq;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class SionKitRuntimeTests
{
    private static string LocateRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "RustToDust.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate RustToDust.slnx ancestor directory.");
    }

    [Fact]
    public void All28BrokkrKitGlbs_DecodeWithValidGeometrySemanticPalettesAndAo()
    {
        string root = LocateRepoRoot();
        for (int slot = 0; slot < SionKitCatalog.TotalSlotCount; slot++)
        {
            SionKitCatalog.DecodeSlotIndex(slot, out var kit, out var role);
            string relPath = SionKitCatalog.GetRelativeGlbPath(kit, role).Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.Combine(root, relPath);
            Assert.True(File.Exists(fullPath), $"Missing Brokkr kit GLB: {fullPath}");

            DecodedKitMesh mesh = SionKitGlbDecoder.DecodeFile(fullPath, SionKitCatalog.GetFacadeStyle(kit));
            Assert.False(mesh.IsEmpty, $"Decoded kit GLB is empty: {relPath}");
            Assert.True(mesh.Positions.Length >= 24, $"Too few verts in {relPath}: {mesh.Positions.Length}");
            Assert.True(mesh.CwIndices.Length >= 36 && mesh.CwIndices.Length % 3 == 0, $"Invalid indices in {relPath}");
            Assert.Equal(mesh.Positions.Length, mesh.Normals.Length);
            Assert.Equal(mesh.Positions.Length, mesh.Uvs.Length);
            Assert.Equal(mesh.Positions.Length, mesh.ColorsRgba.Length);

            for (int i = 0; i < mesh.Positions.Length; i++)
            {
                var p = mesh.Positions[i];
                Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z));
                Assert.InRange(mesh.ColorsRgba[i].Z, 0.25f, 1.0f); // baked reveal AO
            }
        }
    }

    [Fact]
    public void BuildKitTile_GeneratesInstancesForAllFourVernacularKitsSkipsFortressAndSkipsCollapsedZones()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        // Verify all 4 vernacular kits produce valid instances across real Sion tiles
        var targetZones = new (CgaMicroZone MicroZone, SionKitId ExpectedKit)[]
        {
            (CgaMicroZone.OldTown, SionKitId.OldTownHeritage),
            (CgaMicroZone.Clavau, SionKitId.SwissCrepis),
            (CgaMicroZone.Vissigen, SionKitId.VissigenConcrete),
            (CgaMicroZone.Ronquoz, SionKitId.RonquozIndustrial),
        };

        foreach (var (microZone, expectedKit) in targetZones)
        {
            var sampleBldg = catalog.Buildings.First(b => b.MicroZone == microZone && b.ZoneCount >= 2);
            var staged = SionTileMeshStaging.BuildKitTile(catalog, sampleBldg.Tx, sampleBldg.Tz, destruction: null, terrain: null);

            int kitTotal = 0;
            for (int r = 0; r < SionKitCatalog.RoleCount; r++)
            {
                kitTotal += staged.SlotInstances[SionKitCatalog.SlotIndex(expectedKit, (SionKitPieceRole)r)].Length;
            }
            Assert.True(kitTotal > 0, $"Expected >0 kit instances for {expectedKit} in tile ({sampleBldg.Tx},{sampleBldg.Tz})");

            // GroundShop MUST be emitted on lowest exterior wall bays (including sloped OldTown plinth buildings)
            int groundShopCount = staged.SlotInstances[SionKitCatalog.SlotIndex(expectedKit, SionKitPieceRole.GroundShop)].Length;
            Assert.True(groundShopCount > 0, $"Expected GroundShop instances for {expectedKit} in tile ({sampleBldg.Tx},{sampleBldg.Tz})");
        }

        // Verify collapsing an exterior WallBay zone reduces kit instance count cleanly
        var oldTownBldg = catalog.Buildings.First(b =>
            b.MicroZone == CgaMicroZone.OldTown &&
            b.ZoneCount >= 3 &&
            catalog.GetZonesForBuilding(b.BuildingId).ToArray().Any(z =>
                z.Kind == CgaZoneKind.WallBay && z.IsExterior && !z.HasWindowOpenings));

        var destruction = new SionCityDestructionState(catalog);
        var intactTile = SionTileMeshStaging.BuildKitTile(catalog, oldTownBldg.Tx, oldTownBldg.Tz, destruction, terrain: null);

        var zones = catalog.GetZonesForBuilding(oldTownBldg.BuildingId);
        ulong collapseMask = 0UL;
        for (int z = 0; z < zones.Length; z++)
        {
            if (zones[z].Kind == CgaZoneKind.WallBay && zones[z].IsExterior && !zones[z].HasWindowOpenings)
            {
                collapseMask |= 1UL << z;
            }
        }
        Assert.NotEqual(0UL, collapseMask);
        destruction.ApplyFractureState(oldTownBldg.BuildingId, collapseMask, collapseMask);

        var collapsedTile = SionTileMeshStaging.BuildKitTile(catalog, oldTownBldg.Tx, oldTownBldg.Tz, destruction, terrain: null);
        Assert.True(collapsedTile.TotalInstanceCount < intactTile.TotalInstanceCount,
            $"Collapsing exterior WallBay zones on building {oldTownBldg.BuildingId} should remove its kit instances ({collapsedTile.TotalInstanceCount} vs {intactTile.TotalInstanceCount}).");

        // Verify Fortress-only tiles or Fortress buildings produce zero kit instances for Fortress
        var fortressBldgs = catalog.Buildings.Where(b => b.MicroZone == CgaMicroZone.Fortress).ToArray();
        Assert.NotEmpty(fortressBldgs);
        Assert.False(SionKitCatalog.TryMapMicroZoneToKit(CgaMicroZone.Fortress, out _));
    }
}
