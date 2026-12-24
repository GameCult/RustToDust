using System;
using System.IO;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Owns and synchronizes the 12 world-rendering nodes plus the world <see cref="Camera3D"/>
/// under a caller-supplied parent <see cref="Node"/> (either <see cref="Main"/>'s root viewport
/// or an offscreen <see cref="SubViewport"/> in the renderer daemon).
/// </summary>
public sealed class WorldRenderRig
{
    private Node? _worldParent;
    private GraphicsSettings _graphicsSettings = new();
    private SionHeroCliffMesh? _heroCliffMesh;
    private string? _heroCliffLoadedDir;
    private bool _hasBoundMapKind;
    private ArenaMapKind _lastBoundMapKind = ArenaMapKind.Sion;

    public AtmosphereSystem Atmosphere { get; private set; } = null!;
    public TerrainRenderer Terrain { get; private set; } = null!;
    public WorldCityRenderer WorldCity { get; private set; } = null!;
    public SionTileOccluderRenderer SionOccluders { get; private set; } = null!;
    public FortressBreachRenderer FortressBreach { get; private set; } = null!;
    public StreetRenderer Streets { get; private set; } = null!;
    public SionWaterRenderer SionWater { get; private set; } = null!;
    public FoliageRenderer Foliage { get; private set; } = null!;
    public WorldPropRenderer Props { get; private set; } = null!;
    public GroundCoverRenderer GroundCover { get; private set; } = null!;
    public ClusterLodRenderer ClusterLod { get; private set; } = null!;
    public ArenaRenderer Arena { get; private set; } = null!;
    public GpuWeatherPrecipitation Precipitation { get; private set; } = null!;
    public Camera3D Camera { get; private set; } = null!;
    public bool IsMounted { get; private set; }

    public Viewport? WorldViewport => _worldParent as Viewport ?? _worldParent?.GetViewport();

    public void Mount(Node worldParent, GraphicsSettings settings, bool preloadVehicles)
    {
        ArgumentNullException.ThrowIfNull(worldParent);
        ArgumentNullException.ThrowIfNull(settings);

        _worldParent = worldParent;
        _graphicsSettings = settings;

        Atmosphere = new AtmosphereSystem { Name = "AtmosphereSystem" };
        worldParent.AddChild(Atmosphere);
        Atmosphere.EnsureInitialized();
        Atmosphere.ApplyGraphicsSettings(settings);

        Terrain = new TerrainRenderer { Name = "Terrain" };
        worldParent.AddChild(Terrain);
        Terrain.ApplyGraphicsSettings(settings);

        WorldCity = new WorldCityRenderer { Name = "WorldCity" };
        worldParent.AddChild(WorldCity);
        WorldCity.ApplyGraphicsSettings(settings);

        SionOccluders = new SionTileOccluderRenderer { Name = "SionOccluders" };
        worldParent.AddChild(SionOccluders);
        SionOccluders.ApplyGraphicsSettings(settings);

        FortressBreach = new FortressBreachRenderer { Name = "FortressBreach" };
        worldParent.AddChild(FortressBreach);
        WorldCity.BindFortressBreachRenderer(FortressBreach);

        Streets = new StreetRenderer { Name = "Streets" };
        worldParent.AddChild(Streets);

        SionWater = new SionWaterRenderer { Name = "SionWater" };
        worldParent.AddChild(SionWater);

        Foliage = new FoliageRenderer { Name = "Foliage" };
        worldParent.AddChild(Foliage);
        Foliage.ApplyGraphicsSettings(settings);
        Atmosphere.BindFoliageRenderer(Foliage);

        Props = new WorldPropRenderer { Name = "WorldProps" };
        worldParent.AddChild(Props);
        Props.ApplyGraphicsSettings(settings);

        GroundCover = new GroundCoverRenderer { Name = "GroundCover" };
        GroundCover.BindEffect(Atmosphere.GroundCoverEffect);
        GroundCover.ApplyQualityTier((int)settings.TerrainQuality);
        worldParent.AddChild(GroundCover);

        ClusterLod = new ClusterLodRenderer { Name = "ClusterLod" };
        worldParent.AddChild(ClusterLod);
        ClusterLod.ApplyGraphicsSettings(settings);

        Arena = new ArenaRenderer { Name = "Arena" };
        worldParent.AddChild(Arena);
        Arena.ApplyGraphicsSettings(settings);
        if (preloadVehicles)
        {
            Arena.AssetCache.PreloadAll();
        }
        Arena.BindFoliageRenderer(Foliage);
        Arena.BindWorldCityRenderer(WorldCity);
        Arena.BindWorldPropRenderer(Props);
        Atmosphere.BindEmitterPool(Arena.Volumetrics);

        Precipitation = new GpuWeatherPrecipitation { Name = "GpuWeatherPrecipitation" };
        worldParent.AddChild(Precipitation);
        Precipitation.ApplyGraphicsSettings(settings);

        Camera = new Camera3D
        {
            Name = "ShoulderCamera",
            PhysicsInterpolationMode = Node.PhysicsInterpolationModeEnum.Off,
            Current = true,
            Fov = ClientCameraRigMath.DefaultFovDeg,
            Near = ClientCameraRigMath.NearPlane,
            Far = ClientCameraRigMath.FarPlane
        };
        worldParent.AddChild(Camera);
        ClusterLod.Bind(Camera, WorldViewport, Atmosphere.ClusterHiZEffect);

        IsMounted = true;
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _graphicsSettings = settings;
        Atmosphere?.ApplyGraphicsSettings(settings);
        Terrain?.ApplyGraphicsSettings(settings);
        WorldCity?.ApplyGraphicsSettings(settings);
        SionOccluders?.ApplyGraphicsSettings(settings);
        Foliage?.ApplyGraphicsSettings(settings);
        Props?.ApplyGraphicsSettings(settings);
        GroundCover?.ApplyQualityTier((int)settings.TerrainQuality);
        ClusterLod?.ApplyGraphicsSettings(settings);
        Arena?.ApplyGraphicsSettings(settings);
        Precipitation?.ApplyGraphicsSettings(settings);
    }

