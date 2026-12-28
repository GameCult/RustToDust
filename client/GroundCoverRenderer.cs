using System;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Thin scene controller for the GPU-indirect foliage compositor pass (<see cref="GroundCoverCompositorEffect"/>).
/// Owns the baked 1024x1024 building footprint exclusion texture and pushes terrain, map-mask,
/// 2x2 delta-tile neighborhood, and <see cref="AtmosphereSystem"/> parameters into the <c>PostOpaque</c> compositor effect.
/// </summary>
public partial class GroundCoverRenderer : Node3D
{
    private const int ExclTexSize = 1024;

    private ImageTexture? _bldgExclTex;
    private ImageTexture? _blankExclTex;
    private ImageTexture? _vegDensityTex;
    private ImageTexture? _blankVegDensityTex;
    private bool _hasVegDensityTex;
    private string? _builtForDir;
    private string? _vegBuiltForDir;
    private int _qualityTier = 1;
    private bool _userActive = true;
    private bool _treesOwnedByClod;
    private GroundCoverCompositorEffect? _boundEffect;

    public int MaxInstanceCount => GroundCoverLayout.MaxVisibleInstances;
    public bool IsGpuActive => _boundEffect?.GroundCoverActive ?? false;
    public double LastGpuMs => _boundEffect?.LastTotalGpuMs ?? 0.0;
    public Texture? BuildingExclusionTex => _bldgExclTex ?? _blankExclTex;
    public int QualityTier => _qualityTier;

    public override void _Ready()
    {
        EnsureFallbackTextures();
    }

    public void BindEffect(GroundCoverCompositorEffect? effect)
    {
        _boundEffect = effect;
        _boundEffect?.SetQualityTier(_qualityTier);
    }

    public void ApplyQualityTier(int tier)
    {
        _qualityTier = Math.Clamp(tier, 0, 2);
        _boundEffect?.SetQualityTier(_qualityTier);
    }

    public void SetActive(bool active)
    {
        _userActive = active;
        Visible = active;
        _boundEffect?.SetActive(active);
    }

    /// <summary>
    /// Marks whether standing Sion trees are owned by <see cref="ClusterStreamId.Foliage"/> (<c>.clod</c>),
    /// retiring GroundCover Ring 3 panoramic canopy cards to prevent double-canopy overdraw.
    /// </summary>
    public void SetTreesOwnedByClod(bool ownedByClod)
    {
        _treesOwnedByClod = ownedByClod;
    }

