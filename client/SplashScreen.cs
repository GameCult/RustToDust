using System;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Full-screen Frame-1 HiDPI branded splash overlay rendered in a single Vulkan
/// <see cref="HbGpuCanvas"/> draw call over a gunmetal (#090a0d) backdrop while
/// heavy PBR arrays, GLBs, and Sion city tiles stream across yielded frames.
/// </summary>
public partial class SplashScreen : CanvasLayer
{
    public static readonly Color GunmetalBg = Color.FromHtml("#090a0d");
    private static readonly Color SteelDim = new(0.137f, 0.165f, 0.212f, 1.0f);
    private static readonly Color SteelMid = new(0.220f, 0.263f, 0.329f, 1.0f);
    private static readonly Color SteelBright = new(0.784f, 0.816f, 0.863f, 1.0f);
    private static readonly Color TextMain = new(0.933f, 0.949f, 0.969f, 1.0f);
    private static readonly Color TextMuted = new(0.553f, 0.596f, 0.659f, 1.0f);
    private static readonly Color Amber = new(0.922f, 0.498f, 0.141f, 1.0f);
    private static readonly Color AmberHot = new(1.000f, 0.769f, 0.439f, 1.0f);

    private const float FadeOutDurationSeconds = 0.22f;

    private ColorRect _backdrop = null!;
    private HbGpuCanvas _canvas = null!;
    private float _progress;
    private string _headingText = "RUST TO DUST";
    private string _subtitleText = "IMPERIAL ORBITAL ARENA";
    private string _statusText = "INITIALIZING SUBSYSTEMS...";
    private bool _indeterminate;
    private bool _fadingOut;
    private float _fadeOutRemaining;
    private float _animSeconds;
    private float _alpha = 1.0f;

    public bool IsActive => Visible;

    public override void _Ready()
    {
        Layer = 30;

        _backdrop = new ColorRect
        {
            Name = "SplashBackdrop",
            Color = GunmetalBg,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_backdrop);

        _canvas = new HbGpuCanvas
        {
            Name = "SplashHbGpuCanvas",
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_canvas);

        RenderFrame();
    }

    public void ShowTransition(string heading, string detail, float progress = -1f)
    {
        _headingText = string.IsNullOrWhiteSpace(heading) ? "RUST TO DUST" : heading.Trim().ToUpperInvariant();
        _subtitleText = "ARENA TRANSITION";
        _statusText = string.IsNullOrWhiteSpace(detail) ? "PREPARING SUBSYSTEMS..." : detail;
        if (progress < 0f)
        {
            _indeterminate = true;
            _progress = 0f;
        }
        else
        {
            _indeterminate = false;
            _progress = Math.Clamp(progress, 0f, 1f);
        }
        _fadingOut = false;
        _fadeOutRemaining = 0f;
        _alpha = 1.0f;
        Visible = true;
        if (_backdrop is not null)
        {
            _backdrop.Color = GunmetalBg;
            _backdrop.MouseFilter = Control.MouseFilterEnum.Stop;
        }
        if (_canvas is not null)
        {
            _canvas.Visible = true;
        }
        RenderFrame();
    }

    public void SetState(float progress01, string statusText, float realDt, float alpha01 = 1.0f)
    {
        _indeterminate = false;
        _fadingOut = false;
        _fadeOutRemaining = 0f;
        _progress = Math.Clamp(progress01, 0f, 1f);
        if (!string.IsNullOrWhiteSpace(statusText))
        {
            _statusText = statusText;
        }
        if (float.IsFinite(realDt) && realDt > 0f)
        {
            _animSeconds += Math.Clamp(realDt, 0f, 0.25f);
        }
        _alpha = Math.Clamp(alpha01, 0f, 1f);
        if (_alpha <= 0.002f)
        {
            HideImmediate();
            return;
        }

        Visible = true;
        if (_backdrop is not null)
        {
            _backdrop.Color = new Color(GunmetalBg.R, GunmetalBg.G, GunmetalBg.B, _alpha);
            _backdrop.MouseFilter = _alpha < 0.99f
                ? Control.MouseFilterEnum.Ignore
                : Control.MouseFilterEnum.Stop;
        }
        if (_canvas is not null)
        {
            _canvas.Visible = true;
        }

        RenderFrame();
    }

