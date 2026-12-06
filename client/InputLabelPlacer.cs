using System;
using System.Collections.Generic;

namespace RustToDust.Client;

public readonly record struct RgbColor(float R, float G, float B);

public readonly record struct LayoutRect(float X, float Y, float Width, float Height)
{
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float CenterX => X + Width * 0.5f;
    public float CenterY => Y + Height * 0.5f;

    public bool Overlaps(LayoutRect other) =>
        X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;

    public LayoutRect Inflate(float pad) =>
        new(X - pad, Y - pad, Width + pad * 2f, Height + pad * 2f);

    public (float X, float Y) ClosestPoint(float px, float py) =>
        (Math.Clamp(px, X, Right), Math.Clamp(py, Y, Bottom));
}

public sealed record PlacedActionLabel(
    InputActionId ActionId,
    string DisplayText,
    string BindingShortText,
    InputBindingCode BindingCode,
    KeyCapDef TargetKey,
    LayoutRect LabelRect,
    float LineStartX,
    float LineStartY,
    float LineEndX,
    float LineEndY,
    RgbColor AccentColor,
    float Hue);

public sealed record UnassignedActionItem(
    InputActionId ActionId,
    string DisplayText,
    RgbColor AccentColor,
    float Hue);

public sealed class InputLabelLayoutResult
{
    public InputLabelLayoutResult(
        IReadOnlyList<PlacedActionLabel> placedLabels,
        IReadOnlyList<UnassignedActionItem> unassignedActions,
        IReadOnlyDictionary<string, RgbColor> keyAccentColors,
        IReadOnlyDictionary<string, InputActionId> primaryKeyActions)
    {
        PlacedLabels = placedLabels;
        UnassignedActions = unassignedActions;
        KeyAccentColors = keyAccentColors;
        PrimaryKeyActions = primaryKeyActions;
    }

    public IReadOnlyList<PlacedActionLabel> PlacedLabels { get; }
    public IReadOnlyList<UnassignedActionItem> UnassignedActions { get; }
    public IReadOnlyDictionary<string, RgbColor> KeyAccentColors { get; }
    public IReadOnlyDictionary<string, InputActionId> PrimaryKeyActions { get; }
}

/// <summary>
/// Pure C# port of Aetheria's <c>InputDisplayLayout.FindLabelPosition</c> spiral label placer
/// and HSV color wheel (<c>GlobalHue = 0.333f</c>, <c>GlobalHueRange = 0.1f</c>).
/// Produces non-overlapping floating callout rectangles and angled leader-line endpoints in unit space.
/// </summary>
public static class InputLabelPlacer
{
    public const float GlobalHue = 0.333f;
    public const float GlobalHueRange = 0.1f;
    public const float LabelSaturation = 0.72f;

    public const float CanvasMinX = -2.9f;
    public const float CanvasMaxX = 31.2f;
    public const float CanvasMinY = -2.35f;
    public const float CanvasMaxY = 8.95f;

    public static float ComputeActionHue(int actionIndex, int totalActions)
    {
        if (totalActions <= 1)
        {
            return GlobalHue;
        }
        float t = (float)actionIndex / (totalActions - 1);
        float raw = GlobalHue + GlobalHueRange + t * (1f - GlobalHueRange * 2f);
        return raw - MathF.Floor(raw);
    }

    public static RgbColor HsvToRgb(float h, float s, float v)
    {
        h -= MathF.Floor(h);
        s = Math.Clamp(s, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);
        if (s <= 0.0001f)
        {
            return new RgbColor(v, v, v);
        }

        float scaled = h * 6f;
        int sector = (int)MathF.Floor(scaled) % 6;
        float f = scaled - MathF.Floor(scaled);
        float p = v * (1f - s);
        float q = v * (1f - s * f);
        float t = v * (1f - s * (1f - f));

        RgbColor rawRgb = sector switch
        {
            0 => new RgbColor(v, t, p),
            1 => new RgbColor(q, v, p),
            2 => new RgbColor(p, v, t),
            3 => new RgbColor(p, q, v),
            4 => new RgbColor(t, p, v),
            _ => new RgbColor(v, p, q)
        };

        // Lift low-luminance hues (especially pure blue ~0.66) so dark-theme borders & text stay crisp
        float lum = 0.2126f * rawRgb.R + 0.7152f * rawRgb.G + 0.0722f * rawRgb.B;
        const float minLum = 0.44f;
        if (lum < minLum)
        {
            float blend = (minLum - lum) / MathF.Max(0.01f, 1f - lum);
            return new RgbColor(
                rawRgb.R + (1f - rawRgb.R) * blend,
                rawRgb.G + (1f - rawRgb.G) * blend,
                rawRgb.B + (1f - rawRgb.B) * blend);
        }
        return rawRgb;
    }