    public void MarkBoundMapKind(ArenaMapKind mapKind)
    {
        _lastBoundMapKind = mapKind;
        _hasBoundMapKind = true;
    }

    public void ResetTemporalHistory()
    {
        Atmosphere?.VolumetricEffect?.ResetCloudHistory();
        ClusterLod?.ResetTemporalHistory();
    }

    public void BindSession(IClientArenaSession session, float elapsedSeconds, bool inLobby, bool flushTilesSync)
    {
        ArgumentNullException.ThrowIfNull(session);
        var state = session.ViewState;
        ArenaMapKind mapKind = state.MapKind;

        Camera.Near = ClientCameraRigMath.NearPlane;
        Camera.Far = ClientCameraRigMath.FarPlane;

        bool mapKindChanged = !_hasBoundMapKind || _lastBoundMapKind != mapKind;
        if (!Atmosphere.HasAppliedMap || Atmosphere.CurrentMapKind != mapKind)
        {
            Atmosphere.ApplyMap(mapKind);
        }
        if (!Atmosphere.MatchesVisualWeather(state.Weather))
        {
            Atmosphere.SnapWeather(state.Weather);
        }
        Atmosphere.RebuildSkyVisibility(mapKind, state.Terrain, state.SionMap?.CityCatalog, state.SionCity, state.ArenaCoverBoxes);
        Arena.SetAtmosphereLighting(Atmosphere.NightFactor, Atmosphere.CurrentVisualWeather);
        Precipitation.ResetShelterMask();

        Arena.Visible = !inLobby;
        Terrain.Visible = true;
        if (mapKindChanged || (mapKind == ArenaMapKind.Sion && !Terrain.IsSameSionMapBound(state.SionMap)))
        {
            Terrain.InvalidateAll();
        }
        Terrain.UpdateTileLod(Camera.GlobalPosition);
        Terrain.Sync(state.Terrain, state.SionMap);
        _lastBoundMapKind = mapKind;
        _hasBoundMapKind = true;

        if (mapKind == ArenaMapKind.Sion && state.SionMap is not null)
        {
            WorldCity.Visible = true;
            FortressBreach.ClearVisuals(force: true);
            WorldCity.SetDemContext(
                Terrain.SionDemTex,
                Terrain.SionDemMinY,
                Terrain.SionDemScaleSpan,
                Terrain.SionDemGridRes,
                Terrain.MapSizeMeters);
            if (!inLobby)
            {
                Arena.Sync(session, elapsedSeconds, 0f, 1f);
            }
            if (flushTilesSync)
            {
                WorldCity.FlushPendingTilesSync(state, Camera.GlobalPosition);
                SionOccluders.Sync(state, Camera.GlobalPosition);
                FortressBreach.Sync(state, 0f);
                Streets.FlushVisibleTilesSync(state, Terrain, Camera.GlobalPosition);
            }
            else
            {
                WorldCity.Sync(state, Camera.GlobalPosition);
                SionOccluders.Sync(state, Camera.GlobalPosition);
                FortressBreach.Sync(state, 0f);
                Streets.Sync(state, Terrain, Camera.GlobalPosition);
            }
            Foliage.Sync(state, Camera.GlobalPosition);
            Props.Sync(state, Camera.GlobalPosition);
            SionWater.Sync(state, Camera.GlobalPosition);
            SyncHeroCliffEffect(state.SionMap, WorldViewport, _graphicsSettings, elapsedSeconds);
            GroundCover.Sync(Terrain, state.SionMap, Atmosphere, Camera.GlobalPosition, elapsedSeconds);
        }
        else
        {
            WorldCity.Visible = false;
            SionOccluders.Unload();
            FortressBreach.ClearVisuals(force: true);
            Streets.Visible = false;
            SionWater.HideWater();
            Foliage.Visible = false;
            Props.Visible = false;
            if (!inLobby)
            {
                Arena.Sync(session, elapsedSeconds, 0f, 1f);
            }
            SyncHeroCliffEffect(null, WorldViewport, _graphicsSettings, elapsedSeconds);
            GroundCover.Sync(Terrain, null, Atmosphere, Camera.GlobalPosition, elapsedSeconds);
        }
    }

