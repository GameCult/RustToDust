using System;
using System.Numerics;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class CleanFeedMirrorTests
{
    [Fact]
    public void TryParseCli_AbsentAndDisabledEnv_ReturnsDisabledCleanly()
    {
        Assert.True(CleanFeedMirrorMath.TryParseCli(Array.Empty<string>(), null, out var cfg1));
        Assert.False(cfg1.Enabled);
        Assert.Null(cfg1.Width);
        Assert.Null(cfg1.Height);

        Assert.True(CleanFeedMirrorMath.TryParseCli(new[] { "--solo", "--map", "desert" }, "0", out var cfg2));
        Assert.False(cfg2.Enabled);

        Assert.True(CleanFeedMirrorMath.TryParseCli(Array.Empty<string>(), "false", out var cfg3));
        Assert.False(cfg3.Enabled);
    }

    [Theory]
    [InlineData(new[] { "--clean-feed" }, null, true, null, null)]
    [InlineData(new[] { "--clean-feed", "--solo" }, null, true, null, null)]
    [InlineData(new[] { "--clean-feed", "res://tests/Smoke.tscn" }, null, true, null, null)]
    [InlineData(new[] { "--clean-feed=1920x1080" }, null, true, 1920, 1080)]
    [InlineData(new[] { "--clean-feed", "1280x720" }, null, true, 1280, 720)]
    [InlineData(new[] { "--clean-feed=7680X4320" }, null, true, 7680, 4320)]
    [InlineData(new[] { "--clean-feed=320x240" }, null, true, 320, 240)]
    [InlineData(new string[0], "1", true, null, null)]
    [InlineData(new string[0], "true", true, null, null)]
    [InlineData(new string[0], "2560x1440", true, 2560, 1440)]
    [InlineData(new[] { "--clean-feed=1920x1080" }, "1280x720", true, 1920, 1080)]
    public void TryParseCli_ValidCliAndEnv_ParsesExpectedConfig(
        string[] args,
        string? envValue,
        bool expectedEnabled,
        int? expectedWidth,
        int? expectedHeight)
    {
        Assert.True(CleanFeedMirrorMath.TryParseCli(args, envValue, out var cfg));
        Assert.Equal(expectedEnabled, cfg.Enabled);
        Assert.Equal(expectedWidth, cfg.Width);
        Assert.Equal(expectedHeight, cfg.Height);
    }

    [Theory]
    [InlineData(new[] { "--clean-feed=319x240" }, null)]
    [InlineData(new[] { "--clean-feed=320x239" }, null)]
    [InlineData(new[] { "--clean-feed=7681x4320" }, null)]
    [InlineData(new[] { "--clean-feed=7680x4321" }, null)]
    [InlineData(new[] { "--clean-feed=1920" }, null)]
    [InlineData(new[] { "--clean-feed=abcxdef" }, null)]
    [InlineData(new[] { "--clean-feed=-1920x1080" }, null)]
    [InlineData(new[] { "--clean-feed", "100x100" }, null)]
    [InlineData(new string[0], "100x100")]
    [InlineData(new string[0], "invalid")]
    public void TryParseCli_InvalidDimensions_ReturnsFalse(string[] args, string? envValue)
    {
        Assert.False(CleanFeedMirrorMath.TryParseCli(args, envValue, out _));
    }

    [Fact]
    public void ResolveDynamicViewportSize_IgnoresMinimizedZeroAndClampsFloor()
    {
        Assert.Equal((1920, 1080), CleanFeedMirrorMath.ResolveDynamicViewportSize(0, 0, 1920, 1080));
        Assert.Equal((1920, 1080), CleanFeedMirrorMath.ResolveDynamicViewportSize(0, 720, 1920, 1080));
        Assert.Equal((1280, 720), CleanFeedMirrorMath.ResolveDynamicViewportSize(0, 0, 0, 0));
        Assert.Equal((64, 64), CleanFeedMirrorMath.ResolveDynamicViewportSize(12, 20, 1280, 720));
        Assert.Equal((7680, 4320), CleanFeedMirrorMath.ResolveDynamicViewportSize(9000, 6000, 1280, 720));
    }

    [Theory]
    [InlineData(1280f, 720f, 1280f, 720f, 0f, 0f, 1280f, 720f)]       // 16:9 native
    [InlineData(2560f, 1440f, 1280f, 720f, 0f, 0f, 1280f, 720f)]      // 1440p HiDPI -> logical 720p
    [InlineData(1920f, 1080f, 1280f, 800f, 0f, 40f, 1280f, 720f)]     // 16:10 letterbox
    [InlineData(1280f, 720f, 1680f, 720f, 200f, 0f, 1280f, 720f)]     // 21:9 pillarbox
    public void CoordinateMapping_RoundTripsAcrossAspectRatiosAndHiDpi(
        float worldW,
        float worldH,
        float canvasW,
        float canvasH,
        float expectedRectX,
        float expectedRectY,
        float expectedRectW,
        float expectedRectH)
    {
        CleanFeedRect drawn = CleanFeedMirrorMath.ComputeDrawnRect(worldW, worldH, canvasW, canvasH);
        Assert.InRange(drawn.X, expectedRectX - 0.01f, expectedRectX + 0.01f);
        Assert.InRange(drawn.Y, expectedRectY - 0.01f, expectedRectY + 0.01f);
        Assert.InRange(drawn.Width, expectedRectW - 0.01f, expectedRectW + 0.01f);
        Assert.InRange(drawn.Height, expectedRectH - 0.01f, expectedRectH + 0.01f);

        var worldSamples = new[]
        {
            new Vector2(0f, 0f),
            new Vector2(worldW * 0.5f, worldH * 0.5f),
            new Vector2(worldW * 0.25f, worldH * 0.75f),
            new Vector2(worldW, worldH),
        };

        foreach (Vector2 wp in worldSamples)
        {
            Vector2 canvas = CleanFeedMirrorMath.MapWorldViewportToMainCanvas(wp, worldW, worldH, canvasW, canvasH);
            Vector2 roundTrip = CleanFeedMirrorMath.MapMainCanvasToWorldViewport(canvas, worldW, worldH, canvasW, canvasH);
            Assert.InRange(roundTrip.X, wp.X - 0.002f, wp.X + 0.002f);
            Assert.InRange(roundTrip.Y, wp.Y - 0.002f, wp.Y + 0.002f);
        }

        Vector2 centerCanvas = CleanFeedMirrorMath.MapWorldViewportToMainCanvas(
            new Vector2(worldW * 0.5f, worldH * 0.5f), worldW, worldH, canvasW, canvasH);
        Assert.InRange(centerCanvas.X, canvasW * 0.5f - 0.01f, canvasW * 0.5f + 0.01f);
        Assert.InRange(centerCanvas.Y, canvasH * 0.5f - 0.01f, canvasH * 0.5f + 0.01f);
    }
}