    public void StepAnimation(float realDt)
    {
        if (!Visible)
        {
            return;
        }
        if (float.IsFinite(realDt) && realDt > 0f)
        {
            _animSeconds += Math.Clamp(realDt, 0f, 0.25f);
        }
        if (_fadingOut)
        {
            _fadeOutRemaining -= Math.Clamp(realDt, 0f, 0.25f);
            if (_fadeOutRemaining <= 0f)
            {
                HideImmediate();
                return;
            }
            _alpha = Math.Clamp(_fadeOutRemaining / FadeOutDurationSeconds, 0f, 1f);
            if (_backdrop is not null)
            {
                _backdrop.Color = new Color(GunmetalBg.R, GunmetalBg.G, GunmetalBg.B, _alpha);
                _backdrop.MouseFilter = Control.MouseFilterEnum.Ignore;
            }
        }
        RenderFrame();
    }

    public void BeginFadeOut()
    {
        if (!Visible)
        {
            return;
        }
        _indeterminate = false;
        _progress = 1.0f;
        _fadingOut = true;
        _fadeOutRemaining = FadeOutDurationSeconds;
        if (_backdrop is not null)
        {
            _backdrop.MouseFilter = Control.MouseFilterEnum.Ignore;
        }
        RenderFrame();
    }

    public void HideImmediate()
    {
        _fadingOut = false;
        _fadeOutRemaining = 0f;
        _alpha = 0f;
        _headingText = "RUST TO DUST";
        _subtitleText = "IMPERIAL ORBITAL ARENA";
        Visible = false;
        if (_backdrop is not null)
        {
            _backdrop.MouseFilter = Control.MouseFilterEnum.Ignore;
            _backdrop.Color = new Color(GunmetalBg.R, GunmetalBg.G, GunmetalBg.B, 0f);
        }
        if (_canvas is not null)
        {
            _canvas.Visible = false;
        }
    }

    private void RenderFrame()
    {
        if (!Visible || _canvas is null || _alpha <= 0.002f)
        {
            return;
        }

        Vector2 vis = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1280f, 720f);
        float vw = vis.X >= 2f ? vis.X : 1280f;
        float vh = vis.Y >= 2f ? vis.Y : 720f;
        float uiScale = Math.Clamp(MathF.Min(vw / 1280f, vh / 720f), 0.75f, 1.6f);

        float a = _alpha;
        Color steelDim = WithAlpha(SteelDim, a);
        Color steelMid = WithAlpha(SteelMid, a);
        Color steelBright = WithAlpha(SteelBright, a);
        Color textMain = WithAlpha(TextMain, a);
        Color textMuted = WithAlpha(TextMuted, a);
        Color amber = WithAlpha(Amber, a);
        Color amberHot = WithAlpha(AmberHot, a);
        Color podFill = WithAlpha(new Color(0.094f, 0.114f, 0.149f, 1.0f), a);
        Color trackBg = WithAlpha(new Color(0.067f, 0.078f, 0.106f, 0.95f), a);

        float cx = vw * 0.5f;
        float crestCy = vh * 0.37f;

        _canvas.BeginFrame();

        // Corner industrial framing L-brackets
        float padX = 64f * uiScale;
        float padY = 48f * uiScale;
        float arm = 24f * uiScale;
        float bw = 2f * uiScale;
        _canvas.DrawTargetBracketCorner(padX, padY, arm, bw, 0, steelDim);
        _canvas.DrawTargetBracketCorner(vw - padX, padY, arm, bw, 1, steelDim);
        _canvas.DrawTargetBracketCorner(vw - padX, vh - padY, arm, bw, 2, steelDim);
        _canvas.DrawTargetBracketCorner(padX, vh - padY, arm, bw, 3, steelDim);

        // Concentric orbital reticle + animated rotating reentry sweeps
        float rOuter = 70f * uiScale;
        float rInner = 52f * uiScale;
        _canvas.DrawCircleRing(cx, crestCy, rOuter, 1.5f * uiScale, steelDim);
        _canvas.DrawCircleRing(cx, crestCy, rInner, 1.4f * uiScale, steelMid);

