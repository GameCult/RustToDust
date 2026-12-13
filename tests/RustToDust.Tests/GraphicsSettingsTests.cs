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
        Assert.Equal(SdfgiQuality.Off, settings.SdfgiQuality);
        Assert.True(settings.BorderlessFullscreen);
        Assert.True(settings.VolumetricCloudsEnabled);
        Assert.Equal(TerrainQuality.High, settings.TerrainQuality);

        Assert.Equal(0.50f, GraphicsSettings.GetResolutionScaleFactor(settings.VfxResolution));
        Assert.Equal((10, 15), GraphicsSettings.GetVolumetricStepBudget(settings.VolumetricSamples));
        var sdfgi = GraphicsSettings.GetSdfgiConfig(settings.SdfgiQuality);
        Assert.False(sdfgi.Enabled);
        Assert.Equal(0.8f, sdfgi.MinCellSize);
        Assert.Equal(3, sdfgi.Cascades);
        Assert.True(sdfgi.HalfResolution);
        Assert.Equal(4, sdfgi.RayCount);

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
            Assert.Equal(SdfgiQuality.Off, missingLoaded.SdfgiQuality);
            Assert.True(missingLoaded.BorderlessFullscreen);

            string corruptPath = Path.Combine(tempDir, "corrupt.json");
            File.WriteAllText(corruptPath, "{ this is not valid json !!!");
            var corruptLoaded = GraphicsSettings.Load(corruptPath);
            Assert.Equal(VfxResolutionScale.Half, corruptLoaded.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, corruptLoaded.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Off, corruptLoaded.SdfgiQuality);
            Assert.True(corruptLoaded.BorderlessFullscreen);

            // ResetToDefaults(persist: true) must unconditionally rewrite a corrupt file even when memory equals defaults
            corruptLoaded.ResetToDefaults(persist: true);
            string repairedJson = File.ReadAllText(corruptPath);
            Assert.DoesNotContain("not valid json", repairedJson, StringComparison.Ordinal);
            var repaired = new GraphicsSettings();
            Assert.True(repaired.LoadFromJson(repairedJson));
            Assert.Equal(VfxResolutionScale.Half, repaired.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, repaired.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Off, repaired.SdfgiQuality);
            Assert.True(repaired.BorderlessFullscreen);

            var outOfRange = new GraphicsSettings();
            Assert.True(outOfRange.LoadFromJson("""{"vfxResolutionScale":99,"volumetricSamples":42,"sdfgiQuality":77,"terrainQuality":99,"borderlessFullscreen":false}"""));
            Assert.Equal(VfxResolutionScale.Half, outOfRange.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, outOfRange.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Off, outOfRange.SdfgiQuality);
            Assert.Equal(TerrainQuality.High, outOfRange.TerrainQuality);
            Assert.False(outOfRange.BorderlessFullscreen);

            // Legacy JSON missing terrainQuality migrates cleanly to TerrainQuality.High
            var legacy = new GraphicsSettings();
            Assert.True(legacy.LoadFromJson("""{"vfxResolutionScale":"Half","volumetricSamples":"Medium","sdfgiQuality":"Balanced","borderlessFullscreen":true}"""));
            Assert.Equal(TerrainQuality.High, legacy.TerrainQuality);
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
                SdfgiQuality.High,
                borderlessFullscreen: false,
                volumetricCloudsEnabled: false,
                terrainQuality: TerrainQuality.Ultra,
                persist: true);
            Assert.Equal(1, changeEvents);
            Assert.True(File.Exists(path));

            // No-op apply must not fire duplicate Changed events
            settings.Apply(
                VfxResolutionScale.Full,
                VolumetricSamples.Ultra,
                SdfgiQuality.High,
                borderlessFullscreen: false,
                volumetricCloudsEnabled: false,
                terrainQuality: TerrainQuality.Ultra,
                persist: true);
            Assert.Equal(1, changeEvents);

            var reloaded = GraphicsSettings.Load(path);
            Assert.Equal(VfxResolutionScale.Full, reloaded.VfxResolution);
            Assert.Equal(VolumetricSamples.Ultra, reloaded.VolumetricSamples);
            Assert.Equal(SdfgiQuality.High, reloaded.SdfgiQuality);
            Assert.False(reloaded.BorderlessFullscreen);
            Assert.False(reloaded.VolumetricCloudsEnabled);
            Assert.Equal(TerrainQuality.Ultra, reloaded.TerrainQuality);

            reloaded.ResetToDefaults(persist: true);
            var afterReset = GraphicsSettings.Load(path);
            Assert.Equal(VfxResolutionScale.Half, afterReset.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, afterReset.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Off, afterReset.SdfgiQuality);
            Assert.True(afterReset.BorderlessFullscreen);
            Assert.True(afterReset.VolumetricCloudsEnabled);
            Assert.Equal(TerrainQuality.High, afterReset.TerrainQuality);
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

        Assert.False(GraphicsSettings.GetSdfgiConfig(SdfgiQuality.Off).Enabled);

        var balanced = GraphicsSettings.GetSdfgiConfig(SdfgiQuality.Balanced);
        Assert.True(balanced.Enabled);
        Assert.Equal(0.8f, balanced.MinCellSize);
        Assert.Equal(3, balanced.Cascades);
        Assert.True(balanced.HalfResolution);
        Assert.Equal(4, balanced.RayCount);

        var high = GraphicsSettings.GetSdfgiConfig(SdfgiQuality.High);
        Assert.True(high.Enabled);
        Assert.Equal(0.4f, high.MinCellSize);
        Assert.Equal(4, high.Cascades);
        Assert.False(high.HalfResolution);
        Assert.Equal(8, high.RayCount);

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
        Assert.Equal(2048, aHigh.ShadowAtlasSize);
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
        Assert.Equal(280f, wMed.CityLod1M);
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
        Assert.Equal(340f, wHigh.CityLod1M);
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
        Assert.Equal(2000f, wHigh.TreeImpostorM);
        Assert.Equal(52f, wHigh.VehicleFarLodM);
        Assert.Equal(48f, wHigh.VehicleFarHysteresisM);
        Assert.Equal(85f, wHigh.VehicleShadowM);

        var wUltra = GraphicsSettings.GetWorldLodBudget(TerrainQuality.Ultra);
        Assert.Equal(450f, wUltra.CityLod1M);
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
        Assert.Equal(2200f, wUltra.TreeImpostorM);
        Assert.Equal(68f, wUltra.VehicleFarLodM);
        Assert.Equal(120f, wUltra.VehicleShadowM);

        Assert.True(wMed.CityLod1M <= wHigh.CityLod1M && wHigh.CityLod1M <= wUltra.CityLod1M);
        Assert.True(wMed.CityCullM <= wHigh.CityCullM && wHigh.CityCullM <= wUltra.CityCullM);
        Assert.True(wMed.CityShadowM <= wHigh.CityShadowM && wHigh.CityShadowM <= wUltra.CityShadowM);
        Assert.True(wMed.CityArticulationM <= wHigh.CityArticulationM && wHigh.CityArticulationM <= wUltra.CityArticulationM);
        Assert.True(wMed.TreeLod0M <= wHigh.TreeLod0M && wHigh.TreeLod0M <= wUltra.TreeLod0M);
        Assert.True(wMed.TreeLod1M <= wHigh.TreeLod1M && wHigh.TreeLod1M <= wUltra.TreeLod1M);
        Assert.True(wMed.TreeLod2M <= wHigh.TreeLod2M && wHigh.TreeLod2M <= wUltra.TreeLod2M);
        Assert.True(wMed.TreeImpostorM <= wHigh.TreeImpostorM && wHigh.TreeImpostorM <= wUltra.TreeImpostorM);
        Assert.True(wMed.VehicleFarLodM <= wHigh.VehicleFarLodM && wHigh.VehicleFarLodM <= wUltra.VehicleFarLodM);
        Assert.True(wMed.VehicleFarHysteresisM <= wHigh.VehicleFarHysteresisM && wHigh.VehicleFarHysteresisM <= wUltra.VehicleFarHysteresisM);
        Assert.True(wMed.VehicleShadowM <= wHigh.VehicleShadowM && wHigh.VehicleShadowM <= wUltra.VehicleShadowM);
        Assert.True((aMed.SsaoEnabled ? 1 : 0) <= (aHigh.SsaoEnabled ? 1 : 0) && (aHigh.SsaoEnabled ? 1 : 0) <= (aUltra.SsaoEnabled ? 1 : 0));
        Assert.True(aMed.SsaoQuality <= aHigh.SsaoQuality && aHigh.SsaoQuality <= aUltra.SsaoQuality);
        Assert.True(aMed.SsaoBlurPasses <= aHigh.SsaoBlurPasses && aHigh.SsaoBlurPasses <= aUltra.SsaoBlurPasses);
    }
}