    public void Sync(
        TerrainRenderer terrain,
        SionMapData? sionMap,
        AtmosphereSystem? atmosphere,
        Vector3 camPos,
        float elapsedTime)
    {
        EnsureFallbackTextures();
        if (atmosphere?.GroundCoverEffect is { } effect && !ReferenceEquals(_boundEffect, effect))
        {
            _boundEffect = effect;
        }

        if (!_userActive)
        {
            Visible = false;
            _boundEffect?.SetActive(false);
            return;
        }

        bool isSion = sionMap is not null;
        if (isSion && (terrain.SionSurfaceTex is null || terrain.SionMaskTex is null))
        {
            Visible = false;
            _boundEffect?.SetActive(false);
            return;
        }

        if (isSion && sionMap is not null)
        {
            EnsureBuildingExclusionMask(sionMap);
            EnsureVegDensityMask(sionMap);
        }

        Visible = true;
        if (_boundEffect is null)
        {
            return;
        }

        int gridCount = terrain.TileGridCount;
        float tileSize = terrain.TileSizeMeters;
        float halfArena = terrain.MapSizeMeters * 0.5f;
        GroundCoverLayout.ComputeDeltaNeighborhoodOrigin(
            camPos.X,
            camPos.Z,
            halfArena,
            tileSize,
            gridCount,
            out int tx0,
            out int tz0);

        bool hasD0 = terrain.TryGetTileDeltaHeightByGrid(tx0, tz0, out Texture dTex0, out float ox0, out float oz0, out float ts0);
        Texture dTex1 = terrain.NeutralDeltaHeightTex, dTex2 = terrain.NeutralDeltaHeightTex, dTex3 = terrain.NeutralDeltaHeightTex;
        float ox1 = 0f, oz1 = 0f, ts1 = tileSize;
        float ox2 = 0f, oz2 = 0f, ts2 = tileSize;
        float ox3 = 0f, oz3 = 0f, ts3 = tileSize;
        bool hasD1 = gridCount > 1 && terrain.TryGetTileDeltaHeightByGrid(tx0 + 1, tz0, out dTex1, out ox1, out oz1, out ts1);
        bool hasD2 = gridCount > 1 && terrain.TryGetTileDeltaHeightByGrid(tx0, tz0 + 1, out dTex2, out ox2, out oz2, out ts2);
        bool hasD3 = gridCount > 1 && terrain.TryGetTileDeltaHeightByGrid(tx0 + 1, tz0 + 1, out dTex3, out ox3, out oz3, out ts3);

        AtmosphereLutBaker.BakedAtmosphere? baked = atmosphere?.CurrentBaked;
        AtmosphereLutBaker.AtmospherePreset? preset = baked?.Preset;

        Texture? outerDemTex = isSion ? terrain.SionOuterDemTex : terrain.DesertEdgeDemTex;
        bool hasOuterOrDesertDem = isSion
            ? (terrain.HasSionOuterDem && outerDemTex is not null)
            : (outerDemTex is not null);

        _boundEffect.UpdateSnapshot(snap =>
        {
            snap.Active = true;
            snap.IsSion = isSion;
            snap.HasOuterDem = hasOuterOrDesertDem;
            snap.ElapsedTime = elapsedTime;

            if (atmosphere is not null && baked is not null && preset is not null)
            {
                // Single-authority live weather & time-of-day lighting/fog parity with AtmosphereSystem
                snap.SunDir = atmosphere.LiveSunDirection;
                snap.SunEnergy = atmosphere.LiveSunEnergy;
                snap.SunColor = atmosphere.LiveSunColor;
                snap.HorizonElevRad = baked.HorizonElevationRad;
                snap.HazeColor = atmosphere.LiveHazeColor;
                snap.AerialPerspective = preset.DepthFogAerialPerspective;
                snap.DepthFogBegin = preset.DepthFogBegin;
                snap.DepthFogEnd = preset.DepthFogEnd;
                snap.DepthFogCurve = preset.DepthFogCurve;
                snap.DepthFogDensity = atmosphere.LiveDepthFogDensity;
                snap.VolFogDensity = atmosphere.LiveVolumetricFogDensity;
                snap.VolFogLength = atmosphere.LiveVolumetricFogLength;
                snap.ValleyFogDensity = atmosphere.LiveValleyFogDensity;
                snap.ValleyFogBottomY = atmosphere.LiveValleyFogBottomY;
                snap.ValleyFogTopY = atmosphere.LiveValleyFogTopY;
                snap.ValleyFogHeightFalloff = atmosphere.LiveValleyFogHeightFalloff;
                snap.SkyExposure = atmosphere.LiveSkyExposure;
                snap.NightFactor = atmosphere.NightFactor;
                snap.WeatherWind = atmosphere.LiveWeatherWind;
                snap.SkyViewTex = baked.SkyViewTexture;
            }

            snap.DemMinY = terrain.SionDemMinY;
            snap.DemScaleSpan = terrain.SionDemScaleSpan;
            snap.DemGridRes = terrain.SionDemGridRes;
            snap.MapSizeMeters = terrain.MapSizeMeters;

            snap.OuterDemMinY = isSion ? terrain.OuterDemMinY : 0f;
            snap.OuterDemScaleSpan = isSion ? terrain.OuterDemScaleSpan : 0f;
            snap.OuterDemGridRes = isSion ? MathF.Max(1f, terrain.OuterDemGridRes) : 257f;
            snap.OuterSizeMeters = isSion ? MathF.Max(1f, terrain.OuterSizeMeters) : terrain.MapSizeMeters;

            snap.InnerMinY = terrain.MapMinHeight;
            snap.InnerMaxY = terrain.MapMaxHeight;
            snap.OuterMinY = isSion ? terrain.OuterMinY : terrain.MapMinHeight;
            snap.OuterMaxY = isSion ? terrain.OuterMaxY : terrain.MapMaxHeight;

            snap.DeltaTile0 = new Vector4(ox0, oz0, ts0, hasD0 ? 1f : 0f);
            snap.DeltaTile1 = new Vector4(ox1, oz1, ts1, hasD1 ? 1f : 0f);
            snap.DeltaTile2 = new Vector4(ox2, oz2, ts2, hasD2 ? 1f : 0f);
            snap.DeltaTile3 = new Vector4(ox3, oz3, ts3, hasD3 ? 1f : 0f);

            if (atmosphere?.VolumetricEffect is { } volFx)
            {
                volFx.GetFlowBounds(out Vector3 flowOrig, out Vector3 flowInv);
                snap.FlowOriginWorld = flowOrig;
                snap.FlowInvExtent = flowInv;
            }

            snap.BaseDemTex = isSion ? terrain.SionDemTex : null;
            snap.OuterDemTex = outerDemTex;
            snap.BaseMaskTex = isSion ? terrain.SionMaskTex : null;
            snap.OuterMaskTex = isSion ? terrain.SionOuterMaskTex : null;
            snap.BldgExclTex = isSion ? (_bldgExclTex ?? _blankExclTex) : _blankExclTex;
            snap.VegDensityTex = isSion ? (_vegDensityTex ?? _blankVegDensityTex) : _blankVegDensityTex;
            snap.HasVegDensity = isSion && _hasVegDensityTex;
            snap.FoliageOwnedByClod = isSion && _treesOwnedByClod;
            snap.QualityTier = _qualityTier;
            snap.DeltaHeightTex0 = dTex0;
            snap.DeltaHeightTex1 = dTex1;
            snap.DeltaHeightTex2 = dTex2;
            snap.DeltaHeightTex3 = dTex3;
            snap.SurfaceTex = isSion ? terrain.SionSurfaceTex : null;
        });
    }

