using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;

namespace RustToDust.Client;

public readonly record struct CleanFeedConfig(bool Enabled, int? Width, int? Height)
{
    public const int MinWidth = 320;
    public const int MinHeight = 240;
    public const int MaxWidth = 7680;
    public const int MaxHeight = 4320;
    public const int DefaultFallbackWidth = 1280;
    public const int DefaultFallbackHeight = 720;

    public bool HasExplicitSize => Width.HasValue && Height.HasValue;
}

public readonly record struct CleanFeedRect(float X, float Y, float Width, float Height);

/// <summary>
/// Pure .NET CLI parser and aspect-ratio coordinate transforms for the optional HUD-free clean-feed mirror.
/// </summary>
public static class CleanFeedMirrorMath
{
    public static bool TryParseSize(string? raw, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        int sep = trimmed.IndexOf('x');
        if (sep < 0)
        {
            sep = trimmed.IndexOf('X');
        }
        if (sep <= 0 || sep >= trimmed.Length - 1)
        {
            return false;
        }

        // Reject multiple separators or non-integer tokens.
        if (trimmed.IndexOf('x', sep + 1) >= 0 || trimmed.IndexOf('X', sep + 1) >= 0)
        {
            return false;
        }

        ReadOnlySpan<char> wSpan = trimmed.AsSpan(0, sep).Trim();
        ReadOnlySpan<char> hSpan = trimmed.AsSpan(sep + 1).Trim();
        if (!int.TryParse(wSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int w) ||
            !int.TryParse(hSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int h))
        {
            return false;
        }

        if (w < CleanFeedConfig.MinWidth || w > CleanFeedConfig.MaxWidth ||
            h < CleanFeedConfig.MinHeight || h > CleanFeedConfig.MaxHeight)
        {
            return false;
        }

        width = w;
        height = h;
        return true;
    }

    public static bool TryParseCli(IReadOnlyList<string>? args, string? envValue, out CleanFeedConfig config)
    {
        config = default;
        const string flag = "--clean-feed";
        const string prefix = "--clean-feed=";

        if (args is not null)
        {
            for (int i = 0; i < args.Count; i++)
            {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg))
                {
                    continue;
                }

                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string rawSize = arg[prefix.Length..];
                    if (!TryParseSize(rawSize, out int w, out int h))
                    {
                        return false;
                    }
                    config = new CleanFeedConfig(true, w, h);
                    return true;
                }

                if (arg.Equals(flag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Count && LooksLikeDimensionToken(args[i + 1]))
                    {
                        if (!TryParseSize(args[i + 1], out int w, out int h))
                        {
                            return false;
                        }
                        config = new CleanFeedConfig(true, w, h);
                        return true;
                    }

                    config = new CleanFeedConfig(true, null, null);
                    return true;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(envValue))
        {
            return true;
        }

        string envTrimmed = envValue.Trim();
        if (envTrimmed.Equals("0", StringComparison.Ordinal) ||
            envTrimmed.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            envTrimmed.Equals("no", StringComparison.OrdinalIgnoreCase) ||
            envTrimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (envTrimmed.Equals("1", StringComparison.Ordinal) ||
            envTrimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            envTrimmed.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
            envTrimmed.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            config = new CleanFeedConfig(true, null, null);
            return true;
        }

        if (TryParseSize(envTrimmed, out int envW, out int envH))
        {
            config = new CleanFeedConfig(true, envW, envH);
            return true;
        }

        return false;
    }

    private static bool LooksLikeDimensionToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.StartsWith("-", StringComparison.Ordinal))
        {
            return false;
        }

        string trimmed = token.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':'))
        {
            return false;
        }

        return char.IsDigit(trimmed[0]) || TryParseSize(trimmed, out _, out _);
    }

    /// <summary>
    /// Resolves the dynamic SubViewport pixel size from the OS window size, ignoring minimized 0x0 sizes
    /// and clamping active sizes to [64..7680] x [64..4320].
    /// </summary>
    public static (int Width, int Height) ResolveDynamicViewportSize(
        int windowWidth,
        int windowHeight,
        int previousWidth,
        int previousHeight)
    {
        if (windowWidth <= 0 || windowHeight <= 0)
        {
            int fallbackW = previousWidth > 0 ? previousWidth : CleanFeedConfig.DefaultFallbackWidth;
            int fallbackH = previousHeight > 0 ? previousHeight : CleanFeedConfig.DefaultFallbackHeight;
            return (
                Math.Clamp(fallbackW, 64, CleanFeedConfig.MaxWidth),
                Math.Clamp(fallbackH, 64, CleanFeedConfig.MaxHeight));
        }

        return (
            Math.Clamp(windowWidth, 64, CleanFeedConfig.MaxWidth),
            Math.Clamp(windowHeight, 64, CleanFeedConfig.MaxHeight));
    }

    /// <summary>
    /// Computes the destination rectangle for TextureRect.StretchModeEnum.KeepAspectCentered.
    /// </summary>
    public static CleanFeedRect ComputeDrawnRect(
        float sourceWidth,
        float sourceHeight,
        float targetWidth,
        float targetHeight)
    {
        if (sourceWidth <= 0f || sourceHeight <= 0f || targetWidth <= 0f || targetHeight <= 0f)
        {
            return new CleanFeedRect(0f, 0f, MathF.Max(0f, targetWidth), MathF.Max(0f, targetHeight));
        }

        float sourceAspect = sourceWidth / sourceHeight;
        float targetAspect = targetWidth / targetHeight;
        if (targetAspect > sourceAspect)
        {
            float drawnHeight = targetHeight;
            float drawnWidth = targetHeight * sourceAspect;
            float x = (targetWidth - drawnWidth) * 0.5f;
            return new CleanFeedRect(x, 0f, drawnWidth, drawnHeight);
        }

        float fitWidth = targetWidth;
        float fitHeight = targetWidth / sourceAspect;
        float y = (targetHeight - fitHeight) * 0.5f;
        return new CleanFeedRect(0f, y, fitWidth, fitHeight);
    }

    public static Vector2 MapWorldViewportToMainCanvas(
        Vector2 worldViewportPos,
        float worldViewportWidth,
        float worldViewportHeight,
        float mainCanvasWidth,
        float mainCanvasHeight)
    {
        CleanFeedRect drawn = ComputeDrawnRect(worldViewportWidth, worldViewportHeight, mainCanvasWidth, mainCanvasHeight);
        if (worldViewportWidth <= 0f || worldViewportHeight <= 0f || drawn.Width <= 0f || drawn.Height <= 0f)
        {
            return worldViewportPos;
        }

        float u = worldViewportPos.X / worldViewportWidth;
        float v = worldViewportPos.Y / worldViewportHeight;
        return new Vector2(drawn.X + u * drawn.Width, drawn.Y + v * drawn.Height);
    }

    public static Vector2 MapMainCanvasToWorldViewport(
        Vector2 mainCanvasPos,
        float worldViewportWidth,
        float worldViewportHeight,
        float mainCanvasWidth,
        float mainCanvasHeight)
    {
        CleanFeedRect drawn = ComputeDrawnRect(worldViewportWidth, worldViewportHeight, mainCanvasWidth, mainCanvasHeight);
        if (worldViewportWidth <= 0f || worldViewportHeight <= 0f || drawn.Width <= 0f || drawn.Height <= 0f)
        {
            return mainCanvasPos;
        }

        float u = (mainCanvasPos.X - drawn.X) / drawn.Width;
        float v = (mainCanvasPos.Y - drawn.Y) / drawn.Height;
        return new Vector2(u * worldViewportWidth, v * worldViewportHeight);
    }
}