    public static InputLabelLayoutResult ComputeLayout(
        InputBindings bindings,
        Func<InputActionDescriptor, bool>? filter = null,
        float labelWidthU = 2.35f,
        float labelHeightU = 0.62f,
        float paddingU = 0.08f,
        float maxSearchRadiusU = 9.5f)
    {
        var allDescriptors = InputActionCatalog.All;
        int totalCount = allDescriptors.Count;

        var placed = new List<PlacedActionLabel>(totalCount);
        var unassigned = new List<UnassignedActionItem>();
        var keyColors = new Dictionary<string, RgbColor>(StringComparer.Ordinal);
        var primaryKeyActions = new Dictionary<string, InputActionId>(StringComparer.Ordinal);

        var allButtons = Ansi104KeyboardLayout.AllButtons;
        var allKeyRects = new List<LayoutRect>(allButtons.Count + 1);
        for (int i = 0; i < allButtons.Count; i++)
        {
            var b = allButtons[i];
            allKeyRects.Add(new LayoutRect(b.X, b.Y, b.Width, b.Height));
        }
        var mouseBodyRect = new LayoutRect(
            Ansi104KeyboardLayout.MouseBodyX - 0.12f,
            Ansi104KeyboardLayout.MouseBodyY - 0.12f,
            Ansi104KeyboardLayout.MouseBodyWidth + 0.24f,
            Ansi104KeyboardLayout.MouseBodyHeight + 0.24f);
        allKeyRects.Add(mouseBodyRect);

        // Collect filtered actions and bindable keys that are active
        var activeEntries = new List<(InputActionDescriptor Desc, InputBindingCode Code, KeyCapDef TargetKey, float Hue, RgbColor Color)>();
        var boundKeyRects = new List<LayoutRect>(totalCount * 2 + 1) { mouseBodyRect };

        for (int i = 0; i < totalCount; i++)
        {
            var desc = allDescriptors[i];
            if (filter is not null && !filter(desc))
            {
                continue;
            }

            float hue = ComputeActionHue(i, totalCount);
            RgbColor accent = HsvToRgb(hue, LabelSaturation, 1f);

            var primary = bindings.GetPrimary(desc.Id);
            var secondary = bindings.GetSecondary(desc.Id);

            // Color every physical keycap bound to either slot
            MarkBoundKeys(primary, desc.Id, accent, allButtons, keyColors, primaryKeyActions, boundKeyRects);
            MarkBoundKeys(secondary, desc.Id, accent, allButtons, keyColors, primaryKeyActions, boundKeyRects);

            var anchorCode = !primary.IsEmpty ? primary : secondary;
            var targetKey = !anchorCode.IsEmpty ? Ansi104KeyboardLayout.FindPrimaryKeyForCode(anchorCode) : null;

            if (targetKey is { } key)
            {
                activeEntries.Add((desc, anchorCode, key, hue, accent));
            }
            else
            {
                unassigned.Add(new UnassignedActionItem(desc.Id, desc.ShortName, accent, hue));
            }
        }

        // Compute separate centroids for Keyboard vs Mouse clusters so mouse callouts fan radially around the mouse
        float kbCentroidX = 0f;
        float kbCentroidY = 0f;
        int kbCount = 0;
        for (int i = 0; i < boundKeyRects.Count; i++)
        {
            if (boundKeyRects[i].CenterX < Ansi104KeyboardLayout.MouseClusterStartX - 0.5f)
            {
                kbCentroidX += boundKeyRects[i].CenterX;
                kbCentroidY += boundKeyRects[i].CenterY;
                kbCount++;
            }
        }
        if (kbCount > 0)
        {
            kbCentroidX /= kbCount;
            kbCentroidY = MathF.Max(kbCentroidY / kbCount, 3.25f);
        }
        else
        {
            kbCentroidX = Ansi104KeyboardLayout.KeyboardWidthUnits * 0.5f;
            kbCentroidY = Ansi104KeyboardLayout.KeyboardHeightUnits * 0.5f;
        }

        float mouseCentroidX = Ansi104KeyboardLayout.MouseBodyX + Ansi104KeyboardLayout.MouseBodyWidth * 0.5f;
        float mouseCentroidY = Ansi104KeyboardLayout.MouseBodyY + Ansi104KeyboardLayout.MouseBodyHeight * 0.5f;

        // Place outermost keys first (short rim leaders) so inner keys route cleanly through remaining corridors
        activeEntries.Sort((a, b) =>
        {
            float ax = a.TargetKey.X + a.TargetKey.Width * 0.5f;
            float ay = a.TargetKey.Y + a.TargetKey.Height * 0.5f;
            float bx = b.TargetKey.X + b.TargetKey.Width * 0.5f;
            float by = b.TargetKey.Y + b.TargetKey.Height * 0.5f;
            float acx = a.TargetKey.Cluster == KeyCluster.Mouse ? mouseCentroidX : kbCentroidX;
            float acy = a.TargetKey.Cluster == KeyCluster.Mouse ? mouseCentroidY : kbCentroidY;
            float bcx = b.TargetKey.Cluster == KeyCluster.Mouse ? mouseCentroidX : kbCentroidX;
            float bcy = b.TargetKey.Cluster == KeyCluster.Mouse ? mouseCentroidY : kbCentroidY;
            float da = (ax - acx) * (ax - acx) + (ay - acy) * (ay - acy);
            float db = (bx - bcx) * (bx - bcx) + (by - bcy) * (by - bcy);
            int cmp = db.CompareTo(da);
            return cmp != 0 ? cmp : a.Desc.Id.CompareTo(b.Desc.Id);
        });

        var placedRects = new List<LayoutRect>(activeEntries.Count);

        for (int i = 0; i < activeEntries.Count; i++)
        {
            var entry = activeEntries[i];
            var key = entry.TargetKey;
            var keyRect = new LayoutRect(key.X, key.Y, key.Width, key.Height);

            float labelW = Math.Clamp(Math.Max(labelWidthU, 1.8f + entry.Desc.ShortName.Length * 0.12f), 2.0f, 3.2f);
            float labelH = labelHeightU;

            float cx = key.Cluster == KeyCluster.Mouse ? mouseCentroidX : kbCentroidX;
            float cy = key.Cluster == KeyCluster.Mouse ? mouseCentroidY : kbCentroidY;

            LayoutRect found = FindLabelPosition(
                keyRect,
                cx,
                cy,
                labelW,
                labelH,
                paddingU,
                maxSearchRadiusU,
                allKeyRects,
                boundKeyRects,
                placedRects,
                placed);

            placedRects.Add(found);

            var (lx, ly) = found.ClosestPoint(keyRect.CenterX, keyRect.CenterY);
            var (kx, ky) = keyRect.ClosestPoint(lx, ly);

            placed.Add(new PlacedActionLabel(
                entry.Desc.Id,
                entry.Desc.ShortName,
                bindings.FormatDualLabel(entry.Desc.Id),
                entry.Code,
                key,
                found,
                kx,
                ky,
                lx,
                ly,
                entry.Color,
                entry.Hue));
        }

        return new InputLabelLayoutResult(placed, unassigned, keyColors, primaryKeyActions);
    }

