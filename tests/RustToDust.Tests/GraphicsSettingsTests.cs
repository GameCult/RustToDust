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
        Assert.True(settings.KillShotCamEnabled);

        Assert.Equal(0.50f, GraphicsSettings.GetResolutionScaleFactor(settings.VfxResolution));
        Assert.Equal((10, 15), GraphicsSettings.GetVolumetricStepBudget(settings.VolumetricSamples));
        var sdfgi = GraphicsSettings.GetSdfgiConfig(settings.SdfgiQuality);
        Assert.True(sdfgi.Enabled);
        Assert.Equal(0.8f, sdfgi.MinCellSize);
        Assert.Equal(3, sdfgi.Cascades);
        Assert.True(sdfgi.HalfResolution);
        Assert.Equal(4, sdfgi.RayCount);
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
            Assert.True(outOfRange.LoadFromJson("""{"vfxResolutionScale":99,"volumetricSamples":42,"sdfgiQuality":77,"borderlessFullscreen":false}"""));
            Assert.Equal(VfxResolutionScale.Half, outOfRange.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, outOfRange.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Balanced, outOfRange.SdfgiQuality);
            Assert.False(outOfRange.BorderlessFullscreen);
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
                persist: true);
            Assert.Equal(1, changeEvents);
            Assert.True(File.Exists(path));

            // No-op apply must not fire duplicate Changed events
            settings.Apply(
                VfxResolutionScale.Full,
                VolumetricSamples.Ultra,
                SdfgiQuality.High,
                borderlessFullscreen: false,
                persist: true);
            Assert.Equal(1, changeEvents);

            var reloaded = GraphicsSettings.Load(path);
            Assert.Equal(VfxResolutionScale.Full, reloaded.VfxResolution);
            Assert.Equal(VolumetricSamples.Ultra, reloaded.VolumetricSamples);
            Assert.Equal(SdfgiQuality.High, reloaded.SdfgiQuality);
            Assert.False(reloaded.BorderlessFullscreen);
            Assert.True(reloaded.KillShotCamEnabled);

            reloaded.SetKillShotCamEnabled(false, persist: true);
            Assert.False(GraphicsSettings.Load(path).KillShotCamEnabled);

            reloaded.ResetToDefaults(persist: true);
            var afterReset = GraphicsSettings.Load(path);
            Assert.Equal(VfxResolutionScale.Half, afterReset.VfxResolution);
            Assert.Equal(VolumetricSamples.Medium, afterReset.VolumetricSamples);
            Assert.Equal(SdfgiQuality.Balanced, afterReset.SdfgiQuality);
            Assert.True(afterReset.BorderlessFullscreen);
            Assert.True(afterReset.KillShotCamEnabled);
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
    }
}
