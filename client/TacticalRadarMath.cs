using System;
using System.Numerics;

namespace RustToDust.Client;

public enum CircleDiscClipKind
{
    None = 0,
    FullCircle = 1,
    Arc = 2
}

/// <summary>
/// Pure .NET tactical radar coordinate transforms, circle-disc clipping, compass math,
/// and zero-allocation closest-N drop selection. Shared identically between <see cref="Hud"/>
/// and unit tests.
/// <para>
/// World axes (matching <c>Main.cs</c> and <c>Sion</c> coordinates):
/// <c>-Z</c> = North, <c>+Z</c> = South, <c>+X</c> = East, <c>-X</c> = West.
/// Camera horizontal basis in <c>Main.cs</c>:
/// <c>camFwd = (sin(yaw), cos(yaw))</c>, <c>camRight = (-cos(yaw), sin(yaw))</c>.
/// </para>
/// </summary>
public static class TacticalRadarMath
{
    public const float TacticalRadiusMeters = 400f;
    public const float InnerRangeRingMeters = 200f;
    public const float DropBracketMaxDistanceMeters = 160f;
    public const float DropCloseInspectDistanceMeters = 12f;
    public const float DropReticleHoverPx = 68f;
    public const int MaxDropBrackets = 8;

    public static bool IsDropInspectEligible(float distSq, float reticleDistSq)
    {
        const float maxDistSq = DropBracketMaxDistanceMeters * DropBracketMaxDistanceMeters;
        if (distSq > maxDistSq)
        {
            return false;
        }

        const float closeInspectSq = DropCloseInspectDistanceMeters * DropCloseInspectDistanceMeters;
        const float reticleHoverSq = DropReticleHoverPx * DropReticleHoverPx;
        return distSq <= closeInspectSq || reticleDistSq <= reticleHoverSq;
    }

    public static Vector2 WorldOffsetToRadarScreen(
        float dx,
        float dz,
        float scale,
        float camYaw,
        TacticalRadarMode mode)
    {
        if (mode == TacticalRadarMode.NorthUp)
        {
            return new Vector2(dx * scale, dz * scale);
        }

        float sinY = MathF.Sin(camYaw);
        float cosY = MathF.Cos(camYaw);
        float rightMeters = -dx * cosY + dz * sinY;
        float fwdMeters = dx * sinY + dz * cosY;
        return new Vector2(rightMeters * scale, -fwdMeters * scale);
    }

    public static Vector2 WorldPointToRadar(
        Vector2 radarCenter,
        float scale,
        float wx,
        float wz,
        float camYaw,
        float playerX,
        float playerZ,
        TacticalRadarMode mode)
    {
        if (mode == TacticalRadarMode.NorthUp)
        {
            return radarCenter + WorldOffsetToRadarScreen(wx, wz, scale, camYaw, mode);
        }

        return radarCenter + WorldOffsetToRadarScreen(wx - playerX, wz - playerZ, scale, camYaw, mode);
    }

    public static Vector2 WorldDirectionToRadarScreen(
        float dirX,
        float dirZ,
        float camYaw,
        TacticalRadarMode mode)
    {
        return WorldOffsetToRadarScreen(dirX, dirZ, 1f, camYaw, mode);
    }

    /// <summary>
    /// Unit screen-space direction from radar center toward world North (<c>-Z</c>).
    /// Screen space uses <c>+X = right</c>, <c>-Y = up</c>.
    /// </summary>
    public static Vector2 ComputeNorthCompassDir(float camYaw, TacticalRadarMode mode)
    {
        return WorldDirectionToRadarScreen(0f, -1f, camYaw, mode);
    }

    public static Vector2 ClampToRadarDisc(Vector2 center, float maxRadius, Vector2 pt)
    {
        Vector2 delta = pt - center;
        float dist = delta.Length();
        if (dist > maxRadius && dist > 1e-4f)
        {
            return center + delta * (maxRadius / dist);
        }
        return pt;
    }

    /// <summary>
    /// Clips a circle (<paramref name="circleCenter"/>, <paramref name="circleRadius"/>)
    /// against the radar disc (<paramref name="discCenter"/>, <paramref name="discRadius"/>).
    /// When <see cref="CircleDiscClipKind.Arc"/> is returned, <paramref name="startAngleRad"/>
    /// .. <paramref name="endAngleRad"/> sweeps the exact portion of the circle lying inside the disc.
    /// </summary>
    public static CircleDiscClipKind TryClipCircleToDisc(
        Vector2 discCenter,
        float discRadius,
        Vector2 circleCenter,
        float circleRadius,
        out float startAngleRad,
        out float endAngleRad)
    {
        startAngleRad = 0f;
        endAngleRad = 0f;

        if (discRadius <= 1e-3f || circleRadius <= 1e-3f)
        {
            return CircleDiscClipKind.None;
        }

        Vector2 delta = discCenter - circleCenter;
        float dist = delta.Length();

        if (dist + circleRadius <= discRadius)
        {
            startAngleRad = 0f;
            endAngleRad = MathF.Tau;
            return CircleDiscClipKind.FullCircle;
        }

        if (dist >= discRadius + circleRadius || circleRadius >= dist + discRadius || dist <= 1e-4f)
        {
            return CircleDiscClipKind.None;
        }

        float phi = MathF.Atan2(delta.Y, delta.X);
        float cosAlpha = Math.Clamp(
            (circleRadius * circleRadius + dist * dist - discRadius * discRadius) / (2f * circleRadius * dist),
            -1f,
            1f);
        float alpha = MathF.Acos(cosAlpha);
        startAngleRad = phi - alpha;
        endAngleRad = phi + alpha;
        return CircleDiscClipKind.Arc;
    }

    /// <summary>
    /// Zero-allocation insertion into fixed ascending-distance arrays of up to <paramref name="maxCount"/> items.
    /// </summary>
    public static void InsertClosestDropCandidate(
        int dropIndex,
        float distSq,
        Span<int> bestIndices,
        Span<float> bestDistSq,
        ref int count,
        int maxCount = MaxDropBrackets)
    {
        int cap = Math.Min(maxCount, Math.Min(bestIndices.Length, bestDistSq.Length));
        if (cap <= 0)
        {
            return;
        }

        if (count >= cap && distSq >= bestDistSq[cap - 1])
        {
            return;
        }

        int insertAt = count;
        for (int i = 0; i < count; i++)
        {
            if (distSq < bestDistSq[i])
            {
                insertAt = i;
                break;
            }
        }

        int newCount = Math.Min(count + 1, cap);
        for (int i = newCount - 1; i > insertAt; i--)
        {
            bestIndices[i] = bestIndices[i - 1];
            bestDistSq[i] = bestDistSq[i - 1];
        }

        bestIndices[insertAt] = dropIndex;
        bestDistSq[insertAt] = distSq;
        count = newCount;
    }
}