    private static void MarkBoundKeys(
        InputBindingCode code,
        InputActionId actionId,
        RgbColor accent,
        IReadOnlyList<KeyCapDef> allButtons,
        Dictionary<string, RgbColor> keyColors,
        Dictionary<string, InputActionId> primaryKeyActions,
        List<LayoutRect> boundKeyRects)
    {
        if (code.IsEmpty)
        {
            return;
        }

        var baseCode = code.BaseCode;
        for (int b = 0; b < allButtons.Count; b++)
        {
            var cap = allButtons[b];
            if (!cap.IsBindable || cap.BindingCode != baseCode)
            {
                continue;
            }
            if (!keyColors.ContainsKey(cap.KeyId))
            {
                keyColors[cap.KeyId] = accent;
            }
            if (!primaryKeyActions.ContainsKey(cap.KeyId))
            {
                primaryKeyActions[cap.KeyId] = actionId;
            }
            boundKeyRects.Add(new LayoutRect(cap.X, cap.Y, cap.Width, cap.Height));
        }
    }

    public static bool SegmentIntersectsRect(float x1, float y1, float x2, float y2, LayoutRect rect)
    {
        // Shrink slightly so touching an endpoint on the box boundary does not count as crossing
        const float eps = 1e-4f;
        float minX = rect.X + eps;
        float maxX = rect.Right - eps;
        float minY = rect.Y + eps;
        float maxY = rect.Bottom - eps;
        if (minX >= maxX || minY >= maxY)
        {
            return false;
        }

        float dx = x2 - x1;
        float dy = y2 - y1;
        float t0 = 0f;
        float t1 = 1f;

        if (!ClipTest(-dx, x1 - minX, ref t0, ref t1)) return false;
        if (!ClipTest(dx, maxX - x1, ref t0, ref t1)) return false;
        if (!ClipTest(-dy, y1 - minY, ref t0, ref t1)) return false;
        if (!ClipTest(dy, maxY - y1, ref t0, ref t1)) return false;
        return t0 <= t1;
    }

