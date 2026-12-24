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
            var sampleBldg = catalog.Buildings.First(b =>
                b.MicroZone == microZone && b.ZoneCount >= 2 &&
                SionTileMeshStaging.IsBuildingKitEligible(in b, out var kId) && kId == expectedKit &&
                catalog.GetZonesForBuilding(b.BuildingId).ToArray().Any(z => z.Kind == CgaZoneKind.WallBay && z.IsExterior));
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

        // 2. Named Old Town / Civic row-house landmarks (e.g. Arcades du Grand-Pont)
        // MUST be kit-eligible on their !HasWindowOpenings exterior WallBay zones while preserving their
        // bespoke HasWindowOpenings == true ground-floor arcades untouched in BuildRcgaTile.
        var replacedLandmarkBids = SionKitCatalog.GetReplacedLandmarkBids();
        Assert.NotEmpty(replacedLandmarkBids);
        var replacedNamed = namedBuildings.First(b => replacedLandmarkBids.Contains(b.BuildingId));
        Assert.False(
            SionTileMeshStaging.IsBuildingKitEligible(in replacedNamed, out _),
            $"Replaced hero landmark '{replacedNamed.Name}' (id={replacedNamed.BuildingId}) must be suppressed from kit staging.");

        var arcadeBldgs = namedBuildings
            .Where(b => b.Name.Contains("Arcades du Grand-Pont", StringComparison.OrdinalIgnoreCase)
                     && !replacedLandmarkBids.Contains(b.BuildingId))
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
            bool hasKitUpperZone = false;
            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind == CgaZoneKind.WallBay && zones[z].HasWindowOpenings)
                {
                    Assert.True((mask & (1UL << z)) == 0UL,
                        $"Bespoke windowed arcade zone {z} on '{ab.Name}' (id={ab.BuildingId}) must stay untouched in RcgaMesh.");
                }
                else if (zones[z].Kind == CgaZoneKind.WallBay && zones[z].IsExterior && !zones[z].HasWindowOpenings &&
                         (mask & (1UL << z)) != 0UL)
                {
                    hasKitUpperZone = true;
                }
            }
            Assert.True(hasKitUpperZone, $"Expected kit-covered upper WallBay zones on '{ab.Name}' (id={ab.BuildingId}).");

            var stagedKit = SionTileMeshStaging.BuildKitTile(catalog, ab.Tx, ab.Tz, destruction: null, terrain: null);
            int heritageTotal = 0;
            for (int r = 0; r < SionKitCatalog.RoleCount; r++)
            {
                heritageTotal += stagedKit.SlotInstances[SionKitCatalog.SlotIndex(SionKitId.OldTownHeritage, (SionKitPieceRole)r)].Length;
            }
            Assert.True(heritageTotal > 0, $"Expected OldTownHeritage kit instances in tile ({ab.Tx},{ab.Tz}) for '{ab.Name}'.");
        }

        // 3. BuildRcgaTile must mask out kit-rendered WallBay segment triangles (zeroed degenerate indices)
        //    so flat pre-rebake RCGA wall quads never plug recessed 3D kit windows, while preserving
        //    narrow/short sliver walls (< 1.65 m or < 1.85 m), unmapped < 1.0 m chain stubs, structural
        //    Plinth/RoofSegment zones, and bespoke ground arcades intact.
        var oldTownBldg = catalog.Buildings.First(b =>
            SionTileMeshStaging.IsBuildingKitEligible(in b, out _) &&
            b.MicroZone == CgaMicroZone.OldTown &&
            SionTileMeshStaging.GetKitCoveredZoneMask(catalog, b.BuildingId) != 0UL);

        Assert.True(catalog.TryGetTileGeometry(oldTownBldg.Tx, oldTownBldg.Tz, out var tile) && tile is not null);
        var stagedRcga = SionTileMeshStaging.BuildRcgaTile(catalog, oldTownBldg.Tx, oldTownBldg.Tz);
        var coveredSegments = SionTileMeshStaging.ComputeKitCoveredSegments(catalog, tile!);
        var unpacked = tile!.GetOrBuildUnpackedRenderTile();

        int maskedKitSegTris = 0;
        int keptSliverOrStubTris = 0;
        int keptStructuralZoneTris = 0;
        for (int bi = 0; bi < tile.Buildings.Length; bi++)
        {
            ref readonly var bh = ref tile.Buildings[bi];
            ulong kitMask = SionTileMeshStaging.GetKitCoveredZoneMask(catalog, bh.BuildingId);
            int cursor = unpacked.BldgIdxOffsets[bi];
            for (int z = 0; z < bh.ZoneCount; z++)
            {
                ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                bool isKitCovered = (kitMask & (1UL << z)) != 0UL;
                catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zData);
                int rTriCount = sl.RenderIndexCount / 3;
                for (int t = 0; t < rTriCount; t++)
                {
                    int k = t * 3;
                    int i0 = stagedRcga.BaseIndices[cursor + k];
                    int i1 = stagedRcga.BaseIndices[cursor + k + 1];
                    int i2 = stagedRcga.BaseIndices[cursor + k + 2];
                    if (isKitCovered)
                    {
                        bool isKitSegTri = zData.Segments.Length > 0 &&
                            zData.RenderTriSegIndex.Length == rTriCount &&
                            (uint)zData.RenderTriSegIndex[t] < (uint)zData.Segments.Length &&
                            coveredSegments.Contains(((ulong)bh.BuildingId << 24) | ((ulong)(byte)z << 16) | (uint)zData.RenderTriSegIndex[t]);
                        if (isKitSegTri)
                        {
                            Assert.True(i0 == 0 && i1 == 0 && i2 == 0,
                                $"Full-coverage kit-emitted WallBay triangle in zone {z} on building {bh.BuildingId} must be masked in BuildRcgaTile BaseIndices.");
                            maskedKitSegTris++;
                        }
                        else if (i0 != i1 || i1 != i2)
                        {
                            keptSliverOrStubTris++;
                        }
                    }
                    else if (bh.BuildingId == oldTownBldg.BuildingId && (i0 != i1 || i1 != i2))
                    {
                        keptStructuralZoneTris++;
                    }
                }
                cursor += sl.RenderIndexCount;
            }
        }

        Assert.True(maskedKitSegTris > 0, "Expected >0 masked kit-windowed WallBay triangles in BuildRcgaTile.");
        Assert.True(keptSliverOrStubTris > 0, "Expected >0 preserved sliver/stub WallBay triangles in kit-covered zones.");
        Assert.True(keptStructuralZoneTris > 0, "Expected >0 kept structural (Plinth/Roof/FloorSlab) triangles in BuildRcgaTile.");
    }

    [Fact]
    public void BuildKitTile_GroundFloorBaysAnchorAtSegYBotWithZeroDroppedGroundSegments()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        // Regression for Place de la Planta & Av. de France ModernCommercial buildings:
        // ground-floor WallBay segments must NEVER be dropped or floated above seg.YBot due to terrain clearance.
        var replaced = SionKitCatalog.GetReplacedLandmarkBids();
        ushort[] targetIds = catalog.Buildings
            .Where(b => b.MicroZone == CgaMicroZone.ModernCommercial &&
                        !replaced.Contains(b.BuildingId) &&
                        SionTileMeshStaging.IsBuildingKitEligible(in b, out _) &&
                        catalog.GetConstructiveTopology(b.BuildingId).SegRefs
                            .Where(sr => (sr.Flags & ConstructiveStructuralFlags.GroundEntry) != 0 ||
                                         (catalog.ConstructiveProfiles[sr.ProfileIdx].StructuralFlags & ConstructiveStructuralFlags.GroundEntry) != 0)
                            .Select(sr => sr.ZoneIndex).Distinct().Count() >= 4)
            .Take(3)
            .Select(b => b.BuildingId)
            .ToArray();
        Assert.NotEmpty(targetIds);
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
        string rbrkFull = Path.ChangeExtension(baseFull, ".rbrk");
        Assert.True(File.Exists(baseFull), $"Missing optional no-awning GLB: {baseFull}");
        Assert.True(File.Exists(rbrkFull), $"Missing optional no-awning brickmap: {rbrkFull}");

        var style = SionKitCatalog.GetFacadeStyle(SionKitId.OldTownHeritage);
        DecodedKitMesh baseMesh = SionKitGlbDecoder.DecodeFile(baseFull, style);
        Assert.False(baseMesh.IsEmpty);

        float awningG = ConstructiveKitCatalog.PackPaletteColorG(SionKitCatalog.PalInstanceAwning, hasWindows: false, style);
        for (int i = 0; i < baseMesh.ColorsRgba.Length; i++)
        {
            Assert.NotEqual(awningG, baseMesh.ColorsRgba[i].Y);
        }
        var noAwningBm = Assert.IsType<DecodedKitBrickmap>(SionKitBrickmapDecoder.DecodeFile(rbrkFull));
        for (int i = 3; i < noAwningBm.Mip0Rgba.Length; i += 4)
        {
            Assert.NotEqual(SionKitCatalog.PalInstanceAwning, noAwningBm.Mip0Rgba[i]);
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
            string rbrkFull = Path.ChangeExtension(baseFull, ".rbrk");
            Assert.True(File.Exists(baseFull), $"Missing core kit GLB: {baseFull}");
            Assert.False(File.Exists(lod1Full), $"Obsolete core kit LOD1 GLB should be deleted: {lod1Full}");
            Assert.True(File.Exists(rbrkFull), $"Missing core kit brickmap: {rbrkFull}");
        }

        foreach (var opt in SionKitCatalog.OptionalPieces)
        {
            string baseFull = Path.Combine(root, opt.RelativeGlbPath.Replace('/', Path.DirectorySeparatorChar));
            string lod1Full = baseFull[..^4] + "_lod1.glb";
            string rbrkFull = Path.ChangeExtension(baseFull, ".rbrk");
            Assert.True(File.Exists(baseFull), $"Missing optional kit GLB: {baseFull}");
            Assert.False(File.Exists(lod1Full), $"Obsolete optional kit LOD1 GLB should be deleted: {lod1Full}");
            Assert.True(File.Exists(rbrkFull), $"Missing optional kit brickmap: {rbrkFull}");

            var style = SionKitCatalog.GetFacadeStyle(opt.Kit);
            DecodedKitMesh baseMesh = SionKitGlbDecoder.DecodeFile(baseFull, style);
            Assert.False(baseMesh.IsEmpty, $"Empty optional GLB: {opt.RelativeGlbPath}");
        }

        string kitsDir = Path.Combine(root, "assets", "kits", "sion");
        var replacedBids = SionKitCatalog.DiscoverReplacedLandmarkBids(kitsDir);
        Assert.True(
            replacedBids.Count >= 10,
            $"Expected at least 10 replaced landmark BIDs across the 9 landmark packs, found {replacedBids.Count}.");
        SionMapData sionMap = SionMapLoader.Load();
        SionCityCatalog cityCat = Assert.IsType<SionCityCatalog>(sionMap.CityCatalog);
        var valereBldg = cityCat.Buildings.First(b => b.Name.Contains("Valère", StringComparison.OrdinalIgnoreCase));
        var tourbBldg = cityCat.Buildings.First(b => b.Name.Contains("Château de Tourbillon", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(valereBldg.BuildingId, replacedBids);
        Assert.Contains(tourbBldg.BuildingId, replacedBids);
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

        // 3 ConstructiveZoneSegRefs (18 bytes each)
        void WriteSegRef(byte zi, uint profIdx, byte sFlags, float yb, float yt)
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

        // 1. Replaced hero landmarks (e.g. Basilique de Valere and Chateau de Tourbillon) must have 100%
        //    of render triangles zeroed in BuildRcgaTile while preserving collision slice counts.
        var replacedIds = SionKitCatalog.GetReplacedLandmarkBids();
        ushort[] sampleLandmarks = catalog.Buildings
            .Where(b => replacedIds.Contains(b.BuildingId) &&
                        (b.Name.Contains("Valère", StringComparison.OrdinalIgnoreCase) ||
                         b.Name.Contains("Château de Tourbillon", StringComparison.OrdinalIgnoreCase)))
            .Select(b => b.BuildingId)
            .ToArray();
        Assert.NotEmpty(sampleLandmarks);
        foreach (ushort landmarkBid in sampleLandmarks)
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
    public void PlaceDesTheatres_SuppressesInnerOccludedWallWindowSegmentsBehindGroundShopArches()
    {
        var sion = SionMapLoader.Load();
        var catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        var replaced = SionKitCatalog.GetReplacedLandmarkBids();
        var bm = catalog.Buildings.First(b =>
            b.MicroZone == CgaMicroZone.OldTown &&
            !replaced.Contains(b.BuildingId) &&
            SionTileMeshStaging.IsBuildingKitEligible(in b, out var k) &&
            k == SionKitId.OldTownHeritage &&
            b.BoundsMin.X <= -54.5f && b.BoundsMax.X >= -65.5f &&
            b.BoundsMin.Z <= -220.0f && b.BoundsMax.Z >= -240.5f);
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
    public void All35CoreAnd11OptionalKitBrickmaps_DecodeWithValidPoolAndPaletteIds()
    {
        string root = LocateRepoRoot();
        int decodedCount = 0;

        void VerifyRbrk(string glbRelPath)
        {
            string rbrkRel = Path.ChangeExtension(glbRelPath, ".rbrk").Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.Combine(root, rbrkRel);
            Assert.True(File.Exists(fullPath), $"Missing baked kit brickmap: {fullPath}");

            var brickmap = SionKitBrickmapDecoder.DecodeFile(fullPath);
            Assert.NotNull(brickmap);
            Assert.Equal(SionKitBrickmapDecoder.Version2, brickmap!.Version);
            Assert.True(brickmap.OccupiedBrickCount > 0, $"Expected >0 occupied bricks in {rbrkRel}");
            Assert.Equal(3, brickmap.MipCount);
            Assert.Equal(0.02f, brickmap.VoxelSize, 4);
            Assert.True(brickmap.BoundsMax.X > brickmap.BoundsMin.X);
            Assert.True(brickmap.BoundsMax.Y > brickmap.BoundsMin.Y);
            Assert.True(brickmap.BoundsMax.Z > brickmap.BoundsMin.Z);
            Assert.True((brickmap.PoolBricksX & (brickmap.PoolBricksX - 1)) == 0);
            Assert.True((brickmap.PoolBricksY & (brickmap.PoolBricksY - 1)) == 0);
            Assert.True((brickmap.PoolBricksZ & (brickmap.PoolBricksZ - 1)) == 0);

            // Verify .rbrk v2 coarse_vox + 3 full-mip-chain prefiltered textures down to 1x1x1
            var expectedDims = SionKitBrickmapDecoder.ComputeCoarseMipDims(brickmap.CoarseX, brickmap.CoarseY, brickmap.CoarseZ);
            Assert.Equal(expectedDims.Length, brickmap.CoarseMipCount);
            Assert.Equal((1, 1, 1), expectedDims[^1]);
            Assert.Equal(brickmap.CoarseX * brickmap.CoarseY * brickmap.CoarseZ * 4, brickmap.CoarseVoxRgba.Length);
            Assert.Equal(expectedDims.Length, brickmap.CoarsePrefiltNrmMips.Length);
            Assert.Equal(expectedDims.Length, brickmap.CoarsePrefiltWeightsMips.Length);
            Assert.Equal(expectedDims.Length, brickmap.CoarsePrefiltFixedMips.Length);

            int nonEmptyCoarseVox = 0;
            for (int i = 3; i < brickmap.CoarseVoxRgba.Length; i += 4)
            {
                byte matId = brickmap.CoarseVoxRgba[i];
                Assert.True(matId == 255 || matId <= 31, $"Invalid palette ID {matId} in {rbrkRel} coarse_vox");
                if (matId != 255) nonEmptyCoarseVox++;
            }
            Assert.Equal(brickmap.OccupiedBrickCount, nonEmptyCoarseVox);

            for (int m = 0; m < expectedDims.Length; m++)
            {
                int expectedLen = expectedDims[m].W * expectedDims[m].H * expectedDims[m].D * 4;
                Assert.Equal(expectedLen, brickmap.CoarsePrefiltNrmMips[m].Length);
                Assert.Equal(expectedLen, brickmap.CoarsePrefiltWeightsMips[m].Length);
                Assert.Equal(expectedLen, brickmap.CoarsePrefiltFixedMips[m].Length);
            }
            // Final 1x1x1 mip must have non-zero occupancy, valid unit-length normal, and non-zero material weights/fixed RGB
            byte[] nrmLast = brickmap.CoarsePrefiltNrmMips[^1];
            byte[] wtLast = brickmap.CoarsePrefiltWeightsMips[^1];
            byte[] fxLast = brickmap.CoarsePrefiltFixedMips[^1];
            Assert.True(nrmLast[3] > 0, $"Expected non-zero 1x1x1 occupancy in {rbrkRel}");
            float nx = (nrmLast[0] / 255f) * 2f - 1f;
            float ny = (nrmLast[1] / 255f) * 2f - 1f;
            float nz = (nrmLast[2] / 255f) * 2f - 1f;
            float nLen = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            Assert.InRange(nLen, 0.85f, 1.15f);
            int totalMatWeight = wtLast[0] + wtLast[1] + wtLast[2] + fxLast[0] + fxLast[1] + fxLast[2];
            Assert.True(totalMatWeight > 0, $"Expected non-zero prefiltered weights/fixed RGB in {rbrkRel}");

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

        for (int slot = 0; slot < SionKitCatalog.TotalSlotCount; slot++)
        {
            SionKitCatalog.DecodeSlotIndex(slot, out var kit, out var role);
            VerifyRbrk(SionKitCatalog.GetRelativeGlbPath(kit, role));
        }
        foreach (var opt in SionKitCatalog.OptionalPieces)
        {
            VerifyRbrk(opt.RelativeGlbPath);
        }
        Assert.Equal(SionKitCatalog.TotalSlotCount + SionKitCatalog.OptionalPieces.Count, decodedCount);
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

    [Fact]
    public void BuildRcgaTile_And_BuildKitTile_PreserveAllSliverCornerSegmentsAcross256Tiles()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        int preservedSliverTris = 0;
        int preservedUnmappedStubTris = 0;
        int kitFallbackSliverSegs = 0;
        int droppedNonOccludedSlivers = 0;

        for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
        {
            for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
            {
                if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null)
                {
                    continue;
                }

                var stagedRcga = SionTileMeshStaging.BuildRcgaTile(catalog, tx, tz);
                var stagedKit = SionTileMeshStaging.BuildKitTile(catalog, tx, tz, destruction: null, terrain: null);
                var unpacked = tile.GetOrBuildUnpackedRenderTile();

                for (int bi = 0; bi < tile.Buildings.Length; bi++)
                {
                    ref readonly var bh = ref tile.Buildings[bi];
                    var bm = catalog.Buildings[bh.BuildingId];
                    if (!SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId))
                    {
                        continue;
                    }

                    ulong kitMask = SionTileMeshStaging.GetKitCoveredZoneMask(catalog, bh.BuildingId);
                    if (kitMask == 0UL)
                    {
                        continue;
                    }

                    int cursor = unpacked.BldgIdxOffsets[bi];
                    for (int z = 0; z < bh.ZoneCount; z++)
                    {
                        ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                        int rTriCount = sl.RenderIndexCount / 3;
                        if ((kitMask & (1UL << z)) != 0UL &&
                            catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zData) &&
                            zData.Segments.Length > 0)
                        {
                            var segHasPreservedTri = new bool[zData.Segments.Length];
                            for (int t = 0; t < rTriCount; t++)
                            {
                                int triBase = cursor + t * 3;
                                int i0 = stagedRcga.BaseIndices[triBase];
                                int i1 = stagedRcga.BaseIndices[triBase + 1];
                                int i2 = stagedRcga.BaseIndices[triBase + 2];
                                bool nonZero = i0 != i1 || i1 != i2;
                                sbyte sIdx = zData.RenderTriSegIndex.Length == rTriCount
                                    ? zData.RenderTriSegIndex[t]
                                    : (sbyte)-1;

                                if (sIdx < 0)
                                {
                                    if (nonZero)
                                    {
                                        preservedUnmappedStubTris++;
                                    }
                                }
                                else if (sIdx < zData.Segments.Length &&
                                         !SionTileMeshStaging.IsKitWindowedSegment(in zData.Segments[sIdx]))
                                {
                                    if (nonZero)
                                    {
                                        segHasPreservedTri[sIdx] = true;
                                        preservedSliverTris++;
                                    }
                                }
                            }

                            var wallSolids = stagedKit.SlotInstances[SionKitCatalog.SlotIndex(kitId, SionKitPieceRole.WallSolid)];
                            for (int si = 0; si < zData.Segments.Length; si++)
                            {
                                ref readonly var seg = ref zData.Segments[si];
                                float spanU = seg.UMax - seg.UMin;
                                float spanY = seg.YTop - seg.YBot;
                                if (SionTileMeshStaging.IsKitWindowedSegment(in seg) ||
                                    spanU < 0.05f ||
                                    spanY < 0.05f)
                                {
                                    continue;
                                }

                                if (segHasPreservedTri[si])
                                {
                                    continue;
                                }

                                Vector3 mid = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), seg.YBot, 0f);
                                bool hasWallSolid = System.Array.Exists(wallSolids, inst =>
                                    MathF.Abs(inst.Position.X - mid.X) < 0.25f &&
                                    MathF.Abs(inst.Position.Z - mid.Z) < 0.25f &&
                                    MathF.Abs(inst.Position.Y - mid.Y) < 0.25f);
                                if (hasWallSolid)
                                {
                                    kitFallbackSliverSegs++;
                                }
                                else
                                {
                                    droppedNonOccludedSlivers++;
                                }
                            }
                        }

                        cursor += sl.RenderIndexCount;
                    }
                }
            }
        }

        Assert.Equal(0, droppedNonOccludedSlivers);
        Assert.True(preservedSliverTris > 8_000, $"Expected >8k preserved sliver triangles, got {preservedSliverTris}");
        Assert.True(preservedUnmappedStubTris > 2_000, $"Expected >2k preserved unmapped <1m stub triangles, got {preservedUnmappedStubTris}");
        Assert.True(kitFallbackSliverSegs >= 0, $"Unexpected negative WallSolid fallback count: {kitFallbackSliverSegs}");
    }

    [Fact]
    public void FindOccludedInnerSegments_PartialOverlapOn30mWall_DoesNotDeleteWholeWall_AndPreservesBid155AndBid13()
    {
        // 1. Synthetic RCGB v2 test: 30.0 m exterior wall [0..30] with a 5.0 m parallel outer wall [0..5]
        //    sitting 0.15 m in front on story 0. The 30.0 m wall MUST NOT be deleted!
        using var bodyMs = new MemoryStream();
        using var bw = new BinaryWriter(bodyMs);

        bw.Write((ushort)0); // bid
        bw.Write((byte)8);   // tx
        bw.Write((byte)6);   // tz
        bw.Write((byte)0);   // localSlot
        bw.Write((byte)CgaMicroZone.OldTown);
        bw.Write((byte)CgaArchStyle.Residential);
        bw.Write((byte)3);   // zoneCount (0=Plinth, 1=30m wall, 2=5m outer arcade)
        bw.Write((uint)0);   // firstZone
        bw.Write((uint)2001);// egid
        bw.Write(0f); bw.Write(48f); bw.Write(-10f);
        bw.Write(30f); bw.Write(56.2f); bw.Write(1f);
        bw.Write(48f);
        bw.Write(56.2f);
        bw.Write(1UL);
        bw.Write(0xFFFFFFFFu);
        bw.Write((ushort)0);
        bw.Write((ushort)0);

        void WriteZone(ulong sup, CgaZoneKind kind, byte zi, float x0, float x1, float y0, float y1, float z0, float z1)
        {
            bw.Write(sup);
            bw.Write((byte)kind);
            bw.Write((byte)CgaMaterialClass.Masonry);
            bw.Write((byte)(CgaZoneFlags.Exterior | (kind == CgaZoneKind.Plinth ? CgaZoneFlags.GroundAnchored : 0)));
            bw.Write(zi);
            bw.Write(1000f);
            bw.Write(5000f);
            bw.Write(x0); bw.Write(y0); bw.Write(z0);
            bw.Write(x1); bw.Write(y1); bw.Write(z1);
        }

        WriteZone(0UL, CgaZoneKind.Plinth, 0, 0f, 30f, 48f, 50f, -10f, 0f);
        WriteZone(1UL, CgaZoneKind.WallBay, 1, 0f, 30f, 50f, 56.2f, -0.5f, 0f);
        WriteZone(1UL, CgaZoneKind.WallBay, 2, 0f, 5f, 50f, 53.1f, -0.35f, 0.15f);

        bw.Write(0u); // string table len
        bw.Write(0u); // tileHashCount

        var groundFlags = (byte)(ConstructiveStructuralFlags.IsExterior | ConstructiveStructuralFlags.GroundEntry);
        var upperFlags = (byte)ConstructiveStructuralFlags.IsExterior;
        void WriteProfile(float ax, float az, float bx, float bz, byte sFlags, byte winCols)
        {
            bw.Write(ax); bw.Write(az); bw.Write(bx); bw.Write(bz);
            bw.Write(0f); bw.Write(0f);
            bw.Write(0.45f);
            bw.Write((ushort)0xFFFF); bw.Write((ushort)0xFFFF);
            bw.Write(winCols);
            bw.Write(sFlags);
        }

        bw.Write(2u);
        WriteProfile(0f, 0f, 30f, 0f, upperFlags, 12);    // N_Out = (0, 0, 1)
        WriteProfile(0f, 0.15f, 5f, 0.15f, groundFlags, 2); // 0.15m outward in front of [0..5]

        void WriteSegRef(byte zi, uint profIdx, byte sFlags, float yb, float yt)
        {
            bw.Write((ushort)0);
            bw.Write(zi);
            bw.Write((byte)0);
            bw.Write(profIdx);
            bw.Write((byte)0xFF);
            bw.Write(sFlags);
            bw.Write(yb);
            bw.Write(yt);
        }

        bw.Write(2u);
        WriteSegRef(1, 0, upperFlags, 50f, 56.2f);
        WriteSegRef(2, 1, groundFlags, 50f, 53.1f);

        bw.Write(0u);
        bw.Write(0u);
        bw.Flush();

        byte[] body = bodyMs.ToArray();
        byte[] sha = SHA256.HashData(body);

        using var fileMs = new MemoryStream();
        using var fw = new BinaryWriter(fileMs);
        fw.Write(new byte[] { (byte)'R', (byte)'C', (byte)'G', (byte)'B' });
        fw.Write(2u);
        fw.Write(1u);
        fw.Write(3u);
        fw.Write(16u);
        fw.Write(192f);
        fw.Write(sha);
        fw.Write(0u);
        fw.Write((uint)body.Length);
        fw.Write(body);
        fw.Flush();

        string tempSionDir = Path.Combine(Path.GetTempPath(), "rtd-cut55b-partial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempSionDir, "tiles"));
        try
        {
            using var rcgaPayMs = new MemoryStream();
            using (var pw = new BinaryWriter(rcgaPayMs))
            {
                pw.Write((ushort)0);
                pw.Write((byte)3);
                pw.Write((byte)0);
                pw.Write(0f); pw.Write(48f); pw.Write(-10f);
                pw.Write(1f); pw.Write(1f); pw.Write(1f);
                pw.Write(0u);
                pw.Write(0u);
                for (int s = 0; s < 3; s++)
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
                rw.Write(1u);
                rw.Write(8);
                rw.Write(6);
                rw.Write(1u);
                rw.Write((uint)rcgaPay.Length);
                rw.Write(rcgaComp);
            }

            SionCityCatalog synCatalog = SionCityCatalog.ParseCatalogBytes(tempSionDir, fileMs.ToArray(), "synthetic_partial.bin");
            var staged = SionTileMeshStaging.BuildKitTile(synCatalog, 8, 6, destruction: null, terrain: null);

            // Collect all wall/window instances belonging to zone 1 (the 30m wall)
            var allWallInsts = new System.Collections.Generic.List<StagedKitInstance>();
            foreach (var role in new[]
            {
                SionKitPieceRole.WallWindowA,
                SionKitPieceRole.WallWindowB,
                SionKitPieceRole.WallBalcony,
                SionKitPieceRole.WallSolid,
            })
            {
                allWallInsts.AddRange(staged.SlotInstances[SionKitCatalog.SlotIndex(SionKitId.OldTownHeritage, role)]);
            }
            allWallInsts.AddRange(staged.GetOptionalSlotInstances("oldtown_heritage_wall_juliette_balcony"));

            int zone1Count = allWallInsts.Count(inst => MathF.Abs(inst.CustomData.X - (1f / 255f)) < 0.002f);
            // 12 cols * 2 stories = 24 total bays; 2 bays on story 0 [0..5] occluded => 22 bays must remain!
            Assert.True(zone1Count >= 20, $"Expected >=20 unoccluded bays on 30m wall with 5m partial overlap, got {zone1Count}");
            Assert.Contains(allWallInsts, inst =>
                MathF.Abs(inst.CustomData.X - (1f / 255f)) < 0.002f &&
                inst.Position.X > 15f &&
                MathF.Abs(inst.Position.Y - 50f) < 0.1f);
        }
        finally
        {
            if (Directory.Exists(tempSionDir))
            {
                Directory.Delete(tempSionDir, recursive: true);
            }
        }

        // 2. Real Sion catalog check on bid=155 & bid=13 (both in tile (8,9)):
        //    Verify neither building loses its long exterior walls to partial overlaps.
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        var stagedTile89 = SionTileMeshStaging.BuildKitTile(catalog, 8, 9, destruction: null, terrain: null);
        var longTile89Bids = catalog.Buildings
            .Where(b => b.Tx == 8 && b.Tz == 9 && SionTileMeshStaging.IsBuildingKitEligible(in b, out _) &&
                catalog.GetZonesForBuilding(b.BuildingId).ToArray().Any(z =>
                    z.Kind == CgaZoneKind.WallBay && z.IsExterior &&
                    catalog.TryGetConstructiveZoneData(b.BuildingId, z.ZoneIndex, out var zd) &&
                    zd.Segments.Any(s => s.UMax - s.UMin >= 20f && s.YTop - s.YBot >= SionTileMeshStaging.MinKitSegmentSpanYM)))
            .Select(b => (ushort)b.BuildingId)
            .Take(2)
            .ToArray();
        Assert.NotEmpty(longTile89Bids);
        foreach (ushort checkBid in longTile89Bids)
        {
            var bm = catalog.Buildings[checkBid];
            Assert.True(SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId));
            var zones = catalog.GetZonesForBuilding(checkBid);
            int expectedLongZonesWithBays = 0;
            int foundLongZonesWithBays = 0;

            var tileInsts = new System.Collections.Generic.List<StagedKitInstance>();
            for (int r = 0; r < SionKitCatalog.RoleCount; r++)
            {
                tileInsts.AddRange(stagedTile89.SlotInstances[SionKitCatalog.SlotIndex(kitId, (SionKitPieceRole)r)]);
            }
            if (stagedTile89.OptionalSlotInstances is not null)
            {
                foreach (var kv in stagedTile89.OptionalSlotInstances)
                {
                    tileInsts.AddRange(kv.Value);
                }
            }

            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind != CgaZoneKind.WallBay || !zones[z].IsExterior) continue;
                if (!catalog.TryGetConstructiveZoneData(checkBid, z, out var zd)) continue;
                bool hasLongSeg = false;
                for (int si = 0; si < zd.Segments.Length; si++)
                {
                    if (zd.Segments[si].UMax - zd.Segments[si].UMin >= 20f &&
                        zd.Segments[si].YTop - zd.Segments[si].YBot >= SionTileMeshStaging.MinKitSegmentSpanYM)
                    {
                        hasLongSeg = true;
                        break;
                    }
                }
                if (!hasLongSeg) continue;
                expectedLongZonesWithBays++;

                float zr = Math.Clamp(z, 0, 63) / 255f;
                bool anyBay = tileInsts.Any(inst =>
                    inst.Position.X >= bm.BoundsMin.X - 1f && inst.Position.X <= bm.BoundsMax.X + 1f &&
                    inst.Position.Z >= bm.BoundsMin.Z - 1f && inst.Position.Z <= bm.BoundsMax.Z + 1f &&
                    MathF.Abs(inst.CustomData.X - zr) < 0.002f);
                if (anyBay)
                {
                    foundLongZonesWithBays++;
                }
            }
            Assert.True(expectedLongZonesWithBays > 0);
            Assert.Equal(expectedLongZonesWithBays, foundLongZonesWithBays);
        }
    }

    [Fact]
    public void ReplacedLandmarkBids_AreNeverKitEligible_AcrossCatalog()
    {
        SionMapData sion = SionMapLoader.Load();
        var catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        var replaced = SionKitCatalog.GetReplacedLandmarkBids();
        Assert.NotEmpty(replaced);

        foreach (int bid in replaced)
        {
            if (bid < 0 || bid >= catalog.Buildings.Count)
            {
                continue;
            }
            var bm = catalog.Buildings[bid];
            Assert.False(
                SionTileMeshStaging.IsBuildingKitEligible(in bm, out _),
                $"Replaced landmark bid={bid} ('{bm.Name}', mz={bm.MicroZone}) must not be kit-eligible.");
        }
    }
}