    private void EnsureFallbackTextures()
    {
        if (_blankExclTex is null)
        {
            var blankExcl = Image.CreateEmpty(1, 1, false, Image.Format.R8);
            blankExcl.SetPixel(0, 0, new Color(0f, 0f, 0f, 1f));
            _blankExclTex = ImageTexture.CreateFromImage(blankExcl);
        }
        if (_blankVegDensityTex is null)
        {
            var blankVeg = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
            blankVeg.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
            _blankVegDensityTex = ImageTexture.CreateFromImage(blankVeg);
        }
    }

    private void EnsureVegDensityMask(SionMapData sionMap)
    {
        if (string.Equals(_vegBuiltForDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _vegBuiltForDir = sionMap.DirectoryPath;
        _vegDensityTex = _blankVegDensityTex;
        _hasVegDensityTex = false;

        if (string.IsNullOrWhiteSpace(sionMap.DirectoryPath))
        {
            return;
        }
        string vegPath = System.IO.Path.Combine(sionMap.DirectoryPath, "terrain_veg_density.png");
        if (!System.IO.File.Exists(vegPath))
        {
            return;
        }
        using var img = new Image();
        if (img.Load(vegPath) == Error.Ok && img.GetWidth() > 0 && img.GetHeight() > 0)
        {
            if (img.GetFormat() != Image.Format.Rgba8)
            {
                img.Convert(Image.Format.Rgba8);
            }
            _vegDensityTex = ImageTexture.CreateFromImage(img);
            _hasVegDensityTex = true;
        }
    }

    private void EnsureBuildingExclusionMask(SionMapData sionMap)
    {
        if (string.Equals(_builtForDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _builtForDir = sionMap.DirectoryPath;

        var catalog = sionMap.CityCatalog;
        if (catalog is null)
        {
            return;
        }

        byte[] maskBytes = new byte[ExclTexSize * ExclTexSize];
        float mapSize = sionMap.Metadata.SizeMeters;
        float halfMap = mapSize * 0.5f;
        float pxPerMeter = ExclTexSize / mapSize;
        const float marginMeters = 1.0f;

        var buildings = catalog.Buildings;
        float invPxPerMeter = mapSize / ExclTexSize;
        for (int bi = 0; bi < buildings.Count; bi++)
        {
            var bldg = buildings[bi];
            float bldgW = bldg.BoundsMax.X - bldg.BoundsMin.X;
            float bldgD = bldg.BoundsMax.Z - bldg.BoundsMin.Z;
            if (bldg.ArchStyle == CgaArchStyle.Fortress &&
                (bldgW > 24f || bldgD > 24f) &&
                catalog.TryGetTileGeometry(bldg.Tx, bldg.Tz, out var tileGeom) &&
                tileGeom is not null)
            {
                // Large irregular hilltop fortresses (Valere, Tourbillon) have huge AABBs spanning open cliffs,
                // plus enclosed interior courtyards & southern terraces with up to 12m gateways.
                // Rasterize actual XZ building triangles (including Plinth/FloorSlab/WallBay faces) into a local grid,
                // apply exact radius-2 (6m/side, bridges 12m gaps) morphological closing (dilate 2 -> exterior BFS -> erode 2),
                // and union with original solid geometry for 100% interior exclusion with zero exterior cliff bloat.
                const int closeR = 2;
                const int padTex = closeR + 1;
                int bx0 = Math.Clamp((int)MathF.Floor((bldg.BoundsMin.X + halfMap) * pxPerMeter) - padTex, 0, ExclTexSize - 1);
                int bx1 = Math.Clamp((int)MathF.Ceiling((bldg.BoundsMax.X + halfMap) * pxPerMeter) + padTex, 0, ExclTexSize - 1);
                int bz0 = Math.Clamp((int)MathF.Floor((bldg.BoundsMin.Z + halfMap) * pxPerMeter) - padTex, 0, ExclTexSize - 1);
                int bz1 = Math.Clamp((int)MathF.Ceiling((bldg.BoundsMax.Z + halfMap) * pxPerMeter) + padTex, 0, ExclTexSize - 1);
                int lw = bx1 - bx0 + 1;
                int lh = bz1 - bz0 + 1;
                byte[] solid = new byte[lw * lh];

                var unpacked = tileGeom.GetOrBuildUnpackedRenderTile();
                var tileBldgs = tileGeom.Buildings;
                for (int tb = 0; tb < tileBldgs.Length; tb++)
                {
                    if (tileBldgs[tb].BuildingId != bldg.BuildingId)
                    {
                        continue;
                    }
                    int vBase = unpacked.BldgVertOffsets[tb];
                    int iStart = unpacked.BldgIdxOffsets[tb];
                    int iEnd = iStart + unpacked.BldgIdxCounts[tb];
                    var pos = unpacked.Positions;
                    var idx = unpacked.CwBldgRelativeIndices;
                    for (int ii = iStart; ii + 2 < iEnd; ii += 3)
                    {
                        var p0 = pos[vBase + idx[ii]];
                        var p1 = pos[vBase + idx[ii + 1]];
                        var p2 = pos[vBase + idx[ii + 2]];
                        RasterizeLocalExclusionTriXz(solid, bx0, bz0, lw, lh, p0.X, p0.Z, p1.X, p1.Z, p2.X, p2.Z, halfMap, pxPerMeter, invPxPerMeter);
                    }
                    break;
                }

                // Also stamp compact Plinth / FloorSlab zones (<= 24m) so interior terrace slabs are always solid
                var fZones = catalog.GetZonesForBuilding(bldg.BuildingId);
                for (int zi = 0; zi < fZones.Length; zi++)
                {
                    ref readonly var zm = ref fZones[zi];
                    if (zm.IsElevatedSpan || zm.IsOverpassDeck)
                    {
                        continue;
                    }
                    if (zm.Kind != CgaZoneKind.Plinth && zm.Kind != CgaZoneKind.FloorSlab)
                    {
                        continue;
                    }
                    float zw = zm.BoundsMax.X - zm.BoundsMin.X;
                    float zd = zm.BoundsMax.Z - zm.BoundsMin.Z;
                    if (zw > 28f || zd > 28f)
                    {
                        continue;
                    }
                    int zx0 = Math.Clamp((int)MathF.Floor((zm.BoundsMin.X + halfMap) * pxPerMeter) - bx0, 0, lw - 1);
                    int zx1 = Math.Clamp((int)MathF.Ceiling((zm.BoundsMax.X + halfMap) * pxPerMeter) - bx0, 0, lw - 1);
                    int zz0 = Math.Clamp((int)MathF.Floor((zm.BoundsMin.Z + halfMap) * pxPerMeter) - bz0, 0, lh - 1);
                    int zz1 = Math.Clamp((int)MathF.Ceiling((zm.BoundsMax.Z + halfMap) * pxPerMeter) - bz0, 0, lh - 1);
                    for (int lz = zz0; lz <= zz1; lz++)
                    {
                        int row = lz * lw;
                        for (int lx = zx0; lx <= zx1; lx++)
                        {
                            solid[row + lx] = 1;
                        }
                    }
                }

                // 2-texel (6m/side) dilate into `closed` (1 = dilated solid) to seal up to 12m fortress terrace gateways
                byte[] closed = new byte[lw * lh];
                for (int lz = 0; lz < lh; lz++)
                {
                    int row = lz * lw;
                    for (int lx = 0; lx < lw; lx++)
                    {
                        if (solid[row + lx] == 0)
                        {
                            continue;
                        }
                        int zLo = Math.Max(0, lz - closeR), zHi = Math.Min(lh - 1, lz + closeR);
                        int xLo = Math.Max(0, lx - closeR), xHi = Math.Min(lw - 1, lx + closeR);
                        for (int nz = zLo; nz <= zHi; nz++)
                        {
                            int nrow = nz * lw;
                            for (int nx = xLo; nx <= xHi; nx++)
                            {
                                closed[nrow + nx] = 1;
                            }
                        }
                    }
                }

                // 4-connected flood-fill exterior from padded border (2 = exterior reachable)
                var queue = new int[lw * lh];
                int qHead = 0, qTail = 0;
                for (int lx = 0; lx < lw; lx++)
                {
                    int top = lx;
                    if (closed[top] == 0) { closed[top] = 2; queue[qTail++] = top; }
                    int bot = (lh - 1) * lw + lx;
                    if (closed[bot] == 0) { closed[bot] = 2; queue[qTail++] = bot; }
                }
                for (int lz = 1; lz < lh - 1; lz++)
                {
                    int left = lz * lw;
                    if (closed[left] == 0) { closed[left] = 2; queue[qTail++] = left; }
                    int right = lz * lw + (lw - 1);
                    if (closed[right] == 0) { closed[right] = 2; queue[qTail++] = right; }
                }
                while (qHead < qTail)
                {
                    int cur = queue[qHead++];
                    int cx = cur % lw;
                    int cz = cur / lw;
                    if (cx > 0 && closed[cur - 1] == 0) { closed[cur - 1] = 2; queue[qTail++] = cur - 1; }
                    if (cx + 1 < lw && closed[cur + 1] == 0) { closed[cur + 1] = 2; queue[qTail++] = cur + 1; }
                    if (cz > 0 && closed[cur - lw] == 0) { closed[cur - lw] = 2; queue[qTail++] = cur - lw; }
                    if (cz + 1 < lh && closed[cur + lw] == 0) { closed[cur + lw] = 2; queue[qTail++] = cur + lw; }
                }

                // Exact morphological erosion by closeR=2 on (closed != 2), unioned with original `solid`:
                // fills 100% of enclosed courtyards & sealed terraces right to inner walls with ZERO outward cliff bloat.
                for (int lz = 0; lz < lh; lz++)
                {
                    int lRow = lz * lw;
                    int gRow = (bz0 + lz) * ExclTexSize;
                    for (int lx = 0; lx < lw; lx++)
                    {
                        int li = lRow + lx;
                        if (solid[li] != 0)
                        {
                            maskBytes[gRow + bx0 + lx] = 255;
                            continue;
                        }
                        if (closed[li] == 2)
                        {
                            continue;
                        }
                        bool touchesExterior = false;
                        int zLo = Math.Max(0, lz - closeR), zHi = Math.Min(lh - 1, lz + closeR);
                        int xLo = Math.Max(0, lx - closeR), xHi = Math.Min(lw - 1, lx + closeR);
                        for (int nz = zLo; nz <= zHi && !touchesExterior; nz++)
                        {
                            int nrow = nz * lw;
                            for (int nx = xLo; nx <= xHi; nx++)
                            {
                                if (closed[nrow + nx] == 2)
                                {
                                    touchesExterior = true;
                                    break;
                                }
                            }
                        }
                        if (!touchesExterior)
                        {
                            maskBytes[gRow + bx0 + lx] = 255;
                        }
                    }
                }
                continue;
            }

            var zones = catalog.GetZonesForBuilding(bldg.BuildingId);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ref readonly var zm = ref zones[zi];
                if (zm.IsElevatedSpan || zm.IsOverpassDeck)
                {
                    continue;
                }
                if (zm.Kind == CgaZoneKind.RoofSegment || zm.Kind == CgaZoneKind.InteriorCore)
                {
                    continue;
                }
                int x0 = Math.Clamp((int)MathF.Floor((zm.BoundsMin.X - marginMeters + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
                int x1 = Math.Clamp((int)MathF.Ceiling((zm.BoundsMax.X + marginMeters + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
                int z0 = Math.Clamp((int)MathF.Floor((zm.BoundsMin.Z - marginMeters + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
                int z1 = Math.Clamp((int)MathF.Ceiling((zm.BoundsMax.Z + marginMeters + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
                for (int pz = z0; pz <= z1; pz++)
                {
                    int rowOff = pz * ExclTexSize;
                    for (int px = x0; px <= x1; px++)
                    {
                        maskBytes[rowOff + px] = 255;
                    }
                }
            }
        }

        // Suppress ground-cover grass tufts & shrubs across the Stade de Tourbillon FIFA pitch + track apron OBB
        StampStadeTourbillonPitchExclusion(maskBytes, halfMap, pxPerMeter, invPxPerMeter);

        // Suppress ground-cover grass tufts & shrubs across the paved Gare de Sion bus terminal + forecourt plaza
        StampGareForecourtExclusion(maskBytes, halfMap, pxPerMeter, invPxPerMeter);

        var img = Image.CreateFromData(ExclTexSize, ExclTexSize, false, Image.Format.R8, maskBytes);
        _bldgExclTex = ImageTexture.CreateFromImage(img);
    }

    private static void StampGareForecourtExclusion(
        byte[] maskBytes,
        float halfMap,
        float pxPerMeter,
        float invPxPerMeter)
    {
        // Matches _GARE_CORRIDOR_PROFILE in tools/maps/sion/bake_sion_ground_tin.py: (x, zNorth, zSouth)
        ReadOnlySpan<float> xs = [-256.0f, -240.0f, -210.0f, -180.0f, -150.0f, -120.0f, -90.0f, -60.0f, -30.0f, -12.0f, 4.0f];
        ReadOnlySpan<float> zns = [412.0f, 404.0f, 392.0f, 384.0f, 376.0f, 368.0f, 360.0f, 350.0f, 340.0f, 348.0f, 366.0f];
        ReadOnlySpan<float> zss = [452.0f, 464.0f, 476.0f, 470.0f, 462.0f, 454.0f, 446.0f, 438.0f, 420.0f, 414.0f, 410.0f];

        const float pad = 1.5f;
        int px0 = Math.Clamp((int)MathF.Floor((xs[0] - pad + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
        int px1 = Math.Clamp((int)MathF.Ceiling((xs[^1] + pad + halfMap) * pxPerMeter), 0, ExclTexSize - 1);

        int seg = 0;
        for (int px = px0; px <= px1; px++)
        {
            float wx = -halfMap + (px + 0.5f) * invPxPerMeter;
            while (seg < xs.Length - 2 && wx > xs[seg + 1])
                seg++;

            float t = Math.Clamp((wx - xs[seg]) / (xs[seg + 1] - xs[seg]), 0f, 1f);
            float zMin = zns[seg] + (zns[seg + 1] - zns[seg]) * t - pad;
            float zMax = zss[seg] + (zss[seg + 1] - zss[seg]) * t + pad;

            int pz0 = Math.Clamp((int)MathF.Floor((zMin + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
            int pz1 = Math.Clamp((int)MathF.Ceiling((zMax + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
            for (int pz = pz0; pz <= pz1; pz++)
            {
                maskBytes[pz * ExclTexSize + px] = 255;
            }
        }
    }

    private static void StampStadeTourbillonPitchExclusion(
        byte[] maskBytes,
        float halfMap,
        float pxPerMeter,
        float invPxPerMeter)
    {
        const float centerX = 1014.924f;
        const float centerZ = -161.846f;
        float ux = 0.83611f, uz = 0.54856f;
        float uNorm = MathF.Sqrt(ux * ux + uz * uz);
        ux /= uNorm;
        uz /= uNorm;
        float vx = -uz, vz = ux;

        // Mowed FIFA pitch [-56..56, -37..37] + track apron [-60.5..60.5, -41.5..41.5] + 1.5m bilinear texel pad
        const float halfU = 62.0f;
        const float halfV = 43.0f;
        float extX = MathF.Abs(ux) * halfU + MathF.Abs(vx) * halfV + invPxPerMeter;
        float extZ = MathF.Abs(uz) * halfU + MathF.Abs(vz) * halfV + invPxPerMeter;

        int px0 = Math.Clamp((int)MathF.Floor((centerX - extX + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
        int px1 = Math.Clamp((int)MathF.Ceiling((centerX + extX + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
        int pz0 = Math.Clamp((int)MathF.Floor((centerZ - extZ + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
        int pz1 = Math.Clamp((int)MathF.Ceiling((centerZ + extZ + halfMap) * pxPerMeter), 0, ExclTexSize - 1);

        for (int pz = pz0; pz <= pz1; pz++)
        {
            float dz = (-halfMap + (pz + 0.5f) * invPxPerMeter) - centerZ;
            int rowOff = pz * ExclTexSize;
            for (int px = px0; px <= px1; px++)
            {
                float dx = (-halfMap + (px + 0.5f) * invPxPerMeter) - centerX;
                float du = MathF.Abs(dx * ux + dz * uz);
                float dv = MathF.Abs(dx * vx + dz * vz);
                if (du <= halfU && dv <= halfV)
                {
                    maskBytes[rowOff + px] = 255;
                }
            }
        }
    }

    private static void RasterizeLocalExclusionTriXz(
        byte[] localMask,
        int bx0, int bz0,
        int lw, int lh,
        float x0, float z0,
        float x1, float z1,
        float x2, float z2,
        float halfMap,
        float pxPerMeter,
        float invPxPerMeter)
    {
        float area2 = (x1 - x0) * (z2 - z0) - (z1 - z0) * (x2 - x0);
        if (MathF.Abs(area2) < 0.05f)
        {
            StampLocalExclusionSegmentXz(localMask, bx0, bz0, lw, lh, x0, z0, x1, z1, halfMap, pxPerMeter);
            StampLocalExclusionSegmentXz(localMask, bx0, bz0, lw, lh, x1, z1, x2, z2, halfMap, pxPerMeter);
            return;
        }
        float invArea = 1f / area2;
        float minX = MathF.Min(MathF.Min(x0, x1), x2);
        float maxX = MathF.Max(MathF.Max(x0, x1), x2);
        float minZ = MathF.Min(MathF.Min(z0, z1), z2);
        float maxZ = MathF.Max(MathF.Max(z0, z1), z2);
        int px0 = Math.Clamp((int)MathF.Floor((minX + halfMap) * pxPerMeter), bx0, bx0 + lw - 1);
        int px1 = Math.Clamp((int)MathF.Ceiling((maxX + halfMap) * pxPerMeter), bx0, bx0 + lw - 1);
        int pz0 = Math.Clamp((int)MathF.Floor((minZ + halfMap) * pxPerMeter), bz0, bz0 + lh - 1);
        int pz1 = Math.Clamp((int)MathF.Ceiling((maxZ + halfMap) * pxPerMeter), bz0, bz0 + lh - 1);
        for (int pz = pz0; pz <= pz1; pz++)
        {
            float wz = -halfMap + (pz + 0.5f) * invPxPerMeter;
            int rowOff = (pz - bz0) * lw;
            for (int px = px0; px <= px1; px++)
            {
                float wx = -halfMap + (px + 0.5f) * invPxPerMeter;
                float w0 = ((x1 - wx) * (z2 - wz) - (z1 - wz) * (x2 - wx)) * invArea;
                float w1 = ((x2 - wx) * (z0 - wz) - (z2 - wz) * (x0 - wx)) * invArea;
                float w2 = 1f - w0 - w1;
                if (w0 >= -0.02f && w1 >= -0.02f && w2 >= -0.02f)
                {
                    localMask[rowOff + (px - bx0)] = 1;
                }
            }
        }
    }

    private static void StampLocalExclusionSegmentXz(
        byte[] localMask,
        int bx0, int bz0,
        int lw, int lh,
        float ax, float az,
        float bx, float bz,
        float halfMap,
        float pxPerMeter)
    {
        float dx = bx - ax;
        float dz = bz - az;
        float len = MathF.Sqrt(dx * dx + dz * dz);
        int steps = Math.Max(1, (int)MathF.Ceiling(len * pxPerMeter * 2f));
        for (int s = 0; s <= steps; s++)
        {
            float t = s / (float)steps;
            int lx = (int)MathF.Floor((ax + dx * t + halfMap) * pxPerMeter) - bx0;
            int lz = (int)MathF.Floor((az + dz * t + halfMap) * pxPerMeter) - bz0;
            if ((uint)lx < (uint)lw && (uint)lz < (uint)lh)
            {
                localMask[lz * lw + lx] = 1;
            }
        }
    }
}
