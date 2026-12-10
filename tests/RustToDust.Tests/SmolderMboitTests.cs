using System;
using System.Numerics;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class SmolderMboitTests
{
    [Fact]
    public void ComputeQuadraticChordMoments_FullInterval_MatchesAnalyticalUniformQuadraticMoments()
    {
        // For w(u) = (3/4)*(1 - u^2) on [-1, 1] (zm = 0, h = 1):
        // mu1 = 0, mu2 = 1/5 = 0.2, mu3 = 0, mu4 = 3/35
        Vector4 m = SmolderMboit.ComputeQuadraticChordMoments(-1.0f, 1.0f);
        Assert.Equal(0.0f, m.X, 1e-5f);
        Assert.Equal(0.2f, m.Y, 1e-5f);
        Assert.Equal(0.0f, m.Z, 1e-5f);
        Assert.Equal(3.0f / 35.0f, m.W, 1e-5f);
    }

    [Fact]
    public void EvaluateTransmittance_IsMonotonicInDepth_ForSingleAndMultiSlabPlumes()
    {
        // 1. Single thick plume slab around z in [-0.35, -0.05]
        Vector4 single = SmolderMboit.ComputeQuadraticChordMoments(-0.35f, -0.05f);
        AssertMonotonicTransmittance(b0: 3.5f, single, expectedBackMax: 0.12f);

        // 2. Two separated overlapping smoke plumes along the same sun ray (order-independent sum)
        float tauA = 2.0f;
        float tauB = 2.5f;
        Vector4 mA = SmolderMboit.ComputeQuadraticChordMoments(-0.65f, -0.40f);
        Vector4 mB = SmolderMboit.ComputeQuadraticChordMoments(0.20f, 0.55f);
        Vector4 combined = (tauA * mA + tauB * mB) / (tauA + tauB);
        AssertMonotonicTransmittance(tauA + tauB, combined, expectedBackMax: 0.08f);

        // 3. Extreme boundary near-Dirac slab at z = +0.96 (exercises FP16 moment-cone edge)
        Vector4 edge = SmolderMboit.ComputeQuadraticChordMoments(0.95f, 0.97f);
        AssertMonotonicTransmittance(b0: 4.0f, edge, expectedBackMax: 0.15f);
    }

    [Fact]
    public void EvaluateTransmittance_DegenerateZeroAndHugeOpticalDepth_ZeroNaNAndBounded()
    {
        Vector4[] testMoments =
        {
            Vector4.Zero,
            new Vector4(1f, 1f, 1f, 1f),
            new Vector4(-1f, 1f, -1f, 1f),
            new Vector4(0f, 0f, 0f, 0f),
            new Vector4(0f, 1f / 3f, 0f, 0.2f),
            new Vector4(float.NaN, 0f, 0f, 0f),
            new Vector4(0.5f, float.PositiveInfinity, 0f, 1f)
        };

        float[] testB0 = { 0f, 1e-5f, 1e-3f, 0.5f, 4.0f, 50.0f, 1e6f, -5.0f, float.NaN, float.PositiveInfinity };
        float[] testZ0 = { -1.5f, -1f, -0.5f, 0f, 0.5f, 1f, 1.5f, float.NaN };

        foreach (Vector4 m in testMoments)
        {
            foreach (float b0 in testB0)
            {
                foreach (float z0 in testZ0)
                {
                    float t = SmolderMboit.EvaluateTransmittance(b0, m, z0);
                    Assert.True(float.IsFinite(t), $"Expected finite T for b0={b0}, z0={z0}, m={m}");
                    Assert.InRange(t, 0f, 1f);

                    if (float.IsFinite(b0) && b0 <= 1e-3f)
                    {
                        Assert.Equal(1.0f, t);
                    }
                }
            }
        }

        // Behind a thick plume (b0 = 20, slab centered at 0), transmittance at z0 = +1 must be near zero
        Vector4 thick = SmolderMboit.ComputeQuadraticChordMoments(-0.2f, 0.2f);
        float tBack = SmolderMboit.EvaluateTransmittance(20.0f, thick, 1.0f);
        Assert.True(tBack < 1e-4f, $"Expected thick shadow T < 1e-4, got {tBack}");
    }

    [Fact]
    public void BuildLightViewProjColumns_TexelSnappingInvariance_OnCameraPan()
    {
        Vector3 sunDir = Vector3.Normalize(new Vector3(0.45f, 0.55f, 0.70f));
        Vector3 camPos0 = new(12f, 28f, -40f);
        Vector3 camFwd = Vector3.Normalize(new Vector3(0.25f, -0.35f, -0.90f));
        Vector3 worldProbe = new(35f, 2f, -95f);

        SmolderMboit.BuildLightViewProjColumns(sunDir, camPos0, camFwd, out var c0, out var c1, out var c2, out var c3);
        Vector3 lp0 = SmolderMboit.TransformPoint(in c0, in c1, in c2, in c3, worldProbe);

        // 1. Sub-texel camera jitter (< 0.15 m) along light basis MUST keep worldProbe UV locked to zero drift
        Vector3 lightRight = Vector3.Normalize(new Vector3(c0.X, c1.X, c2.X));
        Vector3 lightUp = Vector3.Normalize(new Vector3(c0.Y, c1.Y, c2.Y));
        Vector3 camJittered = camPos0 + lightRight * 0.12f - lightUp * 0.14f;

        SmolderMboit.BuildLightViewProjColumns(sunDir, camJittered, camFwd, out var j0, out var j1, out var j2, out var j3);
        Vector3 lpJittered = SmolderMboit.TransformPoint(in j0, in j1, in j2, in j3, worldProbe);
        Assert.Equal(lp0.X, lpJittered.X, 1e-5f);
        Assert.Equal(lp0.Y, lpJittered.Y, 1e-5f);

        // 2. Large camera pan (25 m) shifts UV by exact integer texels (zero fractional texel swimming)
        Vector3 camPanned = camPos0 + lightRight * 25.0f + lightUp * 17.5f;
        SmolderMboit.BuildLightViewProjColumns(sunDir, camPanned, camFwd, out var p0, out var p1, out var p2, out var p3);
        Vector3 lpPanned = SmolderMboit.TransformPoint(in p0, in p1, in p2, in p3, worldProbe);

        float texelDeltaU = (lpPanned.X - lp0.X) * SmolderMboit.ShadowMapResolution;
        float texelDeltaV = (lpPanned.Y - lp0.Y) * SmolderMboit.ShadowMapResolution;
        Assert.True(MathF.Abs(texelDeltaU - MathF.Round(texelDeltaU)) < 1e-3f,
            $"Expected exact integer texel shift in U, got {texelDeltaU}");
        Assert.True(MathF.Abs(texelDeltaV - MathF.Round(texelDeltaV)) < 1e-3f,
            $"Expected exact integer texel shift in V, got {texelDeltaV}");

        // 3. Moving a point away from the sun (-sunDir) MUST strictly increase light depth lp.z
        Vector3 downSunProbe = worldProbe - sunDir * 40.0f;
        Vector3 lpDownSun = SmolderMboit.TransformPoint(in c0, in c1, in c2, in c3, downSunProbe);
        Assert.Equal(lp0.X, lpDownSun.X, 1e-4f);
        Assert.Equal(lp0.Y, lpDownSun.Y, 1e-4f);
        Assert.True(lpDownSun.Z > lp0.Z + 40.0f / SmolderMboit.DepthSpanMeters - 1e-4f);

        // 4. Inverse ray reconstruction (matching smoke_mboit_splat.glsl) must round-trip worldProbe exactly
        Vector3 lightRayDir = Vector3.Normalize(new Vector3(c0.Z, c1.Z, c2.Z));
        Vector3 ro = lightRight * ((lp0.X - c3.X) * SmolderMboit.WorldExtentMeters)
                   + lightUp * ((lp0.Y - c3.Y) * SmolderMboit.WorldExtentMeters)
                   + lightRayDir * (-c3.Z * SmolderMboit.DepthSpanMeters);
        Vector3 reconstructed = ro + lightRayDir * (lp0.Z * SmolderMboit.DepthSpanMeters);
        Assert.True(Vector3.Distance(worldProbe, reconstructed) < 1e-3f,
            $"Inverse light ray reconstruction drifted by {Vector3.Distance(worldProbe, reconstructed)} m");
    }

    [Fact]
    public void BuildLightViewProjColumns_DepthSnappingInvariance_OnSubTexelRayJitter()
    {
        Vector3 sunDir = Vector3.Normalize(new Vector3(0.45f, 0.55f, 0.70f));
        Vector3 lightRayDir = -sunDir;
        Vector3 camFwd = Vector3.Normalize(new Vector3(0.25f, -0.35f, -0.90f));
        Vector3 horizFwd = Vector3.Normalize(new Vector3(camFwd.X, 0f, camFwd.Z));
        Vector3 worldProbe = new(35f, 2f, -95f);

        float depthTexel = SmolderMboit.DepthSpanMeters / SmolderMboit.ShadowMapResolution;
        Vector3 camPosBase = new(12f, 28f, -40f);
        Vector3 focusBase = camPosBase + horizFwd * SmolderMboit.ShadowFocusAheadMeters;
        float depthCoord = Vector3.Dot(focusBase, lightRayDir) / depthTexel;
        float fracOffset = (depthCoord - MathF.Round(depthCoord)) * depthTexel;
        Vector3 camPos0 = camPosBase - lightRayDir * fracOffset;

        SmolderMboit.BuildLightViewProjColumns(sunDir, camPos0, camFwd, out var c0, out var c1, out var c2, out var c3);
        Vector3 lp0 = SmolderMboit.TransformPoint(in c0, in c1, in c2, in c3, worldProbe);

        // Sub-texel 0.25 * depthTexel shift along lightRayDir MUST keep lp.Z locked (zero Z swimming)
        Vector3 camJittered = camPos0 + lightRayDir * (0.25f * depthTexel);
        SmolderMboit.BuildLightViewProjColumns(sunDir, camJittered, camFwd, out var j0, out var j1, out var j2, out var j3);
        Vector3 lpJittered = SmolderMboit.TransformPoint(in j0, in j1, in j2, in j3, worldProbe);
        Assert.Equal(lp0.Z, lpJittered.Z, 1e-5f);

        // 15 m shift along lightRayDir MUST shift lp.Z by an exact integer multiple of depthTexel / DepthSpanMeters
        Vector3 camShifted = camPos0 + lightRayDir * 15.0f;
        SmolderMboit.BuildLightViewProjColumns(sunDir, camShifted, camFwd, out var s0, out var s1, out var s2, out var s3);
        Vector3 lpShifted = SmolderMboit.TransformPoint(in s0, in s1, in s2, in s3, worldProbe);
        float zStepUnit = depthTexel / SmolderMboit.DepthSpanMeters;
        float zSteps = (lpShifted.Z - lp0.Z) / zStepUnit;
        Assert.True(MathF.Abs(zSteps - MathF.Round(zSteps)) < 1e-3f && MathF.Abs(zSteps) >= 1f,
            $"Expected exact integer depthTexel shift for 15m ray pan, got {zSteps}");
    }

    [Fact]
    public void PremultipliedMomentBilinearFiltering_EliminatesPhantomFrontRim_AtPlumeEdges()
    {
        // Occupied plume texel spanning z_f in [0.30, 0.50] (light NDC [-0.40, 0.00]) with b0 = 4.0
        const float b0 = 4.0f;
        float za = 2.0f * 0.30f - 1.0f;
        float zb = 2.0f * 0.50f - 1.0f;
        Vector4 mu = SmolderMboit.ComputeQuadraticChordMoments(za, zb);
        Vector4 sum14 = b0 * mu;

        // Surface in front of the plume (z_surf = 0.10 -> z0 = -0.80) and behind it (z_surf = 0.70 -> z0 = 0.40)
        float zFront = 2.0f * 0.10f - 1.0f;
        float zBack = 2.0f * 0.70f - 1.0f;

        float[] weights = { 0.25f, 0.50f, 0.75f };
        foreach (float w in weights)
        {
            float b0Interp = w * b0;
            Vector4 sum14Interp = w * sum14;
            Vector4 momentsPremul = sum14Interp / b0Interp;

            float tFront = SmolderMboit.EvaluateTransmittance(b0Interp, momentsPremul, zFront);
            Assert.True(tFront >= 0.995f,
                $"Expected pre-multiplied bilinear edge w={w:F2} at z_surf=0.10 to stay unshadowed (>=0.995), got {tFront:F4}");

            float tBack = SmolderMboit.EvaluateTransmittance(b0Interp, momentsPremul, zBack);
            float expectedFullShadow = MathF.Exp(-b0Interp);
            Assert.True(tBack <= expectedFullShadow + 0.03f,
                $"Expected pre-multiplied bilinear edge w={w:F2} behind plume at z_surf=0.70 to cast full shadow (~{expectedFullShadow:F4}), got {tBack:F4}");
        }
    }

    private static void AssertMonotonicTransmittance(float b0, Vector4 moments, float expectedBackMax)
    {
        float prevT = 1.0f;
        for (int i = 0; i <= 200; i++)
        {
            float z0 = -1.0f + 2.0f * (i / 200.0f);
            float t = SmolderMboit.EvaluateTransmittance(b0, moments, z0);
            Assert.True(float.IsFinite(t) && t >= 0f && t <= 1f, $"Out-of-range T={t} at z0={z0}");
            Assert.True(t <= prevT + 1e-4f, $"Non-monotonic T at z0={z0}: prev={prevT}, curr={t}");
            prevT = t;
        }
        float tFront = SmolderMboit.EvaluateTransmittance(b0, moments, -1.0f);
        float tBack = SmolderMboit.EvaluateTransmittance(b0, moments, 1.0f);
        Assert.True(tFront > 0.90f, $"Expected sunward T > 0.90, got {tFront}");
        Assert.True(tBack <= expectedBackMax, $"Expected shadowed T <= {expectedBackMax}, got {tBack}");
    }
}
