using System;
using System.Numerics;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class TacticalRadarMathTests
{
    [Theory]
    [InlineData(0f)]
    [InlineData(90f)]
    [InlineData(180f)]
    [InlineData(270f)]
    [InlineData(37f)]
    public void PlayerRelativeBasis_MapsAheadRightBehindConsistentlyAcrossYaws(float yawDeg)
    {
        float yawRad = yawDeg * MathF.PI / 180f;
        Vector2 center = new(1150f, 140f);
        const float radarRadiusPx = 100f;
        float scale = radarRadiusPx / TacticalRadarMath.TacticalRadiusMeters;

        const float playerX = 240f;
        const float playerZ = -175f;
        const float distM = 200f;
        float r = distM * scale; // 50 px

        // Exact Main.cs horizontal camera basis:
        // camFwd = (sin(yaw), cos(yaw)), camRight = (-cos(yaw), sin(yaw))
        float fwdX = MathF.Sin(yawRad);
        float fwdZ = MathF.Cos(yawRad);
        float rightX = -MathF.Cos(yawRad);
        float rightZ = MathF.Sin(yawRad);

        Vector2 ahead = TacticalRadarMath.WorldPointToRadar(
            center, scale,
            playerX + fwdX * distM, playerZ + fwdZ * distM,
            yawRad, playerX, playerZ, TacticalRadarMode.PlayerRelative) - center;
        Assert.InRange(ahead.X, -1e-3f, 1e-3f);
        Assert.InRange(ahead.Y, -r - 1e-3f, -r + 1e-3f);

        Vector2 right = TacticalRadarMath.WorldPointToRadar(
            center, scale,
            playerX + rightX * distM, playerZ + rightZ * distM,
            yawRad, playerX, playerZ, TacticalRadarMode.PlayerRelative) - center;
        Assert.InRange(right.X, r - 1e-3f, r + 1e-3f);
        Assert.InRange(right.Y, -1e-3f, 1e-3f);

        Vector2 behind = TacticalRadarMath.WorldPointToRadar(
            center, scale,
            playerX - fwdX * distM, playerZ - fwdZ * distM,
            yawRad, playerX, playerZ, TacticalRadarMode.PlayerRelative) - center;
        Assert.InRange(behind.X, -1e-3f, 1e-3f);
        Assert.InRange(behind.Y, r - 1e-3f, r + 1e-3f);
    }

    [Theory]
    [InlineData(180f, 0f, -1f)] // Looking North (-Z): North is UP (0, -1)
    [InlineData(90f, -1f, 0f)]  // Looking East (+X): North is LEFT (-1, 0)
    [InlineData(0f, 0f, 1f)]    // Looking South (+Z): North is DOWN (0, +1)
    [InlineData(270f, 1f, 0f)]  // Looking West (-X): North is RIGHT (+1, 0)
    [InlineData(37f, -0.601815f, 0.7986355f)]
    public void NorthCompassDir_TracksWorldMinusZAcrossYaws(float yawDeg, float expectedX, float expectedY)
    {
        float yawRad = yawDeg * MathF.PI / 180f;
        Vector2 relDir = TacticalRadarMath.ComputeNorthCompassDir(yawRad, TacticalRadarMode.PlayerRelative);
        Assert.InRange(relDir.X, expectedX - 1e-3f, expectedX + 1e-3f);
        Assert.InRange(relDir.Y, expectedY - 1e-3f, expectedY + 1e-3f);
        Assert.InRange(relDir.Length(), 0.999f, 1.001f);

        Vector2 northUpDir = TacticalRadarMath.ComputeNorthCompassDir(yawRad, TacticalRadarMode.NorthUp);
        Assert.Equal(0f, northUpDir.X);
        Assert.Equal(-1f, northUpDir.Y);
    }

    [Fact]
    public void PerimeterClamping_ClampsBeyond400mAndPreservesInterior()
    {
        Vector2 center = new(500f, 300f);
        const float radarRadiusPx = 100f;
        float scale = radarRadiusPx / TacticalRadarMath.TacticalRadiusMeters;
        float maxBlipRadius = radarRadiusPx - 4f;

        Vector2 farPt = TacticalRadarMath.WorldPointToRadar(
            center, scale,
            wx: 900f, wz: -300f,
            camYaw: 0.6f, playerX: 0f, playerZ: 0f, TacticalRadarMode.PlayerRelative);
        Assert.True((farPt - center).Length() > radarRadiusPx);

        Vector2 clamped = TacticalRadarMath.ClampToRadarDisc(center, maxBlipRadius, farPt);
        Assert.InRange((clamped - center).Length(), maxBlipRadius - 1e-3f, maxBlipRadius + 1e-3f);

        Vector2 nearPt = TacticalRadarMath.WorldPointToRadar(
            center, scale,
            wx: 120f, wz: 0f,
            camYaw: MathF.PI, playerX: 0f, playerZ: 0f, TacticalRadarMode.PlayerRelative);
        Vector2 nearClamped = TacticalRadarMath.ClampToRadarDisc(center, maxBlipRadius, nearPt);
        Assert.Equal(nearPt, nearClamped);
    }

    [Fact]
    public void SafeZoneClip_ClipsPartiallyIntersectingRingStrictlyInsideRadarDisc()
    {
        Vector2 discCenter = new(100f, 100f);
        const float discRadius = 96f;

        // Safe zone circle larger than radar disc and offset so part of perimeter crosses radar disc
        Vector2 safeCenter = new(160f, 100f);
        const float safeRadius = 110f;

        CircleDiscClipKind kind = TacticalRadarMath.TryClipCircleToDisc(
            discCenter, discRadius,
            safeCenter, safeRadius,
            out float startRad, out float endRad);

        Assert.Equal(CircleDiscClipKind.Arc, kind);
        Assert.True(endRad > startRad);

        // Every point strictly inside the clipped arc must lie within discRadius
        const int samples = 24;
        for (int i = 1; i < samples; i++)
        {
            float t = i / (float)samples;
            float ang = startRad + (endRad - startRad) * t;
            Vector2 pt = safeCenter + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * safeRadius;
            float distToDisc = (pt - discCenter).Length();
            Assert.True(distToDisc <= discRadius + 1e-3f,
                $"Sampled clipped arc point {pt} overflowed radar disc (dist={distToDisc:F3} > {discRadius})");
        }

        // Endpoints must lie on the disc perimeter
        Vector2 p0 = safeCenter + new Vector2(MathF.Cos(startRad), MathF.Sin(startRad)) * safeRadius;
        Vector2 p1 = safeCenter + new Vector2(MathF.Cos(endRad), MathF.Sin(endRad)) * safeRadius;
        Assert.InRange((p0 - discCenter).Length(), discRadius - 1e-2f, discRadius + 1e-2f);
        Assert.InRange((p1 - discCenter).Length(), discRadius - 1e-2f, discRadius + 1e-2f);

        // Fully enclosed circle -> FullCircle; enclosing disc -> None
        Assert.Equal(CircleDiscClipKind.FullCircle,
            TacticalRadarMath.TryClipCircleToDisc(discCenter, discRadius, new Vector2(110f, 100f), 40f, out _, out _));
        Assert.Equal(CircleDiscClipKind.None,
            TacticalRadarMath.TryClipCircleToDisc(discCenter, discRadius, new Vector2(105f, 100f), 250f, out _, out _));
    }

    [Fact]
    public void InsertClosestDropCandidate_KeepsClosestEightWithZeroAllocations()
    {
        float[] sourceDistSq =
        {
            22500f, // 150m
            100f,   // 10m
            6400f,  // 80m
            400f,   // 20m
            1600f,  // 40m
            2500f,  // 50m
            900f,   // 30m
            4900f,  // 70m
            3600f,  // 60m
            14400f, // 120m
            4f,     // 2m
            10000f  // 100m
        };
        float[] snapshot = (float[])sourceDistSq.Clone();

        int[] bestIndices = new int[TacticalRadarMath.MaxDropBrackets];
        float[] bestDistSq = new float[TacticalRadarMath.MaxDropBrackets];
        int count = 0;

        // Warm up JIT before zero-alloc check
        TacticalRadarMath.InsertClosestDropCandidate(0, 100f, bestIndices, bestDistSq, ref count);
        count = 0;

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < sourceDistSq.Length; i++)
        {
            TacticalRadarMath.InsertClosestDropCandidate(i, sourceDistSq[i], bestIndices, bestDistSq, ref count);
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.Equal(0, allocDelta);
        Assert.Equal(snapshot, sourceDistSq); // Source untouched
        Assert.Equal(8, count);

        // Closest 8 distances: 2m (idx 10), 10m (idx 1), 20m (idx 3), 30m (idx 6), 40m (idx 4), 50m (idx 5), 60m (idx 8), 70m (idx 7)
        int[] expectedIndices = { 10, 1, 3, 6, 4, 5, 8, 7 };
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal(expectedIndices[i], bestIndices[i]);
            if (i > 0)
            {
                Assert.True(bestDistSq[i - 1] <= bestDistSq[i]);
            }
        }
    }

    [Fact]
    public void DropInspectionGate_RequiresCloseRangeOrReticleHoverWithinMaxBracketRange()
    {
        Assert.Equal(12f, TacticalRadarMath.DropCloseInspectDistanceMeters);
        Assert.Equal(160f, TacticalRadarMath.DropBracketMaxDistanceMeters);
        Assert.Equal(68f, TacticalRadarMath.DropReticleHoverPx);

        // Close range (<= 12m) passes even far off-reticle
        Assert.True(TacticalRadarMath.IsDropInspectEligible(11.9f * 11.9f, 500f * 500f));
        // Mid/far range (> 12m, <= 160m) fails when unhovered
        Assert.False(TacticalRadarMath.IsDropInspectEligible(12.5f * 12.5f, 69f * 69f));
        Assert.False(TacticalRadarMath.IsDropInspectEligible(120f * 120f, 120f * 120f));
        // Mid/far range (<= 160m) passes when hovered within 68px
        Assert.True(TacticalRadarMath.IsDropInspectEligible(155f * 155f, 67f * 67f));
        // Beyond 160m always fails even when centered on reticle
        Assert.False(TacticalRadarMath.IsDropInspectEligible(161f * 161f, 0f));
    }

    [Theory]
    [InlineData(0f, TacticalRadarMode.PlayerRelative)]
    [InlineData(47f, TacticalRadarMode.PlayerRelative)]
    [InlineData(90f, TacticalRadarMode.PlayerRelative)]
    [InlineData(180f, TacticalRadarMode.PlayerRelative)]
    [InlineData(270f, TacticalRadarMode.PlayerRelative)]
    [InlineData(313f, TacticalRadarMode.PlayerRelative)]
    [InlineData(0f, TacticalRadarMode.NorthUp)]
    [InlineData(123f, TacticalRadarMode.NorthUp)]
    public void MapUvRoundTrip_MatchesWorldPointToRadarWithZeroDrift(float yawDeg, TacticalRadarMode mode)
    {
        float yawRad = yawDeg * MathF.PI / 180f;
        Vector2 center = new(1154f, 126f);
        const float discRadiusPx = 100f;
        const float mapHalfExtent = 1536f;
        float scale = mode == TacticalRadarMode.PlayerRelative
            ? (discRadiusPx / TacticalRadarMath.TacticalRadiusMeters)
            : (discRadiusPx / mapHalfExtent);

        const float playerX = -162.6f; // Arcades du Grand-Pont
        const float playerZ = -213.4f;

        // Player, North offset, and iconic Sion hero landmarks
        (float wx, float wz)[] landmarks =
        {
            (playerX, playerZ),
            (playerX, playerZ - 200f), // North (-Z)
            (113.9f, -210.3f),         // Basilique de Valère
            (313.9f, -508.6f),         // Château de Tourbillon
            (-273.6f, -243.3f),        // Cathédrale Notre-Dame de Sion
            (983.7f, -114.9f),         // Stade de Tourbillon
        };

        foreach (var (wx, wz) in landmarks)
        {
            Vector2 screen = TacticalRadarMath.WorldPointToRadar(
                center, scale, wx, wz, yawRad, playerX, playerZ, mode);
            Vector2 recoveredWorld = TacticalRadarMath.RadarScreenToWorldPoint(
                center, scale, screen.X, screen.Y, yawRad, playerX, playerZ, mode);

            Assert.InRange(recoveredWorld.X - wx, -1e-2f, 1e-2f);
            Assert.InRange(recoveredWorld.Y - wz, -1e-2f, 1e-2f);

            Vector2 uvExpected = TacticalRadarMath.WorldPointToMapUv(wx, wz, mapHalfExtent);
            Vector2 uvRecovered = TacticalRadarMath.WorldPointToMapUv(recoveredWorld.X, recoveredWorld.Y, mapHalfExtent);
            Assert.InRange(uvRecovered.X - uvExpected.X, -1e-5f, 1e-5f);
            Assert.InRange(uvRecovered.Y - uvExpected.Y, -1e-5f, 1e-5f);

            // Re-project recovered world back to screen pixel: strictly 0 px drift
            Vector2 screenCheck = TacticalRadarMath.WorldPointToRadar(
                center, scale, recoveredWorld.X, recoveredWorld.Y, yawRad, playerX, playerZ, mode);
            Assert.InRange(screenCheck.X - screen.X, -1e-3f, 1e-3f);
            Assert.InRange(screenCheck.Y - screen.Y, -1e-3f, 1e-3f);
        }

        // Verify metadata.json cardinal corners: NW (-1536,-1536) -> (0,0), SE (+1536,+1536) -> (1,1)
        Assert.Equal(new Vector2(0f, 0f), TacticalRadarMath.WorldPointToMapUv(-mapHalfExtent, -mapHalfExtent, mapHalfExtent));
        Assert.Equal(new Vector2(1f, 1f), TacticalRadarMath.WorldPointToMapUv(mapHalfExtent, mapHalfExtent, mapHalfExtent));
        Assert.Equal(new Vector2(0.5f, 0.5f), TacticalRadarMath.WorldPointToMapUv(0f, 0f, mapHalfExtent));
    }
}
