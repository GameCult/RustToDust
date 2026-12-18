using System;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Owns the optional HUD-free 3D SubViewport, main-window Layer=-100 backdrop, and secondary OS mirror Window
/// when launched with --clean-feed or RTD_CLEAN_FEED.
/// </summary>
public sealed partial class CleanFeedMirror : Node
{
    public const string MirrorWindowTitle = "Rust to Dust \u2014 Clean Feed";

    private Window? _rootWindow;
    private Vector2I _lastValidWorldSize = new(CleanFeedConfig.DefaultFallbackWidth, CleanFeedConfig.DefaultFallbackHeight);
    private bool _isHeadless;
    private bool _attached;
    private bool _mirrorShown;

    public CleanFeedConfig Config { get; private set; }
    public SubViewport WorldViewport { get; private set; } = null!;
    public CanvasLayer BackdropLayer { get; private set; } = null!;
    public TextureRect BackdropTextureRect { get; private set; } = null!;
    public Window MirrorWindow { get; private set; } = null!;
    public TextureRect MirrorTextureRect { get; private set; } = null!;

    public void Attach(Window rootWindow, CleanFeedConfig config)
    {
        if (_attached)
        {
            return;
        }
        _attached = true;
        _rootWindow = rootWindow;
        Config = config;
        _isHeadless = string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);

        // Must be set on the root Window before adding the external mirror Window.
        rootWindow.GuiEmbedSubwindows = false;
        rootWindow.Disable3D = true;

        if (config.HasExplicitSize)
        {
            _lastValidWorldSize = new Vector2I(config.Width!.Value, config.Height!.Value);
        }
        else if (_isHeadless)
        {
            _lastValidWorldSize = new Vector2I(CleanFeedConfig.DefaultFallbackWidth, CleanFeedConfig.DefaultFallbackHeight);
        }
        else
        {
            Vector2I winSize = DisplayServer.WindowGetSize();
            (int w, int h) = CleanFeedMirrorMath.ResolveDynamicViewportSize(
                winSize.X,
                winSize.Y,
                CleanFeedConfig.DefaultFallbackWidth,
                CleanFeedConfig.DefaultFallbackHeight);
            _lastValidWorldSize = new Vector2I(w, h);
        }

