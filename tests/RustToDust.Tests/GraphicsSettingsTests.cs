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
        Assert.Equal(SdfgiQuality.Balanced, settings.SdfgiQuality);
        Assert.True(settings.BorderlessFullscreen);
        Assert.True(settings.VolumetricCloudsEnabled);
        Assert.Equal(TerrainQuality.High, settings.TerrainQuality);

        Assert.Equal(0.50f, GraphicsSettings.GetResolutionScaleFactor(settings.VfxResolution));
        Assert.Equal((10, 15), GraphicsSettings.GetVolumetricStepBudget(settings.VolumetricSamples));
        var sdfgi = GraphicsSettings.GetSdfgiConfig(settings.SdfgiQuality);
        Assert.True(sdfgi.Enabled);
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
            Assert.Equal(SdfgiQuality.Balanced, missingLoaded.SdfgiQuality);
            Assert.True(missingLoaded.BorderlessFullscreen);

            string corruptPath = Path.Combine(tempDir, "corrupt.json");
            File.WriteAllText(corruptPath, "{ this is not valid json !!!");
            var corruptLoaded = GraphicsSettings.Load(corruptPath);
            Assert.Equal(VfxResolutionScale.Half, corruptLoaded.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, corruptLoaded.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Balanced, corruptLoaded.SdfgiQuality);
            Assert.True(corruptLoaded.BorderlessFullscreen);

            // ResetToDefaults(persist: true) must unconditionally rewrite a corrupt file even when memory equals defaults
            corruptLoaded.ResetToDefaults(persist: true);
            string repairedJson = File.ReadAllText(corruptPath);
            Assert.DoesNotContain("not valid json", repairedJson, StringComparison.Ordinal);
            var repaired = new GraphicsSettings();
            Assert.True(repaired.LoadFromJson(repairedJson));
            Assert.Equal(VfxResolutionScale.Half, repaired.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, repaired.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Balanced, repaired.SdfgiQuality);
            Assert.True(repaired.BorderlessFullscreen);

            var outOfRange = new GraphicsSettings();
            Assert.True(outOfRange.LoadFromJson("""{"vfxResolutionScale":99,"volumetricSamples":42,"sdfgiQuality":77,"terrainQuality":99,"borderlessFullscreen":false}"""));
            Assert.Equal(VfxResolutionScale.Half, outOfRange.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, outOfRange.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Balanced, outOfRange.SdfgiQuality);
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
            Assert.Equal(SdfgiQuality.Balanced, afterReset.SdfgiQuality);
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
    }
}
