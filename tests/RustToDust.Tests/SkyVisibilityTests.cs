using System;
using System.Numerics;
using System.Runtime.InteropServices;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests;

[Collection("SionShockSolver")]
public sealed class SkyVisibilityTests
{
    [Fact]
    public void SionRebuild_PreservesStreetFloorAndElevatesBuildings_WithExactFootprintGate()
    {
        using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
        var state = session.State;
        var city = state.SionCity!;
        var grid = new SkyVisibilityGrid();

        grid.RebuildForMap(ArenaMapKind.Sion, state.Terrain, city.Catalog, city, state.ArenaCoverBoxes);

        Assert.Equal(SkyVisibilityGrid.SionGridRes, grid.GridRes);
        Assert.Equal(SkyVisibilityGrid.SionMapSizeMeters, grid.MapSizeMeters);
        Assert.Equal(SkyVisibilityGrid.SionGridRes * SkyVisibilityGrid.SionGridRes, grid.HOccHeights.Length);
        Assert.False(grid.CollectDirtyTiles(city.Catalog, city));

        // Rue du Grand-Pont (lv95E=2593993.35, lv95N=1120356.82) & Place de la Planta (2593742.02, 1120126.19)
        var meta = state.SionMap!.Metadata;
        float grandPontX = (float)(2593993.35 - meta.CenterE);
        float grandPontZ = (float)(-(1120356.82 - meta.CenterN));
        float grandPontDem = state.Terrain.SampleBaseHeight(grandPontX, grandPontZ);
        float grandPontHOcc = grid.SampleHOccAtWorld(grandPontX, grandPontZ);
        Assert.InRange(grandPontHOcc, grandPontDem - 0.5f, grandPontDem + 0.5f);

        float plantaX = (float)(2593742.02 - meta.CenterE);
        float plantaZ = (float)(-(1120126.19 - meta.CenterN));
        float plantaDem = state.Terrain.SampleBaseHeight(plantaX, plantaZ);
        float plantaHOcc = grid.SampleHOccAtWorld(plantaX, plantaZ);
        Assert.InRange(plantaHOcc, plantaDem - 0.5f, plantaDem + 0.5f);

        // Verify an intact Old Town / Suburban building elevates H_occ near its RoofY
        CgaBuildingMeta? sampleBldg = null;
        foreach (var b in city.Catalog.Buildings)
        {
            if (b.Name.StartsWith("SBB Catenary", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if ((b.BoundsMax.X - b.BoundsMin.X) >= 8f && (b.BoundsMax.Z - b.BoundsMin.Z) >= 8f &&
                (b.RoofY - b.GroundY) >= 6f && MathF.Abs(b.BoundsMin.X) < 500f && MathF.Abs(b.BoundsMin.Z) < 500f)
            {
                float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                if (city.Catalog.IsInsideOrNearBuildingFootprintXz(cx, cz, 0f))
                {
                    sampleBldg = b;
                    break;
                }
            }
        }
        Assert.True(sampleBldg.HasValue);
        var bldg = sampleBldg.Value;
        float bx = 0.5f * (bldg.BoundsMin.X + bldg.BoundsMax.X);
        float bz = 0.5f * (bldg.BoundsMin.Z + bldg.BoundsMax.Z);
        float bDem = state.Terrain.SampleBaseHeight(bx, bz);
        float bHOcc = grid.SampleHOccAtWorld(bx, bz);
        Assert.True(bHOcc > bDem + 4f, $"Expected intact building H_occ ({bHOcc}) > terrain ({bDem}) + 4m");
    }

    [Fact]
    public void SionBuildingCollapse_EnqueuesDirtyTileAndClearsHOccVia18KiBPatch()
    {
        using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
        var state = session.State;
        var city = state.SionCity!;
        var grid = new SkyVisibilityGrid();

        grid.RebuildForMap(ArenaMapKind.Sion, state.Terrain, city.Catalog, city, state.ArenaCoverBoxes);

        // Find an isolated Suburban building whose center is strictly inside its footprint
        CgaBuildingMeta target = default;
        bool found = false;
        foreach (var b in city.Catalog.Buildings)
        {
            if (b.MicroZone != CgaMicroZone.Suburban ||
                b.Name.StartsWith("SBB Catenary", StringComparison.OrdinalIgnoreCase) ||
                (b.BoundsMax.X - b.BoundsMin.X) < 8f ||
                (b.BoundsMax.Z - b.BoundsMin.Z) < 8f ||
                (b.RoofY - b.GroundY) < 6f)
            {
                continue;
            }
            float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
            float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
            if (city.Catalog.IsInsideOrNearBuildingFootprintXz(cx, cz, 0f))
            {
                target = b;
                found = true;
                break;
            }
        }
        Assert.True(found);

        float txPos = 0.5f * (target.BoundsMin.X + target.BoundsMax.X);
        float tzPos = 0.5f * (target.BoundsMin.Z + target.BoundsMax.Z);
        float demY = state.Terrain.SampleBaseHeight(txPos, tzPos);
        float preHOcc = grid.SampleHOccAtWorld(txPos, tzPos);
        Assert.True(preHOcc > demY + 4f);

        // Collapse every zone of the target building via ApplyBlastDamage
        int prevColVer = city.ColVersion;
        for (int attempt = 0; attempt < 20 && !city.IsBuildingFullyCollapsed(target.BuildingId); attempt++)
        {
            city.ApplyBlastDamage(
                new Vector3(txPos, target.GroundY + 3f, tzPos),
                splashRadius: MathF.Max(target.BoundsMax.X - target.BoundsMin.X, target.BoundsMax.Z - target.BoundsMin.Z) + 12f,
                rawDamage: 50_000f);
        }
        Assert.True(city.IsBuildingFullyCollapsed(target.BuildingId));
        Assert.True(city.ColVersion > prevColVer);

        Assert.True(grid.CollectDirtyTiles(city.Catalog, city));
        Assert.True(grid.QueuedDirtyTileCount >= 1);

        byte[] patch = new byte[SkyVisibilityGrid.TilePatchBytes];
        bool processedTargetTile = false;
        while (grid.DequeueAndRasterizeNextDirtyTile(city.Catalog, city, patch, out int dtx, out int dtz))
        {
            if (dtx == target.Tx && dtz == target.Tz)
            {
                processedTargetTile = true;
                int px = Math.Clamp((int)MathF.Floor((txPos + grid.HalfMapSizeMeters) / SkyVisibilityGrid.TexelSizeMeters), 0, grid.GridRes - 1) - dtx * SkyVisibilityGrid.SionTileTexels;
                int pz = Math.Clamp((int)MathF.Floor((tzPos + grid.HalfMapSizeMeters) / SkyVisibilityGrid.TexelSizeMeters), 0, grid.GridRes - 1) - dtz * SkyVisibilityGrid.SionTileTexels;
                ReadOnlySpan<Half> patchHalves = MemoryMarshal.Cast<byte, Half>(patch);
                float patchedVal = (float)patchHalves[pz * SkyVisibilityGrid.SionTileTexels + px];
                Assert.InRange(patchedVal, demY - 0.5f, demY + 0.5f);
            }
        }
        Assert.True(processedTargetTile);
        Assert.False(grid.CollectDirtyTiles(city.Catalog, city));

        float postHOcc = grid.SampleHOccAtWorld(txPos, tzPos);
        Assert.InRange(postHOcc, demY - 0.5f, demY + 0.5f);

        // Verify mip & 80m halo dirty rect bounds
        SkyVisibilityGrid.ComputeDirtyMipRect(target.Tx, target.Tz, 3, grid.GridRes, out int mx, out int mz, out int mw, out int mh);
        Assert.Equal(SkyVisibilityGrid.SionTileTexels >> 3, mw);
        Assert.Equal(SkyVisibilityGrid.SionTileTexels >> 3, mh);
        Assert.True(mx >= 0 && mz >= 0);

        SkyVisibilityGrid.ComputeDirtyHorizonRect(8, 8, grid.GridRes, out int hx, out int hz, out int hw, out int hh);
        Assert.Equal(SkyVisibilityGrid.SionTileTexels + 2 * SkyVisibilityGrid.HorizonHaloTexels, hw);
        Assert.Equal(SkyVisibilityGrid.SionTileTexels + 2 * SkyVisibilityGrid.HorizonHaloTexels, hh);
        Assert.Equal(8 * SkyVisibilityGrid.SionTileTexels - SkyVisibilityGrid.HorizonHaloTexels, hx);
        Assert.Equal(8 * SkyVisibilityGrid.SionTileTexels - SkyVisibilityGrid.HorizonHaloTexels, hz);
    }

    [Fact]
    public void DesertRebuild_ElevatesCoverBoxesAndKeepsOpenDunesAtBaseTerrain()
    {
        using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
        var state = session.State;
        var grid = new SkyVisibilityGrid();

        grid.RebuildForMap(ArenaMapKind.Desert, state.Terrain, null, null, state.ArenaCoverBoxes);

        Assert.Equal(SkyVisibilityGrid.DesertGridRes, grid.GridRes);
        Assert.Equal(SkyVisibilityGrid.DesertMapSizeMeters, grid.MapSizeMeters);
        Assert.NotEmpty(state.ArenaCoverBoxes);

        // Pick a cover box wide enough to cover a 2m texel center cleanly
        ArenaBoxSpec box = default;
        bool foundBox = false;
        foreach (var b in state.ArenaCoverBoxes)
        {
            if (b.HalfX >= 2f && b.HalfZ >= 2f && b.HalfY >= 1.5f)
            {
                box = b;
                foundBox = true;
                break;
            }
        }
        Assert.True(foundBox);

        float boxCenterHOcc = grid.SampleHOccAtWorld(box.X, box.Z);
        float expectedTop = box.Y + box.HalfY;
        Assert.True(boxCenterHOcc >= expectedTop - 0.1f, $"Expected Desert cover box H_occ ({boxCenterHOcc}) >= topY ({expectedTop})");
    }

    [Fact]
    public void SionSnapshotRasterize_MatchesSynchronous18KiBPatchAndPreservesFootprintExclusion()
    {
        using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
        var state = session.State;
        var city = state.SionCity!;
        var syncGrid = new SkyVisibilityGrid();
        var snapGrid = new SkyVisibilityGrid();

        syncGrid.RebuildForMap(ArenaMapKind.Sion, state.Terrain, city.Catalog, city, state.ArenaCoverBoxes);
        snapGrid.RebuildForMap(ArenaMapKind.Sion, state.Terrain, city.Catalog, city, state.ArenaCoverBoxes);

        CgaBuildingMeta target = default;
        bool found = false;
        foreach (var b in city.Catalog.Buildings)
        {
            if (b.MicroZone != CgaMicroZone.Suburban ||
                b.Name.StartsWith("SBB Catenary", StringComparison.OrdinalIgnoreCase) ||
                (b.BoundsMax.X - b.BoundsMin.X) < 8f ||
                (b.BoundsMax.Z - b.BoundsMin.Z) < 8f ||
                (b.RoofY - b.GroundY) < 6f)
            {
                continue;
            }
            float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
            float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
            if (city.Catalog.IsInsideOrNearBuildingFootprintXz(cx, cz, 0f))
            {
                target = b;
                found = true;
                break;
            }
        }
        Assert.True(found);

        float bx = 0.5f * (target.BoundsMin.X + target.BoundsMax.X);
        float bz = 0.5f * (target.BoundsMin.Z + target.BoundsMax.Z);
        for (int attempt = 0; attempt < 20 && !city.IsBuildingFullyCollapsed(target.BuildingId); attempt++)
        {
            city.ApplyBlastDamage(
                new Vector3(bx, target.GroundY + 3f, bz),
                splashRadius: MathF.Max(target.BoundsMax.X - target.BoundsMin.X, target.BoundsMax.Z - target.BoundsMin.Z) + 12f,
                rawDamage: 50_000f);
        }
        Assert.True(city.IsBuildingFullyCollapsed(target.BuildingId));

        Assert.True(syncGrid.CollectDirtyTiles(city.Catalog, city));
        Assert.True(snapGrid.CollectDirtyTiles(city.Catalog, city));

        byte[] syncPatch = new byte[SkyVisibilityGrid.TilePatchBytes];
        byte[] snapPatch = new byte[SkyVisibilityGrid.TilePatchBytes];
        Half[] scratch = new Half[SkyVisibilityGrid.TilePatchTexels];
        int comparedTiles = 0;

        while (syncGrid.DequeueAndRasterizeNextDirtyTile(city.Catalog, city, syncPatch, out int stx, out int stz))
        {
            Assert.True(snapGrid.TryDequeueDirtyTileSnapshot(city.Catalog, city, out int ntx, out int ntz, out var masks));
            Assert.Equal(stx, ntx);
            Assert.Equal(stz, ntz);

            snapGrid.RasterizeSionTilePatchWithSnapshot(ntx, ntz, city.Catalog, masks, scratch, snapPatch);
            Assert.Equal(syncPatch, snapPatch);

            snapGrid.ApplyTilePatchToHOcc(ntx, ntz, snapPatch);
            comparedTiles++;
        }

        Assert.False(snapGrid.TryDequeueDirtyTileSnapshot(city.Catalog, city, out _, out _, out _));
        Assert.True(comparedTiles >= 1);

        // Verify street texels near Rue du Grand-Pont stay at base DEM (footprint exclusion preserved)
        var meta = state.SionMap!.Metadata;
        float grandPontX = (float)(2593993.35 - meta.CenterE);
        float grandPontZ = (float)(-(1120356.82 - meta.CenterN));
        float grandPontDem = state.Terrain.SampleBaseHeight(grandPontX, grandPontZ);
        Assert.InRange(snapGrid.SampleHOccAtWorld(grandPontX, grandPontZ), grandPontDem - 0.5f, grandPontDem + 0.5f);
    }
}
