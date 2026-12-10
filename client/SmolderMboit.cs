using System;
using System.Numerics;

namespace RustToDust.Client;

/// <summary>
/// Pure-.NET math &amp; texel-snapped light-projection authority for Cut 15b Smolder 4-Moment MBOIT
/// volumetric smoke shadows. Shared directly by <see cref="VolumetricCompositorEffect"/> and
/// headless xUnit tests so light-space projection, quadratic chord moments, and Hamburger
/// Cholesky transmittance reconstruction stay single-source-of-truth.
/// </summary>
public static class SmolderMboit
{
    public const int ShadowMapResolution = 512;
    public const float WorldExtentMeters = 400.0f;
    public const float TexelWorldMeters = WorldExtentMeters / ShadowMapResolution; // 0.78125 m
    public const float DepthSpanMeters = 640.0f;
    public const float ShadowFocusAheadMeters = 95.0f;
    public const float DefaultShadowStrength = 0.88f;
    public const float DefaultAmbientFloor = 0.44f;
    public const float HamburgerInteriorBias = 0.0015f;

    /// <summary>
    /// Builds the column-major orthogonal <c>lightViewProj</c> mapping world-space coordinates
    /// directly into <c>(u, v, depth01, 1)</c> in <c>[0, 1]^3</c>, with XY snapped to
    /// <c>worldExtent / 512</c> (<c>0.78125 m</c>) world texels along the light basis to prevent
    /// camera-pan shadow edge swimming.
    /// </summary>
    public static void BuildLightViewProjColumns(
        Vector3 sunDir,
        Vector3 camPos,
        Vector3 camFwd,
        out Vector4 col0,
        out Vector4 col1,
        out Vector4 col2,
        out Vector4 col3,
        float worldExtent = WorldExtentMeters,
        float depthSpan = DepthSpanMeters)
    {
        Vector3 toSun = sunDir.LengthSquared() > 1e-6f
            ? Vector3.Normalize(sunDir)
            : Vector3.Normalize(new Vector3(0.45f, 0.55f, 0.70f));

        // Light rays travel away from the sun so depth01 increases from sunward toward ground/shadows.
        Vector3 lightRayDir = -toSun;
        Vector3 refUp = MathF.Abs(toSun.Y) > 0.98f ? Vector3.UnitZ : Vector3.UnitY;
        Vector3 lightRight = Vector3.Normalize(Vector3.Cross(refUp, toSun));
        Vector3 lightUp = Vector3.Normalize(Vector3.Cross(toSun, lightRight));

        Vector3 horizFwd = new(camFwd.X, 0f, camFwd.Z);
        if (horizFwd.LengthSquared() > 1e-5f)
        {
            horizFwd = Vector3.Normalize(horizFwd);
        }
        else
        {
            horizFwd = new Vector3(0f, 0f, -1f);
        }

        Vector3 shadowFocus = camPos + horizFwd * ShadowFocusAheadMeters;

        float extent = MathF.Max(16f, worldExtent);
        float dSpan = MathF.Max(16f, depthSpan);
        float texelWorld = extent / ShadowMapResolution;
        float depthTexel = dSpan / ShadowMapResolution;

        float focusRight = MathF.Round(Vector3.Dot(shadowFocus, lightRight) / texelWorld) * texelWorld;
        float focusUp = MathF.Round(Vector3.Dot(shadowFocus, lightUp) / texelWorld) * texelWorld;
        float focusDepth = MathF.Round(Vector3.Dot(shadowFocus, lightRayDir) / depthTexel) * depthTexel;

        float invE = 1.0f / extent;
        float invD = 1.0f / dSpan;

        col0 = new Vector4(lightRight.X * invE, lightUp.X * invE, lightRayDir.X * invD, 0f);
        col1 = new Vector4(lightRight.Y * invE, lightUp.Y * invE, lightRayDir.Y * invD, 0f);
        col2 = new Vector4(lightRight.Z * invE, lightUp.Z * invE, lightRayDir.Z * invD, 0f);
        col3 = new Vector4(
            0.5f - focusRight * invE,
            0.5f - focusUp * invE,
            0.5f - focusDepth * invD,
            1f);
    }

    public static Vector3 TransformPoint(
        in Vector4 col0,
        in Vector4 col1,
        in Vector4 col2,
        in Vector4 col3,
        Vector3 worldPos)
    {
        Vector4 v = col0 * worldPos.X + col1 * worldPos.Y + col2 * worldPos.Z + col3;
        return new Vector3(v.X, v.Y, v.Z);
    }