        WorldViewport = new SubViewport
        {
            Name = "CleanFeedWorldViewport",
            Size = _lastValidWorldSize,
            OwnWorld3D = true,
            UseTaa = true,
            AudioListenerEnable3D = true,
            AudioListenerEnable2D = false,
            HandleInputLocally = false,
            GuiDisableInput = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        SyncViewportProperties();
        AddChild(WorldViewport);

        ViewportTexture sharedTexture = WorldViewport.GetTexture();

        BackdropLayer = new CanvasLayer
        {
            Name = "CleanFeedBackdropLayer",
            Layer = -100
        };
        var backdropBg = new ColorRect
        {
            Name = "CleanFeedBackdropBg",
            Color = Colors.Black,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        backdropBg.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        BackdropLayer.AddChild(backdropBg);

        BackdropTextureRect = new TextureRect
        {
            Name = "CleanFeedBackdropTex",
            Texture = sharedTexture,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        BackdropTextureRect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        BackdropLayer.AddChild(BackdropTextureRect);
        AddChild(BackdropLayer);

        MirrorWindow = new Window
        {
            Name = "CleanFeedWindow",
            Title = MirrorWindowTitle,
            Disable3D = true,
            Borderless = false,
            Size = _lastValidWorldSize,
            Visible = false
        };
        MirrorWindow.CloseRequested += OnMirrorWindowCloseRequested;

        var mirrorBg = new ColorRect
        {
            Name = "CleanFeedMirrorBg",
            Color = Colors.Black,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        mirrorBg.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        MirrorWindow.AddChild(mirrorBg);

        MirrorTextureRect = new TextureRect
        {
            Name = "CleanFeedMirrorTex",
            Texture = sharedTexture,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        MirrorTextureRect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        MirrorWindow.AddChild(MirrorTextureRect);
        AddChild(MirrorWindow);
    }

    public override void _Ready()
    {
        if (!_attached || _isHeadless || _mirrorShown)
        {
            return;
        }
        _mirrorShown = true;
        PositionAndShowMirrorWindow();
    }

    public override void _Process(double delta)
    {
        if (!_attached)
        {
            return;
        }

        SyncViewportProperties();

        if (!Config.HasExplicitSize && !_isHeadless)
        {
            Vector2I winSize = DisplayServer.WindowGetSize();
            (int w, int h) = CleanFeedMirrorMath.ResolveDynamicViewportSize(
                winSize.X,
                winSize.Y,
                _lastValidWorldSize.X,
                _lastValidWorldSize.Y);
            var nextSize = new Vector2I(w, h);
            if (nextSize != _lastValidWorldSize)
            {
                _lastValidWorldSize = nextSize;
            }
            if (WorldViewport.Size != _lastValidWorldSize)
            {
                WorldViewport.Size = _lastValidWorldSize;
            }
        }
    }

    public Vector2 MapWorldViewportToMainCanvas(Vector2 worldViewportPos, Vector2 mainCanvasSize)
    {
        var mapped = CleanFeedMirrorMath.MapWorldViewportToMainCanvas(
            new System.Numerics.Vector2(worldViewportPos.X, worldViewportPos.Y),
            WorldViewport.Size.X,
            WorldViewport.Size.Y,
            mainCanvasSize.X,
            mainCanvasSize.Y);
        return new Vector2(mapped.X, mapped.Y);
    }

    public Vector2 MapMainCanvasToWorldViewport(Vector2 mainCanvasPos, Vector2 mainCanvasSize)
    {
        var mapped = CleanFeedMirrorMath.MapMainCanvasToWorldViewport(
            new System.Numerics.Vector2(mainCanvasPos.X, mainCanvasPos.Y),
            WorldViewport.Size.X,
            WorldViewport.Size.Y,
            mainCanvasSize.X,
            mainCanvasSize.Y);
        return new Vector2(mapped.X, mapped.Y);
    }

    private void SyncViewportProperties()
    {
        if (_rootWindow is null || !GodotObject.IsInstanceValid(_rootWindow) || !GodotObject.IsInstanceValid(WorldViewport))
        {
            return;
        }

        if (WorldViewport.UseTaa != _rootWindow.UseTaa)
            WorldViewport.UseTaa = _rootWindow.UseTaa;
        if (WorldViewport.Msaa3D != _rootWindow.Msaa3D)
            WorldViewport.Msaa3D = _rootWindow.Msaa3D;
        if (WorldViewport.ScreenSpaceAA != _rootWindow.ScreenSpaceAA)
            WorldViewport.ScreenSpaceAA = _rootWindow.ScreenSpaceAA;
        if (WorldViewport.Scaling3DMode != _rootWindow.Scaling3DMode)
            WorldViewport.Scaling3DMode = _rootWindow.Scaling3DMode;
        if (MathF.Abs(WorldViewport.Scaling3DScale - _rootWindow.Scaling3DScale) > 0.0001f)
            WorldViewport.Scaling3DScale = _rootWindow.Scaling3DScale;
        if (MathF.Abs(WorldViewport.FsrSharpness - _rootWindow.FsrSharpness) > 0.0001f)
            WorldViewport.FsrSharpness = _rootWindow.FsrSharpness;
        if (WorldViewport.UseDebanding != _rootWindow.UseDebanding)
            WorldViewport.UseDebanding = _rootWindow.UseDebanding;
        if (WorldViewport.UseOcclusionCulling != _rootWindow.UseOcclusionCulling)
            WorldViewport.UseOcclusionCulling = _rootWindow.UseOcclusionCulling;
        if (WorldViewport.PositionalShadowAtlasSize != _rootWindow.PositionalShadowAtlasSize)
            WorldViewport.PositionalShadowAtlasSize = _rootWindow.PositionalShadowAtlasSize;
        if (WorldViewport.AnisotropicFilteringLevel != _rootWindow.AnisotropicFilteringLevel)
            WorldViewport.AnisotropicFilteringLevel = _rootWindow.AnisotropicFilteringLevel;
    }

    private void PositionAndShowMirrorWindow()
    {
        int screenCount = DisplayServer.GetScreenCount();
        int mainScreen = DisplayServer.WindowGetCurrentScreen((int)DisplayServer.MainWindowId);
        int targetScreen = mainScreen;
        if (screenCount > 1)
        {
            for (int i = 0; i < screenCount; i++)
            {
                if (i != mainScreen)
                {
                    targetScreen = i;
                    break;
                }
            }
        }

        Rect2I usable = DisplayServer.ScreenGetUsableRect(targetScreen);
        Vector2I winSize = MirrorWindow.Size;
        if (usable.Size.X > 0 && usable.Size.Y > 0)
        {
            int clampedW = Math.Min(winSize.X, Math.Max(320, usable.Size.X - 40));
            int clampedH = Math.Min(winSize.Y, Math.Max(240, usable.Size.Y - 60));
            winSize = new Vector2I(clampedW, clampedH);
            MirrorWindow.Size = winSize;

            if (targetScreen != mainScreen)
            {
                MirrorWindow.Position = new Vector2I(
                    usable.Position.X + Math.Max(0, (usable.Size.X - winSize.X) / 2),
                    usable.Position.Y + Math.Max(0, (usable.Size.Y - winSize.Y) / 2));
            }
            else
            {
                MirrorWindow.Position = new Vector2I(
                    usable.Position.X + 40,
                    usable.Position.Y + 40);
            }
        }

        MirrorWindow.Show();
        DisplayServer.WindowMoveToForeground((int)DisplayServer.MainWindowId);
    }

    private void OnMirrorWindowCloseRequested()
    {
        // Hide the mirror window without quitting the game.
        MirrorWindow.Hide();
    }
}