    private static bool ClipTest(float p, float q, ref float t0, ref float t1)
    {
        if (MathF.Abs(p) < 1e-6f)
        {
            return q >= 0f;
        }
        float r = q / p;
        if (p < 0f)
        {
            if (r > t1) return false;
            if (r > t0) t0 = r;
        }
        else
        {
            if (r < t0) return false;
            if (r < t1) t1 = r;
        }
        return true;
    }

    private static LayoutRect FindLabelPosition(
        LayoutRect keyRect,
        float centroidX,
        float centroidY,
        float labelW,
        float labelH,
        float paddingU,
        float maxSearchRadiusU,
        List<LayoutRect> allKeyRects,
        List<LayoutRect> boundKeyRects,
        List<LayoutRect> placedRects,
        List<PlacedActionLabel> placedLabels)
    {
        float keyCx = keyRect.CenterX;
        float keyCy = keyRect.CenterY;

        float dx = keyCx - centroidX;
        float dy = keyCy - centroidY;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 0.001f)
        {
            dx = 0f;
            dy = -1f;
        }
        else
        {
            dx /= len;
            dy /= len;
        }

        // Pass 1: avoid ALL keys and all already-placed labels, preferring zero leader crossings
        bool hasP1 = TrySpiralSearch(keyRect, dx, dy, labelW, labelH, paddingU, maxSearchRadiusU, allKeyRects, placedRects, placedLabels, out var rect1, out int cross1);
        if (hasP1 && cross1 == 0)
        {
            return rect1;
        }

        // Pass 2: Aetheria fallback — avoid BOUND keys and already-placed labels
        bool hasP2 = TrySpiralSearch(keyRect, dx, dy, labelW, labelH, paddingU, maxSearchRadiusU + 2.5f, boundKeyRects, placedRects, placedLabels, out var rect2, out int cross2);
        if (hasP2 && (!hasP1 || cross2 < cross1))
        {
            return rect2;
        }
        if (hasP1)
        {
            return rect1;
        }

        // Pass 3: Deterministic canvas grid fallback — guaranteed non-overlapping with other placed labels
        float bestDistSq = float.MaxValue;
        LayoutRect bestRect = new(
            Math.Clamp(keyCx - labelW * 0.5f, CanvasMinX, CanvasMaxX - labelW),
            Math.Clamp(keyCy - labelH * 0.5f, CanvasMinY, CanvasMaxY - labelH),
            labelW,
            labelH);
        bool foundFree = false;

        for (float gy = CanvasMinY + 0.05f; gy + labelH <= CanvasMaxY - 0.05f; gy += labelH + paddingU)
        {
            for (float gx = CanvasMinX + 0.05f; gx + labelW <= CanvasMaxX - 0.05f; gx += 0.45f)
            {
                var candidate = new LayoutRect(gx, gy, labelW, labelH);
                if (OverlapsAny(candidate.Inflate(paddingU * 0.5f), placedRects))
                {
                    continue;
                }
                float cdx = candidate.CenterX - keyCx;
                float cdy = candidate.CenterY - keyCy;
                float dSq = cdx * cdx + cdy * cdy;
                if (!foundFree || dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestRect = candidate;
                    foundFree = true;
                }
            }
        }

