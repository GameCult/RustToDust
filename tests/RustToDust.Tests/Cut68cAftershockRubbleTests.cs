using System;
using System.IO;
using System.Numerics;
using RustToDust.Client;
using RustToDust.Core.Audio;
using Xunit;

namespace RustToDust.Tests;

public sealed class Cut68cAftershockRubbleTests
{
    [Fact]
    public void PcmSynth_BuildingCollapseGroanAndImpact_AreFiniteNonClippingAndSubBassHeavy()
    {
        PcmClipData groanWet = PcmSynth.Synthesize(ProceduralCueId.BuildingCollapseGroan, wetMixMode: true);
        PcmClipData groanDry = PcmSynth.Synthesize(ProceduralCueId.BuildingCollapseGroan, wetMixMode: false);
        PcmClipData impactWet = PcmSynth.Synthesize(ProceduralCueId.BuildingCollapseImpact, wetMixMode: true);
        PcmClipData impactDry = PcmSynth.Synthesize(ProceduralCueId.BuildingCollapseImpact, wetMixMode: false);

        Assert.Equal("building_collapse_groan", groanWet.Key);
        Assert.Equal("building_collapse_impact", impactWet.Key);
        Assert.False(groanWet.IsLoop);
        Assert.False(impactWet.IsLoop);

        Assert.InRange(groanDry.Samples.Length / (float)PcmSynth.SampleRate, 0.80f, 1.05f);
        Assert.InRange(impactDry.Samples.Length / (float)PcmSynth.SampleRate, 1.45f, 1.80f);

        foreach (var clip in new[] { groanWet, groanDry, impactWet, impactDry })
        {
            float peak = 0f;
            double sumSq = 0.0;
            for (int i = 0; i < clip.Samples.Length; i++)
            {
                float s = clip.Samples[i];
                Assert.True(float.IsFinite(s));
                float a = MathF.Abs(s);
                if (a > peak) peak = a;
                sumSq += s * s;
            }
            double rms = Math.Sqrt(sumSq / clip.Samples.Length);
            Assert.True(rms > 0.02, $"Cue '{clip.Key}' RMS unexpectedly quiet ({rms:F5}).");
            Assert.True(peak <= 0.93f, $"Cue '{clip.Key}' peak exceeded limit ({peak:F4}).");
        }

        // Verify building_collapse_impact has stronger low-frequency (< 90 Hz) energy than high-frequency (> 1 kHz) energy.
        double lowEnergy = ComputeGoertzelEnergy(impactDry.Samples, PcmSynth.SampleRate, 35.0)
            + ComputeGoertzelEnergy(impactDry.Samples, PcmSynth.SampleRate, 55.0);
        double highEnergy = ComputeGoertzelEnergy(impactDry.Samples, PcmSynth.SampleRate, 1800.0)
            + ComputeGoertzelEnergy(impactDry.Samples, PcmSynth.SampleRate, 3200.0);
        Assert.True(lowEnergy > highEnergy * 4.0,
            $"Expected building_collapse_impact sub-bass energy ({lowEnergy:F2}) to dominate highs ({highEnergy:F2}).");
    }

    [Fact]
    public void CameraJuiceState_BuildingSlamShake_AttenuatesWithDistanceAndDecaysToZero()
    {
        var near = new CameraJuiceState();
        var far = new CameraJuiceState();
        var outOfRange = new CameraJuiceState();

        var slamPos = new Vector3(100f, 0f, 100f);
        near.ApplyBuildingSlamShake(slamPos, new Vector3(115f, 0f, 100f), massKg: 120_000f, impactSpeedMps: 14f);
        far.ApplyBuildingSlamShake(slamPos, new Vector3(195f, 0f, 100f), massKg: 120_000f, impactSpeedMps: 14f);
        outOfRange.ApplyBuildingSlamShake(slamPos, new Vector3(260f, 0f, 100f), massKg: 120_000f, impactSpeedMps: 14f);

        Assert.True(near.Trauma > far.Trauma);
        Assert.True(far.Trauma > 0f);
        Assert.Equal(0f, outOfRange.Trauma);
        Assert.True(near.FootstepBumpY < 0f);

        for (int i = 0; i < 300; i++)
        {
            near.Update(1f / 60f, 0f, isVtol: false);
        }
        Assert.True(near.IsIdle);
        near.ComputeOffsets(out Vector3 posOff, out float pitchOff, out float yawOff, out float rollOff);
        Assert.Equal(Vector3.Zero, posOff);
        Assert.Equal(0f, pitchOff);
        Assert.Equal(0f, yawOff);
        Assert.Equal(0f, rollOff);
    }

    [Fact]
    public void GraphicsSettings_PhysicsDebrisGarnish_DefaultsAndRoundTrips()
    {
        var defaults = new GraphicsSettings();
        Assert.Equal(Environment.ProcessorCount >= 4, defaults.PhysicsDebrisGarnish);

        string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut68c-gfx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string path = Path.Combine(tempDir, "graphics_settings.json");
            var settings = GraphicsSettings.Load(path);
            settings.SetPhysicsDebrisGarnish(false, persist: true);

            var reloaded = GraphicsSettings.Load(path);
            Assert.False(reloaded.PhysicsDebrisGarnish);

            reloaded.SetPhysicsDebrisGarnish(true, persist: true);
            var reloadedOn = GraphicsSettings.Load(path);
            Assert.True(reloadedOn.PhysicsDebrisGarnish);

            reloadedOn.ResetToDefaults(persist: true);
            var afterReset = GraphicsSettings.Load(path);
            Assert.Equal(Environment.ProcessorCount >= 4, afterReset.PhysicsDebrisGarnish);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static double ComputeGoertzelEnergy(float[] samples, int sampleRate, double targetHz)
    {
        int n = Math.Min(samples.Length, sampleRate);
        double omega = 2.0 * Math.PI * targetHz / sampleRate;
        double coeff = 2.0 * Math.Cos(omega);
        double q0 = 0.0, q1 = 0.0, q2 = 0.0;
        for (int i = 0; i < n; i++)
        {
            q0 = coeff * q1 - q2 + samples[i];
            q2 = q1;
            q1 = q0;
        }
        return q1 * q1 + q2 * q2 - q1 * q2 * coeff;
    }
}
