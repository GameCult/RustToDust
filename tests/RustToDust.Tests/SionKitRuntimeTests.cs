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
                        (b.MicroZone != CgaMicroZone.OldTown &&
                         b.MicroZone != CgaMicroZone.Civic &&
                         b.MicroZone != CgaMicroZone.ModernCommercial))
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
            var groundCands = new System.Collections.Generic.List<StagedKitInstance>();
            groundCands.AddRange(staged.SlotInstances[SionKitCatalog.SlotIndex(kitId, SionKitPieceRole.GroundShop)]);
            groundCands.AddRange(staged.SlotInstances[SionKitCatalog.SlotIndex(kitId, SionKitPieceRole.WallSolid)]);
            if (kitId == SionKitId.OldTownHeritage)
            {
                groundCands.AddRange(staged.GetOptionalSlotInstances("oldtown_heritage_ground_arcade_colonnade"));
                groundCands.AddRange(staged.GetOptionalSlotInstances("oldtown_heritage_ground_rusticated_arch"));
                groundCands.AddRange(staged.GetOptionalSlotInstances(SionKitCatalog.OldTownGroundNoAwningKey));
            }
            Assert.Contains(groundCands, inst =>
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

    [Fact]
    public void ReplacedLandmarkBids_MasksAllRenderZonesWhileKeepingCollision_AndRoofAccessoriesStageWithZoneCollapseChannel()
    {
        var sion = SionMapLoader.Load();
        var catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        // 1. Valere (bid=451) and Tourbillon (bid=1370) must have 100% of render triangles zeroed in BuildRcgaTile
        //    while preserving collision slice counts for physics, minimap, and wall breach tests.
        foreach (ushort landmarkBid in new ushort[] { 451, 1370 })
        {
            var bm = catalog.Buildings[landmarkBid];
            Assert.True(catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) && tile is not null);
            var staged = SionTileMeshStaging.BuildRcgaTile(catalog, bm.Tx, bm.Tz);
            var unpacked = tile!.GetOrBuildUnpackedRenderTile();

            int bSlot = -1;
            for (int bi = 0; bi < tile.Buildings.Length; bi++)
            {
                if (tile.Buildings[bi].BuildingId == landmarkBid)
                {
                    bSlot = bi;
                    break;
                }
            }
            Assert.True(bSlot >= 0, $"Expected building {landmarkBid} in tile ({bm.Tx},{bm.Tz}).");

            ref readonly var bh = ref tile.Buildings[bSlot];
            int cursor = unpacked.BldgIdxOffsets[bSlot];
            int colTris = 0;
            for (int z = 0; z < bh.ZoneCount; z++)
            {
                ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                colTris += sl.ColIndexCount / 3;
                for (int k = 0; k < sl.RenderIndexCount; k++)
                {
                    Assert.Equal(0, staged.BaseIndices[cursor + k]);
                }
                cursor += sl.RenderIndexCount;
            }
            Assert.True(colTris > 0, $"Replaced landmark bid={landmarkBid} must keep collision triangles intact.");
        }

        // 2. Roof accessories (dormers, Valais chimneys, rooftop HVAC) and ModernCommercial/OldTown/Ronquoz
        //    expansion pieces must emit with valid zone collapse CustomData.X and <=45% OldTown ground awnings.
        int dormerCount = 0;
        int chimneyCount = 0;
        int hvacCount = 0;
        int colonnadeCount = 0;
        int rusticatedCount = 0;
        int julietteCount = 0;
        int timberEaveCount = 0;
        int modernCommCount = 0;
        int ronquozExpansionCount = 0;
        int oldTownGroundShops = 0;
        int oldTownGroundTotal = 0;

        for (int tz = 4; tz <= 11; tz++)
        {
            for (int tx = 4; tx <= 11; tx++)
            {
                if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null) continue;
                var staged = SionTileMeshStaging.BuildKitTile(catalog, tx, tz, destruction: null, terrain: null);
                dormerCount += staged.GetOptionalSlotInstances("oldtown_heritage_roof_dormer_lucarne").Length;
                chimneyCount += staged.GetOptionalSlotInstances("oldtown_heritage_roof_chimney_valais").Length;
                hvacCount += staged.GetOptionalSlotInstances("ronquoz_industrial_roof_hvac").Length;
                colonnadeCount += staged.GetOptionalSlotInstances("oldtown_heritage_ground_arcade_colonnade").Length;
                rusticatedCount += staged.GetOptionalSlotInstances("oldtown_heritage_ground_rusticated_arch").Length;
                julietteCount += staged.GetOptionalSlotInstances("oldtown_heritage_wall_juliette_balcony").Length;
                timberEaveCount += staged.GetOptionalSlotInstances("oldtown_heritage_eave_timber_bracket").Length;
                ronquozExpansionCount += staged.GetOptionalSlotInstances("ronquoz_industrial_office_entry").Length;
                ronquozExpansionCount += staged.GetOptionalSlotInstances("ronquoz_industrial_loading_canopy").Length;
                ronquozExpansionCount += staged.GetOptionalSlotInstances("ronquoz_industrial_clerestory_bay").Length;

                for (int r = 0; r < SionKitCatalog.RoleCount; r++)
                {
                    modernCommCount += staged.SlotInstances[SionKitCatalog.SlotIndex(SionKitId.ModernCommercial, (SionKitPieceRole)r)].Length;
                }

                // Verify OldTown ground awning ratio (GroundShop vs no-awning/rusticated/colonnade) in OldTown core tiles
                if (tx is >= 6 and <= 8 && tz is >= 5 and <= 7)
                {
                    int gs = staged.SlotInstances[SionKitCatalog.SlotIndex(SionKitId.OldTownHeritage, SionKitPieceRole.GroundShop)].Length;
                    int na = staged.GetOptionalSlotInstances(SionKitCatalog.OldTownGroundNoAwningKey).Length;
                    int ru = staged.GetOptionalSlotInstances("oldtown_heritage_ground_rusticated_arch").Length;
                    int co = staged.GetOptionalSlotInstances("oldtown_heritage_ground_arcade_colonnade").Length * 2;
                    oldTownGroundShops += gs;
                    oldTownGroundTotal += gs + na + ru + co;
                }
            }
        }

        Assert.True(dormerCount > 0, "Expected pitched-roof dormer lucarnes across Sion.");
        Assert.True(chimneyCount > 0, "Expected Valais roof chimneys across Sion.");
        Assert.True(hvacCount > 0, "Expected flat-roof HVAC units across Sion.");
        Assert.True(colonnadeCount > 0, "Expected OldTown ground arcade colonnades.");
        Assert.True(rusticatedCount > 0, "Expected OldTown ground rusticated arches.");
        Assert.True(julietteCount > 0, "Expected OldTown Juliette balconies.");
        Assert.True(timberEaveCount > 0, "Expected OldTown/Clavau timber bracket eaves.");
        Assert.True(modernCommCount > 0, "Expected Kit 5 ModernCommercial instances.");
        Assert.True(ronquozExpansionCount > 0, "Expected Ronquoz industrial expansion instances.");
        Assert.True(oldTownGroundTotal > 0);
        double awningRatio = (double)oldTownGroundShops / oldTownGroundTotal;
        Assert.True(awningRatio <= 0.45, $"OldTown ground awnings must be <=45%, got {awningRatio:P1} ({oldTownGroundShops}/{oldTownGroundTotal}).");

        // Verify roof accessories vanish when their RoofSegment zone collapses
        var replacedBids = SionKitCatalog.GetReplacedLandmarkBids();
        CgaBuildingMeta bWithDormer = default;
        bool foundDormerBldg = false;
        foreach (var b in catalog.Buildings)
        {
            if (replacedBids.Contains(b.BuildingId)) continue;
            if (!SionTileMeshStaging.IsBuildingKitEligible(in b, out var k)) continue;
            if (k != SionKitId.OldTownHeritage && k != SionKitId.SwissCrepis) continue;
            bool hasKitWall = false;
            bool hasPitchedRoof = false;
            foreach (var z in catalog.GetZonesForBuilding(b.BuildingId))
            {
                if (z.Kind == CgaZoneKind.WallBay &&
                    z.MaterialClass != CgaMaterialClass.FortressStone &&
                    z.IsExterior && !z.IsOverpassDeck && !z.IsElevatedSpan)
                {
                    hasKitWall = true;
                }
                if (z.Kind == CgaZoneKind.RoofSegment &&
                    (z.BoundsMax.Y - z.BoundsMin.Y) >= 1.4f &&
                    MathF.Max(z.BoundsMax.X - z.BoundsMin.X, z.BoundsMax.Z - z.BoundsMin.Z) >= 7.0f)
                {
                    hasPitchedRoof = true;
                }
            }
            if (hasKitWall && hasPitchedRoof)
            {
                bWithDormer = b;
                foundDormerBldg = true;
                break;
            }
        }
        Assert.True(foundDormerBldg, "Expected at least one eligible OldTown/SwissCrepis pitched building.");
        var dState = new SionCityDestructionState(catalog);
        var bTileStaged = SionTileMeshStaging.BuildKitTile(catalog, bWithDormer.Tx, bWithDormer.Tz, dState, terrain: null);
        var bZones = catalog.GetZonesForBuilding(bWithDormer.BuildingId);
        ulong roofCollapseMask = 0UL;
        for (int z = 0; z < bZones.Length; z++)
        {
            if (bZones[z].Kind == CgaZoneKind.RoofSegment)
            {
                roofCollapseMask |= 1UL << z;
            }
        }
        dState.ApplyFractureState(bWithDormer.BuildingId, roofCollapseMask, roofCollapseMask);
        var afterCollapse = SionTileMeshStaging.BuildKitTile(catalog, bWithDormer.Tx, bWithDormer.Tz, dState, terrain: null);
        int beforeDormersAndChimneys =
            bTileStaged.GetOptionalSlotInstances("oldtown_heritage_roof_dormer_lucarne").Length +
            bTileStaged.GetOptionalSlotInstances("oldtown_heritage_roof_chimney_valais").Length;
        int afterDormersAndChimneys =
            afterCollapse.GetOptionalSlotInstances("oldtown_heritage_roof_dormer_lucarne").Length +
            afterCollapse.GetOptionalSlotInstances("oldtown_heritage_roof_chimney_valais").Length;
        Assert.True(beforeDormersAndChimneys > 0, "Selected pitched building tile must emit roof accessories before collapse.");
        Assert.True(
            afterDormersAndChimneys < beforeDormersAndChimneys,
            $"Collapsing RoofSegment zones on building {bWithDormer.BuildingId} must drop roof accessories ({beforeDormersAndChimneys} -> {afterDormersAndChimneys}).");
    }

    [Fact]
    public void Bid985_SuppressesInnerOccludedWallWindowSegmentsBehindGroundShopArches()
    {
        var sion = SionMapLoader.Load();
        var catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        var bm = catalog.Buildings[985];
        Assert.True(SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId));
        Assert.Equal(SionKitId.OldTownHeritage, kitId);

        var staged = SionTileMeshStaging.BuildKitTile(catalog, bm.Tx, bm.Tz, destruction: null, terrain: null);
        // Check the camera-facing ground arcade facade of bid=985 (Place des Theatres: WNW facing, N_Out ~ (-0.89, 0, 0.46))
        // Must have ZERO occluded WallWindowA/WallWindowB bays poking behind the GroundShop arches.
        foreach (var role in new[] { SionKitPieceRole.WallWindowA, SionKitPieceRole.WallWindowB })
        {
            var insts = staged.SlotInstances[SionKitCatalog.SlotIndex(kitId, role)];
            Assert.DoesNotContain(insts, inst =>
            {
                float nx = MathF.Sin(inst.YawRad);
                float nz = MathF.Cos(inst.YawRad);
                float dotPlaza = nx * -0.89f + nz * 0.46f;
                return dotPlaza > 0.97f &&
                       inst.Position.X >= -65.5f && inst.Position.X <= -54.5f &&
                       inst.Position.Z >= -240.5f && inst.Position.Z <= -220.0f &&
                       inst.Position.Y >= 51.5f && inst.Position.Y <= 55.0f;
            });
        }
    }

    [Fact]
    public void All14OldTownHeritageBrickmaps_DecodeWithValidPoolAndPaletteIds()
    {
        string root = LocateRepoRoot();
        int decodedCount = 0;

        void VerifyRbrk(string glbRelPath)
        {
            string rbrkRel = Path.ChangeExtension(glbRelPath, ".rbrk").Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.Combine(root, rbrkRel);
            Assert.True(File.Exists(fullPath), $"Missing baked OldTownHeritage brickmap: {fullPath}");

            var brickmap = SionKitBrickmapDecoder.DecodeFile(fullPath);
            Assert.NotNull(brickmap);
            Assert.True(brickmap!.OccupiedBrickCount > 0, $"Expected >0 occupied bricks in {rbrkRel}");
            Assert.Equal(3, brickmap.MipCount);
            Assert.Equal(0.02f, brickmap.VoxelSize, 4);
            Assert.True(brickmap.BoundsMax.X > brickmap.BoundsMin.X);
            Assert.True(brickmap.BoundsMax.Y > brickmap.BoundsMin.Y);
            Assert.True(brickmap.BoundsMax.Z > brickmap.BoundsMin.Z);
            Assert.True((brickmap.PoolBricksX & (brickmap.PoolBricksX - 1)) == 0);
            Assert.True((brickmap.PoolBricksY & (brickmap.PoolBricksY - 1)) == 0);
            Assert.True((brickmap.PoolBricksZ & (brickmap.PoolBricksZ - 1)) == 0);

            int nonEmptyMip0 = 0;
            for (int i = 3; i < brickmap.Mip0Rgba.Length; i += 4)
            {
                byte matId = brickmap.Mip0Rgba[i];
                Assert.True(matId == 255 || matId <= 31, $"Invalid palette ID {matId} in {rbrkRel} mip0");
                if (matId != 255) nonEmptyMip0++;
            }
            Assert.True(nonEmptyMip0 > 0, $"Expected >0 occupied voxels in {rbrkRel} mip0");

            int nonEmptyMip1 = 0;
            for (int i = 3; i < brickmap.Mip1Rgba.Length; i += 4)
            {
                byte matId = brickmap.Mip1Rgba[i];
                Assert.True(matId == 255 || matId <= 31, $"Invalid palette ID {matId} in {rbrkRel} mip1");
                if (matId != 255) nonEmptyMip1++;
            }
            Assert.True(nonEmptyMip1 > 0, $"Expected >0 occupied voxels in {rbrkRel} mip1");

            int nonEmptyMip2 = 0;
            for (int i = 3; i < brickmap.Mip2Rgba.Length; i += 4)
            {
                byte matId = brickmap.Mip2Rgba[i];
                Assert.True(matId == 255 || matId <= 31, $"Invalid palette ID {matId} in {rbrkRel} mip2");
                if (matId != 255) nonEmptyMip2++;
            }
            Assert.True(nonEmptyMip2 > 0, $"Expected >0 occupied voxels in {rbrkRel} mip2");
            decodedCount++;
        }

        for (int r = 0; r < SionKitCatalog.RoleCount; r++)
        {
            VerifyRbrk(SionKitCatalog.GetRelativeGlbPath(SionKitId.OldTownHeritage, (SionKitPieceRole)r));
        }
        foreach (var opt in SionKitCatalog.OptionalPieces)
        {
            if (opt.Kit == SionKitId.OldTownHeritage)
            {
                VerifyRbrk(opt.RelativeGlbPath);
            }
        }
        Assert.Equal(14, decodedCount);
    }

    [Fact]
    public void SionKitBrickmapDecoder_RejectsInvalidHeaderAndTruncatedPayload()
    {
        string root = LocateRepoRoot();
        string samplePath = Path.Combine(
            root,
            Path.ChangeExtension(SionKitCatalog.GetRelativeGlbPath(SionKitId.OldTownHeritage, SionKitPieceRole.WallSolid), ".rbrk")
                .Replace('/', Path.DirectorySeparatorChar));
        byte[] valid = File.ReadAllBytes(samplePath);

        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => SionKitBrickmapDecoder.DecodeBytes(badMagic, "badMagic"));

        byte[] badVersion = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badVersion.AsSpan(4, 4), 99u);
        Assert.Throws<InvalidDataException>(() => SionKitBrickmapDecoder.DecodeBytes(badVersion, "badVersion"));

        byte[] truncated = valid.AsSpan(0, valid.Length - 8).ToArray();
        Assert.Throws<InvalidDataException>(() => SionKitBrickmapDecoder.DecodeBytes(truncated, "truncated"));
    }
}
