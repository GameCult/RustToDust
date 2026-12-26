using System;
using System.IO;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class GraphicsSettingsTests
{
    [Fact]
    public void Defaults_MatchExpectedBaseline()
    {
        var settings = new GraphicsSettings();
        Assert.Equal(VfxResolutionScale.Half, settings.VfxResolution);
        Assert.Equal(VolumetricSamples.Medium, settings.VolumetricSamples);
        Assert.True(settings.BorderlessFullscreen);
        Assert.True(settings.VolumetricCloudsEnabled);
        Assert.Equal(TerrainQuality.High, settings.TerrainQuality);
        Assert.Equal(GeometryDetail.High, settings.GeometryDetail);

        Assert.Equal(0.50f, GraphicsSettings.GetResolutionScaleFactor(settings.VfxResolution));
        Assert.Equal((10, 15), GraphicsSettings.GetVolumetricStepBudget(settings.VolumetricSamples));

        var terrainHigh = GraphicsSettings.GetTerrainQualityConfig(settings.TerrainQuality);
        Assert.True(terrainHigh.VertexDisplacementEnabled);
        Assert.Equal(1.0f, terrainHigh.VertexDispScale);
        Assert.Equal(4, terrainHigh.PomSteps);
        Assert.Equal(45f, terrainHigh.DualOctaveMaxDistM);
        Assert.True(terrainHigh.BiplanarCliffsEnabled);
        Assert.True(terrainHigh.FullLeadrSggxEnabled);
        Assert.Equal(1.0f, terrainHigh.GroundCoverDensityScale);
        Assert.Equal(185f, terrainHigh.GroundCoverRing1MaxRadiusM);
        Assert.Equal(600f, terrainHigh.GroundCoverRing2MaxRadiusM);
    }

    [Fact]
    public void MissingOrCorruptJson_FallsBackToSafeDefaults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rtd-gfx-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string missingPath = Path.Combine(tempDir, "missing.json");
            var missingLoaded = GraphicsSettings.Load(missingPath);
            Assert.Equal(VfxResolutionScale.Half, missingLoaded.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, missingLoaded.VolumetricSamples);
            Assert.True(missingLoaded.BorderlessFullscreen);

            string corruptPath = Path.Combine(tempDir, "corrupt.json");
            File.WriteAllText(corruptPath, "{ this is not valid json !!!");
            var corruptLoaded = GraphicsSettings.Load(corruptPath);
            Assert.Equal(VfxResolutionScale.Half, corruptLoaded.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, corruptLoaded.VolumetricSamples);
            Assert.True(corruptLoaded.BorderlessFullscreen);

            // ResetToDefaults(persist: true) must unconditionally rewrite a corrupt file even when memory equals defaults
            corruptLoaded.ResetToDefaults(persist: true);
            string repairedJson = File.ReadAllText(corruptPath);
            Assert.DoesNotContain("not valid json", repairedJson, StringComparison.Ordinal);
            var repaired = new GraphicsSettings();
            Assert.True(repaired.LoadFromJson(repairedJson));
            Assert.Equal(VfxResolutionScale.Half, repaired.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, repaired.VolumetricSamples);
            Assert.True(repaired.BorderlessFullscreen);

            var outOfRange = new GraphicsSettings();
            Assert.True(outOfRange.LoadFromJson("""{"vfxResolutionScale":99,"volumetricSamples":42,"terrainQuality":99,"geometryDetail":99,"borderlessFullscreen":false}"""));
            Assert.Equal(VfxResolutionScale.Half, outOfRange.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, outOfRange.VolumetricSamples);
            Assert.Equal(TerrainQuality.High, outOfRange.TerrainQuality);
            Assert.Equal(GeometryDetail.High, outOfRange.GeometryDetail);
            Assert.False(outOfRange.BorderlessFullscreen);

            // Legacy JSON containing removed "sdfgiQuality" key and missing terrainQuality/geometryDetail loads cleanly
            var legacy = new GraphicsSettings();
            Assert.True(legacy.LoadFromJson("""{"vfxResolutionScale":"Half","volumetricSamples":"Medium","sdfgiQuality":"Balanced","borderlessFullscreen":true}"""));
            Assert.Equal(VfxResolutionScale.Half, legacy.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, legacy.VolumetricSamples);
            Assert.Equal(TerrainQuality.High, legacy.TerrainQuality);
            Assert.Equal(GeometryDetail.High, legacy.GeometryDetail);
            Assert.True(legacy.BorderlessFullscreen);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SaveAndReload_RoundtripsAllFieldsAndFiresChanged()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rtd-gfx-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string path = Path.Combine(tempDir, "graphics_settings.json");
            var settings = GraphicsSettings.Load(path);
            int changeEvents = 0;
            settings.Changed += _ => changeEvents++;

            settings.Apply(
                VfxResolutionScale.Full,
                VolumetricSamples.Ultra,
                borderlessFullscreen: false,
                volumetricCloudsEnabled: false,
                terrainQuality: TerrainQuality.Ultra,
                geometryDetail: GeometryDetail.Ultra,
                physicsDebrisGarnish: false,
                persist: true);
            Assert.Equal(1, changeEvents);
            Assert.True(File.Exists(path));

            // No-op apply must not fire duplicate Changed events
            settings.Apply(
                VfxResolutionScale.Full,
                VolumetricSamples.Ultra,
                borderlessFullscreen: false,
                volumetricCloudsEnabled: false,
                terrainQuality: TerrainQuality.Ultra,
                geometryDetail: GeometryDetail.Ultra,
                physicsDebrisGarnish: false,
                persist: true);
            Assert.Equal(1, changeEvents);

            var reloaded = GraphicsSettings.Load(path);
            Assert.Equal(VfxResolutionScale.Full, reloaded.VfxResolution);
            Assert.Equal(VolumetricSamples.Ultra, reloaded.VolumetricSamples);
            Assert.False(reloaded.BorderlessFullscreen);
            Assert.False(reloaded.VolumetricCloudsEnabled);
            Assert.Equal(TerrainQuality.Ultra, reloaded.TerrainQuality);
            Assert.Equal(GeometryDetail.Ultra, reloaded.GeometryDetail);
            Assert.False(reloaded.PhysicsDebrisGarnish);

            reloaded.ResetToDefaults(persist: true);
            var afterReset = GraphicsSettings.Load(path);
            Assert.Equal(VfxResolutionScale.Half, afterReset.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, afterReset.VolumetricSamples);
            Assert.True(afterReset.BorderlessFullscreen);
            Assert.True(afterReset.VolumetricCloudsEnabled);
            Assert.Equal(TerrainQuality.High, afterReset.TerrainQuality);
            Assert.Equal(GeometryDetail.High, afterReset.GeometryDetail);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PresetMappings_MatchSpecification()
    {
        Assert.Equal(0.50f, GraphicsSettings.GetResolutionScaleFactor(VfxResolutionScale.Half));
        Assert.Equal(0.75f, GraphicsSettings.GetResolutionScaleFactor(VfxResolutionScale.ThreeQuarter));
        Assert.Equal(1.00f, GraphicsSettings.GetResolutionScaleFactor(VfxResolutionScale.Full));

        Assert.Equal((8, 12), GraphicsSettings.GetVolumetricStepBudget(VolumetricSamples.Low));
        Assert.Equal((10, 15), GraphicsSettings.GetVolumetricStepBudget(VolumetricSamples.Medium));
        Assert.Equal((16, 24), GraphicsSettings.GetVolumetricStepBudget(VolumetricSamples.High));
        Assert.Equal((24, 36), GraphicsSettings.GetVolumetricStepBudget(VolumetricSamples.Ultra));

        var tMed = GraphicsSettings.GetTerrainQualityConfig(TerrainQuality.Medium);
        Assert.False(tMed.VertexDisplacementEnabled);
        Assert.Equal(0.0f, tMed.VertexDispScale);
        Assert.Equal(0, tMed.PomSteps);
        Assert.Equal(0f, tMed.DualOctaveMaxDistM);
        Assert.False(tMed.BiplanarCliffsEnabled);
        Assert.False(tMed.FullLeadrSggxEnabled);
        Assert.Equal(0.65f, tMed.GroundCoverDensityScale);
        Assert.Equal(135f, tMed.GroundCoverRing1MaxRadiusM);
        Assert.Equal(480f, tMed.GroundCoverRing2MaxRadiusM);

        var tHigh = GraphicsSettings.GetTerrainQualityConfig(TerrainQuality.High);
        Assert.True(tHigh.VertexDisplacementEnabled);
        Assert.Equal(1.0f, tHigh.VertexDispScale);
        Assert.Equal(4, tHigh.PomSteps);
        Assert.Equal(45f, tHigh.DualOctaveMaxDistM);
        Assert.True(tHigh.BiplanarCliffsEnabled);
        Assert.True(tHigh.FullLeadrSggxEnabled);

        var tUltra = GraphicsSettings.GetTerrainQualityConfig(TerrainQuality.Ultra);
        Assert.True(tUltra.VertexDisplacementEnabled);
        Assert.Equal(1.4f, tUltra.VertexDispScale);
        Assert.Equal(10, tUltra.PomSteps);
        Assert.Equal(90f, tUltra.DualOctaveMaxDistM);
        Assert.Equal(1.20f, tUltra.GroundCoverDensityScale);
        Assert.Equal(210f, tUltra.GroundCoverRing1MaxRadiusM);
        Assert.Equal(720f, tUltra.GroundCoverRing2MaxRadiusM);

        var aMed = GraphicsSettings.GetAtmosphereQualityConfig(TerrainQuality.Medium);
        Assert.Equal(2048, aMed.ShadowAtlasSize);
        Assert.Equal(ShadowFilterQualityLevel.SoftLow, aMed.ShadowFilterQuality);
        Assert.False(aMed.ShadowBlendSplits);
        Assert.False(aMed.UseFourSplits);
        Assert.Equal(220f, aMed.MaxShadowDistM);
        Assert.False(aMed.SsrEnabled);
        Assert.False(aMed.SsaoEnabled);

        var aHigh = GraphicsSettings.GetAtmosphereQualityConfig(TerrainQuality.High);
        Assert.Equal(4096, aHigh.ShadowAtlasSize);
        Assert.Equal(ShadowFilterQualityLevel.SoftLow, aHigh.ShadowFilterQuality);
        Assert.False(aHigh.ShadowBlendSplits);
        Assert.True(aHigh.UseFourSplits);
        Assert.Equal(280f, aHigh.MaxShadowDistM);
        Assert.False(aHigh.SsrEnabled);
        Assert.True(aHigh.SsaoEnabled);
        Assert.Equal(SsaoQualityLevel.Low, aHigh.SsaoQuality);
        Assert.Equal(1, aHigh.SsaoBlurPasses);

        var aUltra = GraphicsSettings.GetAtmosphereQualityConfig(TerrainQuality.Ultra);
        Assert.Equal(4096, aUltra.ShadowAtlasSize);
        Assert.Equal(ShadowFilterQualityLevel.SoftHigh, aUltra.ShadowFilterQuality);
        Assert.True(aUltra.ShadowBlendSplits);
        Assert.True(aUltra.UseFourSplits);
        Assert.Equal(320f, aUltra.MaxShadowDistM);
        Assert.True(aUltra.SsrEnabled);
        Assert.Equal(32, aUltra.SsrMaxSteps);
        Assert.True(aUltra.SsaoEnabled);
        Assert.Equal(SsaoQualityLevel.Medium, aUltra.SsaoQuality);
        Assert.Equal(2, aUltra.SsaoBlurPasses);

        var wMed = GraphicsSettings.GetWorldLodBudget(TerrainQuality.Medium);
        Assert.Equal(1200f, wMed.CityCullM);
        Assert.Equal(100f, wMed.CityShadowM);
        Assert.Equal(0f, wMed.CityArticulationM);
        Assert.False(wMed.CityArticulationShadow);
        Assert.False(wMed.ShelterShadow);
        Assert.Equal(20f, wMed.TreeLod0M);
        Assert.False(wMed.TreeLod0Shadow);
        Assert.False(wMed.TreeCharredShadow);
        Assert.Equal(45f, wMed.VehicleFarLodM);
        Assert.Equal(75f, wMed.VehicleShadowM);

        var wHigh = GraphicsSettings.GetWorldLodBudget(TerrainQuality.High);
        Assert.Equal(1350f, wHigh.CityCullM);
        Assert.Equal(140f, wHigh.CityShadowM);
        Assert.Equal(85f, wHigh.CityArticulationM);
        Assert.False(wHigh.CityArticulationShadow);
        Assert.False(wHigh.ShelterShadow);
        Assert.Equal(24f, wHigh.TreeLod0M);
        Assert.False(wHigh.TreeLod0Shadow);
        Assert.False(wHigh.TreeCharredShadow);
        Assert.Equal(60f, wHigh.TreeLod1M);
        Assert.Equal(170f, wHigh.TreeLod2M);
        Assert.Equal(52f, wHigh.VehicleFarLodM);
        Assert.Equal(48f, wHigh.VehicleFarHysteresisM);
        Assert.Equal(85f, wHigh.VehicleShadowM);

        var wUltra = GraphicsSettings.GetWorldLodBudget(TerrainQuality.Ultra);
        Assert.Equal(1550f, wUltra.CityCullM);
        Assert.Equal(180f, wUltra.CityShadowM);
        Assert.Equal(240f, wUltra.CityArticulationM);
        Assert.True(wUltra.CityArticulationShadow);
        Assert.True(wUltra.ShelterShadow);
        Assert.Equal(28f, wUltra.TreeLod0M);
        Assert.True(wUltra.TreeLod0Shadow);
        Assert.True(wUltra.TreeCharredShadow);
        Assert.Equal(76f, wUltra.TreeLod1M);
        Assert.Equal(230f, wUltra.TreeLod2M);
        Assert.Equal(68f, wUltra.VehicleFarLodM);
        Assert.Equal(120f, wUltra.VehicleShadowM);

        Assert.True(wMed.CityCullM <= wHigh.CityCullM && wHigh.CityCullM <= wUltra.CityCullM);
        Assert.True(wMed.CityShadowM <= wHigh.CityShadowM && wHigh.CityShadowM <= wUltra.CityShadowM);
        Assert.True(wMed.CityArticulationM <= wHigh.CityArticulationM && wHigh.CityArticulationM <= wUltra.CityArticulationM);
        Assert.True(wMed.TreeLod0M <= wHigh.TreeLod0M && wHigh.TreeLod0M <= wUltra.TreeLod0M);
        Assert.True(wMed.TreeLod1M <= wHigh.TreeLod1M && wHigh.TreeLod1M <= wUltra.TreeLod1M);
        Assert.True(wMed.TreeLod2M <= wHigh.TreeLod2M && wHigh.TreeLod2M <= wUltra.TreeLod2M);
        Assert.True(wMed.VehicleFarLodM <= wHigh.VehicleFarLodM && wHigh.VehicleFarLodM <= wUltra.VehicleFarLodM);
        Assert.True(wMed.VehicleFarHysteresisM <= wHigh.VehicleFarHysteresisM && wHigh.VehicleFarHysteresisM <= wUltra.VehicleFarHysteresisM);
        Assert.True(wMed.VehicleShadowM <= wHigh.VehicleShadowM && wHigh.VehicleShadowM <= wUltra.VehicleShadowM);
        Assert.True((aMed.SsaoEnabled ? 1 : 0) <= (aHigh.SsaoEnabled ? 1 : 0) && (aHigh.SsaoEnabled ? 1 : 0) <= (aUltra.SsaoEnabled ? 1 : 0));
        Assert.True(aMed.SsaoQuality <= aHigh.SsaoQuality && aHigh.SsaoQuality <= aUltra.SsaoQuality);
        Assert.True(aMed.SsaoBlurPasses <= aHigh.SsaoBlurPasses && aHigh.SsaoBlurPasses <= aUltra.SsaoBlurPasses);
    }

    [Fact]
    public void GeometryDetail_SerializationRoundTrip_BackwardCompat_AndMonotonicConfig()
    {
        // Backward-compatible load when legacy JSON lacks "geometryDetail"
        var legacy = new GraphicsSettings();
        Assert.True(legacy.LoadFromJson("""{"vfxResolutionScale":"Full","volumetricSamples":"High","terrainQuality":"Medium","borderlessFullscreen":false}"""));
        Assert.Equal(GeometryDetail.High, legacy.GeometryDetail);
        Assert.Equal(TerrainQuality.Medium, legacy.TerrainQuality);

        // Round-trip every GeometryDetail tier through disk JSON
        string tempDir = Path.Combine(Path.GetTempPath(), "rtd-geom-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string path = Path.Combine(tempDir, "graphics_settings.json");
            foreach (GeometryDetail tier in new[] { GeometryDetail.Low, GeometryDetail.Medium, GeometryDetail.High, GeometryDetail.Ultra })
            {
                var settings = GraphicsSettings.Load(path);
                settings.SetGeometryDetail(tier, persist: true);
                var reloaded = GraphicsSettings.Load(path);
                Assert.Equal(tier, reloaded.GeometryDetail);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        // Exact error-budget & CityKit fade-range mapping + monotonic progression
        GeometryDetailConfig gLow = GraphicsSettings.GetGeometryDetailConfig(GeometryDetail.Low);
        GeometryDetailConfig gMed = GraphicsSettings.GetGeometryDetailConfig(GeometryDetail.Medium);
        GeometryDetailConfig gHigh = GraphicsSettings.GetGeometryDetailConfig(GeometryDetail.High);
        GeometryDetailConfig gUltra = GraphicsSettings.GetGeometryDetailConfig(GeometryDetail.Ultra);

        Assert.Equal(2.25f, gLow.MainErrorBudgetPx);
        Assert.Equal(6.5f, gLow.ShadowErrorBudgetPx);
        Assert.Equal(55f, gLow.CityKitFadeStartM);
        Assert.Equal(68f, gLow.CityKitFadeEndM);

        Assert.Equal(1.5f, gMed.MainErrorBudgetPx);
        Assert.Equal(5.0f, gMed.ShadowErrorBudgetPx);
        Assert.Equal(72f, gMed.CityKitFadeStartM);
        Assert.Equal(86f, gMed.CityKitFadeEndM);

        Assert.Equal(1.0f, gHigh.MainErrorBudgetPx);
        Assert.Equal(4.0f, gHigh.ShadowErrorBudgetPx);
        Assert.Equal(88f, gHigh.CityKitFadeStartM);
        Assert.Equal(102f, gHigh.CityKitFadeEndM);

        Assert.Equal(0.75f, gUltra.MainErrorBudgetPx);
        Assert.Equal(3.0f, gUltra.ShadowErrorBudgetPx);
        Assert.Equal(105f, gUltra.CityKitFadeStartM);
        Assert.Equal(120f, gUltra.CityKitFadeEndM);

        // Higher GeometryDetail must strictly tighten error budgets and extend CityKit near-shell fade range
        Assert.True(gLow.MainErrorBudgetPx > gMed.MainErrorBudgetPx
                 && gMed.MainErrorBudgetPx > gHigh.MainErrorBudgetPx
                 && gHigh.MainErrorBudgetPx > gUltra.MainErrorBudgetPx);
        Assert.True(gLow.ShadowErrorBudgetPx > gMed.ShadowErrorBudgetPx
                 && gMed.ShadowErrorBudgetPx > gHigh.ShadowErrorBudgetPx
                 && gHigh.ShadowErrorBudgetPx > gUltra.ShadowErrorBudgetPx);
        Assert.True(gLow.CityKitFadeStartM < gMed.CityKitFadeStartM
                 && gMed.CityKitFadeStartM < gHigh.CityKitFadeStartM
                 && gHigh.CityKitFadeStartM < gUltra.CityKitFadeStartM);
        Assert.True(gLow.CityKitFadeEndM < gMed.CityKitFadeEndM
                 && gMed.CityKitFadeEndM < gHigh.CityKitFadeEndM
                 && gHigh.CityKitFadeEndM < gUltra.CityKitFadeEndM);

        foreach (GeometryDetailConfig cfg in new[] { gLow, gMed, gHigh, gUltra })
        {
            Assert.True(cfg.CityKitFadeStartM < cfg.CityKitFadeEndM);
        }
    }
}