        float spin = _animSeconds * 1.45f;
        _canvas.DrawArcStrokeDynamic(cx, crestCy, rOuter, 2.8f * uiScale, spin - 0.95f, spin + 0.95f, amber);
        _canvas.DrawArcStrokeDynamic(cx, crestCy, rOuter, 2.0f * uiScale, spin + MathF.PI - 0.85f, spin + MathF.PI + 0.85f, steelMid);
        _canvas.DrawArcStrokeDynamic(cx, crestCy, rInner - 5f * uiScale, 1.8f * uiScale, -spin * 1.3f - 0.65f, -spin * 1.3f + 0.65f, WithAlpha(AmberHot, 0.70f * a));

        // Cardinal reticle ticks
        float tickIn = rOuter + 6f * uiScale;
        float tickOut = rOuter + 18f * uiScale;
        _canvas.DrawLineSegment(cx - tickOut, crestCy, cx - tickIn, crestCy, 1.6f * uiScale, steelMid);
        _canvas.DrawLineSegment(cx + tickIn, crestCy, cx + tickOut, crestCy, 1.6f * uiScale, steelMid);
        _canvas.DrawLineSegment(cx, crestCy - tickOut, cx, crestCy - tickIn, 1.6f * uiScale, amber);
        _canvas.DrawLineSegment(cx, crestCy + tickIn, cx, crestCy + tickOut, 1.6f * uiScale, amber);

        // Geometric drop-pod crest (faceted hexagon + dorsal spine + detached bow-wave chevron)
        Vector2 pTop = new(cx, crestCy - 35f * uiScale);
        Vector2 pUr = new(cx + 20f * uiScale, crestCy - 12f * uiScale);
        Vector2 pLr = new(cx + 25f * uiScale, crestCy + 11f * uiScale);
        Vector2 pBot = new(cx, crestCy + 23f * uiScale);
        Vector2 pLl = new(cx - 25f * uiScale, crestCy + 11f * uiScale);
        Vector2 pUl = new(cx - 20f * uiScale, crestCy - 12f * uiScale);

        _canvas.DrawCircleFilled(cx, crestCy - 4f * uiScale, 15f * uiScale, podFill);
        _canvas.DrawLineSegment(pTop.X, pTop.Y, pUr.X, pUr.Y, 2.2f * uiScale, steelBright);
        _canvas.DrawLineSegment(pUr.X, pUr.Y, pLr.X, pLr.Y, 2.2f * uiScale, steelBright);
        _canvas.DrawLineSegment(pLr.X, pLr.Y, pBot.X, pBot.Y, 2.2f * uiScale, steelBright);
        _canvas.DrawLineSegment(pBot.X, pBot.Y, pLl.X, pLl.Y, 2.2f * uiScale, steelBright);
        _canvas.DrawLineSegment(pLl.X, pLl.Y, pUl.X, pUl.Y, 2.2f * uiScale, steelBright);
        _canvas.DrawLineSegment(pUl.X, pUl.Y, pTop.X, pTop.Y, 2.2f * uiScale, steelBright);
        _canvas.DrawLineSegment(cx, pTop.Y + 5f * uiScale, cx, pBot.Y - 5f * uiScale, 1.5f * uiScale, steelMid);
        _canvas.DrawLineSegment(pUl.X + 4f * uiScale, crestCy - 8f * uiScale, pUr.X - 4f * uiScale, crestCy - 8f * uiScale, 1.5f * uiScale, steelMid);

        // Detached bow-shock plasma chevron below heatshield
        float shockPulse = 0.85f + 0.15f * MathF.Sin(_animSeconds * 7.5f);
        Color shockOuterCol = WithAlpha(Amber, shockPulse * a);
        Color shockCoreCol = WithAlpha(AmberHot, shockPulse * a);
        _canvas.DrawLineSegment(cx - 37f * uiScale, crestCy + 11f * uiScale, cx, crestCy + 37f * uiScale, 3.2f * uiScale, shockOuterCol);
        _canvas.DrawLineSegment(cx, crestCy + 37f * uiScale, cx + 37f * uiScale, crestCy + 11f * uiScale, 3.2f * uiScale, shockOuterCol);
        _canvas.DrawLineSegment(cx - 24f * uiScale, crestCy + 15f * uiScale, cx, crestCy + 31f * uiScale, 2.0f * uiScale, shockCoreCol);
        _canvas.DrawLineSegment(cx, crestCy + 31f * uiScale, cx + 24f * uiScale, crestCy + 15f * uiScale, 2.0f * uiScale, shockCoreCol);
        _canvas.DrawChevron(cx, crestCy + 45f * uiScale, 9f * uiScale, MathF.PI * 0.5f, shockCoreCol);

