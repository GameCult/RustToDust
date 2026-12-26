using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;

namespace RustToDust.Client.Tests;

/// <summary>
/// Headless &amp; Vulkan Forward+ Godot smoke test: instantiates Main, drives 60 frames with throttle + fire + crater stamp,
/// verifies terrain tile baking and Ymir physics integration, and exits with code 0 on pass.
/// <c>godot --headless --path client res://tests/Smoke.tscn</c>
/// </summary>
public partial class Smoke : Node
{
    private const double WatchdogSeconds = 180.0;

    private readonly List<string> _failures = new();
    private Main _main = null!;
    private bool _done;

    public override void _Ready()
    {
        if (!Main.HasCmdlineFlag("--enable-audio"))
        {
            int masterBus = AudioServer.GetBusIndex("Master");
            if (masterBus >= 0)
            {
                AudioServer.SetBusMute(masterBus, true);
            }
        }
        _ = RunAsync();
    }

    public override void _Process(double delta)
    {
        if (!_done && Time.GetTicksMsec() > WatchdogSeconds * 1000.0)
        {
            Check(false, $"Smoke watchdog timed out after {WatchdogSeconds}s");
            Finish();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            _main = GD.Load<PackedScene>("res://Main.tscn").Instantiate<Main>();
            _main.InitialMapKindOverride = ArenaMapKind.Desert;
            _main.InitialSkipDropOverride = true;
            AddChild(_main);

            if (_main.Failure is { } failure)
            {
                Check(false, "Main failed to initialize IClientArenaSession: " + failure);
            }
            else if (Main.IsCleanFeedRequested())
            {
                await VerifyCleanFeedMirrorAsync();
            }
            else if (Main.HasCmdlineFlag("--rigid-clod-smoke"))
            {
                await VerifyRigidClodSectionsTaaAsync(null);
            }
            else if (Main.HasCmdlineFlag("--sion-clod-smoke"))
            {
                await VerifySionClodCut2Async();
            }
            else
            {
                await RunScenarioAsync();
            }
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
        }

        Finish();
    }

    private async Task VerifyCleanFeedMirrorAsync()
    {
        Check(_main.CleanFeed is not null, "Expected Main.CleanFeed != null when --clean-feed is active");
        if (_main.CleanFeed is not { } cf)
        {
            return;
        }

        Window rootWin = _main.GetWindow();
        Check(rootWin.Disable3D, "Expected root Window.Disable3D == true in --clean-feed mode");
        Check(!rootWin.GuiEmbedSubwindows, "Expected root Window.GuiEmbedSubwindows == false in --clean-feed mode");
        Check(cf.WorldViewport.OwnWorld3D, "Expected CleanFeedWorldViewport.OwnWorld3D == true");
        Check(cf.WorldViewport.UseTaa, "Expected CleanFeedWorldViewport.UseTaa == true");
        Check(cf.WorldViewport.AudioListenerEnable3D, "Expected CleanFeedWorldViewport.AudioListenerEnable3D == true");
        Check(!cf.WorldViewport.AudioListenerEnable2D, "Expected CleanFeedWorldViewport.AudioListenerEnable2D == false");
        Check(_main.Camera.GetViewport() == cf.WorldViewport,
            "Expected Camera3D.GetViewport() to be CleanFeedWorldViewport");
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(!(_main.Camera.GetWorld3D()?.Space.IsValid ?? false), "Godot should have no active 3D physics space");
        Check(cf.MirrorWindow.Disable3D, "Expected CleanFeedWindow.Disable3D == true");
        Check(cf.MirrorWindow.Title == CleanFeedMirror.MirrorWindowTitle,
            $"Expected CleanFeedWindow title '{CleanFeedMirror.MirrorWindowTitle}', got '{cf.MirrorWindow.Title}'");
        Check(cf.BackdropLayer.Layer == -100,
            $"Expected CleanFeedBackdropLayer.Layer == -100, got {cf.BackdropLayer.Layer}");

        Texture2D? vpTex = cf.WorldViewport.GetTexture();
        Texture2D? backdropTex = cf.BackdropTextureRect.Texture;
        Texture2D? mirrorTex = cf.MirrorTextureRect.Texture;
        Check(vpTex is not null && backdropTex is not null && mirrorTex is not null,
            "Expected non-null ViewportTexture on WorldViewport, BackdropTextureRect, and MirrorTextureRect");
        if (vpTex is not null && backdropTex is not null && mirrorTex is not null)
        {
            Check(backdropTex.GetRid() == vpTex.GetRid() && mirrorTex.GetRid() == vpTex.GetRid(),
                "Expected BackdropTextureRect and MirrorTextureRect to share exact ViewportTexture RID");
        }

        for (int i = 0; i < 4; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        if (DisplayServer.GetName() != "headless")
        {
            Image? img = cf.WorldViewport.GetTexture().GetImage();
            Check(img is not null && img.GetWidth() > 0 && img.GetHeight() > 0,
                "Expected non-empty CleanFeedWorldViewport texture image on Forward+");
            if (img is not null && img.GetWidth() > 0 && img.GetHeight() > 0)
            {
                int w = img.GetWidth();
                int h = img.GetHeight();
                int total = w * h;
                int nonBlack = 0;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        Color c = img.GetPixel(x, y);
                        if (c.R > 0.01f || c.G > 0.01f || c.B > 0.01f)
                        {
                            nonBlack++;
                        }
                    }
                }
                float ratio = total > 0 ? (float)nonBlack / total : 0f;
                GD.Print($"SMOKE INFO: CleanFeed SubViewport {w}x{h} nonBlack={ratio:P1} ({nonBlack}/{total})");
                Check(ratio > 0.50f, $"Expected CleanFeed SubViewport non-black pixel ratio > 50%, got {ratio:P1}");
            }
        }

        var aim = _main.ProbeCenterScreenAim();
        Check(float.IsFinite(aim.AimX) && float.IsFinite(aim.AimY) && float.IsFinite(aim.AimZ),
            $"Expected finite ProbeCenterScreenAim, got ({aim.AimX}, {aim.AimY}, {aim.AimZ})");

        Vector3 fwd = -_main.Camera.GlobalTransform.Basis.Z;
        Vector3 probeWorld = _main.Camera.GlobalPosition + fwd * 30f;
        var proj = _main.ProbeProjectWorldToHud(new System.Numerics.Vector3(probeWorld.X, probeWorld.Y, probeWorld.Z));
        Vector2 mainCanvasSize = _main.GetViewport().GetVisibleRect().Size;
        Check(proj.Valid && proj.InFront && float.IsFinite(proj.ScreenPos.X) && float.IsFinite(proj.ScreenPos.Y),
            $"Expected valid in-front ProjectWorldToHud, got valid={proj.Valid} inFront={proj.InFront} pos={proj.ScreenPos}");
        Check(proj.ScreenPos.X >= 0f && proj.ScreenPos.X <= mainCanvasSize.X &&
              proj.ScreenPos.Y >= 0f && proj.ScreenPos.Y <= mainCanvasSize.Y,
            $"Expected ProjectWorldToHud {proj.ScreenPos} within logical canvas {mainCanvasSize}");

        Check(_main.ScreenMode == ClientScreenMode.InMatch && !_main.IsHudHiddenForCapture && _main.Hud.Visible,
            $"Expected InMatch visible HUD before toggle, mode={_main.ScreenMode} hidden={_main.IsHudHiddenForCapture} visible={_main.Hud.Visible}");
        _main._UnhandledInput(new InputEventKey { Keycode = Key.F10, Pressed = true });
        Check(_main.IsHudHiddenForCapture && !_main.Hud.Visible,
            "Expected F10 to hide HUD during InMatch");
        _main._UnhandledInput(new InputEventKey { Keycode = Key.F10, Pressed = true });
        Check(!_main.IsHudHiddenForCapture && _main.Hud.Visible,
            "Expected second F10 to restore HUD during InMatch");
        _main._UnhandledInput(new InputEventKey { Keycode = Key.H, AltPressed = true, Pressed = true });
        Check(_main.IsHudHiddenForCapture && !_main.Hud.Visible,
            "Expected Alt+H to hide HUD during InMatch");
        _main.SetScreenMode(ClientScreenMode.PauseOverlay);
        Check(!_main.IsHudHiddenForCapture && _main.Hud.Visible,
            "Expected leaving InMatch (PauseOverlay) to reset capture-hide flag and restore HUD/menu visibility");
        _main.SetScreenMode(ClientScreenMode.InMatch);
    }

    private async Task RunScenarioAsync()
    {
        Check(_main.CleanFeed is null, "Expected Main.CleanFeed == null when --clean-feed is absent");
        Check(!_main.GetWindow().Disable3D, "Expected root Window.Disable3D == false when --clean-feed is absent");
        Check(_main.Camera.GetViewport() == _main.GetViewport(),
            "Expected Camera3D.GetViewport() == root viewport when --clean-feed is absent");
        Check(Engine.PhysicsTicksPerSecond == 60, $"Expected 60 physics ticks/sec, got {Engine.PhysicsTicksPerSecond}");
        Check(Engine.MaxPhysicsStepsPerFrame == 2, $"Expected Engine.MaxPhysicsStepsPerFrame == 2, got {Engine.MaxPhysicsStepsPerFrame}");
        {
            // Cut 31 D1: unpinned automated runs stay deterministic on launch (42), while ResolveSeedForRematch rolls fresh positive seeds.
            bool hasSeedOverride = !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("RTD_SEED"))
                || Main.GetCliArg("--seed") is not null;
            if (!hasSeedOverride)
            {
                Check(_main.Seed == 42, $"Expected automated Smoke launch without --seed/RTD_SEED to keep deterministic seed 42, got {_main.Seed}");
                var rolledRematch = new HashSet<int>();
                for (int i = 0; i < 8; i++)
                {
                    int r = _main.ResolveSeedForRematch();
                    Check(r > 0, $"Expected ResolveSeedForRematch() > 0, got {r}");
                    rolledRematch.Add(r);
                }
                Check(rolledRematch.Count > 1 && !rolledRematch.SetEquals(new[] { 43 }),
                    "Expected unpinned ResolveSeedForRematch() to roll distinct fresh seeds rather than sticking at 42 -> 43");
            }
        }
        Check(GroundCoverAtlasLibrary.IsWarmed, "Expected GroundCoverAtlasLibrary to be pre-warmed during Main._Ready() before Frame 1");
        Check(!GroundCoverAtlasLibrary.LoadOrFallback().IsFallback, "Expected pre-warmed GroundCoverAtlasLibrary to load real botanical atlas");
        Check((string)ProjectSettings.GetSetting("physics/3d/physics_engine") == "Dummy", "Godot 3D physics_engine is not Dummy");
        Check(!_main.GetWorld3D().Space.IsValid, "Godot should have no active 3D physics space");
        Check(_main.Terrain.BakedTileCount == 256, $"Expected 256 baked terrain tiles, got {_main.Terrain.BakedTileCount}");
        Check(_main.Terrain.OuterLoaded && _main.Terrain.RootSizeMeters >= 49152f && _main.Terrain.ActiveLeafCount > 256,
            $"Expected 49.152km Desert outer quadtree loaded, got outer={_main.Terrain.OuterLoaded} root={_main.Terrain.RootSizeMeters} leaves={_main.Terrain.ActiveLeafCount}");
        Check(_main.Terrain.OuterGpuScarSlots == 0, $"Expected 0 outer GPU scar slots on Desert, got {_main.Terrain.OuterGpuScarSlots}");

        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut68c", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut68cAftershockRubbleAsync(DisplayServer.GetName() == "headless");
            return;
        }
        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut76", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut76StadiumFootballAsync(DisplayServer.GetName() == "headless");
            return;
        }

        var player = _main.Session.ViewState.Contenders[0];
        float startX = player.X;
        float startZ = player.Z;

        _main.SetScriptedInput(new PlayerInput(
            Throttle: 1f,
            Steer: 0.25f,
            AimWorldX: startX + 35f,
            AimWorldZ: startZ + 10f,
            Fire: true,
            InteractPickup: false,
            Brake: false));

        for (int i = 0; i < 60; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            if (_main.Failure is { } f)
            {
                Check(false, "Session failure during physics loop: " + f);
                return;
            }
        }

        float dx = player.X - startX;
        float dz = player.Z - startZ;
        float displacement = MathF.Sqrt(dx * dx + dz * dz);
        Check(displacement > 3f, $"Expected player displacement > 3m after 60 frames, got {displacement:F2}m");
        Check(!float.IsNaN(player.X) && !float.IsNaN(player.Y) && !float.IsNaN(player.Z), "Player position became NaN");

        // Pause physics during the isolated crater check so AI contender track stamps in other tiles do not race it.
        _main.SetScriptedInput(null);
        _main.SetPhysicsProcess(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        for (int flush = 0; flush < 32 && _main.Terrain.CountPendingDirtyVisualTiles(_main.Session.ViewState.Terrain) > 0; flush++)
        {
            _main.Terrain.Sync(_main.Session.ViewState.Terrain);
        }

        // Flush lingering track rebakes from the 60-frame drive loop so the isolated crater check starts clean.
        for (int flush = 0; flush < 32 && _main.Terrain.CountPendingDirtyVisualTiles(_main.Session.ViewState.Terrain) > 0; flush++)
        {
            _main.Terrain.Sync(_main.Session.ViewState.Terrain);
        }
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        bool isHeadless = DisplayServer.GetName() == "headless";
        int rebakesBefore = _main.Terrain.DirtyRebakes;
        float cpuBefore = _main.Session.ViewState.Terrain.SampleHeight(-96f, -96f);
        float gpuBefore = 0f;
        if (!isHeadless)
        {
            if (_main.Terrain.TryGetHeightImageFormat(out var imgFormat))
            {
                GD.Print($"SMOKE INFO: HeightViewport format={imgFormat}");
            }

            bool hasGpuBefore = _main.Terrain.TrySampleBakedHeight(-96f, -96f, out gpuBefore);
            Check(hasGpuBefore, "Expected GPU HeightViewport readback to succeed before crater");
            if (hasGpuBefore)
            {
                float beforeErr = MathF.Abs(gpuBefore - cpuBefore);
                GD.Print($"SMOKE INFO: Crater-site pre-stamp cpu={cpuBefore:F4}m gpu={gpuBefore:F4}m err={beforeErr:F4}m");
                Check(beforeErr <= 0.20f,
                    $"Expected baked GPU height ({gpuBefore:F4}m) to match CPU height ({cpuBefore:F4}m) before crater within 0.20m");
            }

            // Verify brushed terrain relief (tallest Mesa/DuneRidge center) so a flat-map bug can never pass
            TerrainBrush? reliefBrush = null;
            float bestHillCpu = 0f;
            foreach (var b in _main.Session.ViewState.Terrain.Brushes)
            {
                if (b.Kind == TerrainBrushKind.Mesa || (b.Kind == TerrainBrushKind.DuneRidge && b.HeightDelta > 0f))
                {
                    float h = _main.Session.ViewState.Terrain.SampleHeight(b.X, b.Z);
                    if (h > bestHillCpu)
                    {
                        bestHillCpu = h;
                        reliefBrush = b;
                    }
                }
            }

            Check(reliefBrush.HasValue && bestHillCpu > 10f, "Expected brushed terrain relief > 10m in generated arena");
            if (reliefBrush.HasValue)
            {
                var rb = reliefBrush.Value;
                bool hasGpuHill = _main.Terrain.TrySampleBakedHeight(rb.X, rb.Z, out float gpuHill);
                Check(hasGpuHill, "Expected GPU HeightViewport readback to succeed on brushed relief hill/mesa");
                if (hasGpuHill)
                {
                    float hillErr = MathF.Abs(gpuHill - bestHillCpu);
                    GD.Print($"SMOKE INFO: Relief {rb.Kind} at ({rb.X:F1},{rb.Z:F1}) cpu={bestHillCpu:F4}m gpu={gpuHill:F4}m err={hillErr:F4}m");
                    Check(gpuHill > 10f, $"Expected GPU baked hill height > 10m, got {gpuHill:F4}m");
                    Check(hillErr <= 0.20f,
                        $"Expected GPU hill height ({gpuHill:F4}m) to match CPU ({bestHillCpu:F4}m) within 0.20m");
                }
            }

            // Verify tile seam continuity across interior tile boundaries (< 0.01m)
            float maxSeamErr = 0f;
            float[] boundaries = { -192f, 0f, 192f };
            float[] offsets = { -280f, -96f, 96f, 280f };
            foreach (float bCoord in boundaries)
            {
                foreach (float ortho in offsets)
                {
                    if (_main.Terrain.TrySampleBakedHeight(bCoord - 0.0001f, ortho, out float hL) &&
                        _main.Terrain.TrySampleBakedHeight(bCoord + 0.0001f, ortho, out float hR))
                    {
                        maxSeamErr = MathF.Max(maxSeamErr, MathF.Abs(hL - hR));
                    }
                    if (_main.Terrain.TrySampleBakedHeight(ortho, bCoord - 0.0001f, out float hD) &&
                        _main.Terrain.TrySampleBakedHeight(ortho, bCoord + 0.0001f, out float hU))
                    {
                        maxSeamErr = MathF.Max(maxSeamErr, MathF.Abs(hD - hU));
                    }
                }
            }
            GD.Print($"SMOKE INFO: Max tile seam error={maxSeamErr:F5}m");
            Check(maxSeamErr < 0.01f, $"Expected tile seam error < 0.01m, got {maxSeamErr:F5}m");
        }

        _main.Session.ViewState.Terrain.StampCrater(-96f, -96f, radius: 5f, depth: 1.4f);
        _main.Terrain.Sync(_main.Session.ViewState.Terrain);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        float cpuAfter = _main.Session.ViewState.Terrain.SampleHeight(-96f, -96f);
        Check(cpuAfter < cpuBefore - 0.8f,
            $"Expected CPU terrain height to drop after crater stamp (before {cpuBefore:F2}m, after {cpuAfter:F2}m)");
        Check(_main.Terrain.DirtyRebakes == rebakesBefore + 1,
            $"Expected 1 dirty tile rebake from isolated crater stamp, got {_main.Terrain.DirtyRebakes - rebakesBefore}");

        if (!isHeadless)
        {
            bool hasGpuAfter = _main.Terrain.TrySampleBakedHeight(-96f, -96f, out float gpuAfter);
            Check(hasGpuAfter, "Expected GPU HeightViewport readback to succeed after crater");
            if (hasGpuAfter)
            {
                float afterErr = MathF.Abs(gpuAfter - cpuAfter);
                GD.Print($"SMOKE INFO: Crater-site post-stamp cpu={cpuAfter:F4}m gpu={gpuAfter:F4}m err={afterErr:F4}m");
                Check(afterErr <= 0.20f,
                    $"Expected baked GPU height ({gpuAfter:F4}m) to match CPU height ({cpuAfter:F4}m) after crater within 0.20m");
                Check(gpuAfter < gpuBefore - 0.8f,
                    $"Expected baked GPU height to drop after crater (before {gpuBefore:F4}m, after {gpuAfter:F4}m)");
            }
        }

        // Regression check: 4-tile boundary crater at (0, 0) bakes all 4 tiles on Sync#1 (<= 0.20m error on all 4 quadrants)
        // and passive Track throttling (MaxDirtyRebakesPerSync=4) preserves pending visual versions until all tiles are baked without skipping via _rebakeCursor.
        {
            // Flush any lingering track rebakes first so baseline is clean
            for (int flush = 0; flush < 32 && _main.Terrain.CountPendingDirtyVisualTiles(_main.Session.ViewState.Terrain) > 0; flush++)
            {
                _main.Terrain.Sync(_main.Session.ViewState.Terrain);
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            (float Qx, float Qz)[] quadrants = { (-1f, -1f), (1f, -1f), (-1f, 1f), (1f, 1f) };
            float[] qGpuBefore = new float[4];
            if (!isHeadless)
            {
                for (int q = 0; q < 4; q++)
                {
                    Check(_main.Terrain.TrySampleBakedHeight(quadrants[q].Qx, quadrants[q].Qz, out qGpuBefore[q]),
                        $"Expected GPU readback before 4-tile boundary crater at quadrant {q}");
                }
            }

            int rebakes4Before = _main.Terrain.DirtyRebakes;
            _main.Session.ViewState.Terrain.StampCrater(0f, 0f, radius: 6f, depth: 1.4f);
            _main.Terrain.Sync(_main.Session.ViewState.Terrain); // Sync#1
            Check(_main.Terrain.DirtyRebakes == rebakes4Before + 4,
                $"Expected 4-tile boundary crater at (0,0) to bake all 4 tiles on Sync#1, got {_main.Terrain.DirtyRebakes - rebakes4Before}");
            Check(_main.Terrain.CountPendingDirtyVisualTiles(_main.Session.ViewState.Terrain) == 0,
                "Expected 0 pending dirty tiles after Sync#1 on 4-tile boundary crater");

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            if (!isHeadless)
            {
                for (int q = 0; q < 4; q++)
                {
                    float qCpu = _main.Session.ViewState.Terrain.SampleHeight(quadrants[q].Qx, quadrants[q].Qz);
                    bool ok = _main.Terrain.TrySampleBakedHeight(quadrants[q].Qx, quadrants[q].Qz, out float qGpu);
                    Check(ok, $"Expected GPU readback on quadrant {q} after 4-tile boundary crater");
                    if (ok)
                    {
                        float qErr = MathF.Abs(qGpu - qCpu);
                        GD.Print($"SMOKE INFO: 4-tile crater Q{q} ({quadrants[q].Qx},{quadrants[q].Qz}) cpu={qCpu:F4}m gpu={qGpu:F4}m err={qErr:F4}m");
                        Check(qErr <= 0.20f, $"4-tile crater quadrant {q} GPU error {qErr:F4}m > 0.20m");
                        Check(qGpu < qGpuBefore[q] - 0.35f, $"4-tile crater quadrant {q} did not depress on Sync#1 (before={qGpuBefore[q]:F4}, after={qGpu:F4})");
                    }
                }
            }

            // Stamp 5 passive tracks in distinct tiles so _rebakeCursor advances across Sync#1 (4) and Sync#2 (1) without skipping
            int rebakesTrackBefore = _main.Terrain.DirtyRebakes;
            _main.Session.ViewState.Terrain.StampTrack(-480f, -480f, 0f, 2f, 3f);
            _main.Session.ViewState.Terrain.StampTrack(-288f, -480f, 0f, 2f, 3f);
            _main.Session.ViewState.Terrain.StampTrack(-96f, -480f, 0f, 2f, 3f);
            _main.Session.ViewState.Terrain.StampTrack(96f, -480f, 0f, 2f, 3f);
            _main.Session.ViewState.Terrain.StampTrack(288f, -480f, 0f, 2f, 3f);
            _main.Terrain.Sync(_main.Session.ViewState.Terrain);
            Check(_main.Terrain.DirtyRebakes == rebakesTrackBefore + 4,
                $"Expected Sync#1 to throttle 5 passive tracks to 4 rebakes, got {_main.Terrain.DirtyRebakes - rebakesTrackBefore}");
            Check(_main.Terrain.CountPendingDirtyVisualTiles(_main.Session.ViewState.Terrain) == 1,
                "Expected 1 pending dirty track tile remaining after Sync#1");
            _main.Terrain.Sync(_main.Session.ViewState.Terrain);
            Check(_main.Terrain.DirtyRebakes == rebakesTrackBefore + 5,
                $"Expected Sync#2 to bake remaining 5th passive track tile without _rebakeCursor skip, got {_main.Terrain.DirtyRebakes - rebakesTrackBefore}");
            Check(_main.Terrain.CountPendingDirtyVisualTiles(_main.Session.ViewState.Terrain) == 0,
                "Expected 0 pending dirty tiles after all passive track tiles baked");
        }

        _main.SetPhysicsProcess(true);

        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut36c", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut36cRespawnDropAndOfflinePauseAsync(isHeadless);
            return;
        }
        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut37h2", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut37h2RedropAndResetAsync();
            await VerifyCut24a2DestructionBudgetAndShelterFilterAsync(_main.Session.ViewState);
            return;
        }
        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut37z", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyHudAndShadersAsync(isHeadless);
            await VerifyCut16aInputAndControlsOverlayAsync(isHeadless);
            await VerifyMaxLoadPaladinGarageAsync();
            await VerifyCut16bWeaponGroupsHudAsync(isHeadless);
            await VerifyCut16cTargetingHudAsync(isHeadless);
            await VerifyCut7bModularOrdnanceAsync();
            await VerifyCut12b3bThermalHudAndLockoutAsync(isHeadless);
            await VerifyCut30DragDropAndJettisonAsync(isHeadless);
            await VerifyCut36cRespawnDropAndOfflinePauseAsync(isHeadless);
            return;
        }
        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut38b", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut38bDeathRecapHudAsync();
            return;
        }
        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut38c", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut38cHnFrontDoorAsync();
            return;
        }
        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut64b", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut64bCuratedPropDestructionAsync(isHeadless);
            return;
        }
        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut65", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut65MenuTransitionsAsync();
            return;
        }
        if (string.Equals(System.Environment.GetEnvironmentVariable("RTD_SMOKE_ONLY"), "cut68b", StringComparison.OrdinalIgnoreCase))
        {
            await VerifyCut68bAftershockAssembliesAsync(isHeadless);
            return;
        }

        await VerifyHudAndShadersAsync(isHeadless);
        await VerifyCut16aInputAndControlsOverlayAsync(isHeadless);
        await VerifyCut3bVehiclesAndMechanismsAsync();
        await MaybeCapturePreviewAsync(isHeadless);
        await VerifyMaxLoadPaladinGarageAsync();
        await VerifyCut16bWeaponGroupsHudAsync(isHeadless);
        await VerifyCut16cTargetingHudAsync(isHeadless);
        await VerifyCut16dSettingsRadarAndDropsAsync(isHeadless);
        await VerifySionMapAsync();
        await VerifyCut64bCuratedPropDestructionAsync(isHeadless);
        await VerifyOrbitalDropSequenceAsync(isHeadless);
        await VerifyCut7bModularOrdnanceAsync();
        VerifyForwardPlusAtmosphere();
        await VerifyGpuSparksRenderAsync(isHeadless);
        await VerifyCut15aVolumetricMixwellAndGaborAsync(isHeadless);
        await VerifyCut15bSmolderMboitShadowsAsync(isHeadless);
        await VerifyCut32cVfxTemporalStabilityAsync(isHeadless);
        await VerifyCut13f3b2GpuGroundCoverAsync(isHeadless);
        await VerifyCut15cKillShotCamAsync(isHeadless);
        await VerifyCut17aWeatherAndShadersAsync(isHeadless);
        await VerifyCut19b2FloodlightsAsync(isHeadless);
        await VerifyCut27CameraDroneSwarmAsync(isHeadless);
        await VerifyCut17bCloudsPrecipAudioAsync(isHeadless);
        await VerifyCut12b3aLootEconomyAndRepairHudAsync(isHeadless);
        await VerifyCut38bDeathRecapHudAsync();
        await VerifyCut38cHnFrontDoorAsync();
        await VerifyCut12b3bThermalHudAndLockoutAsync(isHeadless);
        await VerifyCut24b2MultiMeshBulkUploadAsync(isHeadless);
        await VerifyCut28aCosmeticsAsync(isHeadless);
        await VerifyCut30DragDropAndJettisonAsync(isHeadless);
        await VerifyCut36cRespawnDropAndOfflinePauseAsync(isHeadless);
        await VerifyCut37h2RedropAndResetAsync();
        await VerifyCut65MenuTransitionsAsync();
    }

    private async Task VerifyHudAndShadersAsync(bool isHeadless)
    {
        var invShader = _main.Hud.Schematic.ShaderMaterial.Shader;
        Check(invShader is not null && !string.IsNullOrWhiteSpace(invShader.Code),
            "inventory_grid.gdshader failed to load");
        Check(_main.Hud.HbCanvas is not null, "Expected Hud.HbCanvas to be initialized");

        // Warm up HUD HbGpuCanvas and verify steady-state Sync allocates zero managed bytes
        _main.Hud.Sync(_main.Session);
        _main.Hud.Sync(_main.Session);
        _main.Hud.Sync(_main.Session);
        Check(_main.Hud.HbCanvas!.LastQuadCount > 50,
            $"Expected Hud.HbCanvas.LastQuadCount > 50 after Sync, got {_main.Hud.HbCanvas.LastQuadCount}");
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            _main.Hud.Sync(_main.Session);
        }
        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        long gcDelta = gcAfter - gcBefore;
        GD.Print($"SMOKE INFO: Steady-state Hud.Sync x16 managed allocs={gcDelta} B");
        Check(gcDelta == 0, $"Expected 0 B managed allocations across steady-state Hud.Sync x16, got {gcDelta} B");

        // Pack a real Ironclad chassis with mounted modules, thermal gradient, stripped cell, and active hit-pulse
        var testGrid = new ChassisGrid(Catalog.Ironclad);
        Check(testGrid.TryMount(Catalog.Recoilless, "hp.weapon.main"), "Expected Recoilless to mount on hp.weapon.main");
        Check(testGrid.TryMount(Catalog.Mg762, "hp.weapon.coax"), "Expected Mg762 to mount on hp.weapon.coax");
        Check(testGrid.TryMount(Catalog.TurboCore, "hp.engine.rear"), "Expected TurboCore to mount on hp.engine.rear");
        Check(testGrid.TryMount(Catalog.CopperRad, "hp.radiator.l"), "Expected CopperRad to mount on hp.radiator.l");
        Check(testGrid.TryMount(Catalog.WeldedPlate, "hp.armor.front"), "Expected WeldedPlate to mount on hp.armor.front");
        testGrid.InjectHardpointHeat("hp.engine.rear", 1800f);
        testGrid.InjectHardpointHeat("hp.weapon.main", 900f);
        testGrid.StepHeat(0.25f);
        testGrid.Armor[0, 0] = 0f; // stripped armor cell

        var schematic = _main.Hud.Schematic;
        schematic.SetGrid(testGrid);
        schematic.TriggerHitPulse(1, 1, 1f);

        // Hit-testing verification: center of cell (1, 1) must map to (1, 1) and hardpoint "hp.weapon.main"
        schematic.ComputeCellLayout(out float cellSize, out Vector2 origin);
        Check(cellSize > 10f, $"Expected InventoryGridControl cellSize > 10px, got {cellSize:F2}");
        Vector2 probePos = origin + new Vector2(1.5f * cellSize, 1.5f * cellSize);
        bool hitCell = schematic.TryGetCellAt(probePos, out var mappedCell);
        Check(hitCell && mappedCell == new Vector2I(1, 1),
            $"Expected TryGetCellAt to map center of (1,1) to (1,1), got hit={hitCell} cell={mappedCell}");
        var mappedHp = schematic.GetHardpointAt(1, 1);
        Check(mappedHp is { Id: "hp.weapon.main" },
            $"Expected GetHardpointAt(1,1) to return hp.weapon.main, got {mappedHp?.Id ?? "null"}");

        // Regression check (Finding 3): same-dimension SwapChassis updates _hardpointLookup and clears hover state
        schematic._GuiInput(new InputEventMouseMotion { Position = probePos });
        Check(schematic.HoveredCell == new Vector2I(1, 1) && schematic.HoveredHardpoint is { Id: "hp.weapon.main" },
            $"Expected hover on (1,1)/hp.weapon.main before SwapChassis, got cell={schematic.HoveredCell} hp={schematic.HoveredHardpoint?.Id ?? "null"}");

        bool hoverResetEmitted = false;
        void OnSwapHoverChanged(Vector2I? cell, HardpointSpec? hp)
        {
            if (cell is null && hp is null)
            {
                hoverResetEmitted = true;
            }
        }
        schematic.HoverChanged += OnSwapHoverChanged;
        var altTankSpec = Catalog.Ironclad with
        {
            Id = "ironclad_alt",
            Hardpoints = new[]
            {
                new HardpointSpec("wpn_swapped", HardpointKind.Weapon, 1, 1, 2, 2, 18f)
            }
        };
        testGrid.SwapChassis(altTankSpec);
        schematic.SetGrid(testGrid);
        schematic.HoverChanged -= OnSwapHoverChanged;

        Check(schematic.GetHardpointAt(1, 1) is { Id: "wpn_swapped" },
            $"Expected GetHardpointAt(1,1) to update to wpn_swapped after same-dimension SwapChassis, got {schematic.GetHardpointAt(1, 1)?.Id ?? "null"}");
        Check(schematic.GetHardpointAt(0, 1) is null,
            $"Expected old hardpoint hp.weapon.coax at (0,1) to clear after SwapChassis, got {schematic.GetHardpointAt(0, 1)?.Id ?? "null"}");
        Check(schematic.HoveredCell is null && schematic.HoveredHardpoint is null && hoverResetEmitted,
            $"Expected SwapChassis to clear hover and emit HoverChanged(null, null), cell={schematic.HoveredCell} emitted={hoverResetEmitted}");

        // Re-seed Ironclad grid for GPU tests below
        testGrid = new ChassisGrid(Catalog.Ironclad);
        Check(testGrid.TryMount(Catalog.Recoilless, "hp.weapon.main"), "Expected Recoilless to remount on hp.weapon.main");
        Check(testGrid.TryMount(Catalog.Mg762, "hp.weapon.coax"), "Expected Mg762 to remount on hp.weapon.coax");
        Check(testGrid.TryMount(Catalog.TurboCore, "hp.engine.rear"), "Expected TurboCore to remount on hp.engine.rear");
        Check(testGrid.TryMount(Catalog.CopperRad, "hp.radiator.l"), "Expected CopperRad to remount on hp.radiator.l");
        Check(testGrid.TryMount(Catalog.WeldedPlate, "hp.armor.front"), "Expected WeldedPlate to remount on hp.armor.front");
        testGrid.InjectHardpointHeat("hp.engine.rear", 1800f);
        testGrid.InjectHardpointHeat("hp.weapon.main", 900f);
        testGrid.StepHeat(0.25f);
        testGrid.Armor[0, 0] = 0f;

        // Restore live player grid to HUD and verify layout has no overlaps or clipping
        _main.Hud.Sync(_main.Session);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on HUD live sync, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Vector2 vpSize = GetViewport().GetVisibleRect().Size;
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Compact HUD panels overlapped or clipped at {vpSize}");
        _main.Hud.ToggleGarage();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Garage HUD panels overlapped or clipped at {vpSize}");
        _main.Hud.ToggleGarage();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _main.Hud.ToggleNetworkPanel();
        _main.Hud.Sync(_main.Session);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics for F9 Network panel, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"F9 Network HUD panel overlapped or clipped at {vpSize}");
        _main.Hud.ToggleNetworkPanel();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        if (isHeadless)
        {
            return;
        }

        // GPU verification on Forward+ Vulkan: render isolated InventoryGridControl (ambient vs live bilinear heat)
        var gridVp = new SubViewport
        {
            Size = new Vector2I(240, 240),
            TransparentBg = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        var vpGrid = new InventoryGridControl
        {
            Size = new Vector2(240f, 240f),
            CustomMinimumSize = new Vector2(240f, 240f)
        };
        gridVp.AddChild(vpGrid);
        AddChild(gridVp);

        var coolGrid = new ChassisGrid(Catalog.Ironclad);
        coolGrid.TryMount(Catalog.Recoilless, "hp.weapon.main");
        coolGrid.TryMount(Catalog.Mg762, "hp.weapon.coax");
        coolGrid.TryMount(Catalog.TurboCore, "hp.engine.rear");
        coolGrid.TryMount(Catalog.CopperRad, "hp.radiator.l");
        coolGrid.TryMount(Catalog.WeldedPlate, "hp.armor.front");
        coolGrid.Armor[0, 0] = 0f;

        vpGrid.SetGrid(coolGrid);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var coolImg = gridVp.GetTexture().GetImage();
        int coolOpaque = CountNonZeroAlphaPixels(coolImg, 0.08f);
        GD.Print($"SMOKE INFO: InventoryGrid GPU cool opaque pixels={coolOpaque}");
        Check(coolOpaque > 4000, $"Expected > 4000 rendered pixels from InventoryGrid shader, got {coolOpaque}");

        vpGrid.SetGrid(testGrid);
        vpGrid.TriggerHitPulse(1, 1, 1f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var hotImg = gridVp.GetTexture().GetImage();
        int hotOpaque = CountNonZeroAlphaPixels(hotImg, 0.08f);
        int heatDiff = CountDifferentPixels(coolImg, hotImg, 0.05f);
        GD.Print($"SMOKE INFO: InventoryGrid GPU hot opaque={hotOpaque}, diff vs cool={heatDiff}");
        Check(hotOpaque > 4000, $"Expected > 4000 rendered pixels from heated InventoryGrid shader, got {hotOpaque}");
        Check(heatDiff > 400, $"Expected always-active temp_tex + hit pulse to visibly change > 400 pixels, got {heatDiff}");

        // Finding 2 GPU check: overheated (350C..550C+) must obey blend_premul_alpha (out_rgb <= out_a)
        testGrid.InjectHardpointHeat("hp.engine.rear", 45000f);
        testGrid.InjectHardpointHeat("hp.weapon.main", 25000f);
        testGrid.StepHeat(0.05f);
        float hotTemp = testGrid.Temperature[1, 3];
        Check(hotTemp >= 350f, $"Expected overheated cell >= 350C for premul test, got {hotTemp:F1}C");
        vpGrid.SetGrid(testGrid);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var overheatImg = gridVp.GetTexture().GetImage();
        int premulViolations = CountPremulViolations(overheatImg, 0.01f);
        GD.Print($"SMOKE INFO: InventoryGrid GPU overheat ({hotTemp:F1}C) premul violations={premulViolations}");
        Check(premulViolations == 0, $"Expected 0 blend_premul_alpha violations (max(RGB) > A + 0.01) on overheated grid, got {premulViolations}");

        // Finding 1 GPU check: asymmetric heated Raptor chassis must leave 0 lit pixels in inactive cell holes
        var raptorGrid = new ChassisGrid(Catalog.Raptor);
        Check(raptorGrid.TryMount(Catalog.CopperRad, "hp.radiator.sh_l"), "Expected CopperRad on Raptor hp.radiator.sh_l");
        Check(raptorGrid.TryMount(Catalog.CopperRad, "hp.radiator.sh_r"), "Expected CopperRad on Raptor hp.radiator.sh_r");
        Check(raptorGrid.TryMount(Catalog.Autocannon, "hp.weapon.arm_l"), "Expected Autocannon on Raptor hp.weapon.arm_l");
        Check(raptorGrid.TryMount(Catalog.TurboCore, "hp.engine.chest"), "Expected TurboCore on Raptor hp.engine.chest");
        Check(raptorGrid.TryMount(Catalog.Autocannon, "hp.weapon.arm_r"), "Expected Autocannon on Raptor hp.weapon.arm_r");
        raptorGrid.InjectHardpointHeat("hp.engine.chest", 1800f);
        raptorGrid.StepHeat(0.25f);

        vpGrid.SetGrid(raptorGrid);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var raptorImg = gridVp.GetTexture().GetImage();
        int raptorHoleScanned = 0;
        int raptorHoleLit = 0;
        int rw = raptorImg.GetWidth();
        int rh = raptorImg.GetHeight();
        for (int py = 0; py < rh; py++)
        {
            for (int px = 0; px < rw; px++)
            {
                if (vpGrid.TryGetCellAt(new Vector2(px + 0.5f, py + 0.5f), out var cell) && !Catalog.Raptor.IsActive(cell.X, cell.Y))
                {
                    raptorHoleScanned++;
                    Color c = raptorImg.GetPixel(px, py);
                    if (MathF.Max(MathF.Max(c.R, c.G), MathF.Max(c.B, c.A)) > 0.001f)
                    {
                        raptorHoleLit++;
                    }
                }
            }
        }
        GD.Print($"SMOKE INFO: Asymmetric Raptor hole lit pixels={raptorHoleLit} (scanned {raptorHoleScanned} hole px)");
        Check(raptorHoleScanned > 1000, $"Expected > 1000 inactive hole pixels scanned on Raptor, got {raptorHoleScanned}");
        Check(raptorHoleLit == 0, $"Expected 0 lit/opaque pixels in inactive Raptor cell holes, got {raptorHoleLit}");

        // Cut 14b GPU check: HbGpuCanvas overlay re-emits on temp-only change & compatibility highlights update when Cargo[0] swaps at unchanged index 0
        {
            raptorGrid.Cargo.Clear();
            Check(raptorGrid.TryAddCargo(Catalog.Autocannon), "Expected Autocannon in Raptor Cargo[0]");
            vpGrid.SetGrid(raptorGrid, selectedCargoIndex: 0);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            int emitCountBeforeTemp = vpGrid.OverlayEmitCount;
            string? tagBeforeTemp = vpGrid.GetLastEmittedLabel("hp.engine.chest");
            var cargoImgWeapon = gridVp.GetTexture().GetImage();

            // Temp-only change (no armor hit, no mount change)
            raptorGrid.InjectHardpointHeat("hp.engine.chest", 4200f);
            raptorGrid.StepHeat(0.1f);
            vpGrid.SetGrid(raptorGrid, selectedCargoIndex: 0);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            int emitCountAfterTemp = vpGrid.OverlayEmitCount;
            string? tagAfterTemp = vpGrid.GetLastEmittedLabel("hp.engine.chest");
            Check(emitCountAfterTemp > emitCountBeforeTemp,
                $"Expected InventoryGridControl HbGpu overlay to re-emit on temp-only change ({emitCountBeforeTemp} -> {emitCountAfterTemp})");
            Check(!string.Equals(tagBeforeTemp, tagAfterTemp, StringComparison.Ordinal),
                $"Expected engine temp label text to update on temp-only change ('{tagBeforeTemp}' -> '{tagAfterTemp}')");

            // Cargo[0] replacement at unchanged selectedCargoIndex == 0 (Weapon -> Radiator)
            raptorGrid.Cargo[0] = Catalog.CopperRad;
            vpGrid.SetGrid(raptorGrid, selectedCargoIndex: 0);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var cargoImgRad = gridVp.GetTexture().GetImage();
            int cargoDiff = CountDifferentPixels(cargoImgWeapon, cargoImgRad, 0.05f);
            GD.Print($"SMOKE INFO: InventoryGrid Cargo[0] swap diff pixels={cargoDiff}, label '{tagBeforeTemp}'->'{tagAfterTemp}'");
            Check(cargoDiff > 50,
                $"Expected Cargo[0] replacement at unchanged index 0 to update compatibility highlight pixels (>50), got {cargoDiff}");
            Check(vpGrid.StandaloneCanvas is { LastDrawCallCount: 1 },
                $"Expected standalone InventoryGridControl HbGpuCanvas to render in 1 draw call, got {vpGrid.StandaloneCanvas?.LastDrawCallCount ?? -1}");
        }

        gridVp.QueueFree();

        // Cut 14b Vulkan single-draw-call verification on live Hud.HbCanvas
        _main.Hud.Sync(_main.Session);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var hudHb = _main.Hud.HbCanvas;
        Check(hudHb.LastDrawCallCount == 1, $"Expected Hud.HbCanvas LastDrawCallCount == 1, got {hudHb.LastDrawCallCount}");
        Check(hudHb.TryReadbackRgba8(out byte[] hudRgba, out int hudW, out int hudH),
            "Expected Hud.HbCanvas.TryReadbackRgba8 to succeed on Vulkan");
        int hudNonZero = 0;
        int hudPremulViol = 0;
        for (int i = 0; i + 3 < hudRgba.Length; i += 4)
        {
            byte r = hudRgba[i], g = hudRgba[i + 1], b = hudRgba[i + 2], a = hudRgba[i + 3];
            if (a > 0) hudNonZero++;
            if (r > a || g > a || b > a) hudPremulViol++;
        }
        GD.Print($"SMOKE INFO: Hud.HbCanvas Vulkan {hudW}x{hudH} quads={hudHb.LastQuadCount}, drawCalls={hudHb.LastDrawCallCount}, nonZeroPx={hudNonZero}, premulViol={hudPremulViol}");
        Check(hudNonZero > 4000, $"Expected > 4000 rendered pixels in Hud.HbCanvas, got {hudNonZero}");
        Check(hudPremulViol == 0, $"Expected 0 premul violations in Hud.HbCanvas, got {hudPremulViol}");
    }

    private async Task VerifyCut16aInputAndControlsOverlayAsync(bool isHeadless)
    {
        var overlay = _main.SettingsOverlay;
        Check(overlay.ActiveCategory == SettingsOverlay.SettingsCategory.Game,
            $"Expected SettingsOverlay initial category Game, got {overlay.ActiveCategory}");
        overlay.SetSettingsVisible(true);
        overlay.SelectCategory(SettingsOverlay.SettingsCategory.Controls);

        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var pane = overlay.ControlsPane;
        Check(pane is not null, "Expected SettingsOverlay.ControlsPane to be mounted");
        if (pane is not null)
        {
            Check(pane.ActivePlacedLabelCount == InputActionCatalog.All.Count,
                $"Expected all {InputActionCatalog.All.Count} actions placed on ANSI-104 diagram, got {pane.ActivePlacedLabelCount}");
            Check(pane.UnassignedActionCount == 0,
                $"Expected 0 unassigned actions at default launch, got {pane.UnassignedActionCount}");
            Check(!pane.HasAnyLabelOverlap(), "Expected zero overlapping callout labels in ControlsInputPane");
            Check(pane.DiagramSize.X >= 700f && pane.DiagramSize.Y >= 240f,
                $"Expected ControlsInputPane diagram >= 700x240, got {pane.DiagramSize}");
        }

        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on SettingsOverlay Controls, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Vector2 vpSize = GetViewport().GetVisibleRect().Size;
        Rect2 panelRect = overlay.PanelRect;
        Check(panelRect.Position.X >= 0f && panelRect.Position.Y >= 0f
            && panelRect.End.X <= vpSize.X + 0.5f && panelRect.End.Y <= vpSize.Y + 0.5f,
            $"Expected SettingsOverlay Controls panel {panelRect} to fit within viewport {vpSize}");

        // Verify mouse-button capture consumes matching MouseUp without swallowing the very next diagram click
        if (pane is not null &&
            _main.ThingUi.TryGetLastEmbedRect(SettingsSurfaceBuilder.ControlsDiagramSlotKind, SettingsSurfaceBuilder.ControlsDiagramSlotId, out Rect2 controlsEmbedRect))
        {
            Check(pane.TryGetPlacedActionScreenCenter(InputActionId.Interact, controlsEmbedRect, out Vector2 interactCenter),
                "Expected placed Interact callout center inside Controls diagram embed rect");

            var lmbDownInteract = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = interactCenter };
            var lmbUpInteract = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = interactCenter };
            Check(!overlay.TryHandleOverlayInput(lmbDownInteract),
                "Expected non-listening LMB press not to be consumed by HandleOverlayInput");
            Check(pane.HandleDiagramPointerInput(lmbDownInteract, controlsEmbedRect),
                "Expected diagram LMB press on Interact to start diagram press");
            Check(!overlay.TryHandleOverlayInput(lmbUpInteract),
                "Expected initial diagram click LMB release not to be consumed by HandleOverlayInput");
            Check(pane.HandleDiagramPointerInput(lmbUpInteract, controlsEmbedRect),
                "Expected diagram LMB release on Interact to enter capture mode");
            Check(pane.IsListeningForCapture,
                "Expected ControlsInputPane to enter capture after clicking Interact label");

            Vector2 offBtnPos = new Vector2(10f, 10f);
            var captureLmbDown = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = offBtnPos };
            var captureLmbUp = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = offBtnPos };
            Check(overlay.TryHandleOverlayInput(captureLmbDown),
                "Expected LMB press during capture to be consumed by HandleOverlayInput");
            Check(!pane.IsListeningForCapture,
                "Expected LMB capture to finish on MouseDown and clear IsListeningForCapture");
            Check(overlay.TryHandleOverlayInput(captureLmbUp),
                "Expected matching LMB release right after CompleteCapture to be consumed by HandleOverlayInput");

            Check(pane.TryGetPlacedActionScreenCenter(InputActionId.ToggleGarage, controlsEmbedRect, out Vector2 garageCenter),
                "Expected placed ToggleGarage callout center inside Controls diagram embed rect after capture");
            var lmbDownNext = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = garageCenter };
            var lmbUpNext = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = garageCenter };
            Check(!overlay.TryHandleOverlayInput(lmbDownNext),
                "Expected 1st post-capture LMB press not to be swallowed by HandleOverlayInput");
            Check(pane.HandleDiagramPointerInput(lmbDownNext, controlsEmbedRect),
                "Expected 1st post-capture LMB press on ToggleGarage to start diagram press");
            Check(!overlay.TryHandleOverlayInput(lmbUpNext),
                "Expected 1st post-capture LMB release not to be swallowed by HandleOverlayInput");
            Check(pane.HandleDiagramPointerInput(lmbUpNext, controlsEmbedRect),
                "Expected 1st post-capture LMB release on ToggleGarage to enter capture");
            Check(pane.IsListeningForCapture,
                "Expected 1st diagram click immediately after LMB capture to enter capture cleanly");

            Check(overlay.TryHandleOverlayInput(new InputEventKey { Keycode = Key.Escape, Pressed = true }),
                "Expected Escape to cancel Controls capture cleanly");
            Check(!pane.IsListeningForCapture, "Expected Escape to clear IsListeningForCapture");
            pane.ResetDefaultsWithStatus();
        }

        if (!isHeadless)
        {
            string? controlsShotPath = null;
            foreach (string arg in OS.GetCmdlineUserArgs())
            {
                const string prefix = "--capture-controls=";
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    controlsShotPath = arg[prefix.Length..];
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(controlsShotPath))
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                var img = GetViewport().GetTexture().GetImage();
                var err = img.SavePng(controlsShotPath);
                GD.Print($"SMOKE INFO: Saved Controls overlay screenshot ({img.GetWidth()}x{img.GetHeight()}) to {controlsShotPath} (err={err})");
                Check(err == Error.Ok, $"Failed to save Controls screenshot to {controlsShotPath}: {err}");
            }
        }

        // Programmatic rebind must update Hud.UpdateHintCache dynamically and preserve 0 B steady-state GC
        bool rebound = _main.InputBindings.TryRebind(
            InputActionId.Interact,
            InputBindings.SlotPrimary,
            InputBindingCode.FromKey(CanonicalKey.F),
            out _,
            persist: false);
        Check(rebound, "Expected programmatic rebind of Interact -> F to succeed");

        _main.Hud.Sync(_main.Session);
        string joinedAfter = _main.BuildPauseControlsSummary();
        Check(joinedAfter.Contains("F Bolt", StringComparison.Ordinal),
            $"Expected Pause controls summary to update to 'F Bolt' after rebind, got '{joinedAfter}'");

        // Warm up once, then verify 16x Sync allocates 0 B
        _main.Hud.Sync(_main.Session);
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            _main.Hud.Sync(_main.Session);
        }
        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        Check(gcDelta == 0, $"Expected 0 B steady-state Hud.Sync x16 after rebind, got {gcDelta} B");

        // Reset defaults and confirm controls summary restores E Bolt
        pane?.ResetDefaultsWithStatus();
        _main.Hud.Sync(_main.Session);
        string joinedReset = _main.BuildPauseControlsSummary();
        Check(joinedReset.Contains("E Bolt", StringComparison.Ordinal),
            $"Expected Pause controls summary to restore 'E Bolt' after reset, got '{joinedReset}'");

        overlay.SelectCategory(SettingsOverlay.SettingsCategory.Game);
        overlay.SetSettingsVisible(false);
    }

    private async Task MaybeCapturePreviewAsync(bool isHeadless)
    {
        if (isHeadless) return;

        string? previewPath = null;
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            const string prefix = "--capture-preview=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                previewPath = arg[prefix.Length..];
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(previewPath))
        {
            return;
        }

        if (!_main.Hud.GarageExpanded)
        {
            _main.Hud.ToggleGarage();
        }

        // Seed realistic combat telemetry so the preview clearly showcases armor stripping, hit-flash, cargo rack, and thermal heat
        var player = _main.Session.ViewState.Contenders[0];
        var grid = player.Grid;
        grid.TryAddCargo(Catalog.TouringPlasma);
        grid.TryAddCargo(Catalog.GoldRadiator);
        grid.InjectHardpointHeat("hp.engine.rear", 1100f);
        grid.InjectHardpointHeat("hp.weapon.roof", 750f);
        grid.StepHeat(0.15f);
        grid.Armor[0, 0] = 0f;

        // Place two nearby rival contenders cleanly in the desert ahead of the player so the preview shows multiple Brokkr GLBs grounded on terrain
        float fwdX = MathF.Sin(_main.CameraYaw);
        float fwdZ = MathF.Cos(_main.CameraYaw);
        float rightX = -fwdZ;
        float rightZ = fwdX;
        if (_main.Session is LocalArenaSession localPreview && localPreview.Inner.State.Contenders.Count > 2)
        {
            var r1 = localPreview.Inner.State.Contenders[1];
            if (r1.Alive)
            {
                localPreview.Inner.SetContenderPose(r1.Id, player.X + fwdX * 19f - rightX * 5.5f, player.Z + fwdZ * 19f - rightZ * 5.5f, _main.CameraYaw + MathF.PI * 0.82f);
            }
            var r2 = localPreview.Inner.State.Contenders[2];
            if (r2.Alive)
            {
                localPreview.Inner.SetContenderPose(r2.Id, player.X + fwdX * 26f + rightX * 8.5f, player.Z + fwdZ * 26f + rightZ * 8.5f, _main.CameraYaw - MathF.PI * 0.72f);
            }
        }

        _main.Arena.Sync(_main.Session, 1.5f, 1f / 60f);
        _main.Hud.Sync(_main.Session);
        _main.Hud.Schematic.TriggerHitPulse(1, 0, 0.9f);

        if (_main.Arena.GetContenderVisual(player.Id) is { } pVis)
        {
            Vector3 vehFwd = pVis.Root.GlobalTransform.Basis.Z.Normalized();
            if (pVis.GetMountedGearNode("hp.weapon.roof") is { } roofGun)
            {
                Vector3 gunFwd = roofGun.GlobalTransform.Basis.Z.Normalized();
                GD.Print($"SMOKE INFO: Preview Jackal yaw={player.Yaw:F3} vehFwd={vehFwd} roofGunFwd={gunFwd} dot={vehFwd.Dot(gunFwd):F3}");
            }
        }

        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var frameImg = GetViewport().GetTexture().GetImage();
        var err = frameImg.SavePng(previewPath);
        GD.Print($"SMOKE INFO: Saved preview screenshot ({frameImg.GetWidth()}x{frameImg.GetHeight()}) to {previewPath} (err={err})");
        Check(err == Error.Ok, $"Failed to save preview screenshot to {previewPath}: {err}");
    }

    private async Task VerifyCut3bVehiclesAndMechanismsAsync()
    {
        var cache = _main.Arena.AssetCache;
        cache.PreloadAll();

        Check(cache.Vehicles.Count == 15, $"Expected 15 cached vehicle GLBs, got {cache.Vehicles.Count}");
        Check(cache.Gear.Count == 6, $"Expected 6 cached gear GLBs, got {cache.Gear.Count}");

        // 1. All 15 vehicles bind 100% of hardpoint AnchorIds and attach/unmount gear cleanly
        foreach (var spec in Catalog.AllChassis)
        {
            var pkg = Catalog.TryGetPackage(spec.Id);
            Check(pkg is not null, $"Missing VehiclePackage for '{spec.Id}'");
            if (pkg is null) continue;

            var vis = VehicleVisualInstance.Create(cache, spec.Id, VehicleVisualRole.Player);
            Check(CountMeshInstances(vis.Root) == 0,
                $"Expected zero MeshInstance3D children on MultiMesh rig '{spec.Id}', got {CountMeshInstances(vis.Root)}");
            Check(vis.BoundHardpointCount == spec.Hardpoints.Length,
                $"Expected {spec.Hardpoints.Length} bound hardpoints on '{spec.Id}', got {vis.BoundHardpointCount}");
            Check(vis.Joints.Count == pkg.Joints.Count,
                $"Expected {pkg.Joints.Count} bound joints on '{spec.Id}', got {vis.Joints.Count}");
            Check(MathF.Abs(vis.Template.MinY) < 0.05f,
                $"Expected grounded GLB MinY ~ 0 on '{spec.Id}', got {vis.Template.MinY:F4}");

            var grid = Catalog.CreateWithDefaultLoadout(spec);
            vis.SyncMountedGear(grid);
            int mountedMeshes = 0;
            foreach (var m in grid.Mounted)
            {
                var gNode = vis.GetMountedGearNode(m.HardpointId);
                if (gNode is not null)
                {
                    mountedMeshes++;
                    if (m.Spec.Kind == HardpointKind.Weapon)
                    {
                        (string frontPart, string rearPart) = m.Spec.Id switch
                        {
                            "mg_762" or "pd_flak" => ("barrel_inner", "receiver"),
                            "autocannon" or "flak" => ("muzzle_brake_L", "gun_housing"),
                            "recoilless" => ("sight_tube", "breech_band"),
                            _ => ("condenser_ring_2", "ivory_cowl")
                        };
                        bool hasCentroids = vis.TryGetMountedWeaponCentroidsInModel(
                            m.HardpointId, frontPart, rearPart, out Vector3 frontC, out Vector3 rearC);
                        Check(hasCentroids,
                            $"Missing weapon submeshes '{frontPart}'/'{rearPart}' on '{spec.Id}.{m.HardpointId}' ({m.Spec.Id})");
                        if (hasCentroids)
                        {
                            Vector3 muzzleDir = (frontC - rearC).Normalized();
                            if (m.Spec.Id == "recoilless")
                            {
                                GD.Print($"SMOKE INFO: recoilless {spec.Id}.{m.HardpointId} sight_tube={frontC} breech={rearC} dir={muzzleDir}");
                                Check(frontC.Z > rearC.Z + 0.20f,
                                    $"Expected recoilless sight_tube (+Z) ahead of breech_band on '{spec.Id}.{m.HardpointId}', got sight={frontC}, breech={rearC}");
                            }
                            Check(muzzleDir.Z > 0.75f,
                                $"Expected weapon '{m.Spec.Id}' on '{spec.Id}.{m.HardpointId}' mesh geometry to point forward (+Z), got dir={muzzleDir}");
                        }
                    }
                }
            }
            Check(mountedMeshes == grid.Mounted.Count && mountedMeshes > 0,
                $"Expected all {grid.Mounted.Count} default modules on '{spec.Id}' to attach visible gear meshes, got {mountedMeshes}");

            // Unmount first module and confirm gear node is removed cleanly
            if (grid.Mounted.Count > 0)
            {
                string removedHp = grid.Mounted[0].HardpointId;
                grid.Mounted.RemoveAt(0);
                vis.SyncMountedGear(grid);
                Check(vis.GetMountedGearNode(removedHp) is null,
                    $"Expected gear node on '{spec.Id}.{removedHp}' to be removed after unmount");
            }

            vis.Root.QueueFree();
        }

        // 2. Rig animator produces real non-zero transforms (> 0.001 rad) with zero NaNs across all mobility archetypes
        VerifyRigMotion(cache, "jackal", "joint.wheel_fl",
            new VehicleRigDriveInput(new Vector3(0f, 0f, 14f), 0f, 0f, 0f, -1f, 1f, 0f, 1f, 1f / 60f),
            minRotRad: 0.001f);
        VerifyRigMotion(cache, "hornet", "joint.rotor_l",
            new VehicleRigDriveInput(new Vector3(0f, 0f, 10f), 0f, 0f, 0f, 0f, 1f, 1f, 1f, 1f / 60f),
            minRotRad: 0.001f);
        VerifyRigMotion(cache, "anvil", "joint.turret_yaw",
            new VehicleRigDriveInput(Vector3.Zero, 0f, 0.85f, 0f, 0f, 0f, 0f, 1f, 1f / 60f),
            minRotRad: 0.001f);
        VerifyRigMotion(cache, "manticore", "joint.tail_yaw",
            new VehicleRigDriveInput(new Vector3(0f, 0f, 6f), 0f, 0.70f, 18f, 0f, 0.8f, 0f, 1f, 1f / 60f),
            minRotRad: 0.001f);

        // Cut 31 D3: verify manticore.joint.tail_elev articulates hp.weapon.tail recoilless across pitch sweep without NaN
        {
            var mVis = VehicleVisualInstance.Create(cache, "manticore", VehicleVisualRole.Player);
            var mGrid = Catalog.CreateWithDefaultLoadout(Catalog.Manticore);
            mVis.SyncMountedGear(mGrid);
            var tailGear = mVis.GetMountedGearNode("hp.weapon.tail");
            Check(tailGear is not null, "Expected manticore hp.weapon.tail recoilless gear node to mount");
            if (tailGear is not null)
            {
                var inputLow = new VehicleRigDriveInput(Vector3.Zero, 0f, 0f, -20f, 0f, 0f, 0f, 1f, 1f / 60f);
                for (int s = 0; s < 25; s++)
                {
                    VehicleRigAnimator.Update(mVis, in inputLow, Basis.Identity);
                }
                bool okLow = mVis.TryGetMountedWeaponMuzzleWorld("hp.weapon.tail", out Vector3 muzzleLow);

                var inputHigh = new VehicleRigDriveInput(Vector3.Zero, 0f, 0f, +25f, 0f, 0f, 0f, 1f, 1f / 60f);
                for (int s = 0; s < 25; s++)
                {
                    VehicleRigAnimator.Update(mVis, in inputHigh, Basis.Identity);
                }
                bool okHigh = mVis.TryGetMountedWeaponMuzzleWorld("hp.weapon.tail", out Vector3 muzzleHigh);

                Check(okLow && okHigh, "Expected TryGetMountedWeaponMuzzleWorld(hp.weapon.tail) to succeed across tail pitch sweep");
                Check(float.IsFinite(muzzleLow.X) && float.IsFinite(muzzleLow.Y) && float.IsFinite(muzzleLow.Z),
                    $"Expected finite manticore tail muzzle at low pitch, got {muzzleLow}");
                Check(float.IsFinite(muzzleHigh.X) && float.IsFinite(muzzleHigh.Y) && float.IsFinite(muzzleHigh.Z),
                    $"Expected finite manticore tail muzzle at high pitch, got {muzzleHigh}");
                Check(muzzleHigh.Y > 4.5f && MathF.Abs(muzzleHigh.Y - muzzleLow.Y) > 0.10f,
                    $"Expected manticore hp.weapon.tail muzzle to sit >4.5m high and articulate with tail pitch (lowY={muzzleLow.Y:F2}, highY={muzzleHigh.Y:F2})");
            }
            mVis.Root.QueueFree();
        }

        // Breaker: verify oleo strut slide + scissor torque links + recess ram aiming driven by Newtonian GRF load
        {
            var breakerVis = VehicleVisualInstance.Create(cache, "breaker", VehicleVisualRole.Player);
            Node3D? oleo = breakerVis.GetNamedNode("LegL.Oleo");
            Node3D? scissorUp = breakerVis.GetNamedNode("LegL.TorqueUp");
            Node3D? ram0 = breakerVis.GetNamedNode("LegL.RecessRam0");
            Check(oleo is not null && scissorUp is not null && ram0 is not null,
                "Expected Breaker LegL.Oleo, LegL.TorqueUp, and LegL.RecessRam0 nodes to resolve");
            if (oleo is not null && scissorUp is not null && ram0 is not null)
            {
                Transform3D oleo0 = oleo.Transform;
                Transform3D sc0 = scissorUp.Transform;
                Transform3D ramRest = ram0.Transform;
                Node3D? footL = breakerVis.GetNamedNode("LegL.Foot");
                if (footL is not null)
                {
                    footL.Transform = new Transform3D(new Basis(Vector3.Right, 0.28f) * footL.Transform.Basis, footL.Transform.Origin);
                }
                for (int s = 0; s < 10; s++) VehicleRigAnimator.StepBreakerLinkages(breakerVis, leftLoadG: 1.85f, rightLoadG: 0.25f, dt: 1f / 60f);
                for (int s = 0; s < 10; s++) VehicleRigAnimator.StepBreakerLinkages(breakerVis, leftLoadG: 0.25f, rightLoadG: 1.85f, dt: 1f / 60f);

                float oleoDelta = (oleo.Transform.Origin - oleo0.Origin).Length();
                float scDelta = sc0.Basis.GetRotationQuaternion().AngleTo(scissorUp.Transform.Basis.GetRotationQuaternion());
                float ramDelta = ramRest.Basis.GetRotationQuaternion().AngleTo(ram0.Transform.Basis.GetRotationQuaternion());
                GD.Print($"SMOKE INFO: Breaker mech deltas oleo={oleoDelta:F4}m scissor={scDelta:F4}rad ram={ramDelta:F4}rad");
                Check(oleoDelta > 0.0005f && !HasNaN(oleo.Transform), $"Expected Breaker LegL.Oleo motion > 0.0005m, got {oleoDelta:F5}");
                Check(scDelta > 0.001f && !HasNaN(scissorUp.Transform), $"Expected Breaker LegL.TorqueUp scissor rotation > 0.001rad, got {scDelta:F5}");
                Check(ramDelta > 0.001f && !HasNaN(ram0.Transform), $"Expected Breaker LegL.RecessRam0 aim rotation > 0.001rad, got {ramDelta:F5}");
            }
            breakerVis.Root.QueueFree();
        }

        // 3. Part-by-cell armor detachment + hardpoint gear shear into DebrisSystem
        {
            var debris = new DebrisSystem { Name = "SmokeDebrisTest" };
            AddChild(debris);
            var anvilGrid = Catalog.CreateWithDefaultLoadout(Catalog.Anvil);
            var anvilVis = VehicleVisualInstance.Create(cache, "anvil", VehicleVisualRole.Player);
            AddChild(anvilVis.Root);
            anvilVis.SyncMountedGear(anvilGrid);
            anvilVis.SyncDamageAndHeat(anvilGrid, debris, Vector3.Zero);
            Check(debris.ActiveCount == 0, $"Expected 0 debris before armor strip, got {debris.ActiveCount}");

            // Pick a cell that has detachable armor/shroud plates
            int targetCx = -1, targetCy = -1;
            for (int cy = 0; cy < anvilGrid.Spec.Height && targetCx < 0; cy++)
            {
                for (int cx = 0; cx < anvilGrid.Spec.Width; cx++)
                {
                    if (anvilVis.CountDetachablePartsForCell(cx, cy) > 0)
                    {
                        targetCx = cx;
                        targetCy = cy;
                        break;
                    }
                }
            }
            Check(targetCx >= 0, "Expected Anvil to have >= 1 cell with detachable armor/shroud parts");

            // Strip that armor cell AND strip weapon hardpoint hp.weapon.siege_l
            if (targetCx >= 0)
            {
                anvilGrid.Armor[targetCx, targetCy] = 0f;
            }
            var siegeHp = anvilGrid.FindHardpoint("hp.weapon.siege_l")!;
            for (int dy = 0; dy < siegeHp.Height; dy++)
            {
                for (int dx = 0; dx < siegeHp.Width; dx++)
                {
                    anvilGrid.Armor[siegeHp.X + dx, siegeHp.Y + dy] = 0f;
                }
            }

            anvilVis.SyncDamageAndHeat(anvilGrid, debris, new Vector3(2f, 0f, 4f));
            Check(debris.ActiveCount >= 2,
                $"Expected >= 2 debris pieces (armor plate + sheared weapon gear), got {debris.ActiveCount}");
            Check(anvilVis.GetMountedGearNode("hp.weapon.siege_l") is null,
                "Expected hp.weapon.siege_l gear to shear off when hardpoint becomes non-operational");

            if (debris.TryGetPiecePosition(0, out Vector3 p0))
            {
                for (int s = 0; s < 25; s++)
                {
                    debris.Step(1f / 60f, _main.Session.ViewState.Terrain);
                }
                debris.TryGetPiecePosition(0, out Vector3 p1);
                float moved = p1.DistanceTo(p0);
                Check(moved > 0.1f && p1.IsFinite(),
                    $"Expected debris piece to travel/fall > 0.1m under blast + gravity, got {moved:F3}m");
            }

            anvilVis.Root.QueueFree();
            debris.QueueFree();
        }

        // 4. Full Paladin hull + gear strip detaches every merged cell armor chunk + mounted gear under 256 cap
        {
            var debris = new DebrisSystem { Name = "SmokePaladinDebrisTest" };
            AddChild(debris);
            var palGrid = Catalog.CreateWithDefaultLoadout(Catalog.Paladin);
            var palVis = VehicleVisualInstance.Create(cache, "paladin", VehicleVisualRole.Player);
            AddChild(palVis.Root);
            palVis.SyncMountedGear(palGrid);

            int activeCellCount = 0;
            int expectedCellChunks = 0;
            for (int cy = 0; cy < palGrid.Spec.Height; cy++)
            {
                for (int cx = 0; cx < palGrid.Spec.Width; cx++)
                {
                    if (palGrid.Spec.IsActive(cx, cy))
                    {
                        activeCellCount++;
                        expectedCellChunks += palVis.CountDetachablePartsForCell(cx, cy);
                    }
                    palGrid.Armor[cx, cy] = 0f;
                }
            }
            int expectedTotal = expectedCellChunks + palGrid.Mounted.Count;
            palVis.SyncDamageAndHeat(palGrid, debris, new Vector3(1f, 0f, 3f));
            GD.Print($"SMOKE INFO: Full Paladin strip debris.ActiveCount={debris.ActiveCount} (activeCells={activeCellCount}, cellChunks={expectedCellChunks}, mounted={palGrid.Mounted.Count})");
            Check(debris.ActiveCount >= activeCellCount && debris.ActiveCount == expectedTotal && debris.ActiveCount <= 256,
                $"Expected full Paladin strip to detach {expectedTotal} (>= {activeCellCount} active cells) pieces under 256 cap, got {debris.ActiveCount}");
            palVis.Root.QueueFree();
            debris.QueueFree();
        }

        // 5. All 15 ChassisDrop salvage wrecks ground within 0.05m of terrain & PickedUp frees drops cleanly
        {
            var drops = _main.Session.ViewState.GroundDrops;
            int baseCount = drops.Count;
            _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f);
            int trackedBefore = _main.Arena.ActiveDropVisualCount;

            int nextId = 90000;
            var added = new List<GroundDrop>(Catalog.AllChassis.Count);
            float maxGroundErr = 0f;
            for (int i = 0; i < Catalog.AllChassis.Count; i++)
            {
                var spec = Catalog.AllChassis[i];
                float dx = -80f + i * 11f;
                float dz = -40f;
                var d = new GroundDrop(nextId++, dx, dz, spec, null);
                drops.Add(d);
                added.Add(d);
            }

            _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f);
            Check(_main.Arena.ActiveDropVisualCount == trackedBefore + added.Count,
                $"Expected {trackedBefore + added.Count} tracked drop visuals, got {_main.Arena.ActiveDropVisualCount}");

            for (int i = 0; i < added.Count; i++)
            {
                var d = added[i];
                bool hasDrop = _main.Arena.TryGetChassisDropVisual(d.Id, out var dropVis, out _);
                Check(hasDrop && dropVis is not null, $"Missing ChassisDrop visual for Drop_{d.Id} ('{d.Chassis!.Id}')");
                if (hasDrop && dropVis is not null)
                {
                    dropVis.SetLodState(useStaticLod: false, castShadows: false);
                    float minWorldY = dropVis.ComputeMinVertexY();
                    float terrainY = _main.Session.ViewState.Terrain.SampleHeight(d.X, d.Z);
                    float err = MathF.Abs(minWorldY - terrainY);
                    if (err > maxGroundErr) maxGroundErr = err;
                    Check(err <= 0.05f,
                        $"ChassisDrop '{d.Chassis!.Id}' buried/floating: minWorldY={minWorldY:F4}m terrainY={terrainY:F4}m err={err:F4}m");
                }
            }
            GD.Print($"SMOKE INFO: ChassisDrop max ground err={maxGroundErr:F4}m across {added.Count} chassis");

            // Also verify far LOD (SingleSurfaceLodFarMesh) ChassisDrop grounding stays <= 0.05m across all 15 chassis
            float maxFarGroundErr = 0f;
            for (int i = 0; i < added.Count; i++)
            {
                var d = added[i];
                if (_main.Arena.TryGetChassisDropVisual(d.Id, out var dropVis, out _) && dropVis is not null)
                {
                    dropVis.SetLodState(useStaticLod: true, castShadows: false);
                    float minFarWorldY = dropVis.ComputeMinVertexY();
                    float terrainY = _main.Session.ViewState.Terrain.SampleHeight(d.X, d.Z);
                    float err = MathF.Abs(minFarWorldY - terrainY);
                    if (err > maxFarGroundErr) maxFarGroundErr = err;
                    Check(err <= 0.05f,
                        $"Far LOD ChassisDrop '{d.Chassis!.Id}' buried/floating: minFarWorldY={minFarWorldY:F4}m terrainY={terrainY:F4}m err={err:F4}m");
                }
            }
            GD.Print($"SMOKE INFO: Far LOD ChassisDrop max ground err={maxFarGroundErr:F4}m across {added.Count} chassis");

            for (int i = 0; i < added.Count; i++)
            {
                added[i].PickedUp = true;
            }
            _main.Arena.Sync(_main.Session, 1.1f, 1f / 60f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(_main.Arena.ActiveDropVisualCount == trackedBefore,
                $"Expected picked-up drops removed from _dropVisuals ({trackedBefore}), got {_main.Arena.ActiveDropVisualCount}");

            drops.RemoveRange(baseCount, added.Count);
        }

        // 6. All 7 walkers (including Kestrel) walk through IClientArenaSession (LocalArenaSession) + Hybrid B FK snapshot cleanly
        {
            using var localWalk = new LocalArenaSession(seed: 42, mapKind: ArenaMapKind.Desert);
            IClientArenaSession walkIface = localWalk;
            var walkSession = localWalk.Inner;
            for (int cIdx = 1; cIdx < walkSession.State.Contenders.Count; cIdx++)
            {
                walkSession.SetContenderPose(cIdx, 450f + cIdx * 18f, 450f);
            }

            var walkerChecks = new (string Id, string FootNode, string PelvisNode)[]
            {
                ("raptor", "FootL", "Pelvis"),
                ("spectre", "LegL.Ankle", "Pelvis"),
                ("manticore", "FootFL", "Hull"),
                ("bastion", "Ankle.fl", "Trunk"),
                ("breaker", "LegL.Foot", "Pelvis"),
                ("paladin", "LegL.Ankle", "Pelvis"),
                ("kestrel", "LegL.Foot", "Pelvis"),
            };

            foreach (var (wId, footNodeName, pelvisNodeName) in walkerChecks)
            {
                var wSpec = Catalog.ChassisById[wId];
                walkSession.SetContenderPose(0, 0f, 0f, 0f);
                if (walkIface.LocalContender.Grid.Spec.Id != wId)
                {
                    walkIface.ViewState.SpawnChassisDrop(0f, 0f, wSpec);
                    Check(walkSession.TrySwapNearbyChassis(0), $"Failed to swap walkSession player to '{wId}'");
                }

                var vis = VehicleVisualInstance.Create(
                    cache,
                    wId,
                    VehicleVisualRole.Player,
                    visualScale: 1f,
                    targetHalfHeight: wSpec.HalfHeight);
                float worstRelMinY = float.PositiveInfinity;
                float minFootZ = float.PositiveInfinity, maxFootZ = float.NegativeInfinity;
                float minFootX = float.PositiveInfinity, maxFootX = float.NegativeInfinity;
                Node3D? footNode = vis.GetNamedNode(footNodeName);
                Node3D? pelvisNode = vis.GetNamedNode(pelvisNodeName);
                Check(footNode is not null && pelvisNode is not null,
                    $"Missing FK nodes '{footNodeName}'/'{pelvisNodeName}' on walker '{wId}'");

                var player = walkIface.LocalContender;
                for (int step = 0; step < 60; step++)
                {
                    walkIface.SubmitLocalInput(new PlayerInput(
                        Throttle: 1f,
                        Steer: 0f,
                        AimWorldX: player.X,
                        AimWorldZ: player.Z + 50f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false), isPhysicsTick: true);

                    bool hasSnap = walkIface.TrySampleInterpolatedWalkerPose(true, player.Id, 1f, out var walkerSnap);
                    Check(hasSnap, $"Missing WalkerVisualSnapshot for '{wId}' at step {step}");
                    if (!hasSnap) break;

                    var (interpPos, interpRot, interpVel) = walkIface.GetInterpolatedContenderPose(player.Id, 1f);
                    var q = new Quaternion(interpRot.X, interpRot.Y, interpRot.Z, interpRot.W);
                    vis.Root.Transform = new Transform3D(new Basis(q), new Vector3(interpPos.X, interpPos.Y, interpPos.Z));
                    VehicleRigAnimator.Update(
                        vis,
                        player,
                        new Vector3(interpVel.X, interpVel.Y, interpVel.Z),
                        vis.Root.Basis,
                        1f / 60f,
                        in walkerSnap);

                    float curMinWorldY = vis.ComputeMinVertexY(relativeToModelRoot: false);
                    Check(!float.IsNaN(curMinWorldY), $"NaN vertex Y on walker '{wId}' step {step}");

                    if (footNode is not null && pelvisNode is not null)
                    {
                        Vector3 fPos = TransformPointToAncestor(footNode, pelvisNode, Vector3.Zero);
                        if (fPos.Z < minFootZ) minFootZ = fPos.Z;
                        if (fPos.Z > maxFootZ) maxFootZ = fPos.Z;
                        if (fPos.X < minFootX) minFootX = fPos.X;
                        if (fPos.X > maxFootX) maxFootX = fPos.X;

                        Vector3 fInModel = TransformPointToAncestor(footNode, vis.ModelRoot, Vector3.Zero);
                        Vector3 fWorld = vis.Root.Transform * (vis.ModelRoot.Transform * fInModel);
                        float groundUnderFoot = walkIface.ViewState.Terrain.SampleHeight(fWorld.X, fWorld.Z);
                        float relMinY = curMinWorldY - groundUnderFoot;
                        if (relMinY < worstRelMinY) worstRelMinY = relMinY;
                    }
                }

                float zSpan = footNode is not null ? maxFootZ - minFootZ : 0f;
                float xSpan = footNode is not null ? maxFootX - minFootX : 0f;
                GD.Print($"SMOKE INFO: HybridB Walker {wId} minWorldFootRelY={worstRelMinY:F4}m zSpan={zSpan:F3}m xSpan={xSpan:F3}m");
                Check(worstRelMinY >= -0.25f,
                    $"Walker '{wId}' plunged below terrain: minRelY={worstRelMinY:F4}m");
                if (footNode is not null)
                {
                    Check(zSpan > 0.12f,
                        $"Expected walker '{wId}' foot '{footNodeName}' to stride along Z > 0.12m through Hybrid B FK, got {zSpan:F3}m");
                }
                vis.Root.QueueFree();
            }
        }

        // 7. VehicleRigAnimator.Update with dt == 0 is a strict no-op unless snap == true
        {
            var anvilVis = VehicleVisualInstance.Create(cache, "anvil", VehicleVisualRole.Player);
            var driveInp = new VehicleRigDriveInput(
                new Vector3(0f, 0f, 6f), 0f, 0.2f, 5f, 0.2f, 0.5f, 0f, 1f, 1f / 60f);
            for (int s = 0; s < 10; s++)
            {
                VehicleRigAnimator.Update(anvilVis, in driveInp, Basis.Identity);
            }

            var beforeTransforms = new Dictionary<string, Transform3D>();
            foreach (var (jid, j) in anvilVis.Joints)
            {
                beforeTransforms[jid] = j.Node.Transform;
            }

            var zeroDtInp = new VehicleRigDriveInput(
                new Vector3(0f, 0f, 12f), 0f, 1.9f, 35f, -1f, 1f, 0f, 1f, 0f);
            VehicleRigAnimator.Update(anvilVis, in zeroDtInp, Basis.Identity);

            float maxDelta = 0f;
            foreach (var (jid, before) in beforeTransforms)
            {
                Transform3D after = anvilVis.Joints[jid].Node.Transform;
                float dOrigin = (after.Origin - before.Origin).Length();
                float dRot = before.Basis.GetRotationQuaternion().AngleTo(after.Basis.GetRotationQuaternion());
                maxDelta = MathF.Max(maxDelta, MathF.Max(dOrigin, dRot));
            }

            VehicleRigAnimator.Update(anvilVis, in zeroDtInp, Basis.Identity, snap: true);
            Transform3D snapped = anvilVis.Joints["joint.turret_yaw"].Node.Transform;
            float snapDelta = beforeTransforms["joint.turret_yaw"].Basis.GetRotationQuaternion()
                .AngleTo(snapped.Basis.GetRotationQuaternion());

            GD.Print($"SMOKE INFO: Rig dt=0 maxDelta={maxDelta:F6} snapDelta={snapDelta:F4}rad");
            Check(maxDelta < 1e-6f, $"Expected dt == 0 Update (snap=false) to be a strict no-op, got maxDelta={maxDelta:F6}");
            Check(snapDelta > 0.5f, $"Expected dt == 0 Update (snap=true) to snap turret cleanly, got snapDelta={snapDelta:F4}rad");
            anvilVis.Root.QueueFree();
        }

        // 8. Negative clutter check: zero unshaded spectator HaloMesh nodes, drop beacon discs/pillars, or BoundaryBerms;
        //    spectator body meshes remain visible and HUD target brackets track alive spectators cleanly.
        {
            _main.Arena.Sync(_main.Session, 1.5f, 1f / 60f);
            Check(_main.Arena.GetNodeOrNull("DropBeaconDiscs") is null, "Expected DropBeaconDiscs node to be deleted");
            Check(_main.Arena.GetNodeOrNull("ImperialDropPillars") is null, "Expected ImperialDropPillars node to be deleted");
            Check(_main.Arena.FindChild("BoundaryBerms", recursive: true, owned: false) is null, "Expected BoundaryBerms node to be deleted");
            bool sawPatron = false;
            foreach (var s in _main.Session.ViewState.Spectators.Spectators)
            {
                if (!s.Alive) continue;
                var vis = _main.Arena.GetSpectatorVisual(s.Id);
                Check(vis is not null && vis.Root.Visible, $"Missing visible spectator body mesh for spectator #{s.Id}");
                if (vis is not null)
                {
                    foreach (Node child in vis.Root.GetChildren())
                    {
                        if (child is MeshInstance3D mi && mi.Mesh is CylinderMesh)
                        {
                            Check(false, $"Found unshaded floating cylinder halo on spectator #{s.Id}: {mi.Name}");
                        }
                    }
                    if (s.Tier == SpectatorTier.Patron)
                    {
                        sawPatron = true;
                        GD.Print($"SMOKE INFO: Spectator #{s.Id} ({s.Tier}/{s.Grid.Spec.Id}) body visible without floating halo, mountedMaxY={vis.ComputeMountedMaxY():F3}m");
                    }
                }
            }
            Check(sawPatron, "Expected at least one alive Patron spectator in arena");
        }

        // 9. Finding 3: Stripped distant rig (180m) detaches debris immediately without popping armor back on at far LOD
        {
            var debris = new DebrisSystem { Name = "SmokeDistantStripTest" };
            AddChild(debris);
            var specGrid = Catalog.CreateWithDefaultLoadout(Catalog.Anvil);
            var specVis = VehicleVisualInstance.Create(cache, "anvil", VehicleVisualRole.SpectatorPatron);
            specVis.Root.Position = new Vector3(0f, 0f, 180f);
            AddChild(specVis.Root);
            specVis.SyncMountedGear(specGrid);
            specVis.SetLodState(useStaticLod: true, castShadows: false);
            Check(specVis.IsStaticLod && !specVis.ModelRoot.Visible,
                "Expected intact distant rig at 180m to start in static far LOD");

            int stripCx = -1, stripCy = -1;
            for (int cy = 0; cy < specGrid.Spec.Height && stripCx < 0; cy++)
            {
                for (int cx = 0; cx < specGrid.Spec.Width; cx++)
                {
                    if (specVis.CountDetachablePartsForCell(cx, cy) > 0)
                    {
                        stripCx = cx;
                        stripCy = cy;
                        break;
                    }
                }
            }
            Check(stripCx >= 0, "Expected Anvil distant rig to have detachable cell parts");
            if (stripCx >= 0)
            {
                specGrid.Armor[stripCx, stripCy] = 0f;
            }

            specVis.SyncDamageAndHeat(specGrid, debris, Vector3.Zero);
            specVis.SetLodState(useStaticLod: true, castShadows: false);
            Check(debris.ActiveCount >= 1,
                $"Expected distant stripped rig at 180m to detach debris immediately, got {debris.ActiveCount}");
            Check(specVis.HasAnyStrippedCell && !specVis.IsStaticLod && specVis.ModelRoot.Visible,
                "Expected distant stripped rig to keep ModelRoot visible without popping armor back on at far LOD");

            specVis.Root.QueueFree();
            debris.QueueFree();
        }

        // 9b. MovingDistantWalkerSpectatorStaysAnimatedAt140m (no WalkerVisualSnapshot -> procedural fallback, stays !IsStaticLod)
        {
            var budget = GraphicsSettings.GetWorldLodBudget(TerrainQuality.High);
            foreach (var (wId, footNodeName, pelvisNodeName) in new[]
                     {
                         ("breaker", "LegL.Foot", "Pelvis"),
                         ("paladin", "LegL.Ankle", "Pelvis"),
                         ("raptor", "FootL", "Pelvis"),
                         ("spectre", "LegL.Ankle", "Pelvis"),
                         ("kestrel", "LegL.Foot", "Pelvis"),
                         ("manticore", "FootFL", "Hull"),
                         ("bastion", "Ankle.fl", "Trunk"),
                     })
            {
                var wVis = VehicleVisualInstance.Create(cache, wId, VehicleVisualRole.SpectatorPatron);
                wVis.Root.Position = new Vector3(0f, 0f, 140f);
                AddChild(wVis.Root);

                Vector3 moveVel = new Vector3(0f, 0f, 12f);
                bool useStaticLod = ArenaRenderer.ShouldUseStaticLod(
                    budget,
                    wVis,
                    isWalker: true,
                    speedSq: moveVel.LengthSquared(),
                    distSq: 140f * 140f,
                    isLocal: false);
                Check(!useStaticLod, $"Expected moving walker '{wId}' at 140m to stay !IsStaticLod");
                wVis.SetLodState(useStaticLod, castShadows: false);
                Check(!wVis.IsStaticLod && wVis.ModelRoot.Visible,
                    $"Expected moving walker '{wId}' at 140m to keep ModelRoot.Visible");

                Node3D? footNode = wVis.GetNamedNode(footNodeName);
                Node3D? pelvisNode = wVis.GetNamedNode(pelvisNodeName);
                Check(footNode is not null && pelvisNode is not null,
                    $"Missing procedural walker nodes '{footNodeName}'/'{pelvisNodeName}' on '{wId}'");

                float minFootZ = float.PositiveInfinity;
                float maxFootZ = float.NegativeInfinity;
                float minFootX = float.PositiveInfinity;
                float maxFootX = float.NegativeInfinity;
                for (int frame = 0; frame < 45; frame++)
                {
                    var rigInp = new VehicleRigDriveInput(
                        Velocity: moveVel,
                        Yaw: 0f,
                        AimYawWorld: 0f,
                        AimPitchDeg: 0f,
                        SteerCmd: 0f,
                        ThrottleCmd: 0.6f,
                        VerticalThrottleCmd: 0f,
                        EngineThermalPerf: 1f,
                        DeltaTime: 1f / 60f,
                        IsGrounded: true);
                    VehicleRigAnimator.Update(wVis, in rigInp, Basis.Identity);
                    if (footNode is not null && pelvisNode is not null)
                    {
                        Vector3 fp = TransformPointToAncestor(footNode, pelvisNode, Vector3.Zero);
                        if (fp.Z < minFootZ) minFootZ = fp.Z;
                        if (fp.Z > maxFootZ) maxFootZ = fp.Z;
                        if (fp.X < minFootX) minFootX = fp.X;
                        if (fp.X > maxFootX) maxFootX = fp.X;
                    }
                }

                float spanXZ = MathF.Max(maxFootZ - minFootZ, maxFootX - minFootX);
                GD.Print($"SMOKE INFO: MovingDistantWalkerSpectatorStaysAnimatedAt140m {wId} strideSpanXZ={spanXZ:F3}m");
                Check(spanXZ > 0.10f,
                    $"Expected distant moving '{wId}' at 140m without snapshot to animate procedural stride > 0.10m, got {spanXZ:F3}m");

                wVis.Root.QueueFree();
            }

            // Verify lateral stride sign (moving right -X swings lifted foot toward -X) & in-place pivot turn animation
            {
                var latVis = VehicleVisualInstance.Create(cache, "kestrel", VehicleVisualRole.SpectatorPatron);
                latVis.Root.Position = new Vector3(0f, 0f, 140f);
                AddChild(latVis.Root);
                Node3D? footL = latVis.GetNamedNode("LegL.Foot");
                Node3D? pelvis = latVis.GetNamedNode("Pelvis");
                Check(footL is not null && pelvis is not null, "Missing Kestrel nodes for lateral stride sign check");

                float prevX = 0f, prevY = 0f;
                int liftedRightSteps = 0;
                for (int frame = 0; frame < 60; frame++)
                {
                    var rigInp = new VehicleRigDriveInput(
                        Velocity: new Vector3(-12f, 0f, 0f),
                        Yaw: 0f,
                        AimYawWorld: 0f,
                        AimPitchDeg: 0f,
                        SteerCmd: 0f,
                        ThrottleCmd: 0f,
                        VerticalThrottleCmd: 0f,
                        EngineThermalPerf: 1f,
                        DeltaTime: 1f / 60f,
                        IsGrounded: true);
                    VehicleRigAnimator.Update(latVis, in rigInp, Basis.Identity);
                    if (footL is not null && pelvis is not null)
                    {
                        Vector3 fp = TransformPointToAncestor(footL, pelvis, Vector3.Zero);
                        if (frame > 4 && fp.Y > prevY && fp.X < prevX)
                        {
                            liftedRightSteps++;
                        }
                        prevX = fp.X;
                        prevY = fp.Y;
                    }
                }
                Check(liftedRightSteps >= 1,
                    $"Expected Kestrel procedural strafe-right (-X) to step lifted foot toward -X, got {liftedRightSteps} ticks");

                // In-place turn (v=0, SteerCmd=1.0f) should animate feet
                float minTurnZ = float.PositiveInfinity, maxTurnZ = float.NegativeInfinity;
                for (int frame = 0; frame < 45; frame++)
                {
                    var turnInp = new VehicleRigDriveInput(
                        Velocity: Vector3.Zero,
                        Yaw: 0f,
                        AimYawWorld: 0f,
                        AimPitchDeg: 0f,
                        SteerCmd: 1.0f,
                        ThrottleCmd: 0f,
                        VerticalThrottleCmd: 0f,
                        EngineThermalPerf: 1f,
                        DeltaTime: 1f / 60f,
                        IsGrounded: true);
                    VehicleRigAnimator.Update(latVis, in turnInp, Basis.Identity);
                    if (footL is not null && pelvis is not null)
                    {
                        Vector3 fp = TransformPointToAncestor(footL, pelvis, Vector3.Zero);
                        if (fp.Z < minTurnZ) minTurnZ = fp.Z;
                        if (fp.Z > maxTurnZ) maxTurnZ = fp.Z;
                    }
                }
                Check(maxTurnZ - minTurnZ > 0.05f,
                    $"Expected Kestrel procedural in-place turn (v=0, SteerCmd=1) to step foot, got spanZ={maxTurnZ - minTurnZ:F3}m");
                latVis.Root.QueueFree();
            }
        }

        // 10. MultiMeshPartPool & PomDecalPool sanity: live arena submits into MultiMeshPartPool and PomDecalPool stamps impacts cleanly
        {
            var localC = _main.Session.LocalContender;
            _main.Arena.PomDecals.StampTestDecal(
                new Vector3(localC.X + 2f, _main.Session.ViewState.Terrain.SampleHeight(localC.X + 2f, localC.Z) + 0.03f, localC.Z),
                Vector3.Up, 1.2f, tileIndex: 11, heat: 0f);
            _main.Arena.Sync(_main.Session, 1.6f, 1f / 60f);
            Check(_main.Arena.PartPool.TotalSubmittedInstances > 0,
                $"Expected MultiMeshPartPool to submit active instances, got {_main.Arena.PartPool.TotalSubmittedInstances}");
            Check(_main.Arena.PomDecals.ActiveCount >= 1,
                $"Expected PomDecalPool to hold >= 1 active decal, got {_main.Arena.PomDecals.ActiveCount}");

            _main.Hud.PushTestHitArc(localC.X + 20f, localC.Z + 10f, WeaponVisualClass.Explosive);
            Check(_main.Hud.ActiveHitArcCount >= 1, "Expected Hud HbGpuCanvas to accept incoming hit arc");
        }

        // 11. Finding 1: Merged MultiMeshPartPool meshes preserve real non-white material albedos and intact COLOR_0.R AO
        {
            foreach (string vid in new[] { "paladin", "jackal" })
            {
                var tpl = cache.Vehicles[vid];
                var meshesToCheck = new List<ArrayMesh> { tpl.SingleSurfaceStaticMesh };
                for (int i = 0; i < tpl.StaticRigidParts.Count; i++) meshesToCheck.Add(tpl.StaticRigidParts[i].Mesh);
                for (int i = 0; i < tpl.DetachableRigidParts.Count; i++) meshesToCheck.Add(tpl.DetachableRigidParts[i].Mesh);

                float minAo = 1f;
                float maxAo = 0f;
                int whiteNeutralVerts = 0;
                int darkNeutralVerts = 0;
                int armorBandVerts = 0;
                int totalVerts = 0;

                for (int m = 0; m < meshesToCheck.Count; m++)
                {
                    ArrayMesh am = meshesToCheck[m];
                    for (int s = 0; s < am.GetSurfaceCount(); s++)
                    {
                        var arr = am.SurfaceGetArrays(s);
                        if (arr.Count <= (int)Mesh.ArrayType.Color ||
                            arr[(int)Mesh.ArrayType.Color].VariantType != Variant.Type.PackedColorArray ||
                            arr[(int)Mesh.ArrayType.TexUV].VariantType != Variant.Type.PackedVector2Array ||
                            arr[(int)Mesh.ArrayType.TexUV2].VariantType != Variant.Type.PackedVector2Array)
                        {
                            Check(false, $"Merged MultiMesh '{vid}' missing Color/UV/UV2 arrays");
                            continue;
                        }

                        Color[] cols = arr[(int)Mesh.ArrayType.Color].AsColorArray();
                        Vector2[] uv0 = arr[(int)Mesh.ArrayType.TexUV].AsVector2Array();
                        Vector2[] uv1 = arr[(int)Mesh.ArrayType.TexUV2].AsVector2Array();
                        for (int v = 0; v < cols.Length; v++)
                        {
                            totalVerts++;
                            float ao = cols[v].R;
                            if (ao < minAo) minAo = ao;
                            if (ao > maxAo) maxAo = ao;

                            int band = (int)MathF.Floor((uv1[v].Y + 0.5f) * 0.5f);
                            float r = uv0[v].X;
                            float g = uv0[v].Y;
                            float b = uv1[v].X;
                            if (band < 3)
                            {
                                if (r > 0.95f && g > 0.95f && b > 0.95f) whiteNeutralVerts++;
                                if (MathF.Max(r, MathF.Max(g, b)) < 0.15f) darkNeutralVerts++;
                            }
                            else if (band == 3)
                            {
                                armorBandVerts++;
                            }
                        }
                    }
                }

                GD.Print($"SMOKE INFO: MechPaint '{vid}' verts={totalVerts} COLOR_0.R=[{minAo:F4}, {maxAo:F4}] whiteNeutral={whiteNeutralVerts} darkNeutral={darkNeutralVerts} armorBand={armorBandVerts}");
                Check(totalVerts > 0 && minAo >= 0.03f && maxAo > 0.90f,
                    $"Expected '{vid}' COLOR_0.R AO intact (min >= 0.03, max > 0.90), got [{minAo:F4}, {maxAo:F4}]");
                Check(whiteNeutralVerts == 0,
                    $"Expected zero white-washed band 0..2 vertices on '{vid}', got {whiteNeutralVerts}");
                Check(darkNeutralVerts > 0 && armorBandVerts > 0,
                    $"Expected both dark non-white rubber/gunmetal ({darkNeutralVerts}) and olive armor ({armorBandVerts}) vertices on '{vid}'");
            }
            Check(VehicleVisualInstance.PerfMaterialDupCount == 0,
                $"Expected zero StandardMaterial3D duplicates, got {VehicleVisualInstance.PerfMaterialDupCount}");
        }

        // 12. Cut 5d-2 + Cut 10b: Unified SimEvent -> GpuSparksSystem + VolumetricEmitterPool idempotency + OmniLight3D[2] cap + global rtd_flow_field + CameraJuice + Hud X-flash
        {
            var particles = _main.Arena.Particles;
            var volumetrics = _main.Arena.Volumetrics;
            var gpuSparks = _main.Arena.GpuSparks;
            particles.ClearAll();
            volumetrics.ClearAll();
            gpuSparks.ClearAll();

            // Verify Cut 10b structural subtraction & GPUParticles3D / global shader param wiring
            Check(!FileAccess.FileExists("res://particle_billboard.gdshader"),
                "Expected obsolete particle_billboard.gdshader to be deleted");
            int particleMmiCount = 0;
            foreach (Node ch in particles.GetChildren())
            {
                if (ch is MultiMeshInstance3D) particleMmiCount++;
            }
            Check(particleMmiCount == 0,
                $"Expected zero MultiMeshInstance3D nodes inside collapsed ParticlePool, found {particleMmiCount}");
            Check(gpuSparks.ParticlesNode.Amount == GpuSparksSystem.Capacity && gpuSparks.ParticlesNode.AmountRatio == 0.0f,
                $"Expected GpuSparksSystem Amount={GpuSparksSystem.Capacity} AmountRatio=0.0f, got {gpuSparks.ParticlesNode.Amount} ratio={gpuSparks.ParticlesNode.AmountRatio}");

            Check(AtmosphereSystem.AreFlowGlobalsRegistered,
                "Expected global rtd_flow_* shader parameters registered in AtmosphereSystem");

            int beforeSparks = gpuSparks.TotalEmittedCount;
            int beforeVol = volumetrics.ActiveEmitterCount;
            int beforeImp = volumetrics.ActiveImpulseCount;

            int tracerId = _main.Session.ViewState.AllocateTracerId();
            var localC = _main.Session.LocalContender;
            Vector3 pPos = new(localC.X, localC.Y, localC.Z);
            var shotEvent = new ShotFiredEvent
            {
                TracerId = tracerId,
                IsSpectatorShooter = false,
                ShooterId = _main.Session.LocalContenderId,
                StartX = pPos.X,
                StartY = pPos.Y + 1f,
                StartZ = pPos.Z,
                EndX = pPos.X + 20f,
                EndY = pPos.Y + 1f,
                EndZ = pPos.Z,
                ColorRgba = 0xFFEEDDAAu,
                Ttl = 0.03f,
                WeaponClass = (byte)WeaponVisualClass.Explosive,
                WeaponId = "recoilless"
            };

            var simBatch = new List<ISimEvent> { shotEvent };
            var emptyFootsteps = new List<FootstepPulse>();
            _main.Arena.ConsumeEvents(_main.Session, simBatch, emptyFootsteps, 0f, _main.SampleCurrentMapGroundTint);
            int afterSparks = gpuSparks.TotalEmittedCount;
            int afterVol = volumetrics.ActiveEmitterCount;
            int afterImp = volumetrics.ActiveImpulseCount;
            Check(afterSparks >= beforeSparks + 1 && afterVol >= beforeVol + 1 && afterImp >= beforeImp + 1,
                $"Expected recoilless ShotFiredEvent #{tracerId} to emit GPU muzzle flash/sparks (+{afterSparks - beforeSparks}), volumetric breech puff (+{afterVol - beforeVol}), and flow impulse (+{afterImp - beforeImp})");

            // Re-consume with dt=0: idempotent TracerId dedupe must NOT double-emit
            _main.Arena.ConsumeEvents(_main.Session, simBatch, emptyFootsteps, 0f, _main.SampleCurrentMapGroundTint);
            _main.Arena.ConsumeEvents(_main.Session, simBatch, emptyFootsteps, 0f, _main.SampleCurrentMapGroundTint);
            Check(gpuSparks.TotalEmittedCount == afterSparks && volumetrics.ActiveEmitterCount == afterVol && volumetrics.ActiveImpulseCount == afterImp,
                $"Expected duplicate ShotFiredEvent #{tracerId} across dt=0 frames to spawn once, got sparks {afterSparks}->{gpuSparks.TotalEmittedCount}, vol {afterVol}->{volumetrics.ActiveEmitterCount}");

            // OmniLight3D[4] pool strictly capped at <= 4 active lights even under 12 simultaneous flashes
            particles.ClearAll();
            for (int f = 0; f < 12; f++)
            {
                particles.TriggerFlashLightForTest(
                    pPos + new Vector3(f * 2f, 1.5f, 0f),
                    new Color(1f, 0.7f, 0.3f),
                    3.0f,
                    12f,
                    0.15f,
                    priority: f);
            }
            particles.AdvanceAndCommit(0f);
            Check(particles.FlashLightPoolSize == 4 && particles.ActiveFlashLightCount <= 4 && particles.PeakFlashLightCount <= 4,
                $"Expected OmniLight3D pool capped at <= 4, got active={particles.ActiveFlashLightCount} peak={particles.PeakFlashLightCount}");

            // Far walker footstep pulse (>70m static LOD, <=110m) emits GPU dust motes + optional volumetric puff
            particles.ClearAll();
            volumetrics.ClearAll();
            gpuSparks.ClearAll();
            var farStep = new FootstepPulse(
                IsContender: true,
                EntityId: 99,
                LegIndex: 0,
                ChassisId: "bastion",
                MassKg: 4600f,
                LoadG: 1.25f,
                WorldPos: new System.Numerics.Vector3(pPos.X + 85f, pPos.Y, pPos.Z));
            _main.Arena.ConsumeEvents(_main.Session, Array.Empty<ISimEvent>(), new[] { farStep }, 0f, _main.SampleCurrentMapGroundTint);
            Check(gpuSparks.TotalEmittedCount >= 4 && volumetrics.ActiveEmitterCount >= 1,
                $"Expected far walker (85m > 70m static LOD) footstep to emit GPU dust motes ({gpuSparks.TotalEmittedCount}) + volumetric puff ({volumetrics.ActiveEmitterCount})");
            particles.ClearAll();
            volumetrics.ClearAll();
            gpuSparks.ClearAll();

            // CameraJuiceState zero-idle-jitter & ComputeCenterScreenAim invariance under trauma
            var juice = _main.CameraJuice;
            juice.Reset();
            Check(juice.IsIdle, "Expected CameraJuiceState idle after Reset");
            var (aimIdleX, aimIdleY, aimIdleZ) = _main.ProbeCenterScreenAim();
            juice.ConsumeEvents(simBatch, _main.Session.LocalContenderId, new System.Numerics.Vector3(pPos.X, pPos.Y, pPos.Z), _main.Session);
            juice.Update(0.016f, 0f, false);
            Check(!juice.IsIdle && juice.RecoilPitchRad > 0f, "Expected CameraJuiceState recoil after local recoilless shot");
            var (aimJuiceX, aimJuiceY, aimJuiceZ) = _main.ProbeCenterScreenAim();
            Check(MathF.Abs(aimIdleX - aimJuiceX) < 1e-4f && MathF.Abs(aimIdleY - aimJuiceY) < 1e-4f && MathF.Abs(aimIdleZ - aimJuiceZ) < 1e-4f,
                "Expected ComputeCenterScreenAim to remain strictly invariant during camera recoil/trauma");
            juice.Reset();

            // Hud reticle hit-marker X-flash + hud_vignette.gdshader falsification
            _main.Hud.ResetFeedback();
            Check(!_main.Hud.HasActiveHitMarker && !_main.Hud.IsVignetteVisible,
                "Expected HUD hit-marker & vignette inactive when cool and unhit");

            // Non-local shooter must produce ZERO reticle hit-marker flash
            var aiHit = new HitImpactEvent
            {
                EventId = 8801,
                ShooterId = _main.Session.LocalContenderId + 1,
                IsContenderShooter = true,
                TargetKind = (byte)HitTargetKind.Contender,
                TargetId = _main.Session.LocalContenderId + 2,
                ArmorDamage = 18f,
                CoreDamage = 0f,
                Killed = false
            };
            _main.Hud.ConsumeEvents(new ISimEvent[] { aiHit }, _main.Session.LocalContenderId, 1.0f, 0.2f);
            Check(!_main.Hud.HasActiveHitMarker, "Expected AI/other shooter hit NOT to trigger local reticle hit-marker");

            // Local shooter hitting Terrain / StaticCover / Airburst must produce ZERO reticle hit-marker flash
            var missTerrainHit = new HitImpactEvent
            {
                EventId = 8810,
                ShooterId = _main.Session.LocalContenderId,
                IsContenderShooter = true,
                TargetKind = (byte)HitTargetKind.Terrain,
                TargetId = -1,
                ArmorDamage = 0f,
                CoreDamage = 0f,
                Killed = false
            };
            var missCoverHit = new HitImpactEvent
            {
                EventId = 8811,
                ShooterId = _main.Session.LocalContenderId,
                IsContenderShooter = true,
                TargetKind = (byte)HitTargetKind.StaticCover,
                TargetId = 0,
                ArmorDamage = 0f,
                CoreDamage = 0f,
                Killed = false
            };
            var missAirburstHit = new HitImpactEvent
            {
                EventId = 8812,
                ShooterId = _main.Session.LocalContenderId,
                IsContenderShooter = true,
                TargetKind = (byte)HitTargetKind.StaticCover,
                TargetId = -1,
                IsAirburst = true,
                ArmorDamage = 0f,
                CoreDamage = 0f,
                Killed = false
            };
            _main.Hud.ConsumeEvents(new ISimEvent[] { missTerrainHit, missCoverHit, missAirburstHit }, _main.Session.LocalContenderId, 1.0f, 0.2f);
            Check(!_main.Hud.HasActiveHitMarker, "Expected Terrain/StaticCover/Airburst miss NOT to trigger local reticle hit-marker");

            // Local armor hit -> Armor X-flash
            var localArmorHit = new HitImpactEvent
            {
                EventId = 8802,
                ShooterId = _main.Session.LocalContenderId,
                IsContenderShooter = true,
                TargetKind = (byte)HitTargetKind.Contender,
                TargetId = _main.Session.LocalContenderId + 1,
                ArmorDamage = 22f,
                CoreDamage = 0f,
                Killed = false
            };
            _main.Hud.ConsumeEvents(new ISimEvent[] { localArmorHit }, _main.Session.LocalContenderId, 1.0f, 0.2f);
            Check(_main.Hud.HasActiveHitMarker && _main.Hud.ActiveHitMarkerKind == HitMarkerKind.Armor,
                $"Expected Armor hit-marker, got {_main.Hud.ActiveHitMarkerKind}");

            // Local core hit -> Core X-flash
            var localCoreHit = new HitImpactEvent
            {
                EventId = 8803,
                ShooterId = _main.Session.LocalContenderId,
                IsContenderShooter = true,
                TargetKind = (byte)HitTargetKind.Contender,
                TargetId = _main.Session.LocalContenderId + 1,
                ArmorDamage = 10f,
                CoreDamage = 14f,
                Killed = false
            };
            _main.Hud.ConsumeEvents(new ISimEvent[] { localCoreHit }, _main.Session.LocalContenderId, 1.0f, 0.2f);
            Check(_main.Hud.HasActiveHitMarker && _main.Hud.ActiveHitMarkerKind == HitMarkerKind.Core,
                $"Expected Core hit-marker, got {_main.Hud.ActiveHitMarkerKind}");

            // Local kill + overheat -> Kill double-X + vignette active
            var localKillHit = new HitImpactEvent
            {
                EventId = 8804,
                ShooterId = _main.Session.LocalContenderId,
                IsContenderShooter = true,
                TargetKind = (byte)HitTargetKind.Contender,
                TargetId = _main.Session.LocalContenderId + 1,
                ArmorDamage = 0f,
                CoreDamage = 35f,
                Killed = true
            };
            _main.Hud.ConsumeEvents(new ISimEvent[] { localKillHit }, _main.Session.LocalContenderId, 1.0f, 0.92f);
            Check(_main.Hud.HasActiveHitMarker && _main.Hud.ActiveHitMarkerKind == HitMarkerKind.Kill && _main.Hud.IsVignetteVisible,
                $"Expected Kill hit-marker & overheat vignette active, got kind={_main.Hud.ActiveHitMarkerKind} vig={_main.Hud.IsVignetteVisible}");
            _main.Hud.ResetFeedback();
        }

        // 13. Loopback IClientArenaSession check: ServerMatchHost + RemoteArenaSession join + snapshot sync
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, port: 0, seed: 42, mapKind: ArenaMapKind.Desert);
            using var remote = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "SmokeClient");
            IClientArenaSession remoteIface = remote;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var joinDeadline = DateTimeOffset.UtcNow.AddMilliseconds(3000);
            for (int t = 0; DateTimeOffset.UtcNow < joinDeadline && !remote.IsJoined; t++)
            {
                host.StepOnce(nowMs + t * 16);
                remoteIface.BeginRenderFrame(1.0 / 60.0, 1.0f);
                System.Threading.Thread.Sleep(2);
            }
            Check(remote.IsJoined && remoteIface.ConnectionStatus.Connected,
                $"Expected RemoteArenaSession loopback connect inside Smoke, label='{remoteIface.ConnectionStatus.StateLabel}'");
            for (int t = 0; t < 6; t++)
            {
                remoteIface.SubmitLocalInput(new PlayerInput(0.5f, 0f, 10f, 10f, false, false, false), isPhysicsTick: true);
                host.StepOnce(nowMs + 300 + t * 16);
                remoteIface.BeginRenderFrame(1.0 / 60.0, 1.0f);
            }
            Check(remote.LastSnapshotSeq > 0, $"Expected loopback RemoteArenaSession to receive snapshots, got seq={remote.LastSnapshotSeq}");
            Check(remoteIface.LocalContender.Alive, "Expected loopback RemoteArenaSession LocalContender alive");
        }

        // 14. Cut 5d-1: Headless AudioBank, voice-cap/priority/dedupe, and mass-scaled GRF footstep pitch falsification
        {
            var audio = _main.Audio;
            audio.EnsureInitialized();
            if (!Main.HasCmdlineFlag("--enable-audio"))
            {
                int masterBus = AudioServer.GetBusIndex("Master");
                Check(masterBus >= 0 && AudioServer.IsBusMute(masterBus),
                    $"Expected Master audio bus to be muted during automated Smoke run (masterBus={masterBus})");
            }
            Check(audio.Bank.HavenClipCount == 25, $"Expected 25 curated Haven clips in ProceduralAudioBank, got {audio.Bank.HavenClipCount}");
            Check(audio.Bank.ProceduralClipCount == RustToDust.Core.Audio.PcmSynth.CueRegistry.Count,
                $"Expected {RustToDust.Core.Audio.PcmSynth.CueRegistry.Count} procedural clips in ProceduralAudioBank, got {audio.Bank.ProceduralClipCount}");

            audio.ClearAll();
            audio.ResetStatsForTest();
            var localC = _main.Session.LocalContender;
            Vector3 listener = new(localC.X, localC.Y, localC.Z);

            var burstEvents = new List<ISimEvent>();
            // Local player shot first (priority 10)
            burstEvents.Add(new ShotFiredEvent
            {
                TracerId = 90001,
                IsSpectatorShooter = false,
                ShooterId = _main.Session.LocalContenderId,
                StartX = listener.X,
                StartY = listener.Y + 1f,
                StartZ = listener.Z,
                EndX = listener.X + 40f,
                EndY = listener.Y + 1f,
                EndZ = listener.Z,
                WeaponClass = (byte)WeaponVisualClass.KineticLight,
                WeaponId = "mg_762"
            });

            // 5-pellet flak salvo from contender 1 -> must dedupe to 1 audio voice
            for (int p = 0; p < 5; p++)
            {
                burstEvents.Add(new ShotFiredEvent
                {
                    TracerId = 90010 + p,
                    IsSpectatorShooter = false,
                    ShooterId = 1,
                    StartX = listener.X + 18f,
                    StartY = listener.Y + 1f,
                    StartZ = listener.Z,
                    EndX = listener.X,
                    EndY = listener.Y + 1f,
                    EndZ = listener.Z,
                    WeaponClass = (byte)WeaponVisualClass.Explosive,
                    WeaponId = "flak"
                });
            }

            // 30 simultaneous distant AI shots (>150m, <240m) trying to saturate all 19 one-shot voices
            for (int a = 2; a < 32; a++)
            {
                burstEvents.Add(new ShotFiredEvent
                {
                    TracerId = 90100 + a,
                    IsSpectatorShooter = false,
                    ShooterId = a,
                    StartX = listener.X + 175f,
                    StartY = listener.Y + 1f,
                    StartZ = listener.Z + (a % 5),
                    EndX = listener.X,
                    EndY = listener.Y + 1f,
                    EndZ = listener.Z,
                    WeaponClass = (byte)WeaponVisualClass.Autocannon,
                    WeaponId = "autocannon"
                });
            }

            // 1 event beyond MaxAudioDistance (260m) -> must be culled (0 voices)
            burstEvents.Add(new ShotFiredEvent
            {
                TracerId = 90999,
                IsSpectatorShooter = false,
                ShooterId = 99,
                StartX = listener.X + 320f,
                StartY = listener.Y + 1f,
                StartZ = listener.Z,
                EndX = listener.X,
                EndY = listener.Y + 1f,
                EndZ = listener.Z,
                WeaponClass = (byte)WeaponVisualClass.Explosive,
                WeaponId = "recoilless"
            });

            audio.ConsumeSimEvents(_main.Session, burstEvents, listener);
            Check(audio.Active3DVoiceCount <= ArenaAudioSystem.Total3DVoiceCount,
                $"Active 3D voices exceeded 24 cap: {audio.Active3DVoiceCount}");
            Check(audio.ActiveOneShotVoiceCount == ArenaAudioSystem.OneShotVoiceCount,
                $"Expected 19 saturated one-shot voices, got {audio.ActiveOneShotVoiceCount}");
            Check(audio.DedupedCount == 4,
                $"Expected 5-pellet flak salvo to dedupe 4 pellets, got DedupedCount={audio.DedupedCount}");
            Check(audio.RejectedDistanceCount == 1,
                $"Expected >260m event to be distance-culled, got RejectedDistanceCount={audio.RejectedDistanceCount}");
            Check(audio.HasActiveVoiceForSource(isLocalSource: true, sourceEntityId: _main.Session.LocalContenderId),
                "Expected local player priority-10 voice never to be stolen by distant AI shots");

            // Footstep mass-scaled pitch verification: Bastion (4600 kg) pitch < Kestrel (1650 kg) pitch
            audio.ClearAll();
            var kestrelPulse = new FootstepPulse(true, 0, 0, "kestrel", Catalog.Kestrel.MassKg, 1.0f, new System.Numerics.Vector3(listener.X, listener.Y, listener.Z));
            audio.ConsumeFootsteps(new[] { kestrelPulse }, _main.Session.LocalContenderId, listener);
            float? kestrelPitch = audio.GetLastPitchForClipPrefix("footstep_");

            var bastionPulse = new FootstepPulse(true, 1, 0, "bastion", Catalog.Bastion.MassKg, 1.0f, new System.Numerics.Vector3(listener.X + 10f, listener.Y, listener.Z));
            audio.ConsumeFootsteps(new[] { bastionPulse }, _main.Session.LocalContenderId, listener);
            float? bastionPitch = audio.GetLastPitchForClipPrefix("footstep_heavy_");

            Check(kestrelPitch.HasValue && bastionPitch.HasValue && bastionPitch.Value < kestrelPitch.Value,
                $"Expected Bastion pitch ({bastionPitch}) < Kestrel pitch ({kestrelPitch})");

            // Finding 4: TerrainStampEvent(Crater) + ContenderEliminatedEvent in same batch plays impact_explosion EXACTLY ONCE
            audio.ClearAll();
            var victim = _main.Session.ViewState.Contenders[1];
            var killEvents = new ISimEvent[]
            {
                new TerrainStampEvent
                {
                    Kind = (byte)TerrainStampKind.Crater,
                    X = victim.X,
                    Z = victim.Z,
                    Radius = 4.2f,
                    Depth = 0.3f
                },
                new ContenderEliminatedEvent
                {
                    VictimId = victim.Id,
                    KillerId = _main.Session.LocalContenderId,
                    IsSpectatorKiller = false
                }
            };
            audio.ConsumeSimEvents(_main.Session, killEvents, listener);
            int expCount = audio.CountActiveVoicesForClip("impact_explosion");
            int ejectCount = audio.CountActiveVoicesForClip("mech_eject");
            Check(expCount == 1 && ejectCount == 1,
                $"Expected kill crater+eliminated batch to play impact_explosion=1 & mech_eject=1, got exp={expCount} eject={ejectCount}");

            // Finding 5: ResetForSession seeds loadout baselines so first equip (1 -> 2) plays mech_quick_bolt
            audio.ResetForSession(_main.Session);
            var equipEv = new ContenderLoadoutEvent
            {
                ContenderId = localC.Id,
                ChassisId = localC.Grid.Spec.Id,
                LoadoutVersion = localC.LoadoutVersion + 1
            };
            audio.ConsumeSimEvents(_main.Session, new ISimEvent[] { equipEv }, listener);
            Check(audio.CountActiveUiVoicesForClip("mech_quick_bolt") == 1,
                $"Expected first ContenderLoadoutEvent (1 -> 2) after ResetForSession to play mech_quick_bolt, got {audio.CountActiveUiVoicesForClip("mech_quick_bolt")}");

            // Finding 3: Out-of-PVS deaths spawn zero phantom volumetric emitters, GPU sparks, lights, or audio
            audio.ResetForSession(_main.Session);
            var particles3 = _main.Arena.Particles;
            var volumetrics3 = _main.Arena.Volumetrics;
            var gpuSparks3 = _main.Arena.GpuSparks;
            particles3.ClearAll();
            volumetrics3.ClearAll();
            gpuSparks3.ClearAll();
            var hiddenSession = new HiddenRemoteDeathsSession(_main.Session);
            var spec0 = _main.Session.ViewState.Spectators.Spectators[0];
            var hiddenDeaths = new ISimEvent[]
            {
                new ContenderEliminatedEvent { VictimId = victim.Id, KillerId = localC.Id, IsSpectatorKiller = false },
                new SpectatorDestroyedEvent { SpectatorId = spec0.Id, KillerContenderId = localC.Id }
            };
            particles3.ConsumeEvents(hiddenSession, hiddenDeaths, listener, hasCam: true, _main.SampleCurrentMapGroundTint);
            particles3.AdvanceAndCommit(0f);
            audio.ConsumeSimEvents(hiddenSession, hiddenDeaths, listener);
            Check(gpuSparks3.TotalEmittedCount == 0 && volumetrics3.ActiveEmitterCount == 0 && particles3.ActiveFlashLightCount == 0 && audio.ActiveOneShotVoiceCount == 0,
                $"Expected out-of-PVS deaths to spawn 0 VFX/SFX, got sparks={gpuSparks3.TotalEmittedCount} vol={volumetrics3.ActiveEmitterCount} lights={particles3.ActiveFlashLightCount} voices={audio.ActiveOneShotVoiceCount}");
            particles3.ClearAll();
            volumetrics3.ClearAll();
            gpuSparks3.ClearAll();

            GD.Print($"SMOKE INFO: Audio verified (haven={audio.Bank.HavenClipCount}, proc={audio.Bank.ProceduralClipCount}, dummy={audio.IsDummyAudio}, kestrelPitch={kestrelPitch:F3}, bastionPitch={bastionPitch:F3})");
        }

        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private void VerifyRigMotion(
        VehicleAssetCache cache,
        string vehicleId,
        string jointId,
        VehicleRigDriveInput input,
        float minRotRad)
    {
        var vis = VehicleVisualInstance.Create(cache, vehicleId, VehicleVisualRole.Player);
        Check(vis.Joints.TryGetValue(jointId, out var j), $"Missing joint '{jointId}' on '{vehicleId}'");
        if (j is not null)
        {
            Transform3D before = j.Node.Transform;
            for (int s = 0; s < 20; s++)
            {
                VehicleRigAnimator.Update(vis, in input, Basis.Identity);
            }
            Transform3D after = j.Node.Transform;
            float deltaRad = before.Basis.GetRotationQuaternion().AngleTo(after.Basis.GetRotationQuaternion());
            GD.Print($"SMOKE INFO: Rig {vehicleId}.{jointId} delta={deltaRad:F4}rad");
            Check(deltaRad > minRotRad && !HasNaN(after),
                $"Expected {vehicleId}.{jointId} rotation delta > {minRotRad:F4}rad with zero NaNs, got {deltaRad:F5}");
        }
        vis.Root.QueueFree();
    }

    private static int CountMeshInstances(Node cur)
    {
        int count = cur is MeshInstance3D ? 1 : 0;
        for (int i = 0; i < cur.GetChildCount(); i++)
        {
            count += CountMeshInstances(cur.GetChild(i));
        }
        return count;
    }

    private static Vector3 TransformPointToAncestor(Node3D node, Node3D ancestor, Vector3 localPt)
    {
        Transform3D xf = Transform3D.Identity;
        for (Node? cur = node; cur is Node3D n3d && cur != ancestor; cur = cur.GetParent())
        {
            xf = n3d.Transform * xf;
        }
        return xf * localPt;
    }

    private static Vector3? ComputeSubtreeVertexCentroidInAncestor(Node3D subRoot, Node3D ancestor, string partName)
    {
        Vector3 sum = Vector3.Zero;
        int count = 0;
        AccumulatePartCentroidRecursive(subRoot, ancestor, partName, ref sum, ref count);
        return count > 0 ? sum / count : null;
    }

    private static void AccumulatePartCentroidRecursive(
        Node cur,
        Node3D ancestor,
        string partName,
        ref Vector3 sum,
        ref int count)
    {
        if (cur is MeshInstance3D mi && mi.Mesh is { } mesh &&
            mi.Name.ToString().Equals(partName, StringComparison.OrdinalIgnoreCase))
        {
            Transform3D toAnc = Transform3D.Identity;
            for (Node? p = mi; p is Node3D n3d && p != ancestor; p = p.GetParent())
            {
                toAnc = n3d.Transform * toAnc;
            }
            int surfCount = mesh.GetSurfaceCount();
            for (int s = 0; s < surfCount; s++)
            {
                var arrays = mesh.SurfaceGetArrays(s);
                if (arrays.Count <= (int)Mesh.ArrayType.Vertex ||
                    arrays[(int)Mesh.ArrayType.Vertex].VariantType != Variant.Type.PackedVector3Array)
                {
                    continue;
                }
                Vector3[] verts = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                for (int v = 0; v < verts.Length; v++)
                {
                    sum += toAnc * verts[v];
                    count++;
                }
            }
        }

        for (int i = 0; i < cur.GetChildCount(); i++)
        {
            AccumulatePartCentroidRecursive(cur.GetChild(i), ancestor, partName, ref sum, ref count);
        }
    }

    private static float ComputeSubtreeMinWorldY(Node3D root, float baseWorldY, bool relativeToModelRoot = false)
    {
        float minY = float.PositiveInfinity;
        if (relativeToModelRoot)
        {
            Transform3D id = Transform3D.Identity;
            for (int i = 0; i < root.GetChildCount(); i++)
            {
                AccumulateMinYRecursive(root.GetChild(i), id, ref minY);
            }
        }
        else
        {
            AccumulateMinYRecursive(root, new Transform3D(Basis.Identity, new Vector3(0f, baseWorldY, 0f)), ref minY);
        }
        return minY;
    }

    private static void AccumulateMinYRecursive(Node cur, Transform3D parentXf, ref float minY)
    {
        Transform3D xf = cur is Node3D n3d ? parentXf * n3d.Transform : parentXf;
        if (cur is MeshInstance3D mi && mi.Mesh is { } mesh)
        {
            int surfCount = mesh.GetSurfaceCount();
            for (int s = 0; s < surfCount; s++)
            {
                var arrays = mesh.SurfaceGetArrays(s);
                if (arrays.Count <= (int)Mesh.ArrayType.Vertex ||
                    arrays[(int)Mesh.ArrayType.Vertex].VariantType != Variant.Type.PackedVector3Array)
                {
                    continue;
                }
                Vector3[] verts = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                for (int v = 0; v < verts.Length; v++)
                {
                    float wy = (xf * verts[v]).Y;
                    if (wy < minY)
                    {
                        minY = wy;
                    }
                }
            }
        }
        for (int i = 0; i < cur.GetChildCount(); i++)
        {
            AccumulateMinYRecursive(cur.GetChild(i), xf, ref minY);
        }
    }

    private static bool HasNaN(Transform3D t)
    {
        return !t.Origin.IsFinite()
            || !t.Basis.X.IsFinite()
            || !t.Basis.Y.IsFinite()
            || !t.Basis.Z.IsFinite();
    }

    private async Task VerifyMaxLoadPaladinGarageAsync()
    {
        var grid = _main.Session.LocalContender.Grid;
        grid.SwapChassis(Catalog.Paladin);
        Check(grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"), "Expected TouringPlasma on Paladin hp.weapon.sh_l");
        Check(grid.TryMount(Catalog.WeldedPlate, "hp.armor.torso"), "Expected WeldedPlate on Paladin hp.armor.torso");
        Check(grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_r"), "Expected TouringPlasma on Paladin hp.weapon.sh_r");
        Check(grid.TryMount(Catalog.GildedLance, "hp.weapon.arm_l"), "Expected GildedLance on Paladin hp.weapon.arm_l");
        Check(grid.TryMount(Catalog.NobleCore, "hp.engine.chest"), "Expected NobleCore on Paladin hp.engine.chest");
        Check(grid.TryMount(Catalog.GildedLance, "hp.weapon.arm_r"), "Expected GildedLance on Paladin hp.weapon.arm_r");
        Check(grid.TryMount(Catalog.GoldRadiator, "hp.radiator.back_l"), "Expected GoldRadiator on Paladin hp.radiator.back_l");
        Check(grid.TryMount(Catalog.WeldedPlate, "hp.armor.legs"), "Expected WeldedPlate on Paladin hp.armor.legs");
        Check(grid.TryMount(Catalog.GoldRadiator, "hp.radiator.back_r"), "Expected GoldRadiator on Paladin hp.radiator.back_r");

        grid.Cargo.Clear();
        var cargoSpecs = new[]
        {
            Catalog.TouringPlasma, Catalog.GoldRadiator, Catalog.GildedLance,
            Catalog.NobleCore, Catalog.Recoilless, Catalog.Autocannon,
            Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate
        };
        for (int i = 0; i < cargoSpecs.Length; i++)
        {
            Check(grid.TryAddCargo(cargoSpecs[i]), $"Expected cargo slot #{i} ({cargoSpecs[i].Name}) to fit on Paladin");
        }

        if (!_main.Hud.GarageExpanded)
        {
            _main.Hud.ToggleGarage();
        }
        _main.Hud.Sync(_main.Session);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on Max-load Paladin Garage HUD, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Vector2 vpSize = GetViewport().GetVisibleRect().Size;
        Rect2 blRect = _main.Hud.BottomLeftPanelRect;
        Rect2 chyronRect = _main.Hud.ChyronPanelRect;
        float chyronGap = chyronRect.Position.X - blRect.End.X;
        GD.Print($"SMOKE INFO: Max-load Paladin Garage rect={blRect}, chyron gap={chyronGap:F1}px at {vpSize}");

        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Max-load Paladin Garage panels overlapped or clipped at {vpSize}");
        Check(blRect.End.X <= 632f, $"Expected max-load Paladin Garage End.X <= 632px, got {blRect.End.X:F1}");
        Check(!blRect.HasPoint(vpSize * 0.5f), $"Expected max-load Paladin Garage not to cover viewport center {vpSize * 0.5f}, rect={blRect}");
        Check(chyronGap >= 64f, $"Expected >= 64px breathing room between Garage and Chyron, got {chyronGap:F1}px");

        _main.Hud.ToggleGarage();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task VerifyCut16bWeaponGroupsHudAsync(bool isHeadless)
    {
        var player = _main.Session.LocalContender;
        Check(_main.Session.RequestAutoAssignWeaponGroups(), "Expected RequestAutoAssignWeaponGroups on Paladin to succeed");
        _main.Hud.Sync(_main.Session);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on Weapon Groups HUD, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Vector2 vpSize = GetViewport().GetVisibleRect().Size;
        Rect2 wgRect = _main.Hud.WeaponGroupsPanelRect;
        Check(_main.Hud.WeaponGroupRowCount == 4, $"Expected 4 weapon rows on Paladin in Weapon Groups panel, got {_main.Hud.WeaponGroupRowCount}");
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Weapon Groups HUD panel overlapped or clipped in Compact mode at {vpSize}");
        Check(!_main.Hud.SimulateWeaponGroupCellClick(0, 2), "Expected SimulateWeaponGroupCellClick ignored in combat mode");
        Check(!_main.Hud.SimulateChainFireHeaderClick(1), "Expected SimulateChainFireHeaderClick ignored in combat mode");
        Check(!_main.Hud.SimulateAutoAssignClick(), "Expected SimulateAutoAssignClick ignored in combat mode");

        // Verify transient broadcast toast appears on emit and renders 0 quads when idle after >6.8s
        _main.Session.ViewState.Broadcast.Emit(1.0f, BroadcastKind.MatchStart, "Cut 37z toast probe.");
        _main.Hud.Sync(_main.Session);
        Check(_main.Hud.IsChyronVisible && _main.Hud.ChyronPanelRect.Size.X > 10f, "Expected broadcast toast visible immediately after emit");
        int toastQuads = _main.Hud.HbCanvas!.LastQuadCount;
        for (int t = 0; t < 10; t++)
        {
            _main.Hud._Process(0.75);
        }
        _main.Hud.Sync(_main.Session);
        Check(!_main.Hud.IsChyronVisible && _main.Hud.ChyronPanelRect.Size == Vector2.Zero,
            $"Expected idle broadcast toast hidden (0x0), got visible={_main.Hud.IsChyronVisible} rect={_main.Hud.ChyronPanelRect}");
        Check(_main.Hud.HbCanvas!.LastQuadCount < toastQuads,
            $"Expected idle broadcast toast to render 0 quads (toast={toastQuads}, idle={_main.Hud.HbCanvas!.LastQuadCount})");
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Compact HUD with idle toast overlapped or clipped at {vpSize}");

        _main.Hud.ToggleGarage();
        _main.Hud.Sync(_main.Session);
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Weapon Groups HUD panel overlapped or clipped in Garage mode at {vpSize}");
        _main.Hud.SetNetworkPanelOpen(true);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Weapon Groups HUD panel overlapped or clipped in Network-Open mode at {vpSize}");
        _main.Hud.SetNetworkPanelOpen(false);
        Check(wgRect.Position.X >= 980f && wgRect.End.X <= vpSize.X - 10f,
            $"Expected WeaponGroupsPanelRect right-rail X around 984..1266, got {wgRect}");

        // Verify range-sorted auto assignment: TouringPlasma (210m) -> G1, GildedLance (285m) -> G2
        var shL = player.Grid.GetMountedOn("hp.weapon.sh_l");
        var armL = player.Grid.GetMountedOn("hp.weapon.arm_l");
        Check(shL is not null && shL.FireGroupMask == 0x01, $"Expected Paladin TouringPlasma in G1 (0x01), got 0x{shL?.FireGroupMask ?? 0:X2}");
        Check(armL is not null && armL.FireGroupMask == 0x02, $"Expected Paladin GildedLance in G2 (0x02), got 0x{armL?.FireGroupMask ?? 0:X2}");

        // Simulate clicking cell (row 0, G3) -> toggles bit 2 (0x04) in TAB Garage
        byte row0Before = player.Grid.Mounted.First(m => m.Spec.Kind == HardpointKind.Weapon).FireGroupMask;
        Check(_main.Hud.SimulateWeaponGroupCellClick(0, 2), "Expected SimulateWeaponGroupCellClick(0, 2) to handle click in Garage");
        byte row0After = player.Grid.Mounted.First(m => m.Spec.Kind == HardpointKind.Weapon).FireGroupMask;
        Check(row0After == (byte)(row0Before ^ 0x04),
            $"Expected row 0 FireGroupMask to toggle bit 2 ({row0Before:X2} -> {row0Before ^ 0x04:X2}), got {row0After:X2}");

        // Simulate clicking G2 Chain Fire header
        byte chainBefore = player.ChainFireGroupMask;
        Check(_main.Hud.SimulateChainFireHeaderClick(1), "Expected SimulateChainFireHeaderClick(1) to handle click in Garage");
        Check(player.ChainFireGroupMask == (byte)(chainBefore ^ 0x02),
            $"Expected ChainFireGroupMask to toggle G2, got 0x{player.ChainFireGroupMask:X2}");

        // Simulate clicking [AUTO]
        Check(_main.Hud.SimulateAutoAssignClick(), "Expected SimulateAutoAssignClick to handle click in Garage");
        byte row0Auto = player.Grid.Mounted.First(m => m.Spec.Kind == HardpointKind.Weapon).FireGroupMask;
        Check(row0Auto == row0Before, $"Expected [AUTO] to restore row 0 FireGroupMask 0x{row0Before:X2}, got 0x{row0Auto:X2}");

        _main.Hud.ToggleGarage();
        _main.Hud.Sync(_main.Session);

        // Verify steady-state 0 B GC allocs & 1 HbGpuCanvas draw call with Weapon Groups panel active
        _main.Hud.Sync(_main.Session);
        _main.Hud.Sync(_main.Session);
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            _main.Hud.Sync(_main.Session);
        }
        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        GD.Print($"SMOKE INFO: Cut 16b Weapon Groups Hud.Sync x16 managed allocs={gcDelta} B, rect={wgRect}, drawCalls={_main.Hud.HbCanvas!.LastDrawCallCount}");
        Check(gcDelta == 0, $"Expected 0 B steady-state Hud.Sync x16 with Weapon Groups matrix, got {gcDelta} B");
        if (!isHeadless)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(_main.Hud.HbCanvas.LastDrawCallCount == 1, $"Expected 1 HbGpuCanvas draw call, got {_main.Hud.HbCanvas.LastDrawCallCount}");
        }

        if (!isHeadless)
        {
            string? weaponsShotPath = null;
            foreach (string arg in OS.GetCmdlineUserArgs())
            {
                const string prefix = "--capture-weapons=";
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    weaponsShotPath = arg[prefix.Length..];
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(weaponsShotPath))
            {
                // Stage realistic multi-group state (G1 + G3 on sh_l, G2 Chain Fire ON, partial cooldown on arm_l)
                _main.Session.RequestSetWeaponGroupMask("hp.weapon.sh_l", 0x05);
                if ((player.ChainFireGroupMask & 0x02) == 0)
                {
                    _main.Session.RequestToggleChainFireGroup(1);
                }
                if (armL is not null) armL.Cooldown = 0.4f;
                _main.Arena.Sync(_main.Session, 1.5f, 1f / 60f);
                _main.Hud.Sync(_main.Session);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                var img = GetViewport().GetTexture().GetImage();
                var err = img.SavePng(weaponsShotPath);
                GD.Print($"SMOKE INFO: Saved Cut 16b Weapon Groups screenshot ({img.GetWidth()}x{img.GetHeight()}) to {weaponsShotPath} (err={err})");
                Check(err == Error.Ok, $"Failed to save Weapon Groups screenshot to {weaponsShotPath}: {err}");
            }
        }
    }

    private async Task VerifyCut16cTargetingHudAsync(bool isHeadless)
    {
        _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
        Check(_main.Failure is null, $"Cut 16c Desert Reset failed: {_main.Failure}");
        if (_main.Failure is not null || _main.Session is not LocalArenaSession localTgt)
        {
            return;
        }

        _main.SetPhysicsProcess(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var session = localTgt.Inner;
        var player = session.State.Contenders[0];
        ContenderState? enemy = null;
        for (int i = 0; i < session.State.Contenders.Count; i++)
        {
            var cand = session.State.Contenders[i];
            if (cand.Id != player.Id && !session.State.AreAllies(player.Id, cand.Id))
            {
                enemy = cand;
                break;
            }
        }
        Check(enemy is not null, "Expected a hostile contender in Desert arena");
        if (enemy is null)
        {
            return;
        }
        if (!enemy.Alive)
        {
            enemy.Grid.SwapChassis(Catalog.Paladin);
            enemy.Lifecycle = ContenderLifecycle.Active;
        }

        float fwdX = MathF.Sin(_main.CameraYaw);
        float fwdZ = MathF.Cos(_main.CameraYaw);
        float rightX = -fwdZ;
        float rightZ = fwdX;

        // Pick open ground distance ahead with clean line-of-sight
        float tgtDist = 30f;
        session.SetContenderPose(player.Id, 0f, 0f, _main.CameraYaw);
        foreach (float candDist in new[] { 34f, 26f, 20f, 16f })
        {
            float ex = fwdX * candDist;
            float ez = fwdZ * candDist;
            float ey = session.State.Terrain.SampleHeight(ex, ez);
            if (!session.State.IsSolidBuildingAtXz(ex, ez, 1.5f) &&
                session.HasLineOfSight(
                    player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec), player.Z,
                    ex, MatchRules.GetTargetAimY(ey, enemy.Grid.Spec), ez))
            {
                tgtDist = candDist;
                break;
            }
        }
        session.SetContenderPose(enemy.Id, fwdX * tgtDist, fwdZ * tgtDist, _main.CameraYaw + MathF.PI * 0.75f);
        Check(player.IsGroundedActive && enemy.IsGroundedActive,
            $"Expected both player and enemy grounded Active, got player={player.Lifecycle} enemy={enemy.Lifecycle}");

        // Mount a 1x1 ballistic weapon on player's first weapon hardpoint so EmitBallisticLeadPips renders a live lead pip
        string? playerWeaponHp = null;
        for (int i = 0; i < player.Grid.Spec.Hardpoints.Length; i++)
        {
            if (player.Grid.Spec.Hardpoints[i].Kind == HardpointKind.Weapon)
            {
                playerWeaponHp = player.Grid.Spec.Hardpoints[i].Id;
                break;
            }
        }
        Check(playerWeaponHp is not null, $"Expected a Weapon hardpoint on player chassis {player.Grid.Spec.Id}");
        if (playerWeaponHp is not null)
        {
            player.Grid.Mounted.RemoveAll(m => m.HardpointId == playerWeaponHp);
            var orbWeapon = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.ThermalOverloadOrb);
            bool mountOk = player.Grid.TryMount(orbWeapon.Module, playerWeaponHp);
            Check(mountOk, $"Expected ThermalOverloadOrb mount on {playerWeaponHp} ({player.Grid.Spec.Id}) to succeed");
            var mountedWep = player.Grid.GetMountedOn(playerWeaponHp);
            if (mountedWep is not null)
            {
                mountedWep.FireGroupMask = 0x01;
            }
        }

        // Inflict partial armor damage on enemy so target paperdoll renders distinct damaged & stripped cells
        enemy.Grid.ApplyHit(0.4f, 0.2f, 0.5f, 55f, 8f);
        if (enemy.Grid.Spec.Width > 2)
        {
            enemy.Grid.Armor[1, 0] = 0f;
            enemy.Grid.Armor[2, 1] = enemy.Grid.MaxArmor[2, 1] * 0.35f;
        }
        enemy.DamageVersion++;

        // Acquire explicit lock and step ~20 ticks aiming at enemy to build lock progress cleanly
        ushort enemyStable = (ushort)TargetStableIds.ForContender(enemy.Id);
        for (int t = 0; t < 20; t++)
        {
            session.SetContenderPose(enemy.Id, fwdX * tgtDist, fwdZ * tgtDist, _main.CameraYaw + MathF.PI * 0.75f);
            localTgt.SubmitLocalInput(new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: enemy.X,
                AimWorldZ: enemy.Z,
                Fire: false,
                InteractPickup: false,
                Brake: true,
                AimWorldY: MatchRules.GetTargetAimY(enemy.Y, enemy.Grid.Spec),
                TargetOp: t == 0 ? TargetSelectionOp.SelectExplicit : TargetSelectionOp.None,
                TargetOpSeq: t == 0 ? (byte)1 : (byte)0,
                ExplicitTargetStableId: t == 0 ? enemyStable : (ushort)0), isPhysicsTick: true);
        }

        // Give enemy lateral velocity so ballistic lead pip visibly offsets with tether & group digit
        enemy.VelX = rightX * 18f;
        enemy.VelZ = rightZ * 18f;
        player.TargetLock.LastKnownVelX = enemy.VelX;
        player.TargetLock.LastKnownVelZ = enemy.VelZ;

        _main.Arena.Sync(_main.Session, 1.5f, 1f / 60f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _main.Hud.Sync(_main.Session);

        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on Target Lock HUD, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Vector2 vpSize = GetViewport().GetVisibleRect().Size;
        Check(_main.Hud.IsTargetPanelVisible, "Expected top-center TargetPanel to be visible when target locked");
        Rect2 tpRect = _main.Hud.TargetPanelRect;
        Check(MathF.Abs(tpRect.Position.X - 455f) <= 2f &&
              MathF.Abs(tpRect.Size.X - 370f) <= 2f &&
              MathF.Abs(tpRect.Position.Y - 14f) <= 2f &&
              MathF.Abs(tpRect.End.Y - 146f) <= 2f,
            $"Expected TargetPanelRect x=455..825 y=14..146 at 1280x720, got {tpRect}");
        Check(_main.Hud.LastLeadPipCount >= 1, $"Expected >= 1 ballistic lead pip rendered, got {_main.Hud.LastLeadPipCount}");

        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Target HUD panel overlapped or clipped in Compact mode at {vpSize}");
        _main.Hud.ToggleGarage();
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Target HUD panel overlapped or clipped in Garage mode at {vpSize}");
        _main.Hud.ToggleGarage();
        _main.Hud.SetNetworkPanelOpen(true);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Target HUD panel overlapped or clipped in Network-Open mode at {vpSize}");
        _main.Hud.SetNetworkPanelOpen(false);

        // Verify steady-state 0 B GC allocs & 1 HbGpuCanvas draw call WITH active target lock + paperdoll + lead pip
        _main.Hud.Sync(_main.Session);
        _main.Hud.Sync(_main.Session);
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            _main.Hud.Sync(_main.Session);
        }
        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        GD.Print($"SMOKE INFO: Cut 16c Targeting Hud.Sync x16 managed allocs={gcDelta} B, rect={tpRect}, leadPips={_main.Hud.LastLeadPipCount}, drawCalls={_main.Hud.HbCanvas!.LastDrawCallCount}");
        Check(gcDelta == 0, $"Expected 0 B steady-state Hud.Sync x16 with TargetPanel+LeadPip, got {gcDelta} B");

        // cut-37h3: analytic DrawArcStrokeDynamic sweep executes 0 AllocateDynamic and 0 rd.TextureUpdate uploads
        var hb = _main.Hud.HbCanvas!;
        if (!isHeadless)
        {
            RenderingServer.ForceSync();
        }
        uint dynCursorBefore = hb.DynamicAtlasCursor;
        int texUpdatesBefore = hb.AtlasTextureUpdateCount;
        for (int sweepStep = 1; sweepStep <= 16; sweepStep++)
        {
            float endAngle = -MathF.PI * 0.5f + MathF.PI * 2f * (sweepStep / 16f);
            hb.BeginFrame();
            hb.DrawArcStrokeDynamic(320f, 240f, 28f, 2.4f, -MathF.PI * 0.5f, endAngle, new Color(0.95f, 0.72f, 0.22f, 1.0f));
            hb.EndFrameAndSubmit();
            if (!isHeadless)
            {
                RenderingServer.ForceSync();
            }
        }
        Check(hb.DynamicAtlasCursor == dynCursorBefore,
            $"Expected 0 AllocateDynamic writes during DrawArcStrokeDynamic lock sweep ({dynCursorBefore} -> {hb.DynamicAtlasCursor})");
        Check(hb.AtlasTextureUpdateCount == texUpdatesBefore,
            $"Expected 0 rd.TextureUpdate uploads during DrawArcStrokeDynamic lock sweep ({texUpdatesBefore} -> {hb.AtlasTextureUpdateCount})");

        if (!isHeadless)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(_main.Hud.HbCanvas.LastDrawCallCount == 1, $"Expected 1 HbGpuCanvas draw call with TargetPanel+LeadPip, got {_main.Hud.HbCanvas.LastDrawCallCount}");

            string? tgtShotPath = null;
            foreach (string arg in OS.GetCmdlineUserArgs())
            {
                const string prefix = "--capture-targeting=";
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    tgtShotPath = arg[prefix.Length..];
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(tgtShotPath))
            {
                _main.Arena.Sync(_main.Session, 1.5f, 1f / 60f);
                _main.Hud.Sync(_main.Session);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                var img = GetViewport().GetTexture().GetImage();
                var err = img.SavePng(tgtShotPath);
                GD.Print($"SMOKE INFO: Saved Cut 16c Targeting screenshot ({img.GetWidth()}x{img.GetHeight()}) to {tgtShotPath} (err={err})");
                Check(err == Error.Ok, $"Failed to save Targeting screenshot to {tgtShotPath}: {err}");
            }
        }

        // Clear target lock cleanly before subsequent tests
        localTgt.SubmitLocalInput(new PlayerInput(
            0f, 0f, enemy.X, enemy.Z, false, false, true,
            TargetOp: TargetSelectionOp.Clear, TargetOpSeq: 2), isPhysicsTick: true);
        _main.SetPhysicsProcess(true);
    }

    private async Task VerifyCut16dSettingsRadarAndDropsAsync(bool isHeadless)
    {
        var overlay = _main.SettingsOverlay;
        Check(overlay.ActiveCategory == SettingsOverlay.SettingsCategory.Game,
            $"Expected SettingsOverlay default category Game, got {overlay.ActiveCategory}");
        Check(overlay.Callsign == GameSettings.DefaultCallsign,
            $"Expected SettingsOverlay initial Callsign '{GameSettings.DefaultCallsign}', got '{overlay.Callsign}'");

        // Verify callsign length clamping (<= 24 chars) and synchronization across Main, MainMenu, SettingsOverlay, and live LocalArenaSession
        _main.GameSettings.SetCallsign("  Valkyrie_1234567890_EXTRA_OVERFLOW  ", persist: false);
        Check(_main.Callsign.Length == GameSettings.MaxCallsignLength && overlay.Callsign == _main.Callsign,
            $"Expected sanitized callsign clamped to {GameSettings.MaxCallsignLength} chars across Main/SettingsOverlay, got '{_main.Callsign}' / '{overlay.Callsign}'");

        _main.GameSettings.SetCallsign("  Valkyrie\n01  ", persist: false);
        Check(_main.Callsign == "Valkyrie01", $"Expected Main.Callsign == 'Valkyrie01', got '{_main.Callsign}'");
        Check(_main.MainMenuOverlay.Callsign == "Valkyrie01",
            $"Expected MainMenu.Callsign == 'Valkyrie01', got '{_main.MainMenuOverlay.Callsign}'");
        Check(overlay.Callsign == "Valkyrie01",
            $"Expected SettingsOverlay.Callsign == 'Valkyrie01', got '{overlay.Callsign}'");
        Check(_main.Session.LocalContender.Name == "Valkyrie01",
            $"Expected live Session.LocalContender.Name == 'Valkyrie01', got '{_main.Session.LocalContender.Name}'");

        // Regression check: Thing 2 SettingsOverlay surface lifecycle (GAME/GRAPHICS/CONTROLS), 0 diagnostics, bounds fit, Reset Defaults & clean close
        Vector2 vpSize = GetViewport().GetVisibleRect().Size;
        overlay.SetSettingsVisible(true);
        overlay.SelectCategory(SettingsOverlay.SettingsCategory.Game);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.ThingUi.IsSurfaceActive(SettingsOverlay.SettingsSurfaceKey),
            "Expected ThingUiLayer to show rtd:surface:settings while SettingsOverlay is open");
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on SettingsOverlay GAME, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Rect2 gameRect = overlay.PanelRect;
        Check(gameRect.Position.X >= 0f && gameRect.Position.Y >= 0f
            && gameRect.End.X <= vpSize.X + 0.5f && gameRect.End.Y <= vpSize.Y + 0.5f
            && gameRect.Size.X >= 700f && gameRect.Size.Y >= 400f,
            $"Expected SettingsOverlay GAME panel bounds {gameRect} to fit within {vpSize}");

        overlay.SelectCategory(SettingsOverlay.SettingsCategory.Graphics);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on SettingsOverlay GRAPHICS, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Rect2 gfxRect = overlay.PanelRect;
        Check(gfxRect.Position.X >= 0f && gfxRect.Position.Y >= 0f
            && gfxRect.End.X <= vpSize.X + 0.5f && gfxRect.End.Y <= vpSize.Y + 0.5f,
            $"Expected SettingsOverlay GRAPHICS panel bounds {gfxRect} to fit within {vpSize}");

        overlay.SelectCategory(SettingsOverlay.SettingsCategory.Controls);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on SettingsOverlay CONTROLS, got {_main.ThingUi.LastFrameDiagnosticsCount}");

        overlay.SelectCategory(SettingsOverlay.SettingsCategory.Game);
        overlay.TriggerResetDefaultsForTest();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        overlay.SelectCategory(SettingsOverlay.SettingsCategory.Graphics);
        overlay.SelectCategory(SettingsOverlay.SettingsCategory.Game);
        overlay.SetSettingsVisible(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(overlay.Callsign == "Pilot",
            $"Expected SettingsOverlay.Callsign == 'Pilot' after ResetDefaults, got '{overlay.Callsign}'");
        Check(_main.GameSettings.Callsign == "Pilot" && _main.Callsign == "Pilot",
            $"Expected GameSettings.Callsign & Main.Callsign == 'Pilot' after ResetDefaults, got '{_main.GameSettings.Callsign}' / '{_main.Callsign}'");

        // Verify ServerBrowser & LobbyScreen Thing 2 surface activation, 0 diagnostics, and clean clear
        _main.ServerBrowserOverlay.SetBrowserVisible(true, autoRefresh: false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.ThingUi.IsSurfaceActive(ServerBrowser.ServerBrowserSurfaceKey),
            "Expected ThingUiLayer to show rtd:surface:server_browser");
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on ServerBrowser, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        _main.ServerBrowserOverlay.SetBrowserVisible(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(!_main.ThingUi.IsSurfaceActive(ServerBrowser.ServerBrowserSurfaceKey),
            "Expected ServerBrowser surface to clear on close");

        _main.LobbyOverlay.SetLobbyVisible(true);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.ThingUi.IsSurfaceActive(LobbyScreen.LobbySurfaceKey),
            "Expected ThingUiLayer to show rtd:surface:lobby");
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on LobbyScreen, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        _main.LobbyOverlay.SetLobbyVisible(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(!_main.ThingUi.IsSurfaceActive(LobbyScreen.LobbySurfaceKey),
            "Expected Lobby surface to clear on close");

        // Verify MainMenu surface diagnostics == 0 & single PLAY SOLO selector
        _main.MainMenuOverlay.SetOverlayKind(MainMenu.OverlayKind.MainMenu);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on MainMenu, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        _main.MainMenuOverlay.SetOverlayKind(MainMenu.OverlayKind.Hidden);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        // Cut 37x: Entering Solo Lobby configures Weather/ToD on MatchState & AtmosphereSystem with 0 diagnostics
        _main.StartSoloLobby(42, ArenaMapKind.Sion, squadSize: 3);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.Session is LocalArenaSession soloLobbySession && soloLobbySession.ViewState.Phase == MatchPhase.Lobby,
            "Cut 37x: expected StartSoloLobby to enter LocalArenaSession MatchPhase.Lobby");
        if (_main.Session is LocalArenaSession sls)
        {
            Check(sls.RequestSetEnvironment(WeatherMode.RainStorm, TimeOfDayMode.Dusk),
                "Cut 37x: expected Solo Lobby RequestSetEnvironment(RainStorm, Dusk) to succeed");
            _main.LobbyOverlay.Sync(sls);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
                $"Cut 37x: expected 0 ThingUi diagnostics on Solo Lobby, got {_main.ThingUi.LastFrameDiagnosticsCount}");
            Check(sls.ViewState.Weather.Mode == WeatherMode.RainStorm &&
                  sls.ViewState.Weather.TimeOfDay == TimeOfDayMode.Dusk,
                $"Cut 37x: expected Solo Lobby Weather=(RainStorm, Dusk), got ({sls.ViewState.Weather.Mode}, {sls.ViewState.Weather.TimeOfDay})");
        }
        _main.LobbyOverlay.SetLobbyVisible(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
        Check(_main.Failure is null, $"Cut 16d Desert Reset failed: {_main.Failure}");
        if (_main.Failure is not null || _main.Session is not LocalArenaSession localSession)
        {
            _main.GameSettings.ResetToDefaults(persist: false);
            return;
        }

        _main.SetPhysicsProcess(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var state = localSession.ViewState;
        var player = localSession.LocalContender;
        localSession.Inner.SetContenderPose(player.Id, 0f, 0f, _main.CameraYaw);
        for (int f = 0; f < 16; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Vector3 camPos = _main.BaseCameraPosition;
        Vector3 lookDir = _main.BaseCameraLookDir;
        float aimDropX = MathF.Sin(_main.CameraYaw) * 20f;
        float aimDropZ = MathF.Cos(_main.CameraYaw) * 20f;
        if (lookDir.Y < -0.02f)
        {
            float estY = state.Terrain.SampleHeight(aimDropX, aimDropZ) + 0.65f;
            for (int iter = 0; iter < 3; iter++)
            {
                float t = Math.Clamp((camPos.Y - estY) / (-lookDir.Y), 8f, 90f);
                aimDropX = camPos.X + lookDir.X * t;
                aimDropZ = camPos.Z + lookDir.Z * t;
                estY = state.Terrain.SampleHeight(aimDropX, aimDropZ) + 0.65f;
            }
        }
        float fwdX = MathF.Sin(_main.CameraYaw);
        float fwdZ = MathF.Cos(_main.CameraYaw);
        float rightX = -fwdZ;
        float rightZ = fwdX;

        _main.Arena.Sync(_main.Session, 1.9f, 1f / 60f);
        int activeVisualsBefore = _main.Arena.ActiveDropVisualCount;
        int baseDrops = state.GroundDrops.Count;
        var addedDrops = new List<GroundDrop>(12);
        // Closest drop directly under center-screen reticle for reticle-hover inspect, plus mixed chassis/imperial/weapon/module drops
        addedDrops.Add(new GroundDrop(96001, aimDropX, aimDropZ, null, Catalog.Autocannon));
        addedDrops.Add(new GroundDrop(96002, fwdX * 14f - rightX * 3f, fwdZ * 14f - rightZ * 3f, Catalog.Paladin, null));
        addedDrops.Add(new GroundDrop(96003, fwdX * 22f + rightX * 4f, fwdZ * 22f + rightZ * 4f, null, Catalog.GoldRadiator));
        addedDrops.Add(new GroundDrop(96004, fwdX * 34f - rightX * 6f, fwdZ * 34f - rightZ * 6f, null, Catalog.CopperRad));
        addedDrops.Add(new GroundDrop(96005, fwdX * 48f + rightX * 7f, fwdZ * 48f + rightZ * 7f, null, Catalog.TouringPlasma));
        addedDrops.Add(new GroundDrop(96006, fwdX * 75f - rightX * 8f, fwdZ * 75f - rightZ * 8f, Catalog.Jackal, null));
        addedDrops.Add(new GroundDrop(96007, fwdX * 95f + rightX * 9f, fwdZ * 95f + rightZ * 9f, null, Catalog.DieselCore));
        addedDrops.Add(new GroundDrop(96008, fwdX * 125f - rightX * 10f, fwdZ * 125f - rightZ * 10f, null, Catalog.Flak));
        addedDrops.Add(new GroundDrop(96009, fwdX * 150f + rightX * 12f, fwdZ * 150f + rightZ * 12f, null, Catalog.GoldRadiator));
        addedDrops.Add(new GroundDrop(96010, fwdX * 210f, fwdZ * 210f, Catalog.Paladin, null)); // > 160m: radar yes, HUD bracket no
        addedDrops.Add(new GroundDrop(96011, fwdX * 110f + rightX * 18f, fwdZ * 110f + rightZ * 18f, null, Catalog.TouringPlasma, isContested: true)); // unhovered contested > 12m: radar + 3D beacon yes, HUD bracket no
        for (int i = 0; i < addedDrops.Count; i++)
        {
            state.GroundDrops.Add(addedDrops[i]);
        }

        _main.Arena.Sync(_main.Session, 2.0f, 1f / 60f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _main.Hud.Sync(_main.Session);

        Check(_main.Hud.ActiveRadarMode == TacticalRadarMode.PlayerRelative,
            $"Expected default RadarMode PlayerRelative, got {_main.Hud.ActiveRadarMode}");
        Check(_main.Hud.LastDropRadarCount >= addedDrops.Count,
            $"Expected all {addedDrops.Count}+ GroundDrops plotted on radar, got {_main.Hud.LastDropRadarCount}");
        Check(_main.Arena.ActiveDropVisualCount >= activeVisualsBefore + addedDrops.Count,
            $"Expected all {addedDrops.Count} 3D drop meshes & contested light beacons active, got {_main.Arena.ActiveDropVisualCount} (before={activeVisualsBefore})");
        Check(_main.Hud.LastDropBracketCount == 1,
            $"Expected ONLY the reticle-hovered unobstructed drop bracketed (distant normal & contested hidden), got {_main.Hud.LastDropBracketCount}");
        Check(_main.Hud.LastHoveredDropInspectVisible,
            "Expected reticle-hover inspect cue on closest forward drop");

        // Close-range <= 12m drop becomes visible without reticle hover while distant unhovered drops stay suppressed
        var closeDrop = new GroundDrop(96012, fwdX * 8f - rightX * 3f, fwdZ * 8f - rightZ * 3f, null, Catalog.Autocannon);
        state.GroundDrops.Add(closeDrop);
        _main.Arena.Sync(_main.Session, 2.02f, 1f / 60f);
        _main.Hud.Sync(_main.Session);
        Check(_main.Hud.LastDropBracketCount == 2,
            $"Expected hovered + <=12m close drop bracketed (total 2), got {_main.Hud.LastDropBracketCount}");

        // Removing hovered & close drops leaves distant normal + contested drops unhovered -> 0 HUD brackets, radar/3D beacons intact
        var savedHovered = addedDrops[0];
        state.GroundDrops.RemoveAt(state.GroundDrops.Count - 1); // closeDrop
        state.GroundDrops.RemoveAt(baseDrops); // savedHovered
        _main.Hud.Sync(_main.Session);
        Check(_main.Hud.LastDropBracketCount == 0 && !_main.Hud.LastHoveredDropInspectVisible,
            $"Expected 0 HUD brackets when only distant (>12m) unhovered normal/contested drops exist, got count={_main.Hud.LastDropBracketCount} hover={_main.Hud.LastHoveredDropInspectVisible}");
        Check(_main.Hud.LastDropRadarCount >= addedDrops.Count - 1,
            $"Expected distant contested/normal drops still plotted on radar, got {_main.Hud.LastDropRadarCount}");

        // Restore hovered drop for ShowDropBrackets toggle + 0 B GC check
        state.GroundDrops.Insert(baseDrops, savedHovered);
        _main.Hud.Sync(_main.Session);
        Check(_main.Hud.LastDropBracketCount == 1 && _main.Hud.LastHoveredDropInspectVisible,
            $"Expected restored hovered drop bracketed, got count={_main.Hud.LastDropBracketCount}");

        // Toggle ShowDropBrackets off -> 0 brackets
        _main.GameSettings.SetShowDropBrackets(false, persist: false);
        _main.Hud.Sync(_main.Session);
        Check(_main.Hud.LastDropBracketCount == 0,
            $"Expected 0 drop brackets when ShowDropBrackets=false, got {_main.Hud.LastDropBracketCount}");

        // Restore ShowDropBrackets=true and check NorthUp + PlayerRelative zero-GC steady state
        _main.GameSettings.SetShowDropBrackets(true, persist: false);
        _main.GameSettings.SetRadarMode(TacticalRadarMode.NorthUp, persist: false);
        _main.Hud.Sync(_main.Session);
        Check(_main.Hud.ActiveRadarMode == TacticalRadarMode.NorthUp, "Expected NorthUp radar mode after toggle");

        _main.GameSettings.SetRadarMode(TacticalRadarMode.PlayerRelative, persist: false);
        _main.Hud.Sync(_main.Session);
        _main.Hud.Sync(_main.Session);
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            _main.Hud.Sync(_main.Session);
        }
        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        Check(gcDelta == 0, $"Expected 0 B steady-state Hud.Sync x16 with PlayerRelative radar + 8 drop brackets, got {gcDelta} B");
        Check(_main.Arena.Particles.FlashLightPoolSize == 4,
            $"Expected zero extra OmniLight3D nodes for drop beacons, FlashLightPoolSize={_main.Arena.Particles.FlashLightPoolSize}");

        GD.Print($"SMOKE INFO: Cut 16d verified (headless={isHeadless}, radarDrops={_main.Hud.LastDropRadarCount}, brackets={_main.Hud.LastDropBracketCount}, gc16={gcDelta} B)");

        // Remove first 5 directly (without PickedUp tombstone) and mark remaining 5 PickedUp + remove -> both must sweep _dropVisuals cleanly
        for (int i = 5; i < addedDrops.Count; i++)
        {
            addedDrops[i].PickedUp = true;
        }
        state.GroundDrops.RemoveRange(baseDrops, addedDrops.Count);
        _main.Arena.Sync(_main.Session, 2.1f, 1f / 60f);
        Check(_main.Arena.ActiveDropVisualCount == activeVisualsBefore,
            $"Expected ActiveDropVisualCount to return to {activeVisualsBefore} after drop removal, got {_main.Arena.ActiveDropVisualCount}");
        _main.GameSettings.ResetToDefaults(persist: false);
        _main.SetPhysicsProcess(true);
    }

    private static bool HasLabelContaining(Node node, string needle)
    {
        if (node is Label lbl && lbl.Text.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        foreach (Node ch in node.GetChildren())
        {
            if (HasLabelContaining(ch, needle))
            {
                return true;
            }
        }
        return false;
    }

    private async Task VerifySionMapAsync()
    {
        var desertTerrainForRoundTrip = _main.Session.ViewState.Terrain;
        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
        Check(_main.Failure is null, $"Sion Reset failed: {_main.Failure}");
        if (_main.Failure is not null)
        {
            return;
        }

        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var sionState = _main.Session.ViewState;
        Check(_main.MapKind == ArenaMapKind.Sion && sionState.MapKind == ArenaMapKind.Sion, "Expected Sion map kind after Reset");
        Check(_main.Terrain.Visible && _main.WorldCity.Visible, "Expected unified TerrainRenderer and WorldCityRenderer buildings visible on Sion");
        int sionLoadsAfterFirstEntry = _main.Terrain.SionAssetLoadCount;
        bool hasRd = RenderingServer.GetRenderingDevice() is not null;
        Check(_main.Terrain.OuterLoaded && _main.Terrain.HasSionOuterDem && _main.Terrain.ActiveLeafCount > 256,
            $"Expected 49.152km unified quadtree terrain loaded on Sion, got outer={_main.Terrain.OuterLoaded} hasSionOuter={_main.Terrain.HasSionOuterDem} leaves={_main.Terrain.ActiveLeafCount}");
        if (hasRd)
        {
            Check(_main.Terrain.HasActiveSionOuterDem && _main.Terrain.ActiveHasOuterDemUniform,
                $"Expected active Sion outer DEM shader uniform & Texture2Drd on initial Sion load (active={_main.Terrain.HasActiveSionOuterDem}, uniform={_main.Terrain.ActiveHasOuterDemUniform})");
        }
        Check(_main.Terrain.TryGetOuterLeafYBounds(-15000f, -15000f, 384f, out float outerLeafMinY0, out float outerLeafMaxY0) && (outerLeafMaxY0 - outerLeafMinY0) > 1f,
            $"Expected non-flat Sion outer quadtree leaf bounds at (-15000,-15000), got [{outerLeafMinY0:F2}, {outerLeafMaxY0:F2}]");

        // Round-trip Sion -> Desert -> Sion WITHOUT InvalidateAll() to verify cached GPU textures & active uniforms restore
        _main.SetProcess(false);
        try
        {
            _main.Terrain.Sync(desertTerrainForRoundTrip, null);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(!_main.Terrain.HasSionOuterDem && !_main.Terrain.HasActiveSionOuterDem && _main.Terrain.RootSizeMeters <= 49152.1f,
                $"Expected Desert transition to deactivate Sion outer DEM (hasSionOuter={_main.Terrain.HasSionOuterDem}, root={_main.Terrain.RootSizeMeters})");

            _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(_main.Terrain.OuterLoaded && _main.Terrain.HasSionOuterDem && _main.Terrain.RootSizeMeters >= 49152f && _main.Terrain.ActiveLeafCount > 256,
                $"Expected Sion->Desert->Sion return to restore outer DEM without InvalidateAll, got outer={_main.Terrain.OuterLoaded} hasSionOuter={_main.Terrain.HasSionOuterDem} root={_main.Terrain.RootSizeMeters} leaves={_main.Terrain.ActiveLeafCount}");
            if (hasRd)
            {
                Check(_main.Terrain.HasActiveSionOuterDem && _main.Terrain.ActiveHasOuterDemUniform,
                    $"Expected Sion->Desert->Sion return to restore active outer_dem_tex & has_outer_dem=1f (active={_main.Terrain.HasActiveSionOuterDem}, uniform={_main.Terrain.ActiveHasOuterDemUniform})");
            }
            Check(_main.Terrain.SionAssetLoadCount == sionLoadsAfterFirstEntry,
                $"Expected Sion->Desert->Sion Sync return to reuse cached GPU assets without disk reload (before={sionLoadsAfterFirstEntry}, after={_main.Terrain.SionAssetLoadCount})");
            Check(_main.Terrain.TryGetOuterLeafYBounds(-15000f, -15000f, 384f, out float outerLeafMinY1, out float outerLeafMaxY1) && MathF.Abs(outerLeafMinY1 - outerLeafMinY0) < 0.01f && MathF.Abs(outerLeafMaxY1 - outerLeafMaxY0) < 0.01f,
                $"Expected Sion outer quadtree leaf bounds restored after Desert round-trip ([{outerLeafMinY0:F2},{outerLeafMaxY0:F2}] vs [{outerLeafMinY1:F2},{outerLeafMaxY1:F2}])");
        }
        finally
        {
            _main.SetProcess(true);
        }

        // Also verify full Main.Reset Sion -> Desert -> Sion round-trip preserves outer DEM & zero disk reload
        _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
        Check(_main.Failure is null && !_main.Terrain.HasSionOuterDem, $"Expected Desert Reset round-trip clear Sion outer DEM, err={_main.Failure}");
        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
        Check(_main.Failure is null, $"Sion second Reset failed: {_main.Failure}");
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        sionState = _main.Session.ViewState;
        Check(_main.Terrain.OuterLoaded && _main.Terrain.HasSionOuterDem && _main.Terrain.SionAssetLoadCount == sionLoadsAfterFirstEntry,
            $"Expected full Reset Sion->Desert->Sion to restore outer DEM without reloading disk textures (outer={_main.Terrain.OuterLoaded}, hasSionOuter={_main.Terrain.HasSionOuterDem}, loads={_main.Terrain.SionAssetLoadCount} vs {sionLoadsAfterFirstEntry})");
        if (hasRd)
        {
            Check(_main.Terrain.HasActiveSionOuterDem && _main.Terrain.ActiveHasOuterDemUniform,
                $"Expected full Reset Sion->Desert->Sion active outer_dem_tex & has_outer_dem=1f (active={_main.Terrain.HasActiveSionOuterDem}, uniform={_main.Terrain.ActiveHasOuterDemUniform})");
        }
        Check(_main.Terrain.BakedTileCount == 256, $"Expected 256 unified Sion terrain tiles (16x16), got {_main.Terrain.BakedTileCount}");
        Check(sionState.Terrain.CombatScarCount == 0, $"Expected 0 combat scars on clean Sion start, got {sionState.Terrain.CombatScarCount}");
        Check(_main.Terrain.ActiveGpuScarSlots <= TerrainRenderer.MaxGpuScarTiles,
            $"Expected ActiveGpuScarSlots <= {TerrainRenderer.MaxGpuScarTiles}, got {_main.Terrain.ActiveGpuScarSlots}");
        Check(_main.Terrain.OuterGpuScarSlots == 0,
            $"Expected 0 outer GPU scar slots on Sion, got {_main.Terrain.OuterGpuScarSlots}");

        var prevCamPos = _main.Camera.GlobalPosition;
        int slotsBefore = _main.Terrain.ActiveGpuScarSlots;
        _main.Terrain.UpdateTileLod(new Vector3(5200f, 950f, -6400f));
        _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
        Check(_main.Terrain.OuterGpuScarSlots == 0 && _main.Terrain.ActiveGpuScarSlots == slotsBefore,
            $"Expected 0 outer GPU scar slots when overlooking outer terrain, got total={_main.Terrain.ActiveGpuScarSlots} (before={slotsBefore}) outer={_main.Terrain.OuterGpuScarSlots}");
        // Verify static-building LOS occlusion suppresses drop HUD brackets/labels even when hovered within 160m
        {
            _main.SetPhysicsProcess(false);
            var playerSion = sionState.Contenders[0];
            var savedCamXform = _main.Camera.GlobalTransform;
            bool testedOcclusion = false;

            bool TryTestOcclusionFrom(Vector3 probeOrigin)
            {
                for (int dirIdx = 0; dirIdx < 24; dirIdx++)
                {
                    float ang = dirIdx * (MathF.Tau / 24f);
                    float dx = MathF.Cos(ang);
                    float dz = MathF.Sin(ang);
                    var rayDelta = new System.Numerics.Vector3(dx * 120f, 0f, dz * 120f);
                    var wallHit = _main.Session.CastStaticWorldRayClosest(
                        new System.Numerics.Vector3(probeOrigin.X, playerSion.Y + 2.2f, probeOrigin.Z),
                        rayDelta);
                    if (!wallHit.Hit)
                    {
                        continue;
                    }
                    float wallDist = wallHit.Fraction * 120f;
                    if (wallDist < 8f || wallDist > 90f)
                    {
                        continue;
                    }
                    float dropDist = wallDist + 8f;
                    float dropX = probeOrigin.X + dx * dropDist;
                    float dropZ = probeOrigin.Z + dz * dropDist;
                    float playerDistSq = (dropX - playerSion.X) * (dropX - playerSion.X) + (dropZ - playerSion.Z) * (dropZ - playerSion.Z);
                    if (playerDistSq > 145f * 145f)
                    {
                        continue;
                    }
                    bool hasForwardDrop = false;
                    for (int gdIdx = 0; gdIdx < sionState.GroundDrops.Count; gdIdx++)
                    {
                        var gd = sionState.GroundDrops[gdIdx];
                        if (gd.PickedUp || !gd.HasPayload)
                        {
                            continue;
                        }
                        float gdx = gd.X - probeOrigin.X;
                        float gdz = gd.Z - probeOrigin.Z;
                        float gdSq = gdx * gdx + gdz * gdz;
                        if (gdSq <= 165f * 165f && gdSq > 0.01f)
                        {
                            float invGd = 1f / MathF.Sqrt(gdSq);
                            if ((gdx * dx + gdz * dz) * invGd > 0.35f)
                            {
                                hasForwardDrop = true;
                                break;
                            }
                        }
                    }
                    if (hasForwardDrop)
                    {
                        continue;
                    }

                    float dropAnchorY = sionState.Terrain.SampleHeight(dropX, dropZ) + 0.65f;
                    var occludedDrop = new GroundDrop(96999, dropX, dropZ, null, Catalog.TouringPlasma, isContested: true);
                    sionState.GroundDrops.Add(occludedDrop);
                    _main.Camera.LookAt(new Vector3(dropX, dropAnchorY, dropZ), Vector3.Up);
                    _main.Hud.Sync(_main.Session);
                    Check(_main.Hud.LastDropBracketCount == 0 && !_main.Hud.LastHoveredDropInspectVisible,
                        $"Expected Sion building wall at {wallDist:F1}m to occlude hovered contested drop at {dropDist:F1}m, got brackets={_main.Hud.LastDropBracketCount} hover={_main.Hud.LastHoveredDropInspectVisible}");
                    sionState.GroundDrops.RemoveAt(sionState.GroundDrops.Count - 1);
                    return true;
                }
                return false;
            }

            testedOcclusion = TryTestOcclusionFrom(savedCamXform.Origin);
            if (!testedOcclusion && _main.Session is LocalArenaSession localSionSession)
            {
                float savedPx = playerSion.X;
                float savedPz = playerSion.Z;
                float savedPyaw = playerSion.Yaw;
                try
                {
                    var probeSeeds = new List<(float X, float Z)> { (-60f, 360f) };
                    if (sionState.SionMap is not null)
                    {
                        var buildings = sionState.SionMap.Buildings;
                        for (int bIdx = 0; bIdx < buildings.Count && probeSeeds.Count < 16; bIdx += Math.Max(1, buildings.Count / 64))
                        {
                            var b = buildings[bIdx];
                            if (MathF.Abs(b.CenterX) <= 450f && MathF.Abs(b.CenterZ) <= 450f && (b.RoofY - b.GroundY) >= 8f)
                            {
                                probeSeeds.Add((b.CenterX - b.HalfX - 18f, b.CenterZ));
                            }
                        }
                    }

                    for (int pIdx = 0; pIdx < probeSeeds.Count && !testedOcclusion; pIdx++)
                    {
                        var (px, pz) = sionState.FindClearDropPoint(probeSeeds[pIdx].X, probeSeeds[pIdx].Z, 5f);
                        localSionSession.Inner.SetContenderPose(playerSion.Id, px, pz, savedPyaw);
                        var probeOrigin = new Vector3(px, playerSion.Y + 2.2f, pz);
                        _main.Camera.GlobalPosition = probeOrigin;
                        testedOcclusion = TryTestOcclusionFrom(probeOrigin);
                    }
                }
                finally
                {
                    localSionSession.Inner.SetContenderPose(playerSion.Id, savedPx, savedPz, savedPyaw);
                }
            }

            _main.Camera.GlobalTransform = savedCamXform;
            _main.SetPhysicsProcess(true);
            Check(testedOcclusion, "Expected to locate a Sion static building wall for drop LOS occlusion verification");
        }

        _main.Terrain.UpdateTileLod(prevCamPos);
        Check(_main.Streets.IsBuilt && _main.Streets.StreetTileCount >= 200,
            $"Expected StreetRenderer built with >= 200 tiles, got built={_main.Streets.IsBuilt} count={_main.Streets.StreetTileCount}");
        Check(_main.Streets.ActiveTileCount > 0, $"Expected > 0 visible street tiles near spawn, got {_main.Streets.ActiveTileCount}");
        Check(_main.Streets.HasStreetPbr, "Expected StreetRenderer to bind baked 8-layer TerrainPbrLibrary Texture2DArrays");
        Check(_main.Props.IsBuilt && _main.Props.TotalPropCount >= 9000,
            $"Expected WorldPropRenderer built with >= 9000 props, got built={_main.Props.IsBuilt} count={_main.Props.TotalPropCount}");
        Check(_main.WorldCity.IsBuilt, "Expected WorldCityRenderer.IsBuilt == true");
        Check(_main.WorldCity.HasValereWallPbr, "Expected WorldCityRenderer to bind baked Valere fortress wall PBR textures");
        Check(_main.WorldCity.HasBuildingPbr, "Expected WorldCityRenderer to bind baked 10-layer building PBR Texture2DArrays");
        bool threwOnMissingWallPbr = false;
        try
        {
            WallAssemblyLibrary.LoadFromDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rtd_nonexistent_wall_material"));
        }
        catch (System.IO.DirectoryNotFoundException)
        {
            threwOnMissingWallPbr = true;
        }
        Check(threwOnMissingWallPbr, "Expected WallAssemblyLibrary.LoadFromDirectory to throw on missing material directory");
        Check(sionState.SionCity is not null && sionState.SionCity.ActiveDecomposedCellCount == 0,
            $"Expected zero decomposed wall cells on intact Sion, got {sionState.SionCity?.ActiveDecomposedCellCount ?? -1}");
        Check(!_main.FortressBreach.Visible && _main.FortressBreach.TotalVisibleMultiMeshInstances == 0,
            $"Expected FortressBreachRenderer hidden with 0 visible instances on intact walls (visible={_main.FortressBreach.Visible}, instances={_main.FortressBreach.TotalVisibleMultiMeshInstances})");

        // Verify height_joint.png G-channel matches assembly_recipe.json outer stone geometry within 1 texel (3.9 mm)
        {
            var valAssets = WallAssemblyLibrary.LoadValereOrThrow();
            var hjImg = valAssets.HeightJointTex.GetImage();
            Check(hjImg is not null && hjImg.GetWidth() >= 512 && hjImg.GetHeight() >= 512,
                $"Expected height_joint.png >= 512x512, got {hjImg?.GetWidth() ?? 0}x{hjImg?.GetHeight() ?? 0}");
            if (hjImg is not null)
            {
                int w = hjImg.GetWidth();
                int h = hjImg.GetHeight();
                int outerTotal = 0;
                int outerAligned = 0;
                for (int pid = 0; pid < valAssets.Recipe.Primitives.Length; pid++)
                {
                    var prim = valAssets.Recipe.Primitives[pid];
                    if (prim.Role != WallPrimitiveRole.OuterMoellon && prim.Role != WallPrimitiveRole.Boutisse)
                    {
                        continue;
                    }
                    outerTotal++;
                    float uMid = 0.5f * (prim.UMinM + prim.UMaxM);
                    float yMid = 0.5f * (prim.YMinM + prim.YMaxM);
                    float fx = uMid / valAssets.Recipe.CellWidthM;
                    fx -= MathF.Floor(fx);
                    float fy = -yMid / valAssets.Recipe.CellHeightM;
                    fy -= MathF.Floor(fy);
                    int px = Math.Clamp((int)MathF.Floor(fx * w), 0, w - 1);
                    int py = Math.Clamp((int)MathF.Floor(fy * h), 0, h - 1);
                    // Allow +-1 texel tolerance (3.9 mm at 2m / 512px) for chamfered perimeter transitions
                    bool hitStone = false;
                    for (int dy = -1; dy <= 1 && !hitStone; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int sx = (px + dx + w) % w;
                            int sy = (py + dy + h) % h;
                            if (hjImg.GetPixel(sx, sy).G >= 0.45f)
                            {
                                hitStone = true;
                                break;
                            }
                        }
                    }
                    if (hitStone) outerAligned++;
                }
                Check(outerTotal >= 30 && outerAligned >= outerTotal - 2,
                    $"Expected height_joint.png G-channel stone alignment within 1 texel for outer parement primitives ({outerAligned}/{outerTotal})");
            }
        }
        int expectedCgaTiles = sionState.SionMap?.Metadata.CgaTiles?.Count ?? 234;
        Check(_main.WorldCity.BuildingTileCount >= 234 && _main.WorldCity.BuildingTileCount <= 256 &&
              _main.WorldCity.BuildingTileCount == expectedCgaTiles,
            $"Expected Sion CGA building tiles in [234..256] matching metadata ({expectedCgaTiles}), got {_main.WorldCity.BuildingTileCount}");
        Check(_main.WorldCity.ActiveLod1TileCount > 0, $"Expected > 0 RCGA building tiles near Sion spawn, got {_main.WorldCity.ActiveLod1TileCount}");
        Check(_main.WorldCity.ActiveKitTileCount > 0, $"Expected > 0 CityKit CLOD kit tiles in Sion valley, got {_main.WorldCity.ActiveKitTileCount}");
        Check(_main.Foliage.Visible && _main.Foliage.IsBuilt, "Expected FoliageRenderer visible and built on Sion");
        Check(_main.Foliage.VerifyToppleMeshesHaveVertexColor(out string foliageColorErr),
            $"Expected all 21 Sion tree archetypes ToppleMesh (Intact_LOD1) to preserve COLOR flex gradient: {foliageColorErr}");
        Check(_main.Foliage.TotalTreeCount > 0 && _main.Foliage.TotalTreeCount <= SionTreeCatalog.MaxTrees,
            $"Expected Sion tree count in (0..{SionTreeCatalog.MaxTrees}], got {_main.Foliage.TotalTreeCount}");
        bool clodFoliageActive = _main.RenderRig?.ClusterLod?.IsStreamActive(ClusterStreamId.Foliage) ?? false;
        Check(clodFoliageActive,
            $"Expected active .clod Foliage stream on Sion, got clodFoliageActive={clodFoliageActive}");
        Check(_main.Foliage.TryGetToppleVisual((byte)SionTreeSpecies.PinusSylvestris, 2, out var copseToppleMesh, out _, out _, out float copseCanonH, out int copseVar) &&
              copseVar == 2 && copseCanonH >= 10f && copseToppleMesh.GetSurfaceCount() >= 2,
            "Expected FoliageRenderer.TryGetToppleVisual to expose multi-surface Variant=2 copse Intact_LOD1 mesh");
        if (sionState.SionTrees is { } sTrees)
        {
            Vector3 cPos = _main.Camera.GlobalPosition;
            SionTreePlacement? nearCopse = null;
            for (int ti = 0; ti < sTrees.Catalog.Count; ti++)
            {
                var cand = sTrees.Catalog.Trees[ti];
                float dx = cand.X - cPos.X;
                float dz = cand.Z - cPos.Z;
                if (cand.Variant == 2 && dx * dx + dz * dz <= 240f * 240f)
                {
                    nearCopse = cand;
                    break;
                }
            }
            if (nearCopse is { } nc)
            {
                _main.Arena.ConsumeEvents(
                    _main.Session,
                    new ISimEvent[]
                    {
                        new TreeStateEvent
                        {
                            TreeId = nc.TreeId,
                            State = (byte)SionTreeState.Snapped,
                            ImpactX = nc.X - 3f,
                            ImpactY = nc.Y + 1f,
                            ImpactZ = nc.Z
                        }
                    },
                    Array.Empty<FootstepPulse>(),
                    1f / 60f,
                    _main.SampleCurrentMapGroundTint);
                Check(_main.Arena.ActiveFallingTreeCount >= 1,
                    $"Expected ArenaRenderer.ActiveFallingTreeCount >= 1 after snapped copse TreeStateEvent, got {_main.Arena.ActiveFallingTreeCount}");
            }
        }

        var cam = _main.GetViewport().GetCamera3D();
        Check(cam is not null && cam.Far >= 24000f && cam.Near >= 0.50f, $"Expected Camera3D.Far >= 24000m and Near >= 0.50m on Sion, got Far={cam?.Far ?? 0f} Near={cam?.Near ?? 0f}");

        foreach (var c in sionState.Contenders)
        {
            Check(!sionState.IsSolidBuildingAtXz(c.X, c.Z, 0f), $"Contender {c.Id} spawned inside building at ({c.X:F1}, {c.Z:F1})");
        }
        foreach (var d in sionState.GroundDrops)
        {
            Check(!sionState.IsSolidBuildingAtXz(d.X, d.Z, 0f), $"GroundDrop {d.Id} spawned inside building at ({d.X:F1}, {d.Z:F1})");
        }

        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Expected 0 ThingUi diagnostics on Sion HUD, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Vector2 vpSize = GetViewport().GetVisibleRect().Size;
        Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Sion HUD panels overlapped or clipped at {vpSize}");

        var player = sionState.Contenders[0];
        float startX = player.X;
        float startZ = player.Z;
        float startTime = sionState.Time;
        _main.SetScriptedInput(new PlayerInput(
            Throttle: 1f,
            Steer: 0f,
            AimWorldX: startX + MathF.Sin(player.Yaw) * 50f,
            AimWorldZ: startZ + MathF.Cos(player.Yaw) * 50f,
            Fire: false,
            InteractPickup: false,
            Brake: false));

        for (int i = 0; i < 30; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            Check(float.IsFinite(player.X) && float.IsFinite(player.Y) && float.IsFinite(player.Z),
                $"Sion player pose non-finite at frame {i}");
            float gh = sionState.Terrain.SampleHeight(player.X, player.Z);
            Check(player.Y - player.Grid.Spec.HalfHeight >= gh - 0.8f,
                $"Sion player fell below terrain at frame {i}: bottom={player.Y - player.Grid.Spec.HalfHeight:F2}m < ground={gh:F2}m");
        }
        _main.SetScriptedInput(null);

        float endTime = sionState.Time;
        float disp = MathF.Sqrt((player.X - startX) * (player.X - startX) + (player.Z - startZ) * (player.Z - startZ));
        Check(disp > 1.5f, $"Expected player displacement > 1.5m on Sion after 30 frames, got {disp:F2}m (time={startTime:F2}->{endTime:F2}, ({startX:F2},{player.Y:F2},{startZ:F2})->({player.X:F2},{player.Z:F2}))");

        Color inBoundsTint = _main.Terrain.SampleGroundTint(player.X, player.Z);
        Color outBoundsTint = _main.Terrain.SampleGroundTint(9999f, 9999f);
        Check(float.IsFinite(inBoundsTint.R) && float.IsFinite(inBoundsTint.G) && float.IsFinite(inBoundsTint.B) && inBoundsTint.R > 0.1f,
            $"Expected valid Sion SampleGroundTint at player pos, got {inBoundsTint}");
        Check(MathF.Abs(outBoundsTint.R - 0.56f) < 0.01f && MathF.Abs(outBoundsTint.G - 0.53f) < 0.01f,
            $"Expected neutral alpine fallback tint outside Sion bounds, got {outBoundsTint}");

        // Verify Sion ground contract: immutable RSGD TIN (0 playable DEM leaves, 0 GPU scar slots)
        // or legacy heightmap crater brush + GradedTrack parity.
        float sionCpuPre = sionState.Terrain.SampleHeight(player.X, player.Z);
        sionState.Terrain.StampCrater(player.X, player.Z, radius: 5.0f, depth: 1.5f);
        _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
        if (sionState.Terrain.IsTinMode)
        {
            Check(_main.Terrain.ActiveGpuScarSlots == 0,
                $"Expected 0 active GPU scar slots on immutable Sion TIN, got {_main.Terrain.ActiveGpuScarSlots}");
            Check(_main.Terrain.VisiblePlayableLeafCount == 0,
                $"Expected 0 visible playable DEM leaves on Sion TIN, got {_main.Terrain.VisiblePlayableLeafCount}");
            Check(_main.Streets.StreetTileCount == 256,
                $"Expected 256 RSGD ground tiles in StreetRenderer, got {_main.Streets.StreetTileCount}");
            Check(_main.Streets.ActiveTileCount > 0,
                $"Expected > 0 active RSGD ground tiles in StreetRenderer, got {_main.Streets.ActiveTileCount}");
            Check(_main.Terrain.HasSionOuterDem,
                "Expected TerrainRenderer.HasSionOuterDem == true on Sion TIN (outer Alpine valley kept)");
            float sionCpuPost = sionState.Terrain.SampleHeight(player.X, player.Z);
            Check(MathF.Abs(sionCpuPost - sionCpuPre) <= 1e-3f,
                $"Expected StampCrater to leave immutable Sion TIN height invariant (pre={sionCpuPre:F4}m, post={sionCpuPost:F4}m)");
        }
        else
        {
            Check(_main.Terrain.ActiveGpuScarSlots >= 1, $"Expected >= 1 active GPU scar slot on Sion after crater, got {_main.Terrain.ActiveGpuScarSlots}");
            if (DisplayServer.GetName() != "headless")
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                Check(_main.Terrain.TrySampleBakedHeight(player.X, player.Z, out float sionGpuPost),
                    "Expected TrySampleBakedHeight to succeed on Sion crater tile");
                float sionCpuPost = sionState.Terrain.SampleHeight(player.X, player.Z);
                Check(MathF.Abs(sionGpuPost - sionCpuPost) <= 0.25f,
                    $"Expected Sion GPU crater height ({sionGpuPost:F3}m) to match CPU ({sionCpuPost:F3}m) within 0.25m");
                Check(sionGpuPost < sionCpuPre - 0.8f,
                    $"Expected Sion GPU crater height ({sionGpuPost:F3}m) to depress below pre-crater ({sionCpuPre:F3}m)");

                // Verify CPU-GPU GradedTrack parity <= 0.10m across multiple hillside brushes at t = -0.5, 0, +0.5
                if (sionState.SionMap is { Tracks.Count: > 0 } sMap)
                {
                    // Move once over Clavau hillside so steep hillside track tiles are baked in GPU cache, then restore camera
                    Vector3 savedCamPos = _main.Camera.GlobalPosition;
                    Quaternion savedCamQuat = _main.Camera.Quaternion;
                    var clavauCam = new Vector3(732.0f, 186.5f, -1208.0f);
                    _main.Camera.GlobalPosition = clavauCam;
                    _main.Camera.LookAt(new Vector3(950.0f, 175.0f, -1290.0f), Vector3.Up);
                    _main.Terrain.UpdateTileLod(clavauCam);
                    _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                    int checkedBrushes = 0;
                    float maxTrackParityErr = 0f;
                    float[] ts = { -0.5f, 0f, +0.5f };
                    foreach (var tb in sMap.Tracks.Brushes)
                    {
                        if (checkedBrushes >= 12)
                        {
                            break;
                        }
                        sionState.Terrain.MapWorldToTile(tb.X, tb.Z, out int ttx, out int ttz);
                        if (!_main.Terrain.TryGetTileDeltaTextures(ttx, ttz, out _, out _, out _, out _, out _))
                        {
                            continue;
                        }
                        float cosR = MathF.Cos(tb.RotationRad);
                        float sinR = MathF.Sin(tb.RotationRad);
                        bool brushSampled = false;
                        foreach (float t in ts)
                        {
                            float px = tb.X + t * tb.RadiusX * cosR - sinR * (tb.RadiusZ * 0.45f);
                            float pz = tb.Z + t * tb.RadiusX * sinR + cosR * (tb.RadiusZ * 0.45f);
                            float trackCpu = sionState.Terrain.SampleHeight(px, pz);
                            if (_main.Terrain.TrySampleBakedHeight(px, pz, out float trackGpu))
                            {
                                float err = MathF.Abs(trackGpu - trackCpu);
                                if (err > maxTrackParityErr) maxTrackParityErr = err;
                                Check(err <= 0.10f,
                                    $"Expected GradedTrack GPU height ({trackGpu:F3}m) to match CPU ({trackCpu:F3}m) within 0.10m at t={t:F1} ({px:F1},{pz:F1}) err={err:F4}m");
                                brushSampled = true;
                            }
                        }
                        if (brushSampled)
                        {
                            checkedBrushes++;
                        }
                    }
                    Check(checkedBrushes >= 6, $"Expected >= 6 hillside GradedTrack brushes verified on GPU, got {checkedBrushes}");
                    GD.Print($"SMOKE INFO: GradedTrack CPU-GPU parity checked={checkedBrushes} brushes (t=-0.5..+0.5), maxErr={maxTrackParityErr:F4}m");

                    _main.Camera.GlobalPosition = savedCamPos;
                    _main.Camera.Quaternion = savedCamQuat;
                    _main.Terrain.UpdateTileLod(savedCamPos);
                    _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
            }
        }

        // Verify runtime building collapse rebuilds ONLY that tile & converts footprint to walkable rubble
        if (sionState.SionCity is { } sionCity)
        {
            var bldg = sionCity.Catalog.Buildings.First(b =>
                b.MicroZone == CgaMicroZone.OldTown &&
                b.ZoneCount >= 6 &&
                MathF.Abs(b.BoundsMin.X) < 350f &&
                MathF.Abs(b.BoundsMin.Z) < 350f);
            var hitPt = new System.Numerics.Vector3(
                0.5f * (bldg.BoundsMin.X + bldg.BoundsMax.X),
                bldg.GroundY + 2.0f,
                0.5f * (bldg.BoundsMin.Z + bldg.BoundsMax.Z));
            int prevRebuilds = _main.WorldCity.TileRebuilds;
            var fracs = new List<BuildingFractureEvent>();
            var rubbles = new List<TerrainStampEvent>();
            for (int k = 0; k < 6; k++)
            {
                sionCity.ApplyBlastDamage(hitPt, 24f, 900f, fracs, rubbles);
            }
            foreach (var r in rubbles)
            {
                sionState.ApplyTerrainStamp(r, recordInLedger: true);
            }
            _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
            if (_main.WorldCity.ActiveLod1TileCount > 0 &&
                hitPt.X * hitPt.X + hitPt.Z * hitPt.Z < 350f * 350f)
            {
                Check(_main.WorldCity.TileRebuilds > prevRebuilds, "Expected WorldCityRenderer tile rebuild tracking");
                // Second collapse on a distinct near building measures warm cached rebuild latency without Tier-0 Debug JIT cold-start
                var bldg2 = sionCity.Catalog.Buildings.First(b =>
                    b.BuildingId != bldg.BuildingId &&
                    b.MicroZone == CgaMicroZone.OldTown &&
                    b.ZoneCount >= 6 &&
                    !sionCity.IsBuildingFullyCollapsed(b.BuildingId) &&
                    MathF.Abs(b.BoundsMin.X) < 350f &&
                    MathF.Abs(b.BoundsMin.Z) < 350f);
                var hitPt2 = new System.Numerics.Vector3(
                    0.5f * (bldg2.BoundsMin.X + bldg2.BoundsMax.X),
                    bldg2.GroundY + 2.0f,
                    0.5f * (bldg2.BoundsMin.Z + bldg2.BoundsMax.Z));
                // Ensure bldg2's OldTown tile is resident at LOD1 regardless of randomized perimeter spawn
                var warmCamPos = new Vector3(hitPt2.X, hitPt2.Y + 40f, hitPt2.Z);
                _main.WorldCity.Sync(sionState, warmCamPos);
                int rebuildsBeforeWarm = _main.WorldCity.TileRebuilds;
                for (int k = 0; k < 6; k++)
                {
                    sionCity.ApplyBlastDamage(hitPt2, 24f, 900f, fracs, rubbles);
                }
                _main.WorldCity.Sync(sionState, warmCamPos);
                Check(_main.WorldCity.TileRebuilds > rebuildsBeforeWarm, "Expected second tile rebuild for warm latency probe");
                Check(_main.WorldCity.LastRebuildMs < 0.8,
                    $"Expected WorldCityRenderer cached collapse rebuild < 0.8ms, got {_main.WorldCity.LastRebuildMs:F3}ms");
                GD.Print($"SMOKE INFO: WorldCityRenderer warm collapse rebuild={_main.WorldCity.LastRebuildMs:F3}ms");
                _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
            }
            Check(fracs.Count > 0, "Expected SionCityDestructionState.ApplyBlastDamage to emit BuildingFractureEvent in Smoke");

            string? breachPreviewOut = System.Environment.GetEnvironmentVariable("RTD_SMOKE_BREACH_PREVIEW");
            if (!string.IsNullOrWhiteSpace(breachPreviewOut) && DisplayServer.GetName() != "headless")
            {
                TriggerSmokeBreachPreview(sionCity, sionState, out Vector3 camPos, out Vector3 lookPt);
                _main.SetProcess(false);
                _main.SetPhysicsProcess(false);
                _main.Camera.GlobalPosition = camPos;
                _main.Camera.LookAt(lookPt, Vector3.Up);
                _main.Terrain.UpdateTileLod(camPos);
                _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
                _main.WorldCity.Sync(sionState, camPos);
                _main.Foliage.Sync(sionState, camPos);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                var img = GetViewport().GetTexture()?.GetImage();
                if (img is not null)
                {
                    var err = img.SavePng(breachPreviewOut);
                    GD.Print($"SMOKE INFO: Saved Cut 13c breach preview to {breachPreviewOut} ({img.GetWidth()}x{img.GetHeight()}, err={err})");
                }
                _main.SetPhysicsProcess(true);
                _main.SetProcess(true);
            }

            sionState.RepairArenaScars();
            _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
            _main.FortressBreach.Sync(sionState, 0f);
            RunCut18a2ValereBreachSmokeChecks(sionState);
            RunCut18b2bMultiMaterialBreachSmokeChecks(sionState);

            Check(!sionState.IsSolidBuildingAtXz(180f, 818f, 0f),
                "Expected Pont de Chandoline mid-Rhone underpass (180, 818) to be unobstructed in XZ");
            Check(!FileAccess.FileExists("res://ground_cover.gdshader"),
                "Expected obsolete res://ground_cover.gdshader to be deleted");
            int gcMmiCount = 0;
            foreach (Node ch in _main.GroundCover.GetChildren())
            {
                if (ch is MultiMeshInstance3D) gcMmiCount++;
            }
            Check(gcMmiCount == 0,
                $"Expected zero MultiMeshInstance3D children in GroundCoverRenderer, found {gcMmiCount}");
            Check(_main.GroundCover.MaxInstanceCount == GroundCoverLayout.MaxVisibleInstances && _main.GroundCover.Visible,
                $"Expected GroundCoverRenderer active on Sion (maxInstances={_main.GroundCover.MaxInstanceCount}, visible={_main.GroundCover.Visible})");
            if (RenderingServer.GetRenderingDevice() is not null)
            {
                var effects = _main.Atmosphere.WorldEnvironment.Compositor?.CompositorEffects;
                Check(effects is not null && effects.Count == 4
                    && ReferenceEquals(effects[0], _main.Atmosphere.ClusterHiZEffect)
                    && ReferenceEquals(effects[1], _main.Atmosphere.GroundCoverEffect)
                    && ReferenceEquals(effects[2], _main.Atmosphere.ContactShadowsEffect)
                    && ReferenceEquals(effects[3], _main.Atmosphere.VolumetricEffect),
                    "Expected AtmosphereSystem CompositorEffects ordered [ClusterHiZCompositorEffect (PostOpaque), GroundCoverCompositorEffect (PostOpaque), ContactShadowsCompositorEffect (PostOpaque), VolumetricCompositorEffect (PostTransparent)]");
                Check(!Godot.FileAccess.FileExists("res://shaders/hero_cliff_tess_vert.glsl"),
                    "Expected retired hero_cliff_tess_vert.glsl to be deleted");
            }

            // Cut 21a: Verify transparent glass PostAuto shelter batch and Frame-0 synchronous analytic terrain frustum culling
            Check(_main.Props.HasTransparentShelterGlass,
                "Expected WorldPropRenderer to expose transparent Alpha PostAutoShelterGlass MultiMesh batch");
            {
                bool prevP = _main.IsProcessing();
                bool prevPP = _main.IsPhysicsProcessing();
                Vector3 savedCamPos = _main.Camera.GlobalPosition;
                Basis savedCamBasis = _main.Camera.GlobalBasis;
                _main.SetProcess(false);
                _main.SetPhysicsProcess(false);

                // Teleport abruptly across opposite quadrants: Frame-0 UpdateTileLod must match Frame-1 synchronously (0 stale GetFrustum holes)
                (string Label, Vector3 Pos, Vector3 Look, int MinVis)[] frustumChecks =
                {
                    ("tourbillon_valere", new Vector3(40f, 175f, -180f), new Vector3(215f, 145f, -370f), 80),
                    ("cathedrale_old_town", new Vector3(-210f, 82f, -165f), new Vector3(-273f, 55f, -243f), 120),
                    ("stade_tourbillon", new Vector3(905f, 36f, -65f), new Vector3(1015f, 14f, -162f), 70),
                    ("sbb_rails_perrons", new Vector3(-152f, 14.5f, 524f), new Vector3(-285f, 8.0f, 524f), 70),
                };
                foreach (var fc in frustumChecks)
                {
                    _main.Camera.GlobalPosition = fc.Pos;
                    _main.Camera.LookAt(fc.Look, Vector3.Up);
                    _main.Terrain.UpdateTileLod(fc.Pos);
                    int frame0Vis = _main.Terrain.VisibleLeafCount;
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    _main.Terrain.UpdateTileLod(fc.Pos);
                    int frame1Vis = _main.Terrain.VisibleLeafCount;
                    Check(frame0Vis == frame1Vis,
                        $"Cut 21a analytic frustum mismatch on {fc.Label}: Frame-0 vis={frame0Vis} != Frame-1 vis={frame1Vis}");
                    Check(frame0Vis >= fc.MinVis,
                        $"Cut 21a analytic frustum culled too aggressively on {fc.Label}: vis={frame0Vis} < {fc.MinVis}");
                }

                _main.Camera.GlobalPosition = savedCamPos;
                _main.Camera.GlobalBasis = savedCamBasis;
                _main.Terrain.UpdateTileLod(savedCamPos);
                _main.SetPhysicsProcess(prevPP);
                _main.SetProcess(prevP);
            }

            string? cut13e1PreviewDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT13E1_PREVIEW_DIR");
            if (!string.IsNullOrWhiteSpace(cut13e1PreviewDir) && DisplayServer.GetName() != "headless")
            {
                System.IO.Directory.CreateDirectory(cut13e1PreviewDir);
                (string FileName, Vector3 CamPos, Vector3 LookPt)[] poses =
                {
                    ("tourbillon_valere.png", new Vector3(40f, 175f, -180f), new Vector3(215f, 145f, -370f)),
                    ("cathedrale_old_town.png", new Vector3(-210f, 82f, -165f), new Vector3(-273f, 55f, -243f)),
                    ("pont_de_chandoline.png", new Vector3(35f, 22f, 745f), new Vector3(195f, 16f, 820f)),
                    ("clavau_terraces.png", new Vector3(720f, 195f, -1155f), new Vector3(752f, 168f, -1238f)),
                    ("stade_tourbillon.png", new Vector3(905f, 36f, -65f), new Vector3(1015f, 14f, -162f)),
                };
                bool prevHudVis = _main.Hud.Visible;
                _main.Hud.Visible = false;
                _main.SetProcess(false);
                _main.SetPhysicsProcess(false);
                foreach (var pose in poses)
                {
                    _main.Camera.GlobalPosition = pose.CamPos;
                    _main.Camera.LookAt(pose.LookPt, Vector3.Up);
                    _main.Terrain.UpdateTileLod(pose.CamPos);
                    _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
                    _main.WorldCity.Sync(sionState, pose.CamPos);
                    _main.Foliage.Sync(sionState, pose.CamPos);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    var img = GetViewport().GetTexture()?.GetImage();
                    if (img is not null)
                    {
                        string outPath = System.IO.Path.Combine(cut13e1PreviewDir, pose.FileName);
                        var err = img.SavePng(outPath);
                        GD.Print($"SMOKE INFO: Saved Cut 13e-1 preview {outPath} ({img.GetWidth()}x{img.GetHeight()}, err={err})");
                    }
                }
                _main.SetPhysicsProcess(true);
                _main.SetProcess(true);
                _main.Hud.Visible = prevHudVis;
            }
            string? cut13e2PreviewDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT13E2_PREVIEW_DIR");
            if (!string.IsNullOrWhiteSpace(cut13e2PreviewDir) && DisplayServer.GetName() != "headless")
            {
                System.IO.Directory.CreateDirectory(cut13e2PreviewDir);
                // Stamp a combat crater on Rue du Grand-Pont carriageway centerline (-183.0, -278.0) so urban asphalt deformation is proven visually
                sionState.Terrain.StampCrater(-183.0f, -278.0f, radius: 3.4f, depth: 1.1f);
                (string FileName, Vector3 CamPos, Vector3 LookPt)[] poses2 =
                {
                    ("urban_grand_pont_crater.png", new Vector3(-181.0f, 43.2f, -254.0f), new Vector3(-181.5f, 38.0f, -310.0f)),
                    ("clavau_guerite_flag_tracks.png", new Vector3(732.0f, 186.5f, -1208.0f), new Vector3(752.0f, 174.5f, -1238.0f)),
                    ("clavau_guerite_look_sw.png", new Vector3(756.5f, 179.2f, -1242.5f), new Vector3(450.0f, 88.0f, -720.0f)),
                    ("gare_rails_bus_shelter.png", new Vector3(-343.0f, 11.2f, 416.0f), new Vector3(-339.5f, 8.6f, 434.0f)),
                    ("sbb_rails_perrons.png", new Vector3(-152.0f, 14.5f, 524.0f), new Vector3(-285.0f, 8.0f, 524.0f)),
                };
                bool prevHudVis = _main.Hud.Visible;
                _main.Hud.Visible = false;
                _main.SetProcess(false);
                _main.SetPhysicsProcess(false);
                foreach (var pose in poses2)
                {
                    _main.Camera.GlobalPosition = pose.CamPos;
                    _main.Camera.LookAt(pose.LookPt, Vector3.Up);
                    _main.Terrain.UpdateTileLod(pose.CamPos);
                    _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
                    _main.WorldCity.Sync(sionState, pose.CamPos);
                    _main.Streets.Sync(sionState, _main.Terrain, pose.CamPos);
                    _main.Foliage.Sync(sionState, pose.CamPos);
                    _main.Props.Sync(sionState, pose.CamPos);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    var img = GetViewport().GetTexture()?.GetImage();
                    if (img is not null)
                    {
                        string outPath = System.IO.Path.Combine(cut13e2PreviewDir, pose.FileName);
                        var err = img.SavePng(outPath);
                        GD.Print($"SMOKE INFO: Saved Cut 13e-2 preview {outPath} ({img.GetWidth()}x{img.GetHeight()}, err={err})");
                    }
                }
                sionState.RepairArenaScars();
                _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
                _main.Streets.Sync(sionState, _main.Terrain, _main.Camera.GlobalPosition);
                _main.SetPhysicsProcess(true);
                _main.SetProcess(true);
                _main.Hud.Visible = prevHudVis;
            }
        }

        await VerifyCut24a1AsyncStreamingAndGlbParityAsync(sionState);
        await VerifyCut24a2DestructionBudgetAndShelterFilterAsync(sionState);

        GD.Print($"SMOKE INFO: Sion verified (terrainTiles={_main.Terrain.BakedTileCount}, gpuScarSlots={_main.Terrain.ActiveGpuScarSlots}, streetTiles={_main.Streets.ActiveTileCount}/{_main.Streets.StreetTileCount}, props={_main.Props.VisiblePropCount}/{_main.Props.TotalPropCount}, bldgTiles={_main.WorldCity.BuildingTileCount}, rcga={_main.WorldCity.ActiveLod1TileCount}, kit={_main.WorldCity.ActiveKitTileCount}, cityRebuilds={_main.WorldCity.TileRebuilds}, trees={_main.Foliage.TotalTreeCount}, clodFoliage={clodFoliageActive}, stumps={_main.Foliage.VisibleStumpCount}, archetypes={_main.Foliage.ArchetypeCount}, disp={disp:F2}m, tint=({inBoundsTint.R:F2},{inBoundsTint.G:F2},{inBoundsTint.B:F2}))");
    }

    private async Task VerifyCut24a1AsyncStreamingAndGlbParityAsync(MatchState sionState)
    {
        if (sionState.SionMap is null)
        {
            Check(false, "Cut 24a-1: SionMap missing in VerifySionMapAsync");
            return;
        }

        // 1. Verify CityKit CLOD stream is active and obsolete city_lod2_*.glb are gone
        string tilesDir = System.IO.Path.Combine(sionState.SionMap.DirectoryPath, "tiles");
        int legacyLod2Count = System.IO.Directory.Exists(tilesDir)
            ? System.IO.Directory.GetFiles(tilesDir, "city_lod2_*.glb").Length
            : 0;
        Check(legacyLod2Count == 0, $"cut-vg1: expected 0 legacy city_lod2_*.glb files, found {legacyLod2Count}");
        bool clodCityRcgaActive = _main.RenderRig?.ClusterLod?.IsStreamActive(ClusterStreamId.CityRcga) ?? false;
        Check(clodCityRcgaActive,
            $"cut-v3: expected active .clod CityRcga v3 stream on Sion, got clodCityRcgaActive={clodCityRcgaActive}");
        bool clodCityKitActive = _main.RenderRig?.ClusterLod?.IsStreamActive(ClusterStreamId.CityKit) ?? false;
        Check(clodCityKitActive,
            $"cut-vg1: expected active .clod CityKit stream on Sion, got clodCityKitActive={clodCityKitActive}");

        await VerifyRigidClodSectionsTaaAsync(sionState.SionMap.DirectoryPath);

        // 2. Verify budgeted async streaming (SynchronousStreaming = false) + FlushPendingTilesSync
        var asyncCity = new WorldCityRenderer
        {
            Name = "SmokeAsyncWorldCity",
            SynchronousStreaming = false
        };
        var asyncStreets = new StreetRenderer
        {
            Name = "SmokeAsyncStreets",
            SynchronousStreaming = false
        };
        _main.AddChild(asyncCity);
        _main.AddChild(asyncStreets);
        try
        {
            asyncCity.SetDemContext(_main.Terrain.SionDemTex, _main.Terrain.SionDemMinY, _main.Terrain.SionDemScaleSpan, _main.Terrain.SionDemGridRes, _main.Terrain.MapSizeMeters);
            var vantage = new Vector3(0f, 140f, 0f);
            int maxCityUploadsSeen = 0;
            int maxStreetUploadsSeen = 0;

            for (int f = 0; f < 24; f++)
            {
                asyncCity.Sync(sionState, vantage);
                asyncStreets.Sync(sionState, _main.Terrain, vantage);
                Check(asyncCity.LastFrameUploadCount <= WorldCityRenderer.MaxUploadsPerFrame,
                    $"Cut 24a-1: async WorldCity uploaded {asyncCity.LastFrameUploadCount} > cap {WorldCityRenderer.MaxUploadsPerFrame} on frame {f}");
                Check(asyncStreets.LastFrameUploadCount <= StreetRenderer.MaxUploadsPerFrame,
                    $"Cut 24a-1: async StreetRenderer uploaded {asyncStreets.LastFrameUploadCount} > cap {StreetRenderer.MaxUploadsPerFrame} on frame {f}");
                if (asyncCity.LastFrameUploadCount > maxCityUploadsSeen) maxCityUploadsSeen = asyncCity.LastFrameUploadCount;
                if (asyncStreets.LastFrameUploadCount > maxStreetUploadsSeen) maxStreetUploadsSeen = asyncStreets.LastFrameUploadCount;
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            int asyncCityUploads = asyncCity.StagedUploadCount;
            int asyncStreetUploads = asyncStreets.StagedUploadCount;
            Check(asyncStreetUploads >= 4,
                $"Cut 24a-1: expected async StreetRenderer to stage & upload >= 4 tiles over 24 frames, got {asyncStreetUploads}");

            asyncCity.FlushPendingTilesSync(sionState, vantage);
            asyncStreets.FlushVisibleTilesSync(sionState, _main.Terrain, vantage);
            Check(asyncCity.ActiveLod1TileCount >= 20 && asyncCity.ActiveKitTileCount >= 20,
                $"cut-vg1: expected FlushPendingTilesSync to populate >= 20 horizon RCGA+kit tiles from aerial vantage, got rcga={asyncCity.ActiveLod1TileCount} kit={asyncCity.ActiveKitTileCount}");
            Check(asyncStreets.ActiveTileCount >= 8,
                $"Cut 24a-1: expected FlushVisibleTilesSync to populate >= 8 street tiles from aerial vantage, got {asyncStreets.ActiveTileCount}");

            GD.Print($"SMOKE INFO: Cut 24a-1 / cut-vg1 verified (legacyLod2={legacyLod2Count}, asyncCityUploads={asyncCityUploads} maxPerFrame={maxCityUploadsSeen} maxSingleMs={asyncCity.MaxSingleUploadMs:F2}, asyncStreetUploads={asyncStreetUploads} maxPerFrame={maxStreetUploadsSeen}, flushCity={asyncCity.ActiveLod1TileCount}rcga/{asyncCity.ActiveKitTileCount}kit, flushStreets={asyncStreets.ActiveTileCount})");
        }
        finally
        {
            asyncCity.QueueFree();
            asyncStreets.QueueFree();
        }
    }

    private async Task VerifyRigidClodSectionsTaaAsync(string? sionDirOverride)
    {
        if (string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ClusterLodRenderer? clod = _main.RenderRig?.ClusterLod;
        Check(clod is not null, "Cut 4b: expected RenderRig.ClusterLod != null");
        if (clod is null)
        {
            return;
        }

        string sionDir = !string.IsNullOrWhiteSpace(sionDirOverride)
            ? sionDirOverride
            : ProjectSettings.GlobalizePath("res://../assets/maps/sion");
        string clodPath = System.IO.Path.Combine(sionDir, "city_kit.clod");
        string metaPath = System.IO.Path.Combine(sionDir, "city_kit_meta.json");
        Check(System.IO.File.Exists(clodPath) && System.IO.File.Exists(metaPath),
            $"Cut 4b: missing rigid-section test assets '{clodPath}' / '{metaPath}'");
        if (!System.IO.File.Exists(clodPath) || !System.IO.File.Exists(metaPath))
        {
            return;
        }

        Viewport vp = _main.Camera.GetViewport();
        bool prevTaa = vp.UseTaa;
        Transform3D prevCamXf = _main.Camera.GlobalTransform;
        bool prevHudVis = _main.Hud.Visible;
        bool prevProc = _main.IsProcessing();
        bool prevPhys = _main.IsPhysicsProcessing();

        vp.UseTaa = true;
        _main.SetProcess(false);
        _main.SetPhysicsProcess(false);
        _main.Hud.Visible = false;

        // Place camera looking at 5 rigid sections hovering cleanly in front of the camera
        Vector3 anchor = _main.Camera.GlobalPosition + new Vector3(0f, 18f, 0f);
        _main.Camera.GlobalPosition = anchor + new Vector3(0f, 4f, 14f);
        _main.Camera.LookAt(anchor + new Vector3(0f, 1.5f, 0f), Vector3.Up);

        bool mounted = clod.MountRigidSectionLibrary(clodPath, metaPath, pinAllPages: true);
        Check(mounted, "Cut 4b: MountRigidSectionLibrary(city_kit.clod) failed");
        Check(clod.SupportsIndirectMotionVectors,
            "Cut 4b: expected SupportsIndirectMotionVectors == true on Godot 4.9 (fa7cb732)");
        Check(clod.IsStreamActive(ClusterStreamId.RigidSections),
            "Cut 4b: expected ClusterStreamId.RigidSections to be active after mount");

        try
        {
            var updates = new RigidSectionTransformUpdate[5];
            var tints = new System.Numerics.Vector4[]
            {
                new(0.85f, 0.30f, 0.25f, 1f),
                new(0.25f, 0.78f, 0.35f, 1f),
                new(0.25f, 0.48f, 0.90f, 1f),
                new(0.92f, 0.76f, 0.22f, 1f),
                new(0.85f, 0.30f, 0.85f, 1f)
            };

            const int totalFrames = 14;
            for (int f = 0; f < totalFrames; f++)
            {
                bool stationaryTail = f >= totalFrames - 2;
                if (!stationaryTail)
                {
                    float t = f * 0.16f;
                    for (int i = 0; i < 4; i++)
                    {
                        float x = (i - 1.5f) * 3.8f + MathF.Sin(t + i * 0.9f) * 0.75f;
                        float y = 0.5f + MathF.Cos(t * 1.2f + i) * 0.35f;
                        float z = -1.0f + (i % 2) * 1.2f;
                        float yaw = t * (0.9f + i * 0.25f);
                        float pitch = MathF.Sin(t + i) * 0.2f;
                        var m = System.Numerics.Matrix4x4.CreateFromYawPitchRoll(yaw, pitch, 0f)
                            * System.Numerics.Matrix4x4.CreateTranslation(anchor.X + x, anchor.Y + y, anchor.Z + z);
                        updates[i] = new RigidSectionTransformUpdate(
                            sectionId: (uint)(100 + i),
                            archetypeIndex: (uint)i,
                            transform: m,
                            customData: tints[i],
                            flags: 0u,
                            teleport: false);
                    }

                    // 5th section teleports every 4 frames with Teleport=true (zero velocity)
                    bool doTeleport = (f > 0) && (f % 4 == 0);
                    float tpX = ((f / 4) % 2 == 0) ? -5.0f : 5.0f;
                    var mTp = System.Numerics.Matrix4x4.CreateFromYawPitchRoll(0.3f * (f / 4), 0f, 0f)
                        * System.Numerics.Matrix4x4.CreateTranslation(anchor.X + tpX, anchor.Y + 3.8f, anchor.Z - 2.5f);
                    updates[4] = new RigidSectionTransformUpdate(
                        sectionId: 104u,
                        archetypeIndex: 4u,
                        transform: mTp,
                        customData: tints[4],
                        flags: 1u,
                        teleport: doTeleport);

                    clod.SetRigidSectionTransforms(updates, clearMissing: true);
                    Check(clod.MountedRigidSectionCount == 5,
                        $"Cut 4b: expected MountedRigidSectionCount == 5 on frame {f}, got {clod.MountedRigidSectionCount}");
                }

                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                // Capture screenshot on frame 9 (mid-motion right after a teleport frame 8) if requested
                if (f == 9)
                {
                    foreach (string arg in OS.GetCmdlineUserArgs())
                    {
                        const string prefix = "--rigid-clod-screenshot=";
                        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            string outPath = arg[prefix.Length..];
                            Image img = vp.GetTexture().GetImage();
                            Error err = img.SavePng(outPath);
                            Check(err == Error.Ok, $"Cut 4b: failed to save rigid CLOD TAA screenshot to '{outPath}': {err}");
                            GD.Print($"SMOKE INFO: Saved Cut 4b rigid CLOD TAA screenshot {outPath} ({img.GetWidth()}x{img.GetHeight()}, err={err})");
                            break;
                        }
                    }
                }
            }

            GD.Print($"SMOKE INFO: Cut 4b RigidSections TAA verified (supportsIndirectMv={clod.SupportsIndirectMotionVectors}, sections={clod.MountedRigidSectionCount}, frames={totalFrames}, useTaa={vp.UseTaa})");
        }
        finally
        {
            clod.UnmountRigidSectionLibrary();
            Check(clod.MountedRigidSectionCount == 0,
                $"Cut 4b: expected MountedRigidSectionCount == 0 after unmount, got {clod.MountedRigidSectionCount}");
            Check(!clod.IsStreamActive(ClusterStreamId.RigidSections),
                "Cut 4b: expected ClusterStreamId.RigidSections inactive after unmount");
            vp.UseTaa = prevTaa;
            _main.Camera.GlobalTransform = prevCamXf;
            _main.Hud.Visible = prevHudVis;
            _main.SetProcess(prevProc);
            _main.SetPhysicsProcess(prevPhys);
        }
    }

    private async Task VerifyCut24a2DestructionBudgetAndShelterFilterAsync(MatchState sionState)
    {
        var sionCity = sionState.SionCity;
        if (sionState.SionMap is null || sionCity is null)
        {
            Check(false, "Cut 24a-2: SionMap/SionCity missing in VerifySionMapAsync");
            return;
        }

        var testPrecip = new GpuWeatherPrecipitation { Name = "Cut24a2PrecipProbe" };
        var liveCity = new WorldCityRenderer { Name = "Cut24a2BudgetCityProbe", SynchronousStreaming = true };
        AddChild(testPrecip);
        AddChild(liveCity);
        try
        {
            // 1. Verify GpuWeatherPrecipitation skips shelter sweep on distant (>600m) collapse and refreshes on local (<72m) collapse
            Vector3 camPos = new(0f, 40f, 0f);
            Vector3 camFwd = new(0f, 0f, -1f);
            var rain = new WeatherState { PrecipitationIntensity = 0.8f, RainMix = 0.0f };
            testPrecip.UpdateWeather(rain, camPos, camFwd, sionCity);
            int updatesAfterInit = testPrecip.ShelterMaskUpdates;
            Check(updatesAfterInit == 1, $"Cut 24a-2: expected initial ShelterMaskUpdates == 1, got {updatesAfterInit}");

            float boxX = camPos.X + camFwd.X * 14f;
            float boxZ = camPos.Z + camFwd.Z * 14f;
            CgaBuildingMeta farBldg = default;
            bool foundFar = false;
            CgaBuildingMeta nearBldg = default;
            bool foundNear = false;
            var buildings = sionCity.Catalog.Buildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b.ZoneCount == 0) continue;
                float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                float dist = MathF.Sqrt((cx - boxX) * (cx - boxX) + (cz - boxZ) * (cz - boxZ));
                if (!foundFar && dist >= 650f)
                {
                    farBldg = b;
                    foundFar = true;
                }
                else if (!foundNear && dist <= 64f)
                {
                    nearBldg = b;
                    foundNear = true;
                }
                if (foundFar && foundNear) break;
            }
            Check(foundFar && foundNear, $"Cut 24a-2: failed to find far ({foundFar}) and near ({foundNear}) Sion buildings for shelter test");

            if (foundFar)
            {
                Check(sionCity.ApplyFractureState(farBldg.BuildingId, 1UL, 1UL), "Cut 24a-2: far building fracture expected true");
                testPrecip.UpdateWeather(rain, camPos, camFwd, sionCity);
                Check(testPrecip.ShelterMaskUpdates == updatesAfterInit,
                    $"Cut 24a-2: distant (>650m) collapse triggered unexpected shelter sweep ({testPrecip.ShelterMaskUpdates} != {updatesAfterInit})");
            }
            if (foundNear)
            {
                Check(sionCity.ApplyFractureState(nearBldg.BuildingId, 1UL, 1UL), "Cut 24a-2: near building fracture expected true");
                testPrecip.UpdateWeather(rain, camPos, camFwd, sionCity);
                Check(testPrecip.ShelterMaskUpdates == updatesAfterInit + 1,
                    $"Cut 24a-2: local (<64m) collapse did not trigger shelter sweep ({testPrecip.ShelterMaskUpdates} != {updatesAfterInit + 1})");
            }

            sionCity.RepairAll();

            // 2. Verify WorldCityRenderer live-mode destruction budget caps rebuilds at 1 tile/frame across a multi-tile barrage
            Vector3 budgetCam = new(0f, 60f, 0f);
            liveCity.FlushPendingTilesSync(sionState, budgetCam);
            liveCity.SynchronousStreaming = false;

            var distinctTileBldgs = new List<CgaBuildingMeta>(4);
            var usedTiles = new HashSet<int>();
            for (int i = 0; i < buildings.Count && distinctTileBldgs.Count < 4; i++)
            {
                var b = buildings[i];
                if (b.ZoneCount == 0) continue;
                float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                if (cx * cx + cz * cz > 360f * 360f) continue;
                int tIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                if (usedTiles.Add(tIdx))
                {
                    distinctTileBldgs.Add(b);
                }
            }
            Check(distinctTileBldgs.Count == 4, $"Cut 24a-2: expected 4 distinct nearby Sion tiles for barrage budget test, got {distinctTileBldgs.Count}");

            foreach (var b in distinctTileBldgs)
            {
                sionCity.ApplyFractureState(b.BuildingId, 1UL, 1UL);
            }

            int rebuildsBefore = liveCity.TileRebuilds;
            int maxDestructPerFrame = 0;
            for (int f = 0; f < 30 && (liveCity.TileRebuilds - rebuildsBefore) < 4; f++)
            {
                liveCity.Sync(sionState, budgetCam);
                Check(liveCity.LastFrameDestructionRebuilds <= WorldCityRenderer.MaxDestructionRebuildsPerFrame,
                    $"Cut 24a-2: live WorldCity rebuilt {liveCity.LastFrameDestructionRebuilds} destruction tiles > cap {WorldCityRenderer.MaxDestructionRebuildsPerFrame} on frame {f}");
                if (liveCity.LastFrameDestructionRebuilds > maxDestructPerFrame) maxDestructPerFrame = liveCity.LastFrameDestructionRebuilds;
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            int totalRebuilt = liveCity.TileRebuilds - rebuildsBefore;
            Check(totalRebuilt == 4, $"Cut 24a-2: expected all 4 dirty barrage tiles to converge asynchronously with <=1 rebuild/frame, got {totalRebuilt}");

            // 3. Verify an AllCollapsed close tile NEVER starves PatchMesh rebuilds on a farther damaged tile
            sionCity.RepairAll();
            Vector3 starveCam = new(0f, 60f, 0f);
            liveCity.FlushPendingTilesSync(sionState, starveCam);
            liveCity.SynchronousStreaming = false;

            // Pick tile A = (7, 7) (adjacent to origin, d2 == 0 at origin corner) and tile B = (8, 7) (also within 140m)
            int tileATx = 7, tileATz = 7;
            int tileBTx = 8, tileBTz = 7;
            var idsA = sionCity.Catalog.GetBuildingIdsForTile(tileATx, tileATz);
            var idsB = sionCity.Catalog.GetBuildingIdsForTile(tileBTx, tileBTz);
            Check(idsA.Count > 0 && idsB.Count > 0, "Cut 24a-2: expected populated adjacent tiles (7,7) and (8,7) for starvation check");

            // Place camera slightly inside tile (7,7) so tile A is strictly closer than tile B, both within 140m range
            starveCam = new Vector3(-20f, 60f, -20f);
            // Collapse EVERY building in tile A -> tile A becomes AllCollapsed = true
            for (int i = 0; i < idsA.Count; i++)
            {
                ushort bid = (ushort)idsA[i];
                var bm = sionCity.Catalog.Buildings[bid];
                ulong allMask = bm.ZoneCount >= 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
                sionCity.ApplyFractureState(bid, allMask, allMask);
            }
            // Partially damage 1 building in tile B (NOT AllCollapsed)
            ushort partialBid = (ushort)idsB[0];
            sionCity.ApplyFractureState(partialBid, 1UL, 1UL);

            int starvePatchRebuilds = 0;
            for (int f = 0; f < 60 && starvePatchRebuilds == 0; f++)
            {
                liveCity.Sync(sionState, starveCam);
                Check(liveCity.LastFrameDestructionRebuilds <= WorldCityRenderer.MaxDestructionRebuildsPerFrame,
                    $"Cut 24a-2: live WorldCity rebuilt {liveCity.LastFrameDestructionRebuilds} destruction tiles > cap {WorldCityRenderer.MaxDestructionRebuildsPerFrame} on starve frame {f}");
                starvePatchRebuilds += liveCity.LastFrameDestructionRebuilds;
                if (starvePatchRebuilds == 0)
                {
                    System.Threading.Thread.Sleep(5);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
            }
            Check(starvePatchRebuilds >= 1,
                $"Cut 24a-2: AllCollapsed close tile (7,7) starved PatchMesh rebuild on farther damaged tile (8,7) (patchRebuilds={starvePatchRebuilds})");

            GD.Print($"SMOKE INFO: Cut 24a-2 verified (shelterInit={updatesAfterInit}, shelterAfterFar={updatesAfterInit}, shelterAfterNear={testPrecip.ShelterMaskUpdates}, barrageRebuilt={totalRebuilt}/4, maxDestructPerFrame={maxDestructPerFrame}, starvePatchRebuilds={starvePatchRebuilds})");
        }
        finally
        {
            sionCity.RepairAll();
            testPrecip.QueueFree();
            liveCity.QueueFree();
        }
    }

    private async Task VerifySionClodCut2Async()
    {
        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
        Check(_main.Failure is null, $"Sion Reset failed: {_main.Failure}");
        if (_main.Failure is not null || _main.Session.ViewState is not { } sionState)
        {
            return;
        }

        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        await VerifyCut24a1AsyncStreamingAndGlbParityAsync(sionState);

        if (_main.RenderRig?.ClusterLod is { } clod)
        {
            int freeSlots = clod.MaxAtlasSlots - clod.ResidentPageCount;
            GD.Print($"SMOKE INFO: Cut2 ClusterLod stats: rcgaActive={clod.IsStreamActive(ClusterStreamId.CityRcga)}, kitActive={clod.IsStreamActive(ClusterStreamId.CityKit)}, loadedClusters={clod.LoadedClusterCount}, loadedPages={clod.LoadedPageCount}, pinned={clod.PinnedPageCount}, resident={clod.ResidentPageCount}, maxSlots={clod.MaxAtlasSlots}, freeSlots={freeSlots}, evictions={clod.EvictionCount}, kitBays={clod.MountedCityKitBayCount}");
        }

        string? breachDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_BREACH_DIR");
        if (!string.IsNullOrWhiteSpace(breachDir) &&
            DisplayServer.GetName() != "headless" &&
            sionState.SionCity is { } sionCity)
        {
            System.IO.Directory.CreateDirectory(breachDir);
            // Pick a kit-eligible multi-bay Place de la Planta perimeter building and breach one cell on a plaza-facing segment
            var kitBatch = SionTileMeshStaging.BuildCityKitBatch(sionCity.Catalog);
            ushort targetBid = 0;
            byte targetZone = 0;
            byte targetSeg = 0;
            WallBaySegment targetSegData = default;
            float bestPlazaScore = float.MaxValue;
            var plazaCenter = new Vector2(-240f, -100f);

            for (int bi = 0; bi < sionCity.Catalog.Buildings.Count; bi++)
            {
                ushort bid = (ushort)bi;
                int bStart = kitBatch.BuildingBayStart[bid];
                int bCount = kitBatch.BuildingBayCount[bid];
                if (bStart < 0 || bCount < 6) continue;

                var bm = sionCity.Catalog.Buildings[bid];
                if (bm.BoundsMin.X < -650f || bm.BoundsMax.X > 650f ||
                    bm.BoundsMin.Z < -650f || bm.BoundsMax.Z > 650f)
                    continue;

                for (byte z = 0; z < bm.ZoneCount; z++)
                {
                    if (!sionCity.Catalog.TryGetConstructiveZoneData(bid, z, out var zData) || zData.Segments.Length < 2)
                        continue;
                    int zBays = 0;
                    for (int k = 0; k < bCount; k++)
                        if (kitBatch.Bays[bStart + k].ZoneIndex == z) zBays++;
                    if (zBays < 6) continue;

                    for (byte si = 0; si < zData.Segments.Length; si++)
                    {
                        var seg = zData.Segments[si];
                        if ((seg.UMax - seg.UMin) < 7.5f || (seg.YTop - seg.YBot) < 2.5f) continue;
                        // Prefer segments whose outward ray [4m..155m] is completely clear of other buildings
                        float midU = 0.5f * (seg.UMin + seg.UMax);
                        var midPt = seg.LocalToWorld(midU, 0.5f * (seg.YBot + seg.YTop), 0f);
                        bool rayClear = true;
                        for (float d = 4f; d <= 155f; d += 4f)
                        {
                            float px = midPt.X + seg.N_Out.X * d;
                            float pz = midPt.Z + seg.N_Out.Z * d;
                            float py = midPt.Y + d * 0.12f;
                            for (int obi = 0; obi < sionCity.Catalog.Buildings.Count; obi++)
                            {
                                var ob = sionCity.Catalog.Buildings[obi];
                                if (px >= ob.BoundsMin.X - 1f && px <= ob.BoundsMax.X + 1f &&
                                    pz >= ob.BoundsMin.Z - 1f && pz <= ob.BoundsMax.Z + 1f &&
                                    py <= ob.BoundsMax.Y + 1f)
                                {
                                    rayClear = false;
                                    break;
                                }
                            }
                            if (!rayClear) break;
                        }
                        if (!rayClear) continue;
                        float distSq = new Vector2(midPt.X, midPt.Z).DistanceSquaredTo(plazaCenter);
                        if (distSq < bestPlazaScore)
                        {
                            bestPlazaScore = distSq;
                            targetBid = bid;
                            targetZone = z;
                            targetSeg = si;
                            targetSegData = seg;
                        }
                    }
                }
            }

            Check(bestPlazaScore < float.MaxValue, "Expected a Place de la Planta kit-covered multi-bay building for live breach test");
            var cellKey = new WallCellKey(targetBid, targetZone, targetSeg, 0, 0);
            Check(sionCity.ApplyWallCellMissingMask(in cellKey, 0xFFFF_FFFF_FFFF_FFFFUL, 0xFFFF_FFFF_FFFF_FFFFUL),
                $"Expected ApplyWallCellMissingMask to breach bldg={targetBid} zone={targetZone} seg={targetSeg}");
            Check(sionCity.HasBuildingDecomposedCells(targetBid),
                $"Expected live breach on building {targetBid} to decompose cells");

            float segMidU = 0.5f * (targetSegData.UMin + targetSegData.UMax);
            var segWorld = targetSegData.LocalToWorld(segMidU, 0.5f * (targetSegData.YBot + targetSegData.YTop), 0f);
            float wCx = segWorld.X;
            float wCz = segWorld.Z;
            float wCy = segWorld.Y;
            Vector2 toPlaza = new Vector2(targetSegData.N_Out.X, targetSegData.N_Out.Z).Normalized();

            _main.SetProcess(false);
            _main.SetPhysicsProcess(false);
            _main.Hud.Visible = false;
            if (_main.RenderRig?.ClusterLod is { } syncClod)
            {
                syncClod.SynchronousStreaming = true;
            }

            (string tag, float dist, float hOff)[] views =
            {
                ("breach_20m", 20f, 4f),
                ("breach_90m", 90f, 10f),
                ("breach_150m", 150f, 18f)
            };
            foreach (var (tag, dist, hOff) in views)
            {
                Vector3 camPos = new(wCx + toPlaza.X * dist, wCy + hOff, wCz + toPlaza.Y * dist);
                Vector3 lookPt = new(wCx, wCy + 1.5f, wCz);
                _main.Camera.GlobalPosition = camPos;
                _main.Camera.LookAt(lookPt, Vector3.Up);
                _main.Terrain.UpdateTileLod(camPos);
                _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
                _main.WorldCity.Sync(sionState, camPos);
                _main.Foliage.Sync(sionState, camPos);
                for (int f = 0; f < 6; f++)
                {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                var img = GetViewport().GetTexture()?.GetImage();
                if (img is not null)
                {
                    string outPng = System.IO.Path.Combine(breachDir, $"{tag}.png");
                    var err = img.SavePng(outPng);
                    GD.Print($"SMOKE INFO: Saved {tag} (bid={targetBid} zone={targetZone} seg={targetSeg}) to {outPng} (err={err})");
                }
            }
            sionState.RepairArenaScars();
            _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
            _main.SetPhysicsProcess(true);
            _main.SetProcess(true);
        }
    }

    private void TriggerSmokeBreachPreview(SionCityDestructionState sionCity, MatchState sionState, out Vector3 camPos, out Vector3 lookPt)
    {
        var breachBldg = sionCity.Catalog.Buildings.First(b =>
            b.MicroZone == CgaMicroZone.OldTown &&
            b.ZoneCount >= 8 &&
            MathF.Abs(b.BoundsMin.X) < 350f &&
            MathF.Abs(b.BoundsMin.Z) < 350f);
        var bZones = sionCity.Catalog.GetZonesForBuilding(breachBldg.BuildingId);
        CgaZoneMeta targetBay = bZones[0];
        for (int zi = 0; zi < bZones.Length; zi++)
        {
            if (bZones[zi].Kind == CgaZoneKind.WallBay && bZones[zi].BoundsMin.Y <= breachBldg.GroundY + 7.5f)
            {
                targetBay = bZones[zi];
                break;
            }
        }
        float bCx = 0.5f * (breachBldg.BoundsMin.X + breachBldg.BoundsMax.X);
        float bCz = 0.5f * (breachBldg.BoundsMin.Z + breachBldg.BoundsMax.Z);
        float wCx = 0.5f * (targetBay.BoundsMin.X + targetBay.BoundsMax.X);
        float wCz = 0.5f * (targetBay.BoundsMin.Z + targetBay.BoundsMax.Z);
        float wCy = 0.5f * (targetBay.BoundsMin.Y + targetBay.BoundsMax.Y);
        float dx = wCx - bCx;
        float dz = wCz - bCz;
        float dLen = MathF.Max(0.1f, MathF.Sqrt(dx * dx + dz * dz));
        float ox = dx / dLen;
        float oz = dz / dLen;

        var bPt = new System.Numerics.Vector3(wCx, wCy, wCz);
        var bFracs = new List<BuildingFractureEvent>();
        var bRub = new List<TerrainStampEvent>();
        for (int k = 0; k < 8; k++)
        {
            sionCity.ApplyBlastDamage(bPt, 3.8f, 950f, bFracs, bRub);
        }
        foreach (var r in bRub)
        {
            sionState.ApplyTerrainStamp(r, recordInLedger: true);
        }
        var breachEvents = new List<ISimEvent>(bFracs.Count + bRub.Count);
        foreach (var bf in bFracs) breachEvents.Add(bf);
        foreach (var br in bRub) breachEvents.Add(br);
        _main.Arena.ConsumeEvents(_main.Session, breachEvents, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);

        camPos = new Vector3(wCx + ox * 28f, wCy + 6.5f, wCz + oz * 28f);
        lookPt = new Vector3(wCx - ox * 2f, wCy + 1.0f, wCz - oz * 2f);
    }

    private async Task VerifyOrbitalDropSequenceAsync(bool isHeadless)
    {
        var podTpl = _main.Arena.AssetCache.GetOrLoadDropPod();
        Check(podTpl.CoreMesh.GetSurfaceCount() == 1, $"Expected single-surface DropPod CoreMesh, got {podTpl.CoreMesh.GetSurfaceCount()}");
        Check(podTpl.PetalMesh.GetSurfaceCount() == 1, $"Expected single-surface DropPod PetalMesh, got {podTpl.PetalMesh.GetSurfaceCount()}");
        Check(podTpl.PetalLocalTransforms.Length == 4, $"Expected 4 DropPod petal transforms, got {podTpl.PetalLocalTransforms.Length}");
        Check(podTpl.Size.Y >= 4.0f && podTpl.Size.Y <= 5.2f, $"Unexpected DropPod height {podTpl.Size.Y:F2}m");

        // Verify COLOR_0 weathering exists on both CoreMesh and PetalMesh
        var coreArr = podTpl.CoreMesh.SurfaceGetArrays(0);
        var petalArr = podTpl.PetalMesh.SurfaceGetArrays(0);
        Check(coreArr.Count > (int)Mesh.ArrayType.Color && coreArr[(int)Mesh.ArrayType.Color].VariantType == Variant.Type.PackedColorArray,
            "DropPod CoreMesh missing COLOR_0 weathering array");
        Check(petalArr.Count > (int)Mesh.ArrayType.Color && petalArr[(int)Mesh.ArrayType.Color].VariantType == Variant.Type.PackedColorArray,
            "DropPod PetalMesh missing COLOR_0 weathering array");

        int bucketsBefore = _main.Arena.PartPool.BucketCount;
        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: false);
        Check(_main.Failure is null, $"Sion Orbital Reset failed: {_main.Failure}");
        if (_main.Failure is not null)
        {
            return;
        }

        _main.SetPhysicsProcess(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var session = _main.Session;
        var player = session.LocalContender;
        Check(player.Lifecycle == ContenderLifecycle.Deploying && player.IsInDropPod,
            $"Expected player to start Deploying in DropPod, got {player.Lifecycle}");
        Check(!player.IsGroundedActive, "Expected player IsGroundedActive == false while inside DropPod");
        Check(session.ActivePods.Count >= 44, $"Expected >= 44 Wave 0 active pods (34 gear + 12 contenders), got {session.ActivePods.Count}");
        var pVisDeploying = _main.Arena.GetContenderVisual(player.Id);
        Check(pVisDeploying is null || !pVisDeploying.Root.Visible, "Expected ground vehicle visual hidden while inside DropPod");

        _main.Arena.Sync(session, 0.1f, 1f / 60f, 1f);
        int bucketsDuringDrop = _main.Arena.PartPool.BucketCount;
        Check(bucketsDuringDrop <= bucketsBefore + 2,
            $"Expected DropPod to add <= 2 MultiMeshPartPool buckets (Core + Petal), delta={bucketsDuringDrop - bucketsBefore}");

        bool sawRetroBurn = false;
        bool sawFreefallBowShockAligned = false;
        bool sawLateRetroBurnRighted = false;
        bool sawGearEarlyTouchdown = false;
        bool sawWideDropFov = false;
        int touchdownTick = -1;
        int debrisAtTouchdown = 0;

        // Cut 37p2 unit checks for ResolvePodVisualUp and ComputePodVisualRotation
        {
            Vector3 vel43 = new(77f, -82f, 0f);
            Vector3 up43 = ArenaRenderer.ResolvePodVisualUp(OrbitalPodPhase.Freefall, 0f, 300f, vel43);
            float tilt43 = Mathf.RadToDeg(MathF.Acos(Math.Clamp(up43.Dot(Vector3.Up), -1f, 1f)));
            Check(up43.Dot(-vel43.Normalized()) >= 0.9999f && MathF.Abs(tilt43 - 43.2f) < 0.5f,
                $"Expected Freefall (77,-82,0) podUp ~43.2 deg aligned to -vel, got {tilt43:F2} deg");

            Vector3 vel64 = new(168f, -82f, 0f);
            Vector3 up64 = ArenaRenderer.ResolvePodVisualUp(OrbitalPodPhase.Freefall, 0f, 300f, vel64);
            float tilt64 = Mathf.RadToDeg(MathF.Acos(Math.Clamp(up64.Dot(Vector3.Up), -1f, 1f)));
            Check(up64.Dot(-vel64.Normalized()) >= 0.9999f && MathF.Abs(tilt64 - 64.0f) < 0.5f,
                $"Expected Freefall (168,-82,0) podUp ~64.0 deg aligned to -vel, got {tilt64:F2} deg");

            float[] testYaws = { 0f, MathF.PI * 0.5f, MathF.PI };
            (float tx, float tz)[] invertedTilts = { (-0.22f, 0.22f), (0.22f, -0.22f) };
            foreach (float testYaw in testYaws)
            {
                foreach (var (tx, tz) in invertedTilts)
                {
                    var sysQ = System.Numerics.Quaternion.CreateFromYawPitchRoll(testYaw, tx, tz);
                    Quaternion simQ = new(sysQ.X, sysQ.Y, sysQ.Z, sysQ.W);
                    Quaternion visQ = ArenaRenderer.ComputePodVisualRotation(simQ, testYaw, up64);
                    Basis visBasis = new(visQ);
                    float axisDot = visBasis.Y.Normalized().Dot(up64);
                    Check(axisDot >= 0.9998f,
                        $"Expected ComputePodVisualRotation Basis.Y invariant to yaw={testYaw:F2} tilt=({tx},{tz}), dot={axisDot:F6}");
                    Vector3 headingZ = ArenaRenderer.ShortestArcQuat(up64, Vector3.Up) * visBasis.Z;
                    float gotYaw = MathF.Atan2(headingZ.X, headingZ.Z);
                    float yawErr = MathF.Abs(Mathf.Wrap(gotYaw - testYaw, -MathF.PI, MathF.PI));
                    Check(yawErr < 1e-3f,
                        $"Expected ComputePodVisualRotation to preserve yaw={testYaw:F3}, got {gotYaw:F3} (err={yawErr:F5})");
                }
            }

            Vector3 upBurn0 = ArenaRenderer.ResolvePodVisualUp(OrbitalPodPhase.RetroBurn, 0f, 80f, vel43);
            Check(up43.Dot(upBurn0) >= 0.999999f,
                $"Expected C0 continuity at Freefall->RetroBurn BurnElapsed=0, dot={up43.Dot(upBurn0):F6}");

            Vector3 upLateImmunity = ArenaRenderer.ResolvePodVisualUp(OrbitalPodPhase.RetroBurn, 0.45f, 3.0f, new Vector3(7.4f, -2.2f, 0f));
            Check(upLateImmunity.Dot(Vector3.Up) >= 0.9999f,
                $"Expected late RetroBurn (BurnElapsed=0.45s) upright immunity to (7.4,-2.2,0), dot={upLateImmunity.Dot(Vector3.Up):F6}");
        }

        Check(session.ViewState.SquadSize == 3, $"Expected Solo Sion default SquadSize == 3, got {session.ViewState.SquadSize}");

        _main.SetScriptedInput(new PlayerInput(
            Throttle: 1f,
            Steer: 0f,
            AimWorldX: player.X,
            AimWorldZ: player.Z + 120f,
            Fire: false,
            InteractPickup: false,
            Brake: false));

        for (int tick = 0; tick < 2000; tick++)
        {
            var tickInp = _main.Session.LocalContender.IsInDropPod
                ? new PlayerInput(1f, 0f, player.X, player.Z + 120f, false, false, false)
                : new PlayerInput(1f, 0f, player.X, player.Z + 60f, false, false, false);

            session.SubmitLocalInput(in tickInp, isPhysicsTick: true);
            _main.Arena.Sync(session, (tick + 1) / 60f, 1f / 60f, 1f);

            var evs = new List<ISimEvent>(32);
            session.DrainSimEvents(evs);
            _main.Arena.ConsumeEvents(session, evs, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            _main.CameraJuice.ConsumeEvents(evs, session.LocalContenderId, new System.Numerics.Vector3(player.X, player.Y, player.Z), session);

            OrbitalPodPhase podPhase = OrbitalPodPhase.Freefall;
            float dropHorizSpeed = player.Speed;
            if (player.IsInDropPod)
            {
                foreach (var pod in session.ActivePods)
                {
                    if (pod.PodKind == OrbitalPodKind.Contender && pod.ContenderId == player.Id)
                    {
                        podPhase = pod.Phase;
                        dropHorizSpeed = MathF.Sqrt(pod.VelX * pod.VelX + pod.VelZ * pod.VelZ);
                        if (pod.Phase == OrbitalPodPhase.Freefall && dropHorizSpeed >= 40f &&
                            _main.Arena.PodBowShockMultimesh is { } bowMm &&
                            session.TryGetInterpolatedPodPose(pod.PodId, 1f, out var pSysPos, out var pSysRot, out var pSysVel))
                        {
                            Vector3 playerPodPos = new(pSysPos.X, pSysPos.Y, pSysPos.Z);
                            Vector3 podVel = new(pSysVel.X, pSysVel.Y, pSysVel.Z);
                            Vector3 expectedUp = -podVel.Normalized();
                            if (!isHeadless)
                            {
                                int instCount = bowMm.VisibleInstanceCount;
                                for (int bi = 0; bi < instCount; bi++)
                                {
                                    Transform3D bowXf = bowMm.GetInstanceTransform(bi);
                                    if (bowXf.Origin.DistanceTo(playerPodPos) < 0.5f)
                                    {
                                        Vector3 bowUp = bowXf.Basis.Y.Normalized();
                                        float alignDot = bowUp.Dot(expectedUp);
                                        float tiltDeg = Mathf.RadToDeg(MathF.Acos(Math.Clamp(bowUp.Dot(Vector3.Up), -1f, 1f)));
                                        Check(alignDot >= 0.9998f,
                                            $"Expected Freefall bow-shock Basis.Y within 1 deg of -podVel.Normalized(), dot={alignDot:F6}");
                                        Check(tiltDeg >= 25f,
                                            $"Expected Freefall bow-shock tilt >= 25 deg at horizSpeed={dropHorizSpeed:F1}, got {tiltDeg:F2} deg");
                                        sawFreefallBowShockAligned = true;
                                        break;
                                    }
                                }
                            }
                            else if (bowMm.VisibleInstanceCount > 0)
                            {
                                Quaternion simQ = new(pSysRot.X, pSysRot.Y, pSysRot.Z, pSysRot.W);
                                Vector3 podUp = ArenaRenderer.ResolvePodVisualUp(pod.Phase, pod.BurnElapsed, pod.LastAgl, podVel);
                                Quaternion visQ = ArenaRenderer.ComputePodVisualRotation(simQ, pod.Yaw, podUp);
                                Vector3 bowUp = new Basis(visQ).Y.Normalized();
                                float alignDot = bowUp.Dot(expectedUp);
                                float tiltDeg = Mathf.RadToDeg(MathF.Acos(Math.Clamp(bowUp.Dot(Vector3.Up), -1f, 1f)));
                                Check(alignDot >= 0.9998f,
                                    $"Expected Freefall pod visual Basis.Y within 1 deg of -podVel.Normalized(), dot={alignDot:F6}");
                                Check(tiltDeg >= 25f,
                                    $"Expected Freefall pod visual tilt >= 25 deg at horizSpeed={dropHorizSpeed:F1}, got {tiltDeg:F2} deg");
                                sawFreefallBowShockAligned = true;
                            }
                        }
                        if (pod.Phase == OrbitalPodPhase.RetroBurn)
                        {
                            sawRetroBurn = true;
                            if (pod.BurnElapsed >= 0.42f)
                            {
                                Vector3 podVel = new(pod.VelX, pod.VelY, pod.VelZ);
                                Vector3 rightedUp = ArenaRenderer.ResolvePodVisualUp(pod.Phase, pod.BurnElapsed, pod.LastAgl, podVel);
                                float upDot = rightedUp.Dot(Vector3.Up);
                                Check(upDot >= 0.9998f,
                                    $"Expected late RetroBurn (BurnElapsed={pod.BurnElapsed:F3}s) podUp righted to Vector3.Up, dot={upDot:F6}");
                                sawLateRetroBurnRighted = true;
                            }
                        }
                        break;
                    }
                }
            }
            _main.CameraJuice.Update(1f / 60f, dropHorizSpeed, player.Grid.Spec.IsVtol, player.IsInDropPod, podPhase);
            if (player.IsInDropPod && (CameraJuiceState.BaseFovDeg + _main.CameraJuice.FovOffsetDeg) >= 80f)
            {
                sawWideDropFov = true;
            }

            _main.Audio.UpdateFrame(session, evs, Array.Empty<FootstepPulse>(), _main.Camera.GlobalPosition, 1f / 60f, 1f);
            _main.Hud.Sync(session);

            if (!sawGearEarlyTouchdown && session.ViewState.GroundDrops.Count >= 30 && player.IsInDropPod)
            {
                sawGearEarlyTouchdown = true;
            }

            if (!player.IsInDropPod && touchdownTick < 0 && player.IsGroundedActive)
            {
                touchdownTick = tick;
                debrisAtTouchdown = _main.Arena.Debris.ActiveCount;
                break;
            }
        }

        Check(sawGearEarlyTouchdown, $"Expected >= 30 Wave 0 gear drops on ground while player still in pod (drops={session.ViewState.GroundDrops.Count}, inPod={player.IsInDropPod})");
        Check(sawRetroBurn, "Expected local player pod to enter RetroBurn phase");
        Check(sawFreefallBowShockAligned, "Expected Freefall bow-shock instance matching playerPodPos aligned with -podVel at horizSpeed >= 40 m/s");
        Check(sawLateRetroBurnRighted, "Expected late RetroBurn (BurnElapsed >= 0.42s) podUp righted to Vector3.Up");
        Check(sawWideDropFov, $"Expected wide drop-camera FOV >= 80 deg during Freefall, peak offset={_main.CameraJuice.FovOffsetDeg:F2}");
        Check(touchdownTick > 720 && touchdownTick < 1140, $"Expected Sion 1080m player pod touchdown in (720, 1140) ticks, got {touchdownTick}");
        Check(debrisAtTouchdown >= 4, $"Expected >= 4 blown-off petals in DebrisSystem on touchdown, got {debrisAtTouchdown}");
        Check(VehicleVisualInstance.PerfMaterialDupCount == 0, $"Expected 0 material duplicates during orbital drop, got {VehicleVisualInstance.PerfMaterialDupCount}");

        var pVisLanded = _main.Arena.GetContenderVisual(player.Id);
        Check(pVisLanded is not null && pVisLanded.Root.Visible, "Expected player ground chassis visual visible immediately on touchdown");

        // Verify post-touchdown ground driving works cleanly
        float landX = player.X;
        float landZ = player.Z;
        for (int t = 0; t < 30; t++)
        {
            var driveInp = new PlayerInput(1f, 0f, player.X, player.Z + 60f, false, false, false);
            session.SubmitLocalInput(in driveInp, isPhysicsTick: true);
        }
        float postDisp = MathF.Sqrt((player.X - landX) * (player.X - landX) + (player.Z - landZ) * (player.Z - landZ));
        Check(postDisp > 1.5f, $"Expected post-touchdown driving displacement > 1.5m over 30 ticks, got {postDisp:F2}m");

        _main.SetScriptedInput(null);
        _main.SetPhysicsProcess(true);

        GD.Print($"SMOKE INFO: Cut 6b OrbitalDrop verified (touchdownTick={touchdownTick}, debris={debrisAtTouchdown}, postDisp={postDisp:F2}m, bucketsDelta={bucketsDuringDrop - bucketsBefore}, matDups={VehicleVisualInstance.PerfMaterialDupCount}, bowAligned={sawFreefallBowShockAligned}, lateRetroRighted={sawLateRetroBurnRighted})");
    }

    private async Task VerifyCut7bModularOrdnanceAsync()
    {
        var cache = _main.Arena.AssetCache;
        var partPool = _main.Arena.PartPool;

        // 1. All 16 modular weapon sub-parts loaded with single-surface COLOR_0 meshes and required sockets
        Check(cache.WeaponParts.Count == 16, $"Expected 16 cached modular weapon parts, got {cache.WeaponParts.Count}");
        foreach (string pid in VehicleAssetCache.ExpectedWeaponPartIds)
        {
            var wp = cache.GetOrLoadWeaponPart(pid);
            Check(wp.SingleSurfaceMesh.GetSurfaceCount() == 1,
                $"Expected 1 surface on modular part '{pid}', got {wp.SingleSurfaceMesh.GetSurfaceCount()}");
            var arr = wp.SingleSurfaceMesh.SurfaceGetArrays(0);
            Check(arr.Count > (int)Mesh.ArrayType.Color && arr[(int)Mesh.ArrayType.Color].VariantType == Variant.Type.PackedColorArray,
                $"Modular part '{pid}' missing COLOR_0 attribute");
            if (wp.Slot == "receiver")
            {
                Check(wp.SocketsLocal.ContainsKey("barrel") && wp.SocketsLocal.ContainsKey("feed"),
                    $"Receiver '{pid}' missing barrel/feed sockets");
            }
            else if (wp.Slot == "barrel")
            {
                Check(wp.SocketsLocal.ContainsKey("muzzle"), $"Barrel '{pid}' missing muzzle socket");
            }
            else if (wp.Slot == "muzzle")
            {
                Check(wp.SocketsLocal.ContainsKey("muzzle_tip"), $"Muzzle '{pid}' missing muzzle_tip socket");
            }
        }

        // 2. Mount 50 distinct procedural weapons across all 5 manufacturers & 20 archetypes -> <= 16 new PartPool buckets, 0 matDups
        VehicleVisualInstance.PerfMaterialDupCount = 0;
        var testVis = VehicleVisualInstance.Create(cache, "anvil", VehicleVisualRole.Player);
        AddChild(testVis.Root);
        var testGrid = Catalog.CreateWithDefaultLoadout(Catalog.Anvil);
        string? weaponHpId = null;
        for (int i = 0; i < testGrid.Spec.Hardpoints.Length; i++)
        {
            if (testGrid.Spec.Hardpoints[i].Kind == HardpointKind.Weapon &&
                testGrid.Spec.Hardpoints[i].Height >= 2)
            {
                weaponHpId = testGrid.Spec.Hardpoints[i].Id;
                break;
            }
        }
        Check(weaponHpId is not null, "Expected Anvil to have a 1x2 weapon hardpoint for modular assembly test");

        // Pre-warm baseline Anvil chassis/cell buckets in PartPool so bucketDelta measures ONLY modular weapon parts
        if (weaponHpId is not null)
        {
            testGrid.Mounted.RemoveAll(m => m.HardpointId == weaponHpId);
        }
        testVis.SyncMountedGear(testGrid);
        partPool.BeginFrame(null);
        testVis.SubmitToPool(partPool);
        partPool.EndFrame();
        int bucketsBefore = partPool.BucketCount;

        partPool.BeginFrame(null);
        if (weaponHpId is not null)
        {
            for (int w = 0; w < 50; w++)
            {
                byte mfg = (byte)(w % 5);
                byte arch = (byte)(mfg * 4 + (w % 4));
                var pSpec = ProceduralWeaponGenerator.Generate(new ProceduralWeaponKey((ulong)(0xA100 + w), mfg, arch, (byte)(w & 3), 0));
                testGrid.Mounted.RemoveAll(m => m.HardpointId == weaponHpId);
                Check(testGrid.TryMount(pSpec.Module, weaponHpId), $"Failed to mount procedural weapon '{pSpec.DisplayName}' on '{weaponHpId}'");
                testVis.SyncMountedGear(testGrid);
                testVis.SubmitToPool(partPool);

                if (w < 5)
                {
                    bool hasAim = testVis.TryGetMountedWeaponCentroidsInModel(weaponHpId, "muzzle", "receiver", out Vector3 frontC, out Vector3 rearC);
                    Check(hasAim && (frontC.Z > rearC.Z + 0.35f),
                        $"Expected modular weapon '{pSpec.DisplayName}' muzzle ({frontC}) forward of receiver ({rearC})");
                }
            }
        }
        partPool.EndFrame();

        int bucketDelta = partPool.BucketCount - bucketsBefore;
        Check(bucketDelta <= 16, $"Expected 50 procedural weapons to add <= 16 PartPool buckets, added {bucketDelta}");
        Check(VehicleVisualInstance.PerfMaterialDupCount == 0, $"Expected 0 material duplications, got {VehicleVisualInstance.PerfMaterialDupCount}");
        Check(CountMeshInstances(testVis.Root) == 0, $"Expected 0 MeshInstance3D children on modular vehicle rig, got {CountMeshInstances(testVis.Root)}");

        // Verify shearing a modular weapon hardpoint spawns all 4 sub-parts into DebrisSystem
        if (weaponHpId is not null)
        {
            var testDebris = new DebrisSystem { Name = "SmokeModularShearDebris" };
            AddChild(testDebris);
            var hp = testGrid.FindHardpoint(weaponHpId)!;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    testGrid.Armor[hp.X + dx, hp.Y + dy] = 0f;
                }
            }
            testVis.SyncDamageAndHeat(testGrid, testDebris, Vector3.Zero);
            Check(testDebris.ActiveCount >= 4, $"Expected >= 4 sheared modular sub-parts in DebrisSystem, got {testDebris.ActiveCount}");
            testDebris.QueueFree();
        }
        testVis.Root.QueueFree();

        // 3. Procedural weapon GroundDrops render with modular parts & clean up on pickup
        _main.Reset(77, ArenaMapKind.Desert, skipInitialDrop: true);
        _main.SetPhysicsProcess(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var state = _main.Session.ViewState;
        var player = _main.Session.LocalContender;
        int dropsBefore = state.GroundDrops.Count;
        _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f, 1f);
        int trackedBefore = _main.Arena.ActiveDropVisualCount;

        var procDrops = new List<GroundDrop>(5);
        for (int m = 0; m < 5; m++)
        {
            var pSpec = ProceduralWeaponGenerator.RollForManufacturer((ManufacturerId)m, tier: 2, seed: (ulong)(0x7700 + m));
            var gd = new GroundDrop(95000 + m, player.X + 4f + m * 6f, player.Z + 8f, null, pSpec.Module);
            state.GroundDrops.Add(gd);
            procDrops.Add(gd);
        }
        _main.Arena.Sync(_main.Session, 1.1f, 1f / 60f, 1f);
        Check(_main.Arena.ActiveDropVisualCount == trackedBefore + 5,
            $"Expected {trackedBefore + 5} tracked drops after adding 5 mfg drops, got {_main.Arena.ActiveDropVisualCount}");

        // 4. HUD 6 chrome panels, 2-line Borderlands tooltips (Garage + Hover + Pickup Prompt), zero overlap at 1280x720
        var sabotDream = ProceduralWeaponGenerator.CreateDreamSabotSled();
        var droneDream = ProceduralWeaponGenerator.CreateDreamLoiteringDrone();
        var mirvDream = ProceduralWeaponGenerator.CreateDreamMirvMineBlanket();

        var pGrid = player.Grid;
        string? pWeaponHp = null;
        HardpointSpec? pWeaponHpSpec = null;
        for (int i = 0; i < pGrid.Spec.Hardpoints.Length; i++)
        {
            if (pGrid.Spec.Hardpoints[i].Kind == HardpointKind.Weapon && pGrid.Spec.Hardpoints[i].Height >= 2)
            {
                pWeaponHp = pGrid.Spec.Hardpoints[i].Id;
                pWeaponHpSpec = pGrid.Spec.Hardpoints[i];
                break;
            }
        }
        if (pWeaponHp is not null && pWeaponHpSpec is not null)
        {
            pGrid.Mounted.RemoveAll(m => m.HardpointId == pWeaponHp);
            Check(pGrid.TryMount(sabotDream.Module, pWeaponHp), "Expected Dream Sabot Sled to mount on player");
            var prevMouse = Input.MouseMode;
            Input.MouseMode = Input.MouseModeEnum.Visible;
            pGrid.Cargo.Clear();
            Check(pGrid.TryAddCargo(mirvDream.Module), "Expected MIRV Mine Blanket added to cargo #0 for hover-preview test");
            if (!_main.Hud.GarageExpanded) _main.Hud.ToggleGarage();
            _main.Hud._Input(new InputEventMouseMotion { Position = new Vector2(1200f, 360f) });
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.GarageDetailsText.Contains("CHASSIS OVERVIEW")
                && _main.Hud.GarageDetailsText.Contains("COND:")
                && _main.Hud.GarageDetailsText.Contains("THRUST:")
                && _main.Hud.GarageDetailsText.Contains("MOUNTED:"),
                $"Expected Garage details to show Chassis Overview when unfocused, got: {_main.Hud.GarageDetailsText}");

            _main.Hud.SimulateCellHover(new Vector2I(pWeaponHpSpec.X, pWeaponHpSpec.Y), pWeaponHpSpec);
            _main.Hud.Sync(_main.Session);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            Check(_main.Hud.HbCanvas.LastQuadCount > 50,
                $"Expected Hud.HbCanvas.LastQuadCount > 50 in Garage mode, got {_main.Hud.HbCanvas.LastQuadCount}");
            Check(_main.Hud.GarageDetailsText.Contains(sabotDream.ManufacturerLabel)
                && _main.Hud.GarageDetailsText.Contains("DAMAGE:")
                && _main.Hud.GarageDetailsText.Contains("RANGE:")
                && _main.Hud.GarageDetailsText.Contains(sabotDream.SummaryLine2),
                $"Expected Garage Inspector Card to preview hovered hardpoint (manufacturer + DAMAGE/RANGE + SummaryLine2), got: {_main.Hud.GarageDetailsText}");

            // Hover-stability check: hovering a long-description procedural cargo item updates GarageDetailsText
            // and unhovering falls back to selected item, with 0.0f Y/height shift across consecutive Hud.Sync frames
            Rect2 blBase = _main.Hud.BottomLeftPanelRect;
            Rect2 schBase = _main.Hud.Schematic.GetGlobalRect();
            Rect2 c0Base = _main.Hud.GetCargoRowRectForTest(0);
            Check(c0Base.Size.Y > 10f, $"Expected valid cargo row #0 rect in TAB Garage, got {c0Base}");

            _main.Hud.SimulateCellHover(null, null);
            _main.Hud._Input(new InputEventMouseMotion { Position = c0Base.GetCenter() });
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.GarageDetailsText.Contains(mirvDream.ManufacturerLabel)
                && _main.Hud.GarageDetailsText.Contains("DAMAGE:")
                && _main.Hud.GarageDetailsText.Contains("RANGE:")
                && _main.Hud.GarageDetailsText.Contains(mirvDream.SummaryLine2),
                $"Expected Garage Inspector Card to preview hovered procedural cargo item, got: {_main.Hud.GarageDetailsText}");
            Check(_main.Hud.BottomLeftPanelRect == blBase
                && _main.Hud.Schematic.GetGlobalRect() == schBase
                && _main.Hud.GetCargoRowRectForTest(0) == c0Base,
                $"Expected byte-identical Garage layout on cargo hover: bl={_main.Hud.BottomLeftPanelRect} vs {blBase}, sch={_main.Hud.Schematic.GetGlobalRect()} vs {schBase}, c0={_main.Hud.GetCargoRowRectForTest(0)} vs {c0Base}");

            // Select cargo #0 then unhover -> GarageDetailsText must fall back to selected item with 0.0f layout shift
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = c0Base.GetCenter() });
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = c0Base.GetCenter() });
            _main.Hud._Input(new InputEventMouseMotion { Position = new Vector2(blBase.End.X + 80f, blBase.Position.Y) });
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.GarageDetailsText.Contains(mirvDream.ManufacturerLabel)
                && _main.Hud.GarageDetailsText.Contains("DAMAGE:")
                && _main.Hud.GarageDetailsText.Contains("RANGE:")
                && _main.Hud.GarageDetailsText.Contains(mirvDream.SummaryLine2),
                $"Expected Garage Inspector Card to fall back to selected cargo item on unhover, got: {_main.Hud.GarageDetailsText}");
            Check(_main.Hud.BottomLeftPanelRect == blBase
                && _main.Hud.Schematic.GetGlobalRect() == schBase
                && _main.Hud.GetCargoRowRectForTest(0) == c0Base,
                $"Expected byte-identical Garage layout on unhover fallback: bl={_main.Hud.BottomLeftPanelRect} vs {blBase}, sch={_main.Hud.Schematic.GetGlobalRect()} vs {schBase}, c0={_main.Hud.GetCargoRowRectForTest(0)} vs {c0Base}");

            long garageGcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 16; f++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long garageGcDelta = GC.GetAllocatedBytesForCurrentThread() - garageGcBefore;
            Check(garageGcDelta == 0, $"Expected 0 B steady-state Hud.Sync x16 in Garage mode, got {garageGcDelta} B");
            if (DisplayServer.GetName() != "headless")
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                Check(_main.Hud.HbCanvas.LastDrawCallCount == 1,
                    $"Expected 1 HbGpuCanvas draw call in Garage Inspector mode, got {_main.Hud.HbCanvas.LastDrawCallCount}");
            }

            pGrid.Cargo.Clear();
            Input.MouseMode = prevMouse;

            // Check nearby pickup prompt 2-line display
            var nearbyDrop = new GroundDrop(95999, player.X + 1.0f, player.Z + 1.0f, null, droneDream.Module);
            state.GroundDrops.Add(nearbyDrop);
            _main.Hud.Sync(_main.Session);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(_main.Hud.PromptLabelText.Contains(droneDream.ManufacturerLabel) && _main.Hud.PromptLabelText.Contains('\n'),
                $"Expected 2-line pickup prompt with manufacturer & summary, got: {_main.Hud.PromptLabelText}");

            Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
                $"Expected 0 ThingUi diagnostics on Procedural Tooltip HUD, got {_main.ThingUi.LastFrameDiagnosticsCount}");
            Vector2 vpSize = GetViewport().GetVisibleRect().Size;
            Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"HUD overlapped or clipped with procedural tooltip at {vpSize}");

            nearbyDrop.PickedUp = true;
            state.GroundDrops.Remove(nearbyDrop);
            if (_main.Hud.GarageExpanded) _main.Hud.ToggleGarage();
        }

        for (int i = 0; i < procDrops.Count; i++) procDrops[i].PickedUp = true;
        state.GroundDrops.RemoveRange(dropsBefore, procDrops.Count);
        _main.Arena.Sync(_main.Session, 1.2f, 1f / 60f, 1f);
        Check(_main.Arena.ActiveDropVisualCount == trackedBefore,
            $"Expected ActiveDropVisualCount to return to {trackedBefore} after Cut 7b drop cleanup, got {_main.Arena.ActiveDropVisualCount}");

        // 5. ClientOrdnanceMirror + Haven MWO Audio Hooks across Sabot, Loitering Drone, and MIRV Mines
        var localSession = (_main.Session as LocalArenaSession)!;
        var sim = localSession.Inner;
        for (int cIdx = 1; cIdx < sim.State.Contenders.Count; cIdx++)
        {
            sim.SetContenderPose(cIdx, 480f + cIdx * 12f, 480f);
        }
        int enemyIdx = sim.State.SquadSize > 1 ? sim.State.SquadSize : 1;
        sim.SetContenderPose(0, 0f, 0f, 0f);
        sim.SetContenderPose(enemyIdx, 0f, 125f, MathF.PI); // target Anvil/rival 125m ahead (non-ally)

        int audioShotsBefore = _main.Audio.Total3DPlaysRequested;
        bool sawMirrorRocket = false;
        bool sawSabotTransition = false;
        bool sawMirrorDrone = false;
        bool sawMirrorMines = false;

        // 5a: Sabot Rocket Sled
        if (pWeaponHp is not null)
        {
            pGrid.Mounted.RemoveAll(m => m.HardpointId == pWeaponHp);
            pGrid.TryMount(sabotDream.Module, pWeaponHp);
            for (int t = 0; t < 35; t++)
            {
                var inp = new PlayerInput(0f, 0f, 0f, 125f, Fire: t == 0, InteractPickup: false, Brake: true);
                _main.Session.SubmitLocalInput(in inp, isPhysicsTick: true);
                var evs = new List<ISimEvent>(16);
                _main.Session.DrainSimEvents(evs);
                for (int e = 0; e < evs.Count; e++)
                {
                    if (evs[e] is OrdnanceNodeEvent oe && (OrdnanceEventKind)oe.Kind == OrdnanceEventKind.StageTransition)
                    {
                        sawSabotTransition = true;
                    }
                }
                _main.Arena.Sync(_main.Session, 2.0f + t / 60f, 1f / 60f, 1f);
                _main.Arena.ConsumeEvents(_main.Session, evs, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
                _main.Audio.UpdateFrame(_main.Session, evs, Array.Empty<FootstepPulse>(), _main.Camera.GlobalPosition, 1f / 60f, 1f);
                if (_main.Arena.OrdnanceMirror.ActiveCount > 0) sawMirrorRocket = true;
            }

            // 5b: Loitering Laser Drone
            pGrid.Mounted.RemoveAll(m => m.HardpointId == pWeaponHp);
            pGrid.TryMount(droneDream.Module, pWeaponHp);
            for (int t = 0; t < 95; t++)
            {
                var inp = new PlayerInput(0f, 0f, 0f, 125f, Fire: t == 0, InteractPickup: false, Brake: true);
                _main.Session.SubmitLocalInput(in inp, isPhysicsTick: true);
                var evs = new List<ISimEvent>(16);
                _main.Session.DrainSimEvents(evs);
                _main.Arena.Sync(_main.Session, 3.0f + t / 60f, 1f / 60f, 1f);
                _main.Arena.ConsumeEvents(_main.Session, evs, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
                _main.Audio.UpdateFrame(_main.Session, evs, Array.Empty<FootstepPulse>(), _main.Camera.GlobalPosition, 1f / 60f, 1f);
                if (t > 70 && _main.Arena.OrdnanceMirror.ActiveCount > 0) sawMirrorDrone = true;
            }

            // 5c: MIRV Minefield Blanket
            pGrid.Mounted.RemoveAll(m => m.HardpointId == pWeaponHp);
            pGrid.TryMount(mirvDream.Module, pWeaponHp);
            for (int t = 0; t < 160; t++)
            {
                var inp = new PlayerInput(0f, 0f, 0f, 85f, Fire: t == 0, InteractPickup: false, Brake: true);
                _main.Session.SubmitLocalInput(in inp, isPhysicsTick: true);
                var evs = new List<ISimEvent>(32);
                _main.Session.DrainSimEvents(evs);
                _main.Arena.Sync(_main.Session, 5.0f + t / 60f, 1f / 60f, 1f);
                _main.Arena.ConsumeEvents(_main.Session, evs, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
                _main.Audio.UpdateFrame(_main.Session, evs, Array.Empty<FootstepPulse>(), _main.Camera.GlobalPosition, 1f / 60f, 1f);
                if (_main.Arena.OrdnanceMirror.ActiveCount >= 6) sawMirrorMines = true;
            }
        }

        Check(sawMirrorRocket && sawSabotTransition,
            $"Expected ClientOrdnanceMirror to track Sabot rocket & StageTransition (rocket={sawMirrorRocket}, trans={sawSabotTransition})");
        Check(sawMirrorDrone, "Expected ClientOrdnanceMirror to maintain active Loitering Laser Drone after climb");
        Check(sawMirrorMines, "Expected ClientOrdnanceMirror to mirror >= 6 MIRV mines after Split");
        Check(_main.Audio.Total3DPlaysRequested > audioShotsBefore,
            $"Expected ArenaAudioSystem Haven MWO ordnance cues to trigger (before={audioShotsBefore}, after={_main.Audio.Total3DPlaysRequested})");

        // Verify MatchResetEvent clears ClientOrdnanceMirror cleanly
        _main.Arena.ConsumeEvents(_main.Session, new ISimEvent[] { new MatchResetEvent() }, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
        Check(_main.Arena.OrdnanceMirror.ActiveCount == 0,
            $"Expected MatchResetEvent to clear ClientOrdnanceMirror, got {_main.Arena.OrdnanceMirror.ActiveCount}");

        _main.SetPhysicsProcess(true);
        GD.Print($"SMOKE INFO: Cut 7b verified (16 parts, bucketDelta={bucketDelta}, matDups={VehicleVisualInstance.PerfMaterialDupCount}, audioPlays={_main.Audio.Total3DPlaysRequested - audioShotsBefore})");
    }

    private void VerifyForwardPlusAtmosphere()
    {
        string method = RenderingServer.GetCurrentRenderingMethod();
        var cmdArgs = System.Environment.GetCommandLineArgs();
        bool requestedDummy = false;
        for (int i = 0; i < cmdArgs.Length; i++)
        {
            if (cmdArgs[i] == "--rendering-driver=dummy" ||
                (cmdArgs[i] == "--rendering-driver" && i + 1 < cmdArgs.Length && cmdArgs[i + 1] == "dummy"))
            {
                requestedDummy = true;
                break;
            }
        }
        bool isHeadlessDummy = DisplayServer.GetName() == "headless" && requestedDummy;
        Check(method == "forward_plus" || (isHeadlessDummy && method == "dummy"),
            $"Expected RenderingMethod 'forward_plus' (or 'dummy' with --rendering-driver dummy), got '{method}'");

        var sionBaked = AtmosphereLutBaker.GetOrBake(ArenaMapKind.Sion);
        var desertBaked = AtmosphereLutBaker.GetOrBake(ArenaMapKind.Desert);
        CheckFinitePositiveLut("Sion.Transmittance", sionBaked.TransmittanceImage, AtmosphereLutBaker.TransmittanceWidth, AtmosphereLutBaker.TransmittanceHeight);
        CheckFinitePositiveLut("Sion.MultiScattering", sionBaked.MultiScatteringImage, AtmosphereLutBaker.MultiScatteringSize, AtmosphereLutBaker.MultiScatteringSize);
        CheckFinitePositiveLut("Sion.SkyView", sionBaked.SkyViewImage, AtmosphereLutBaker.SkyViewWidth, AtmosphereLutBaker.SkyViewHeight);
        CheckFinitePositiveLut("Desert.Transmittance", desertBaked.TransmittanceImage, AtmosphereLutBaker.TransmittanceWidth, AtmosphereLutBaker.TransmittanceHeight);
        CheckFinitePositiveLut("Desert.MultiScattering", desertBaked.MultiScatteringImage, AtmosphereLutBaker.MultiScatteringSize, AtmosphereLutBaker.MultiScatteringSize);
        CheckFinitePositiveLut("Desert.SkyView", desertBaked.SkyViewImage, AtmosphereLutBaker.SkyViewWidth, AtmosphereLutBaker.SkyViewHeight);

        Check(sionBaked.ZenithTransmittanceMean > desertBaked.ZenithTransmittanceMean,
            $"Expected Sion zenith transmittance ({sionBaked.ZenithTransmittanceMean:F4}) > Desert ({desertBaked.ZenithTransmittanceMean:F4})");
        Check(desertBaked.HazeColor.R > desertBaked.HazeColor.G && desertBaked.HazeColor.G > desertBaked.HazeColor.B,
            $"Expected warm golden Desert haze chromaticity R > G > B, got ({desertBaked.HazeColor.R:F3}, {desertBaked.HazeColor.G:F3}, {desertBaked.HazeColor.B:F3})");
        Check(sionBaked.HazeColor.B > sionBaked.HazeColor.R,
            $"Expected cool alpine Sion haze chromaticity B > R, got ({sionBaked.HazeColor.R:F3}, {sionBaked.HazeColor.G:F3}, {sionBaked.HazeColor.B:F3})");
        CheckSkyViewHorizonContinuity("Sion", sionBaked.SkyViewImage);
        CheckSkyViewHorizonContinuity("Desert", desertBaked.SkyViewImage);

        var atmo = _main.Atmosphere;
        var env = atmo.Environment;
        Check(env.TonemapMode == Godot.Environment.ToneMapper.Agx, $"Expected ToneMapper.Agx, got {env.TonemapMode}");
        Check(env.GlowEnabled && env.GlowNormalized, $"Expected GlowEnabled && GlowNormalized, got enabled={env.GlowEnabled} norm={env.GlowNormalized}");
        Check(env.GlowBlendMode == Godot.Environment.GlowBlendModeEnum.Additive, $"Expected GlowBlendModeEnum.Additive, got {env.GlowBlendMode}");
        Check(!env.SsrEnabled, $"Expected SsrEnabled == false on default High tier, got {env.SsrEnabled}");
        Check(!env.SsaoEnabled, $"Expected SsaoEnabled == false on default High tier (Fork 3 fallback), got {env.SsaoEnabled}");
        Check(!env.SdfgiEnabled && env.AmbientLightSource == Godot.Environment.AmbientSource.Sky && env.AmbientLightEnergy >= 0.40f,
            $"Expected Sky ambient fill with SDFGI permanently off, got sdfgi={env.SdfgiEnabled} src={env.AmbientLightSource} energy={env.AmbientLightEnergy:F2}");
        Check(env.VolumetricFogEnabled && env.VolumetricFogTemporalReprojectionEnabled,
            $"Expected VolumetricFogEnabled && TemporalReprojection, got vf={env.VolumetricFogEnabled} tr={env.VolumetricFogTemporalReprojectionEnabled}");
        Check(env.FogEnabled && env.FogAerialPerspective >= 0.20f,
            $"Expected FogEnabled && FogAerialPerspective >= 0.20f, got fog={env.FogEnabled} ap={env.FogAerialPerspective:F2}");
        Check(sionBaked.Preset.DepthFogAerialPerspective > 0.7f,
            $"Expected Sion DepthFogAerialPerspective > 0.7f, got {sionBaked.Preset.DepthFogAerialPerspective:F2}");

        var sun = atmo.Sun;
        Check(sun.DirectionalShadowMode == DirectionalLight3D.ShadowMode.Parallel4Splits && sun.DirectionalShadowMaxDistance >= 280f,
            $"Expected Parallel4Splits & maxDist >= 280m, got {sun.DirectionalShadowMode} maxDist={sun.DirectionalShadowMaxDistance:F1}");

        var prevTerrainQuality = _main.GraphicsSettings.TerrainQuality;
        _main.GraphicsSettings.SetTerrainQuality(TerrainQuality.Ultra, persist: false);
        Check(env.SsrEnabled && env.SsaoEnabled, "Expected SsrEnabled && SsaoEnabled == true when TerrainQuality.Ultra is applied");
        _main.GraphicsSettings.SetTerrainQuality(prevTerrainQuality, persist: false);
        Check(!env.SsrEnabled && !env.SsaoEnabled, "Expected SsrEnabled && SsaoEnabled == false after restoring TerrainQuality.High");

        Check(GetViewport().UseTaa, "Expected GetViewport().UseTaa == true");

        int checkedLights = 0;
        foreach (Node ch in _main.Arena.Particles.GetChildren())
        {
            if (ch is OmniLight3D omni)
            {
                checkedLights++;
                Check(omni.LightVolumetricFogEnergy == 0f,
                    $"Expected {omni.Name}.LightVolumetricFogEnergy == 0f to prevent temporal fog ghosting, got {omni.LightVolumetricFogEnergy}");
            }
        }
        Check(checkedLights == ParticlePool.MaxFlashLights, $"Expected {ParticlePool.MaxFlashLights} ParticlePool OmniLight3D nodes, found {checkedLights}");

        Check(atmo.FilmGrainLayer.Layer == 5 && atmo.FilmGrainLayer.Layer < _main.Hud.Layer,
            $"Expected FilmGrainLayer.Layer == 5 < Hud.Layer ({_main.Hud.Layer}), got {atmo.FilmGrainLayer.Layer}");

        GD.Print($"SMOKE INFO: Cut 8 Forward+ verified (method={method}, sionZenithT={sionBaked.ZenithTransmittanceMean:F4}, desertZenithT={desertBaked.ZenithTransmittanceMean:F4}, desertHaze=({desertBaked.HazeColor.R:F3},{desertBaked.HazeColor.G:F3},{desertBaked.HazeColor.B:F3}), sionHaze=({sionBaked.HazeColor.R:F3},{sionBaked.HazeColor.G:F3},{sionBaked.HazeColor.B:F3}), grainLayer={atmo.FilmGrainLayer.Layer})");
    }

    private async Task VerifyGpuSparksRenderAsync(bool isHeadless)
    {
        if (isHeadless)
        {
            return;
        }

        var sparkVp = new SubViewport
        {
            Size = new Vector2I(128, 128),
            OwnWorld3D = true,
            TransparentBg = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0f, 0f, 0f, 0f)
        };
        sparkVp.AddChild(new WorldEnvironment { Environment = env });
        var cam = new Camera3D
        {
            Position = new Vector3(0f, 0f, 5.5f),
            Current = true
        };
        sparkVp.AddChild(cam);
        var sparks = new GpuSparksSystem { Name = "SmokeSparkProbe" };
        sparkVp.AddChild(sparks);
        AddChild(sparkVp);
        cam.LookAt(Vector3.Zero, Vector3.Up);
        sparks.EnsureInitialized();

        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var idleImg = sparkVp.GetTexture().GetImage();
        int idleLit = CountNonZeroAlphaPixels(idleImg, 0.05f);
        Check(idleLit == 0, $"Expected 0 rendered spark pixels with AmountRatio=0.0f before EmitParticle, got {idleLit}");

        sparks.EmitSparkBurst(Vector3.Zero, Vector3.Up, 128, new Color(4.5f, 2.5f, 0.75f, 1.0f), 8.0f, 0.05f);
        sparks.EmitMuzzleStarburst(Vector3.Zero, new Color(5.0f, 3.0f, 1.0f, 1.0f), 0.75f, 0.14f);

        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var activeImg = sparkVp.GetTexture().GetImage();
        int brightPixels = 0;
        int w = activeImg.GetWidth();
        int h = activeImg.GetHeight();
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Color c = activeImg.GetPixel(x, y);
                float lum = c.R * 0.2126f + c.G * 0.7152f + c.B * 0.0722f;
                if (c.A > 0.05f && lum > 0.35f)
                {
                    brightPixels++;
                }
            }
        }
        GD.Print($"SMOKE INFO: GpuSparksSystem Vulkan render probe idleLit={idleLit} brightPixels={brightPixels}");
        Check(brightPixels > 25, $"Expected > 25 bright HDR spark pixels after EmitSparkBurst (start() ACTIVE=true), got {brightPixels}");

        sparkVp.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task VerifyCut15aVolumetricMixwellAndGaborAsync(bool isHeadless)
    {
        // 1. VolumetricEmitterPool Mixwell Ring/Tube wiring & rd == null headless safety
        var pool = new VolumetricEmitterPool();
        pool.EmitChassisExplosion(new Vector3(0f, 1f, 0f), 2800f, new Color(0.4f, 0.35f, 0.3f));
        Check(pool.ActiveVortexCount == 1, $"Expected EmitChassisExplosion to spawn 1 Ring vortex, got {pool.ActiveVortexCount}");

        pool.EmitOrdnanceDetonation(new Vector3(20f, 1f, 0f), new Color(1f, 0.6f, 0.2f), 4.2f);
        Check(pool.ActiveVortexCount == 2, $"Expected EmitOrdnanceDetonation to spawn 1 Ring vortex, got {pool.ActiveVortexCount}");

        pool.EmitMuzzleBreechPuff(new Vector3(40f, 2f, 0f), new Vector3(50f, 2f, 0f), Colors.Gray, WeaponVisualClass.Explosive, isRecoilless: true);
        Check(pool.ActiveVortexCount == 3, $"Expected recoilless EmitMuzzleBreechPuff to spawn 1 Ring vortex, got {pool.ActiveVortexCount}");

        pool.EmitOrdnanceTrailCapsule(new Vector3(60f, 5f, -4f), new Vector3(60f, 5f, 0f), new Vector3(0f, 0f, 40f), Colors.Orange, isRocket: true);
        Check(pool.ActiveVortexCount == 4, $"Expected rocket EmitOrdnanceTrailCapsule to spawn 1 Tube vortex, got {pool.ActiveVortexCount}");
        // Throttled duplicate within <2.5m must not double-spawn
        pool.EmitOrdnanceTrailCapsule(new Vector3(60.5f, 5f, -3.5f), new Vector3(60.5f, 5f, 0.5f), new Vector3(0f, 0f, 40f), Colors.Orange, isRocket: true);
        Check(pool.ActiveVortexCount == 4, $"Expected throttled rocket tube within 2.5m not to double-spawn, got {pool.ActiveVortexCount}");

        pool.EmitPodTouchdownPlume(new Vector3(-30f, 0f, 0f), Vector3.Up, Colors.Gray, isContender: true);
        Check(pool.ActiveVortexCount == 5, $"Expected EmitPodTouchdownPlume to spawn 1 Ring vortex, got {pool.ActiveVortexCount}");

        pool.Step(1f / 60f);
        byte[] emBytes = new byte[VolumetricEmitterPool.MaxEmitters * VolumetricEmitterPool.EmitterStrideBytes];
        byte[] impBytes = new byte[VolumetricEmitterPool.MaxFlowImpulses * VolumetricEmitterPool.ImpulseStrideBytes];
        byte[] vtxBytes = new byte[VolumetricEmitterPool.MaxVortexBrushes * VolumetricEmitterPool.VortexStrideBytes];
        pool.CopyRenderSnapshot(emBytes, impBytes, vtxBytes, out int emCount, out _, out int vtxCount, out _, out _);
        Check(emCount >= 5 && vtxCount == 5, $"Expected packed snapshot emCount>=5 ({emCount}) and vtxCount==5 ({vtxCount})");

        if (isHeadless)
        {
            using var headlessEffect = new VolumetricCompositorEffect(new Texture3Drd(), pool);
            headlessEffect._RenderCallback((int)CompositorEffect.EffectCallbackTypeEnum.PostTransparent, null!);
            headlessEffect.DisposeRdResources();
            GD.Print("SMOKE INFO: Cut 15a headless VolumetricCompositorEffect rd==null & Mixwell pool verified");
            return;
        }

        // 2. Vulkan GPU probe: Gabor distant shimmer/mean invariance + Mixwell Ring & Tube curl render
        string? previewOut = System.Environment.GetEnvironmentVariable("RTD_CUT15A_PREVIEW_OUT");
        Vector2I vpSize = !string.IsNullOrWhiteSpace(previewOut) ? new Vector2I(1280, 720) : new Vector2I(480, 270);

        var probePool = new VolumetricEmitterPool();
        using var probeFlowTex = new Texture3Drd();
        var probeVolFx = new VolumetricCompositorEffect(probeFlowTex, probePool);
        probeVolFx.SetAtmosphere(
            new Vector3(0.45f, 0.55f, 0.70f).Normalized(),
            1.35f,
            new Color(1.0f, 0.96f, 0.90f),
            new Color(0.28f, 0.34f, 0.42f),
            extinctionScale: 0.95f);

        var probeVp = new SubViewport
        {
            Size = vpSize,
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        var sky = new Sky
        {
            SkyMaterial = new ProceduralSkyMaterial
            {
                SkyTopColor = new Color(0.24f, 0.40f, 0.62f),
                SkyHorizonColor = new Color(0.62f, 0.70f, 0.78f),
                GroundBottomColor = new Color(0.18f, 0.19f, 0.20f)
            }
        };
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = sky,
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapAgxWhite = 6.0f,
            TonemapAgxContrast = 1.45f,
            TonemapExposure = 0.85f
        };
        var worldEnv = new WorldEnvironment
        {
            Environment = env,
            Compositor = new Compositor
            {
                CompositorEffects = new Godot.Collections.Array<CompositorEffect> { probeVolFx }
            }
        };
        probeVp.AddChild(worldEnv);
        probeVp.AddChild(new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-42f, 32f, 0f),
            LightEnergy = 1.25f
        });
        probeVp.AddChild(new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = new Vector2(1800f, 1800f) },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.22f, 0.23f, 0.24f),
                Roughness = 0.92f
            }
        });
        var cam = new Camera3D
        {
            Fov = 58f,
            Far = 2500f,
            Current = true
        };
        probeVp.AddChild(cam);
        AddChild(probeVp);

        // 2a. Gabor distant plume stability & mean-invariance check at 600 m (elevated against sky)
        probePool.SpawnEmitter(
            VolumetricEmitterPool.EmitterSmoke,
            startPos: new Vector3(0f, 20f, 0f),
            endPos: new Vector3(0f, 44f, 0f),
            velStart: Vector3.Zero,
            velEnd: Vector3.Zero,
            radiusA0: 5.5f,
            radiusA1: 5.5f,
            radiusB0: 5.5f,
            radiusB1: 5.5f,
            density0: 2.2f,
            density1: 2.2f,
            temp0: 0f,
            temp1: 0f,
            tint0: new Color(0.10f, 0.10f, 0.11f),
            tint1: new Color(0.10f, 0.10f, 0.11f),
            lifetime: 5.0f,
            flowSpeed: 0f,
            softness: 0.40f,
            drag: 0f,
            buoyancy: 0f,
            priority: 10);
        probePool.Step(0f);

        cam.Position = new Vector3(0f, 24f, 600f);
        cam.LookAt(new Vector3(0f, 34f, 0f), Vector3.Up);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var gaborImgA = probeVp.GetTexture().GetImage();

        // Subtle 0.01 deg camera jitter
        cam.RotateY(Mathf.DegToRad(0.01f));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var gaborImgB = probeVp.GetTexture().GetImage();

        int plumePixels = 0;
        double diffSqSum = 0.0;
        int gw = gaborImgA.GetWidth();
        int gh = gaborImgA.GetHeight();
        int cx0 = gw / 3;
        int cx1 = (gw * 2) / 3;
        int cy0 = gh / 3;
        int cy1 = (gh * 2) / 3;
        double lumSum = 0.0;
        for (int y = cy0; y < cy1; y++)
        {
            for (int x = cx0; x < cx1; x++)
            {
                Color ca = gaborImgA.GetPixel(x, y);
                Color cb = gaborImgB.GetPixel(x, y);
                float la = ca.R * 0.2126f + ca.G * 0.7152f + ca.B * 0.0722f;
                float lb = cb.R * 0.2126f + cb.G * 0.7152f + cb.B * 0.0722f;
                double d = la - lb;
                diffSqSum += d * d;
                lumSum += la;
                if (la < 0.30f) // dark smoke silhouette against sky
                {
                    plumePixels++;
                }
            }
        }
        double gaborRmsJitter = Math.Sqrt(diffSqSum / Math.Max(1, (cx1 - cx0) * (cy1 - cy0)));
        Check(plumePixels > 5 && gaborRmsJitter < 0.025,
            $"Expected stable Gabor-filtered distant plume at 600m (plumePixels={plumePixels}, rmsJitter={gaborRmsJitter:F5})");

        // 2b. Mixwell Explosion Ring + Rocket Wake Tube + Distant Plume showcase
        probePool.ClearAll();
        probePool.EmitChassisExplosion(new Vector3(-5.5f, 0.4f, 0f), 3200f, new Color(0.45f, 0.40f, 0.35f));
        // Long rocket wake capsule with Mixwell Tube
        probePool.SpawnEmitter(
            VolumetricEmitterPool.EmitterFireball,
            startPos: new Vector3(1.5f, 4.5f, 1.5f),
            endPos: new Vector3(13.5f, 11.5f, -3.5f),
            velStart: new Vector3(-1.2f, 0.4f, 0.3f),
            velEnd: new Vector3(-0.6f, 0.9f, 0.2f),
            radiusA0: 0.72f,
            radiusA1: 1.95f,
            radiusB0: 0.85f,
            radiusB1: 2.35f,
            density0: 1.45f,
            density1: 0.45f,
            temp0: 1.15f,
            temp1: 0.15f,
            tint0: new Color(0.48f, 0.44f, 0.40f),
            tint1: new Color(0.22f, 0.21f, 0.20f),
            lifetime: 2.0f,
            flowSpeed: 0.75f,
            softness: 0.40f,
            drag: 1.1f,
            buoyancy: 0.35f,
            priority: 8);
        probePool.SpawnVortexTube(
            posA: new Vector3(1.5f, 4.5f, 1.5f),
            posB: new Vector3(13.5f, 11.5f, -3.5f),
            gamma: 22f,
            coreEpsilon: 0.75f,
            axialVel: -6.0f,
            decayRate: 0.35f,
            lifetime: 2.0f,
            priority: 8);
        // Distant plume on the right horizon (~550m)
        probePool.SpawnEmitter(
            VolumetricEmitterPool.EmitterSmoke,
            startPos: new Vector3(85f, 4f, -540f),
            endPos: new Vector3(85f, 46f, -540f),
            velStart: Vector3.Zero,
            velEnd: Vector3.Zero,
            radiusA0: 12f,
            radiusA1: 12f,
            radiusB0: 15f,
            radiusB1: 15f,
            density0: 1.8f,
            density1: 1.8f,
            temp0: 0.1f,
            temp1: 0.1f,
            tint0: new Color(0.10f, 0.10f, 0.11f),
            tint1: new Color(0.08f, 0.08f, 0.09f),
            lifetime: 5.0f,
            flowSpeed: 0.2f,
            softness: 0.45f,
            drag: 0f,
            buoyancy: 0f,
            priority: 5);

        for (int s = 0; s < 48; s++)
        {
            probePool.Step(1f / 60f);
        }

        cam.Rotation = Vector3.Zero;
        cam.Position = new Vector3(0.5f, 7.5f, 26.5f);
        cam.LookAt(new Vector3(1.0f, 6.5f, 0f), Vector3.Up);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var mixwellImg = probeVp.GetTexture().GetImage();
        int smokeOrFirePixels = CountDifferentPixels(mixwellImg, gaborImgA, 0.12f);
        Check(smokeOrFirePixels > 200, $"Expected visible Mixwell Ring + Tube curl render (>200 changed px), got {smokeOrFirePixels}");

        if (!string.IsNullOrWhiteSpace(previewOut))
        {
            string? dir = System.IO.Path.GetDirectoryName(previewOut);
            if (!string.IsNullOrEmpty(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }
            var saveErr = mixwellImg.SavePng(previewOut);
            GD.Print($"SMOKE INFO: Cut 15a Mixwell/Gabor preview saved to '{previewOut}' ({mixwellImg.GetWidth()}x{mixwellImg.GetHeight()}, err={saveErr})");
        }

        GD.Print($"SMOKE INFO: Cut 15a Vulkan probe verified (plumePixels600m={plumePixels}, gaborRmsJitter={gaborRmsJitter:F5}, mixwellActivePx={smokeOrFirePixels}, vtxCount={probePool.ActiveVortexCount})");

        probeVolFx.Enabled = false;
        probeVp.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        RenderingServer.CallOnRenderThread(Callable.From(probeVolFx.DisposeRdResources));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.KeepAlive(probeVolFx);
    }

    private async Task VerifyCut15bSmolderMboitShadowsAsync(bool isHeadless)
    {
        Check(VolumetricCompositorEffect.FrameUboBytes == 512,
            $"Expected VolumetricCompositorEffect.FrameUboBytes == 512, got {VolumetricCompositorEffect.FrameUboBytes}");

        // Pure-.NET MBOIT solver & projection sanity (runs in both headless and Vulkan)
        var m = SmolderMboit.ComputeQuadraticChordMoments(-0.25f, 0.15f);
        float tSunward = SmolderMboit.EvaluateTransmittance(4.0f, m, -0.95f);
        float tShadowed = SmolderMboit.EvaluateTransmittance(4.0f, m, 0.95f);
        Check(tSunward > 0.92f && tShadowed < 0.08f,
            $"Expected SmolderMboit solver sunward>0.92 ({tSunward:F4}) & shadowed<0.08 ({tShadowed:F4})");

        if (isHeadless)
        {
            GD.Print("SMOKE INFO: Cut 15b headless MBOIT UBO & Hamburger solver verified");
            return;
        }

        // Vulkan GPU probe: elevated smoke plume casting soft shadow onto sunlit ground outside emitter tiles
        Vector3 sunDir = new Vector3(0.45f, 0.55f, 0.70f).Normalized();
        var probePool = new VolumetricEmitterPool();
        using var probeFlowTex = new Texture3Drd();
        var probeVolFx = new VolumetricCompositorEffect(probeFlowTex, probePool)
        {
            ProfilingEnabled = true
        };
        probeVolFx.SetAtmosphere(
            sunDir,
            1.35f,
            new Color(1.0f, 0.96f, 0.90f),
            new Color(0.28f, 0.34f, 0.42f),
            extinctionScale: 0.95f);

        string? previewOut = System.Environment.GetEnvironmentVariable("RTD_CUT15B_PREVIEW_OUT");
        var probeVp = new SubViewport
        {
            Size = !string.IsNullOrWhiteSpace(previewOut) ? new Vector2I(1280, 720) : new Vector2I(480, 270),
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        var sky = new Sky
        {
            SkyMaterial = new ProceduralSkyMaterial
            {
                SkyTopColor = new Color(0.24f, 0.40f, 0.62f),
                SkyHorizonColor = new Color(0.62f, 0.70f, 0.78f),
                GroundBottomColor = new Color(0.18f, 0.19f, 0.20f)
            }
        };
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = sky,
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapAgxWhite = 6.0f,
            TonemapAgxContrast = 1.45f,
            TonemapExposure = 0.85f
        };
        var worldEnv = new WorldEnvironment
        {
            Environment = env,
            Compositor = new Compositor
            {
                CompositorEffects = new Godot.Collections.Array<CompositorEffect> { probeVolFx }
            }
        };
        probeVp.AddChild(worldEnv);
        var sunLight = new DirectionalLight3D
        {
            LightEnergy = 1.45f,
            LightColor = new Color(1.0f, 0.96f, 0.90f),
            Transform = new Transform3D(Basis.LookingAt(-sunDir, Vector3.Up), new Vector3(0f, 60f, 0f))
        };
        probeVp.AddChild(sunLight);
        probeVp.AddChild(new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = new Vector2(800f, 800f) },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.62f, 0.60f, 0.56f),
                Roughness = 0.88f
            }
        });

        // Elevated smoke plume center at (0, 46, 0) -> ground shadow lands at -sunDir * (46 / sunDir.Y)
        float tGround = 46f / sunDir.Y;
        Vector3 shadowCenter = new(-sunDir.X * tGround, 0f, -sunDir.Z * tGround);

        var cam = new Camera3D
        {
            Fov = 58f,
            Far = 1200f,
            Current = true,
            Position = new Vector3(shadowCenter.X, 42f, shadowCenter.Z + 22f)
        };
        probeVp.AddChild(cam);
        AddChild(probeVp);
        cam.LookAt(shadowCenter, Vector3.Up);

        // 1. Baseline with zero emitters (verify idle 0.00ms MBOIT + unshadowed sunlit ground)
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var sunlitImg = probeVp.GetTexture().GetImage();
        Check(probeVolFx.LastMboitGpuMs == 0.0,
            $"Expected idle MBOIT GPU ms == 0.0 when emitterCount == 0, got {probeVolFx.LastMboitGpuMs:F3}");

        // 2. Spawn elevated smoke plume off-camera (so volumetric screen tiles at shadowCenter have tileCount == 0)
        probePool.SpawnEmitter(
            VolumetricEmitterPool.EmitterSmoke,
            startPos: new Vector3(0f, 38f, 0f),
            endPos: new Vector3(0f, 54f, 0f),
            velStart: Vector3.Zero,
            velEnd: Vector3.Zero,
            radiusA0: 7.0f,
            radiusA1: 7.0f,
            radiusB0: 7.0f,
            radiusB1: 7.0f,
            density0: 2.6f,
            density1: 2.6f,
            temp0: 0f,
            temp1: 0f,
            tint0: new Color(0.14f, 0.14f, 0.15f),
            tint1: new Color(0.14f, 0.14f, 0.15f),
            lifetime: 10.0f,
            flowSpeed: 0f,
            softness: 0.40f,
            drag: 0f,
            buoyancy: 0f,
            priority: 10);
        probePool.Step(0f);

        for (int f = 0; f < 34; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var shadowedImg = probeVp.GetTexture().GetImage();

        static float SamplePatchLuma(Image img, int cx, int cy, int halfR)
        {
            double sum = 0.0;
            int n = 0;
            for (int y = cy - halfR; y <= cy + halfR; y++)
            {
                for (int x = cx - halfR; x <= cx + halfR; x++)
                {
                    Color c = img.GetPixel(x, y);
                    sum += c.R * 0.2126f + c.G * 0.7152f + c.B * 0.0722f;
                    n++;
                }
            }
            return (float)(sum / Math.Max(1, n));
        }

        int w = sunlitImg.GetWidth();
        int h = sunlitImg.GetHeight();
        float sunCenterLum = SamplePatchLuma(sunlitImg, w / 2, h / 2, 10);
        float shdCenterLum = SamplePatchLuma(shadowedImg, w / 2, h / 2, 10);
        float sunCornerLum = SamplePatchLuma(sunlitImg, 24, 24, 8);
        float shdCornerLum = SamplePatchLuma(shadowedImg, 24, 24, 8);

        float centerRatio = shdCenterLum / MathF.Max(1e-4f, sunCenterLum);
        float cornerRatio = shdCornerLum / MathF.Max(1e-4f, sunCornerLum);

        Check(centerRatio >= 0.40f && centerRatio <= 0.80f,
            $"Expected MBOIT ground shadow ratio at plume shadow center in [0.40, 0.80], got {centerRatio:F3} (sun={sunCenterLum:F3}, shd={shdCenterLum:F3})");
        Check(cornerRatio >= 0.94f,
            $"Expected sunlit ground outside plume shadow to stay unattenuated (>=0.94), got {cornerRatio:F3}");
        Check(probeVolFx.LastMboitGpuMs < 0.50,
            $"Expected MBOIT splat GPU time < 0.50 ms, got {probeVolFx.LastMboitGpuMs:F3} ms");

        GD.Print($"SMOKE INFO: Cut 15b MBOIT Vulkan probe verified (centerShadowRatio={centerRatio:F3}, cornerRatio={cornerRatio:F3}, mboitMs={probeVolFx.LastMboitGpuMs:F3})");

        if (!string.IsNullOrWhiteSpace(previewOut))
        {
            // Showcase capture: thick plumes + buildings/mech blocks receiving soft MBOIT smoke shadows & self-shadowing
            var wallMat = new StandardMaterial3D { AlbedoColor = new Color(0.62f, 0.63f, 0.65f), Roughness = 0.78f };
            var mechMat = new StandardMaterial3D { AlbedoColor = new Color(0.42f, 0.48f, 0.40f), Roughness = 0.55f };
            var bldgA = new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(14f, 16f, 14f) },
                MaterialOverride = wallMat,
                Position = new Vector3(-22f, 8f, -28f)
            };
            var mechBlock = new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(4.5f, 7.5f, 4.5f) },
                MaterialOverride = mechMat,
                Position = new Vector3(-13f, 3.75f, -17f)
            };
            probeVp.AddChild(bldgA);
            probeVp.AddChild(mechBlock);

            probePool.ClearAll();
            // Thick smoke column + explosion casting long diagonal MBOIT shadows across ground, mechBlock, and bldgA
            probePool.SpawnEmitter(
                VolumetricEmitterPool.EmitterSmoke,
                startPos: new Vector3(2f, 4f, 2f),
                endPos: new Vector3(0f, 30f, -2f),
                velStart: Vector3.Zero,
                velEnd: Vector3.Zero,
                radiusA0: 5.0f,
                radiusA1: 5.0f,
                radiusB0: 7.5f,
                radiusB1: 7.5f,
                density0: 2.4f,
                density1: 2.4f,
                temp0: 0.05f,
                temp1: 0.05f,
                tint0: new Color(0.20f, 0.19f, 0.18f),
                tint1: new Color(0.15f, 0.15f, 0.16f),
                lifetime: 10.0f,
                flowSpeed: 0.3f,
                softness: 0.40f,
                drag: 0f,
                buoyancy: 0f,
                priority: 10);
            probePool.EmitChassisExplosion(new Vector3(10f, 1.5f, 8f), 3200f, new Color(0.45f, 0.40f, 0.35f));
            for (int s = 0; s < 36; s++)
            {
                probePool.Step(1f / 60f);
            }

            // Camera perpendicular to sunDir so the long shadow stretches across the frame from right to left
            cam.Position = new Vector3(-34f, 22f, 16f);
            cam.LookAt(new Vector3(-7f, 7f, -11f), Vector3.Up);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var previewImg = probeVp.GetTexture().GetImage();
            string? dir = System.IO.Path.GetDirectoryName(previewOut);
            if (!string.IsNullOrEmpty(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }
            var err = previewImg.SavePng(previewOut);
            GD.Print($"SMOKE INFO: Cut 15b MBOIT preview saved to '{previewOut}' ({previewImg.GetWidth()}x{previewImg.GetHeight()}, err={err})");
            bldgA.QueueFree();
            mechBlock.QueueFree();
            wallMat.Dispose();
            mechMat.Dispose();
        }

        probeVolFx.Enabled = false;
        probeVp.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        RenderingServer.CallOnRenderThread(Callable.From(probeVolFx.DisposeRdResources));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.KeepAlive(probeVolFx);
    }

    private void VerifyCut32cCpuDeterminism()
    {
        var emPool = new VolumetricEmitterPool();
        emPool.SpawnEmitter(
            VolumetricEmitterPool.EmitterSmoke,
            startPos: new Vector3(10f, 5f, 0f),
            endPos: new Vector3(10f, 12f, 0f),
            velStart: Vector3.Zero,
            velEnd: Vector3.Zero,
            radiusA0: 2.0f,
            radiusA1: 2.0f,
            radiusB0: 2.5f,
            radiusB1: 2.5f,
            density0: 1.5f,
            density1: 1.5f,
            temp0: 0f,
            temp1: 0f,
            tint0: Colors.Gray,
            tint1: Colors.Gray,
            lifetime: 4.0f,
            flowSpeed: 0f,
            softness: 0.4f,
            drag: 0f,
            buoyancy: 0f,
            priority: 2);
        emPool.SpawnEmitter(
            VolumetricEmitterPool.EmitterFireball,
            startPos: new Vector3(50f, 5f, 0f),
            endPos: new Vector3(50f, 12f, 0f),
            velStart: Vector3.Zero,
            velEnd: Vector3.Zero,
            radiusA0: 2.0f,
            radiusA1: 2.0f,
            radiusB0: 2.5f,
            radiusB1: 2.5f,
            density0: 1.5f,
            density1: 1.5f,
            temp0: 1.0f,
            temp1: 1.0f,
            tint0: Colors.Orange,
            tint1: Colors.Gray,
            lifetime: 4.0f,
            flowSpeed: 0f,
            softness: 0.4f,
            drag: 0f,
            buoyancy: 0f,
            priority: 10);
        emPool.Step(0f);

        byte[] emBytes = new byte[VolumetricEmitterPool.MaxEmitters * VolumetricEmitterPool.EmitterStrideBytes];
        byte[] impBytes = new byte[VolumetricEmitterPool.MaxFlowImpulses * VolumetricEmitterPool.ImpulseStrideBytes];
        byte[] vtxBytes = new byte[VolumetricEmitterPool.MaxVortexBrushes * VolumetricEmitterPool.VortexStrideBytes];
        emPool.CopyRenderSnapshot(emBytes, impBytes, vtxBytes, out int emCount, out _, out _, out _, out _);
        var packed = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, VolumetricEmitterPool.GpuVolumetricEmitter>(
            emBytes.AsSpan(0, emCount * VolumetricEmitterPool.EmitterStrideBytes));
        Check(emCount == 2 && MathF.Abs(packed[0].Ax - 50f) < 1e-3f && MathF.Abs(packed[1].Ax - 10f) < 1e-3f,
            $"Cut 32c: expected priority-sorted emitter packing (pri-10 Ax=50 first, pri-2 Ax=10 second), got count={emCount}, [0].Ax={packed[0].Ax:F1}, [1].Ax={packed[1].Ax:F1}");

        var flashProbe = new ParticlePool { Name = "Cut32cFlashProbe" };
        AddChild(flashProbe);
        flashProbe.EnsureInitialized();
        flashProbe.TriggerFlashLightForTest(new Vector3(0f, 2f, 0f), new Color(1f, 0.7f, 0.3f), 3.0f, 12f, 0.25f, priority: 5);
        Check(flashProbe.ActiveFlashLightCount == 1, $"Cut 32c: expected 1 active flash, got {flashProbe.ActiveFlashLightCount}");
        // Nearby flash within 3.5m must coalesce into slot 0 instead of stealing slot 1
        flashProbe.TriggerFlashLightForTest(new Vector3(1.5f, 2f, 0f), new Color(1f, 0.8f, 0.4f), 3.0f, 12f, 0.25f, priority: 5);
        Check(flashProbe.ActiveFlashLightCount == 1 && flashProbe.PeakFlashLightCount == 1,
            $"Cut 32c: expected <=3.5m flash to coalesce into slot 0 without stealing slot 1, got active={flashProbe.ActiveFlashLightCount} peak={flashProbe.PeakFlashLightCount}");
        // Distant flash (>3.5m) allocates slot 1
        flashProbe.TriggerFlashLightForTest(new Vector3(25f, 2f, 0f), new Color(1f, 0.6f, 0.2f), 3.0f, 12f, 0.25f, priority: 5);
        Check(flashProbe.ActiveFlashLightCount == 2 && flashProbe.PeakFlashLightCount == 2 && flashProbe.FlashLightPoolSize == 4,
            $"Cut 32c: expected 2 active flashes within MaxFlashLights=4, got active={flashProbe.ActiveFlashLightCount} peak={flashProbe.PeakFlashLightCount}");
        flashProbe.QueueFree();
    }

    private async Task VerifyCut32cVfxTemporalStabilityAsync(bool isHeadless)
    {
        // 1. CPU checks (both headless & Vulkan): priority-sorted emitter packing + flash coalescing within MaxFlashLights=4
        VerifyCut32cCpuDeterminism();

        if (isHeadless)
        {
            GD.Print("SMOKE INFO: Cut 32c headless emitter priority packing & flash coalescing verified");
            return;
        }

        // 2. Vulkan temporal 2nd-derivative stability probes (smoke, fireball expansion, camera pan + MBOIT shadow, GPU sparks)
        const int ProbeW = 480;
        const int ProbeH = 270;
        Vector3 sunDir = new Vector3(0.45f, 0.55f, 0.70f).Normalized();

        var probeGs = new GraphicsSettings();
        probeGs.Apply(VfxResolutionScale.Half, VolumetricSamples.Medium, false, volumetricCloudsEnabled: false, TerrainQuality.High, persist: false);

        var probePool = new VolumetricEmitterPool();
        using var probeFlowTex = new Texture3Drd();
        var probeVolFx = new VolumetricCompositorEffect(probeFlowTex, probePool);
        probeVolFx.ApplyGraphicsSettings(probeGs);
        probeVolFx.SetWeather(
            Vector3.Zero,
            farValleyFogDensity: 0f,
            farFogHeightFalloff: 0.0075f,
            farFogBaseY: -8f,
            farFogStrength: 0f,
            farFogLightColor: Colors.Gray,
            cloudCover: 0f,
            lowCloudCover: 0f,
            highCloudCover: 0f,
            cloudType: 0f,
            precipAbsorption: 0f,
            cloudShadowStrength: 0f);
        probeVolFx.SetAtmosphere(
            sunDir,
            1.35f,
            new Color(1.0f, 0.96f, 0.90f),
            new Color(0.28f, 0.34f, 0.42f),
            extinctionScale: 0.95f);

        var probeVp = new SubViewport
        {
            Size = new Vector2I(ProbeW, ProbeH),
            OwnWorld3D = true,
            UseTaa = true,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        var sky = new Sky
        {
            SkyMaterial = new ProceduralSkyMaterial
            {
                SkyTopColor = new Color(0.24f, 0.40f, 0.62f),
                SkyHorizonColor = new Color(0.62f, 0.70f, 0.78f),
                GroundBottomColor = new Color(0.18f, 0.19f, 0.20f)
            }
        };
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = sky,
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapAgxWhite = 6.0f,
            TonemapAgxContrast = 1.45f,
            TonemapExposure = 0.85f
        };
        var worldEnv = new WorldEnvironment
        {
            Environment = env,
            Compositor = new Compositor
            {
                CompositorEffects = new Godot.Collections.Array<CompositorEffect> { probeVolFx }
            }
        };
        probeVp.AddChild(worldEnv);
        probeVp.AddChild(new DirectionalLight3D
        {
            LightEnergy = 1.45f,
            LightColor = new Color(1.0f, 0.96f, 0.90f),
            Transform = new Transform3D(Basis.LookingAt(-sunDir, Vector3.Up), new Vector3(0f, 60f, 0f))
        });
        probeVp.AddChild(new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = new Vector2(1800f, 1800f) },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.62f, 0.60f, 0.56f),
                Roughness = 0.88f
            }
        });
        var cam = new Camera3D
        {
            Fov = 58f,
            Far = 1200f,
            Current = true,
            Position = new Vector3(14.3f, 22f, 56f)
        };
        probeVp.AddChild(cam);
        var probeSparks = new GpuSparksSystem { Name = "Cut32cSparkProbe" };
        probeVp.AddChild(probeSparks);
        AddChild(probeVp);
        cam.LookAt(new Vector3(14.3f, 7f, -7.4f), Vector3.Up);
        probeSparks.EnsureInitialized();

        static float ComputeLuma(Color c) => c.R * 0.2126f + c.G * 0.7152f + c.B * 0.0722f;

        static float[] ImageToLuma(Image img)
        {
            int w = img.GetWidth();
            int h = img.GetHeight();
            var luma = new float[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    luma[y * w + x] = ComputeLuma(img.GetPixel(x, y));
                }
            }
            return luma;
        }

        static void ComputeTemporalStats(
            List<float[]> frames,
            bool[]? ignoreMask,
            int w,
            int h,
            out double altFrac,
            out double spikeFrac,
            out double meanD2,
            out double maxD2)
        {
            long totalSamples = 0;
            long altCount = 0;
            long spikeCount = 0;
            double d2Sum = 0.0;
            maxD2 = 0.0;
            int nFrames = frames.Count;
            int totalPx = w * h;
            for (int t = 1; t < nFrames - 1; t++)
            {
                float[] prev = frames[t - 1];
                float[] curr = frames[t];
                float[] next = frames[t + 1];
                for (int idx = 0; idx < totalPx; idx++)
                {
                    if (ignoreMask != null && ignoreMask[idx])
                    {
                        continue;
                    }
                    float d1a = curr[idx] - prev[idx];
                    float d1b = next[idx] - curr[idx];
                    double d2 = Math.Abs(d1b - d1a);
                    d2Sum += d2;
                    if (d2 > maxD2)
                    {
                        maxD2 = d2;
                    }
                    if (d2 > 0.03)
                    {
                        spikeCount++;
                        if (d1a * d1b < 0f)
                        {
                            altCount++;
                        }
                    }
                    totalSamples++;
                }
            }
            double denom = Math.Max(1L, totalSamples);
            altFrac = altCount / denom;
            spikeFrac = spikeCount / denom;
            meanD2 = d2Sum / denom;
        }

        // Empty-VFX background warmup & TAA background edge mask
        for (int f = 0; f < 4; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var bgFrames = new List<float[]>(4);
        for (int f = 0; f < 4; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            bgFrames.Add(ImageToLuma(probeVp.GetTexture().GetImage()));
        }
        var bgIgnoreMask = new bool[ProbeW * ProbeH];
        for (int t = 1; t < bgFrames.Count; t++)
        {
            float[] a = bgFrames[t - 1];
            float[] b = bgFrames[t];
            for (int idx = 0; idx < bgIgnoreMask.Length; idx++)
            {
                if (MathF.Abs(b[idx] - a[idx]) > 0.015f)
                {
                    bgIgnoreMask[idx] = true;
                }
            }
        }

        // Phase A: UseTaa = true — Steady Plume, 16 scored frames after 4-frame TAA warmup
        probePool.ClearAll();
        probePool.SpawnEmitter(
            VolumetricEmitterPool.EmitterSmoke,
            startPos: new Vector3(14.3f, 4f, -7.4f),
            endPos: new Vector3(14.3f, 18f, -7.4f),
            velStart: Vector3.Zero,
            velEnd: Vector3.Zero,
            radiusA0: 4.2f,
            radiusA1: 4.2f,
            radiusB0: 5.0f,
            radiusB1: 5.0f,
            density0: 2.2f,
            density1: 2.2f,
            temp0: 0.15f,
            temp1: 0.15f,
            tint0: new Color(0.24f, 0.22f, 0.20f),
            tint1: new Color(0.16f, 0.16f, 0.17f),
            lifetime: 20.0f,
            flowSpeed: 0f,
            softness: 0.42f,
            drag: 0f,
            buoyancy: 0f,
            priority: 10);
        probePool.Step(0f);
        for (int f = 0; f < 4; f++)
        {
            probePool.Step(1f / 60f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var phaseAFrames = new List<float[]>(16);
        for (int f = 0; f < 16; f++)
        {
            probePool.Step(1f / 60f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            phaseAFrames.Add(ImageToLuma(probeVp.GetTexture().GetImage()));
        }
        ComputeTemporalStats(phaseAFrames, bgIgnoreMask, ProbeW, ProbeH,
            out double aAlt, out double aSpike, out double aMeanD2, out double aMaxD2);

        // Dedicated UseTaa = false SubViewport (Godot 4.7.2 keeps TAA projection jitter if UseTaa is toggled at runtime)
        var noTaaVolFx = new VolumetricCompositorEffect(probeFlowTex, probePool);
        noTaaVolFx.ApplyGraphicsSettings(probeGs);
        noTaaVolFx.SetWeather(
            Vector3.Zero,
            farValleyFogDensity: 0f,
            farFogHeightFalloff: 0.0075f,
            farFogBaseY: -8f,
            farFogStrength: 0f,
            farFogLightColor: Colors.Gray,
            cloudCover: 0f,
            lowCloudCover: 0f,
            highCloudCover: 0f,
            cloudType: 0f,
            precipAbsorption: 0f,
            cloudShadowStrength: 0f);
        noTaaVolFx.SetAtmosphere(
            sunDir,
            1.35f,
            new Color(1.0f, 0.96f, 0.90f),
            new Color(0.28f, 0.34f, 0.42f),
            extinctionScale: 0.95f);
        var noTaaVp = new SubViewport
        {
            Size = new Vector2I(ProbeW, ProbeH),
            OwnWorld3D = true,
            UseTaa = false,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        noTaaVp.AddChild(new WorldEnvironment
        {
            Environment = env,
            Compositor = new Compositor
            {
                CompositorEffects = new Godot.Collections.Array<CompositorEffect> { noTaaVolFx }
            }
        });
        noTaaVp.AddChild(new DirectionalLight3D
        {
            LightEnergy = 1.45f,
            LightColor = new Color(1.0f, 0.96f, 0.90f),
            Transform = new Transform3D(Basis.LookingAt(-sunDir, Vector3.Up), new Vector3(0f, 60f, 0f))
        });
        noTaaVp.AddChild(new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = new Vector2(1800f, 1800f) },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.62f, 0.60f, 0.56f),
                Roughness = 0.88f
            }
        });
        var noTaaCam = new Camera3D
        {
            Fov = 58f,
            Far = 1200f,
            Current = true,
            Position = new Vector3(14.3f, 22f, 56f)
        };
        noTaaVp.AddChild(noTaaCam);
        var noTaaSparks = new GpuSparksSystem { Name = "Cut32cNoTaaSparkProbe" };
        noTaaVp.AddChild(noTaaSparks);
        AddChild(noTaaVp);
        noTaaCam.LookAt(new Vector3(14.3f, 7f, -7.4f), Vector3.Up);
        noTaaSparks.EnsureInitialized();

        // Phase B1: UseTaa = false — Steady Plume, 16 scored frames
        for (int f = 0; f < 3; f++)
        {
            probePool.Step(1f / 60f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var phaseB1Frames = new List<float[]>(16);
        for (int f = 0; f < 16; f++)
        {
            probePool.Step(1f / 60f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            phaseB1Frames.Add(ImageToLuma(noTaaVp.GetTexture().GetImage()));
        }
        ComputeTemporalStats(phaseB1Frames, bgIgnoreMask, ProbeW, ProbeH,
            out double b1Alt, out double b1Spike, out double b1MeanD2, out double b1MaxD2);

        // Phase B2: UseTaa = false — Expanding Explosion crossing r = 3.0m, 16 scored frames
        probePool.ClearAll();
        probePool.SpawnEmitter(
            VolumetricEmitterPool.EmitterFireball,
            startPos: new Vector3(14.3f, 4.5f, -7.4f),
            endPos: new Vector3(14.3f, 6.5f, -7.4f),
            velStart: Vector3.Zero,
            velEnd: Vector3.Zero,
            radiusA0: 2.0f,
            radiusA1: 4.4f,
            radiusB0: 2.2f,
            radiusB1: 4.8f,
            density0: 2.4f,
            density1: 1.6f,
            temp0: 1.35f,
            temp1: 0.85f,
            tint0: new Color(0.42f, 0.36f, 0.30f),
            tint1: new Color(0.20f, 0.19f, 0.18f),
            lifetime: 0.60f,
            flowSpeed: 0.4f,
            softness: 0.40f,
            drag: 0f,
            buoyancy: 0f,
            priority: 10);
        probePool.Step(0f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var phaseB2Frames = new List<float[]>(16);
        for (int f = 0; f < 16; f++)
        {
            probePool.Step(1f / 60f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            phaseB2Frames.Add(ImageToLuma(noTaaVp.GetTexture().GetImage()));
        }
        ComputeTemporalStats(phaseB2Frames, bgIgnoreMask, ProbeW, ProbeH,
            out double b2Alt, out double b2Spike, out double b2MeanD2, out double b2MaxD2);

        // Phase C: UseTaa = true — Gentle camera pan 0.08m/frame across active smoke + ground MBOIT shadow, 12 scored frames
        probePool.ClearAll();
        probePool.SpawnEmitter(
            VolumetricEmitterPool.EmitterSmoke,
            startPos: new Vector3(14.3f, 4f, -7.4f),
            endPos: new Vector3(14.3f, 14f, -7.4f),
            velStart: Vector3.Zero,
            velEnd: Vector3.Zero,
            radiusA0: 4.0f,
            radiusA1: 4.0f,
            radiusB0: 4.5f,
            radiusB1: 4.5f,
            density0: 2.2f,
            density1: 2.2f,
            temp0: 0f,
            temp1: 0f,
            tint0: new Color(0.16f, 0.16f, 0.17f),
            tint1: new Color(0.14f, 0.14f, 0.15f),
            lifetime: 10.0f,
            flowSpeed: 0.2f,
            softness: 0.40f,
            drag: 0f,
            buoyancy: 0f,
            priority: 10);
        probePool.Step(0f);
        Vector3 panBaseCam = new(14.3f - 1.6f, 22f, 56f);
        Vector3 panBaseTarget = new(14.3f, 7f, -7.4f);
        for (int f = 0; f < 4; f++)
        {
            Vector3 panOffset = new((f - 4) * 0.08f, 0f, 0f);
            cam.Position = panBaseCam + panOffset;
            cam.LookAt(panBaseTarget + panOffset, Vector3.Up);
            probePool.Step(1f / 60f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var phaseCFrames = new List<float[]>(12);
        for (int f = 0; f < 12; f++)
        {
            Vector3 panOffset = new(f * 0.08f, 0f, 0f);
            cam.Position = panBaseCam + panOffset;
            cam.LookAt(panBaseTarget + panOffset, Vector3.Up);
            probePool.Step(1f / 60f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            phaseCFrames.Add(ImageToLuma(probeVp.GetTexture().GetImage()));
        }
        ComputeTemporalStats(phaseCFrames, bgIgnoreMask, ProbeW, ProbeH,
            out double cAlt, out double cSpike, out double cMeanD2, out double cMaxD2);

        // Phase D: GpuSparksSystem dedicated ROI — Burst sparks + dust motes + muzzle starburst, both UseTaa = false and UseTaa = true
        probePool.ClearAll();
        cam.Position = new Vector3(0f, 3.0f, 10.5f);
        cam.LookAt(new Vector3(0f, 3.0f, 0f), Vector3.Up);
        noTaaCam.Position = new Vector3(0f, 3.0f, 10.5f);
        noTaaCam.LookAt(new Vector3(0f, 3.0f, 0f), Vector3.Up);
        int roiX0 = ProbeW / 6;
        int roiX1 = (ProbeW * 5) / 6;
        int roiY0 = ProbeH / 8;
        int roiY1 = (ProbeH * 7) / 8;

        static void ComputeSparksRoiStats(
            List<float[]> frames,
            float[] bgLuma,
            int w,
            int x0,
            int x1,
            int y0,
            int y1,
            out int activeSparkPx,
            out double sparksAltFrac,
            out double sparksMeanD2,
            out double sparksMaxD2)
        {
            int nFrames = frames.Count;
            var activeInAny = new bool[bgLuma.Length];
            activeSparkPx = 0;
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int idx = y * w + x;
                    bool lit = false;
                    for (int t = 0; t < nFrames; t++)
                    {
                        if (MathF.Abs(frames[t][idx] - bgLuma[idx]) > 0.025f)
                        {
                            lit = true;
                            break;
                        }
                    }
                    if (lit)
                    {
                        activeInAny[idx] = true;
                        activeSparkPx++;
                    }
                }
            }

            long totalSamples = 0;
            long altCount = 0;
            double d2Sum = 0.0;
            sparksMaxD2 = 0.0;
            for (int t = 1; t < nFrames - 1; t++)
            {
                float[] prev = frames[t - 1];
                float[] curr = frames[t];
                float[] next = frames[t + 1];
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        int idx = y * w + x;
                        if (!activeInAny[idx])
                        {
                            continue;
                        }
                        float d1a = curr[idx] - prev[idx];
                        float d1b = next[idx] - curr[idx];
                        double d2 = Math.Abs(d1b - d1a);
                        d2Sum += d2;
                        if (d2 > sparksMaxD2)
                        {
                            sparksMaxD2 = d2;
                        }
                        if (d2 > 0.03 && d1a * d1b < 0f)
                        {
                            altCount++;
                        }
                        totalSamples++;
                    }
                }
            }
            double denom = Math.Max(1L, totalSamples);
            sparksAltFrac = altCount / denom;
            sparksMeanD2 = d2Sum / denom;
        }

        // Phase D1: UseTaa = false on dedicated noTaaVp
        noTaaSparks.ParticlesNode.SpeedScale = 1.0f;
        noTaaSparks.ClearAll();
        for (int f = 0; f < 3; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var bgNoTaaFrames = new List<float[]>(4);
        for (int f = 0; f < 4; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            bgNoTaaFrames.Add(ImageToLuma(noTaaVp.GetTexture().GetImage()));
        }
        float[] bgNoTaa = bgNoTaaFrames[^1];

        noTaaSparks.EmitSparkBurst(new Vector3(0f, 3.0f, 0f), Vector3.Up, 220, new Color(5.2f, 2.8f, 0.8f, 1.0f), 4.5f, 0.045f);
        noTaaSparks.EmitDustMotes(new Vector3(0f, 3.0f, 0f), Vector3.Up, 96, new Color(0.85f, 0.78f, 0.68f, 0.90f), 2.5f, 0.055f);
        noTaaSparks.EmitMuzzleStarburst(new Vector3(0f, 3.0f, 0f), new Color(5.6f, 3.2f, 1.1f, 1.0f), 0.95f, 0.14f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        noTaaSparks.ParticlesNode.SpeedScale = 0.0f;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var sparksNoTaaFrames = new List<float[]>(10);
        for (int f = 0; f < 10; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            sparksNoTaaFrames.Add(ImageToLuma(noTaaVp.GetTexture().GetImage()));
        }
        ComputeSparksRoiStats(sparksNoTaaFrames, bgNoTaa, ProbeW, roiX0, roiX1, roiY0, roiY1,
            out int dNoTaaActivePx, out double dNoTaaAltFrac, out double dNoTaaMeanD2, out double dNoTaaMaxD2);

        // Phase D2: UseTaa = true (live moving burst + starburst)
        probeSparks.ParticlesNode.SpeedScale = 1.0f;
        probeSparks.ClearAll();
        for (int f = 0; f < 4; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        float[] bgTaa = ImageToLuma(probeVp.GetTexture().GetImage());

        probeSparks.EmitSparkBurst(new Vector3(0f, 3.0f, 0f), Vector3.Up, 220, new Color(5.2f, 2.8f, 0.8f, 1.0f), 4.5f, 0.045f);
        probeSparks.EmitDustMotes(new Vector3(0f, 3.0f, 0f), Vector3.Up, 96, new Color(0.85f, 0.78f, 0.68f, 0.90f), 2.5f, 0.055f);
        probeSparks.EmitMuzzleStarburst(new Vector3(0f, 3.0f, 0f), new Color(5.6f, 3.2f, 1.1f, 1.0f), 0.95f, 0.65f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var sparksTaaFrames = new List<float[]>(10);
        for (int f = 0; f < 10; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            sparksTaaFrames.Add(ImageToLuma(probeVp.GetTexture().GetImage()));
        }
        ComputeSparksRoiStats(sparksTaaFrames, bgTaa, ProbeW, roiX0, roiX1, roiY0, roiY1,
            out int dTaaActivePx, out double dTaaAltFrac, out double dTaaMeanD2, out double dTaaMaxD2);

        GD.Print(
            $"SMOKE INFO: Cut 32c temporal probe | " +
            $"A(TAA steady): alt={aAlt:F5} spike={aSpike:F5} meanD2={aMeanD2:F5} maxD2={aMaxD2:F4} | " +
            $"B1(noTAA steady): alt={b1Alt:F5} spike={b1Spike:F5} meanD2={b1MeanD2:F5} maxD2={b1MaxD2:F4} | " +
            $"B2(noTAA expand): alt={b2Alt:F5} spike={b2Spike:F5} meanD2={b2MeanD2:F5} maxD2={b2MaxD2:F4} | " +
            $"C(TAA pan): alt={cAlt:F5} spike={cSpike:F5} meanD2={cMeanD2:F5} maxD2={cMaxD2:F4} | " +
            $"D_noTAA: activePx={dNoTaaActivePx} alt={dNoTaaAltFrac:F5} meanD2={dNoTaaMeanD2:F5} maxD2={dNoTaaMaxD2:F4} | " +
            $"D_TAA: activePx={dTaaActivePx} alt={dTaaAltFrac:F5} meanD2={dTaaMeanD2:F5} maxD2={dTaaMaxD2:F4}");

        probeVolFx.Enabled = false;
        noTaaVolFx.Enabled = false;
        probeVp.QueueFree();
        noTaaVp.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            probeVolFx.DisposeRdResources();
            noTaaVolFx.DisposeRdResources();
        }));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.KeepAlive(probeVolFx);
        GC.KeepAlive(noTaaVolFx);

        Check(aAlt < 0.00015 && aSpike < 0.00030 && aMeanD2 < 0.00060,
            $"Cut 32c Phase A (TAA steady) temporal stability failed: alt={aAlt:F5}, spike={aSpike:F5}, meanD2={aMeanD2:F5}");
        Check(b1Alt < 0.0010 && b1Spike < 0.0018 && b1MeanD2 < 0.0011,
            $"Cut 32c Phase B1 (no-TAA steady) temporal stability failed: alt={b1Alt:F5}, spike={b1Spike:F5}, meanD2={b1MeanD2:F5}");
        Check(b2Alt < 0.0018 && b2Spike < 0.0060,
            $"Cut 32c Phase B2 (no-TAA expanding fireball) temporal stability failed: alt={b2Alt:F5}, spike={b2Spike:F5}");
        Check(cAlt < 0.00060 && cSpike < 0.0012,
            $"Cut 32c Phase C (TAA pan + MBOIT shadow) temporal stability failed: alt={cAlt:F5}, spike={cSpike:F5}");
        Check(dNoTaaAltFrac < 0.01 && dNoTaaMeanD2 < 0.01,
            $"Cut 32c Phase D (no-TAA sparks) failed: activePx={dNoTaaActivePx}, alt={dNoTaaAltFrac:F5}, meanD2={dNoTaaMeanD2:F5}");
        Check(dTaaActivePx > 400 && dTaaMaxD2 < 0.45,
            $"Cut 32c Phase D (TAA sparks) failed: activePx={dTaaActivePx}, maxD2={dTaaMaxD2:F4}");
    }

    private async Task VerifyCut13f3b2GpuGroundCoverAsync(bool isHeadless)
    {
        Check(!FileAccess.FileExists("res://ground_cover.gdshader"),
            "Expected obsolete res://ground_cover.gdshader to be deleted");
        Check(GroundCoverLayout.ValidateNonOverlappingLayout(),
            "Expected non-overlapping GroundCoverLayout Cmd 0 / Cmd 1 buffer partitions");

        float hCanyon = GroundCoverLayout.ResolveSurfaceHeight(false, -10f, true, -10f, out float cdCanyon);
        float hDune = GroundCoverLayout.ResolveSurfaceHeight(false, 20f, true, 20f, out float cdDune);
        Check(MathF.Abs(hCanyon + 10f) < 1e-4f && MathF.Abs(cdCanyon) < 1e-4f,
            $"Expected Desert -10m canyon resolved to -10m with craterDelta=0, got h={hCanyon}, cd={cdCanyon}");
        Check(MathF.Abs(hDune - 20f) < 1e-4f && MathF.Abs(cdDune) < 1e-4f,
            $"Expected Desert +20m dune resolved to +20m with craterDelta=0, got h={hDune}, cd={cdDune}");
        GroundCoverLayout.ComputeDeltaNeighborhoodOrigin(0f, 0f, 768f, 192f, 8, out int tx0, out int tz0);
        Check(tx0 == 3 && tz0 == 3, $"Expected 2x2 delta origin (3,3) at Desert border (0,0), got ({tx0},{tz0})");

        string cullSrc = ComputeShaderLoader.LoadGlslSource(GroundCoverLayout.CullShaderPath);
        string vertSrc = ComputeShaderLoader.LoadGlslSource(GroundCoverLayout.IndirectVertexShaderPath);
        string fragSrc = ComputeShaderLoader.LoadGlslSource(GroundCoverLayout.IndirectFragmentShaderPath);
        Check(!string.IsNullOrWhiteSpace(cullSrc) && !string.IsNullOrWhiteSpace(vertSrc) && !string.IsNullOrWhiteSpace(fragSrc),
            "Expected embedded/res GroundCover GLSL shaders to load via ComputeShaderLoader");

        if (isHeadless)
        {
            using var headlessGc = new GroundCoverCompositorEffect();
            headlessGc._RenderCallback((int)CompositorEffect.EffectCallbackTypeEnum.PostOpaque, null!);
            headlessGc.DisposeRdResources();
            GD.Print("SMOKE INFO: Cut 13f-3b-2 headless GroundCoverCompositorEffect rd==null & layout verified");
            return;
        }

        // Build synthetic Desert base DEM (-10m canyon for z >= 0, +20m dune for z < 0) + absolute DeltaHeightTex
        const int desertDemRes = 257;
        byte[] desertDemBytes = new byte[desertDemRes * desertDemRes * 4];
        for (int z = 0; z < desertDemRes; z++)
        {
            float wz = -768f + z * (1536f / (desertDemRes - 1));
            float h = wz >= 0f ? -10f : 20f;
            for (int x = 0; x < desertDemRes; x++)
            {
                System.Runtime.InteropServices.MemoryMarshal.Write(
                    desertDemBytes.AsSpan((z * desertDemRes + x) * 4, 4), in h);
            }
        }
        using var desertDemTex = ImageTexture.CreateFromImage(
            Image.CreateFromData(desertDemRes, desertDemRes, false, Image.Format.Rf, desertDemBytes));

        var deltaImg = Image.CreateEmpty(16, 16, false, Image.Format.Rgbah);
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                // Absolute Desert height -10m inside tile [-192, 0] x [0, +192]
                deltaImg.SetPixel(x, y, new Color(-10f, 0.88f, 0f, 1f));
            }
        }
        using var desertDeltaTex = ImageTexture.CreateFromImage(deltaImg);

        // Build synthetic Sion emerald meadow mask & flat DEM for Sion probe
        var sionDemImg = Image.CreateEmpty(16, 16, false, Image.Format.Rh);
        sionDemImg.Fill(new Color(0f, 0f, 0f, 1f));
        using var sionDemTex = ImageTexture.CreateFromImage(sionDemImg);
        var sionMaskImg = Image.CreateEmpty(16, 16, false, Image.Format.Rgba8);
        sionMaskImg.Fill(new Color(0f, 1f, 0f, 0f));
        using var sionMaskTex = ImageTexture.CreateFromImage(sionMaskImg);

        var desertBaked = AtmosphereLutBaker.GetOrBake(ArenaMapKind.Desert);
        var sionBaked = AtmosphereLutBaker.GetOrBake(ArenaMapKind.Sion);
        using var probeFlowTex = new Texture3Drd();
        var probeGcFx = new GroundCoverCompositorEffect(probeFlowTex)
        {
            ProfilingEnabled = true
        };
        probeGcFx.SetActive(false);

        var probeVp = new SubViewport
        {
            Size = new Vector2I(480, 270),
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        var worldEnv = new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
                TonemapMode = Godot.Environment.ToneMapper.Agx
            },
            Compositor = new Compositor
            {
                CompositorEffects = new Godot.Collections.Array<CompositorEffect> { probeGcFx }
            }
        };
        probeVp.AddChild(worldEnv);
        var groundSlab = new MeshInstance3D
        {
            Position = new Vector3(0f, -10f, 60f),
            Mesh = new PlaneMesh { Size = new Vector2(400f, 400f) },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.45f, 0.35f, 0.22f) }
        };
        probeVp.AddChild(groundSlab);
        var cam = new Camera3D { Fov = 58f, Far = 2000f, Current = true };
        probeVp.AddChild(cam);
        AddChild(probeVp);
        cam.Position = new Vector3(-40f, -6f, 20f);
        cam.LookAt(new Vector3(-40f, -10f, 70f), Vector3.Up);

        for (int f = 0; f < 3; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var baselineImg = probeVp.GetTexture().GetImage();

        // 1. Desert canyon (-10m) with absolute DeltaHeightTex: must render non-zero dry scrub pixels
        probeGcFx.UpdateSnapshot(snap =>
        {
            snap.Active = true;
            snap.IsSion = false;
            snap.HasOuterDem = true;
            snap.MapSizeMeters = 1536f;
            snap.OuterDemGridRes = desertDemRes;
            snap.OuterDemTex = desertDemTex;
            snap.DeltaTile0 = new Vector4(-192f, 0f, 192f, 1f);
            snap.DeltaTile1 = default;
            snap.DeltaTile2 = default;
            snap.DeltaTile3 = default;
            snap.DeltaHeightTex0 = desertDeltaTex;
            snap.InnerMinY = -20f;
            snap.InnerMaxY = 40f;
            snap.SunDir = desertBaked.SunDirection;
            snap.SunEnergy = desertBaked.SunLightEnergy;
            snap.SunColor = desertBaked.SunLightColor;
            snap.HorizonElevRad = desertBaked.HorizonElevationRad;
            snap.HazeColor = desertBaked.HazeColor;
            snap.SkyViewTex = desertBaked.SkyViewTexture;
        });

        for (int f = 0; f < 3; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var desertGcImg = probeVp.GetTexture().GetImage();
        int desertChangedPx = CountDifferentPixels(desertGcImg, baselineImg, 0.04f);
        Check(probeGcFx.GroundCoverActive && desertChangedPx > 50,
            $"Expected Desert -10m canyon GroundCover to render >50 changed pixels, got {desertChangedPx} (active={probeGcFx.GroundCoverActive})");

        // 2. Sion meadow probe
        groundSlab.Position = Vector3.Zero;
        cam.Position = new Vector3(0f, 4f, 0f);
        cam.LookAt(new Vector3(0f, 0f, -40f), Vector3.Up);
        probeGcFx.SetActive(false);
        for (int f = 0; f < 2; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var sionBaselineImg = probeVp.GetTexture().GetImage();

        probeGcFx.UpdateSnapshot(snap =>
        {
            snap.Active = true;
            snap.IsSion = true;
            snap.HasOuterDem = false;
            snap.MapSizeMeters = 3072f;
            snap.DemMinY = 0f;
            snap.DemScaleSpan = 0f;
            snap.DemGridRes = 16f;
            snap.BaseDemTex = sionDemTex;
            snap.OuterDemTex = null;
            snap.BaseMaskTex = sionMaskTex;
            snap.DeltaHeightTex0 = null;
            snap.DeltaTile0 = default;
            snap.DeltaTile1 = default;
            snap.DeltaTile2 = default;
            snap.DeltaTile3 = default;
            snap.InnerMinY = -10f;
            snap.InnerMaxY = 20f;
            snap.SunDir = sionBaked.SunDirection;
            snap.SunEnergy = sionBaked.SunLightEnergy;
            snap.SunColor = sionBaked.SunLightColor;
            snap.HorizonElevRad = sionBaked.HorizonElevationRad;
            snap.HazeColor = sionBaked.HazeColor;
            snap.SkyViewTex = sionBaked.SkyViewTexture;
        });

        for (int f = 0; f < 3; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var sionGcImg = probeVp.GetTexture().GetImage();
        int sionChangedPx = CountDifferentPixels(sionGcImg, sionBaselineImg, 0.04f);
        Check(probeGcFx.GroundCoverActive && sionChangedPx > 100,
            $"Expected Sion meadow GroundCover to render >100 changed pixels, got {sionChangedPx} (active={probeGcFx.GroundCoverActive})");

        GD.Print($"SMOKE INFO: Cut 13f-3b-2 GPU GroundCover probe verified (desertPx={desertChangedPx}, sionPx={sionChangedPx}, gpuMs={probeGcFx.LastTotalGpuMs:F3})");

        probeGcFx.Enabled = false;
        probeGcFx.SetActive(false);
        probeVp.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        RenderingServer.CallOnRenderThread(Callable.From(probeGcFx.DisposeRdResources));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.KeepAlive(probeGcFx);

        // 3. Exercise NotificationPredelete RD cleanup path without manual DisposeRdResources()
        var predeleteComp = new Compositor
        {
            CompositorEffects = new Godot.Collections.Array<CompositorEffect>
            {
                CreatePredeleteGroundCoverProbeEffect(probeFlowTex, sionDemTex, sionMaskTex, sionBaked.SkyViewTexture)
            }
        };
        var predeleteWorldEnv = new WorldEnvironment
        {
            Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Sky, Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() } },
            Compositor = predeleteComp
        };
        var predeleteVp = new SubViewport
        {
            Size = new Vector2I(160, 90),
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        predeleteVp.AddChild(predeleteWorldEnv);
        predeleteVp.AddChild(new Camera3D { Fov = 58f, Far = 1000f, Current = true, Position = new Vector3(0f, 4f, 0f) });
        AddChild(predeleteVp);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        predeleteWorldEnv.Compositor = null;
        predeleteComp.CompositorEffects = new Godot.Collections.Array<CompositorEffect>();
        predeleteVp.QueueFree();
        predeleteComp = null!;
        predeleteWorldEnv = null!;
        predeleteVp = null!;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        RenderingServer.ForceSync();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private static GroundCoverCompositorEffect CreatePredeleteGroundCoverProbeEffect(
        Texture3Drd flowTex,
        Texture sionDemTex,
        Texture sionMaskTex,
        Texture skyViewTex)
    {
        var fx = new GroundCoverCompositorEffect(flowTex);
        fx.UpdateSnapshot(snap =>
        {
            snap.Active = true;
            snap.IsSion = true;
            snap.HasOuterDem = false;
            snap.MapSizeMeters = 3072f;
            snap.DemGridRes = 16f;
            snap.BaseDemTex = sionDemTex;
            snap.BaseMaskTex = sionMaskTex;
            snap.SkyViewTex = skyViewTex;
        });
        return fx;
    }

    private async Task VerifyCut15cKillShotCamAsync(bool isHeadless)
    {
        static void IsolateSafeSoloKillSetup(LocalArenaSession localSession, out ContenderState localC, out ContenderState victim)
        {
            var inner = localSession.Inner;
            localC = inner.State.Contenders[0];
            victim = inner.State.Contenders[3];

            // Ensure no hostile contender is within 200m of localC and no spectator is locking localC
            for (int i = 0; i < inner.State.Contenders.Count; i++)
            {
                var c = inner.State.Contenders[i];
                if (c.Id == localC.Id || inner.State.AreAllies(localC.Id, c.Id))
                {
                    continue;
                }
                if (c.Id == victim.Id)
                {
                    float fx = localC.X + MathF.Sin(localC.Yaw) * 38f;
                    float fz = localC.Z + MathF.Cos(localC.Yaw) * 38f;
                    inner.SetContenderPose(c.Id, fx, fz, localC.Yaw + MathF.PI);
                }
                else
                {
                    float farX = localC.X + 260f + i * 18f;
                    float farZ = localC.Z + 260f;
                    inner.SetContenderPose(c.Id, farX, farZ, 0f);
                }
            }

            var specs = inner.State.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                if (specs[i].Stance != SpectatorStance.Neutral && specs[i].TargetContenderId == localC.Id)
                {
                    specs[i].Stance = SpectatorStance.Neutral;
                    specs[i].TargetContenderId = null;
                }
            }
        }

        // 1. Solo kill on Sion: verify Engine.TimeScale drops < 0.25 and restores to 1.0 on unscaled wall-clock completion
        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
        _main.SetScriptedInput(new PlayerInput(0f, 0f, 0f, 0f, false, false, false));
        _main.SetPhysicsProcess(true);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var session1 = (LocalArenaSession)_main.Session;
        IsolateSafeSoloKillSetup(session1, out var local1, out var victim1);
        session1.Inner.ForceEliminateContender(victim1.Id, local1);

        // Step physics + process frames until KillShotCam triggers
        double minObservedTimeScale = 1.0;
        long tStart = System.Diagnostics.Stopwatch.GetTimestamp();
        double freq = System.Diagnostics.Stopwatch.Frequency;
        for (int i = 0; i < 16 && !_main.KillShotCam.IsActive; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Check(_main.KillShotCam.IsActive, "Expected KillShotCam to activate after safe Solo Sion kill");
        Check(_main.Hud.IsKillCamActive, "Expected Hud.IsKillCamActive == true during KillShotCam orbit");

        // Verify 0 B steady-state HUD allocations & 1 draw call during KillShotCam
        _main.Hud.Sync(_main.Session);
        long hudGcBefore = GC.GetAllocatedBytesForCurrentThread();
        _main.Hud.Sync(_main.Session);
        long hudGcAfter = GC.GetAllocatedBytesForCurrentThread();
        Check(hudGcAfter - hudGcBefore == 0,
            $"Expected 0 B managed allocations in Hud.Sync during KillShotCam, got {hudGcAfter - hudGcBefore} B");
        Check(_main.Hud.HbCanvas!.LastQuadCount > 0, "Expected KILL CONFIRM banner quads in Hud.HbCanvas");

        // Pump real frames up to 2.35s wall-clock (unscaled)
        bool sawLowTimeScale = false;
        bool sawAudioSlowdown = false;
        while ((System.Diagnostics.Stopwatch.GetTimestamp() - tStart) / freq < 2.35)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (Engine.TimeScale < minObservedTimeScale)
            {
                minObservedTimeScale = Engine.TimeScale;
            }
            if (Engine.TimeScale < 0.25)
            {
                sawLowTimeScale = true;
            }
            if (_main.Audio.CurrentPitchMultiplier < 0.6f)
            {
                sawAudioSlowdown = true;
            }
            if (!_main.KillShotCam.IsActive && (System.Diagnostics.Stopwatch.GetTimestamp() - tStart) / freq > 1.85)
            {
                break;
            }
        }

        Check(sawLowTimeScale, $"Expected Engine.TimeScale < 0.25 during Solo KillShotCam, min={minObservedTimeScale:F3}");
        Check(sawAudioSlowdown, $"Expected ArenaAudioSystem pitch slowdown < 0.6 during Solo KillShotCam, got {_main.Audio.CurrentPitchMultiplier:F3}");
        Check(!_main.KillShotCam.IsActive, "Expected KillShotCam to complete within 2.35s unscaled wall-clock time");
        Check(_main.KillShotCam.LastCancelReason == KillShotCamCancelReason.Completed,
            $"Expected KillShotCam completion reason Completed, got {_main.KillShotCam.LastCancelReason}");
        Check(Math.Abs(Engine.TimeScale - 1.0) < 1e-4, $"Expected Engine.TimeScale restored to 1.0 after completion, got {Engine.TimeScale:F4}");
        Check(!_main.Hud.IsKillCamActive, "Expected Hud.IsKillCamActive == false after completion");

        // 2. Simulated Key.W cancels active Solo KillShotCam immediately and restores Engine.TimeScale = 1.0
        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
        _main.SetScriptedInput(new PlayerInput(0f, 0f, 0f, 0f, false, false, false));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var session2 = (LocalArenaSession)_main.Session;
        IsolateSafeSoloKillSetup(session2, out var local2, out var victim2);
        session2.Inner.ForceEliminateContender(victim2.Id, local2);
        for (int i = 0; i < 16 && !_main.KillShotCam.IsActive; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Check(_main.KillShotCam.IsActive, "Expected KillShotCam active before Key.W cancel probe");

        // Wait until time scale drops < 0.25
        long tWait = System.Diagnostics.Stopwatch.GetTimestamp();
        while (Engine.TimeScale >= 0.25 && (System.Diagnostics.Stopwatch.GetTimestamp() - tWait) / freq < 0.4)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Check(Engine.TimeScale < 0.25, $"Expected Engine.TimeScale < 0.25 before Key.W cancel, got {Engine.TimeScale:F3}");

        var wPress = new InputEventKey { Keycode = Key.W, PhysicalKeycode = Key.W, Pressed = true };
        Input.ParseInputEvent(wPress);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        Check(!_main.KillShotCam.IsActive, "Expected Key.W to cancel KillShotCam immediately");
        Check(_main.KillShotCam.LastCancelReason == KillShotCamCancelReason.PlayerInput,
            $"Expected PlayerInput cancel reason after Key.W, got {_main.KillShotCam.LastCancelReason}");
        Check(Math.Abs(Engine.TimeScale - 1.0) < 1e-4, $"Expected Engine.TimeScale == 1.0 immediately after Key.W cancel, got {Engine.TimeScale:F4}");

        // 3. Escape / PauseOverlay cancels KillShotCam and restores Engine.TimeScale = 1.0 immediately
        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
        _main.SetScriptedInput(new PlayerInput(0f, 0f, 0f, 0f, false, false, false));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var session3 = (LocalArenaSession)_main.Session;
        IsolateSafeSoloKillSetup(session3, out var local3, out var victim3);
        session3.Inner.ForceEliminateContender(victim3.Id, local3);
        for (int i = 0; i < 16 && !_main.KillShotCam.IsActive; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Check(_main.KillShotCam.IsActive, "Expected KillShotCam active before Escape/Pause cancel probe");

        var escPress = new InputEventKey { Keycode = Key.Escape, PhysicalKeycode = Key.Escape, Pressed = true };
        Input.ParseInputEvent(escPress);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(!_main.KillShotCam.IsActive, "Expected Escape/PauseOverlay to cancel KillShotCam immediately");
        Check(Math.Abs(Engine.TimeScale - 1.0) < 1e-4, $"Expected Engine.TimeScale == 1.0 in PauseOverlay, got {Engine.TimeScale:F4}");

        // Resume back cleanly to InMatch
        var escResume = new InputEventKey { Keycode = Key.Escape, PhysicalKeycode = Key.Escape, Pressed = true };
        Input.ParseInputEvent(escResume);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _main.SetScriptedInput(null);
        Engine.TimeScale = 1.0;

        GD.Print($"SMOKE INFO: Cut 15c KillShotCam verified (headless={isHeadless}, minTimeScale={minObservedTimeScale:F3}, restoredTimeScale={Engine.TimeScale:F2})");
    }

    private async Task VerifyCut36cRespawnDropAndOfflinePauseAsync(bool isHeadless)
    {
        var (coreMesh, petalMesh) = _main.Arena.GetDropPodMeshesForTest();

        // 1. Solo In-Match Respawn Drop (WaitingForRespawnWave -> Wave 1 Deploying) Frame-0 camera + pod visibility
        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
        _main.SetScriptedInput(new PlayerInput(0f, 0f, 0f, 0f, false, false, false));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var solo = (LocalArenaSession)_main.Session;
        var local = solo.LocalContender;
        Check(local.IsGroundedActive, $"Cut36c: expected grounded active before elimination, got {local.Lifecycle}");

        // Force eliminate local player -> WaitingForRespawnWave
        solo.Inner.ForceEliminateContender(local.Id);
        for (int i = 0; i < 12 && local.Lifecycle != ContenderLifecycle.WaitingForRespawnWave; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Check(local.Lifecycle == ContenderLifecycle.WaitingForRespawnWave,
            $"Cut36c: expected WaitingForRespawnWave after ForceEliminateContender, got {local.Lifecycle}");

        // Advance past Wave 1 (85.0s) and catch Frame 0 of Deploying
        solo.ViewState.Time = 84.95f;
        for (int i = 0; i < 40 && local.Lifecycle != ContenderLifecycle.Deploying; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
        Check(local.Lifecycle == ContenderLifecycle.Deploying,
            $"Cut36c: expected Deploying after Wave 1 trigger, got {local.Lifecycle}");

        // Execute exact Frame 0 of respawn drop presentation
        _main._Process(1.0 / 60.0);
        float dropGroundY = solo.ViewState.Terrain.SampleHeight(local.X, local.Z);
        int coreVis = _main.Arena.PartPool.GetVisibleInstanceCount(coreMesh);
        int petalVis = _main.Arena.PartPool.GetVisibleInstanceCount(petalMesh);
        Check(_main.OrbitalPodCamBlend >= 0.99f,
            $"Cut36c: expected Frame-0 OrbitalPodCamBlend==1.0 on Wave 1 respawn, got {_main.OrbitalPodCamBlend:F3}");
        Check(MathF.Abs(_main.CameraPitch - Mathf.DegToRad(34f)) < 0.03f,
            $"Cut36c: expected Frame-0 drop CameraPitch~34deg on Wave 1 respawn, got {Mathf.RadToDeg(_main.CameraPitch):F2}deg");
        Check(_main.Camera.GlobalPosition.Y > dropGroundY + 200f,
            $"Cut36c: expected Frame-0 camera at pod altitude (> {dropGroundY + 200f:F1}), got {_main.Camera.GlobalPosition.Y:F1}");
        Check(_main.IsDropReticleVisible, "Cut36c: expected drop reticle visible on Frame 0 of Wave 1 respawn");
        Check(coreVis >= 1 && petalVis >= 4,
            $"Cut36c: expected pod CoreMesh>=1 & PetalMesh>=4 visible on Frame 0 of Wave 1 respawn, got core={coreVis}, petals={petalVis}");

        // 2. Match-2 Reset parity (fresh drop on Reset)
        _main.Reset(43, ArenaMapKind.Sion, skipInitialDrop: false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(_main.BuildPauseAttribution() == "Data: swisstopo",
            $"Cut36c: expected Sion Pause attribution 'Data: swisstopo', got '{_main.BuildPauseAttribution()}'");
        int m2CoreVis = _main.Arena.PartPool.GetVisibleInstanceCount(coreMesh);
        int m2PetalVis = _main.Arena.PartPool.GetVisibleInstanceCount(petalMesh);
        Check(_main.OrbitalPodCamBlend >= 0.99f && m2CoreVis >= 1 && m2PetalVis >= 4 && _main.IsDropReticleVisible,
            $"Cut36c: Match-2 Reset drop parity failed (blend={_main.OrbitalPodCamBlend:F2}, core={m2CoreVis}, petals={m2PetalVis}, reticle={_main.IsDropReticleVisible})");

        // 3. Offline Solo TACTICAL PAUSE (PauseOverlay + Settings-from-PauseOverlay) vs ListenHost MATCH LIVE
        _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
        _main.SetScriptedInput(new PlayerInput(0f, 0f, 0f, 0f, false, false, false));
        await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        _main.SetScreenMode(ClientScreenMode.PauseOverlay);
        _main.ThingUi.PumpNow();
        Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
            $"Cut36c: expected 0 ThingUi diagnostics in PauseOverlay, got {_main.ThingUi.LastFrameDiagnosticsCount}");
        Check(_main.IsSoloSimulationPaused, "Cut36c: expected IsSoloSimulationPaused=true in Solo PauseOverlay");
        Check(_main.Hud.IsSimulationPaused, "Cut36c: expected Hud.IsSimulationPaused=true in Solo PauseOverlay");
        Check(_main.Audio.IsWorldPaused, "Cut36c: expected Audio.IsWorldPaused=true in Solo PauseOverlay");
        Check(_main.BuildPauseContextLine().Contains("SOLO  •", StringComparison.Ordinal),
            $"Cut36c: expected SOLO in pause context, got '{_main.BuildPauseContextLine()}'");
        Check(_main.BuildPauseTelemetryLine().Contains("RING ", StringComparison.Ordinal)
            && _main.BuildPauseControlsSummary().Contains("Bolt", StringComparison.Ordinal)
            && _main.BuildPauseAttribution().Length == 0,
            "Cut36c: expected Pause telemetry, controls cheatsheet, and empty Desert attribution");
        Check(_main.Precipitation.ParticlesNode.SpeedScale == 0.0,
            $"Cut36c: expected Precipitation SpeedScale==0 while Solo paused, got {_main.Precipitation.ParticlesNode.SpeedScale}");
        Check(_main.Arena.GpuSparks.ParticlesNode.SpeedScale == 0.0,
            $"Cut36c: expected GpuSparks SpeedScale==0 while Solo paused, got {_main.Arena.GpuSparks.ParticlesNode.SpeedScale}");
        var volEmBuf = new byte[VolumetricEmitterPool.MaxEmitters * VolumetricEmitterPool.EmitterStrideBytes];
        var volImpBuf = new byte[VolumetricEmitterPool.MaxFlowImpulses * VolumetricEmitterPool.ImpulseStrideBytes];
        var volVtxBuf = new byte[VolumetricEmitterPool.MaxVortexBrushes * VolumetricEmitterPool.VortexStrideBytes];
        _main.Arena.Volumetrics.CopyRenderSnapshot(volEmBuf, volImpBuf, volVtxBuf, out _, out _, out _, out _, out float pausedVolDt);
        Check(pausedVolDt == 0f,
            $"Cut36c: expected VolumetricEmitterPool.CopyRenderSnapshot dt==0 while Solo paused, got {pausedVolDt}");

        // UI audio must remain live while world audio is paused
        Check(_main.Audio.PlayUi("ui_pickup_module"), "Cut36c: expected PlayUi to succeed while Solo world audio is paused");
        Check(_main.Audio.ActiveUiVoiceCount > 0, "Cut36c: expected UI voice active while Solo world audio is paused");

        float pausedSimTime = _main.Session.ViewState.Time;
        float pausedElapsed = _main.ElapsedSeconds;

        for (int i = 0; i < 18; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        // Open Settings from PauseOverlay -> must stay paused
        _main.OpenSettingsFromCurrentScreen();
        Check(_main.IsSoloSimulationPaused, "Cut36c: expected IsSoloSimulationPaused=true in Settings-from-PauseOverlay");
        for (int i = 0; i < 14; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        _main.CloseSettings();
        Check(_main.ScreenMode == ClientScreenMode.PauseOverlay && _main.IsSoloSimulationPaused,
            "Cut36c: expected CloseSettings to return to PauseOverlay still paused");

        Check(MathF.Abs(_main.Session.ViewState.Time - pausedSimTime) < 1e-5f,
            $"Cut36c: Solo ViewState.Time advanced while paused ({pausedSimTime:F4} -> {_main.Session.ViewState.Time:F4})");
        Check(MathF.Abs(_main.ElapsedSeconds - pausedElapsed) < 1e-5f,
            $"Cut36c: Solo ElapsedSeconds advanced while paused ({pausedElapsed:F4} -> {_main.ElapsedSeconds:F4})");

        // Resume Solo cleanly
        _main.SetScreenMode(ClientScreenMode.InMatch);
        Check(!_main.IsSoloSimulationPaused && !_main.Hud.IsSimulationPaused && !_main.Audio.IsWorldPaused,
            "Cut36c: expected pause flags cleared on InMatch resume");
        Check(_main.Precipitation.ParticlesNode.SpeedScale == 1.0 && _main.Arena.GpuSparks.ParticlesNode.SpeedScale == 1.0,
            "Cut36c: expected particle SpeedScale restored to 1.0 on resume");
        for (int i = 0; i < 6; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        }
        Check(_main.Session.ViewState.Time > pausedSimTime && _main.ElapsedSeconds > pausedElapsed,
            "Cut36c: expected Solo simulation and clocks to advance after resume");
        _main.Arena.Volumetrics.CopyRenderSnapshot(volEmBuf, volImpBuf, volVtxBuf, out _, out _, out _, out _, out float resumedVolDt);
        Check(resumedVolDt > 0f,
            $"Cut36c: expected VolumetricEmitterPool.CopyRenderSnapshot dt>0 after resume, got {resumedVolDt}");

        // 4. ListenHost PauseOverlay must keep host simulation LIVE
        _main.StartListenHostSession(
            hostArg: "127.0.0.1:0",
            callsign: "SmokeHost",
            mapKind: ArenaMapKind.Desert,
            serverName: "SmokeHost",
            startInLobby: false,
            listOnPublicDirectory: false,
            fallbackToLocalOnFailure: false);
        await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        _main.SetScreenMode(ClientScreenMode.PauseOverlay);
        Check(!_main.IsSoloSimulationPaused, "Cut36c: ListenHost PauseOverlay must NOT pause simulation");
        Check(_main.BuildPauseContextLine().Contains("MATCH LIVE", StringComparison.Ordinal),
            $"Cut36c: expected MATCH LIVE in ListenHost pause context, got '{_main.BuildPauseContextLine()}'");
        float hostTimeBefore = _main.Session.ViewState.Time;
        for (int i = 0; i < 10; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Check(_main.Session.ViewState.Time > hostTimeBefore,
            $"Cut36c: expected ListenHost ViewState.Time to advance in PauseOverlay ({hostTimeBefore:F4} -> {_main.Session.ViewState.Time:F4})");

        // Restore Solo clean state
        _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
        _main.SetScreenMode(ClientScreenMode.InMatch);
        _main.SetScriptedInput(null);
        GD.Print($"SMOKE INFO: Cut 36c Respawn Drop + Offline Solo Tactical Pause verified (headless={isHeadless}, wave1Core={coreVis}, wave1Petals={petalVis}, m2Core={m2CoreVis})");
    }

    private void CheckFinitePositiveLut(string label, Image img, int expectedW, int expectedH)
    {
        Check(img.GetFormat() == Image.Format.Rgbah, $"Expected {label} format Rgbah, got {img.GetFormat()}");
        Check(img.GetWidth() == expectedW && img.GetHeight() == expectedH,
            $"Expected {label} size {expectedW}x{expectedH}, got {img.GetWidth()}x{img.GetHeight()}");
        bool allValid = true;
        float maxSum = 0f;
        int w = img.GetWidth();
        int h = img.GetHeight();
        for (int y = 0; y < h; y += Math.Max(1, h / 8))
        {
            for (int x = 0; x < w; x += Math.Max(1, w / 8))
            {
                Color c = img.GetPixel(x, y);
                if (!float.IsFinite(c.R) || !float.IsFinite(c.G) || !float.IsFinite(c.B) ||
                    c.R < 0f || c.G < 0f || c.B < 0f)
                {
                    allValid = false;
                }
                maxSum = MathF.Max(maxSum, c.R + c.G + c.B);
            }
        }
        Check(allValid && maxSum > 0f, $"Expected finite positive values in {label} LUT (valid={allValid}, maxSum={maxSum:F4})");
    }

    private void CheckSkyViewHorizonContinuity(string label, Image skyView)
    {
        int yBelow = AtmosphereLutBaker.SkyViewHeight / 2 - 1;
        int yAbove = AtmosphereLutBaker.SkyViewHeight / 2;
        float worstRelJump = 0f;
        for (int x = 0; x < skyView.GetWidth(); x += 8)
        {
            Color cBelow = skyView.GetPixel(x, yBelow);
            Color cAbove = skyView.GetPixel(x, yAbove);
            float lBelow = cBelow.R * 0.2126f + cBelow.G * 0.7152f + cBelow.B * 0.0722f;
            float lAbove = cAbove.R * 0.2126f + cAbove.G * 0.7152f + cAbove.B * 0.0722f;
            float rel = MathF.Abs(lAbove - lBelow) / MathF.Max(1e-4f, lAbove);
            if (rel > worstRelJump) worstRelJump = rel;
        }
        Check(worstRelJump <= 0.05f,
            $"Expected smooth below-horizon SkyView seam <= 5% on {label} (y={yBelow}->y={yAbove}), got {worstRelJump * 100f:F2}%");
    }

    private static int CountPremulViolations(Image img, float tolerance)
    {
        int count = 0;
        int w = img.GetWidth();
        int h = img.GetHeight();
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Color c = img.GetPixel(x, y);
                float maxRgb = MathF.Max(c.R, MathF.Max(c.G, c.B));
                if (maxRgb > c.A + tolerance)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static int CountNonZeroAlphaPixels(Image img, float minAlpha)
    {
        int count = 0;
        int w = img.GetWidth();
        int h = img.GetHeight();
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (img.GetPixel(x, y).A > minAlpha) count++;
            }
        }
        return count;
    }

    private static int CountDifferentPixels(Image a, Image b, float threshold)
    {
        int count = 0;
        int w = Math.Min(a.GetWidth(), b.GetWidth());
        int h = Math.Min(a.GetHeight(), b.GetHeight());
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Color ca = a.GetPixel(x, y);
                Color cb = b.GetPixel(x, y);
                float diff = MathF.Abs(ca.R - cb.R) + MathF.Abs(ca.G - cb.G) + MathF.Abs(ca.B - cb.B) + MathF.Abs(ca.A - cb.A);
                if (diff > threshold) count++;
            }
        }
        return count;
    }

    private async Task VerifyCut17aWeatherAndShadersAsync(bool isHeadless)
    {
        Check(VolumetricCompositorEffect.FrameUboBytes == 512,
            $"Expected VolumetricCompositorEffect.FrameUboBytes == 512, got {VolumetricCompositorEffect.FrameUboBytes}");
        Check(VolumetricCompositorEffect.NativeFrameUboSizeBytes == 512,
            $"Expected VolumetricFrameUbo Marshal.SizeOf == 512 B, got {VolumetricCompositorEffect.NativeFrameUboSizeBytes}");

        // Cut 38c: GameSettings defaults to Clear + Day TimeOfDay; GraphicsSettings defaults to VolumetricCloudsEnabled=true
        var defGame = new GameSettings();
        var defGfx = new GraphicsSettings();
        Check(defGame.DefaultWeatherMode == WeatherMode.Clear,
            $"Expected GameSettings default weather Clear, got {defGame.DefaultWeatherMode}");
        Check(defGame.DefaultTimeOfDayMode == TimeOfDayMode.Day,
            $"Expected GameSettings default time-of-day Day, got {defGame.DefaultTimeOfDayMode}");
        Check(defGfx.VolumetricCloudsEnabled,
            "Expected GraphicsSettings.VolumetricCloudsEnabled default true");

        // Verify ComputeShaderLoader loads updated Cut 17a GLSL sources cleanly
        string flowGlsl = ComputeShaderLoader.LoadGlslSource("res://flow_field_step.glsl");
        string compGlsl = ComputeShaderLoader.LoadGlslSource("res://volumetric_composite.glsl");
        Check(flowGlsl.Contains("weatherWindParams", StringComparison.Ordinal),
            "Expected flow_field_step.glsl to bind weatherWindParams");
        Check(compGlsl.Contains("evalAnalyticalHeightFog", StringComparison.Ordinal),
            "Expected volumetric_composite.glsl to contain evalAnalyticalHeightFog");

        // Verify surface wetness/snow shaders declare rtd_weather_surface cleanly
        foreach (string shaderPath in new[]
        {
            "res://terrain_surface.gdshader",
            "res://urban_street.gdshader",
            "res://sion_building_intact.gdshader",
            "res://sion_building.gdshader"
        })
        {
            Shader? sh = GD.Load<Shader>(shaderPath);
            Check(sh is not null && sh.Code.Contains("rtd_weather_surface", StringComparison.Ordinal),
                $"Expected {shaderPath} to load and declare rtd_weather_surface");
        }

        _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
        Check(_main.Failure is null, $"Cut 17a Sion Reset failed: {_main.Failure}");
        if (_main.Failure is not null || _main.Session is not LocalArenaSession localSession)
        {
            return;
        }

        _main.SetPhysicsProcess(false);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        // Automated runs stay strictly offline/deterministic when RTD_WEATHER is unset
        Check(localSession.ViewState.Weather.Mode == WeatherMode.Clear,
            $"Expected automated Smoke Sion session to stay deterministic Clear, got {localSession.ViewState.Weather.Mode}");
        {
            string? savedWeatherEnv = System.Environment.GetEnvironmentVariable("RTD_WEATHER");
            try
            {
                System.Environment.SetEnvironmentVariable("RTD_WEATHER", null);
                WeatherMode unsetMode = _main.ResolveStartupWeatherMode(out bool unsetOverride);
                Check(!unsetOverride && unsetMode == WeatherMode.Clear,
                    $"Cut 32b: expected unset RTD_WEATHER to keep automated Clear, got mode={unsetMode} override={unsetOverride}");

                System.Environment.SetEnvironmentVariable("RTD_WEATHER", "rain");
                WeatherMode rainMode = _main.ResolveStartupWeatherMode(out bool rainOverride);
                WeatherState rainState = _main.ResolveEffectiveWeather(rainMode, ArenaMapKind.Sion, rainOverride);
                Check(rainOverride && rainMode == WeatherMode.RainStorm && rainState.Mode == WeatherMode.RainStorm,
                    $"Cut 32b: expected RTD_WEATHER=rain to resolve RainStorm, got mode={rainMode} state={rainState.Mode} override={rainOverride}");

                System.Environment.SetEnvironmentVariable("RTD_WEATHER", "live");
                WeatherMode liveMode = _main.ResolveStartupWeatherMode(out bool liveOverride);
                WeatherState liveState = _main.ResolveEffectiveWeather(liveMode, ArenaMapKind.Sion, liveOverride);
                Check(liveOverride && liveMode == WeatherMode.LiveSion && liveState.Mode == WeatherMode.LiveSion,
                    $"Cut 32b: expected RTD_WEATHER=live to resolve LiveSion without Clear clamp, got mode={liveMode} state={liveState.Mode} override={liveOverride}");

                string? savedTodEnv = System.Environment.GetEnvironmentVariable("RTD_TIME_OF_DAY");
                try
                {
                    System.Environment.SetEnvironmentVariable("RTD_TIME_OF_DAY", "dawn");
                    TimeOfDayMode dawnTod = _main.ResolveStartupTimeOfDayMode(WeatherMode.RainStorm, out bool dawnOverride);
                    WeatherState dawnRain = _main.ResolveEffectiveWeather(WeatherMode.RainStorm, dawnTod, ArenaMapKind.Sion, true, dawnOverride);
                    Check(dawnOverride && dawnTod == TimeOfDayMode.Dawn && dawnRain.TimeOfDay == TimeOfDayMode.Dawn && dawnRain.SolarElevationDeg == 7f,
                        $"Cut 37x: expected RTD_TIME_OF_DAY=dawn with RainStorm to resolve Dawn (7 deg), got tod={dawnTod} el={dawnRain.SolarElevationDeg}");
                }
                finally
                {
                    System.Environment.SetEnvironmentVariable("RTD_TIME_OF_DAY", savedTodEnv);
                }
            }
            finally
            {
                System.Environment.SetEnvironmentVariable("RTD_WEATHER", savedWeatherEnv);
            }
        }

        // Ruling 2B: Fog sensor HUD indicator must keep 0 B steady-state GC
        localSession.ApplyAuthoritativeWeather(WeatherPresets.OvercastFog);
        _main.Atmosphere.SnapWeather(WeatherPresets.OvercastFog);
        _main.Hud.Sync(_main.Session);
        _main.Hud.Sync(_main.Session);
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            _main.Hud.Sync(_main.Session);
        }
        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        Check(gcDelta == 0, $"Expected 0 B steady-state Hud.Sync x16 under OvercastFog sensor badge, got {gcDelta} B");

        // Ruling 1B: NightClear drives moon directional light + widened headlamp + unshadowed bounce & local spill
        localSession.ApplyAuthoritativeWeather(WeatherPresets.NightClear);
        _main.Atmosphere.SnapWeather(WeatherPresets.NightClear);
        _main.Arena.SetNightFactor(_main.Atmosphere.NightFactor);
        _main.Arena.Sync(_main.Session, 3.0f, 1f / 60f, 1f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        Check(_main.Atmosphere.NightFactor > 0.9f,
            $"Expected NightClear NightFactor > 0.9, got {_main.Atmosphere.NightFactor:F3}");
        Check(_main.Atmosphere.Sun.LightEnergy >= 0.45f && _main.Atmosphere.Sun.LightEnergy <= 0.70f,
            $"Expected moonlight LightEnergy in [0.45, 0.70], got {_main.Atmosphere.Sun.LightEnergy:F3}");
        Check(_main.Atmosphere.Sun.LightColor.B > _main.Atmosphere.Sun.LightColor.R,
            $"Expected cool silver-blue moonlight tint B > R, got {_main.Atmosphere.Sun.LightColor}");
        Check(!_main.Atmosphere.Environment.SdfgiEnabled,
            $"Expected SDFGI permanently disabled at night, got {_main.Atmosphere.Environment.SdfgiEnabled}");
        Check(_main.Atmosphere.Environment.AmbientLightSource == Godot.Environment.AmbientSource.Sky,
            $"Expected continuous Sky ambient at night, got {_main.Atmosphere.Environment.AmbientLightSource}");
        Check(_main.Atmosphere.Environment.AmbientLightEnergy >= 0.35f,
            $"Expected lifted moonlit AmbientLightEnergy >= 0.35, got {_main.Atmosphere.Environment.AmbientLightEnergy:F3}");
        Check(!_main.Arena.PlayerHeadlight.ShadowEnabled && _main.Arena.PlayerHeadlight.LightVolumetricFogEnergy == 0f,
            "Expected PlayerHeadlight unshadowed with zero volumetric fog energy");
        Check(!_main.Arena.PlayerHeadlightBounce.ShadowEnabled && _main.Arena.PlayerHeadlightBounce.LightVolumetricFogEnergy == 0f,
            "Expected PlayerHeadlightBounce unshadowed with zero volumetric fog energy");
        Check(!_main.Arena.PlayerHeadlightSpill.ShadowEnabled && _main.Arena.PlayerHeadlightSpill.LightVolumetricFogEnergy == 0f,
            "Expected PlayerHeadlightSpill unshadowed with zero volumetric fog energy");
        Check(_main.Arena.PlayerHeadlight.Visible,
            "Expected local player mech SpotLight3D headlight visible at night (NightFactor > 0.5)");
        Check(_main.Arena.PlayerHeadlightSpill.Visible && _main.Arena.PlayerHeadlightSpill.LightEnergy > 0.5f,
            $"Expected local-rig spill OmniLight3D active at night, vis={_main.Arena.PlayerHeadlightSpill.Visible} energy={_main.Arena.PlayerHeadlightSpill.LightEnergy:F3}");

        // Guarantee bounce activates when aiming at nearby geometry at night
        if (!_main.Arena.PlayerHeadlightBounce.Visible)
        {
            var localPlayer = localSession.ViewState.Contenders[_main.Session.LocalContenderId];
            float savedPx = localPlayer.X;
            float savedPz = localPlayer.Z;
            float savedPyaw = localPlayer.Yaw;
            localSession.Inner.SetContenderPose(localPlayer.Id, -215.0f, -112.5f, MathF.Atan2(27f, 1f));
            _main.Arena.Sync(_main.Session, 3.05f, 0.05f, 1f);
            Check(_main.Arena.PlayerHeadlightBounce.Visible && _main.Arena.PlayerHeadlightBounce.LightEnergy > 0f,
                $"Expected PlayerHeadlightBounce active when aiming at Sion geometry, vis={_main.Arena.PlayerHeadlightBounce.Visible} energy={_main.Arena.PlayerHeadlightBounce.LightEnergy:F3}");
            localSession.Inner.SetContenderPose(localPlayer.Id, savedPx, savedPz, savedPyaw);
        }
        else
        {
            Check(_main.Arena.PlayerHeadlightBounce.LightEnergy > 0f,
                $"Expected positive PlayerHeadlightBounce LightEnergy, got {_main.Arena.PlayerHeadlightBounce.LightEnergy:F3}");
        }

        // Restore clear daylight and verify headlamp, bounce, and spill all turn off cleanly
        localSession.ApplyAuthoritativeWeather(WeatherPresets.ClearAlpine);
        _main.Atmosphere.SnapWeather(WeatherPresets.ClearAlpine);
        _main.Arena.SetNightFactor(_main.Atmosphere.NightFactor);
        _main.Arena.Sync(_main.Session, 3.1f, 1f / 60f, 1f);
        Check(!_main.Arena.PlayerHeadlight.Visible,
            "Expected player mech headlight to turn off in daylight");
        Check(!_main.Arena.PlayerHeadlightBounce.Visible,
            "Expected player mech headlight bounce to turn off in daylight");
        Check(!_main.Arena.PlayerHeadlightSpill.Visible,
            "Expected player mech headlight spill to turn off in daylight");
        _main.SetPhysicsProcess(true);
        GD.Print($"SMOKE INFO: Cut 17a verified (headless={isHeadless}, uboBytes={VolumetricCompositorEffect.NativeFrameUboSizeBytes}, fogHudGc16={gcDelta} B, nightFactor={_main.Atmosphere.NightFactor:F2})");
    }

    private async Task VerifyCut19b2FloodlightsAsync(bool isHeadless)
    {
        if (_main.Session is not LocalArenaSession localSession ||
            localSession.ViewState.MapKind != ArenaMapKind.Sion ||
            localSession.ViewState.SionFloodlights is not { } floodlights)
        {
            return;
        }

        Shader? coneShader = GD.Load<Shader>("res://floodlight_beam_cone.gdshader");
        Check(coneShader is not null && !string.IsNullOrWhiteSpace(coneShader.Code),
            "Expected res://floodlight_beam_cone.gdshader to load and compile cleanly");

        var renderer = _main.Arena.Floodlights;
        Check(renderer is not null, "Expected Arena.Floodlights renderer to be initialized");

        _main.SetPhysicsProcess(false);
        try
        {
            // 1. NightClear activates Imperial floodlight towers + pooled SpotLight3D (strictly 0 volumetric fog energy) + analytic cones
            localSession.ApplyAuthoritativeWeather(WeatherPresets.NightClear);
            _main.Atmosphere.SnapWeather(WeatherPresets.NightClear);
            _main.Arena.SetAtmosphereLighting(_main.Atmosphere.NightFactor, _main.Atmosphere.CurrentVisualWeather);
            _main.Arena.Sync(_main.Session, 4.0f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            Check(renderer!.LoadedFromGlb, "Expected FloodlightRenderer to load assets/props/imperial_floodlight_tower.glb");
            Check(renderer.TowerCount == SionFloodlightCatalog.ExpectedSionTowerCount,
                $"Expected 20 Sion Imperial floodlights, got {renderer.TowerCount}");
            Check(renderer.CurrentActivation > 0.9f,
                $"Expected NightClear floodlight activation > 0.9, got {renderer.CurrentActivation:F3}");
            Check(renderer.ActiveSpotlightCount > 0,
                $"Expected active pooled SpotLight3D count > 0 at night, got {renderer.ActiveSpotlightCount}");
            Check(renderer.AllSpotlightsHaveZeroVolumetricFogEnergy,
                "HARD INVARIANT: every pooled Floodlight SpotLight3D must keep LightVolumetricFogEnergy == 0f");

            // Cut 21a: Capture Old Town Imperial Floodlight #6 showcase under NightClear when preview dir is requested
            string? nightPreviewDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT13E2_PREVIEW_DIR");
            if (!isHeadless && !string.IsNullOrWhiteSpace(nightPreviewDir))
            {
                System.IO.Directory.CreateDirectory(nightPreviewDir);
                bool prevProc = _main.IsProcessing();
                bool prevHud = _main.Hud.Visible;
                Vector3 prevPos = _main.Camera.GlobalPosition;
                Basis prevBasis = _main.Camera.GlobalBasis;
                _main.SetProcess(false);
                _main.Hud.Visible = false;

                var terr = localSession.ViewState.Terrain;
                var camPos = new Vector3(-230.5f, terr.SampleHeight(-230.5f, -108.5f) + 5.8f, -108.5f);
                var lookPt = new Vector3(-188.0f, terr.SampleHeight(-188.0f, -111.5f) + 7.2f, -111.5f);
                _main.Camera.GlobalPosition = camPos;
                _main.Camera.LookAt(lookPt, Vector3.Up);
                _main.Terrain.UpdateTileLod(camPos);
                _main.Terrain.Sync(terr, localSession.ViewState.SionMap);
                _main.WorldCity.Sync(localSession.ViewState, camPos);
                _main.Streets.Sync(localSession.ViewState, _main.Terrain, camPos);
                _main.Props.Sync(localSession.ViewState, camPos);
                _main.Arena.Sync(_main.Session, 4.1f, 1f / 60f, 1f);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                var nightImg = GetViewport().GetTexture()?.GetImage();
                if (nightImg is not null)
                {
                    int w = nightImg.GetWidth();
                    int h = nightImg.GetHeight();
                    double sumLum = 0.0;
                    double maxLum = 0.0;
                    int samples = 0;
                    for (int y = h / 4; y < (h * 3) / 4; y += 8)
                    {
                        for (int x = w / 6; x < (w * 5) / 6; x += 8)
                        {
                            Color px = nightImg.GetPixel(x, y);
                            double lum = 0.2126 * px.R + 0.7152 * px.G + 0.0722 * px.B;
                            sumLum += lum;
                            if (lum > maxLum) maxLum = lum;
                            samples++;
                        }
                    }
                    double meanLum = samples > 0 ? sumLum / samples : 0.0;
                    string outPath = System.IO.Path.Combine(nightPreviewDir, "night_sion_floodlights.png");
                    var err = nightImg.SavePng(outPath);
                    GD.Print($"SMOKE INFO: Saved Cut 21a night floodlight preview {outPath} ({w}x{h}, meanLum={meanLum:F3}, maxLum={maxLum:F3}, err={err})");
                    Check(maxLum > meanLum + 0.12 && maxLum > 0.22,
                        $"Expected Old Town floodlight highlight luminance > ambient floor (mean={meanLum:F3}, max={maxLum:F3})");
                }

                _main.Camera.GlobalPosition = prevPos;
                _main.Camera.GlobalBasis = prevBasis;
                _main.Terrain.UpdateTileLod(prevPos);
                _main.Hud.Visible = prevHud;
                _main.SetProcess(prevProc);
            }

            // 2. Shell Tower #0 head -> LampBlackout, then mast -> Collapsed, verify persistence and RepairArenaScars
            var tower = floodlights.Catalog.Towers[0];
            ulong tileStableId = Box3DPhysicsTileSync.FloodlightTileStableIdBase + (ulong)tower.TileIndex;
            ((IOrdnanceTargetSink)localSession.Inner).ApplyFloodlightImpact(
                tileStableId,
                new System.Numerics.Vector3(tower.X, tower.GroundY + 16.5f, tower.Z),
                splashRadius: 2.5f,
                damage: 28f);
            Check(floodlights.GetState(tower.TowerId) == FloodlightState.LampBlackout,
                $"Expected high head impact to transition tower #0 to LampBlackout, got {floodlights.GetState(tower.TowerId)}");

            ((IOrdnanceTargetSink)localSession.Inner).ApplyFloodlightImpact(
                tileStableId,
                new System.Numerics.Vector3(tower.X - 1.5f, tower.GroundY + 6.0f, tower.Z),
                splashRadius: 3.0f,
                damage: 90f);
            Check(floodlights.GetState(tower.TowerId) == FloodlightState.Collapsed,
                $"Expected mast impact to collapse tower #0, got {floodlights.GetState(tower.TowerId)}");
            Check(localSession.ViewState.ScarLedger.Floodlights.ContainsKey(tower.TowerId),
                "Expected collapsed floodlight to record persistent scar in ArenaScarLedger");

            _main.Arena.Sync(_main.Session, 4.5f, 0.5f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            localSession.Inner.RepairArenaScars();
            Check(floodlights.GetState(tower.TowerId) == FloodlightState.Intact,
                "Expected RepairArenaScars to restore tower #0 to Intact");

            // 3. OvercastFog daytime valley fog deactivates all spotlights and beam cones cleanly (Cut 22: zero chalk-white daytime cones)
            localSession.ApplyAuthoritativeWeather(WeatherPresets.OvercastFog);
            _main.Atmosphere.SnapWeather(WeatherPresets.OvercastFog);
            _main.Arena.SetAtmosphereLighting(_main.Atmosphere.NightFactor, _main.Atmosphere.CurrentVisualWeather);
            _main.Arena.Sync(_main.Session, 4.8f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            Check(renderer.CurrentActivation <= 0.001f,
                $"Expected OvercastFog daytime floodlight activation == 0, got {renderer.CurrentActivation:F3}");
            Check(renderer.ActiveSpotlightCount == 0 && renderer.ActiveBeamConeCount == 0,
                $"Expected 0 active spotlights/cones in daytime OvercastFog, got spots={renderer.ActiveSpotlightCount}, cones={renderer.ActiveBeamConeCount}");

            if (!isHeadless && !string.IsNullOrWhiteSpace(nightPreviewDir))
            {
                bool prevProc = _main.IsProcessing();
                bool prevHud = _main.Hud.Visible;
                Vector3 prevPos = _main.Camera.GlobalPosition;
                Basis prevBasis = _main.Camera.GlobalBasis;
                _main.SetProcess(false);
                _main.Hud.Visible = false;

                var terr = localSession.ViewState.Terrain;
                var camPos = new Vector3(-230.5f, terr.SampleHeight(-230.5f, -108.5f) + 5.8f, -108.5f);
                var lookPt = new Vector3(-188.0f, terr.SampleHeight(-188.0f, -111.5f) + 7.2f, -111.5f);
                _main.Camera.GlobalPosition = camPos;
                _main.Camera.LookAt(lookPt, Vector3.Up);
                _main.Terrain.UpdateTileLod(camPos);
                _main.Terrain.Sync(terr, localSession.ViewState.SionMap);
                _main.WorldCity.Sync(localSession.ViewState, camPos);
                _main.Streets.Sync(localSession.ViewState, _main.Terrain, camPos);
                _main.Props.Sync(localSession.ViewState, camPos);
                // Step atmosphere & render frames so volumetric overcast clouds/fog converge cleanly before capture
                for (int f = 0; f < 10; f++)
                {
                    _main.Atmosphere.UpdateWeather(1f / 60f);
                    _main.Arena.SetAtmosphereLighting(_main.Atmosphere.NightFactor, _main.Atmosphere.CurrentVisualWeather);
                    _main.Arena.Sync(_main.Session, 4.9f + f * (1f / 60f), 1f / 60f, 1f);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }

                var fogImg = GetViewport().GetTexture()?.GetImage();
                if (fogImg is not null)
                {
                    string fogOutPath = System.IO.Path.Combine(nightPreviewDir, "day_overcast_fog_floodlights.png");
                    var err = fogImg.SavePng(fogOutPath);
                    GD.Print($"SMOKE INFO: Saved Cut 22 daytime OvercastFog floodlight preview {fogOutPath} (err={err})");
                }

                _main.Camera.GlobalPosition = prevPos;
                _main.Camera.GlobalBasis = prevBasis;
                _main.Terrain.UpdateTileLod(prevPos);
                _main.Hud.Visible = prevHud;
                _main.SetProcess(prevProc);
            }

            // 4. ClearAlpine daylight deactivates all spotlights and beam cones cleanly (0 GPU work)
            localSession.ApplyAuthoritativeWeather(WeatherPresets.ClearAlpine);
            _main.Atmosphere.SnapWeather(WeatherPresets.ClearAlpine);
            _main.Arena.SetAtmosphereLighting(_main.Atmosphere.NightFactor, _main.Atmosphere.CurrentVisualWeather);
            _main.Arena.Sync(_main.Session, 5.0f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            Check(renderer.CurrentActivation <= 0.01f,
                $"Expected ClearAlpine floodlight activation <= 0.01, got {renderer.CurrentActivation:F3}");
            Check(renderer.ActiveSpotlightCount == 0 && renderer.ActiveBeamConeCount == 0,
                $"Expected 0 active spotlights/cones in bright daylight, got spots={renderer.ActiveSpotlightCount}, cones={renderer.ActiveBeamConeCount}");
            GD.Print($"SMOKE INFO: Cut 19b-2 + Cut 22 floodlights verified (headless={isHeadless}, towers={renderer.TowerCount}, glb={renderer.LoadedFromGlb})");
        }
        finally
        {
            _main.SetPhysicsProcess(true);
        }
    }

    private async Task VerifyCut17bCloudsPrecipAudioAsync(bool isHeadless)
    {
        // 1. Deletion invariant & embedded GLSL shader checks
        Shader skyShader = GD.Load<Shader>("res://sky_atmosphere.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://sky_atmosphere.gdshader");
        Check(!skyShader.Code.Contains("fbm4", StringComparison.Ordinal)
            && !skyShader.Code.Contains("fbm3", StringComparison.Ordinal)
            && !skyShader.Code.Contains("cloud_coverage", StringComparison.Ordinal),
            "Expected sky_atmosphere.gdshader to have fbm4/fbm3/cloud_coverage deleted");

        foreach (string cloudGlsl in new[]
        {
            "res://shaders/cloud_noise_bake.glsl",
            "res://shaders/cloud_weather_map.glsl",
            "res://shaders/cloud_raymarch.glsl",
            "res://shaders/cloud_reproject.glsl",
            "res://shaders/cloud_godrays.glsl"
        })
        {
            string src = ComputeShaderLoader.LoadGlslSource(cloudGlsl);
            Check(!string.IsNullOrWhiteSpace(src), $"Expected embedded/res GLSL '{cloudGlsl}' to load via ComputeShaderLoader");
        }

        foreach (string precipShader in new[]
        {
            "res://shaders/weather_precip_process.gdshader",
            "res://shaders/weather_precip_draw.gdshader"
        })
        {
            Shader? sh = GD.Load<Shader>(precipShader);
            Check(sh is not null, $"Expected precipitation shader '{precipShader}' to load");
        }

        // 2. Procedural weather audio probe (0 3D/UI voice slots consumed)
        var probeAudio = new ArenaAudioSystem { Name = "SmokeWeatherAudioProbe" };
        AddChild(probeAudio);
        probeAudio.EnsureInitialized();
        probeAudio.ClearAll();
        for (int i = 0; i < 10; i++)
        {
            probeAudio.UpdateWeatherAudio(WeatherPresets.RainStorm, 0.25f);
        }
        Check(probeAudio.IsWeatherWindActive && probeAudio.IsWeatherRainActive,
            $"Expected weather wind & rain loops active under RainStorm (wind={probeAudio.IsWeatherWindActive}, rain={probeAudio.IsWeatherRainActive})");
        Check(probeAudio.Active3DVoiceCount == 0 && probeAudio.ActiveUiVoiceCount == 0,
            $"Expected weather loops to consume 0 3D/UI voices, got 3D={probeAudio.Active3DVoiceCount} UI={probeAudio.ActiveUiVoiceCount}");
        probeAudio.SetTimeScale(0.25f);
        Check(probeAudio.CurrentPitchMultiplier < 0.60f,
            $"Expected weather loop pitch scaling during KillShotCam slow-mo, got {probeAudio.CurrentPitchMultiplier:F3}");
        probeAudio.ClearAll();
        probeAudio.QueueFree();

        if (isHeadless)
        {
            GD.Print("SMOKE INFO: Cut 17b headless GLSL, deletion, and weather audio probes verified");
            return;
        }

        // 3. Vulkan GPU probe: Clear 0-dispatch godray skip, StormBreak Frame-1 convergence,
        //    mountain occlusion, godray shaft variance, cloud ground shadow darkening
        Vector3 sunDir = new Vector3(0.41f, 0.59f, 0.69f).Normalized();
        var probePool = new VolumetricEmitterPool();
        using var probeFlowTex = new Texture3Drd();
        var probeVolFx = new VolumetricCompositorEffect(probeFlowTex, probePool)
        {
            ProfilingEnabled = true
        };
        var bakedSion = AtmosphereLutBaker.GetOrBake(ArenaMapKind.Sion);
        probeVolFx.SetSkyViewImage(bakedSion.SkyViewImage);
        probeVolFx.ApplyGraphicsSettings(new GraphicsSettings());
        probeVolFx.SetAtmosphere(
            sunDir,
            2.40f,
            new Color(1.0f, 0.96f, 0.90f),
            new Color(0.28f, 0.34f, 0.42f),
            extinctionScale: 0.95f,
            nightFactor: 0f);

        var probeVp = new SubViewport
        {
            Size = new Vector2I(640, 360),
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        var skyMat = new ShaderMaterial { Shader = skyShader };
        skyMat.SetShaderParameter("skyview_lut", bakedSion.SkyViewTexture);
        skyMat.SetShaderParameter("sun_dir", sunDir);
        skyMat.SetShaderParameter("sun_transmittance", bakedSion.SunTransmittance);
        skyMat.SetShaderParameter("horizon_elev", bakedSion.HorizonElevationRad);
        skyMat.SetShaderParameter("sun_disc_intensity", 8.5f);
        skyMat.SetShaderParameter("mie_aureole_strength", 0.24f);
        skyMat.SetShaderParameter("sky_exposure", 1.0f);

        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = skyMat },
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapAgxWhite = 6.0f,
            TonemapAgxContrast = 1.50f,
            TonemapExposure = 0.84f
        };
        probeVp.AddChild(new WorldEnvironment
        {
            Environment = env,
            Compositor = new Compositor
            {
                CompositorEffects = new Godot.Collections.Array<CompositorEffect> { probeVolFx }
            }
        });
        probeVp.AddChild(new DirectionalLight3D
        {
            LightEnergy = 2.40f,
            LightColor = new Color(1.0f, 0.96f, 0.90f),
            Transform = new Transform3D(Basis.LookingAt(-sunDir, Vector3.Up), new Vector3(0f, 500f, 0f))
        });

        // Ground plane at Y=0 + 1800m foreground mountain block at Z=-700 (right half only so left half shows open sky)
        var groundMesh = new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = new Vector2(16000f, 16000f) },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.38f, 0.37f, 0.35f), Roughness = 0.88f }
        };
        probeVp.AddChild(groundMesh);

        var mountainBlock = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(900f, 1800f, 120f) },
            Position = new Vector3(450f, 900f, 700f),
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.06f, 0.07f, 0.08f), Roughness = 0.95f }
        };
        probeVp.AddChild(mountainBlock);

        var cam = new Camera3D
        {
            Fov = 58f,
            Far = 42000f,
            Current = true,
            Position = new Vector3(0f, 180f, 0f)
        };
        probeVp.AddChild(cam);
        AddChild(probeVp);
        cam.LookAt(new Vector3(0f, 360f, 1000f), Vector3.Up);

        // 3a. Clear sky (cloudCover < 0.05) -> 0-dispatch godray skip
        probeVolFx.SetWeather(
            new Vector3(4f, 0f, 1f),
            farValleyFogDensity: 0.00018f,
            farFogHeightFalloff: 0.0075f,
            farFogBaseY: -8f,
            farFogStrength: 0.35f,
            new Color(0.46f, 0.54f, 0.64f),
            cloudCover: 0.02f,
            lowCloudCover: 0.0f,
            highCloudCover: 0.0f,
            cloudType: 0.4f,
            precipAbsorption: 0.0f,
            cloudShadowStrength: 0.88f);
        probeVolFx.ResetCloudHistory();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Image clearSkyImg = probeVp.GetTexture().GetImage();
        Check(!probeVolFx.LastGodrayPassRan && probeVolFx.LastGodrayGpuMs == 0.0,
            $"Expected 0.00 ms godray dispatch skip when cloudCover=0.02, got ran={probeVolFx.LastGodrayPassRan} ms={probeVolFx.LastGodrayGpuMs:F4}");

        // 3b. StormBreak Frame-1 convergence + mountain occlusion + godrays
        probeVolFx.SetWeather(
            new Vector3(9.0f, 0f, 3.0f),
            farValleyFogDensity: 0.0014f,
            farFogHeightFalloff: 0.0075f,
            farFogBaseY: -8f,
            farFogStrength: 0.72f,
            new Color(0.42f, 0.48f, 0.56f),
            cloudCover: WeatherPresets.StormBreak.CloudCover,
            lowCloudCover: WeatherPresets.StormBreak.LowCloudCover,
            highCloudCover: WeatherPresets.StormBreak.HighCloudCover,
            cloudType: WeatherPresets.StormBreak.CloudType,
            precipAbsorption: WeatherPresets.StormBreak.PrecipitationIntensity,
            cloudShadowStrength: 0.88f);
        probeVolFx.ResetCloudHistory();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Image frame1Img = probeVp.GetTexture().GetImage();

        int skyChangedPx = 0;
        int w = frame1Img.GetWidth();
        int h = frame1Img.GetHeight();
        // Top-right quadrant is open sky unobstructed by +X (screen-left) mountain
        for (int y = 8; y < h / 2 - 20; y++)
        {
            for (int x = w / 2 + 20; x < w - 8; x++)
            {
                Color a = clearSkyImg.GetPixel(x, y);
                Color b = frame1Img.GetPixel(x, y);
                if (MathF.Abs(a.R - b.R) + MathF.Abs(a.G - b.G) + MathF.Abs(a.B - b.B) > 0.05f)
                {
                    skyChangedPx++;
                }
            }
        }
        Check(skyChangedPx > 150 && probeVolFx.LastCloudPassRan && probeVolFx.LastGodrayPassRan,
            $"Expected immediate Frame-1 StormBreak cloud convergence (>150 sky px changed), got changed={skyChangedPx} cloudRan={probeVolFx.LastCloudPassRan} godrayRan={probeVolFx.LastGodrayPassRan}");

        // Let temporal history settle & profile timestamps run
        for (int f = 0; f < 26; f++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Image convergedImg = probeVp.GetTexture().GetImage();

        // Check mountain occlusion on left-center face (Wait: camera looks +Z, so +X is screen-left!)
        double mtnLumaSum = 0.0;
        int mtnSamples = 0;
        for (int y = (int)(h * 0.25f); y < (int)(h * 0.65f); y += 2)
        {
            for (int x = (int)(w * 0.12f); x < (int)(w * 0.32f); x += 2)
            {
                Color c = convergedImg.GetPixel(x, y);
                mtnLumaSum += c.R * 0.2126f + c.G * 0.7152f + c.B * 0.0722f;
                mtnSamples++;
            }
        }
        double mtnMeanLuma = mtnLumaSum / Math.Max(1, mtnSamples);
        Check(mtnMeanLuma < 0.22,
            $"Expected 1800m mountain silhouette to occlude clouds without bleed (meanLuma={mtnMeanLuma:F3})");

        // Check godray/cloud sky contrast & shaft variance across open sky/mist band (screen-right)
        float rayMin = 10f;
        float rayMax = 0f;
        for (int y = (int)(h * 0.14f); y <= (int)(h * 0.44f); y += 4)
        {
            for (int x = w / 2 + 16; x < w - 16; x += 4)
            {
                Color c = convergedImg.GetPixel(x, y);
                float l = c.R * 0.2126f + c.G * 0.7152f + c.B * 0.0722f;
                if (l < rayMin) rayMin = l;
                if (l > rayMax) rayMax = l;
            }
        }
        Check(rayMax > rayMin * 1.35f,
            $"Expected broken cloud / godray shaft luminance variation across sky/mist band (min={rayMin:F3}, max={rayMax:F3})");

        bool stormGodrayZero = true;
        RenderingServer.CallOnRenderThread(Callable.From(() => stormGodrayZero = probeVolFx.VerifyGodrayTexZeroOnRenderThread()));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(probeVolFx.LastGodrayPassRan && probeVolFx.IsGodrayTexDirty && !stormGodrayZero,
            $"Expected non-zero _godrayTexRid in StormBreak, got ran={probeVolFx.LastGodrayPassRan} dirty={probeVolFx.IsGodrayTexDirty} zero={stormGodrayZero}");

        // 3b-rev. Reverse transition StormBreak -> Clear (0.02): Pass C3 skips AND clears stale _godrayTexRid
        probeVolFx.SetWeather(
            new Vector3(4f, 0f, 1f),
            farValleyFogDensity: 0.00018f,
            farFogHeightFalloff: 0.0075f,
            farFogBaseY: -8f,
            farFogStrength: 0.35f,
            new Color(0.46f, 0.54f, 0.64f),
            cloudCover: 0.02f,
            lowCloudCover: 0.0f,
            highCloudCover: 0.0f,
            cloudType: 0.4f,
            precipAbsorption: 0.0f,
            cloudShadowStrength: 0.88f);
        probeVolFx.ResetCloudHistory();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        bool clearGodrayZero = false;
        RenderingServer.CallOnRenderThread(Callable.From(() => clearGodrayZero = probeVolFx.VerifyGodrayTexZeroOnRenderThread()));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Check(!probeVolFx.LastGodrayPassRan && probeVolFx.LastGodrayGpuMs == 0.0 && !probeVolFx.IsGodrayTexDirty && clearGodrayZero,
            $"Expected StormBreak -> Clear (0.02) to suppress and clear _godrayTexRid, got ran={probeVolFx.LastGodrayPassRan} ms={probeVolFx.LastGodrayGpuMs:F4} dirty={probeVolFx.IsGodrayTexDirty} vramZero={clearGodrayZero}");

        // 3c. Cloud ground shadow probe: look straight down at sunlit ground (clear vs dense overcast)
        mountainBlock.Visible = false;
        cam.Position = new Vector3(0f, 320f, 0f);
        cam.LookAt(new Vector3(0f, 0f, -120f), Vector3.Up);
        probeVolFx.SetWeather(
            Vector3.Zero, 0f, 0.0075f, -8f, 0f, new Color(0.46f, 0.54f, 0.64f),
            cloudCover: 0.0f, lowCloudCover: 0.0f, highCloudCover: 0.0f, cloudType: 0.4f, precipAbsorption: 0.0f, cloudShadowStrength: 0.0f);
        probeVolFx.ResetCloudHistory();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Image sunlitGroundImg = probeVp.GetTexture().GetImage();

        probeVolFx.SetWeather(
            Vector3.Zero, 0f, 0.0075f, -8f, 0f, new Color(0.46f, 0.54f, 0.64f),
            cloudCover: 0.96f, lowCloudCover: 0.96f, highCloudCover: 0.30f, cloudType: 0.92f, precipAbsorption: 0.85f, cloudShadowStrength: 1.0f);
        probeVolFx.ResetCloudHistory();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Image shadowedGroundImg = probeVp.GetTexture().GetImage();

        double sunGroundSum = 0.0;
        double shdGroundSum = 0.0;
        int gCount = 0;
        for (int y = h / 2 - 40; y <= h / 2 + 40; y += 2)
        {
            for (int x = w / 2 - 60; x <= w / 2 + 60; x += 2)
            {
                Color a = sunlitGroundImg.GetPixel(x, y);
                Color b = shadowedGroundImg.GetPixel(x, y);
                sunGroundSum += a.R * 0.2126f + a.G * 0.7152f + a.B * 0.0722f;
                shdGroundSum += b.R * 0.2126f + b.G * 0.7152f + b.B * 0.0722f;
                gCount++;
            }
        }
        double groundRatio = shdGroundSum / Math.Max(1e-4, sunGroundSum);
        Check(groundRatio >= 0.36 && groundRatio <= 0.88,
            $"Expected cloud ground shadow darkening ratio in [0.36, 0.88], got {groundRatio:F3} (sun={sunGroundSum / gCount:F3}, shd={shdGroundSum / gCount:F3})");

        probeVolFx.Enabled = false;
        probeVp.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        RenderingServer.CallOnRenderThread(Callable.From(probeVolFx.DisposeRdResources));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GC.KeepAlive(probeVolFx);

        // 4. GPU Precipitation dry / wet / shelter probe
        var precipVp = new SubViewport
        {
            Size = new Vector2I(320, 180),
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always
        };
        var precipEnv = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = new Color(0.01f, 0.01f, 0.02f)
        };
        precipVp.AddChild(new WorldEnvironment { Environment = precipEnv });
        var precipCam = new Camera3D
        {
            Fov = 58f,
            Far = 200f,
            Current = true,
            Position = new Vector3(0f, 6f, 0f)
        };
        precipVp.AddChild(precipCam);
        var precip = new GpuWeatherPrecipitation { Name = "SmokePrecipProbe" };
        precipVp.AddChild(precip);
        AddChild(precipVp);
        precipCam.LookAt(new Vector3(0f, 6f, -18f), Vector3.Up);

        precip.UpdateWeather(WeatherPresets.ClearAlpine, precipCam.GlobalPosition, new Vector3(0f, 0f, -1f), null, 0f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Image dryPrecipImg = precipVp.GetTexture().GetImage();
        int dryBright = CountBrightPixels(dryPrecipImg, 0.08f);
        Check(precip.ParticlesNode.AmountRatio == 0.0f && !precip.ParticlesNode.Emitting && dryBright == 0,
            $"Expected 0 dry precip pixels and AmountRatio=0, got ratio={precip.ParticlesNode.AmountRatio} emitting={precip.ParticlesNode.Emitting} bright={dryBright}");

        for (int f = 0; f < 24; f++)
        {
            precip.UpdateWeather(WeatherPresets.RainStorm, precipCam.GlobalPosition, new Vector3(0f, 0f, -1f), null, 0f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Image wetPrecipImg = precipVp.GetTexture().GetImage();
        int wetBright = CountBrightPixels(wetPrecipImg, 0.06f);
        Check(precip.ParticlesNode.AmountRatio > 0.8f && precip.ParticlesNode.Emitting && wetBright > 15,
            $"Expected active RainStorm GPU precipitation (>15 bright px), got ratio={precip.ParticlesNode.AmountRatio:F2} bright={wetBright}");

        // Elevated shelter roof at Y=32m covers entire 72x72m grid -> drops below Y=32m must discard cleanly
        precip.SetShelterOverride((_, _) => 32f);
        for (int f = 0; f < 4; f++)
        {
            precip.UpdateWeather(WeatherPresets.RainStorm, precipCam.GlobalPosition, new Vector3(0f, 0f, -1f), null, 0f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Image shelterImg = precipVp.GetTexture().GetImage();
        int shelterBright = CountBrightPixels(shelterImg, 0.06f);
        Check(shelterBright == 0,
            $"Expected overhead shelter roof (Y=28m) to discard all precipitation pixels underneath, got bright={shelterBright}");

        precipVp.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        GD.Print($"SMOKE INFO: Cut 17b Vulkan probes verified (frame1SkyPx={skyChangedPx}, mtnLuma={mtnMeanLuma:F3}, rayRange={rayMin:F3}..{rayMax:F3}, groundShadowRatio={groundRatio:F3}, precipDry/Wet/Shelter={dryBright}/{wetBright}/{shelterBright}, cloudMs={probeVolFx.LastCloudGpuMs:F3}, godrayMs={probeVolFx.LastGodrayGpuMs:F3})");
    }

    private static int CountBrightPixels(Image img, float threshold)
    {
        int count = 0;
        int w = img.GetWidth();
        int h = img.GetHeight();
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Color c = img.GetPixel(x, y);
                if (c.R > threshold || c.G > threshold || c.B > threshold)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private void RunCut18a2ValereBreachSmokeChecks(MatchState sionState)
    {
        if (sionState.SionCity is not { } sionCity)
        {
            return;
        }
        var local = _main.Session as LocalArenaSession;
        var inner = local?.Inner;
        var hitPt = new System.Numerics.Vector3(183.55f, 115.50f, -257.60f);

        bool prevPhysics = _main.IsPhysicsProcessing();
        _main.SetPhysicsProcess(false);
        try
        {
            if (inner is not null)
            {
                inner.TileSync.EnsureBuildingTileResidentForWorldPos(inner.World, sionCity, hitPt.X, hitPt.Z);
                inner.Step();
            }
            int freeSlotsBefore = inner?.World.FreeBodySlots ?? 0;
            int residentBefore = inner?.TileSync.ResidentBuildingTileCount ?? 0;

            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();
            for (int shot = 0; shot < 3; shot++)
            {
                sionCity.ApplyBlastDamage(hitPt, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, sionState.Terrain);
            }
            foreach (var b in breaches)
            {
                var (mLo, mHi) = WallCellState.UnpackMissing11Bytes(b.MissingMask11);
                sionState.ScarLedger.RecordWallCellState(
                    new WallCellKey(b.BuildingId, b.ZoneIndex, b.SegIndex, b.CellU, b.CellV, b.MemberKind),
                    mLo,
                    mHi);
            }
            foreach (var s in stamps)
            {
                sionState.ApplyTerrainStamp(s, recordInLedger: true);
            }

            Check(sionCity.ActiveDecomposedCellCount >= 1 && sionCity.ActiveDecomposedCellCount <= 12,
                $"Expected 1..12 decomposed Valere cells after 105mm impact, got {sionCity.ActiveDecomposedCellCount}");
            Check(breaches.Count > 0, "Expected WallBreachEvent emission on 105mm Valere strike");

            _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
            _main.FortressBreach.ConsumeEvents(sionState, breaches, null, _main.Camera.GlobalPosition, hasCam: true);
            _main.FortressBreach.Sync(sionState, 0.05f);

            Check(_main.FortressBreach.Visible && _main.FortressBreach.TotalVisibleMultiMeshInstances > 0,
                $"Expected FortressBreachRenderer visible with MultiMesh stone instances after Valere breach (visible={_main.FortressBreach.Visible}, instances={_main.FortressBreach.TotalVisibleMultiMeshInstances})");

            // Mortar-only trimming invariant: every emitted mortar bond has BOTH !IsMissing(A) && !IsMissing(B)
            var recipe = WallAssemblyLibrary.LoadValereOrThrow().Recipe;
            var mortarRecs = _main.FortressBreach.EmittedMortarRecords;
            int badMortar = 0;
            for (int i = 0; i < mortarRecs.Count; i++)
            {
                var rec = mortarRecs[i];
                if (!sionCity.DecomposedWallCells.TryGetValue(rec.Key, out var cs) ||
                    cs.IsMissing(rec.NodeA) ||
                    cs.IsMissing(rec.NodeB))
                {
                    badMortar++;
                }
            }
            Check(mortarRecs.Count > 0 && badMortar == 0,
                $"Expected non-zero trimmed mortar records with zero missing-endpoint violations (total={mortarRecs.Count}, bad={badMortar})");

            // Box3D swap: 0 extra body slots + open raycast passability
            if (inner is not null)
            {
                inner.TileSync.FlushDirtyBuildingTiles(inner.World, sionCity, maxTilesPerTick: 16);
                Check(inner.TileSync.ResidentBuildingTileCount == residentBefore,
                    $"Expected resident building tile count unchanged ({residentBefore} -> {inner.TileSync.ResidentBuildingTileCount})");
                inner.Step();
                Check(inner.World.FreeBodySlots >= freeSlotsBefore,
                    $"Expected zero net Box3D body slots consumed after step (before={freeSlotsBefore}, after={inner.World.FreeBodySlots})");

            var segs = sionCity.Catalog.GetFortressWallSegments(451, 11);
            System.Numerics.Vector3 outRay = default;
            System.Numerics.Vector3 inRay = default;
            bool foundGap = false;
            foreach (var kv in sionCity.DecomposedWallCells)
            {
                ref readonly var seg = ref segs[kv.Key.SegIndex];
                float u0 = MathF.Max(kv.Key.CellU * recipe.CellWidthM, seg.UMin);
                float u1 = MathF.Min((kv.Key.CellU + 1) * recipe.CellWidthM, seg.UMax);
                float y0 = MathF.Max(kv.Key.CellV * recipe.CellHeightM, seg.YBot);
                float y1 = MathF.Min((kv.Key.CellV + 1) * recipe.CellHeightM, seg.YTop);
                for (int sy = 1; sy <= 9 && !foundGap; sy++)
                {
                    float y = y0 + (y1 - y0) * (sy / 10f);
                    for (int su = 1; su <= 9 && !foundGap; su++)
                    {
                        float u = u0 + (u1 - u0) * (su / 10f);
                        bool blocked = false;
                        for (int pid = 0; pid < recipe.Primitives.Length; pid++)
                        {
                            if (kv.Value.IsMissing(pid)) continue;
                            if (seg.TryClipPrimitive(recipe, pid, kv.Key.CellU, kv.Key.CellV, out float pu0, out float pu1, out float py0, out float py1, out _, out _) &&
                                u >= pu0 - 0.05f && u <= pu1 + 0.05f && y >= py0 - 0.05f && y <= py1 + 0.05f)
                            {
                                blocked = true;
                                break;
                            }
                        }
                        if (!blocked)
                        {
                            outRay = seg.LocalToWorld(u, y, +2.0f);
                            inRay = seg.LocalToWorld(u, y, -(seg.WallThicknessM + 1.2f));
                            foundGap = true;
                        }
                    }
                }
                if (foundGap) break;
            }
            Check(foundGap, "Expected open sightline gap inside breached Valere cell");
            if (foundGap)
            {
                Check(inner.HasLineOfSight(outRay.X, outRay.Y, outRay.Z, inRay.X, inRay.Y, inRay.Z),
                    "Expected ray across breached Valere cell to pass cleanly through Box3D static collision");
            }

            // Reload zero-replay parity: snapshot restore invokes 0 ShockSolver passes & produces bit-identical MissingMask
            var snap = sionState.ScarLedger.ToSnapshot();
            int solverBeforeReload = WallCellShockSolver.ShockSolverInvocationCount;
            var freshCity = new SionCityDestructionState(sionCity.Catalog);
            freshCity.ApplyScarEntries(snap.Buildings);
            Check(WallCellShockSolver.ShockSolverInvocationCount == solverBeforeReload,
                $"Expected zero ShockSolver invocations on reload, delta={WallCellShockSolver.ShockSolverInvocationCount - solverBeforeReload}");
            Check(freshCity.ActiveDecomposedCellCount == sionCity.ActiveDecomposedCellCount,
                $"Expected restored decomposed cell count {sionCity.ActiveDecomposedCellCount}, got {freshCity.ActiveDecomposedCellCount}");
            foreach (var kv in sionCity.DecomposedWallCells)
            {
                Check(freshCity.DecomposedWallCells.TryGetValue(kv.Key, out var fc) &&
                      fc.MissingLo == kv.Value.MissingLo &&
                      fc.MissingHi == kv.Value.MissingHi,
                    $"Expected bit-identical MissingMask after reload for cell {kv.Key}");
            }

            // cut-37h3: verify incremental FortressBreachRenderer across transient step -> crater -> zone collapse -> RepairArenaScars()
            int staticAfterBreach = _main.FortressBreach.StaticStoneCount;
            int mortarFacesAfterBreach = _main.FortressBreach.TrimmedMortarFaceCount;
            Check(staticAfterBreach > 0 && mortarFacesAfterBreach > 0,
                $"Expected non-zero static stones ({staticAfterBreach}) and mortar faces ({mortarFacesAfterBreach})");

            _main.FortressBreach.Sync(sionState, 0.016f);
            Check(_main.FortressBreach.StaticStoneCount == staticAfterBreach,
                $"Expected static stone count preserved across transient step ({staticAfterBreach} -> {_main.FortressBreach.StaticStoneCount})");

            sionState.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = hitPt.X,
                Z = hitPt.Z,
                Radius = 4.0f,
                Depth = 0.8f
            }, recordInLedger: true);
            _main.FortressBreach.Sync(sionState, 0f);
            Check(_main.FortressBreach.StaticStoneCount == staticAfterBreach,
                $"Expected static stone count preserved after local talus crater refresh ({staticAfterBreach} -> {_main.FortressBreach.StaticStoneCount})");

            sionCity.ApplyFractureState(451, 1UL << 11, 1UL << 11);
            _main.FortressBreach.Sync(sionState, 0f);
            Check(_main.FortressBreach.StaticStoneCount == 0 &&
                  _main.FortressBreach.EmittedMortarRecords.Count == 0 &&
                  _main.FortressBreach.TrimmedMortarFaceCount == 0,
                $"Expected zone 11 collapse to clear Valere static stones/mortar (stones={_main.FortressBreach.StaticStoneCount}, mortarRecs={_main.FortressBreach.EmittedMortarRecords.Count}, faces={_main.FortressBreach.TrimmedMortarFaceCount})");

            // RepairArenaScars restores intact wall & frees breach renderers cleanly
            inner.RepairArenaScars();
            _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
            _main.FortressBreach.Sync(sionState, 0f);
            Check(sionCity.ActiveDecomposedCellCount == 0,
                $"Expected RepairArenaScars() to clear decomposed cells, remaining={sionCity.ActiveDecomposedCellCount}");
            Check(!_main.FortressBreach.Visible &&
                  _main.FortressBreach.TotalVisibleMultiMeshInstances == 0 &&
                  _main.FortressBreach.TrimmedMortarFaceCount == 0,
                $"Expected FortressBreachRenderer hidden with 0 visible instances and 0 mortar faces after RepairArenaScars() (visible={_main.FortressBreach.Visible}, instances={_main.FortressBreach.TotalVisibleMultiMeshInstances}, faces={_main.FortressBreach.TrimmedMortarFaceCount})");
                if (foundGap)
                {
                    Check(!inner.HasLineOfSight(outRay.X, outRay.Y, outRay.Z, inRay.X, inRay.Y, inRay.Z),
                        "Expected RepairArenaScars() to block previously breached ray again");
                }
            }
            else
            {
                sionState.RepairArenaScars();
                _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
                _main.FortressBreach.Sync(sionState, 0f);
            }
        }
        finally
        {
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private void RunCut18b2bMultiMaterialBreachSmokeChecks(MatchState sionState)
    {
        if (sionState.SionCity is not { } sionCity || sionState.SionMap is not { } sionMap)
        {
            return;
        }
        var local = _main.Session as LocalArenaSession;
        var inner = local?.Inner;
        var recipe = WallAssemblyLibrary.LoadValereOrThrow().Recipe;

        bool TryFindMaterialWallTarget(
            CgaMaterialClass targetMat,
            CgaMicroZone? requiredMicroZone,
            out ushort bldgId,
            out byte zoneIdx,
            out WallBaySegment seg,
            out System.Numerics.Vector3 hitPt)
        {
            for (int bi = 0; bi < sionCity.Catalog.Buildings.Count; bi++)
            {
                var b = sionCity.Catalog.Buildings[bi];
                if (b.MicroZone == CgaMicroZone.OldTown || b.MicroZone == CgaMicroZone.Fortress) continue;
                if (requiredMicroZone.HasValue && b.MicroZone != requiredMicroZone.Value) continue;
                var zones = sionCity.Catalog.GetZonesForBuilding(b.BuildingId);
                var topo = sionCity.Catalog.GetConstructiveTopology(b.BuildingId);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    ref readonly var zm = ref zones[zi];
                    if (zm.Kind != CgaZoneKind.WallBay ||
                        zm.MaterialClass != targetMat ||
                        zm.IsElevatedSpan ||
                        zm.MaxHp < 800f ||
                        !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zm))
                    {
                        continue;
                    }
                    if (!sionCity.Catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData))
                    {
                        continue;
                    }
                    for (int si = 0; si < zData.Segments.Length; si++)
                    {
                        var prof = sionCity.Catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                        if (prof.ProcWinCols > 0 || topo.TryGetWinOverride((byte)zi, (byte)si, out _))
                        {
                            continue;
                        }
                        ref readonly var cand = ref zData.Segments[si];
                        if (cand.UMax - cand.UMin < 2.2f || cand.YTop - cand.YBot < 2.2f)
                        {
                            continue;
                        }
                        float midU = 0.5f * (cand.UMin + cand.UMax);
                        float midY = 0.5f * (cand.YBot + cand.YTop);
                        var wOut = cand.LocalToWorld(midU, midY, +1.6f);
                        var wIn = cand.LocalToWorld(midU, midY, -(cand.WallThicknessM + 0.9f));
                        if (sionMap.IsInsideAnyBuildingXz(wOut.X, wOut.Z, 0.25f)) continue;
                        if (sionState.Terrain.SampleHeight(wOut.X, wOut.Z) > midY - 0.35f ||
                            sionState.Terrain.SampleHeight(wIn.X, wIn.Z) > midY - 0.35f) continue;

                        bldgId = b.BuildingId;
                        zoneIdx = (byte)zi;
                        seg = cand;
                        hitPt = cand.LocalToWorld(midU, midY, 0f);
                        return true;
                    }
                }
            }
            bldgId = 0;
            zoneIdx = 0;
            seg = default;
            hitPt = default;
            return false;
        }

        bool prevPhysics = _main.IsPhysicsProcessing();
        _main.SetPhysicsProcess(false);
        try
        {
            // 1. Concrete WallBay strike (Vissigen/Civic): <75f rejected, >=75f spawns rebar lattice + PBR chunks + zero lime mortar + opens LoS
            bool foundConcrete = TryFindMaterialWallTarget(CgaMaterialClass.Concrete, requiredMicroZone: null, out ushort concBldg, out byte concZone, out var concSeg, out var concHit);
            Check(foundConcrete, "Expected a non-OldTown Concrete WallBay target for Cut 18b-2b smoke check");
            if (foundConcrete)
            {
                if (inner is not null)
                {
                    inner.TileSync.EnsureBuildingTileResidentForWorldPos(inner.World, sionCity, concHit.X, concHit.Z);
                    inner.Step();
                }

                var fracs = new List<BuildingFractureEvent>();
                var stamps = new List<TerrainStampEvent>();
                var breaches = new List<WallBreachEvent>();
                sionCity.ApplyBlastDamage(concHit, splashRadius: 2.5f, rawDamage: 68f, fracs, stamps, breaches, sionState.Terrain);
                Check(breaches.Count == 0 && sionCity.ActiveDecomposedCellCount == 0,
                    $"Expected 68f (< 75f) NOT to breach Concrete, got breaches={breaches.Count}, cells={sionCity.ActiveDecomposedCellCount}");

                for (int shot = 0; shot < 3; shot++)
                {
                    sionCity.ApplyBlastDamage(concHit, splashRadius: 2.8f, rawDamage: 125f, fracs, stamps, breaches, sionState.Terrain);
                }
                Check(breaches.Count > 0 && sionCity.HasZoneDecomposedCells(concBldg, concZone),
                    $"Expected 125f strike to breach Concrete building {concBldg} zone {concZone}");

                _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
                _main.FortressBreach.ConsumeEvents(sionState, breaches, null, _main.Camera.GlobalPosition, hasCam: true);
                _main.FortressBreach.Sync(sionState, 0.05f);

                Check(_main.FortressBreach.Visible && _main.FortressBreach.TotalVisibleMultiMeshInstances > 0,
                    $"Expected FortressBreachRenderer visible after Concrete strike (visible={_main.FortressBreach.Visible}, instances={_main.FortressBreach.TotalVisibleMultiMeshInstances})");
                Check(_main.FortressBreach.HasBuildingPbr,
                    "Expected FortressBreachRenderer to bind shared BuildingPbrLibrary Texture2DArrays");
                Check(_main.FortressBreach.RebarGridInstanceCount > 0,
                    $"Expected exposed rebar lattice (BucketRebarGrid=18) instances on breached Concrete, got {_main.FortressBreach.RebarGridInstanceCount}");
                Check(_main.FortressBreach.EmittedMortarRecords.Count == 0 && _main.FortressBreach.TrimmedMortarFaceCount == 0,
                    $"Expected ChauxMortarMesh suppressed on Concrete (records={_main.FortressBreach.EmittedMortarRecords.Count}, faces={_main.FortressBreach.TrimmedMortarFaceCount})");

                if (inner is not null)
                {
                    inner.TileSync.FlushDirtyBuildingTiles(inner.World, sionCity, maxTilesPerTick: 16);
                    inner.Step();

                    bool foundGap = false;
                    System.Numerics.Vector3 outRay = default, inRay = default;
                    foreach (var kv in sionCity.DecomposedWallCells)
                    {
                        if (kv.Key.BuildingId != concBldg || kv.Key.ZoneIndex != concZone || kv.Key.SegIndex != concSeg.SegIndex) continue;
                        float u0 = MathF.Max(kv.Key.CellU * recipe.CellWidthM, concSeg.UMin);
                        float u1 = MathF.Min((kv.Key.CellU + 1) * recipe.CellWidthM, concSeg.UMax);
                        float y0 = MathF.Max(kv.Key.CellV * recipe.CellHeightM, concSeg.YBot);
                        float y1 = MathF.Min((kv.Key.CellV + 1) * recipe.CellHeightM, concSeg.YTop);
                        for (int sy = 1; sy <= 9 && !foundGap; sy++)
                        {
                            float y = y0 + (y1 - y0) * (sy / 10f);
                            for (int su = 1; su <= 9 && !foundGap; su++)
                            {
                                float u = u0 + (u1 - u0) * (su / 10f);
                                bool blocked = false;
                                for (int pid = 0; pid < recipe.Primitives.Length; pid++)
                                {
                                    if (kv.Value.IsMissing(pid)) continue;
                                    if (concSeg.TryClipPrimitive(recipe, pid, kv.Key.CellU, kv.Key.CellV,
                                        out float pu0, out float pu1, out float py0, out float py1, out _, out _) &&
                                        u >= pu0 - 0.05f && u <= pu1 + 0.05f && y >= py0 - 0.05f && y <= py1 + 0.05f)
                                    {
                                        blocked = true;
                                        break;
                                    }
                                }
                                if (!blocked)
                                {
                                    outRay = concSeg.LocalToWorld(u, y, +2.0f);
                                    inRay = concSeg.LocalToWorld(u, y, -(concSeg.WallThicknessM + 1.2f));
                                    foundGap = true;
                                }
                            }
                        }
                        if (foundGap) break;
                    }
                    Check(foundGap, "Expected open through-gap in breached Concrete cell");
                    if (foundGap)
                    {
                        Check(inner.HasLineOfSight(outRay.X, outRay.Y, outRay.Z, inRay.X, inRay.Y, inRay.Z),
                            "Expected Box3D raycast / LoS to pass cleanly through breached Concrete cell");
                    }
                }
            }

            // 2. Ronquoz Steel strike: spawns corrugated steel instances (BucketCorrugatedSteel=19) with 0 lime mortar
            bool foundSteel = TryFindMaterialWallTarget(CgaMaterialClass.Steel, CgaMicroZone.Ronquoz, out ushort steelBldg, out byte steelZone, out _, out var steelHit);
            Check(foundSteel, "Expected a Ronquoz Steel WallBay target for Cut 18b-2b smoke check");
            if (foundSteel)
            {
                if (inner is not null)
                {
                    inner.TileSync.EnsureBuildingTileResidentForWorldPos(inner.World, sionCity, steelHit.X, steelHit.Z);
                    inner.Step();
                }
                var fracs = new List<BuildingFractureEvent>();
                var stamps = new List<TerrainStampEvent>();
                var breaches = new List<WallBreachEvent>();
                for (int shot = 0; shot < 2; shot++)
                {
                    sionCity.ApplyBlastDamage(steelHit, splashRadius: 2.8f, rawDamage: 52f, fracs, stamps, breaches, sionState.Terrain);
                }
                Check(breaches.Count > 0 && sionCity.HasZoneDecomposedCells(steelBldg, steelZone),
                    $"Expected 52f (>= 42f) strike to breach Ronquoz Steel building {steelBldg} zone {steelZone}");
                _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
                _main.FortressBreach.ConsumeEvents(sionState, breaches, null, _main.Camera.GlobalPosition, hasCam: true);
                _main.FortressBreach.Sync(sionState, 0.05f);
                Check(_main.FortressBreach.GetBucketVisibleCount(19) > 0,
                    $"Expected corrugated steel instances (bucket 19) after Ronquoz Steel strike, got {_main.FortressBreach.GetBucketVisibleCount(19)}");
                Check(_main.FortressBreach.EmittedMortarRecords.Count == 0 && _main.FortressBreach.TrimmedMortarFaceCount == 0,
                    $"Expected ChauxMortarMesh suppressed on Steel (records={_main.FortressBreach.EmittedMortarRecords.Count})");
            }

            if (inner is not null)
            {
                inner.RepairArenaScars();
            }
            else
            {
                sionState.RepairArenaScars();
            }
            _main.WorldCity.Sync(sionState, _main.Camera.GlobalPosition);
            _main.FortressBreach.Sync(sionState, 0f);
            Check(sionCity.ActiveDecomposedCellCount == 0 && !_main.FortressBreach.Visible && _main.FortressBreach.TotalVisibleMultiMeshInstances == 0,
                "Expected RepairArenaScars() after multi-material smoke check to restore clean intact state");
        }
        finally
        {
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private async Task VerifyCut12b3aLootEconomyAndRepairHudAsync(bool isHeadless)
    {
        bool prevPhysics = _main.IsPhysicsProcessing();
        try
        {
            _main.Reset(701, ArenaMapKind.Desert, skipInitialDrop: true);
            Check(_main.Failure is null, $"Cut 12b-3a Desert reset failed: {_main.Failure}");
            if (_main.Failure is not null)
            {
                return;
            }

            _main.SetPhysicsProcess(false);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var state = _main.Session.ViewState;
            var player = _main.Session.LocalContender;

            // 1. Wave 0 Light/Medium chassis + SlowPatch presence (0 Heavy/Assault, 0 InstantCoreKit)
            var forbiddenWave0 = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "condor", "ironclad", "manticore", "breaker", "mammoth", "paladin", "bastion", "anvil"
            };
            int wave0Chassis = 0;
            int wave0SlowPatch = 0;
            int wave0InstantKit = 0;
            int wave0Forbidden = 0;
            for (int i = 0; i < state.GroundDrops.Count; i++)
            {
                var d = state.GroundDrops[i];
                if (d.Chassis is { } ch)
                {
                    wave0Chassis++;
                    if (forbiddenWave0.Contains(ch.Id))
                    {
                        wave0Forbidden++;
                    }
                }
                if (d.RepairKind == FieldRepairKind.SlowPatch)
                {
                    wave0SlowPatch++;
                }
                else if (d.RepairKind == FieldRepairKind.InstantCoreKit)
                {
                    wave0InstantKit++;
                }
            }

            Check(wave0Chassis >= 6, $"Cut 12b-3a expected >= 6 Wave 0 Light/Medium chassis drops, got {wave0Chassis}");
            Check(wave0Forbidden == 0, $"Cut 12b-3a expected 0 Heavy/Assault chassis at Wave 0, got {wave0Forbidden}");
            Check(wave0SlowPatch >= 4, $"Cut 12b-3a expected >= 4 Wave 0 SlowPatch drops, got {wave0SlowPatch}");
            Check(wave0InstantKit == 0, $"Cut 12b-3a expected 0 InstantCoreKit drops at Wave 0, got {wave0InstantKit}");

            // 2. Spawn SlowPatch (role 15) + contested InstantCoreKit (role 16) drops and sync renderer + Vulkan shader glow parity
            state.SpawnRepairDrop(player.X + 4.0f, player.Z + 4.0f, FieldRepairKind.SlowPatch, isContested: false);
            state.SpawnRepairDrop(player.X - 4.0f, player.Z + 4.0f, FieldRepairKind.InstantCoreKit, isContested: true);
            _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f, 1f);
            Check(_main.Arena.ActiveDropVisualCount >= 2,
                $"Cut 12b-3a expected ActiveDropVisualCount >= 2 after repair drop sync, got {_main.Arena.ActiveDropVisualCount}");

            if (!isHeadless)
            {
                var probeVp = new SubViewport
                {
                    Size = new Vector2I(64, 64),
                    OwnWorld3D = true,
                    TransparentBg = false,
                    RenderTargetUpdateMode = SubViewport.UpdateMode.Always
                };
                var env = new Godot.Environment
                {
                    BackgroundMode = Godot.Environment.BGMode.Color,
                    BackgroundColor = new Color(0f, 0f, 0f, 1f),
                    TonemapMode = Godot.Environment.ToneMapper.Linear,
                    TonemapExposure = 0.45f
                };
                probeVp.AddChild(new WorldEnvironment { Environment = env });
                var cam = new Camera3D
                {
                    Position = new Vector3(0f, 0f, 4.2f),
                    Current = true
                };
                probeVp.AddChild(cam);

                var pool = new MultiMeshPartPool { Name = "SmokeRepairRoleProbePool" };
                probeVp.AddChild(pool);
                AddChild(probeVp);
                cam.LookAt(Vector3.Zero, Vector3.Up);
                pool.EnsureInitialized();

                // Build a band=5 emissive box mesh matching ArenaRenderer.BuildEmissiveBeaconArrayMesh
                var src = new BoxMesh { Size = new Vector3(1.4f, 1.4f, 1.4f) }.GetMeshArrays();
                var verts = src[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                var norms = src[(int)Mesh.ArrayType.Normal].AsVector3Array();
                var idx = src[(int)Mesh.ArrayType.Index].AsInt32Array();
                var uvs = new Vector2[verts.Length];
                var uv2s = new Vector2[verts.Length];
                var cols = new Color[verts.Length];
                var uv0 = new Vector2(0.85f, 0.85f);
                var uv1 = new Vector2(0.85f, 5f * 2.0f + 0.25f); // band == 5 emissive role glow
                var col = new Color(0.9f, 0.5f, 0.5f, 0.8f);
                for (int i = 0; i < verts.Length; i++)
                {
                    uvs[i] = uv0;
                    uv2s[i] = uv1;
                    cols[i] = col;
                }
                var arr = new Godot.Collections.Array();
                arr.Resize((int)Mesh.ArrayType.Max);
                arr[(int)Mesh.ArrayType.Vertex] = verts;
                arr[(int)Mesh.ArrayType.Normal] = norms;
                arr[(int)Mesh.ArrayType.TexUV] = uvs;
                arr[(int)Mesh.ArrayType.TexUV2] = uv2s;
                arr[(int)Mesh.ArrayType.Color] = cols;
                arr[(int)Mesh.ArrayType.Index] = idx;
                var beaconMesh = new ArrayMesh();
                beaconMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);

                pool.BeginFrame(null);
                var xf15 = new Transform3D(Basis.Identity, new Vector3(-1.05f, 0f, 0f));
                var xf16 = new Transform3D(Basis.Identity, new Vector3(1.05f, 0f, 0f));
                var custom15 = new Color(0f, 0f, 15f, 1f);
                var custom16 = new Color(0f, 0f, 16f, 1f);
                pool.Submit(beaconMesh, in xf15, in custom15, wantsShadow: false);
                pool.Submit(beaconMesh, in xf16, in custom16, wantsShadow: false);
                pool.EndFrame();

                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                var img = probeVp.GetTexture().GetImage();
                Color c15 = img.GetPixel(16, 32);
                Color c16 = img.GetPixel(48, 32);
                GD.Print($"SMOKE INFO: Cut 12b-3a repair glow probe role15=({c15.R:F2},{c15.G:F2},{c15.B:F2}) role16=({c16.R:F2},{c16.G:F2},{c16.B:F2})");
                Check(c15.G > c15.R + 0.15f && c15.G > c15.B + 0.06f,
                    $"Cut 12b-3a role 15 (SlowPatch) expected emerald glow (not white), got ({c15.R:F2},{c15.G:F2},{c15.B:F2})");
                Check(c16.G > c16.R + 0.12f && c16.B > c16.R + 0.12f && c16.B > c15.B + 0.05f,
                    $"Cut 12b-3a role 16 (InstantCoreKit) expected aqua-mint glow distinct from role 15, got ({c16.R:F2},{c16.G:F2},{c16.B:F2})");

                probeVp.QueueFree();
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            // 3. HUD HoT bar rendering + 0 B steady-state managed allocations
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            int baseQuads = _main.Hud.HbCanvas!.LastQuadCount;

            player.Grid.ApplyReplicatedCoreHp(player.Grid.MaxCoreHp * 0.55f);
            state.ApplyFieldRepair(player, FieldRepairKind.SlowPatch);
            Check(player.ActiveHoTRemainingSec > 3.5f,
                $"Cut 12b-3a expected ActiveHoTRemainingSec > 3.5s after SlowPatch, got {player.ActiveHoTRemainingSec:F2}s");

            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            int hotQuads = _main.Hud.HbCanvas!.LastQuadCount;
            Check(hotQuads > baseQuads,
                $"Cut 12b-3a expected HUD HoT bar to add quads (base={baseQuads}, hot={hotQuads})");

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            GD.Print($"SMOKE INFO: Cut 12b-3a HUD HoT bar quads={hotQuads} (base={baseQuads}) steady-state x16 allocs={gcDelta} B");
            Check(gcDelta == 0, $"Cut 12b-3a expected 0 B managed allocs during active HoT HUD Sync x16, got {gcDelta} B");

            // 4. Cut 38a stored-heal badge, stationary repair channel bar, Hold [E] chassis-swap bar & prompt (0 B GC, zero overlap)
            player.StoredNanokits = 2;
            player.StoredRepairPatches = 4;
            player.RepairChannelKind = FieldRepairKind.InstantCoreKit;
            player.RepairChannelElapsedSec = 1.8f;
            player.ChassisSwapChannelSec = 0.20f;
            state.SpawnChassisDrop(player.X + 2.0f, player.Z, Catalog.Paladin);
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            var vpSize = _main.GetViewport().GetVisibleRect().Size;
            Check(!_main.Hud.HasPanelOverlapOrClip(vpSize),
                $"Cut 38a expected zero HUD overlap/clip with heal storage + channel + Hold [E] bars at {vpSize}");
            long gc38aBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long gc38aDelta = GC.GetAllocatedBytesForCurrentThread() - gc38aBefore;
            GD.Print($"SMOKE INFO: Cut 38a HUD heal-storage+channels steady-state x16 allocs={gc38aDelta} B");
            Check(gc38aDelta == 0, $"Cut 38a expected 0 B managed allocs during active heal-storage/channel HUD Sync x16, got {gc38aDelta} B");
            player.StoredNanokits = 0;
            player.StoredRepairPatches = 0;
            player.RepairChannelKind = FieldRepairKind.None;
            player.RepairChannelElapsedSec = 0f;
            player.ChassisSwapChannelSec = 0f;
        }
        finally
        {
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private async Task VerifyCut38bDeathRecapHudAsync()
    {
        bool prevPhysics = _main.IsPhysicsProcessing();
        _main.SetPhysicsProcess(false);
        try
        {
            _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var state = _main.Session.ViewState;
            var player = _main.Session.LocalContender;
            var vpSize = _main.GetViewport().GetVisibleRect().Size;

            // 1. Alive steady-state HUD: OutcomeVisible == false, zero overlap, 0 B steady-state GC
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            Check(!_main.Hud.OutcomeVisible, "Cut 38b expected OutcomeVisible == false while alive");
            Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Cut 38b alive HUD overlapped or clipped at {vpSize}");
            long gcAliveBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long gcAliveDelta = GC.GetAllocatedBytesForCurrentThread() - gcAliveBefore;
            Check(gcAliveDelta == 0, $"Cut 38b expected 0 B steady-state GC while alive, got {gcAliveDelta} B");

            // 2. Respawn-wait Death Recap + Player Stats card (populated combat log, 0 B GC, zero overlap)
            player.DamageDealt = 450f;
            player.ArmorDamageDealt = 320f;
            player.CoreDamageDealt = 130f;
            player.ComponentsDestroyed = 2;
            player.CoreHits = 5;
            player.CoreBreaches = 1;
            player.Kills = 1;
            player.ContenderKills = 1;
            player.RespawnsRemaining = 1;

            var killer = state.Contenders[1];
            var spec = state.Spectators.Spectators[0];
            if (_main.Session is LocalArenaSession localSession)
            {
                var sink = (IOrdnanceTargetSink)localSession.Inner;
                ulong pStable = ArenaSession.ContenderStableIdBase + (ulong)player.Id;
                sink.ApplyDirectHit(
                    pStable,
                    (player.X, player.Y, player.Z),
                    new System.Numerics.Vector3(0f, 0f, 1f),
                    new System.Numerics.Vector3(spec.X, spec.Y, spec.Z),
                    WeaponVisualClass.Explosive,
                    "flak",
                    isAirburst: false,
                    damage: 20f,
                    heatTransfer: 0f,
                    shooterContender: null,
                    shooterLabel: "Tourist Spectator",
                    isSpectatorShooter: true,
                    shooterEntityId: spec.Id);
                localSession.Inner.ForceEliminateContender(player.Id, killer);
            }

            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.OutcomeVisible, "Cut 38b expected OutcomeVisible == true in respawn-wait");
            Check(!_main.Hud.DeathRecapCollapsed, "Cut 38b expected Death Recap card initially expanded");
            Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Cut 38b respawn-wait Death Recap card overlapped or clipped at {vpSize}");
            long gcRecapBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long gcRecapDelta = GC.GetAllocatedBytesForCurrentThread() - gcRecapBefore;
            Check(gcRecapDelta == 0, $"Cut 38b expected 0 B steady-state GC with Death Recap card visible, got {gcRecapDelta} B");

            // 3. Collapsed state ([H]/click toggle) -> zero overlap, 0 B GC
            _main.Hud.ToggleDeathRecapCollapsed();
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.DeathRecapCollapsed, "Cut 38b expected ToggleDeathRecapCollapsed to collapse card");
            Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Cut 38b collapsed Death Recap bar overlapped or clipped at {vpSize}");
            long gcColBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 8; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long gcColDelta = GC.GetAllocatedBytesForCurrentThread() - gcColBefore;
            Check(gcColDelta == 0, $"Cut 38b expected 0 B steady-state GC while Death Recap collapsed, got {gcColDelta} B");

            // 4. Final elimination -> auto-expands collapsed card on DeathRecapVersion bump, zero overlap
            Check(_main.Hud.DeathRecapCollapsed, "Cut 38b expected card collapsed prior to eviction bump");
            player.Lifecycle = ContenderLifecycle.Eliminated;
            state.RecordContenderEliminated(player);
            state.PromoteDeathRecapToFinalElimination(player);
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            Check(!_main.Hud.DeathRecapCollapsed, "Cut 38b expected DeathRecapVersion bump to auto-expand");
            Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Cut 38b final-defeat Death Recap card overlapped or clipped at {vpSize}");

            // 5. Victory state -> zero overlap, 0 B GC, and collapsing respawn-wait card does NOT carry over collapsed into Victory
            _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            state = _main.Session.ViewState;
            player = _main.Session.LocalContender;
            player.RespawnsRemaining = 1;
            if (_main.Session is LocalArenaSession localVicSession)
            {
                localVicSession.Inner.ForceEliminateContender(player.Id, state.Contenders[1]);
            }
            _main.Hud.Sync(_main.Session);
            _main.Hud.ToggleDeathRecapCollapsed();
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.DeathRecapCollapsed, "Cut 38b expected collapsed respawn-wait recap before Victory transition");
            player.ResetForRedrop(Catalog.CreateStarterBuggy(), 0f, 0f, 0f, 0f, state.Time);
            _main.Hud.Sync(_main.Session);
            state.Phase = MatchPhase.Completed;
            state.WinnerContenderId = player.Id;
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.OutcomeVisible, "Cut 38b expected OutcomeVisible == true in Victory state");
            Check(!_main.Hud.DeathRecapCollapsed, "Cut 38b expected Victory After-Action card to open expanded even after earlier collapsed respawn-wait recap");
            Check(!_main.Hud.HasPanelOverlapOrClip(vpSize), $"Cut 38b Victory After-Action card overlapped or clipped at {vpSize}");
            long gcVicBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long gcVicDelta = GC.GetAllocatedBytesForCurrentThread() - gcVicBefore;
            Check(gcVicDelta == 0, $"Cut 38b expected 0 B steady-state GC in Victory state, got {gcVicDelta} B");

            GD.Print($"SMOKE INFO: Cut 38b HUD DeathRecap verified (gcAlive={gcAliveDelta}B, gcRecap={gcRecapDelta}B, gcCollapsed={gcColDelta}B, gcVictory={gcVicDelta}B)");

            // 6. Cut-38a folded finding: BuildInteractionPrompt promptKey must invalidate when ActiveHoTRemainingSec transitions >0 -> 0
            _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            state = _main.Session.ViewState;
            player = _main.Session.LocalContender;
            player.Grid.ApplyReplicatedCoreHp(player.Grid.MaxCoreHp * 0.5f);
            player.StoredRepairPatches = MatchState.MaxStoredRepairPatches;
            player.ActiveHoTRemainingSec = 4.0f;
            state.SpawnRepairDrop(player.X + 1.5f, player.Z, FieldRepairKind.SlowPatch, isContested: false);
            _main.Hud.Sync(_main.Session);
            string promptDuringHot = _main.Hud.CachedPromptTextForTest;
            player.ActiveHoTRemainingSec = 0f;
            _main.Hud.Sync(_main.Session);
            string promptAfterHot = _main.Hud.CachedPromptTextForTest;
            Check(promptDuringHot != promptAfterHot && promptAfterHot.Contains("apply Field Repair Patch", StringComparison.OrdinalIgnoreCase),
                $"Cut 38a promptKey failed to invalidate when HoT expired: during='{promptDuringHot}' after='{promptAfterHot}'");
        }
        finally
        {
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private async Task VerifyCut38cHnFrontDoorAsync()
    {
        bool prevPhysics = _main.IsPhysicsProcessing();
        _main.SetPhysicsProcess(false);
        try
        {
            // 1. GameSettings & InputBindings Show-HN cold-start defaults
            var defGame = new GameSettings();
            Check(defGame.DefaultWeatherMode == WeatherMode.Clear && defGame.DefaultTimeOfDayMode == TimeOfDayMode.Day,
                $"Cut 38c expected Clear + Day defaults, got {defGame.DefaultWeatherMode}/{defGame.DefaultTimeOfDayMode}");
            var defBindings = new InputBindings();
            Check(defBindings.GetPrimary(InputActionId.ToggleMap).IsEmpty,
                "Cut 38c expected InputActionId.ToggleMap unbound by default");

            // 2. MainMenu & PauseOverlay Field Briefing toggle + zero ThingUi diagnostics + no BIFROST SHOP
            _main.MainMenuOverlay.SetOverlayKind(MainMenu.OverlayKind.MainMenu);
            _main.MainMenuOverlay.SetBriefingPanelOpen(true);
            _main.ThingUi.PumpNow();
            Check(_main.MainMenuOverlay.IsBriefingPanelOpen && !_main.MainMenuOverlay.IsCustomizePanelOpen && !_main.MainMenuOverlay.IsHostPanelOpen,
                "Cut 38c expected Field Briefing panel mutually exclusive on MainMenu");
            Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
                $"Cut 38c expected 0 ThingUi diagnostics on MainMenu Field Briefing, got {_main.ThingUi.LastFrameDiagnosticsCount}");
            _main.MainMenuOverlay.SetBriefingPanelOpen(false);
            _main.MainMenuOverlay.SetOverlayKind(MainMenu.OverlayKind.Hidden);

            // 3. Victory outcome card with clickable PLAY AGAIN button + thermal sweet-spot arc -> 0 overlap, 0 B steady-state GC
            _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var state = _main.Session.ViewState;
            var player = _main.Session.LocalContender;
            var vpSize = _main.GetViewport().GetVisibleRect().Size;

            for (int i = 0; i < player.Grid.Mounted.Count; i++)
            {
                if (player.Grid.Mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    player.Grid.Mounted[i].CurrentTemp = player.Grid.Mounted[i].Spec.OptimalTemp;
                    break;
                }
            }
            state.Phase = MatchPhase.Completed;
            state.WinnerContenderId = player.Id;
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);

            Check(_main.Hud.OutcomeVisible && _main.Hud.OutcomePlayAgainRect.Size.X > 100f && _main.Hud.OutcomePlayAgainRect.Size.Y > 18f,
                $"Cut 38c expected clickable OutcomePlayAgainRect in Solo Victory, got {_main.Hud.OutcomePlayAgainRect}");
            Check(!_main.Hud.HasPanelOverlapOrClip(vpSize),
                $"Cut 38c HUD with PLAY AGAIN button & sweet-spot band overlapped or clipped at {vpSize}");
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            Check(gcDelta == 0, $"Cut 38c expected 0 B steady-state GC in Hud.Sync, got {gcDelta} B");
            GD.Print($"SMOKE INFO: Cut 38c HN front-door UX verified (gcDelta={gcDelta}B, playAgainRect={_main.Hud.OutcomePlayAgainRect})");
        }
        finally
        {
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private async Task VerifyCut12b3bThermalHudAndLockoutAsync(bool isHeadless)
    {
        bool prevPhysics = _main.IsPhysicsProcessing();
        try
        {
            _main.Reset(702, ArenaMapKind.Desert, skipInitialDrop: true);
            Check(_main.Failure is null, $"Cut 12b-3b Desert reset failed: {_main.Failure}");
            if (_main.Failure is not null)
            {
                return;
            }

            _main.SetPhysicsProcess(false);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var state = _main.Session.ViewState;
            var player = _main.Session.LocalContender;

            // 1. Cool baseline HUD Sync
            _main.Hud.ResetFeedback();
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            int baseQuads = _main.Hud.HbCanvas!.LastQuadCount;
            Check(!_main.Hud.LastThermalLockBannerEmitted, "Cut 12b-3b expected no thermal lock banner when cool");
            Check(_main.Hud.LastEngTagRect.Size.X <= 0.1f, "Cut 12b-3b expected no ENG HOT/SAG tag when cool");

            // 2. Cook weapon into ThermalLocked and engine into 0.55x speed sag
            MountedModule? weapon = null;
            MountedModule? engine = null;
            for (int i = 0; i < player.Grid.Mounted.Count; i++)
            {
                var m = player.Grid.Mounted[i];
                if (weapon is null && m.Spec.Kind == HardpointKind.Weapon) weapon = m;
                if (engine is null && m.Spec.Kind == HardpointKind.Engine) engine = m;
            }
            Check(weapon is not null && engine is not null, "Cut 12b-3b expected starter weapon and engine mounted");
            if (weapon is null || engine is null)
            {
                return;
            }

            var wHp = player.Grid.FindHardpoint(weapon.HardpointId)!;
            var eHp = player.Grid.FindHardpoint(engine.HardpointId)!;
            for (int dy = 0; dy < wHp.Height; dy++)
                for (int dx = 0; dx < wHp.Width; dx++)
                    player.Grid.Temperature[wHp.X + dx, wHp.Y + dy] = weapon.Spec.MaxTemp + 10f;
            for (int dy = 0; dy < eHp.Height; dy++)
                for (int dx = 0; dx < eHp.Width; dx++)
                    player.Grid.Temperature[eHp.X + dx, eHp.Y + dy] = engine.Spec.MaxTemp + 15f;

            player.Grid.StepHeat(1f / 60f);
            player.MaxThermalRatio = player.Grid.ComputeMaxThermalRatio();
            Check(weapon.ThermalLocked, $"Cut 12b-3b expected weapon ThermalLocked=true after overheat, temp={weapon.CurrentTemp:F1}C");
            Check(player.Grid.ComputeEngineSpeedFactor() <= 0.56f,
                $"Cut 12b-3b expected engine speed factor <= 0.56, got {player.Grid.ComputeEngineSpeedFactor():F3}");

            // 3. Vignette + ArenaRenderer thermal VFX + HUD lockout banner & ENG SAG! clearance
            _main.Hud.ConsumeEvents(Array.Empty<ISimEvent>(), player.Id, 1.0f, player.MaxThermalRatio);
            Check(_main.Hud.IsVignetteVisible,
                $"Cut 12b-3b expected thermal vignette visible at ratio={player.MaxThermalRatio:F2}");

            _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f, 1f);
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            int hotQuads = _main.Hud.HbCanvas!.LastQuadCount;
            float groundGap = _main.Hud.LastEngTagRect.Position.X - _main.Hud.LastEngRowLeftEndX;
            Check(_main.Hud.LastThermalLockBannerEmitted, "Cut 12b-3b expected WEAPONS THERMALLY LOCKED banner emitted");
            Check(_main.Hud.LastEngTagRect.Size.X > 10f, "Cut 12b-3b expected ENG SAG! tag emitted on ground chassis");
            Check(groundGap >= 12f,
                $"Cut 12b-3b expected >= 12px clearance before ENG SAG! on ground chassis, got {groundGap:F1}px");
            Check(_main.Hud.LastEngTagRect.End.X <= _main.Hud.TopLeftPanelRect.End.X - 8f,
                $"Cut 12b-3b expected ENG SAG! inside TopLeftPanelRect, endX={_main.Hud.LastEngTagRect.End.X:F1} vs panelEndX={_main.Hud.TopLeftPanelRect.End.X:F1}");
            Check(hotQuads > baseQuads,
                $"Cut 12b-3b expected thermal lockout + ENG SAG! to add HUD quads (base={baseQuads}, hot={hotQuads})");

            // 4. Steady-state 0 B managed allocations under active ThermalLocked + ENG SAG!
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            Check(gcDelta == 0, $"Cut 12b-3b expected 0 B managed allocs during active thermal lockout Hud.Sync x16, got {gcDelta} B");

            // 5. VTOL worst-case stats line + ENG SAG! non-overlap verification (Hornet @ 42 m/s, 14.5m AGL, 10 kills)
            player.Grid.SwapChassis(Catalog.Hornet, initialArmorRatio: 1f);
            player.Speed = 42.0f;
            player.Kills = 10;
            MountedModule? vtolEng = null;
            for (int i = 0; i < player.Grid.Mounted.Count; i++)
            {
                if (player.Grid.Mounted[i].Spec.Kind == HardpointKind.Engine)
                {
                    vtolEng = player.Grid.Mounted[i];
                    break;
                }
            }
            if (vtolEng is not null)
            {
                var veHp = player.Grid.FindHardpoint(vtolEng.HardpointId)!;
                for (int dy = 0; dy < veHp.Height; dy++)
                    for (int dx = 0; dx < veHp.Width; dx++)
                        player.Grid.Temperature[veHp.X + dx, veHp.Y + dy] = vtolEng.Spec.MaxTemp + 15f;
                player.Grid.StepHeat(1f / 60f);
                player.MaxThermalRatio = player.Grid.ComputeMaxThermalRatio();
            }

            _main.Hud.Sync(_main.Session);
            float vtolGap = _main.Hud.LastEngTagRect.Position.X - _main.Hud.LastEngRowLeftEndX;
            float topLeftInnerW = _main.Hud.TopLeftPanelRect.Size.X - 20f;
            Check(_main.Hud.LastEngTagRect.Size.X > 10f, "Cut 12b-3b expected ENG SAG! tag emitted on VTOL chassis");
            Check(vtolGap >= 12f,
                $"Cut 12b-3b expected >= 12px clearance before ENG SAG! on VTOL chassis, got {vtolGap:F1}px");
            Check(_main.Hud.LastStatsLineWidth <= topLeftInnerW,
                $"Cut 12b-3b expected VTOL stats line ({_main.Hud.LastStatsLineWidth:F1}px) to fit inside TopLeft inner width ({topLeftInnerW:F1}px)");

            GD.Print($"SMOKE INFO: Cut 12b-3b thermal HUD verified (headless={isHeadless}, quads={hotQuads} base={baseQuads}, groundGap={groundGap:F1}px, vtolGap={vtolGap:F1}px, vtolStatsW={_main.Hud.LastStatsLineWidth:F1}/{topLeftInnerW:F1}px, gc16={gcDelta} B)");
            _main.Hud.ResetFeedback();
        }
        finally
        {
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private async Task VerifyCut24b2MultiMeshBulkUploadAsync(bool isHeadless)
    {
        static Transform3D MakeVariedTransform(int i)
        {
            float a = 0.37f * (i + 1);
            float b = -0.53f * (i + 2);
            float c = 0.29f * (i + 3);
            Basis rot = Basis.FromEuler(new Vector3(a, b, c));
            Basis shearScale = new Basis(
                new Vector3(1.15f + 0.07f * i, 0.23f - 0.04f * i, -0.17f + 0.03f * i),
                new Vector3(-0.19f + 0.02f * i, 0.85f + 0.09f * i, 0.31f - 0.05f * i),
                new Vector3(0.41f - 0.03f * i, -0.27f + 0.06f * i, 1.33f + 0.05f * i));
            Vector3 origin = new Vector3(-42.5f + i * 7.25f, 3.125f + i * 1.75f, 118.75f - i * 9.5f);
            return new Transform3D(rot * shearScale, origin);
        }

        static Color MakeVariedColor(int i) => new(
            0.125f * i + 0.07f,
            (i % 5) * 0.35f - 0.15f,
            i * 1.5f + 0.25f,
            0.05f + 0.045f * i);

        static float MaxTransformDiff(in Transform3D expected, in Transform3D actual)
        {
            float max = 0f;
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row0.X - actual.Basis.Row0.X));
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row0.Y - actual.Basis.Row0.Y));
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row0.Z - actual.Basis.Row0.Z));
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row1.X - actual.Basis.Row1.X));
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row1.Y - actual.Basis.Row1.Y));
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row1.Z - actual.Basis.Row1.Z));
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row2.X - actual.Basis.Row2.X));
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row2.Y - actual.Basis.Row2.Y));
            max = MathF.Max(max, MathF.Abs(expected.Basis.Row2.Z - actual.Basis.Row2.Z));
            max = MathF.Max(max, MathF.Abs(expected.Origin.X - actual.Origin.X));
            max = MathF.Max(max, MathF.Abs(expected.Origin.Y - actual.Origin.Y));
            max = MathF.Max(max, MathF.Abs(expected.Origin.Z - actual.Origin.Z));
            return max;
        }

        static float MaxColorDiff(in Color expected, in Color actual)
        {
            float max = MathF.Abs(expected.R - actual.R);
            max = MathF.Max(max, MathF.Abs(expected.G - actual.G));
            max = MathF.Max(max, MathF.Abs(expected.B - actual.B));
            max = MathF.Max(max, MathF.Abs(expected.A - actual.A));
            return max;
        }

        // 1. Direct MultiMeshBufferHelper contract test (initial allocation + capacity growth + empty guard)
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true,
            UseColors = false,
            Mesh = new BoxMesh { Size = Vector3.One },
            InstanceCount = 8,
            VisibleInstanceCount = 0
        };

        float[]? staging = null;
        MultiMeshBufferHelper.Commit16(mm, ref staging, 0);
        Check(mm.VisibleInstanceCount == 0 && staging is null,
            $"Cut 24b-2 expected empty Commit16(0) to keep VisibleInstanceCount=0 and avoid allocating staging, got vis={mm.VisibleInstanceCount} stagingNull={staging is null}");

        const int initialActive = 5;
        float[] buf1 = MultiMeshBufferHelper.EnsureStagingBuffer16(mm, ref staging);
        Check(staging is not null && ReferenceEquals(buf1, staging) && staging.Length == mm.InstanceCount * 16,
            $"Cut 24b-2 expected initial staging length {mm.InstanceCount * 16}, got {staging?.Length ?? -1}");

        var xforms1 = new Transform3D[initialActive];
        var colors1 = new Color[initialActive];
        for (int i = 0; i < initialActive; i++)
        {
            xforms1[i] = MakeVariedTransform(i);
            colors1[i] = MakeVariedColor(i);
            MultiMeshBufferHelper.WriteInstance16(buf1, i, in xforms1[i], in colors1[i]);
        }
        MultiMeshBufferHelper.Commit16(mm, ref staging, initialActive);
        Check(mm.VisibleInstanceCount == initialActive,
            $"Cut 24b-2 expected VisibleInstanceCount={initialActive} after initial Commit16, got {mm.VisibleInstanceCount}");

        float maxInitialXfErr = 0f;
        float maxInitialColErr = 0f;
        if (!isHeadless)
        {
            for (int i = 0; i < initialActive; i++)
            {
                Transform3D gotXf = mm.GetInstanceTransform(i);
                Color gotCol = mm.GetInstanceCustomData(i);
                maxInitialXfErr = MathF.Max(maxInitialXfErr, MaxTransformDiff(in xforms1[i], in gotXf));
                maxInitialColErr = MathF.Max(maxInitialColErr, MaxColorDiff(in colors1[i], in gotCol));
            }
            Check(maxInitialXfErr <= 1e-5f,
                $"Cut 24b-2 initial MultiMesh round-trip Transform3D error {maxInitialXfErr:E3} > 1e-5");
            Check(maxInitialColErr <= 1e-5f,
                $"Cut 24b-2 initial MultiMesh round-trip CustomData error {maxInitialColErr:E3} > 1e-5");
        }

        // Capacity growth: 8 -> 24, upload 19 varied non-orthogonal transforms + colors
        const int grownCap = 24;
        const int grownActive = 19;
        mm.InstanceCount = grownCap;
        float[] buf2 = MultiMeshBufferHelper.EnsureStagingBuffer16(mm, ref staging);
        Check(staging is not null && ReferenceEquals(buf2, staging) && !ReferenceEquals(buf2, buf1) && staging.Length == mm.InstanceCount * 16,
            $"Cut 24b-2 expected resized staging length {grownCap * 16} after capacity growth, got {staging?.Length ?? -1}");

        var xforms2 = new Transform3D[grownActive];
        var colors2 = new Color[grownActive];
        for (int i = 0; i < grownActive; i++)
        {
            xforms2[i] = MakeVariedTransform(i + 10);
            colors2[i] = MakeVariedColor(i + 10);
            MultiMeshBufferHelper.WriteInstance16(buf2, i, in xforms2[i], in colors2[i]);
        }
        MultiMeshBufferHelper.Commit16(mm, ref staging, grownActive);
        Check(mm.VisibleInstanceCount == grownActive && staging!.Length == mm.InstanceCount * 16,
            $"Cut 24b-2 expected VisibleInstanceCount={grownActive} and staging={mm.InstanceCount * 16} after growth, got vis={mm.VisibleInstanceCount} len={staging?.Length ?? -1}");

        float maxGrownXfErr = 0f;
        float maxGrownColErr = 0f;
        if (!isHeadless)
        {
            for (int i = 0; i < grownActive; i++)
            {
                Transform3D gotXf = mm.GetInstanceTransform(i);
                Color gotCol = mm.GetInstanceCustomData(i);
                maxGrownXfErr = MathF.Max(maxGrownXfErr, MaxTransformDiff(in xforms2[i], in gotXf));
                maxGrownColErr = MathF.Max(maxGrownColErr, MaxColorDiff(in colors2[i], in gotCol));
            }
            Check(maxGrownXfErr <= 1e-5f,
                $"Cut 24b-2 post-growth MultiMesh round-trip Transform3D error {maxGrownXfErr:E3} > 1e-5");
            Check(maxGrownColErr <= 1e-5f,
                $"Cut 24b-2 post-growth MultiMesh round-trip CustomData error {maxGrownColErr:E3} > 1e-5");
        }

        MultiMeshBufferHelper.Commit16(mm, ref staging, 0);
        Check(mm.VisibleInstanceCount == 0,
            $"Cut 24b-2 expected VisibleInstanceCount=0 after clearing Commit16(0), got {mm.VisibleInstanceCount}");

        // 2. Live MultiMeshPartPool bucket growth (16 -> 40) + round-trip parity verification
        var pool = new MultiMeshPartPool { Name = "SmokeCut24b2PartPool" };
        AddChild(pool);
        var triMesh = new ArrayMesh();
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new[] { Vector3.Zero, Vector3.Right, Vector3.Up };
        triMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

        const int poolCount = 20;
        var poolXforms = new Transform3D[poolCount];
        var poolColors = new Color[poolCount];
        pool.BeginFrame(null);
        for (int i = 0; i < poolCount; i++)
        {
            poolXforms[i] = MakeVariedTransform(i + 40);
            poolColors[i] = MakeVariedColor(i + 40);
            pool.Submit(triMesh, in poolXforms[i], in poolColors[i], wantsShadow: (i & 1) == 0);
        }
        pool.EndFrame();

        Check(pool.ActiveBucketCount == 1 && pool.TotalSubmittedInstances == poolCount,
            $"Cut 24b-2 expected MultiMeshPartPool 1 active bucket / {poolCount} instances, got buckets={pool.ActiveBucketCount} total={pool.TotalSubmittedInstances}");
        var poolMmi = pool.GetChildCount() > 0 ? pool.GetChild(0) as MultiMeshInstance3D : null;
        Check(poolMmi?.Multimesh is not null, "Cut 24b-2 expected MultiMeshPartPool child MultiMeshInstance3D");
        float maxPoolXfErr = 0f;
        float maxPoolColErr = 0f;
        if (poolMmi?.Multimesh is { } poolMm)
        {
            Check(poolMm.InstanceCount == poolCount * 2 && poolMm.VisibleInstanceCount == poolCount,
                $"Cut 24b-2 expected MultiMeshPartPool InstanceCount={poolCount * 2} Visible={poolCount}, got cap={poolMm.InstanceCount} vis={poolMm.VisibleInstanceCount}");
            if (!isHeadless)
            {
                for (int i = 0; i < poolCount; i++)
                {
                    maxPoolXfErr = MathF.Max(maxPoolXfErr, MaxTransformDiff(in poolXforms[i], poolMm.GetInstanceTransform(i)));
                    maxPoolColErr = MathF.Max(maxPoolColErr, MaxColorDiff(in poolColors[i], poolMm.GetInstanceCustomData(i)));
                }
                Check(maxPoolXfErr <= 1e-5f && maxPoolColErr <= 1e-5f,
                    $"Cut 24b-2 MultiMeshPartPool round-trip error xf={maxPoolXfErr:E3} col={maxPoolColErr:E3} > 1e-5");
            }

            pool.BeginFrame(null);
            pool.EndFrame();
            Check(poolMm.VisibleInstanceCount == 0 && pool.ActiveBucketCount == 0,
                $"Cut 24b-2 expected MultiMeshPartPool empty frame VisibleInstanceCount=0, got vis={poolMm.VisibleInstanceCount} active={pool.ActiveBucketCount}");
        }

        // 3. VehicleVisualInstance.SubmitToPool safety after armor detachment + hardpoint shear + Root.QueueFree
        var rigVis = VehicleVisualInstance.Create(_main.Arena.AssetCache, "anvil", VehicleVisualRole.Player);
        AddChild(rigVis.Root);
        var rigGrid = Catalog.CreateWithDefaultLoadout(Catalog.Anvil);
        rigVis.SyncMountedGear(rigGrid);
        var rigDebris = new DebrisSystem { Name = "SmokeCut24b2RigDebris" };
        AddChild(rigDebris);
        for (int y = 0; y < rigGrid.Spec.Height; y++)
        {
            for (int x = 0; x < rigGrid.Spec.Width; x++)
            {
                if (rigGrid.Spec.IsActive(x, y))
                {
                    rigGrid.Armor[x, y] = 0f;
                }
            }
        }
        rigVis.SyncDamageAndHeat(rigGrid, rigDebris, Vector3.Zero);
        pool.BeginFrame(null);
        rigVis.SubmitToPool(pool);
        pool.EndFrame();
        Check(pool.TotalSubmittedInstances > 0,
            $"Cut 24b-2 expected stripped VehicleVisualInstance static hull parts to submit cleanly, got {pool.TotalSubmittedInstances}");

        rigVis.Root.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        bool postFreeThrew = false;
        try
        {
            pool.BeginFrame(null);
            rigVis.SubmitToPool(pool);
            pool.EndFrame();
        }
        catch (Exception ex)
        {
            postFreeThrew = true;
            Check(false, $"Cut 24b-2 VehicleVisualInstance.SubmitToPool threw after Root.QueueFree(): {ex}");
        }
        Check(!postFreeThrew && pool.TotalSubmittedInstances == 0,
            $"Cut 24b-2 expected post-QueueFree SubmitToPool to no-op safely, threw={postFreeThrew} submitted={pool.TotalSubmittedInstances}");

        rigDebris.QueueFree();
        pool.QueueFree();

        GD.Print($"SMOKE INFO: Cut 24b-2 MultiMesh bulk upload verified (headless={isHeadless}, initErr={maxInitialXfErr:E2}/{maxInitialColErr:E2}, grownErr={maxGrownXfErr:E2}/{maxGrownColErr:E2}, poolErr={maxPoolXfErr:E2}/{maxPoolColErr:E2})");
    }

    private async Task VerifyCut27CameraDroneSwarmAsync(bool isHeadless)
    {
        if (_main.Session is not LocalArenaSession localSession ||
            localSession.ViewState.MapKind != ArenaMapKind.Sion ||
            localSession.ViewState.CameraDrones is not { } swarm)
        {
            Check(false, "Cut 27b expected active Sion LocalArenaSession with CameraDrones initialized");
            return;
        }

        Shader? hullShader = GD.Load<Shader>("res://camera_drone.gdshader");
        Check(hullShader is not null && !string.IsNullOrWhiteSpace(hullShader.Code),
            "Cut 27b expected res://camera_drone.gdshader to load and compile cleanly");
        Shader? coneShader = GD.Load<Shader>("res://drone_beam_cone.gdshader");
        Check(coneShader is not null && !string.IsNullOrWhiteSpace(coneShader.Code),
            "Cut 27b expected res://drone_beam_cone.gdshader to load and compile cleanly");
        Shader? floodShader = GD.Load<Shader>("res://floodlight_beam_cone.gdshader");
        Check(floodShader is not null && !string.IsNullOrWhiteSpace(floodShader.Code),
            "Cut 27b expected res://floodlight_beam_cone.gdshader (collapsed onto beam_cone_common.gdshaderinc) to load cleanly");

        var renderer = _main.Arena.CameraDrones;
        Check(renderer is not null, "Cut 27b expected Arena.CameraDrones renderer to be initialized");
        if (renderer is null)
        {
            return;
        }

        _main.SetPhysicsProcess(false);
        try
        {
            // 1. NightClear: verify <= 2 MultiMesh draw calls, 0 per-drone Node3Ds, 240 live hulls, > 0 cones, staging length exact
            localSession.ApplyAuthoritativeWeather(WeatherPresets.NightClear);
            _main.Atmosphere.SnapWeather(WeatherPresets.NightClear);
            _main.Arena.SetAtmosphereLighting(_main.Atmosphere.NightFactor, _main.Atmosphere.CurrentVisualWeather);

            var terr = localSession.ViewState.Terrain;
            Vector3 prevCamPos = _main.Camera.GlobalPosition;
            Basis prevCamBasis = _main.Camera.GlobalBasis;
            bool prevProc = _main.IsProcessing();
            bool prevHud = _main.Hud.Visible;

            // Place camera with wide view over Sion center so natural swarm cones fall in frustum
            Vector3 wideCamPos = new(-230.5f, terr.SampleHeight(-230.5f, -108.5f) + 6.8f, -108.5f);
            Vector3 wideLookPt = new(-182.0f, terr.SampleHeight(-182.0f, -112.0f) + 17.5f, -112.0f);
            _main.SetProcess(false);
            _main.Camera.GlobalPosition = wideCamPos;
            _main.Camera.LookAt(wideLookPt, Vector3.Up);
            _main.Arena.Sync(_main.Session, 6.0f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            Check(renderer.GetChildCount() == 2,
                $"Cut 27b expected strictly 2 MultiMeshInstance3D children (0 per-drone Node3Ds), got {renderer.GetChildCount()}");
            Check(renderer.HullMultiMesh.UseCustomData && !renderer.HullMultiMesh.UseColors,
                "Cut 27b expected HullMultiMesh to use UseCustomData=true, UseColors=false");
            Check(renderer.ConeMultiMesh.UseCustomData && !renderer.ConeMultiMesh.UseColors,
                "Cut 27b expected ConeMultiMesh to use UseCustomData=true, UseColors=false");
            Check(renderer.HullStagingLength == renderer.HullMultiMesh.InstanceCount * MultiMeshBufferHelper.Stride16,
                $"Cut 27b expected HullStagingLength == {renderer.HullMultiMesh.InstanceCount * 16}, got {renderer.HullStagingLength}");
            Check(renderer.ConeStagingLength == renderer.ConeMultiMesh.InstanceCount * MultiMeshBufferHelper.Stride16,
                $"Cut 27b expected ConeStagingLength == {renderer.ConeMultiMesh.InstanceCount * 16}, got {renderer.ConeStagingLength}");
            Check(renderer.HullVisibleCount == CameraDroneSwarm.DefaultDroneCount &&
                  renderer.HullMultiMesh.VisibleInstanceCount == CameraDroneSwarm.DefaultDroneCount,
                $"Cut 27b expected {CameraDroneSwarm.DefaultDroneCount} active drone hulls, got count={renderer.HullVisibleCount} mmVis={renderer.HullMultiMesh.VisibleInstanceCount}");
            Check(renderer.CurrentActivation > 0.9f,
                $"Cut 27b expected NightClear activation > 0.9, got {renderer.CurrentActivation:F3}");
            Check(renderer.ConeVisibleCount > 0 && renderer.ConeVisibleCount <= CameraDroneRenderer.MaxConeInstances,
                $"Cut 27b expected night ConeVisibleCount in [1..{CameraDroneRenderer.MaxConeInstances}], got {renderer.ConeVisibleCount}");
            Check(renderer.ConeMultiMeshInstance.Visible && renderer.ConeMultiMesh.VisibleInstanceCount == renderer.ConeVisibleCount,
                $"Cut 27b expected ConeMultiMeshInstance visible with {renderer.ConeVisibleCount} instances, got vis={renderer.ConeMultiMeshInstance.Visible} mmVis={renderer.ConeMultiMesh.VisibleInstanceCount}");

            int nightConesObserved = renderer.ConeVisibleCount;

            // 2. DroneDestroyedEvent -> DebrisSystem wreckage + GpuSparksSystem sparks + ArenaAudioSystem + HUD ClearanceAggro
            Vector3 targetDronePos = wideCamPos + (wideLookPt - wideCamPos).Normalized() * 28f;
            swarm.SetDronePoseForTest(
                0,
                new System.Numerics.Vector3(targetDronePos.X, targetDronePos.Y, targetDronePos.Z),
                System.Numerics.Vector3.Zero,
                CameraDroneLifecycle.Tracking,
                CameraDroneIntensity.Skirmish);
            _main.Arena.Sync(_main.Session, 6.05f, 1f / 60f, 1f);

            int debrisBefore = _main.Arena.Debris.ActiveCount;
            int sparksBefore = _main.Arena.GpuSparks.TotalEmittedCount;
            var localPlayer = localSession.LocalContender;
            var evBuf = new List<ISimEvent>(32);
            localSession.Inner.DrainStepEvents(evBuf);
            evBuf.Clear();

            ((IOrdnanceTargetSink)localSession.Inner).ApplyAirborneTargetImpact(
                TargetStableIds.ForCameraDrone(0),
                new System.Numerics.Vector3(targetDronePos.X, targetDronePos.Y, targetDronePos.Z),
                new System.Numerics.Vector3(0.8f, 0.4f, 0.4f),
                damage: 45f,
                shooterContender: localPlayer,
                isSpectatorShooter: false,
                shooterEntityId: localPlayer.Id);
            localSession.Inner.DrainStepEvents(evBuf);

            bool sawDestroyEvent = false;
            for (int i = 0; i < evBuf.Count; i++)
            {
                if (evBuf[i] is DroneDestroyedEvent dde && dde.DroneId == 0)
                {
                    sawDestroyEvent = true;
                    break;
                }
            }
            Check(sawDestroyEvent, "Cut 27b expected DroneDestroyedEvent for DroneId 0 after lethal impact");

            _main.Arena.ConsumeEvents(_main.Session, evBuf, Array.Empty<FootstepPulse>(), 1f / 60f, (_, _) => new Color(0.35f, 0.34f, 0.32f));
            _main.Audio.UpdateFrame(_main.Session, evBuf, Array.Empty<FootstepPulse>(), wideCamPos, 1f / 60f, 1f);
            _main.Hud.Sync(_main.Session, 1f);

            Check(_main.Arena.Debris.ActiveCount >= debrisBefore + 3,
                $"Cut 27b expected DroneDestroyedEvent to spawn >= 3 DebrisSystem hull fragments, before={debrisBefore} after={_main.Arena.Debris.ActiveCount}");
            Check(_main.Arena.GpuSparks.TotalEmittedCount >= sparksBefore + 25,
                $"Cut 27b expected DroneDestroyedEvent to emit sparks+embers into GpuSparksSystem, before={sparksBefore} after={_main.Arena.GpuSparks.TotalEmittedCount}");
            Check(localSession.ViewState.Spectators.GetContenderClearanceRatio(localPlayer.Id) > 0.05f,
                $"Cut 27b expected local ClearanceAggro ratio > 0.05 after camera swat, got {localSession.ViewState.Spectators.GetContenderClearanceRatio(localPlayer.Id):F3}");

            // Step sim past DestroyedPause (0.45s) so Drone #0 launches into orbital Reentry streak
            for (int t = 0; t < 36; t++)
            {
                localSession.Inner.Step();
            }
            Check((CameraDroneLifecycle)swarm.Lifecycle[0] == CameraDroneLifecycle.Reentry,
                $"Cut 27b expected killed drone #0 to enter Reentry after 0.6s, got {(CameraDroneLifecycle)swarm.Lifecycle[0]}");
            _main.Arena.Sync(_main.Session, 6.7f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            // 3. Optional Forward+ Vulkan visual captures (sion_night_drones.png & sion_day_drones.png)
            string? shotDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT27B_SHOT_DIR");
            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                System.IO.Directory.CreateDirectory(shotDir);
                _main.Hud.Visible = false;

                // Stage a clean, readable formation of real swarm drones above Old Town Sion for visual inspection
                var showcaseSlots = new (ushort Id, float X, float YOff, float Z, float Yaw, float Pitch, CameraDroneIntensity Intensity)[]
                {
                    (1, -206.0f, 15.5f, -117.5f,  0.55f, -0.78f, CameraDroneIntensity.Promising),
                    (2, -198.5f, 19.0f, -102.0f, -2.25f, -0.72f, CameraDroneIntensity.SwatAlert),
                    (3, -187.0f, 22.5f, -114.0f, -1.35f, -0.68f, CameraDroneIntensity.Skirmish),
                    (4, -214.0f, 14.0f, -104.0f,  1.85f, -0.82f, CameraDroneIntensity.Skirmish),
                    (5, -176.0f, 25.0f, -124.0f,  0.40f, -0.64f, CameraDroneIntensity.Ambient),
                    (6, -168.0f, 24.0f, -102.0f, -2.55f, -0.70f, CameraDroneIntensity.Promising),
                    (7, -193.0f, 16.5f, -123.5f,  0.25f, -0.85f, CameraDroneIntensity.SwatAlert),
                    (8, -211.0f, 21.0f, -111.5f,  1.10f, -0.62f, CameraDroneIntensity.Ambient)
                };
                for (int s = 0; s < showcaseSlots.Length; s++)
                {
                    var sl = showcaseSlots[s];
                    float gY = terr.SampleHeight(sl.X, sl.Z);
                    swarm.SetDronePoseForTest(
                        sl.Id,
                        new System.Numerics.Vector3(sl.X, gY + sl.YOff, sl.Z),
                        new System.Numerics.Vector3(0f, 0f, 0f),
                        CameraDroneLifecycle.Tracking,
                        sl.Intensity);
                    swarm.Yaw[sl.Id] = sl.Yaw;
                    swarm.PrevYaw[sl.Id] = sl.Yaw;
                    swarm.Pitch[sl.Id] = sl.Pitch;
                    swarm.PrevPitch[sl.Id] = sl.Pitch;
                }
                // Place one visible orbital reentry streak descending across the upper night sky
                float streakGnd = terr.SampleHeight(-162.0f, -118.0f);
                swarm.SetDronePoseForTest(
                    9,
                    new System.Numerics.Vector3(-162.0f, streakGnd + 36.0f, -118.0f),
                    new System.Numerics.Vector3(-22f, -118f, -14f),
                    CameraDroneLifecycle.Reentry,
                    CameraDroneIntensity.SwatAlert);

                _main.Camera.GlobalPosition = wideCamPos;
                _main.Camera.LookAt(wideLookPt, Vector3.Up);
                _main.Terrain.UpdateTileLod(wideCamPos);
                _main.Terrain.Sync(terr, localSession.ViewState.SionMap);
                _main.WorldCity.Sync(localSession.ViewState, wideCamPos);
                _main.Streets.Sync(localSession.ViewState, _main.Terrain, wideCamPos);
                _main.Props.Sync(localSession.ViewState, wideCamPos);
                for (int f = 0; f < 6; f++)
                {
                    _main.Arena.Sync(_main.Session, 7.0f + f * (1f / 60f), 1f / 60f, 1f);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }

                var nightImg = GetViewport().GetTexture()?.GetImage();
                if (nightImg is not null)
                {
                    string nightPath = System.IO.Path.Combine(shotDir, "sion_night_drones.png");
                    var err = nightImg.SavePng(nightPath);
                    GD.Print($"SMOKE INFO: Saved Cut 27b night camera drones screenshot {nightPath} ({nightImg.GetWidth()}x{nightImg.GetHeight()}, cones={renderer.ConeVisibleCount}, err={err})");
                }
            }

            // 4. ClearAlpine Daytime: cones MUST deactivate completely (0 draw calls, Visible=false, ConeVisibleCount==0)
            localSession.ApplyAuthoritativeWeather(WeatherPresets.ClearAlpine);
            _main.Atmosphere.SnapWeather(WeatherPresets.ClearAlpine);
            _main.Arena.SetAtmosphereLighting(_main.Atmosphere.NightFactor, _main.Atmosphere.CurrentVisualWeather);
            _main.Arena.Sync(_main.Session, 7.5f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            Check(renderer.CurrentActivation <= 0.01f,
                $"Cut 27b expected ClearAlpine daytime activation <= 0.01, got {renderer.CurrentActivation:F3}");
            Check(renderer.ConeVisibleCount == 0 &&
                  renderer.ConeMultiMesh.VisibleInstanceCount == 0 &&
                  !renderer.ConeMultiMeshInstance.Visible,
                $"Cut 27b expected 0 daytime spotlight cones (hidden MultiMesh), got count={renderer.ConeVisibleCount} mmVis={renderer.ConeMultiMesh.VisibleInstanceCount} visible={renderer.ConeMultiMeshInstance.Visible}");
            Check(renderer.HullVisibleCount >= CameraDroneSwarm.DefaultDroneCount - 1,
                $"Cut 27b expected daytime drone hulls visible (>= {CameraDroneSwarm.DefaultDroneCount - 1}), got {renderer.HullVisibleCount}");

            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                // Return drone #9 to normal Tracking hover for crisp daytime comparison
                float d9Gnd = terr.SampleHeight(-170.0f, -118.0f);
                swarm.SetDronePoseForTest(
                    9,
                    new System.Numerics.Vector3(-170.0f, d9Gnd + 23.0f, -118.0f),
                    System.Numerics.Vector3.Zero,
                    CameraDroneLifecycle.Tracking,
                    CameraDroneIntensity.Ambient);
                for (int f = 0; f < 8; f++)
                {
                    _main.Atmosphere.UpdateWeather(1f / 60f);
                    _main.Arena.SetAtmosphereLighting(_main.Atmosphere.NightFactor, _main.Atmosphere.CurrentVisualWeather);
                    _main.Arena.Sync(_main.Session, 7.6f + f * (1f / 60f), 1f / 60f, 1f);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }

                var dayImg = GetViewport().GetTexture()?.GetImage();
                if (dayImg is not null)
                {
                    string dayPath = System.IO.Path.Combine(shotDir, "sion_day_drones.png");
                    var err = dayImg.SavePng(dayPath);
                    GD.Print($"SMOKE INFO: Saved Cut 27b daytime camera drones screenshot {dayPath} ({dayImg.GetWidth()}x{dayImg.GetHeight()}, cones={renderer.ConeVisibleCount}, err={err})");
                }
            }

            // Restore camera/HUD/process state cleanly
            _main.Camera.GlobalPosition = prevCamPos;
            _main.Camera.GlobalBasis = prevCamBasis;
            _main.Terrain.UpdateTileLod(prevCamPos);
            _main.Hud.Visible = prevHud;
            _main.SetProcess(prevProc);

            GD.Print($"SMOKE INFO: Cut 27b camera drones verified (headless={isHeadless}, hulls={renderer.HullVisibleCount}, nightCones={nightConesObserved}, dayCones={renderer.ConeVisibleCount}, children={renderer.GetChildCount()})");
        }
        finally
        {
            _main.SetPhysicsProcess(true);
        }
    }

    private async Task VerifyCut28aCosmeticsAsync(bool isHeadless)
    {
        // 1. LUT Parity & Custom Rows Check
        Image lut = CosmeticPaletteLut.GetSharedImage();
        Check(lut.GetWidth() == CosmeticPaletteLut.LutWidth &&
              lut.GetHeight() == CosmeticPaletteLut.LutHeight &&
              lut.GetFormat() == Image.Format.Rgbaf,
            $"Cut 28a expected 4x256 Rgbaf paint_palette_lut, got {lut.GetWidth()}x{lut.GetHeight()} {lut.GetFormat()}");

        static bool ColorNear(Color a, Color b, float eps = 1e-4f) =>
            MathF.Abs(a.R - b.R) <= eps &&
            MathF.Abs(a.G - b.G) <= eps &&
            MathF.Abs(a.B - b.B) <= eps &&
            MathF.Abs(a.A - b.A) <= eps;

        // Verify legacy rows 0..5 & 10..16 exact parity + fallback row 255 == row 0
        var expectedLegacy = new (int Row, Color Armor, Color Accent, Color Glow, Color Pbr)[]
        {
            (0,  new(0.076f, 0.095f, 0.051f, 1f), new(0.694f, 0.150f, 0.020f, 0.00f), new(0f, 0f, 0f, 0f),                new(0.28f, 0.58f, 0.18f, 0.44f)),
            (1,  new(0.109f, 0.074f, 0.054f, 1f), new(0.468f, 0.068f, 0.032f, 0.00f), new(0f, 0f, 0f, 0f),                new(0.26f, 0.58f, 0.20f, 0.46f)),
            (2,  new(0.791f, 0.479f, 0.039f, 1f), new(0.896f, 0.823f, 0.687f, 0.00f), new(0f, 0f, 0f, 0f),                new(0.72f, 0.30f, 0.16f, 0.38f)),
            (3,  new(0.026f, 0.195f, 0.188f, 1f), new(0.392f, 0.147f, 0.037f, 0.00f), new(0f, 0f, 0f, 0f),                new(0.32f, 0.50f, 0.65f, 0.36f)),
            (4,  new(0.011f, 0.011f, 0.016f, 1f), new(0.584f, 0.023f, 0.023f, 0.65f), new(0f, 0f, 0f, 0f),                new(0.45f, 0.42f, 0.25f, 0.36f)),
            (5,  new(0.089f, 0.105f, 0.107f, 1f), new(0.058f, 0.694f, 0.807f, 0.45f), new(0f, 0f, 0f, 0f),                new(0.55f, 0.48f, 0.22f, 0.34f)),
            (10, new(0.076f, 0.095f, 0.051f, 1f), new(0.258f, 0.068f, 0.024f, 0.00f), new(1.000f, 0.402f, 0.033f, 1f),    new(0.30f, 0.58f, 0.34f, 0.52f)),
            (11, new(0.017f, 0.019f, 0.022f, 1f), new(0.753f, 0.048f, 0.010f, 0.00f), new(0.888f, 0.552f, 0.016f, 1f),    new(0.72f, 0.40f, 0.22f, 0.42f)),
            (12, new(0.888f, 0.823f, 0.687f, 1f), new(0.791f, 0.479f, 0.039f, 0.00f), new(0.039f, 0.807f, 1.000f, 1f),    new(0.18f, 0.34f, 0.88f, 0.26f)),
            (13, new(0.023f, 0.028f, 0.039f, 1f), new(0.258f, 0.061f, 0.658f, 0.15f), new(0.201f, 0.888f, 0.030f, 1f),    new(0.50f, 0.38f, 0.32f, 0.36f)),
            (14, new(0.013f, 0.127f, 0.138f, 1f), new(0.578f, 0.168f, 0.039f, 0.00f), new(0.025f, 0.479f, 1.000f, 1f),    new(0.56f, 0.36f, 0.86f, 0.30f)),
            (15, new(0.022f, 0.068f, 0.045f, 1f), new(0.039f, 0.680f, 0.305f, 0.55f), new(0.080f, 0.820f, 0.380f, 1f),    new(0.30f, 0.44f, 0.24f, 0.34f)),
            (16, new(0.888f, 0.823f, 0.687f, 1f), new(0.098f, 1.000f, 0.745f, 0.85f), new(0.160f, 1.000f, 0.800f, 1f),    new(0.24f, 0.30f, 0.35f, 0.24f)),
            (255, new(0.076f, 0.095f, 0.051f, 1f), new(0.694f, 0.150f, 0.020f, 0.00f), new(0f, 0f, 0f, 0f),               new(0.28f, 0.58f, 0.18f, 0.44f)),
        };
        foreach (var exp in expectedLegacy)
        {
            Check(ColorNear(lut.GetPixel(0, exp.Row), exp.Armor), $"Cut 28a LUT row {exp.Row} col 0 armor mismatch");
            Check(ColorNear(lut.GetPixel(1, exp.Row), exp.Accent), $"Cut 28a LUT row {exp.Row} col 1 accent mismatch");
            Check(ColorNear(lut.GetPixel(2, exp.Row), exp.Glow), $"Cut 28a LUT row {exp.Row} col 2 glow mismatch");
            Check(ColorNear(lut.GetPixel(3, exp.Row), exp.Pbr), $"Cut 28a LUT row {exp.Row} col 3 PBR mismatch");
        }

        // Verify all CosmeticCatalog custom LUT rows (20..27 liveries + 30..33 pod accents)
        int customRowsChecked = 0;
        for (int i = 0; i < CosmeticCatalog.All.Count; i++)
        {
            CosmeticDef def = CosmeticCatalog.All[i];
            if (def.LutRow < CosmeticCatalog.MinCustomLutRow || def.Palette is not { } p)
            {
                continue;
            }
            customRowsChecked++;
            CosmeticColorRgb aLin = p.ArmorLinear;
            CosmeticColorRgb acLin = p.AccentLinear;
            CosmeticColorRgb gLin = p.GlowLinear;
            Check(ColorNear(lut.GetPixel(0, def.LutRow), new Color(aLin.R, aLin.G, aLin.B, 1f)),
                $"Cut 28a LUT row {def.LutRow} ({def.Id}) armor mismatch");
            Check(ColorNear(lut.GetPixel(1, def.LutRow), new Color(acLin.R, acLin.G, acLin.B, p.AccentEmit)),
                $"Cut 28a LUT row {def.LutRow} ({def.Id}) accent mismatch");
            Check(ColorNear(lut.GetPixel(2, def.LutRow), new Color(gLin.R, gLin.G, gLin.B, p.OverrideGlow ? 1f : 0f)),
                $"Cut 28a LUT row {def.LutRow} ({def.Id}) glow mismatch");
            Check(ColorNear(lut.GetPixel(3, def.LutRow), new Color(p.ArmorMetallic, p.ArmorRoughness, p.AccentMetallic, p.AccentRoughness)),
                $"Cut 28a LUT row {def.LutRow} ({def.Id}) PBR mismatch");
        }
        Check(customRowsChecked == 12, $"Cut 28a expected 12 custom LUT rows (8 liveries + 4 explicit pods), got {customRowsChecked}");

        // 2. All-15-Chassis Protected Pivot, Positive Determinant, Hardpoint Clearance & MultiMesh Submission Check
        var probeCosmetics = new CosmeticLoadout
        {
            LiveryId = "livery.valere_brass",
            DorsalBoltOnId = "bolton.imperial_halo",
            ShoulderBoltOnId = "bolton.pauldron_vanes",
            PodAccentId = "pod.imperial_gold"
        };

        var probePool = new MultiMeshPartPool { Name = "Cut28aProbePool" };
        AddChild(probePool);
        probePool.EnsureInitialized();

        float globalMinWeaponDist = float.PositiveInfinity;
        int checkedChassisCount = 0;
        for (int i = 0; i < Catalog.AllChassis.Count; i++)
        {
            ChassisSpec spec = Catalog.AllChassis[i];
            checkedChassisCount++;
            Check(CosmeticBoltOnLibrary.TryGetProfile(spec.Id, out _),
                $"Cut 28a missing CosmeticBoltOnLibrary anchor profile for chassis '{spec.Id}'");

            VehicleVisualInstance stockVis = VehicleVisualInstance.Create(
                _main.Arena.AssetCache, spec.Id, VehicleVisualRole.Player, visualScale: 1f, targetHalfHeight: spec.HalfHeight, cosmetics: CosmeticLoadout.Default);
            VehicleVisualInstance cosVis = VehicleVisualInstance.Create(
                _main.Arena.AssetCache, spec.Id, VehicleVisualRole.Player, visualScale: 1f, targetHalfHeight: spec.HalfHeight, cosmetics: probeCosmetics);

            Check(MathF.Abs(stockVis.RoleIndex - 0f) < 1e-4f && stockVis.AttachedBoltOnCount == 0,
                $"Cut 28a stock '{spec.Id}' expected RoleIndex=0 & 0 bolt-ons, got role={stockVis.RoleIndex} boltOns={stockVis.AttachedBoltOnCount}");
            Check(MathF.Abs(cosVis.RoleIndex - 21f) < 1e-4f && cosVis.AttachedBoltOnCount == 3,
                $"Cut 28a equipped '{spec.Id}' expected RoleIndex=21 & 3 bolt-ons, got role={cosVis.RoleIndex} boltOns={cosVis.AttachedBoltOnCount}");

            for (int b = 0; b < cosVis.AttachedBoltOns.Count; b++)
            {
                var bo = cosVis.AttachedBoltOns[b];
                float localDet = bo.LocalTransform.Basis.Determinant();
                Check(localDet > 0f && float.IsFinite(localDet),
                    $"Cut 28a '{spec.Id}' bolt-on {bo.CosmeticId} local basis determinant must be > 0 (no negative scale), got {localDet:F4}");

                Transform3D boModelXf = cosVis.ComputeModelTransform(bo.Pivot) * bo.LocalTransform;
                float modelDet = boModelXf.Basis.Determinant();
                Check(modelDet > 0f && float.IsFinite(modelDet),
                    $"Cut 28a '{spec.Id}' bolt-on {bo.CosmeticId} model basis determinant must be > 0, got {modelDet:F4}");
                Check(float.IsFinite(boModelXf.Origin.X) && float.IsFinite(boModelXf.Origin.Y) && float.IsFinite(boModelXf.Origin.Z),
                    $"Cut 28a '{spec.Id}' bolt-on {bo.CosmeticId} produced non-finite model origin");

                // Ensure bolt-on pivot sits clear of all weapon hardpoints
                for (int h = 0; h < spec.Hardpoints.Length; h++)
                {
                    HardpointSpec hp = spec.Hardpoints[h];
                    if (hp.Kind != HardpointKind.Weapon)
                    {
                        continue;
                    }
                    Node3D? hpNode = cosVis.GetHardpointAnchorNode(hp.Id);
                    if (hpNode is null)
                    {
                        continue;
                    }
                    Vector3 hpPos = cosVis.ComputeModelTransform(hpNode).Origin;
                    float dist = boModelXf.Origin.DistanceTo(hpPos);
                    if (dist < globalMinWeaponDist)
                    {
                        globalMinWeaponDist = dist;
                    }
                    Check(dist >= 0.35f,
                        $"Cut 28a '{spec.Id}' bolt-on '{bo.CosmeticId}' ({bo.Slot}) too close to weapon hardpoint '{hp.Id}': {dist:F3}m < 0.35m (bo={boModelXf.Origin}, hp={hpPos})");
                }
            }

            // Verify MultiMeshPartPool submission count increments by exactly +3 bolt-on instances
            probePool.BeginFrame(cam: null);
            stockVis.SubmitToPool(probePool);
            int stockCount = probePool.TotalSubmittedInstances;
            probePool.BeginFrame(cam: null);
            cosVis.SubmitToPool(probePool);
            int cosCount = probePool.TotalSubmittedInstances;
            probePool.ClearAll();

            Check(cosCount == stockCount + 3,
                $"Cut 28a '{spec.Id}' expected MultiMeshPartPool submission delta +3, got stock={stockCount} cos={cosCount}");

            stockVis.Root.QueueFree();
            cosVis.Root.QueueFree();
        }
        probePool.QueueFree();
        Check(checkedChassisCount == 15, $"Cut 28a expected 15 chassis verified, got {checkedChassisCount}");

        // Verify all 7 bolt-on meshes build cleanly with 1 surface each
        int boltOnMeshesChecked = 0;
        for (int i = 0; i < CosmeticCatalog.All.Count; i++)
        {
            CosmeticDef def = CosmeticCatalog.All[i];
            if (def.Category != CosmeticCategory.HullBoltOn) continue;
            ArrayMesh? mesh = CosmeticBoltOnLibrary.GetOrBuildMesh(def.Id);
            Check(mesh is not null && mesh.GetSurfaceCount() == 1,
                $"Cut 28a bolt-on '{def.Id}' expected single-surface ArrayMesh");
            boltOnMeshesChecked++;
        }
        Check(boltOnMeshesChecked == 7, $"Cut 28a expected 7 bolt-on meshes, got {boltOnMeshesChecked}");

        // 3. Drop-Pod Role Resolution Check
        Check(MathF.Abs(ArenaRenderer.ResolvePodRoleIndex(OrbitalPodKind.Contender, 0, 0, 0, false, CosmeticLoadout.Default) - 0f) < 1e-4f,
            "Cut 28a expected stock local pod role == 0");
        Check(MathF.Abs(ArenaRenderer.ResolvePodRoleIndex(OrbitalPodKind.Contender, 1, 0, 0, false, CosmeticLoadout.Default) - 1f) < 1e-4f,
            "Cut 28a expected stock rival pod role == 1");
        Check(MathF.Abs(ArenaRenderer.ResolvePodRoleIndex(OrbitalPodKind.Contender, 0, 0, 0, false, probeCosmetics) - 30f) < 1e-4f,
            "Cut 28a expected pod.imperial_gold role == 30");
        var matchPodCosmetics = probeCosmetics with { PodAccentId = CosmeticCatalog.PodMatchLiveryId };
        Check(MathF.Abs(ArenaRenderer.ResolvePodRoleIndex(OrbitalPodKind.Contender, 0, 0, 0, false, matchPodCosmetics) - 21f) < 1e-4f,
            "Cut 28a expected pod.match_livery + valere_brass role == 21");

        // 4. Live Sion SwapChassis / SalvageDrop / Cosmetics Check + Live Sion Screenshot
        string? shotDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT28A_SHOT_DIR");
        if (!string.IsNullOrWhiteSpace(shotDir))
        {
            System.IO.Directory.CreateDirectory(shotDir);
        }

        CosmeticLoadout prevSavedCosmetics = _main.GameSettings.Cosmetics;
        bool prevProc = _main.IsProcessing();
        bool prevHud = _main.Hud.Visible;
        bool prevArena = _main.Arena.Visible;
        Vector3 prevCamPos = _main.Camera.GlobalPosition;
        Basis prevCamBasis = _main.Camera.GlobalBasis;
        float prevCamFov = _main.Camera.Fov;

        _main.SetPhysicsProcess(false);
        try
        {
            _main.Reset(seed: 2801, mapKind: ArenaMapKind.Sion, skipInitialDrop: true, squadSize: 1);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var localSession = _main.Session as LocalArenaSession;
            Check(localSession is not null, "Cut 28a expected LocalArenaSession on Sion");
            if (localSession is not null)
            {
                localSession.ApplyAuthoritativeWeather(WeatherPresets.ClearAlpine);
                _main.Atmosphere.SnapWeather(WeatherPresets.ClearAlpine);
                _main.Arena.SetAtmosphereLighting(_main.Atmosphere.NightFactor, _main.Atmosphere.CurrentVisualWeather);

                // Equip full cosmetics via GameSettings (persist: false) -> propagates to LocalArenaSession
                _main.GameSettings.SetCosmetics(probeCosmetics, persist: false);
                _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f, 1f);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                ContenderState player = localSession.LocalContender;
                Check(Equals(player.Cosmetics, probeCosmetics), "Cut 28a GameSettings.SetCosmetics did not propagate to LocalContender");
                VehicleVisualInstance? playerVisBefore = _main.Arena.GetContenderVisual(player.Id);
                Check(playerVisBefore is not null && MathF.Abs(playerVisBefore.RoleIndex - 21f) < 1e-4f && playerVisBefore.AttachedBoltOnCount == 3,
                    $"Cut 28a live player visual expected role=21 & 3 bolt-ons before swap, got role={playerVisBefore?.RoleIndex} boltOns={playerVisBefore?.AttachedBoltOnCount}");

                // Live chassis swap to Paladin -> cosmetics survive, discarded wreck reverts to SalvageDrop (role=5, 0 bolt-ons)
                string preSwapChassisId = player.Grid.Spec.Id;
                ChassisSpec swapTarget = string.Equals(preSwapChassisId, Catalog.Paladin.Id, StringComparison.Ordinal)
                    ? Catalog.Breaker
                    : Catalog.Paladin;
                int dropsBefore = localSession.ViewState.GroundDrops.Count;
                GroundDrop swapDrop = localSession.ViewState.SpawnChassisDrop(player.X + 0.5f, player.Z + 0.5f, swapTarget, isContested: false);
                bool swapped = localSession.ViewState.TryInteractDropById(player.Id, swapDrop.Id);
                Check(swapped && player.Grid.Spec.Id == swapTarget.Id,
                    $"Cut 28a expected live chassis swap to '{swapTarget.Id}', got swapped={swapped} chassis={player.Grid.Spec.Id}");
                Check(Equals(player.Cosmetics, probeCosmetics), "Cut 28a SwapChassis did not preserve player.Cosmetics");

                // Keep Sion's guaranteed open spawn ground (building-free) and pick an unobstructed front-3/4 camera angle
                float px = player.X;
                float pz = player.Z;
                float py = localSession.ViewState.Terrain.SampleHeight(px, pz) + MatchRules.GetRideHeight(player.Grid.Spec) + 0.05f;
                player.Y = py;
                player.Yaw = 0.52f;
                var qPlayer = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY, player.Yaw);
                player.CurrRotX = qPlayer.X;
                player.CurrRotY = qPlayer.Y;
                player.CurrRotZ = qPlayer.Z;
                player.CurrRotW = qPlayer.W;
                player.SnapPreviousPose();

                _main.Arena.Sync(_main.Session, 1.1f, 1f / 60f, 1f);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                VehicleVisualInstance? playerVisAfter = _main.Arena.GetContenderVisual(player.Id);
                Check(playerVisAfter is not null &&
                      playerVisAfter.ChassisId == swapTarget.Id &&
                      MathF.Abs(playerVisAfter.RoleIndex - 21f) < 1e-4f &&
                      playerVisAfter.AttachedBoltOnCount == 3,
                    $"Cut 28a live player visual after SwapChassis expected '{swapTarget.Id}' role=21 & 3 bolt-ons, got '{playerVisAfter?.ChassisId}' role={playerVisAfter?.RoleIndex} boltOns={playerVisAfter?.AttachedBoltOnCount}");

                // Verify discarded salvaged wreck visual is plain SalvageDrop (role=5, 0 bolt-ons)
                GroundDrop? wreckDrop = null;
                for (int d = dropsBefore; d < localSession.ViewState.GroundDrops.Count; d++)
                {
                    GroundDrop cand = localSession.ViewState.GroundDrops[d];
                    if (!cand.PickedUp && cand.IsSalvagedWreck && cand.Chassis is { } ch && ch.Id == preSwapChassisId)
                    {
                        wreckDrop = cand;
                        break;
                    }
                }
                Check(wreckDrop is not null, "Cut 28a expected salvaged wreck GroundDrop after SwapChassis");
                if (wreckDrop is not null)
                {
                    bool hasWreckVis = _main.Arena.TryGetChassisDropVisual(wreckDrop.Id, out VehicleVisualInstance? wreckVis, out _);
                    Check(hasWreckVis && wreckVis is not null && MathF.Abs(wreckVis.RoleIndex - 5f) < 1e-4f && wreckVis.AttachedBoltOnCount == 0,
                        $"Cut 28a salvaged wreck visual expected role=5 & 0 bolt-ons, got has={hasWreckVis} role={wreckVis?.RoleIndex} boltOns={wreckVis?.AttachedBoltOnCount}");
                }

                // Capture Screenshot #2: Live Sion player mech with custom livery + visible dorsal/shoulder bolt-ons
                if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
                {
                    _main.SetProcess(false);
                    _main.Hud.Visible = false;
                    Vector3 mechCenter = new(px, py + player.Grid.Spec.HalfHeight * 0.20f, pz);
                    Vector3 lookTarget = mechCenter + new Vector3(0f, 1.3f, 0f);
                    // Choose a clear unobstructed camera azimuth around the open spawn
                    Vector3 bestCamPos = lookTarget + new Vector3(13.5f, 6.2f, 14.5f);
                    for (int a = 0; a < 8; a++)
                    {
                        float az = player.Yaw + 0.55f + a * (MathF.Tau / 8f);
                        Vector3 candOffset = new(MathF.Sin(az) * 19.5f, 6.4f, MathF.Cos(az) * 19.5f);
                        var ray = localSession.CastStaticWorldRayClosest(
                            new System.Numerics.Vector3(lookTarget.X, lookTarget.Y, lookTarget.Z),
                            new System.Numerics.Vector3(candOffset.X, candOffset.Y, candOffset.Z));
                        if (!ray.Hit)
                        {
                            bestCamPos = lookTarget + candOffset;
                            // Turn mech slightly toward the unobstructed camera for heroic 3/4 view
                            player.Yaw = az - 0.55f;
                            var qFace = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY, player.Yaw);
                            player.CurrRotX = qFace.X;
                            player.CurrRotY = qFace.Y;
                            player.CurrRotZ = qFace.Z;
                            player.CurrRotW = qFace.W;
                            player.SnapPreviousPose();
                            break;
                        }
                    }
                    Vector3 camPos = bestCamPos;
                    _main.Camera.Fov = 46f;
                    _main.Camera.GlobalPosition = camPos;
                    _main.Camera.LookAt(lookTarget, Vector3.Up);
                    _main.Terrain.UpdateTileLod(camPos);
                    _main.Terrain.Sync(localSession.ViewState.Terrain, localSession.ViewState.SionMap);
                    _main.WorldCity.Sync(localSession.ViewState, camPos);
                    _main.Streets.Sync(localSession.ViewState, _main.Terrain, camPos);
                    _main.Props.Sync(localSession.ViewState, camPos);

                    for (int f = 0; f < 6; f++)
                    {
                        _main.Arena.Sync(_main.Session, 1.2f + f * (1f / 60f), 1f / 60f, 1f);
                        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    }

                    var liveImg = GetViewport().GetTexture()?.GetImage();
                    if (liveImg is not null)
                    {
                        string livePath = System.IO.Path.Combine(shotDir, "cosmetics_live_sion.png");
                        var err = liveImg.SavePng(livePath);
                        GD.Print($"SMOKE INFO: Saved Cut 28a live Sion cosmetics screenshot {livePath} ({liveImg.GetWidth()}x{liveImg.GetHeight()}, err={err})");
                    }
                }
            }

            // 5. MainMenu CUSTOMIZE RIG Drawer + Mutual Exclusivity + 3D Turntable + Hangar Screenshot
            _main.SetProcess(false);
            _main.Arena.Visible = false;
            _main.Hud.Visible = false;
            _main.Hud.SetMatchHudActive(false);

            var hangarCosmetics = new CosmeticLoadout
            {
                LiveryId = "livery.obsidian_crimson",
                DorsalBoltOnId = "bolton.imperial_halo",
                ShoulderBoltOnId = "bolton.pauldron_vanes",
                PodAccentId = "pod.imperial_gold"
            };
            _main.GameSettings.SetCosmetics(hangarCosmetics, persist: false);
            _main.MainMenuOverlay.SetCosmetics(hangarCosmetics);
            _main.MainMenuOverlay.SetOverlayKind(MainMenu.OverlayKind.MainMenu);

            // Verify mutual exclusivity between mm_host_panel and mm_customize_panel
            _main.MainMenuOverlay.SetHostPanelOpen(true);
            Check(_main.MainMenuOverlay.IsHostPanelOpen && !_main.MainMenuOverlay.IsCustomizePanelOpen,
                "Cut 28a expected SetHostPanelOpen(true) to close customize panel");
            _main.MainMenuOverlay.SetCustomizePanelOpen(true);
            Check(_main.MainMenuOverlay.IsCustomizePanelOpen && !_main.MainMenuOverlay.IsHostPanelOpen,
                "Cut 28a expected SetCustomizePanelOpen(true) to close host panel");

            // Exercise chassis & loadout switching in preview rig
            _main.MainMenuOverlay.SetPreviewChassis(Catalog.Breaker.Id);
            _main.CosmeticPreview.UpdatePreview(_main.Camera, 1f / 60f, _main.MainMenuOverlay.PreviewChassisId, hangarCosmetics);
            Check(_main.CosmeticPreview.ActiveChassisId == Catalog.Breaker.Id && _main.CosmeticPreview.PartPool.TotalSubmittedInstances > 0,
                $"Cut 28a preview rig failed to switch to breaker (active={_main.CosmeticPreview.ActiveChassisId}, submitted={_main.CosmeticPreview.PartPool.TotalSubmittedInstances})");

            _main.MainMenuOverlay.SetPreviewChassis(Catalog.Paladin.Id);
            _main.CosmeticPreview.SetTurntableYaw(0.55f);

            // Position camera cleanly over Sion backdrop for crisp MainMenu hangar framing
            if (localSession is not null)
            {
                Vector3 menuCamPos = new(320f, localSession.ViewState.Terrain.SampleHeight(320f, 260f) + 125f, 260f);
                _main.Camera.Fov = 58f;
                _main.Camera.GlobalPosition = menuCamPos;
                _main.Camera.LookAt(new Vector3(0f, localSession.ViewState.Terrain.SampleHeight(0f, 0f) + 45f, 0f), Vector3.Up);
                _main.Terrain.UpdateTileLod(menuCamPos);
                _main.Terrain.Sync(localSession.ViewState.Terrain, localSession.ViewState.SionMap);
                _main.WorldCity.Sync(localSession.ViewState, menuCamPos);
                _main.Streets.Sync(localSession.ViewState, _main.Terrain, menuCamPos);
                _main.Props.Sync(localSession.ViewState, menuCamPos);
            }

            for (int f = 0; f < 6; f++)
            {
                _main.CosmeticPreview.UpdatePreview(_main.Camera, 1f / 60f, _main.MainMenuOverlay.PreviewChassisId, hangarCosmetics);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            Check(_main.ThingUi.LastFrameDiagnosticsCount == 0,
                $"Cut 28a MainMenu CUSTOMIZE RIG expected 0 ThingUi diagnostics, got {_main.ThingUi.LastFrameDiagnosticsCount}");
            Check(_main.CosmeticPreview.Visible && _main.CosmeticPreview.PartPool.TotalSubmittedInstances > 0,
                $"Cut 28a CosmeticPreviewRig expected visible & submitted > 0, got visible={_main.CosmeticPreview.Visible} submitted={_main.CosmeticPreview.PartPool.TotalSubmittedInstances}");

            // Capture Screenshot #1: MainMenu CUSTOMIZE RIG drawer + rotating 3D mech turntable + drop pod
            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                var hangarImg = GetViewport().GetTexture()?.GetImage();
                if (hangarImg is not null)
                {
                    string hangarPath = System.IO.Path.Combine(shotDir, "cosmetics_hangar_preview.png");
                    var err = hangarImg.SavePng(hangarPath);
                    GD.Print($"SMOKE INFO: Saved Cut 28a hangar preview screenshot {hangarPath} ({hangarImg.GetWidth()}x{hangarImg.GetHeight()}, submitted={_main.CosmeticPreview.PartPool.TotalSubmittedInstances}, err={err})");
                }
            }

            // Cut 28b polish check: Escape closes mm_customize_panel on MainMenu and leaving MainMenu resets IsCustomizePanelOpen
            var prevScreenMode = _main.ScreenMode;
            _main.SetScreenMode(ClientScreenMode.MainMenu);
            _main.MainMenuOverlay.SetCustomizePanelOpen(true);
            Check(_main.MainMenuOverlay.IsCustomizePanelOpen, "Cut 28b expected IsCustomizePanelOpen == true before Escape");
            _main._UnhandledInput(new InputEventKey { Keycode = Key.Escape, Pressed = true, Echo = false });
            Check(!_main.MainMenuOverlay.IsCustomizePanelOpen, "Cut 28b expected Escape to close mm_customize_panel on MainMenu");

            _main.MainMenuOverlay.SetCustomizePanelOpen(true);
            Check(_main.MainMenuOverlay.IsCustomizePanelOpen, "Cut 28b expected IsCustomizePanelOpen == true before leaving MainMenu");
            _main.SetScreenMode(prevScreenMode);
            Check(!_main.MainMenuOverlay.IsCustomizePanelOpen, "Cut 28b expected leaving MainMenu to reset IsCustomizePanelOpen == false");

            // Close drawer and verify preview rig deactivates to 0 submitted instances
            _main.MainMenuOverlay.SetCustomizePanelOpen(false);
            _main.CosmeticPreview.Deactivate();
            Check(!_main.CosmeticPreview.Visible && _main.CosmeticPreview.PartPool.TotalSubmittedInstances == 0,
                $"Cut 28a expected CosmeticPreviewRig to clear on close, got visible={_main.CosmeticPreview.Visible} submitted={_main.CosmeticPreview.PartPool.TotalSubmittedInstances}");

            GD.Print($"SMOKE INFO: Cut 28a cosmetics verified (chassis={checkedChassisCount}, customLutRows={customRowsChecked}, boltOnMeshes={boltOnMeshesChecked}, minWeaponDist={globalMinWeaponDist:F3}m, thingDiag={_main.ThingUi.LastFrameDiagnosticsCount})");
        }
        finally
        {
            _main.CosmeticPreview.Deactivate();
            _main.MainMenuOverlay.SetCustomizePanelOpen(false);
            _main.MainMenuOverlay.SetOverlayKind(MainMenu.OverlayKind.Hidden);
            _main.GameSettings.SetCosmetics(prevSavedCosmetics, persist: false);
            _main.Camera.Fov = prevCamFov;
            _main.Camera.GlobalPosition = prevCamPos;
            _main.Camera.GlobalBasis = prevCamBasis;
            _main.Arena.Visible = prevArena;
            _main.Hud.Visible = prevHud;
            _main.Hud.SetMatchHudActive(prevHud);
            _main.SetProcess(prevProc);
            _main.SetPhysicsProcess(true);
        }
    }

    private async Task VerifyCut30DragDropAndJettisonAsync(bool isHeadless)
    {
        bool prevPhysics = _main.IsPhysicsProcessing();
        var prevMouseMode = Input.MouseMode;
        try
        {
            _main.Reset(730, ArenaMapKind.Desert, skipInitialDrop: true);
            Check(_main.Failure is null, $"Cut 30 reset failed: {_main.Failure}");
            if (_main.Failure is not null)
            {
                return;
            }

            _main.SetPhysicsProcess(false);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var state = _main.Session.ViewState;
            var player = _main.Session.LocalContender;
            var grid = player.Grid;
            grid.SwapChassis(Catalog.Paladin);
            grid.Mounted.Clear();
            Check(grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"), "Cut 30 expected sh_l mount");
            Check(grid.TryMount(Catalog.GildedLance, "hp.weapon.arm_l"), "Cut 30 expected arm_l mount");
            Check(grid.TryMount(Catalog.NobleCore, "hp.engine.chest"), "Cut 30 expected engine mount");
            Check(grid.TryMount(Catalog.GoldRadiator, "hp.radiator.back_l"), "Cut 30 expected rad mount");
            Check(grid.TryMount(Catalog.WeldedPlate, "hp.armor.legs"), "Cut 30 expected armor mount");

            grid.Cargo.Clear();
            Check(grid.TryAddCargo(Catalog.TouringPlasma), "Cut 30 expected TouringPlasma cargo #0");
            Check(grid.TryAddCargo(Catalog.WeldedPlate), "Cut 30 expected WeldedPlate cargo #1");
            Check(grid.TryAddCargo(Catalog.GoldRadiator), "Cut 30 expected GoldRadiator cargo #2");

            _main.Hud.Visible = true;
            _main.Hud.SetMatchHudActive(true);
            _main.Hud.SimulateCellHover(null, null);
            if (!_main.Hud.GarageExpanded)
            {
                _main.Hud.ToggleGarage();
            }
            Input.MouseMode = Input.MouseModeEnum.Visible;

            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            // Steady-state Sync x16 == 0 B managed GC allocs
            long steadyBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long steadyDelta = GC.GetAllocatedBytesForCurrentThread() - steadyBefore;
            GD.Print($"SMOKE INFO: Cut 30 steady-state Hud.Sync x16 managed allocs={steadyDelta} B");
            Check(steadyDelta == 0, $"Cut 30 expected 0 B steady-state Hud.Sync x16, got {steadyDelta} B");

            // 1. Drag cargo #0 (Autocannon) >= 6px onto compatible hp.weapon.sh_r -> BOLT TO SLOT + 0 B GC during drag -> bolt
            Rect2 cargo0Rect = _main.Hud.GetCargoRowRectForTest(0);
            Vector2 cargo0Start = cargo0Rect.Position + cargo0Rect.Size * 0.5f;
            Vector2 shRCenter = _main.Hud.GetHardpointScreenCenterForTest("hp.weapon.sh_r");
            Vector2 engineCenter = _main.Hud.GetHardpointScreenCenterForTest("hp.engine.chest");
            Vector2 outsidePos = new(_main.Hud.BottomLeftPanelRect.End.X + 140f, _main.Hud.BottomLeftPanelRect.Position.Y - 90f);

            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = cargo0Start });
            _main.Hud._Input(new InputEventMouseMotion { Position = cargo0Start + new Vector2(12f, 0f) });
            _main.Hud._Input(new InputEventMouseMotion { Position = shRCenter });
            _main.Hud.Sync(_main.Session);
            _main.Hud.Sync(_main.Session);

            Check(_main.Hud.IsDraggingModule, "Cut 30 expected IsDraggingModule == true during cargo drag");
            Check(_main.Hud.LastDragActionCue == "BOLT TO SLOT", $"Cut 30 expected cue 'BOLT TO SLOT', got '{_main.Hud.LastDragActionCue}'");

            long dragBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                _main.Hud.Sync(_main.Session);
            }
            long dragDelta = GC.GetAllocatedBytesForCurrentThread() - dragBefore;
            GD.Print($"SMOKE INFO: Cut 30 active-drag Hud.Sync x16 managed allocs={dragDelta} B");
            Check(dragDelta == 0, $"Cut 30 expected 0 B active-drag Hud.Sync x16, got {dragDelta} B");

            // Check incompatible cue over engine slot
            _main.Hud._Input(new InputEventMouseMotion { Position = engineCenter });
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.LastDragActionCue == "INCOMPATIBLE", $"Cut 30 expected cue 'INCOMPATIBLE', got '{_main.Hud.LastDragActionCue}'");

            // Drop back onto sh_r -> bolts TouringPlasma into hp.weapon.sh_r
            _main.Hud._Input(new InputEventMouseMotion { Position = shRCenter });
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = shRCenter });
            _main.Hud.Sync(_main.Session);
            Check(!_main.Hud.IsDraggingModule, "Cut 30 expected drag cleared after LMB drop");
            Check(grid.GetMountedOn("hp.weapon.sh_r")?.Spec.Id == Catalog.TouringPlasma.Id,
                $"Cut 30 expected TouringPlasma bolted onto hp.weapon.sh_r, got {grid.GetMountedOn("hp.weapon.sh_r")?.Spec.Id}");
            Check(grid.Cargo.Count == 2, $"Cut 30 expected 2 cargo items remaining, got {grid.Cargo.Count}");

            // 2. Drag cargo #0 (WeldedPlate) onto incompatible hp.weapon.sh_r -> release -> no bolt, no drop
            int dropsBefore = state.GroundDrops.Count;
            Vector2 c0Pos = _main.Hud.GetCargoRowRectForTest(0).Position + _main.Hud.GetCargoRowRectForTest(0).Size * 0.5f;
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = c0Pos });
            _main.Hud._Input(new InputEventMouseMotion { Position = shRCenter });
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.LastDragActionCue == "INCOMPATIBLE", $"Cut 30 expected INCOMPATIBLE cue for armor over weapon, got '{_main.Hud.LastDragActionCue}'");
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = shRCenter });
            _main.Hud.Sync(_main.Session);
            Check(grid.Cargo.Count == 2 && state.GroundDrops.Count == dropsBefore, "Cut 30 incompatible drop must not consume cargo or spawn drop");

            // 3. Drag cargo #0 (WeldedPlate) outside bottom-left panel -> DROP TO JETTISON -> spawns GroundDrop
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = c0Pos });
            _main.Hud._Input(new InputEventMouseMotion { Position = outsidePos });
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.LastDragActionCue == "DROP TO JETTISON", $"Cut 30 expected DROP TO JETTISON cue, got '{_main.Hud.LastDragActionCue}'");
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = outsidePos });
            _main.Hud.Sync(_main.Session);
            Check(grid.Cargo.Count == 1 && state.GroundDrops.Count == dropsBefore + 1,
                $"Cut 30 drag-jettison cargo expected 1 cargo and +1 drop (cargo={grid.Cargo.Count}, drops={state.GroundDrops.Count})");

            // 4. Right-click cargo #0 (GoldRadiator) -> jettisons immediately & suppresses fire until RMB release
            Vector2 rmbCargoPos = _main.Hud.GetCargoRowRectForTest(0).Position + _main.Hud.GetCargoRowRectForTest(0).Size * 0.5f;
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true, Position = rmbCargoPos });
            Check(_main.Hud.ShouldSuppressWorldFire, "Cut 30 RMB cargo jettison must suppress world FireGroup2 until RMB release");
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = false, Position = rmbCargoPos });
            Check(!_main.Hud.ShouldSuppressWorldFire, "Cut 30 RMB release after cargo jettison must clear fire suppression");
            _main.Hud.Sync(_main.Session);
            Check(grid.Cargo.Count == 0 && state.GroundDrops.Count == dropsBefore + 2,
                $"Cut 30 RMB cargo jettison expected 0 cargo and +2 drops (cargo={grid.Cargo.Count}, drops={state.GroundDrops.Count})");

            // 5. Drag mounted weapon (hp.weapon.sh_r) outside panel -> jettisons & reduces WeaponGroupRowCount
            int wgRowsBefore = _main.Hud.WeaponGroupRowCount;
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = shRCenter });
            _main.Hud._Input(new InputEventMouseMotion { Position = outsidePos });
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.LastDragActionCue == "DROP TO JETTISON", $"Cut 30 mounted weapon drag expected DROP TO JETTISON, got '{_main.Hud.LastDragActionCue}'");
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = outsidePos });
            _main.Hud.Sync(_main.Session);
            Check(grid.GetMountedOn("hp.weapon.sh_r") is null, "Cut 30 expected hp.weapon.sh_r unmounted after drag-jettison");
            Check(state.GroundDrops.Count == dropsBefore + 3, "Cut 30 expected GroundDrop spawned for jettisoned weapon");
            Check(_main.Hud.WeaponGroupRowCount == wgRowsBefore - 1,
                $"Cut 30 expected WeaponGroupRowCount {wgRowsBefore - 1}, got {_main.Hud.WeaponGroupRowCount}");

            // 6. Drag sole engine -> LAST ENGINE LOCKED -> release refused
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = engineCenter });
            _main.Hud._Input(new InputEventMouseMotion { Position = outsidePos });
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.LastDragActionCue == "LAST ENGINE LOCKED", $"Cut 30 sole engine drag expected LAST ENGINE LOCKED, got '{_main.Hud.LastDragActionCue}'");
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = outsidePos });
            _main.Hud.Sync(_main.Session);
            Check(grid.GetMountedOn("hp.engine.chest") is not null && state.GroundDrops.Count == dropsBefore + 3,
                "Cut 30 sole engine drag-jettison must be strictly refused");

            // 7. Escape and RMB cancellation during drag + click-to-select + [FIT] regression
            Check(grid.TryAddCargo(Catalog.TouringPlasma), "Cut 30 expected TouringPlasma re-added to cargo");
            _main.Hud.Sync(_main.Session);
            Vector2 reCargoPos = _main.Hud.GetCargoRowRectForTest(0).Position + _main.Hud.GetCargoRowRectForTest(0).Size * 0.5f;

            // Escape cancel keeps GarageExpanded == true and cancels drag
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = reCargoPos });
            _main.Hud._Input(new InputEventMouseMotion { Position = outsidePos });
            _main.Hud.Sync(_main.Session);
            Check(_main.Hud.IsDraggingModule, "Cut 30 expected active drag before Escape");
            _main.Hud._Input(new InputEventKey { Keycode = Key.Escape, Pressed = true, Echo = false });
            _main.Hud.Sync(_main.Session);
            Check(!_main.Hud.IsDraggingModule && _main.Hud.GarageExpanded && grid.Cargo.Count == 1,
                "Cut 30 Escape must cancel drag without closing Garage or mutating cargo");

            // RMB cancel during drag cancels cleanly without jettison or firing
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = reCargoPos });
            _main.Hud._Input(new InputEventMouseMotion { Position = outsidePos });
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true, Position = outsidePos });
            Check(_main.Hud.ShouldSuppressWorldFire, "Cut 30 RMB drag-cancel must suppress world FireGroup2 until RMB release");
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = false, Position = outsidePos });
            Check(!_main.Hud.ShouldSuppressWorldFire, "Cut 30 RMB release must clear world fire suppression");
            _main.Hud.Sync(_main.Session);
            Check(!_main.Hud.IsDraggingModule && grid.Cargo.Count == 1 && state.GroundDrops.Count == dropsBefore + 3,
                "Cut 30 RMB cancel must preserve cargo and spawn 0 drops");

            // Focus loss + ToggleGarage cancel any active drag & fire suppression cleanly
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = reCargoPos });
            _main.Hud._Input(new InputEventMouseMotion { Position = outsidePos });
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true, Position = outsidePos });
            Check(_main.Hud.ShouldSuppressWorldFire, "Cut 30 expected fire suppression before focus-out");
            _main._Notification((int)Node.NotificationApplicationFocusOut);
            Check(!_main.Hud.IsDraggingModule && !_main.Hud.ShouldSuppressWorldFire,
                "Cut 30 focus-out must clear drag and world fire suppression");

            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = reCargoPos });
            _main.Hud._Input(new InputEventMouseMotion { Position = outsidePos });
            Check(_main.Hud.IsDraggingModule, "Cut 30 expected active drag before ToggleGarage");
            _main.Hud.ToggleGarage();
            Check(!_main.Hud.IsDraggingModule, "Cut 30 ToggleGarage must cancel active drag");
            _main.Hud.ToggleGarage();
            _main.Hud.Sync(_main.Session);

            // Click-to-select cargo (< 6px) + click hardpoint bolts cleanly
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = reCargoPos });
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = reCargoPos });
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = shRCenter });
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = shRCenter });
            _main.Hud.Sync(_main.Session);
            Check(grid.GetMountedOn("hp.weapon.sh_r")?.Spec.Id == Catalog.TouringPlasma.Id && grid.Cargo.Count == 0,
                "Cut 30 click-to-select + click-hardpoint regression failed");

            // [FIT] button still fits cleanly onto an empty compatible hardpoint
            Check(_main.Session.RequestJettisonMounted("hp.weapon.sh_l"), "Cut 30 expected sh_l jettison before [FIT] check");
            Check(grid.TryAddCargo(Catalog.TouringPlasma), "Cut 30 expected TouringPlasma for [FIT] check");
            _main.Hud.Sync(_main.Session);
            Rect2 rowForFit = _main.Hud.GetCargoRowRectForTest(0);
            Vector2 fitCenter = new(rowForFit.End.X + 3f + 16f, rowForFit.Position.Y + rowForFit.Size.Y * 0.5f);
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = fitCenter });
            _main.Hud._Input(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = fitCenter });
            _main.Hud.Sync(_main.Session);
            Check(grid.Cargo.Count == 0, $"Cut 30 [FIT] regression failed (cargoCount={grid.Cargo.Count})");

            if (!isHeadless)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                Check(_main.Hud.HbCanvas!.LastDrawCallCount == 1,
                    $"Cut 30 expected HbCanvas.LastDrawCallCount == 1, got {_main.Hud.HbCanvas.LastDrawCallCount}");
            }
        }
        finally
        {
            Input.MouseMode = prevMouseMode;
            if (_main.Hud.GarageExpanded)
            {
                _main.Hud.ToggleGarage();
            }
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private async Task VerifyCut37h2RedropAndResetAsync()
    {
        bool prevPhysics = _main.IsPhysicsProcessing();
        _main.SetPhysicsProcess(false);
        try
        {
            // 1. Rank 6: Wave-1 redrop Ironclad (larger hull) -> StarterBuggy (3x4 Jackal) must evict stale visual before hidden SyncDamageAndHeat
            _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var local = _main.Session.LocalContender;
            local.Grid = new ChassisGrid(Catalog.Ironclad);
            local.Lifecycle = ContenderLifecycle.Active;
            _main.Arena.Sync(_main.Session, _main.ElapsedSeconds, 1f / 60f, 1f);

            var starterBuggy = Catalog.CreateStarterBuggy();
            local.ResetForRedrop(starterBuggy, local.X, local.Y + 240f, local.Z, local.Yaw);
            Check(local.Lifecycle == ContenderLifecycle.Deploying && !local.IsGroundedActive && local.Grid.Spec.Id == starterBuggy.Spec.Id,
                $"Cut37h2: expected Deploying StarterBuggy after ResetForRedrop, got {local.Lifecycle}/{local.Grid.Spec.Id}");
            _main.Arena.Sync(_main.Session, _main.ElapsedSeconds, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            local.Lifecycle = ContenderLifecycle.Active;
            local.Y = _main.Session.ViewState.Terrain.SampleHeight(local.X, local.Z) + local.Grid.Spec.HalfHeight;
            _main.Arena.Sync(_main.Session, _main.ElapsedSeconds, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            // 2. Rank 5: Async SkyVisibility dirty bake + Sion -> Desert -> Sion reset produces 0 invalid RID frees
            var sionState = _main.Session.ViewState;
            var sionCity = sionState.SionCity!;
            var skyVis = _main.Atmosphere.SkyVisibility;
            long dirtyBefore = skyVis.DirtyBakeCount;
            var targetBldg = sionCity.Catalog.Buildings.First(b =>
                b.MicroZone == CgaMicroZone.Suburban &&
                !b.Name.StartsWith("SBB Catenary", StringComparison.OrdinalIgnoreCase) &&
                b.ZoneCount > 0);
            ulong allMask = targetBldg.ZoneCount >= 64 ? ulong.MaxValue : ((1UL << targetBldg.ZoneCount) - 1UL);
            sionCity.ApplyFractureState(targetBldg.BuildingId, allMask, allMask);

            bool hasRd = RenderingServer.GetRenderingDevice() is not null;
            for (int f = 0; f < 40; f++)
            {
                _main.Atmosphere.SyncSkyVisibility(sionState);
                if (!hasRd && skyVis.Grid.LastColVersion == sionCity.ColVersion && skyVis.Grid.QueuedDirtyTileCount == 0)
                {
                    break;
                }
                if (hasRd && skyVis.DirtyBakeCount > dirtyBefore)
                {
                    break;
                }
                System.Threading.Thread.Sleep(5);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            if (hasRd)
            {
                Check(skyVis.DirtyBakeCount > dirtyBefore,
                    $"Cut37h2: expected async SkyVisibility dirty bake to complete on Sion collapse (before={dirtyBefore}, after={skyVis.DirtyBakeCount})");
            }
            long dirtyDelta = skyVis.DirtyBakeCount - dirtyBefore;

            _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(_main.Failure is null, $"Cut37h2: Sion->Desert reset failed: {_main.Failure}");

            _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(_main.Failure is null, $"Cut37h2: Desert->Sion reset failed: {_main.Failure}");
            GD.Print($"SMOKE INFO: Cut 37h2 verified (dirtyBakes={dirtyDelta}, failure={_main.Failure ?? "none"})");
        }
        finally
        {
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private async Task VerifyCut64bCuratedPropDestructionAsync(bool isHeadless)
    {
        bool prevProc = _main.IsProcessing();
        bool prevPhysics = _main.IsPhysicsProcessing();
        bool prevHud = _main.Hud.Visible;
        Vector3 prevCamPos = _main.Camera.GlobalPosition;
        Basis prevCamBasis = _main.Camera.GlobalBasis;
        _main.SetProcess(false);
        _main.SetPhysicsProcess(false);
        _main.Hud.Visible = false;

        try
        {
            if (_main.MapKind != ArenaMapKind.Sion)
            {
                _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
            }

            if (_main.Session is not LocalArenaSession localSession ||
                localSession.ViewState.SionCuratedProps is not { } propsState ||
                propsState.Catalog.Count == 0)
            {
                Check(false, "Cut64b: expected active LocalArenaSession on Sion with SionCuratedProps catalog.");
                return;
            }

            var sionState = localSession.ViewState;
            var terrain = sionState.Terrain;
            var catalog = propsState.Catalog;
            Check(catalog.Count == 2201, $"Cut64b: expected 2201 curated props in catalog, got {catalog.Count}");

            // Find an open parked vehicle (prefer explosive van/truck) with an unobstructed camera vantage.
            SionCuratedPropPlacement targetCar = default;
            Vector3 shotCamPos = Vector3.Zero;
            Vector3 shotLookPt = Vector3.Zero;
            bool foundTarget = false;

            for (int pass = 0; pass < 2 && !foundTarget; pass++)
            {
                bool preferExplosive = pass == 0;
                for (int i = 0; i < catalog.Count && !foundTarget; i++)
                {
                    var p = catalog.Props[i];
                    if (p.Material != CuratedPropMaterial.Vehicle)
                    {
                        continue;
                    }
                    if (preferExplosive && !p.IsExplosive)
                    {
                        continue;
                    }

                    for (int a = 0; a < 8; a++)
                    {
                        float ang = a * (MathF.PI * 0.25f);
                        float cx = p.X + MathF.Sin(ang) * 13.5f;
                        float cz = p.Z + MathF.Cos(ang) * 13.5f;
                        float mx = p.X + MathF.Sin(ang) * 6.5f;
                        float mz = p.Z + MathF.Cos(ang) * 6.5f;
                        if (!sionState.IsSolidBuildingAtXz(cx, cz, 2.2f) &&
                            !sionState.IsSolidBuildingAtXz(mx, mz, 1.5f))
                        {
                            targetCar = p;
                            float camGround = terrain.SampleHeight(cx, cz);
                            shotCamPos = new Vector3(cx, MathF.Max(camGround, p.GroundY) + 3.8f, cz);
                            shotLookPt = new Vector3(p.X, p.GroundY + 1.1f, p.Z);
                            foundTarget = true;
                            break;
                        }
                    }
                }
            }

            Check(foundTarget, "Cut64b: expected to locate an unobstructed parked vehicle for curated prop verification.");
            if (!foundTarget)
            {
                return;
            }

            // Position the player Paladin off to the side facing the target vehicle for visual scale.
            var player = sionState.Contenders[0];
            float mechX = targetCar.X - (shotCamPos.X - targetCar.X) * 0.45f + (shotCamPos.Z - targetCar.Z) * 0.35f;
            float mechZ = targetCar.Z - (shotCamPos.Z - targetCar.Z) * 0.45f - (shotCamPos.X - targetCar.X) * 0.35f;
            if (!sionState.IsSolidBuildingAtXz(mechX, mechZ, 2.2f))
            {
                float mechYaw = MathF.Atan2(targetCar.X - mechX, targetCar.Z - mechZ);
                localSession.Inner.SetContenderPose(player.Id, mechX, mechZ, mechYaw);
            }

            _main.Camera.GlobalPosition = shotCamPos;
            _main.Camera.LookAt(shotLookPt, Vector3.Up);
            _main.Terrain.UpdateTileLod(shotCamPos);
            _main.Terrain.Sync(terrain, sionState.SionMap);
            _main.WorldCity.SetDemContext(_main.Terrain.SionDemTex, _main.Terrain.SionDemMinY, _main.Terrain.SionDemScaleSpan, _main.Terrain.SionDemGridRes, _main.Terrain.MapSizeMeters);
            _main.WorldCity.FlushPendingTilesSync(sionState, shotCamPos);
            _main.Streets.FlushVisibleTilesSync(sionState, _main.Terrain, shotCamPos);
            _main.Foliage.Sync(sionState, shotCamPos);
            _main.Props.Sync(sionState, shotCamPos);
            _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            Check(_main.Props.CuratedPropCount == 2201,
                $"Cut64b: expected SionCuratedPropsRenderer.TotalPropCount == 2201, got {_main.Props.CuratedPropCount}");
            Check(_main.Props.CuratedVisiblePropCount > 0,
                $"Cut64b: expected > 0 visible curated props near Sion street, got {_main.Props.CuratedVisiblePropCount}");
            Check(_main.Props.CuratedDestroyedPropCount == 0,
                $"Cut64b: expected 0 destroyed curated props initially, got {_main.Props.CuratedDestroyedPropCount}");

            string? shotDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT64B_SHOT_DIR");
            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                System.IO.Directory.CreateDirectory(shotDir);
                var beforeImg = GetViewport().GetTexture()?.GetImage();
                if (beforeImg is not null)
                {
                    string p = System.IO.Path.Combine(shotDir, "cut64b_01_before_intact.png");
                    var err = beforeImg.SavePng(p);
                    GD.Print($"SMOKE INFO: Saved {p} ({beforeImg.GetWidth()}x{beforeImg.GetHeight()}, err={err})");
                }
            }

            // 1. Sub-lethal hit -> IsCrackOnly feedback without hiding prop or rebuilding batches
            _main.Audio.ResetStatsForTest();
            _main.Audio.UpdateFrame(_main.Session, Array.Empty<ISimEvent>(), Array.Empty<FootstepPulse>(), shotCamPos, 1f / 60f, 1f);
            _main.Arena.Debris.ClearAll();

            int rebuildsBefore = _main.Props.CuratedRebuildBatchesCount;
            var stepEvents = new List<ISimEvent>(16);
            ulong tileStableId = Box3DPhysicsTileSync.CuratedPropTileStableIdBase + (ulong)targetCar.TileIndex;
            var carCenter = new System.Numerics.Vector3(targetCar.X, targetCar.GroundY + 0.8f, targetCar.Z);

            ((IOrdnanceTargetSink)localSession.Inner).ApplyCuratedPropImpact(tileStableId, carCenter, 1.5f, 25f);
            localSession.Inner.DrainStepEvents(stepEvents);
            Check(stepEvents.OfType<CuratedPropStateEvent>().Any(e => e.PropId == targetCar.PropId && e.IsCrackOnly),
                "Cut64b: expected sub-lethal hit on Vehicle to emit IsCrackOnly CuratedPropStateEvent.");

            _main.Arena.ConsumeEvents(_main.Session, stepEvents, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            Check(propsState.GetState(targetCar.PropId) == CuratedPropState.Intact,
                "Cut64b: expected prop to stay Intact on IsCrackOnly.");
            Check(_main.Props.CuratedDestroyedPropCount == 0,
                "Cut64b: expected IsCrackOnly NOT to hide prop.");
            Check(_main.Props.CuratedRebuildBatchesCount == rebuildsBefore,
                $"Cut64b: expected 0 RebuildBatches calls on crack hit (before={rebuildsBefore}, after={_main.Props.CuratedRebuildBatchesCount})");
            Check(_main.Arena.Debris.ActiveCount > 0,
                $"Cut64b: expected chip debris > 0 on IsCrackOnly, got {_main.Arena.Debris.ActiveCount}");

            // 2. Lethal shatter -> O(1) instant disappear + debris + explosive fireball/sparks + audio
            stepEvents.Clear();
            ((IOrdnanceTargetSink)localSession.Inner).ApplyCuratedPropImpact(tileStableId, carCenter, 2.0f, 120f);
            localSession.Inner.DrainStepEvents(stepEvents);
            Check(propsState.GetState(targetCar.PropId) == CuratedPropState.Destroyed,
                $"Cut64b: expected targetCar {targetCar.PropId} ({targetCar.Asset}) to transition to Destroyed.");

            long tShatter0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _main.Arena.ConsumeEvents(_main.Session, stepEvents, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            double shatterConsumeMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tShatter0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            Check(_main.Props.CuratedRebuildBatchesCount == rebuildsBefore,
                $"Cut64b: expected O(1) shatter with 0 RebuildBatches calls (before={rebuildsBefore}, after={_main.Props.CuratedRebuildBatchesCount})");
            Check(_main.Props.CuratedDestroyedPropCount >= 1,
                $"Cut64b: expected CuratedDestroyedPropCount >= 1 after shatter, got {_main.Props.CuratedDestroyedPropCount}");
            Check(_main.Arena.Debris.ActiveCount >= 6,
                $"Cut64b: expected >= 6 flying debris chunks after Vehicle shatter, got {_main.Arena.Debris.ActiveCount}");
            Check(_main.Audio.Total3DPlaysRequested >= 1,
                $"Cut64b: expected >= 1 3D shatter audio plays, got {_main.Audio.Total3DPlaysRequested}");
            Check(shatterConsumeMs < 10.0,
                $"Cut64b: expected single-prop ConsumeEvents < 10 ms, got {shatterConsumeMs:F3} ms");

            for (int f = 0; f < 4; f++)
            {
                _main.Arena.Sync(_main.Session, 1.05f + f * (1f / 60f), 1f / 60f, 1f);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                var shatterImg = GetViewport().GetTexture()?.GetImage();
                if (shatterImg is not null)
                {
                    string p = System.IO.Path.Combine(shotDir, "cut64b_02_mid_shatter.png");
                    var err = shatterImg.SavePng(p);
                    GD.Print($"SMOKE INFO: Saved {p} ({shatterImg.GetWidth()}x{shatterImg.GetHeight()}, shatterMs={shatterConsumeMs:F3}, debris={_main.Arena.Debris.ActiveCount}, err={err})");
                }
            }

            // 3. Walk away 500m & return -> destroyed prop remains hidden across frustum/distance recull
            Vector3 farPos = shotCamPos + new Vector3(500f, 0f, 0f);
            _main.Props.Sync(sionState, farPos);
            _main.Props.Sync(sionState, shotCamPos);
            Check(propsState.GetState(targetCar.PropId) == CuratedPropState.Destroyed,
                "Cut64b: expected Destroyed prop state to persist after culling walk-away/return.");
            Check(_main.Props.CuratedDestroyedPropCount >= 1,
                $"Cut64b: expected CuratedDestroyedPropCount >= 1 after culling round-trip, got {_main.Props.CuratedDestroyedPropCount}");

            // 4. /repair -> restores destroyed prop back to Intact cleanly
            localSession.Inner.RepairArenaScars();
            _main.Arena.ConsumeEvents(_main.Session, new ISimEvent[] { new ArenaRepairEvent() }, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            _main.Props.Sync(sionState, shotCamPos);
            Check(propsState.DestroyedCount == 0,
                $"Cut64b: expected RepairArenaScars to restore SionCuratedProps.DestroyedCount == 0, got {propsState.DestroyedCount}");
            Check(_main.Props.CuratedDestroyedPropCount == 0,
                $"Cut64b: expected CuratedDestroyedPropCount == 0 after /repair, got {_main.Props.CuratedDestroyedPropCount}");

            _main.Arena.Debris.ClearAll();
            for (int f = 0; f < 2; f++)
            {
                _main.Arena.Sync(_main.Session, 1.25f + f * (1f / 60f), 1f / 60f, 1f);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                var repairImg = GetViewport().GetTexture()?.GetImage();
                if (repairImg is not null)
                {
                    string p = System.IO.Path.Combine(shotDir, "cut64b_03_after_repair.png");
                    var err = repairImg.SavePng(p);
                    GD.Print($"SMOKE INFO: Saved {p} ({repairImg.GetWidth()}x{repairImg.GetHeight()}, err={err})");
                }
            }

            // 5. 20-prop zero-hitch burst & audio throttling verification
            int rebuildsPreBurst = _main.Props.CuratedRebuildBatchesCount;
            int dedupeBefore = _main.Audio.DedupedCount;
            var burstEvents = new List<ISimEvent>(20);
            var sampleProps = catalog.Props.Where(p => !p.IsIndestructible).Take(20).ToArray();
            for (int i = 0; i < sampleProps.Length; i++)
            {
                var sp = sampleProps[i];
                burstEvents.Add(new CuratedPropStateEvent
                {
                    PropId = sp.PropId,
                    State = (byte)CuratedPropState.Destroyed,
                    ImpactX = sp.X,
                    ImpactY = sp.GroundY + 0.8f,
                    ImpactZ = sp.Z,
                    Material = (byte)sp.Material,
                    IsCrackOnly = false,
                    IsTrample = true,
                    IsExplosive = sp.IsExplosive
                });
            }

            long tBurst0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _main.Arena.ConsumeEvents(_main.Session, burstEvents, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            double burstMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tBurst0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            Check(_main.Props.CuratedRebuildBatchesCount == rebuildsPreBurst,
                $"Cut64b: expected 0 RebuildBatches calls during 20-prop burst (before={rebuildsPreBurst}, after={_main.Props.CuratedRebuildBatchesCount})");
            Check(burstMs < 10.0,
                $"Cut64b: expected 20-prop burst ConsumeEvents < 10 ms (zero hitch), got {burstMs:F3} ms");
            Check(_main.Arena.Debris.ActiveCount <= 45,
                $"Cut64b: expected per-frame debris cap <= 45 chunks during 20-prop burst, got {_main.Arena.Debris.ActiveCount}");
            Check(_main.Audio.DedupedCount > dedupeBefore,
                $"Cut64b: expected audio shatter throttling to increment DedupedCount on 20-prop burst (before={dedupeBefore}, after={_main.Audio.DedupedCount})");

            _main.Props.RepairAllCuratedProps();
            _main.Arena.Debris.ClearAll();
            GD.Print($"SMOKE INFO: Cut64b verified (target={targetCar.Asset}#{targetCar.PropId}, shatterMs={shatterConsumeMs:F3}, burst20Ms={burstMs:F3}, rebuilds={_main.Props.CuratedRebuildBatchesCount}, dedupedAudio={_main.Audio.DedupedCount - dedupeBefore})");
        }
        finally
        {
            _main.Camera.GlobalPosition = prevCamPos;
            _main.Camera.GlobalBasis = prevCamBasis;
            _main.Terrain.UpdateTileLod(prevCamPos);
            _main.Hud.Visible = prevHud;
            _main.SetPhysicsProcess(prevPhysics);
            _main.SetProcess(prevProc);
        }
    }

    private async Task VerifyCut65MenuTransitionsAsync()
    {
        bool prevCitySync = _main.WorldCity.SynchronousStreaming;
        bool prevStreetSync = _main.Streets.SynchronousStreaming;
        _main.WorldCity.SynchronousStreaming = false;
        _main.Streets.SynchronousStreaming = false;
        try
        {
            // 1. Reusable SplashScreen lifecycle (ShowTransition -> SetState -> BeginFadeOut -> StepAnimation -> HideImmediate)
            var splash = new SplashScreen { Name = "SmokeTestSplash" };
            _main.AddChild(splash);
            try
            {
                splash.ShowTransition("SOLO LOBBY", "SMOKE TEST DETAIL...", -1f);
                Check(splash.Visible && splash.IsActive, "Cut65: expected SplashScreen.ShowTransition to make overlay active/visible");
                splash.SetState(0.5f, "HALFWAY", 0.016f);
                Check(splash.IsActive, "Cut65: expected SplashScreen.SetState to keep overlay active");
                splash.BeginFadeOut();
                splash.StepAnimation(0.5f);
                Check(!splash.Visible && !splash.IsActive, "Cut65: expected SplashScreen fade-out to finish cleanly into HideImmediate()");
            }
            finally
            {
                splash.QueueFree();
            }

            // 2. Warm Sion Main Menu backdrop and capture baseline counters
            _main.ReturnToMainMenu();
            for (int i = 0; i < 6; i++)
            {
                await ToSignal(_main.GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            Check(_main.ScreenMode == ClientScreenMode.MainMenu, $"Cut65: expected MainMenu screen mode, got {_main.ScreenMode}");
            Check(_main.Terrain.BakedTileCount == 256, $"Cut65: expected 256 Sion terrain tiles on menu, got {_main.Terrain.BakedTileCount}");

            int invBaseline = _main.Terrain.InvalidateAllCount;
            int cityRebuildsBaseline = _main.WorldCity.TileRebuilds;
            long skyRebuildBaseline = _main.Atmosphere.SkyVisibility.RebuildGridCount;
            long skyForceSyncBaseline = _main.Atmosphere.SkyVisibility.ForceSyncCount;

            // 3. Menu -> Solo Lobby (Sion -> Sion)
            long tMenuToLobby0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _main.StartSoloLobby(42, ArenaMapKind.Sion, squadSize: 1);
            double menuToLobbyMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tMenuToLobby0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            for (int i = 0; i < 2; i++)
            {
                await ToSignal(_main.GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            Check(_main.ScreenMode == ClientScreenMode.Lobby, $"Cut65: expected Lobby screen mode, got {_main.ScreenMode}");

            // 4. Solo Lobby -> InMatch (Sion -> Sion)
            long tLobbyToMatch0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Check(_main.Session.RequestLobbyStart(), "Cut65: expected RequestLobbyStart to succeed from Solo Lobby");
            for (int i = 0; i < 3; i++)
            {
                await ToSignal(_main.GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            double lobbyToMatchMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tLobbyToMatch0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Check(_main.ScreenMode == ClientScreenMode.InMatch, $"Cut65: expected InMatch screen mode after Lobby launch, got {_main.ScreenMode}");

            // 5. InMatch -> Return to Main Menu (Sion -> Sion)
            long tMatchToMenu0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _main.ReturnToMainMenu();
            double matchToMenuMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tMatchToMenu0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            for (int i = 0; i < 2; i++)
            {
                await ToSignal(_main.GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            Check(_main.ScreenMode == ClientScreenMode.MainMenu, $"Cut65: expected MainMenu after ReturnToMainMenu, got {_main.ScreenMode}");

            // Assert ZERO redundant invalidations/rebuilds/ForceSyncs across Sion -> Solo Lobby -> InMatch -> Main Menu!
            Check(_main.Terrain.InvalidateAllCount == invBaseline,
                $"Cut65: expected 0 TerrainRenderer.InvalidateAll() calls across Sion->Sion transitions (before={invBaseline}, after={_main.Terrain.InvalidateAllCount})");
            Check(_main.WorldCity.TileRebuilds == cityRebuildsBaseline,
                $"Cut65: expected 0 WorldCityRenderer TileRebuilds across pristine Sion->Sion transitions (before={cityRebuildsBaseline}, after={_main.WorldCity.TileRebuilds})");
            Check(_main.Atmosphere.SkyVisibility.RebuildGridCount == skyRebuildBaseline,
                $"Cut65: expected 0 SkyVisibility grid rebuilds across Sion->Sion transitions (before={skyRebuildBaseline}, after={_main.Atmosphere.SkyVisibility.RebuildGridCount})");
            Check(_main.Atmosphere.SkyVisibility.ForceSyncCount == skyForceSyncBaseline,
                $"Cut65: expected 0 SkyVisibility ForceSync() calls across Sion->Sion transitions (before={skyForceSyncBaseline}, after={_main.Atmosphere.SkyVisibility.ForceSyncCount})");
            Check(_main.Terrain.BakedTileCount == 256,
                $"Cut65: expected 256 terrain tiles preserved after Match->Menu, got {_main.Terrain.BakedTileCount}");

            int invDeltaSion = _main.Terrain.InvalidateAllCount - invBaseline;
            long skyRebuildDeltaSion = _main.Atmosphere.SkyVisibility.RebuildGridCount - skyRebuildBaseline;
            long skyForceSyncDeltaSion = _main.Atmosphere.SkyVisibility.ForceSyncCount - skyForceSyncBaseline;

            // 6. Sion -> Desert -> Sion round-trip must rebuild cleanly without stale terrain or missing city/occluders
            _main.Reset(42, ArenaMapKind.Desert, skipInitialDrop: true);
            for (int i = 0; i < 2; i++)
            {
                await ToSignal(_main.GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            Check(_main.MapKind == ArenaMapKind.Desert && !_main.WorldCity.Visible,
                $"Cut65: expected Desert switch to hide WorldCity and load Desert (map={_main.MapKind}, cityVis={_main.WorldCity.Visible})");
            Check(_main.Atmosphere.SkyVisibility.RebuildGridCount > skyRebuildBaseline,
                "Cut65: expected Sion->Desert to rebuild SkyVisibility for Desert");

            long desertSkyRebuilds = _main.Atmosphere.SkyVisibility.RebuildGridCount;
            _main.ReturnToMainMenu();
            for (int i = 0; i < 2; i++)
            {
                await ToSignal(_main.GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            Check(_main.Atmosphere.SkyVisibility.Grid.MapKind == ArenaMapKind.Sion && _main.WorldCity.Visible && _main.Terrain.BakedTileCount == 256,
                $"Cut65: expected Desert->Menu to restore Sion terrain (256), SkyVisibility (Sion), and WorldCity (skyVisMap={_main.Atmosphere.SkyVisibility.Grid.MapKind}, cityVis={_main.WorldCity.Visible}, tiles={_main.Terrain.BakedTileCount})");
            Check(_main.Atmosphere.SkyVisibility.RebuildGridCount > desertSkyRebuilds,
                "Cut65: expected Desert->Sion Menu return to rebuild SkyVisibility for Sion");

            GD.Print($"SMOKE INFO: Cut65 verified (menuToLobbyMs={menuToLobbyMs:F1}, lobbyToMatchMs={lobbyToMatchMs:F1}, matchToMenuMs={matchToMenuMs:F1}, sionInvDelta={invDeltaSion}, sionSkyRebuildDelta={skyRebuildDeltaSion}, sionSkyForceSyncDelta={skyForceSyncDeltaSion})");
        }
        finally
        {
            _main.WorldCity.SynchronousStreaming = prevCitySync;
            _main.Streets.SynchronousStreaming = prevStreetSync;
        }
    }

    private async Task VerifyCut68bAftershockAssembliesAsync(bool isHeadless)
    {
        bool prevHud = _main.Hud.Visible;
        bool prevCitySync = _main.WorldCity.SynchronousStreaming;
        bool prevStreetSync = _main.Streets.SynchronousStreaming;
        Vector3 prevCamPos = _main.Camera.GlobalPosition;
        Basis prevCamBasis = _main.Camera.GlobalBasis;
        _main.SetProcess(false);
        _main.SetPhysicsProcess(false);
        _main.Hud.Visible = false;

        try
        {
            if (_main.MapKind != ArenaMapKind.Sion)
            {
                _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
            }

            if (_main.Session is not LocalArenaSession localSession ||
                localSession.ViewState.SionCity is not { } sionCity)
            {
                Check(false, "Cut68b: expected active LocalArenaSession on Sion with SionCity.");
                return;
            }

            var sionState = localSession.ViewState;
            var catalog = sionCity.Catalog;
            var terrain = sionState.Terrain;

            bool foundTarget = TryFindCut68bTargetBuilding(
                sionState,
                catalog,
                terrain,
                out ushort targetBid,
                out Vector3 shotCamPos,
                out Vector3 shotLookPt,
                out Vector3 baseHitPt);

            Check(foundTarget, "Cut68b: expected to locate a 4-story Sion Brokkr-kit building with unobstructed vantage.");
            if (!foundTarget)
            {
                return;
            }

            _main.Camera.GlobalPosition = shotCamPos;
            _main.Camera.LookAt(shotLookPt, Vector3.Up);
            _main.Terrain.UpdateTileLod(shotCamPos);
            _main.Terrain.Sync(terrain, sionState.SionMap);
            _main.WorldCity.SetDemContext(_main.Terrain.SionDemTex, _main.Terrain.SionDemMinY, _main.Terrain.SionDemScaleSpan, _main.Terrain.SionDemGridRes, _main.Terrain.MapSizeMeters);
            _main.WorldCity.FlushPendingTilesSync(sionState, shotCamPos);
            _main.Streets.FlushVisibleTilesSync(sionState, _main.Terrain, shotCamPos);
            _main.Foliage.Sync(sionState, shotCamPos);
            _main.Props.Sync(sionState, shotCamPos);
            _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            string shotDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT68B_SHOT_DIR")
                ?? @"C:\Users\Meta\.gemini\antigravity\brain\8ede95ac-5249-4823-bf2f-c679ac9a1a67\scratch\cut68b";
            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                System.IO.Directory.CreateDirectory(shotDir);
                var beforeImg = GetViewport().GetTexture()?.GetImage();
                if (beforeImg is not null)
                {
                    string p = System.IO.Path.Combine(shotDir, "cut68b_01_before.png");
                    var err = beforeImg.SavePng(p);
                    GD.Print($"SMOKE INFO: Saved {p} ({beforeImg.GetWidth()}x{beforeImg.GetHeight()}, err={err})");
                }
            }

            // Switch to async streaming to test real frame-exact AwaitingHide -> Visible handoff
            _main.WorldCity.SynchronousStreaming = false;
            _main.Arena.Debris.ClearAll();
            _main.Arena.BuildingCollapse.ClearAll();

            var targetMeta = catalog.Buildings[targetBid];
            localSession.Inner.TileSync.EnsureBuildingTileResidentForWorldPos(localSession.Inner.World, sionCity, baseHitPt.X, baseHitPt.Z);

            var fracs = new List<BuildingFractureEvent>(8);
            var stamps = new List<TerrainStampEvent>(8);
            var hitCenter = new System.Numerics.Vector3(baseHitPt.X, baseHitPt.Y, baseHitPt.Z);
            bool collapsed = false;
            for (int shot = 0; shot < 10 && !collapsed; shot++)
            {
                fracs.Clear();
                stamps.Clear();
                sionCity.ApplyBlastDamage(hitCenter, splashRadius: 12.0f, rawDamage: 1800f, fracs, stamps, outBreaches: null, terrain);
                foreach (var st in stamps)
                {
                    sionState.ApplyTerrainStamp(st, recordInLedger: true);
                }
                for (int i = 0; i < fracs.Count; i++)
                {
                    if (fracs[i].BuildingId == targetBid && fracs[i].NewlyCollapsedMask != 0UL)
                    {
                        collapsed = true;
                        break;
                    }
                }
            }
            Check(collapsed, $"Cut68b: expected target building {targetBid} to emit NewlyCollapsedMask != 0.");

            var simEvents = new List<ISimEvent>(fracs.Count);
            foreach (var f in fracs)
            {
                if (f.NewlyCollapsedMask != 0UL)
                {
                    simEvents.Add(f);
                }
            }

            _main.Arena.ConsumeEvents(_main.Session, simEvents, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            Check(_main.Arena.BuildingCollapse.ActiveCount >= 1,
                $"Cut68b: expected >= 1 active collapsing assembly after BuildingFractureEvent, got {_main.Arena.BuildingCollapse.ActiveCount}");
            Check(_main.Arena.Debris.ActiveCount == 0,
                $"Cut68b: expected 0 tiny brown BoxMesh debris chunks on building collapse, got {_main.Arena.Debris.ActiveCount}");

            // Step until static tile hides collapsed zones and handoff flips visible (within <= 20 frames)
            int handoffFrames = 0;
            while (_main.Arena.BuildingCollapse.AwaitingHideCount > 0 && handoffFrames < 25)
            {
                _main.WorldCity.Sync(sionState, shotCamPos);
                _main.Arena.Sync(_main.Session, 1.05f + handoffFrames * (1f / 60f), 1f / 60f, 1f);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                handoffFrames++;
            }
            Check(_main.Arena.BuildingCollapse.VisibleActiveCount >= 1,
                $"Cut68b: expected assembly to flip visible after static tile hide (handoffFrames={handoffFrames}, active={_main.Arena.BuildingCollapse.ActiveCount}, awaiting={_main.Arena.BuildingCollapse.AwaitingHideCount})");

            // Step forward ~0.62s (37 frames) to capture dramatic mid-fall tilt/shear
            for (int f = 0; f < 37; f++)
            {
                _main.WorldCity.Sync(sionState, shotCamPos);
                _main.Arena.Sync(_main.Session, 1.2f + f * (1f / 60f), 1f / 60f, 1f);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            bool sawMidFallTilt = false;
            for (int s = 0; s < BuildingCollapseRenderer.MaxActiveAssemblies; s++)
            {
                if (_main.Arena.BuildingCollapse.TryGetSlotDebugPose(s, out _, out var basis, out bool vis, out bool awaiting) &&
                    vis && !awaiting && basis.Y.Dot(Vector3.Up) < 0.995f)
                {
                    sawMidFallTilt = true;
                    break;
                }
            }
            Check(_main.Arena.BuildingCollapse.VisibleActiveCount >= 1 && sawMidFallTilt,
                $"Cut68b: expected mid-fall tilting assembly at t~0.55s (visActive={_main.Arena.BuildingCollapse.VisibleActiveCount}, tilted={sawMidFallTilt})");

            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                var midFallImg = GetViewport().GetTexture()?.GetImage();
                if (midFallImg is not null)
                {
                    string p = System.IO.Path.Combine(shotDir, "cut68b_02_mid_fall.png");
                    var err = midFallImg.SavePng(p);
                    GD.Print($"SMOKE INFO: Saved {p} ({midFallImg.GetWidth()}x{midFallImg.GetHeight()}, active={_main.Arena.BuildingCollapse.VisibleActiveCount}, handoffFrames={handoffFrames}, err={err})");
                }
            }

            // Step until all assemblies slam into terrain cleanly
            int slamWait = 0;
            while (_main.Arena.BuildingCollapse.ActiveCount > 0 && slamWait < 260)
            {
                _main.Arena.Sync(_main.Session, 2.0f + slamWait * (1f / 60f), 1f / 60f, 1f);
                slamWait++;
            }
            Check(_main.Arena.BuildingCollapse.ActiveCount == 0 && _main.Arena.BuildingCollapse.TotalSlamCount >= 1,
                $"Cut68b: expected all assemblies to slam & retire cleanly (active={_main.Arena.BuildingCollapse.ActiveCount}, slams={_main.Arena.BuildingCollapse.TotalSlamCount})");

            // Repair arena scars and verify clean restoration
            localSession.Inner.RepairArenaScars();
            _main.Arena.ConsumeEvents(_main.Session, new ISimEvent[] { new ArenaRepairEvent() }, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            _main.Arena.Volumetrics.ClearAll();
            _main.WorldCity.FlushPendingTilesSync(sionState, shotCamPos);
            _main.Arena.Sync(_main.Session, 6.5f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            Check(_main.Arena.BuildingCollapse.ActiveCount == 0,
                $"Cut68b: expected 0 active collapsing assemblies after ArenaRepairEvent, got {_main.Arena.BuildingCollapse.ActiveCount}");

            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                var repairImg = GetViewport().GetTexture()?.GetImage();
                if (repairImg is not null)
                {
                    string p = System.IO.Path.Combine(shotDir, "cut68b_03_after_repair.png");
                    var err = repairImg.SavePng(p);
                    GD.Print($"SMOKE INFO: Saved {p} ({repairImg.GetWidth()}x{repairImg.GetHeight()}, err={err})");
                }
            }

            GD.Print($"SMOKE INFO: Cut68b verified (bid={targetBid}, roofY={targetMeta.RoofY:F1}, groundY={targetMeta.GroundY:F1}, handoffFrames={handoffFrames}, spawned={_main.Arena.BuildingCollapse.TotalSpawnedCount}, slams={_main.Arena.BuildingCollapse.TotalSlamCount})");
        }
        finally
        {
            _main.WorldCity.SynchronousStreaming = prevCitySync;
            _main.Streets.SynchronousStreaming = prevStreetSync;
            _main.Hud.Visible = prevHud;
            _main.Camera.GlobalPosition = prevCamPos;
            _main.Camera.GlobalBasis = prevCamBasis;
            _main.Arena.BuildingCollapse.ClearAll();
            _main.SetProcess(true);
            _main.SetPhysicsProcess(true);
        }
    }

    private async Task VerifyCut68cAftershockRubbleAsync(bool isHeadless)
    {
        bool prevProc = _main.IsProcessing();
        bool prevPhysics = _main.IsPhysicsProcessing();
        bool prevHud = _main.Hud.Visible;
        bool prevCitySync = _main.WorldCity.SynchronousStreaming;
        bool prevStreetSync = _main.Streets.SynchronousStreaming;
        bool prevDebrisGarnish = _main.GraphicsSettings.PhysicsDebrisGarnish;
        Vector3 prevCamPos = _main.Camera.GlobalPosition;
        Basis prevCamBasis = _main.Camera.GlobalBasis;
        _main.SetProcess(false);
        _main.SetPhysicsProcess(false);
        _main.Hud.Visible = false;

        try
        {
            if (_main.MapKind != ArenaMapKind.Sion)
            {
                _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
            }

            if (_main.Session is not LocalArenaSession localSession ||
                localSession.ViewState.SionCity is not { } sionCity ||
                localSession.ViewState.SionCuratedProps is not { } propsState)
            {
                Check(false, "Cut68c: expected active LocalArenaSession on Sion with SionCity and SionCuratedProps.");
                return;
            }

            var sionState = localSession.ViewState;
            var terrain = sionState.Terrain;
            var catalog = sionCity.Catalog;

            if (!TryFindCut68bTargetBuilding(sionState, catalog, terrain, out ushort targetBid, out Vector3 shotCamPos, out Vector3 shotLookPt, out Vector3 baseHitPt))
            {
                Check(false, "Cut68c: failed to locate unobstructed 4-story kit-eligible Sion building.");
                return;
            }

            // Pull camera slightly back/higher so the massive billowing plume & slabs fit cleanly in frame
            Vector3 toCam = (shotCamPos - shotLookPt).Normalized();
            shotCamPos = shotLookPt + toCam * 36f + Vector3.Up * 3.5f;
            float camGround = terrain.SampleHeight(shotCamPos.X, shotCamPos.Z);
            if (shotCamPos.Y < camGround + 7.5f) shotCamPos.Y = camGround + 7.5f;

            _main.WorldCity.SynchronousStreaming = true;
            _main.Streets.SynchronousStreaming = true;
            _main.GraphicsSettings.SetPhysicsDebrisGarnish(true, persist: false);
            _main.Camera.GlobalPosition = shotCamPos;
            _main.Camera.LookAt(shotLookPt, Vector3.Up);
            _main.Terrain.UpdateTileLod(shotCamPos);
            _main.Terrain.Sync(terrain, sionState.SionMap);
            _main.WorldCity.SetDemContext(_main.Terrain.SionDemTex, _main.Terrain.SionDemMinY, _main.Terrain.SionDemScaleSpan, _main.Terrain.SionDemGridRes, _main.Terrain.MapSizeMeters);
            _main.WorldCity.FlushPendingTilesSync(sionState, shotCamPos);
            _main.Streets.FlushVisibleTilesSync(sionState, _main.Terrain, shotCamPos);
            _main.Foliage.Sync(sionState, shotCamPos);
            _main.Props.Sync(sionState, shotCamPos);
            _main.Arena.RubblePool.ClearAll();
            _main.Arena.BuildingCollapse.ClearAll();
            _main.Arena.Volumetrics.ClearAll();
            _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f, 1f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            // Position local contender near building (within 40m) so camera slam shake triggers measurably
            var player = sionState.Contenders[0];
            player.X = shotCamPos.X;
            player.Y = terrain.SampleHeight(shotCamPos.X, shotCamPos.Z);
            player.Z = shotCamPos.Z;
            _main.CameraJuice.Reset();
            _main.Audio.ResetStatsForTest();
            _main.Audio.UpdateFrame(_main.Session, Array.Empty<ISimEvent>(), Array.Empty<FootstepPulse>(), shotCamPos, 1f / 60f, 1f);

            // 1. Trigger building collapse -> detachment groan + seam dust
            localSession.Inner.TileSync.EnsureBuildingTileResidentForWorldPos(localSession.Inner.World, sionCity, baseHitPt.X, baseHitPt.Z);
            var fracs = new List<BuildingFractureEvent>(8);
            var stamps = new List<TerrainStampEvent>(8);
            var hitCenter = new System.Numerics.Vector3(baseHitPt.X, baseHitPt.Y, baseHitPt.Z);
            bool collapsed = false;
            for (int shot = 0; shot < 10 && !collapsed; shot++)
            {
                fracs.Clear();
                stamps.Clear();
                sionCity.ApplyBlastDamage(hitCenter, splashRadius: 12.0f, rawDamage: 1800f, fracs, stamps, outBreaches: null, terrain);
                foreach (var st in stamps)
                {
                    sionState.ApplyTerrainStamp(st, recordInLedger: true);
                }
                for (int i = 0; i < fracs.Count; i++)
                {
                    if (fracs[i].BuildingId == targetBid && fracs[i].NewlyCollapsedMask != 0UL)
                    {
                        collapsed = true;
                        break;
                    }
                }
            }
            Check(collapsed, $"Cut68c: expected target building {targetBid} to collapse.");

            var simEvents = new List<ISimEvent>(fracs.Count);
            foreach (var f in fracs)
            {
                if (f.NewlyCollapsedMask != 0UL)
                {
                    simEvents.Add(f);
                }
            }

            _main.Arena.ConsumeEvents(_main.Session, simEvents, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            _main.WorldCity.FlushPendingTilesSync(sionState, shotCamPos);
            _main.Arena.Sync(_main.Session, 1.05f, 1f / 60f, 1f);
            Check(_main.Audio.Total3DPlaysRequested >= 1,
                $"Cut68c: expected detachment groan audio play on collapse spawn, got {_main.Audio.Total3DPlaysRequested}");

            // Step until assemblies slam into terrain -> secondary fracture + billowing dust + impact audio + camera shake
            int slamWait = 0;
            while (_main.Arena.BuildingCollapse.ActiveCount > 0 && slamWait < 280)
            {
                _main.Arena.Sync(_main.Session, 1.1f + slamWait * (1f / 60f), 1f / 60f, 1f);
                _main.Arena.Volumetrics.Step(1f / 60f);
                slamWait++;
            }
            Check(_main.Arena.BuildingCollapse.TotalSlamCount >= 1,
                $"Cut68c: expected >= 1 assembly ground slam, got {_main.Arena.BuildingCollapse.TotalSlamCount}");
            Check(_main.Arena.RubblePool.TotalSlabsSpawnedCount >= 12,
                $"Cut68c: expected >= 12 secondary fracture slabs/chunks spawned on slam, got {_main.Arena.RubblePool.TotalSlabsSpawnedCount}");
            Check(_main.Arena.RubblePool.RubbleMoundCount >= 1,
                $"Cut68c: expected >= 1 persistent rubble mound spawned on slam, got {_main.Arena.RubblePool.RubbleMoundCount}");
            Check(_main.Arena.Volumetrics.ActiveEmitterCount >= 6,
                $"Cut68c: expected central + 5 radial dust emitters (>= 6) on slam, got {_main.Arena.Volumetrics.ActiveEmitterCount}");
            Check(_main.CameraJuice.Trauma > 0.01f,
                $"Cut68c: expected camera slam shake trauma > 0.01 on nearby building slam, got {_main.CameraJuice.Trauma:F4}");

            // Advance 14 frames (~0.23s) so slabs are splashing outward inside the expanding billowing dust plume
            for (int f = 0; f < 14; f++)
            {
                _main.Arena.Sync(_main.Session, 4.0f + f * (1f / 60f), 1f / 60f, 1f);
                _main.Arena.Volumetrics.Step(1f / 60f);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            string shotDir = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT68C_SHOT_DIR")
                ?? @"C:\Users\Meta\.gemini\antigravity\brain\8ede95ac-5249-4823-bf2f-c679ac9a1a67\scratch\cut68c";
            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                System.IO.Directory.CreateDirectory(shotDir);
                var impactImg = GetViewport().GetTexture()?.GetImage();
                if (impactImg is not null)
                {
                    string p = System.IO.Path.Combine(shotDir, "cut68c_01_impact_dust.png");
                    var err = impactImg.SavePng(p);
                    GD.Print($"SMOKE INFO: Saved {p} ({impactImg.GetWidth()}x{impactImg.GetHeight()}, slabs={_main.Arena.RubblePool.TotalRubbleVisualCount}, emitters={_main.Arena.Volumetrics.ActiveEmitterCount}, err={err})");
                }
            }

            // 2. Step >= 15s simulation time and prove slabs + mound NEVER vanish (0 fade-out!)
            for (int step = 0; step < 960; step++)
            {
                _main.Arena.Sync(_main.Session, 5.0f + step * (1f / 60f), 1f / 60f, 1f);
                _main.Arena.Volumetrics.Step(1f / 60f);
            }
            for (int f = 0; f < 3; f++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            Check(_main.Arena.RubblePool.DynamicSlabCount == 0,
                $"Cut68c: expected all dynamic slabs to settle after 16s, got DynamicSlabCount={_main.Arena.RubblePool.DynamicSlabCount}");
            Check(_main.Arena.RubblePool.SettledChunkCount >= 12,
                $"Cut68c: expected >= 12 persistent settled slabs after 16s (never fade out), got {_main.Arena.RubblePool.SettledChunkCount}");
            Check(_main.Arena.RubblePool.RubbleMoundCount >= 1,
                $"Cut68c: expected persistent rubble mound after 16s, got {_main.Arena.RubblePool.RubbleMoundCount}");

            if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
            {
                var settledImg = GetViewport().GetTexture()?.GetImage();
                if (settledImg is not null)
                {
                    string p = System.IO.Path.Combine(shotDir, "cut68c_02_settled_rubble.png");
                    var err = settledImg.SavePng(p);
                    GD.Print($"SMOKE INFO: Saved {p} ({settledImg.GetWidth()}x{settledImg.GetHeight()}, settled={_main.Arena.RubblePool.SettledChunkCount}, mounds={_main.Arena.RubblePool.RubbleMoundCount}, err={err})");
                }
            }

            // 3. Component-part prop debris garnish (prefer multi-part Vehicle on pass 0, TimberMarket on pass 1)
            SionCuratedPropPlacement targetProp = default;
            Vector3 propCamPos = Vector3.Zero;
            Vector3 propLookPt = Vector3.Zero;
            bool foundProp = false;
            for (int pass = 0; pass < 2 && !foundProp; pass++)
            {
                var targetMat = pass == 0 ? CuratedPropMaterial.Vehicle : CuratedPropMaterial.TimberMarket;
                for (int i = 0; i < propsState.Catalog.Count && !foundProp; i++)
                {
                    var p = propsState.Catalog.Props[i];
                    if (p.Material != targetMat)
                    {
                        continue;
                    }
                    if (propsState.GetState(p.PropId) != CuratedPropState.Intact)
                    {
                        continue;
                    }
                    for (int a = 0; a < 8; a++)
                    {
                        float ang = a * (MathF.PI * 0.25f);
                        float cx = p.X + MathF.Sin(ang) * 9.5f;
                        float cz = p.Z + MathF.Cos(ang) * 9.5f;
                        float mx = p.X + MathF.Sin(ang) * 4.5f;
                        float mz = p.Z + MathF.Cos(ang) * 4.5f;
                        if (!sionState.IsSolidBuildingAtXz(cx, cz, 1.8f) &&
                            !sionState.IsSolidBuildingAtXz(mx, mz, 1.2f))
                        {
                            targetProp = p;
                            float pg = terrain.SampleHeight(cx, cz);
                            propCamPos = new Vector3(cx, MathF.Max(pg, p.GroundY) + 3.2f, cz);
                            propLookPt = new Vector3(p.X, p.GroundY + 1.2f, p.Z);
                            foundProp = true;
                            break;
                        }
                    }
                }
            }
            Check(foundProp, "Cut68c: expected unobstructed curated vehicle or market stall for prop component debris test.");
            if (foundProp)
            {
                _main.Camera.GlobalPosition = propCamPos;
                _main.Camera.LookAt(propLookPt, Vector3.Up);
                _main.Terrain.UpdateTileLod(propCamPos);
                _main.WorldCity.FlushPendingTilesSync(sionState, propCamPos);
                _main.Streets.FlushVisibleTilesSync(sionState, _main.Terrain, propCamPos);
                _main.Props.Sync(sionState, propCamPos);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

                int beforePartsSpawned = _main.Arena.RubblePool.TotalPropPartsSpawnedCount;
                var propEvents = new List<ISimEvent>(8);
                ulong tileStableId = Box3DPhysicsTileSync.CuratedPropTileStableIdBase + (ulong)targetProp.TileIndex;
                var propHit = new System.Numerics.Vector3(targetProp.X, targetProp.GroundY + 0.8f, targetProp.Z);
                ((IOrdnanceTargetSink)localSession.Inner).ApplyCuratedPropImpact(tileStableId, propHit, 2.5f, 220f);
                localSession.Inner.DrainStepEvents(propEvents);

                _main.Arena.ConsumeEvents(_main.Session, propEvents, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
                Check(_main.Arena.RubblePool.TotalPropPartsSpawnedCount > beforePartsSpawned,
                    $"Cut68c: expected GLB prop component parts spawned for '{targetProp.Asset}', got delta={_main.Arena.RubblePool.TotalPropPartsSpawnedCount - beforePartsSpawned}");
                Check(_main.Arena.RubblePool.ActivePropPartCount >= 2,
                    $"Cut68c: expected >= 2 active tumbling prop component parts, got {_main.Arena.RubblePool.ActivePropPartCount}");

                for (int f = 0; f < 6; f++)
                {
                    _main.Arena.Sync(_main.Session, 22.0f + f * (1f / 60f), 1f / 60f, 1f);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }

                if (!isHeadless && !string.IsNullOrWhiteSpace(shotDir))
                {
                    var propImg = GetViewport().GetTexture()?.GetImage();
                    if (propImg is not null)
                    {
                        string p = System.IO.Path.Combine(shotDir, "cut68c_03_prop_parts.png");
                        var err = propImg.SavePng(p);
                        GD.Print($"SMOKE INFO: Saved {p} ({propImg.GetWidth()}x{propImg.GetHeight()}, prop='{targetProp.Asset}', activeParts={_main.Arena.RubblePool.ActivePropPartCount}, err={err})");
                    }
                }
            }

            // 4. Verify /repair resets PersistentRubblePool counts cleanly to 0
            localSession.Inner.RepairArenaScars();
            _main.Arena.ConsumeEvents(_main.Session, new ISimEvent[] { new ArenaRepairEvent() }, Array.Empty<FootstepPulse>(), 1f / 60f, _main.SampleCurrentMapGroundTint);
            _main.Arena.Volumetrics.ClearAll();
            _main.WorldCity.FlushPendingTilesSync(sionState, shotCamPos);
            _main.Arena.Sync(_main.Session, 25.0f, 1f / 60f, 1f);

            Check(_main.Arena.RubblePool.DynamicSlabCount == 0 &&
                  _main.Arena.RubblePool.SettledChunkCount == 0 &&
                  _main.Arena.RubblePool.RubbleMoundCount == 0 &&
                  _main.Arena.RubblePool.ActivePropPartCount == 0,
                $"Cut68c: expected PersistentRubblePool counts == 0 after ArenaRepairEvent (dyn={_main.Arena.RubblePool.DynamicSlabCount}, settled={_main.Arena.RubblePool.SettledChunkCount}, mounds={_main.Arena.RubblePool.RubbleMoundCount}, propParts={_main.Arena.RubblePool.ActivePropPartCount})");

            // 5. Verify late-join deterministic seeding directly populates settled mound + chunks without dynamic fall
            _main.Arena.RubblePool.SeedLateJoinCollapsedBuilding(catalog, targetBid, 0xFUL, terrain);
            Check(_main.Arena.RubblePool.DynamicSlabCount == 0 &&
                  _main.Arena.RubblePool.SettledChunkCount >= 10 &&
                  _main.Arena.RubblePool.RubbleMoundCount == 1,
                $"Cut68c: expected SeedLateJoinCollapsedBuilding to place settled mound + >=10 chunks with 0 dynamic slabs (dyn={_main.Arena.RubblePool.DynamicSlabCount}, settled={_main.Arena.RubblePool.SettledChunkCount}, mounds={_main.Arena.RubblePool.RubbleMoundCount})");
            _main.Arena.RubblePool.ClearAll();

            GD.Print($"SMOKE INFO: Cut68c verified (bid={targetBid}, slabsSpawned={_main.Arena.RubblePool.TotalSlabsSpawnedCount}, moundsSpawned={_main.Arena.RubblePool.TotalMoundsSpawnedCount}, propPartsSpawned={_main.Arena.RubblePool.TotalPropPartsSpawnedCount})");
        }
        finally
        {
            _main.GraphicsSettings.SetPhysicsDebrisGarnish(prevDebrisGarnish, persist: false);
            _main.WorldCity.SynchronousStreaming = prevCitySync;
            _main.Streets.SynchronousStreaming = prevStreetSync;
            _main.Hud.Visible = prevHud;
            _main.Camera.GlobalPosition = prevCamPos;
            _main.Camera.GlobalBasis = prevCamBasis;
            _main.Arena.BuildingCollapse.ClearAll();
            _main.Arena.RubblePool.ClearAll();
            _main.SetProcess(prevProc);
            _main.SetPhysicsProcess(prevPhysics);
        }
    }

    private static bool TryFindCut68bTargetBuilding(
        MatchState sionState,
        SionCityCatalog catalog,
        TerrainField terrain,
        out ushort targetBid,
        out Vector3 shotCamPos,
        out Vector3 shotLookPt,
        out Vector3 baseHitPt)
    {
        targetBid = 0;
        shotCamPos = Vector3.Zero;
        shotLookPt = Vector3.Zero;
        baseHitPt = Vector3.Zero;

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var bm = catalog.Buildings[bi];
            if (bm.RoofY - bm.GroundY < 13.0f || bm.ZoneCount < 10)
            {
                continue;
            }
            if (!SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId) ||
                (kitId != SionKitId.OldTownHeritage && kitId != SionKitId.SwissCrepis))
            {
                continue;
            }
            ulong kitMask = SionTileMeshStaging.GetKitCoveredZoneMask(catalog, bm.BuildingId);
            if (System.Numerics.BitOperations.PopCount(kitMask) < 4)
            {
                continue;
            }

            var zones = catalog.GetZonesForBuilding(bm.BuildingId);
            int baseWallCount = 0;
            int firstBaseWall = -1;
            float maxWallTopY = float.NegativeInfinity;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ulong bit = 1UL << zi;
                if (zones[zi].Kind == CgaZoneKind.WallBay)
                {
                    if (zones[zi].BoundsMax.Y > maxWallTopY) maxWallTopY = zones[zi].BoundsMax.Y;
                    ulong eff = (zones[zi].SupportMask & ~bm.GroundAnchoredMask) != 0UL
                        ? (zones[zi].SupportMask & ~bm.GroundAnchoredMask)
                        : zones[zi].SupportMask;
                    if (((eff | bit) & bm.GroundAnchoredMask) != 0UL)
                    {
                        baseWallCount++;
                        if (firstBaseWall < 0) firstBaseWall = zi;
                    }
                }
            }
            if (baseWallCount < 3 || firstBaseWall < 0 || maxWallTopY - bm.GroundY < 10.5f)
            {
                continue;
            }

            Vector3 bCenter = new(
                0.5f * (bm.BoundsMin.X + bm.BoundsMax.X),
                0.5f * (bm.GroundY + bm.RoofY),
                0.5f * (bm.BoundsMin.Z + bm.BoundsMax.Z));
            float footprintR = 0.5f * MathF.Max(bm.BoundsMax.X - bm.BoundsMin.X, bm.BoundsMax.Z - bm.BoundsMin.Z);
            float camDist = Math.Clamp(footprintR + 24.0f, 26.0f, 38.0f);

            for (int a = 0; a < 8; a++)
            {
                float ang = a * (MathF.PI * 0.25f);
                float cx = bCenter.X + MathF.Sin(ang) * camDist;
                float cz = bCenter.Z + MathF.Cos(ang) * camDist;
                float mx0 = bCenter.X + MathF.Sin(ang) * (camDist * 0.38f);
                float mz0 = bCenter.Z + MathF.Cos(ang) * (camDist * 0.38f);
                float mx1 = bCenter.X + MathF.Sin(ang) * (camDist * 0.65f);
                float mz1 = bCenter.Z + MathF.Cos(ang) * (camDist * 0.65f);
                float mx2 = bCenter.X + MathF.Sin(ang) * (camDist * 0.85f);
                float mz2 = bCenter.Z + MathF.Cos(ang) * (camDist * 0.85f);
                if (!sionState.IsSolidBuildingAtXz(cx, cz, 2.5f) &&
                    !sionState.IsSolidBuildingAtXz(mx0, mz0, 1.5f) &&
                    !sionState.IsSolidBuildingAtXz(mx1, mz1, 2.0f) &&
                    !sionState.IsSolidBuildingAtXz(mx2, mz2, 2.0f))
                {
                    targetBid = bm.BuildingId;
                    float camGround = terrain.SampleHeight(cx, cz);
                    shotCamPos = new Vector3(cx, MathF.Max(camGround, bm.GroundY) + 7.5f, cz);
                    shotLookPt = new Vector3(bCenter.X, bm.GroundY + 0.50f * (bm.RoofY - bm.GroundY), bCenter.Z);
                    var bz = zones[firstBaseWall];
                    baseHitPt = new Vector3(
                        0.5f * (bz.BoundsMin.X + bz.BoundsMax.X),
                        bm.GroundY + 1.8f,
                        0.5f * (bz.BoundsMin.Z + bz.BoundsMax.Z));
                    return true;
                }
            }
        }

        return false;
    }

    private void Check(bool condition, string message)
    {
        if (!condition)
        {
            _failures.Add(message);
        }
    }

    private void Finish()
    {
        if (_done) return;
        _done = true;
        foreach (var f in _failures)
        {
            GD.PrintErr("SMOKE FAIL: " + f);
        }
        GD.Print(_failures.Count == 0 ? "SMOKE PASS" : $"SMOKE FAILED ({_failures.Count})");
        GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }

    private async Task VerifyCut76StadiumFootballAsync(bool isHeadless)
    {
        bool prevProc = _main.IsProcessing();
        bool prevPhysics = _main.IsPhysicsProcessing();
        bool prevHud = _main.Hud.Visible;
        bool prevCitySync = _main.WorldCity.SynchronousStreaming;
        bool prevStreetSync = _main.Streets.SynchronousStreaming;
        Vector3 prevCamPos = _main.Camera.GlobalPosition;
        Basis prevCamBasis = _main.Camera.GlobalBasis;
        _main.SetProcess(false);
        _main.SetPhysicsProcess(false);
        _main.Hud.Visible = false;

        try
        {
            if (_main.MapKind != ArenaMapKind.Sion)
            {
                _main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
            }

            if (_main.Session is not LocalArenaSession localSession)
            {
                Check(false, "Cut76: expected LocalArenaSession on Sion.");
                return;
            }

            var sionState = localSession.ViewState;
            Check(sionState.StadiumFootball.Enabled, "Cut76: expected StadiumFootball.Enabled on Sion.");

            // Frame the center spot football + East-End goalposts + Stade de Tourbillon stands
            var ballCenterNum = SionStadiumFootball.GetCenterSpotBallPosition();
            var camPosNum = SionStadiumFootball.PitchLocalToWorld(-26.0f, 6.2f, 18.0f);
            var lookPtNum = SionStadiumFootball.PitchLocalToWorld(18.0f, 1.4f, 0.0f);
            Vector3 camPos = new(camPosNum.X, camPosNum.Y, camPosNum.Z);
            Vector3 lookPt = new(lookPtNum.X, lookPtNum.Y, lookPtNum.Z);

            _main.WorldCity.SynchronousStreaming = true;
            _main.Streets.SynchronousStreaming = true;
            _main.Camera.GlobalPosition = camPos;
            _main.Camera.LookAt(lookPt, Vector3.Up);
            _main.Terrain.UpdateTileLod(camPos);
            _main.Terrain.Sync(sionState.Terrain, sionState.SionMap);
            _main.WorldCity.SetDemContext(_main.Terrain.SionDemTex, _main.Terrain.SionDemMinY, _main.Terrain.SionDemScaleSpan, _main.Terrain.SionDemGridRes, _main.Terrain.MapSizeMeters);
            _main.WorldCity.FlushPendingTilesSync(sionState, camPos);
            _main.Streets.FlushVisibleTilesSync(sionState, _main.Terrain, camPos);
            _main.Foliage.Sync(sionState, camPos);
            _main.Props.Sync(sionState, camPos);
            _main.Arena.Sync(_main.Session, 1.0f, 1f / 60f, 1f);

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            // Verify football node is visible on center spot
            var ballNode = _main.Arena.GetNodeOrNull<MeshInstance3D>("StadeTourbillonFootball");
            Check(ballNode is not null && ballNode.Visible, "Cut76: expected visible StadeTourbillonFootball node in ArenaRenderer.");
            if (ballNode is not null)
            {
                float d = ballNode.Position.DistanceTo(new Vector3(ballCenterNum.X, ballCenterNum.Y, ballCenterNum.Z));
                Check(d < 0.25f, $"Cut76: expected football on center spot, delta={d:F3}m");
            }

            // Verify Vuvuzela gear template + audio cues exist in live client bank
            using var assetCache = new VehicleAssetCache();
            var vuvuTpl = assetCache.GetOrLoadGear("vuvuzela");
            Check(vuvuTpl.SingleSurfaceMesh.GetSurfaceCount() == 1, "Cut76: expected single-surface Vuvuzela gear mesh.");
            var audioBank = new ProceduralAudioBank(wetMixMode: true);
            Check(audioBank.TryGetStream("vuvuzela_blast", out _), "Cut76: missing vuvuzela_blast stream in ProceduralAudioBank.");
            Check(audioBank.TryGetStream("stadium_goal_horn", out _), "Cut76: missing stadium_goal_horn stream in ProceduralAudioBank.");

            // Verify Tourbillon Vuvuzela steps through Swiss Psalm pitches (Bb3 -> F4 -> Bb4) over firing frames
            var vuvuAudio = new ArenaAudioSystem();
            AddChild(vuvuAudio);
            try
            {
                vuvuAudio.EnsureInitialized();
                var emptyFoot = System.Array.Empty<FootstepPulse>();
                var shotList = new List<ISimEvent>(1)
                {
                    new ShotFiredEvent
                    {
                        IsSpectatorShooter = false,
                        ShooterId = 0,
                        WeaponId = "vuvuzela",
                        WeaponClass = (byte)WeaponVisualClass.ThermalBeam,
                        StartX = camPos.X,
                        StartY = camPos.Y,
                        StartZ = camPos.Z
                    }
                };
                vuvuAudio.UpdateFrame(localSession, shotList, emptyFoot, camPos, 0.01f, 1.0f);
                float pitch0 = vuvuAudio.LastAllocatedPitch;
                vuvuAudio.UpdateFrame(localSession, shotList, emptyFoot, camPos, 0.28f, 1.0f);
                float pitch1 = vuvuAudio.LastAllocatedPitch;
                vuvuAudio.UpdateFrame(localSession, shotList, emptyFoot, camPos, 0.28f, 1.0f);
                float pitch2 = vuvuAudio.LastAllocatedPitch;
                Check(MathF.Abs(pitch0 - 1.0f) < 0.02f, $"Cut76: expected Vuvuzela note 0 Bb3 (~1.00), got {pitch0:F3}");
                Check(MathF.Abs(pitch1 - (349.23f / 233.08f)) < 0.03f, $"Cut76: expected Vuvuzela note 1 F4 (~1.498), got {pitch1:F3}");
                Check(MathF.Abs(pitch2 - 2.0f) < 0.03f, $"Cut76: expected Vuvuzela note 2 Bb4 (~2.000), got {pitch2:F3}");
            }
            finally
            {
                vuvuAudio.QueueFree();
            }

            // Capture screenshot when non-headless
            string outPath = System.Environment.GetEnvironmentVariable("RTD_SMOKE_CUT76_SHOT_PATH")
                ?? @"C:\Users\Meta\.gemini\antigravity\brain\8ede95ac-5249-4823-bf2f-c679ac9a1a67\scratch\cut76\stade_football.png";
            if (!isHeadless)
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outPath)!);
                var img = GetViewport().GetTexture()?.GetImage();
                Check(img is not null, "Cut76: expected non-null viewport image.");
                if (img is not null)
                {
                    var err = img.SavePng(outPath);
                    Check(err == Error.Ok, $"Cut76: failed saving screenshot '{outPath}': {err}");
                    GD.Print($"SMOKE INFO: Saved Cut 76 screenshot {outPath} ({img.GetWidth()}x{img.GetHeight()})");
                }
            }
        }
        finally
        {
            _main.WorldCity.SynchronousStreaming = prevCitySync;
            _main.Streets.SynchronousStreaming = prevStreetSync;
            _main.Camera.GlobalPosition = prevCamPos;
            _main.Camera.GlobalBasis = prevCamBasis;
            _main.Hud.Visible = prevHud;
            _main.SetPhysicsProcess(prevPhysics);
            _main.SetProcess(prevProc);
        }
    }

    private sealed class HiddenRemoteDeathsSession : IClientArenaSession
    {
        private readonly IClientArenaSession _inner;
        public HiddenRemoteDeathsSession(IClientArenaSession inner) => _inner = inner;
        public MatchState ViewState => _inner.ViewState;
        public int LocalContenderId => _inner.LocalContenderId;
        public ContenderState LocalContender => _inner.LocalContender;
        public ClientMatchOutcome LocalOutcome => _inner.LocalOutcome;
        public int LocalDetectedByCount => _inner.LocalDetectedByCount;
        public bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem) => _inner.TryGetLocalContenderContact(contenderId, out mem);
        public bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem) => _inner.TryGetLocalSpectatorContact(spectatorId, out mem);
        public NetworkStatusSnapshot ConnectionStatus => _inner.ConnectionStatus;
        public IReadOnlyList<OrbitalPod> ActivePods => _inner.ActivePods;
        public DropWaveState DropWaveState => _inner.DropWaveState;
        public IReadOnlyList<DropPodLifecycleEvent> PodEvents => _inner.PodEvents;
        public bool IsContenderVisible(int contenderId) => contenderId == _inner.LocalContenderId;
        public bool IsSpectatorVisible(int spectatorId) => false;
        public void BeginRenderFrame(double dt, float physicsAlpha) => _inner.BeginRenderFrame(dt, physicsAlpha);
        public void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick) => _inner.SubmitLocalInput(in input, isPhysicsTick);
        public void DrainSimEvents(List<ISimEvent> dest) => _inner.DrainSimEvents(dest);
        public bool RequestEquipCargo(int cargoIndex, string hardpointId) => _inner.RequestEquipCargo(cargoIndex, hardpointId);
        public bool RequestJettisonCargo(int cargoIndex) => _inner.RequestJettisonCargo(cargoIndex);
        public bool RequestJettisonMounted(string hardpointId) => _inner.RequestJettisonMounted(hardpointId);
        public bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask) => _inner.RequestSetWeaponGroupMask(hardpointId, groupMask);
        public bool RequestToggleChainFireGroup(int groupIndex) => _inner.RequestToggleChainFireGroup(groupIndex);
        public bool RequestAutoAssignWeaponGroups() => _inner.RequestAutoAssignWeaponGroups();
        public void RequestNewMatch(int seed, ArenaMapKind mapKind) => _inner.RequestNewMatch(seed, mapKind);
        public (System.Numerics.Vector3 Pos, System.Numerics.Quaternion Rot, System.Numerics.Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha) => _inner.GetInterpolatedContenderPose(contenderId, alpha);
        public (System.Numerics.Vector3 Pos, System.Numerics.Quaternion Rot, System.Numerics.Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha) => _inner.GetInterpolatedSpectatorPose(spectatorId, alpha);
        public bool TryGetInterpolatedPodPose(int podId, float alpha, out System.Numerics.Vector3 pos, out System.Numerics.Quaternion rot, out System.Numerics.Vector3 vel) => _inner.TryGetInterpolatedPodPose(podId, alpha, out pos, out rot, out vel);
        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap) => _inner.TrySampleInterpolatedWalkerPose(isContender, id, alpha, out snap);
        public int CameraDroneCapacity => _inner.CameraDroneCapacity;
        public int SampleInterpolatedCameraDrones(float alpha, Span<CameraDroneRenderSample> dest) => _inner.SampleInterpolatedCameraDrones(alpha, dest);
        public ClientRayHit CastWorldRayClosest(System.Numerics.Vector3 origin, System.Numerics.Vector3 translation) => _inner.CastWorldRayClosest(origin, translation);
        public ClientRayHit CastStaticWorldRayClosest(System.Numerics.Vector3 origin, System.Numerics.Vector3 translation) => _inner.CastStaticWorldRayClosest(origin, translation);
        public void Dispose() { }
    }
}
