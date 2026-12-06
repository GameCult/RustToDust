using System;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Thin scene controller for the GPU-indirect foliage compositor pass (<see cref="GroundCoverCompositorEffect"/>).
/// Owns the baked 1024x1024 building footprint exclusion texture and pushes terrain, map-mask,
/// and <see cref="AtmosphereSystem"/> parameters into the <c>PostOpaque</c> compositor effect.
/// </summary>
public partial class GroundCoverRenderer : Node3D
{
    private const int ExclTexSize = 1024;

    private ImageTexture? _bldgExclTex;
    private ImageTexture? _blankExclTex;
    private string? _builtForDir;
    private GroundCoverCompositorEffect? _boundEffect;

    public int MaxInstanceCount => GroundCoverLayout.MaxVisibleInstances;
    public bool IsGpuActive => _boundEffect?.GroundCoverActive ?? false;
    public double LastGpuMs => _boundEffect?.LastTotalGpuMs ?? 0.0;
    public Texture? BuildingExclusionTex => _bldgExclTex ?? _blankExclTex;

    public override void _Ready()
    {
        EnsureFallbackTextures();
    }

    public void BindEffect(GroundCoverCompositorEffect? effect)
    {
        _boundEffect = effect;
    }

    public void SetActive(bool active)
    {
        Visible = active;
        _boundEffect?.SetActive(active);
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

        bool isSion = sionMap is not null;
        if (isSion && (terrain.SionSurfaceTex is null || terrain.SionMaskTex is null))
        {
            SetActive(false);
            return;
        }

        if (isSion && sionMap is not null)
        {
            EnsureBuildingExclusionMask(sionMap);
        }

        Visible = true;
        if (_boundEffect is null)
        {
            return;
        }

        bool hasDelta = terrain.TryGetTileDeltaHeight(
            camPos.X,
            camPos.Z,
            out Texture deltaTex,
            out float ox,
            out float oz,
            out float tileSize);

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

            if (baked is not null && preset is not null)
            {
                snap.SunDir = baked.SunDirection;
                snap.SunEnergy = baked.SunLightEnergy;
                snap.SunColor = baked.SunLightColor;
                snap.HorizonElevRad = baked.HorizonElevationRad;
                snap.HazeColor = baked.HazeColor;
                snap.AerialPerspective = preset.DepthFogAerialPerspective;
                snap.DepthFogBegin = preset.DepthFogBegin;
                snap.DepthFogEnd = preset.DepthFogEnd;
                snap.DepthFogCurve = preset.DepthFogCurve;
                snap.DepthFogDensity = preset.DepthFogDensity;
                snap.VolFogDensity = preset.VolumetricFogDensity;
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

            snap.TileOriginX = ox;
            snap.TileOriginZ = oz;
            snap.TileSize = tileSize;
            snap.HasDeltaTex = hasDelta;

            snap.BaseDemTex = isSion ? terrain.SionDemTex : null;
            snap.OuterDemTex = outerDemTex;
            snap.BaseMaskTex = isSion ? terrain.SionMaskTex : null;
            snap.OuterMaskTex = isSion ? terrain.SionOuterMaskTex : null;
            snap.BldgExclTex = isSion ? (_bldgExclTex ?? _blankExclTex) : _blankExclTex;
            snap.DeltaHeightTex = deltaTex;
            snap.SurfaceTex = isSion ? terrain.SionSurfaceTex : null;
        });
    }

    private void EnsureFallbackTextures()
    {
        if (_blankExclTex is not null)
        {
            return;
        }
        var blankExcl = Image.CreateEmpty(1, 1, false, Image.Format.R8);
        blankExcl.SetPixel(0, 0, new Color(0f, 0f, 0f, 1f));
        _blankExclTex = ImageTexture.CreateFromImage(blankExcl);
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
        for (int bi = 0; bi < buildings.Count; bi++)
        {
            var zones = catalog.GetZonesForBuilding(buildings[bi].BuildingId);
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

        var img = Image.CreateFromData(ExclTexSize, ExclTexSize, false, Image.Format.R8, maskBytes);
        _bldgExclTex = ImageTexture.CreateFromImage(img);
    }
}