        // Title & subtitle
        string title = _headingText;
        float titleSize = 44f * uiScale;
        float titleW = _canvas.MeasureTextWidth(title, titleSize, wght: 700f, wdth: 108f);
        float titleBaselineY = vh * 0.575f;
        _canvas.DrawText(title, cx - titleW * 0.5f, titleBaselineY, titleSize, textMain, wght: 700f, wdth: 108f);

        float ruleY = titleBaselineY + 18f * uiScale;
        float ruleHalf = MathF.Max(140f * uiScale, titleW * 0.55f);
        _canvas.DrawLineSegment(cx - ruleHalf, ruleY, cx + ruleHalf, ruleY, 1.5f * uiScale, steelDim);
        _canvas.DrawLineSegment(cx - 32f * uiScale, ruleY, cx + 32f * uiScale, ruleY, 2.2f * uiScale, amber);

        string subtitle = _subtitleText;
        float subSize = 13f * uiScale;
        float subW = _canvas.MeasureTextWidth(subtitle, subSize, wght: 450f, wdth: 105f);
        _canvas.DrawText(subtitle, cx - subW * 0.5f, ruleY + 22f * uiScale, subSize, textMuted, wght: 450f, wdth: 105f);

        // Loading progress bar & live status label
        float barW = MathF.Min(460f * uiScale, vw * 0.52f);
        float barH = 8f * uiScale;
        float barX = cx - barW * 0.5f;
        float barY = vh * 0.77f;

        float statusSize = 12f * uiScale;
        _canvas.DrawText(_statusText, barX, barY - 12f * uiScale, statusSize, textMuted, wght: 380f);

        string pctText = _indeterminate
            ? "..."
            : $"{Math.Clamp((int)MathF.Round(_progress * 100f), 0, 100),3}%";
        float pctW = _canvas.MeasureTextWidth(pctText, statusSize, wght: 550f);
        _canvas.DrawText(pctText, barX + barW - pctW, barY - 12f * uiScale, statusSize, amberHot, wght: 550f);

        _canvas.DrawRectFilled(barX, barY, barW, barH, trackBg);
        _canvas.DrawRectOutline(barX, barY, barW, barH, 1.2f * uiScale, steelMid);

        float pad = 2f * uiScale;
        float innerW = MathF.Max(0f, barW - 2f * pad);
        float innerH = MathF.Max(2f, barH - 2f * pad);
        if (_indeterminate && innerW > 4f)
        {
            float shuttleW = innerW * 0.28f;
            float travel = MathF.Max(0f, innerW - shuttleW);
            float t = 0.5f - 0.5f * MathF.Cos(_animSeconds * 3.1f);
            float sx = barX + pad + travel * t;
            _canvas.DrawRectFilled(sx, barY + pad, shuttleW, innerH, amber);
            float pipW = MathF.Min(6f * uiScale, shuttleW);
            _canvas.DrawRectFilled(sx + shuttleW - pipW, barY + pad, pipW, innerH, amberHot);
        }
        else
        {
            float fillW = MathF.Max(0f, innerW * _progress);
            if (fillW > 1f)
            {
                _canvas.DrawRectFilled(barX + pad, barY + pad, fillW, innerH, amber);
                float pipW = MathF.Min(6f * uiScale, fillW);
                _canvas.DrawRectFilled(barX + pad + fillW - pipW, barY + pad, pipW, innerH, amberHot);
            }
        }

        _canvas.EndFrameAndSubmit();
    }

    private static Color WithAlpha(Color c, float a) => new(c.R, c.G, c.B, c.A * a);
}