    public void SyncFrame(
        IClientArenaSession session,
        float elapsedSeconds,
        float dt,
        float alpha,
        bool flushTilesSync,
        int excludedDroneId = -1)
    {
        SyncFrame(session, elapsedSeconds, dt, alpha, flushTilesSync, syncArena: true, syncPrecipitation: true, afterArenaSync: null, excludedDroneId: excludedDroneId);
    }

    public void SyncFrame(
        IClientArenaSession session,
        float elapsedSeconds,
        float dt,
        float alpha,
        bool flushTilesSync,
        bool syncArena,
        bool syncPrecipitation,
        Action? afterArenaSync = null,
        int excludedDroneId = -1)
    {
        ArgumentNullException.ThrowIfNull(session);
        var state = session.ViewState;

        Terrain.UpdateTileLod(Camera.GlobalPosition);
        Terrain.Sync(state.Terrain, state.SionMap);

        if (syncPrecipitation)
        {
            Precipitation.UpdateWeather(
                Atmosphere.CurrentVisualWeather,
                Camera.GlobalPosition,
                -Camera.GlobalTransform.Basis.Z,
                state.SionCity,
                Atmosphere.NightFactor);
        }

        if (syncArena)
        {
            Arena.Sync(session, elapsedSeconds, dt, alpha, excludedDroneId);
        }

        afterArenaSync?.Invoke();

        SyncWorldEnvironment(state, elapsedSeconds, dt, flushTilesSync);
    }