    /// <summary>
    /// Closed-form power moments <c>(mu1..mu4)</c> for the quadratic density profile
    /// <c>w(u) = (3/4)*(1 - u^2)</c> on <c>[za, zb] subset [-1, 1]</c>.
    /// </summary>
    public static Vector4 ComputeQuadraticChordMoments(float za, float zb)
    {
        float a = Math.Clamp(MathF.Min(za, zb), -1f, 1f);
        float b = Math.Clamp(MathF.Max(za, zb), -1f, 1f);
        float zm = 0.5f * (a + b);
        float h = 0.5f * (b - a);
        float zm2 = zm * zm;
        float h2 = h * h;

        float mu1 = zm;
        float mu2 = zm2 + 0.2f * h2;
        float mu3 = zm * (zm2 + 0.6f * h2);
        float mu4 = zm2 * zm2 + 1.2f * zm2 * h2 + (3.0f / 35.0f) * h2 * h2;
        return new Vector4(mu1, mu2, mu3, mu4);
    }

    /// <summary>
    /// Exact 4-moment Hamburger Hankel Cholesky CDF matching <c>computeHamburgerCDF</c> in GLSL.
    /// Guarded against FP16 moment-cone boundary collapse, singular Cholesky, and NaN/Inf.
    /// </summary>
    public static float ComputeHamburgerCdf(Vector4 rawMoments, float z0)
    {
        if (!float.IsFinite(rawMoments.X) || !float.IsFinite(rawMoments.Y) ||
            !float.IsFinite(rawMoments.Z) || !float.IsFinite(rawMoments.W) ||
            !float.IsFinite(z0))
        {
            return 0f;
        }

        float z = Math.Clamp(z0, -1f, 1f);
        Vector4 interior = new(0f, 1.0f / 3.0f, 0f, 0.20f);
        Vector4 b = Vector4.Lerp(rawMoments, interior, HamburgerInteriorBias);

        float l10 = b.X;
        float l20 = b.Y;
        float l11 = MathF.Sqrt(MathF.Max(1e-6f, b.Y - l10 * l10));
        float l21 = (b.Z - l10 * l20) / l11;
        float l22 = MathF.Sqrt(MathF.Max(1e-6f, b.W - l20 * l20 - l21 * l21));

        float y1 = (z - l10) / l11;
        float y2 = (z * z - l20 - l21 * y1) / l22;

        float c2 = y2 / l22;
        float c1 = (y1 - l21 * c2) / l11;
        float c0 = 1.0f - l10 * c1 - l20 * c2;

        if (MathF.Abs(c2) < 1e-6f)
        {
            float root = MathF.Abs(c1) > 1e-6f ? -c0 / c1 : z + 10.0f;
            if (root >= z)
            {
                return 0f;
            }
            return Math.Clamp((z - b.X) / MathF.Max(1e-5f, z - root), 0f, 1f);
        }

        float disc = MathF.Sqrt(MathF.Max(0f, c1 * c1 - 4.0f * c0 * c2));
        float inv2a = 0.5f / c2;
        float rA = (-c1 - disc) * inv2a;
        float rB = (-c1 + disc) * inv2a;
        float z1 = MathF.Min(rA, rB);
        float z2 = MathF.Max(rA, rB);

        if (z <= z1)
        {
            return 0f;
        }
        if (z <= z2)
        {
            float denom = MathF.Max(1e-5f, (z - z1) * (z2 - z1));
            return Math.Clamp((z * z2 - b.X * (z + z2) + b.Y) / denom, 0f, 1f);
        }
        {
            float denom = MathF.Max(1e-5f, (z - z1) * (z - z2));
            return Math.Clamp(1.0f - (z1 * z2 - b.X * (z1 + z2) + b.Y) / denom, 0f, 1f);
        }
    }

    public static float EvaluateTransmittance(float b0, Vector4 moments, float z0)
    {
        if (!float.IsFinite(b0) || b0 <= 1e-3f)
        {
            return 1.0f;
        }
        float cdf = ComputeHamburgerCdf(moments, z0);
        float t = MathF.Exp(-MathF.Max(0f, b0) * cdf);
        return float.IsFinite(t) ? Math.Clamp(t, 0f, 1f) : 1.0f;
    }
}