        return bestRect;
    }

    private static bool TrySpiralSearch(
        LayoutRect keyRect,
        float dirX,
        float dirY,
        float labelW,
        float labelH,
        float paddingU,
        float maxRadiusU,
        List<LayoutRect> obstacleKeys,
        List<LayoutRect> placedRects,
        List<PlacedActionLabel> placedLabels,
        out LayoutRect found,
        out int bestBadgeCrossings)
    {
        const float angleStep = MathF.PI / 20f;
        const float distStep = 0.22f;

        float keyCx = keyRect.CenterX;
        float keyCy = keyRect.CenterY;
        bool hasBest = false;
        float bestPenalty = float.MaxValue;
        LayoutRect bestCandidate = default;
        bestBadgeCrossings = int.MaxValue;

        for (float dist = 0.80f; dist <= maxRadiusU; dist += distStep)
        {
            for (float theta = 0f; theta <= MathF.PI + 0.001f; theta += angleStep)
            {
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    if (theta < 0.001f && sign > 0)
                    {
                        continue;
                    }

                    float angle = theta * sign;
                    float cos = MathF.Cos(angle);
                    float sin = MathF.Sin(angle);
                    float rx = dirX * cos - dirY * sin;
                    float ry = dirX * sin + dirY * cos;

                    float cx = keyCx + rx * dist;
                    float cy = keyCy + ry * dist;

                    float x = cx - labelW * 0.5f;
                    float y = cy - labelH * 0.5f;
                    if (x < CanvasMinX || x + labelW > CanvasMaxX || y < CanvasMinY || y + labelH > CanvasMaxY)
                    {
                        continue;
                    }

                    var candidate = new LayoutRect(x, y, labelW, labelH);
                    var padded = candidate.Inflate(paddingU);
                    if (OverlapsAny(padded, obstacleKeys) || OverlapsAny(padded, placedRects))
                    {
                        continue;
                    }

                    var (lx, ly) = candidate.ClosestPoint(keyCx, keyCy);
                    var (kx, ky) = keyRect.ClosestPoint(lx, ly);

                    int badgeCrossings = 0;
                    for (int p = 0; p < placedRects.Count; p++)
                    {
                        if (SegmentIntersectsRect(kx, ky, lx, ly, placedRects[p]))
                        {
                            badgeCrossings++;
                        }
                    }
                    for (int p = 0; p < placedLabels.Count; p++)
                    {
                        var existing = placedLabels[p];
                        if (SegmentIntersectsRect(existing.LineStartX, existing.LineStartY, existing.LineEndX, existing.LineEndY, candidate))
                        {
                            badgeCrossings++;
                        }
                    }

                    int keyCrossings = 0;
                    for (int k = 0; k < obstacleKeys.Count; k++)
                    {
                        var okRect = obstacleKeys[k];
                        if (okRect.Overlaps(keyRect))
                        {
                            continue;
                        }
                        if (SegmentIntersectsRect(kx, ky, lx, ly, okRect))
                        {
                            keyCrossings++;
                        }
                    }

                    if (badgeCrossings == 0 && keyCrossings == 0)
                    {
                        found = candidate;
                        bestBadgeCrossings = 0;
                        return true;
                    }

                    float penalty = badgeCrossings * 1000f + keyCrossings * 20f + dist;
                    if (!hasBest || penalty < bestPenalty)
                    {
                        hasBest = true;
                        bestPenalty = penalty;
                        bestCandidate = candidate;
                        bestBadgeCrossings = badgeCrossings;
                    }
                }
            }
        }

        if (hasBest)
        {
            found = bestCandidate;
            return true;
        }

        found = default;
        return false;
    }

    private static bool OverlapsAny(LayoutRect rect, List<LayoutRect> others)
    {
        for (int i = 0; i < others.Count; i++)
        {
            if (rect.Overlaps(others[i]))
            {
                return true;
            }
        }
        return false;
    }
}