    public void SyncWorldEnvironment(MatchState state, float elapsedSeconds, float dt, bool flushTilesSync)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.MapKind == ArenaMapKind.Sion && state.SionMap is not null)
        {
            Atmosphere.SyncSkyVisibility(state);
            WorldCity.SetDemContext(
                Terrain.SionDemTex,
                Terrain.SionDemMinY,
                Terrain.SionDemScaleSpan,
                Terrain.SionDemGridRes,
                Terrain.MapSizeMeters);
            if (flushTilesSync)
            {
                WorldCity.FlushPendingTilesSync(state, Camera.GlobalPosition);
                SionOccluders.Sync(state, Camera.GlobalPosition);
                FortressBreach.Sync(state, dt);
                Streets.FlushVisibleTilesSync(state, Terrain, Camera.GlobalPosition);
            }
            else
            {
                WorldCity.Sync(state, Camera.GlobalPosition);
                SionOccluders.Sync(state, Camera.GlobalPosition);
                FortressBreach.Sync(state, dt);
                Streets.Sync(state, Terrain, Camera.GlobalPosition);
            }
            SionWater.Sync(state, Camera.GlobalPosition);
            Foliage.Sync(state, Camera.GlobalPosition);
            Props.Sync(state, Camera.GlobalPosition);
            SyncHeroCliffEffect(state.SionMap, WorldViewport, _graphicsSettings, elapsedSeconds);
            GroundCover.Sync(Terrain, state.SionMap, Atmosphere, Camera.GlobalPosition, elapsedSeconds);
        }
        else
        {
            SionOccluders.Unload();
            FortressBreach.ClearVisuals();
            SionWater.HideWater();
            SyncHeroCliffEffect(null, WorldViewport, _graphicsSettings, elapsedSeconds);
            GroundCover.Sync(Terrain, null, Atmosphere, Camera.GlobalPosition, elapsedSeconds);
        }
    }

    public void SyncHeroCliffEffect(SionMapData? sionMap, Viewport? viewport, GraphicsSettings settings, float elapsedSeconds)
    {
        if (Atmosphere is null || Atmosphere.HeroCliffEffect is not { } hcFx)
        {
            Terrain?.SetHeroCliffActive(false);
            return;
        }
        if (Terrain is null)
        {
            hcFx.SetActive(false);
            return;
        }

        if (sionMap is null)
        {
            ClusterLod?.SetActive(false);
            hcFx.SetActive(false);
            Terrain?.SetHeroCliffActive(false);
            return;
        }

        Viewport? effectiveViewport = viewport ?? WorldViewport;
        string clodPath = Path.Combine(sionMap.DirectoryPath, "valere_tourbillon_cliffs.clod");
        bool clusterCliffActive = ClusterLod is not null
            && ClusterLod.TryMountClodFile(clodPath, Terrain, Atmosphere, elapsedSeconds);
        if (clusterCliffActive)
        {
            hcFx.SetActive(false);
            Terrain.SetHeroCliffActive(clusterCliffActive || hcFx.CanRenderThisFrame(effectiveViewport));
            return;
        }

        if (!string.Equals(_heroCliffLoadedDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            _heroCliffLoadedDir = sionMap.DirectoryPath;
            string rclfPath = Path.Combine(sionMap.DirectoryPath, "valere_tourbillon_cliffs.rclf");
            _heroCliffMesh = SionHeroCliffMesh.TryLoad(rclfPath, out SionHeroCliffMesh? loaded) ? loaded : null;
            if (_heroCliffMesh is null)
            {
                GD.PrintErr($"HeroCliffTessCompositorEffect: could not load '{rclfPath}', keeping TerrainRenderer fallback.");
            }
        }

        if (_heroCliffMesh is null)
        {
            hcFx.SetActive(false);
            Terrain?.SetHeroCliffActive(false);
            return;
        }

        AtmosphereLutBaker.BakedAtmosphere? baked = Atmosphere.CurrentBaked;
        WeatherState weather = Atmosphere.CurrentVisualWeather;
        Vector4 weatherSurface = new(
            weather.SurfaceWetness,
            weather.SnowCover,
            weather.GetSnowLineWorldY(),
            elapsedSeconds);

        hcFx.SetQualityTier((int)settings.TerrainQuality);
        hcFx.UpdateSnapshot(snap =>
        {
            snap.Active = true;
            snap.IsSion = true;
            snap.ElapsedTime = elapsedSeconds;
            snap.QualityTier = (int)settings.TerrainQuality;
            snap.CliffMesh = _heroCliffMesh;
            snap.PbrAssets = Terrain.PbrAssets;
            snap.SkyViewTex = baked?.SkyViewTexture;
            snap.SurfaceTex = Terrain.SionSurfaceTex;
            snap.BaseMaskTex = Terrain.SionMaskTex;
            snap.SunDir = Atmosphere.LiveSunDirection;
            snap.SunEnergy = Atmosphere.LiveSunEnergy;
            snap.SunColor = Atmosphere.LiveSunColor;
            snap.HorizonElevRad = baked?.HorizonElevationRad ?? -0.0124f;
            snap.SkyExposure = Atmosphere.LiveSkyExposure;
            snap.NightFactor = Atmosphere.NightFactor;
            snap.WeatherSurface = weatherSurface;
            snap.MapSizeMeters = Terrain.MapSizeMeters;
        });

        Terrain.SetHeroCliffActive(clusterCliffActive || hcFx.CanRenderThisFrame(effectiveViewport));
    }
}
