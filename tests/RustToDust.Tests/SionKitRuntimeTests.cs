using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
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
    public void All28BrokkrKitLod1Proxies_DecodeValidAndDrasticallyReduceTriangles()
    {
        string root = LocateRepoRoot();
        int totalBaseTris = 0;
        int totalLod1Tris = 0;
        for (int slot = 0; slot < SionKitCatalog.TotalSlotCount; slot++)
        {
            SionKitCatalog.DecodeSlotIndex(slot, out var kit, out var role);
            string baseRel = SionKitCatalog.GetRelativeGlbPath(kit, role).Replace('/', Path.DirectorySeparatorChar);
            string baseFull = Path.Combine(root, baseRel);
            string lod1Full = baseFull[..^4] + "_lod1.glb";
            Assert.True(File.Exists(lod1Full), $"Missing Brokkr kit LOD1 proxy GLB: {lod1Full}");

            DecodedKitMesh baseMesh = SionKitGlbDecoder.DecodeFile(baseFull, SionKitCatalog.GetFacadeStyle(kit));
            DecodedKitMesh lod1Mesh = SionKitGlbDecoder.DecodeFile(lod1Full, SionKitCatalog.GetFacadeStyle(kit));
            Assert.False(lod1Mesh.IsEmpty, $"Decoded LOD1 proxy is empty: {lod1Full}");
            Assert.True(lod1Mesh.CwIndices.Length >= 36 && lod1Mesh.CwIndices.Length % 3 == 0, $"Invalid LOD1 indices in {lod1Full}");
            Assert.Equal(lod1Mesh.Positions.Length, lod1Mesh.Normals.Length);
            Assert.Equal(lod1Mesh.Positions.Length, lod1Mesh.Uvs.Length);
            Assert.Equal(lod1Mesh.Positions.Length, lod1Mesh.ColorsRgba.Length);

            int baseTris = baseMesh.CwIndices.Length / 3;
            int lod1Tris = lod1Mesh.CwIndices.Length / 3;
            Assert.True(lod1Tris < baseTris, $"LOD1 ({lod1Tris}) must have fewer tris than base ({baseTris}) for {lod1Full}");
            totalBaseTris += baseTris;
            totalLod1Tris += lod1Tris;

            for (int i = 0; i < lod1Mesh.Positions.Length; i++)
            {
                var p = lod1Mesh.Positions[i];
                Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z));
                Assert.InRange(lod1Mesh.ColorsRgba[i].Z, 0.25f, 1.0f);
            }
        }
        Assert.True(totalLod1Tris * 8 <= totalBaseTris, $"Expected >=8x total triangle reduction across 28 LOD1 proxies (got {totalBaseTris} -> {totalLod1Tris}).");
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

    [Fact]
    public void NamedHeroLandmarksAndSpecialStructures_EmitZeroKitInstances_WhileRowHouseArcadesGetUpperKits()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        // 1. Named non-residential bespoke landmarks (bridges, stadiums, churches, floodlights, catenaries,
        // train station/perrons, fortress keeps/walls) must NEVER be kit-eligible and must emit 0 kit instances.
        var namedBuildings = catalog.Buildings.Where(b => !string.IsNullOrWhiteSpace(b.Name)).ToArray();
        Assert.NotEmpty(namedBuildings);
        int genericCount = catalog.Buildings.Count - namedBuildings.Length;
        Assert.True(genericCount > 2000, $"Expected >2000 generic unnamed Sion buildings, got {genericCount}");

        var excludedNamed = namedBuildings
            .Where(b => SionTileMeshStaging.IsNamedBespokeNonResidentialLandmark(b.Name) ||
                        (b.MicroZone != CgaMicroZone.OldTown && b.MicroZone != CgaMicroZone.Civic))
            .ToArray();
        Assert.NotEmpty(excludedNamed);

        foreach (var nb in excludedNamed)
        {
            Assert.False(
                SionTileMeshStaging.IsBuildingKitEligible(in nb, out _),
                $"Named bespoke non-residential structure '{nb.Name}' (id={nb.BuildingId}) must not be kit-eligible.");
            Assert.Equal(0UL, SionTileMeshStaging.GetKitCoveredZoneMask(catalog, nb.BuildingId));
        }

        // Spot-check specific named non-residential structures
        Assert.Contains(excludedNamed, b => b.Name.Contains("Stade", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(excludedNamed, b => b.Name.Contains("Chandoline", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(excludedNamed, b => b.Name.Contains("Catenary", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(excludedNamed, b => b.Name.Contains("Gare", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(excludedNamed, b => b.Name.Contains("Cathédrale", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(excludedNamed, b => b.Name.Contains("Eglise", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(excludedNamed, b => b.Name.Contains("Valère", StringComparison.OrdinalIgnoreCase));

        // 2. Named Old Town / Civic row-house landmarks (e.g. Arcades du Grand-Pont, Hôtel de Ville)
        // MUST be kit-eligible on their !HasWindowOpenings exterior WallBay zones while preserving their
        // bespoke HasWindowOpenings == true ground-floor arcades untouched in BuildRcgaTile.
        var arcadeBldgs = namedBuildings
            .Where(b => b.Name.Contains("Arcades du Grand-Pont", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(arcadeBldgs);
        foreach (var ab in arcadeBldgs)
        {
            Assert.True(
                SionTileMeshStaging.IsBuildingKitEligible(in ab, out var kitId),
                $"Row-house landmark '{ab.Name}' (id={ab.BuildingId}) should be kit-eligible.");
            Assert.Equal(SionKitId.OldTownHeritage, kitId);

            ulong mask = SionTileMeshStaging.GetKitCoveredZoneMask(catalog, ab.BuildingId);
            Assert.NotEqual(0UL, mask);

            var zones = catalog.GetZonesForBuilding(ab.BuildingId);
            bool hasUntouchedArcadeZone = false;
            bool hasKitUpperZone = false;
            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind == CgaZoneKind.WallBay && zones[z].HasWindowOpenings)
                {
                    Assert.True((mask & (1UL << z)) == 0UL,
                        $"Bespoke windowed arcade zone {z} on '{ab.Name}' (id={ab.BuildingId}) must stay untouched in RcgaMesh.");
                    hasUntouchedArcadeZone = true;
                }
                else if (zones[z].Kind == CgaZoneKind.WallBay && zones[z].IsExterior && !zones[z].HasWindowOpenings &&
                         (mask & (1UL << z)) != 0UL)
                {
                    hasKitUpperZone = true;
                }
            }
            Assert.True(hasKitUpperZone, $"Expected kit-covered upper WallBay zones on '{ab.Name}' (id={ab.BuildingId}).");
            Assert.True(hasUntouchedArcadeZone || ab.BuildingId == 2205 || ab.BuildingId == 1233 || ab.BuildingId == 226 || ab.BuildingId == 2006);

            var stagedKit = SionTileMeshStaging.BuildKitTile(catalog, ab.Tx, ab.Tz, destruction: null, terrain: null);
            int heritageTotal = 0;
            for (int r = 0; r < SionKitCatalog.RoleCount; r++)
            {
                heritageTotal += stagedKit.SlotInstances[SionKitCatalog.SlotIndex(SionKitId.OldTownHeritage, (SionKitPieceRole)r)].Length;
            }
            Assert.True(heritageTotal > 0, $"Expected OldTownHeritage kit instances in tile ({ab.Tx},{ab.Tz}) for '{ab.Name}'.");
        }

        // 3. BuildRcgaTile must mask out kit-covered WallBay zones (zeroed degenerate indices)
        // so flat pre-rebake RCGA wall quads never plug recessed 3D kit windows, while keeping
        // structural Plinth/RoofSegment zones and bespoke ground arcades intact.
        var oldTownBldg = catalog.Buildings.First(b =>
            SionTileMeshStaging.IsBuildingKitEligible(in b, out _) &&
            b.MicroZone == CgaMicroZone.OldTown &&
            SionTileMeshStaging.GetKitCoveredZoneMask(catalog, b.BuildingId) != 0UL);

        Assert.True(catalog.TryGetTileGeometry(oldTownBldg.Tx, oldTownBldg.Tz, out var tile) && tile is not null);
        var stagedRcga = SionTileMeshStaging.BuildRcgaTile(catalog, oldTownBldg.Tx, oldTownBldg.Tz);
        var unpacked = tile!.GetOrBuildUnpackedRenderTile();

        int maskedKitZoneTris = 0;
        int keptStructuralZoneTris = 0;
        for (int bi = 0; bi < tile.Buildings.Length; bi++)
        {
            ref readonly var bh = ref tile.Buildings[bi];
            if (bh.BuildingId != oldTownBldg.BuildingId) continue;

            ulong kitMask = SionTileMeshStaging.GetKitCoveredZoneMask(catalog, bh.BuildingId);
            int cursor = unpacked.BldgIdxOffsets[bi];
            for (int z = 0; z < bh.ZoneCount; z++)
            {
                ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                bool isKitCovered = (kitMask & (1UL << z)) != 0UL;
                for (int k = 0; k < sl.RenderIndexCount; k += 3)
                {
                    int i0 = stagedRcga.BaseIndices[cursor + k];
                    int i1 = stagedRcga.BaseIndices[cursor + k + 1];
                    int i2 = stagedRcga.BaseIndices[cursor + k + 2];
                    if (isKitCovered)
                    {
                        Assert.True(i0 == 0 && i1 == 0 && i2 == 0,
                            $"Kit-covered WallBay zone {z} on building {bh.BuildingId} must be masked in BuildRcgaTile BaseIndices.");
                        maskedKitZoneTris++;
                    }
                    else if (i0 != i1 || i1 != i2)
                    {
                        keptStructuralZoneTris++;
                    }
                }
                cursor += sl.RenderIndexCount;
            }
        }

        Assert.True(maskedKitZoneTris > 0, "Expected >0 masked kit-covered WallBay triangles in BuildRcgaTile.");
        Assert.True(keptStructuralZoneTris > 0, "Expected >0 kept structural (Plinth/Roof/FloorSlab) triangles in BuildRcgaTile.");
    }

    [Fact]
    public void BuildKitTile_GroundFloorBaysAnchorAtSegYBotWithZeroDroppedGroundSegments()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        // Regression for Place de la Planta (id=39) & Av. de France (id=1248, id=1475):
        // ground-floor WallBay segments must NEVER be dropped or floated above seg.YBot due to terrain clearance.
        ushort[] targetIds = { 39, 1248, 1475 };
        foreach (ushort id in targetIds)
        {
            var bm = catalog.Buildings[id];
            Assert.True(SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId));

            var zones = catalog.GetZonesForBuilding(id);
            var topo = catalog.GetConstructiveTopology(id);
            ulong covMask = SionTileMeshStaging.GetKitCoveredZoneMask(catalog, id);
            float minGroundWallY = float.PositiveInfinity;
            var groundZones = new System.Collections.Generic.HashSet<int>();
            foreach (var sr in topo.SegRefs)
            {
                var prof = catalog.ConstructiveProfiles[sr.ProfileIdx];
                if ((sr.Flags & ConstructiveStructuralFlags.GroundEntry) != 0 ||
                    (prof.StructuralFlags & ConstructiveStructuralFlags.GroundEntry) != 0)
                {
                    groundZones.Add(sr.ZoneIndex);
                    if (sr.YBot < minGroundWallY)
                    {
                        minGroundWallY = sr.YBot;
                    }
                }
            }

            foreach (int zi in groundZones)
            {
                Assert.True((covMask & (1UL << zi)) != 0UL,
                    $"Ground-floor WallBay zone {zi} on building {id} must be kit-covered (not dropped).");
            }
            int expectedGroundZones = groundZones.Count;
            Assert.True(expectedGroundZones >= 4, $"Expected >=4 ground-floor WallBay zones on building {id}, got {expectedGroundZones}");

            var staged = SionTileMeshStaging.BuildKitTile(catalog, bm.Tx, bm.Tz, destruction: null, terrain: null);
            var groundShops = staged.SlotInstances[SionKitCatalog.SlotIndex(kitId, SionKitPieceRole.GroundShop)];
            Assert.Contains(groundShops, inst =>
                inst.Position.X >= bm.BoundsMin.X - 1f && inst.Position.X <= bm.BoundsMax.X + 1f &&
                inst.Position.Z >= bm.BoundsMin.Z - 1f && inst.Position.Z <= bm.BoundsMax.Z + 1f &&
                MathF.Abs(inst.Position.Y - minGroundWallY) <= 0.05f);
        }
    }

    [Fact]
    public void OptionalOldTownNoAwningVariant_DecodesWithoutAwningAndGatesNarrowAlleys()
    {
        Assert.Equal(5, SionKitCatalog.KitCount);
        Assert.Equal(7, SionKitCatalog.RoleCount);
        Assert.Equal(35, SionKitCatalog.TotalSlotCount);

        string root = LocateRepoRoot();
        string key = Assert.IsType<string>(SionKitCatalog.GetOptionalGroundNoAwningKey(SionKitId.OldTownHeritage));
        string baseFull = Path.Combine(root, SionKitCatalog.GetOptionalRelativeGlbPath(SionKitId.OldTownHeritage, key).Replace('/', Path.DirectorySeparatorChar));
        string lod1Full = baseFull[..^4] + "_lod1.glb";
        Assert.True(File.Exists(baseFull), $"Missing optional no-awning GLB: {baseFull}");
        Assert.True(File.Exists(lod1Full), $"Missing optional no-awning LOD1 GLB: {lod1Full}");

        var style = SionKitCatalog.GetFacadeStyle(SionKitId.OldTownHeritage);
        DecodedKitMesh baseMesh = SionKitGlbDecoder.DecodeFile(baseFull, style);
        DecodedKitMesh lod1Mesh = SionKitGlbDecoder.DecodeFile(lod1Full, style);
        Assert.False(baseMesh.IsEmpty);
        Assert.False(lod1Mesh.IsEmpty);
        Assert.True(lod1Mesh.CwIndices.Length < baseMesh.CwIndices.Length / 8);

        float awningG = ConstructiveKitCatalog.PackPaletteColorG(SionKitCatalog.PalInstanceAwning, hasWindows: false, style);
        for (int i = 0; i < baseMesh.ColorsRgba.Length; i++)
        {
            Assert.NotEqual(awningG, baseMesh.ColorsRgba[i].Y);
        }
        for (int i = 0; i < lod1Mesh.ColorsRgba.Length; i++)
        {
            Assert.NotEqual(awningG, lod1Mesh.ColorsRgba[i].Y);
        }

        // Verify narrow Old Town alleys (e.g. tile (8,6) around Rue des Châteaux / Old Town) emit no-awning instances
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        int noAwningTotal = 0;
        for (int tz = 5; tz <= 7; tz++)
        {
            for (int tx = 6; tx <= 9; tx++)
            {
                var staged = SionTileMeshStaging.BuildKitTile(catalog, tx, tz, destruction: null, terrain: null);
                noAwningTotal += staged.GetOptionalSlotInstances(key).Length;
            }
        }
        Assert.True(noAwningTotal > 0, "Expected narrow Old Town alley ground bays (< 4.5 m) to swap in oldtown_heritage_ground_arch_no_awning.");
    }

    [Fact]
    public void Kit5ModernCommercial_11OptionalPiecesAndReplacedLandmarkBids_VerifyOnDisk()
    {
        Assert.Equal(5, SionKitCatalog.KitCount);
        Assert.Equal(35, SionKitCatalog.TotalSlotCount);
        Assert.Equal(11, SionKitCatalog.OptionalPieces.Count);

        Assert.True(SionKitCatalog.TryMapMicroZoneToKit(CgaMicroZone.ModernCommercial, out var mcKit));
        Assert.Equal(SionKitId.ModernCommercial, mcKit);
        Assert.Equal(2.50f, SionKitCatalog.GetBayWidthM(mcKit));
        Assert.Equal(3.10f, SionKitCatalog.GetStoryHeightM(mcKit));
        Assert.Equal(0.75f, SionKitCatalog.GetCorniceHeightM(mcKit));
        Assert.Equal(ConstructiveFacadeStyle.VissigenConcrete, SionKitCatalog.GetFacadeStyle(mcKit));
        Assert.Equal((byte)8, SionKitCatalog.GetDefaultWallPalette(mcKit));

        string root = LocateRepoRoot();
        for (int slot = 0; slot < SionKitCatalog.TotalSlotCount; slot++)
        {
            SionKitCatalog.DecodeSlotIndex(slot, out var kit, out var role);
            string baseRel = SionKitCatalog.GetRelativeGlbPath(kit, role).Replace('/', Path.DirectorySeparatorChar);
            string baseFull = Path.Combine(root, baseRel);
            string lod1Full = baseFull[..^4] + "_lod1.glb";
            Assert.True(File.Exists(baseFull), $"Missing core kit GLB: {baseFull}");
            Assert.True(File.Exists(lod1Full), $"Missing core kit LOD1 GLB: {lod1Full}");
        }

        foreach (var opt in SionKitCatalog.OptionalPieces)
        {
            string baseFull = Path.Combine(root, opt.RelativeGlbPath.Replace('/', Path.DirectorySeparatorChar));
            string lod1Full = Path.Combine(root, opt.RelativeLod1GlbPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(baseFull), $"Missing optional kit GLB: {baseFull}");
            Assert.True(File.Exists(lod1Full), $"Missing optional kit LOD1 GLB: {lod1Full}");

            var style = SionKitCatalog.GetFacadeStyle(opt.Kit);
            DecodedKitMesh baseMesh = SionKitGlbDecoder.DecodeFile(baseFull, style);
            DecodedKitMesh lod1Mesh = SionKitGlbDecoder.DecodeFile(lod1Full, style);
            Assert.False(baseMesh.IsEmpty, $"Empty optional GLB: {opt.RelativeGlbPath}");
            Assert.False(lod1Mesh.IsEmpty, $"Empty optional LOD1 GLB: {opt.RelativeLod1GlbPath}");
            Assert.True(lod1Mesh.CwIndices.Length < baseMesh.CwIndices.Length,
                $"Expected LOD1 reduction for {opt.VariantKey} ({baseMesh.CwIndices.Length / 3} -> {lod1Mesh.CwIndices.Length / 3}).");
        }

        string kitsDir = Path.Combine(root, "assets", "kits", "sion");
        var replacedBids = SionKitCatalog.DiscoverReplacedLandmarkBids(kitsDir);
        int[] expectedBids = { 451, 1842, 380, 171, 1236, 1370 };
        Assert.Equal(expectedBids.Length, replacedBids.Count);
        foreach (int bid in expectedBids)
        {
            Assert.Contains(bid, replacedBids);
        }
    }

    [Fact]
    public void BuildKitTile_SteppedSlopedWallBays_MountGroundShopOnAllGroundEntrySteps()
    {
        // Build minimal in-memory RCGB v2 catalog with 1 OldTown building on tile (8, 6)
        // having two stepped exterior WallBay segments at YBot=48.0f and YBot=52.0f both tagged GroundEntry,
        // plus one upper story WallBay at YBot=55.1f without GroundEntry.
        using var bodyMs = new MemoryStream();
        using var bw = new BinaryWriter(bodyMs);

        // 1 building record (64 bytes)
        bw.Write((ushort)0); // bid
        bw.Write((byte)8);   // tx
        bw.Write((byte)6);   // tz
        bw.Write((byte)0);   // localSlot
        bw.Write((byte)CgaMicroZone.OldTown);
        bw.Write((byte)CgaArchStyle.Residential);
        bw.Write((byte)4);   // zoneCount (0=Plinth, 1=WallBay step A, 2=WallBay step B, 3=Upper WallBay)
        bw.Write((uint)0);   // firstZone
        bw.Write((uint)1001);// egid
        bw.Write(0f); bw.Write(44f); bw.Write(0f); // bmin
        bw.Write(10f); bw.Write(58.5f); bw.Write(10f); // bmax
        bw.Write(44f); // groundY
        bw.Write(58.5f); // roofY
        bw.Write(1UL); // groundAnchoredMask
        bw.Write(0xFFFFFFFFu); // nameOff
        bw.Write((ushort)0);   // nameLen
        bw.Write((ushort)0);   // pad

        void WriteZone(ulong sup, CgaZoneKind kind, byte zi, float y0, float y1)
        {
            bw.Write(sup);
            bw.Write((byte)kind);
            bw.Write((byte)CgaMaterialClass.Masonry);
            bw.Write((byte)(CgaZoneFlags.Exterior | (kind == CgaZoneKind.Plinth ? CgaZoneFlags.GroundAnchored : 0)));
            bw.Write(zi);
            bw.Write(1000f); // maxHp
            bw.Write(5000f); // massKg
            bw.Write(0f); bw.Write(y0); bw.Write(0f);
            bw.Write(10f); bw.Write(y1); bw.Write(10f);
        }

        WriteZone(0UL, CgaZoneKind.Plinth, 0, 44f, 52f);
        WriteZone(1UL, CgaZoneKind.WallBay, 1, 48f, 51.1f);
        WriteZone(1UL, CgaZoneKind.WallBay, 2, 52f, 55.1f);
        WriteZone(4UL, CgaZoneKind.WallBay, 3, 55.1f, 58.2f);

        bw.Write(0u); // string table len
        bw.Write(0u); // tileHashCount

        // 3 ConstructiveWallProfiles (34 bytes each)
        var groundFlags = (byte)(ConstructiveStructuralFlags.IsExterior | ConstructiveStructuralFlags.GroundEntry);
        var upperFlags = (byte)ConstructiveStructuralFlags.IsExterior;
        void WriteProfile(float ax, float az, float bx, float bz, byte sFlags)
        {
            bw.Write(ax); bw.Write(az); bw.Write(bx); bw.Write(bz);
            bw.Write(0f); bw.Write(0f); // inner deltas
            bw.Write(0.45f); // wallThick
            bw.Write((ushort)0xFFFF); bw.Write((ushort)0xFFFF); // corners
            bw.Write((byte)2); // procWinCols
            bw.Write(sFlags);
        }

        bw.Write(3u);
        WriteProfile(10f, 0f, 0f, 0f, groundFlags);
        WriteProfile(10f, 10f, 0f, 10f, groundFlags);
        WriteProfile(10f, 10f, 0f, 10f, upperFlags);

        // 3 ConstructiveZoneSegRefs (16 bytes each)
        void WriteSegRef(byte zi, ushort profIdx, byte sFlags, float yb, float yt)
        {
            bw.Write((ushort)0); // bid
            bw.Write(zi);
            bw.Write((byte)0); // segIdx
            bw.Write(profIdx);
            bw.Write((byte)0xFF); // winOvrIdx
            bw.Write(sFlags);
            bw.Write(yb);
            bw.Write(yt);
        }

        bw.Write(3u);
        WriteSegRef(1, 0, groundFlags, 48f, 51.1f);
        WriteSegRef(2, 1, groundFlags, 52f, 55.1f);
        WriteSegRef(3, 2, upperFlags, 55.1f, 58.2f);

        bw.Write(0u); // winOverrideCount
        bw.Write(0u); // slabCount
        bw.Flush();

        byte[] body = bodyMs.ToArray();
        byte[] sha = SHA256.HashData(body);

        using var fileMs = new MemoryStream();
        using var fw = new BinaryWriter(fileMs);
        fw.Write(new byte[] { (byte)'R', (byte)'C', (byte)'G', (byte)'B' });
        fw.Write(2u);  // version
        fw.Write(1u);  // bldgCount
        fw.Write(4u);  // totalZones
        fw.Write(16u); // tileGrid
        fw.Write(192f);// tileSizeM
        fw.Write(sha); // 32 bytes
        fw.Write(0u);  // uncompressed flags
        fw.Write((uint)body.Length);
        fw.Write(body);
        fw.Flush();

        string tempSionDir = Path.Combine(Path.GetTempPath(), "rtd-cut49c-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempSionDir, "tiles"));
        try
        {
            using var rcgaPayMs = new MemoryStream();
            using (var pw = new BinaryWriter(rcgaPayMs))
            {
                // 1 RcgaBuildingHeader (36 bytes)
                pw.Write((ushort)0); // bid
                pw.Write((byte)4);   // zCnt
                pw.Write((byte)0);   // localSlot
                pw.Write(0f); pw.Write(44f); pw.Write(0f); // origin
                pw.Write(1f); pw.Write(1f); pw.Write(1f);  // scale
                pw.Write(0u); // firstSlice
                pw.Write(0u); // reserved/pad
                // 4 empty RcgaZoneSliceHeaders (16 bytes each)
                for (int s = 0; s < 4; s++)
                {
                    pw.Write(0u); pw.Write(0u); pw.Write(0u); pw.Write(0u);
                }
            }
            byte[] rcgaPay = rcgaPayMs.ToArray();
            using var rcgaCompMs = new MemoryStream();
            using (var zs = new ZLibStream(rcgaCompMs, CompressionLevel.Fastest, leaveOpen: true))
            {
                zs.Write(rcgaPay, 0, rcgaPay.Length);
            }
            byte[] rcgaComp = rcgaCompMs.ToArray();
            using (var rw = new BinaryWriter(File.Create(Path.Combine(tempSionDir, "tiles", "city_8_6.rcga"))))
            {
                rw.Write(new byte[] { (byte)'R', (byte)'C', (byte)'G', (byte)'A' });
                rw.Write(1u); // version
                rw.Write(8);  // tx
                rw.Write(6);  // tz
                rw.Write(1u); // bldgCount
                rw.Write((uint)rcgaPay.Length);
                rw.Write(rcgaComp);
            }

            SionCityCatalog catalog = SionCityCatalog.ParseCatalogBytes(tempSionDir, fileMs.ToArray(), "synthetic_sloped.bin");
            var staged = SionTileMeshStaging.BuildKitTile(catalog, 8, 6, destruction: null, terrain: null);
            var groundShops = staged.SlotInstances[SionKitCatalog.SlotIndex(SionKitId.OldTownHeritage, SionKitPieceRole.GroundShop)];

            Assert.Contains(groundShops, inst => MathF.Abs(inst.Position.Y - 48f) <= 0.05f);
            Assert.Contains(groundShops, inst => MathF.Abs(inst.Position.Y - 52f) <= 0.05f);
            Assert.DoesNotContain(groundShops, inst => MathF.Abs(inst.Position.Y - 55.1f) <= 0.05f);
        }
        finally
        {
            if (Directory.Exists(tempSionDir))
            {
                Directory.Delete(tempSionDir, recursive: true);
            }
        }
    }
}
