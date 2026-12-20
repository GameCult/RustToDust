using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client.Tests;

/// <summary>
/// Standalone Cut 21b calibration verifier for Sion trees, furrowed bark PBR,
/// 1152x1152 linear octahedral impostors, and clumped meadow ground cover.
/// Strictly disjoint from <see cref="Smoke"/>.
/// </summary>
public partial class FoliageCalibrationVerify : Node
{
    private const double WatchdogSeconds = 120.0;
    private const long MaxTreesDirBytes = 37_748_736L; // Cut F3 budget: trees/ + trees_sion.bin <= 36.0 MiB (14x2 1152px impostors + enriched 21 GLBs)

    private readonly List<string> _failures = new();
    private Main _main = null!;
    private bool _done;

    public override void _Ready()
    {
        int masterBus = AudioServer.GetBusIndex("Master");
        if (masterBus >= 0)
        {
            AudioServer.SetBusMute(masterBus, true);
        }
        _ = RunAsync();
    }

    public override void _Process(double delta)
    {
        if (!_done && Time.GetTicksMsec() > WatchdogSeconds * 1000.0)
        {
            Check(false, $"FoliageCalibrationVerify watchdog timed out after {WatchdogSeconds}s");
            Finish();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            _main = GD.Load<PackedScene>("res://Main.tscn").Instantiate<Main>();
            _main.InitialMapKindOverride = ArenaMapKind.Sion;
            _main.InitialSkipDropOverride = true;
            AddChild(_main);

            if (_main.Failure is { } failure)
            {
                Check(false, "Main failed to initialize Sion: " + failure);
            }
            else
            {
                await VerifyAsync();
            }
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
        }

        Finish();
    }

    private async Task VerifyAsync()
    {
        for (int i = 0; i < 4; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        var state = _main.Session.ViewState;
        Check(state.MapKind == ArenaMapKind.Sion && state.SionMap is not null, "Expected Sion map loaded");
        var sion = state.SionMap!;

        // 1. Asset disk budget check
        string treesDir = Path.Combine(sion.DirectoryPath, "trees");
        string treesBin = Path.Combine(sion.DirectoryPath, "trees_sion.bin");
        long treesBytes = 0;
        foreach (string f in Directory.EnumerateFiles(treesDir, "*", SearchOption.AllDirectories))
        {
            treesBytes += new FileInfo(f).Length;
        }
        long treesPlusBin = treesBytes + (File.Exists(treesBin) ? new FileInfo(treesBin).Length : 0L);
        Check(treesPlusBin <= MaxTreesDirBytes,
            $"Expected trees/ + trees_sion.bin <= {MaxTreesDirBytes:N0} B, got {treesPlusBin:N0} B (trees/={treesBytes:N0} B)");

        // 2. Archetype count, vertex colors, calibrated gains, and bark normal bindings
        Check(_main.Foliage.Visible && _main.Foliage.IsBuilt, "Expected FoliageRenderer visible and built on Sion");
        Check(_main.Foliage.ArchetypeCount == 21, $"Expected 21 Sion tree archetypes, got {_main.Foliage.ArchetypeCount}");
        Check(_main.Foliage.VerifyAllLodsHaveVertexColor(out string colorErr),
            $"Expected all 21 archetypes LOD0/1/2 to preserve COLOR wind gradient: {colorErr}");

        for (int a = 0; a < _main.Foliage.ArchetypeCount; a++)
        {
            Check(_main.Foliage.TryGetArchetypeCalibration(
                    a,
                    out string slug,
                    out Color leafTint,
                    out float leafGain,
                    out float impGain,
                    out bool hasBarkNormal),
                $"Failed reading archetype {a} calibration");

            Check(leafGain >= 0.95f && leafGain <= 1.05f,
                $"Archetype '{slug}' leaf_albedo_gain={leafGain:F2} out of calibrated [0.95..1.05] range");
            Check(impGain >= 0.95f && impGain <= 1.05f,
                $"Archetype '{slug}' impostor albedo_gain={impGain:F2} out of calibrated [0.95..1.05] range");
            Check(hasBarkNormal, $"Archetype '{slug}' missing bark_furrow_normal.png binding");

            // Calibrated Late-Summer Valais olive-emerald tint guard (blocks neon #4cff4c regression)
            Check(leafTint.G <= 0.52f && (leafTint.G - leafTint.R) <= 0.16f,
                $"Archetype '{slug}' leafTint=({leafTint.R:F2},{leafTint.G:F2},{leafTint.B:F2}) exceeds Valais olive-emerald chroma cap");
        }

        if (DisplayServer.GetName() == "headless")
        {
            GD.Print($"FOLIAGE_VERIFY INFO: Headless calibration passed (treesBytes={treesBytes:N0} B)");
            return;
        }

        // 3. Live Vulkan 1920x1080 captures & neon-pixel + GroundCover GPU timing checks
        string outDir = System.Environment.GetEnvironmentVariable("RTD_CUT21B_CAPTURE_DIR") ?? @"F:\Temp";
        Directory.CreateDirectory(outDir);

        _main.Hud.Visible = false;
        _main.SetProcess(false);
        _main.SetPhysicsProcess(false);

        if (_main.Atmosphere.GroundCoverEffect is { } gc)
        {
            gc.ProfilingEnabled = true;
        }
        RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);

        // Find a mature accessible Platanus or Quercus tree in Old Town / park for close-up bark + root-flare + canopy shot
        Vector3 closeupCam = new(-248f, 38f, -195f);
        Vector3 closeupLook = new(-255f, 38f, -203f);
        if (TryFindCloseupTreePose(sion, state.Terrain, out Vector3 foundCam, out Vector3 foundLook, out string foundTreeInfo))
        {
            closeupCam = foundCam;
            closeupLook = foundLook;
            GD.Print($"FOLIAGE_VERIFY INFO: Close-up tree selected: {foundTreeInfo}");
        }

        (string FileName, Vector3 CamPos, Vector3 LookPt, bool CheckNeon)[] shots =
        {
            ("cut21b_cathedrale_trees.png", new Vector3(-210f, 82f, -165f), new Vector3(-273f, 55f, -243f), true),
            ("cut21b_pont_chandoline_meadow_poplars.png", new Vector3(35f, 22f, 745f), new Vector3(195f, 16f, 820f), true),
            ("cut21b_closeup_tree_bark.png", closeupCam, closeupLook, true),
        };

        double maxGroundCoverMs = 0.0;
        double pontMeadowGpuMs = 0.0;
        float elapsed = 1.0f;
        for (int sIdx = 0; sIdx < shots.Length; sIdx++)
        {
            var shot = shots[sIdx];
            _main.Camera.GlobalPosition = shot.CamPos;
            _main.Camera.LookAt(shot.LookPt, Vector3.Up);
            // Sync twice across a frame boundary so Godot frustum updates cleanly before capture
            _main.Terrain.UpdateTileLod(shot.CamPos);
            _main.Terrain.Sync(state.Terrain, sion);
            _main.WorldCity.Sync(state, shot.CamPos);
            _main.Streets.Sync(state, _main.Terrain, shot.CamPos);
            _main.Foliage.Sync(state, shot.CamPos);
            _main.Props.Sync(state, shot.CamPos);
            _main.GroundCover.Sync(_main.Terrain, sion, _main.Atmosphere, shot.CamPos, elapsed);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            _main.Terrain.UpdateTileLod(shot.CamPos);
            _main.Terrain.Sync(state.Terrain, sion);
            _main.WorldCity.Sync(state, shot.CamPos);
            _main.Foliage.Sync(state, shot.CamPos);
            _main.GroundCover.Sync(_main.Terrain, sion, _main.Atmosphere, shot.CamPos, elapsed + 0.02f);

            // Step enough frames on shot 0..2 (>= 44 total frames) so GroundCoverCompositorEffect
            // passes _frameCounter >= 24 && (_frameCounter & 7) == 0 + timestamp readback!
            int settleFrames = sIdx == 1 ? 30 : 12;
            double shotGpuMs = 0.0;
            for (int f = 0; f < settleFrames; f++)
            {
                elapsed += 0.016f;
                _main.GroundCover.Sync(_main.Terrain, sion, _main.Atmosphere, shot.CamPos, elapsed);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                if (_main.Atmosphere.GroundCoverEffect is { } gce && gce.LastTotalGpuMs > 0.0)
                {
                    shotGpuMs = gce.LastTotalGpuMs;
                    maxGroundCoverMs = Math.Max(maxGroundCoverMs, gce.LastTotalGpuMs);
                }
            }
            if (sIdx == 1)
            {
                pontMeadowGpuMs = shotGpuMs;
            }

            Image? img = GetViewport().GetTexture()?.GetImage();
            Check(img is not null, $"Viewport capture returned null for {shot.FileName}");
            if (img is not null)
            {
                string fullPath = Path.Combine(outDir, shot.FileName);
                Error err = img.SavePng(fullPath);
                Check(err == Error.Ok, $"Failed saving {fullPath}: {err}");

                if (shot.CheckNeon)
                {
                    AnalyzeCanopyPixels(img, out int neonAcidPixels, out int greenPixels, out float maxGreenExcess, out float meanGreenLum);
                    GD.Print(
                        $"FOLIAGE_VERIFY CAPTURE: {shot.FileName} ({img.GetWidth()}x{img.GetHeight()}) " +
                        $"greenPx={greenPixels} neonAcidPx={neonAcidPixels} max(G-R)={maxGreenExcess:F3} meanGreenLum={meanGreenLum:F3} gpuMs={shotGpuMs:F3}");
                    Check(neonAcidPixels == 0,
                        $"Detected {neonAcidPixels} radioactive neon green pixels (G>0.62 && G-R>0.24 && G-B>0.30) in {shot.FileName} (max(G-R)={maxGreenExcess:F3})");
                    Check(maxGreenExcess <= 0.28f,
                        $"Excessive neon green chroma max(G-R)={maxGreenExcess:F3} > 0.28 in {shot.FileName}");
                }
            }
        }

        // 4. Live OvercastFog parity proof (verifies PostOpaque ground cover washes smoothly into pale valley mist matching terrain/poplars,
        //    with zero near-black charcoal understory blobs under poplars)
        _main.Atmosphere.SnapWeather(WeatherPresets.OvercastFog);
        Vector3 fogCam = new(35f, 22f, 745f);
        Vector3 fogLook = new(195f, 16f, 820f);
        _main.Camera.GlobalPosition = fogCam;
        _main.Camera.LookAt(fogLook, Vector3.Up);
        _main.Terrain.UpdateTileLod(fogCam);
        _main.Terrain.Sync(state.Terrain, sion);
        _main.WorldCity.Sync(state, fogCam);
        _main.Streets.Sync(state, _main.Terrain, fogCam);
        _main.Foliage.Sync(state, fogCam);
        _main.Props.Sync(state, fogCam);
        _main.GroundCover.Sync(_main.Terrain, sion, _main.Atmosphere, fogCam, elapsed + 0.1f);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _main.Terrain.UpdateTileLod(fogCam);
        for (int f = 0; f < 8; f++)
        {
            elapsed += 0.016f;
            _main.GroundCover.Sync(_main.Terrain, sion, _main.Atmosphere, fogCam, elapsed);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (_main.Atmosphere.GroundCoverEffect is { } gce && gce.LastTotalGpuMs > 0.0)
            {
                maxGroundCoverMs = Math.Max(maxGroundCoverMs, gce.LastTotalGpuMs);
            }
        }
        Image? fogImg = GetViewport().GetTexture()?.GetImage();
        Check(fogImg is not null, "Viewport capture returned null for cut21b_pont_chandoline_overcast_fog.png");
        if (fogImg is not null)
        {
            string fogPath = Path.Combine(outDir, "cut21b_pont_chandoline_overcast_fog.png");
            Error err = fogImg.SavePng(fogPath);
            Check(err == Error.Ok, $"Failed saving {fogPath}: {err}");
            AnalyzeCanopyPixels(fogImg, out int fogNeon, out int fogGreen, out float fogMaxGr, out float fogMeanLum);
            AnalyzeRegionLuminance(fogImg, 0.15f, 0.85f, 0.58f, 0.90f, out float meadowR, out float meadowG, out float meadowB, out int charcoalPx);
            GD.Print(
                $"FOLIAGE_VERIFY CAPTURE: cut21b_pont_chandoline_overcast_fog.png ({fogImg.GetWidth()}x{fogImg.GetHeight()}) " +
                $"greenPx={fogGreen} neonAcidPx={fogNeon} max(G-R)={fogMaxGr:F3} meanGreenLum={fogMeanLum:F3} " +
                $"meadowRGB=({meadowR * 255f:F1},{meadowG * 255f:F1},{meadowB * 255f:F1}) charcoalPx={charcoalPx}");
            Check(fogNeon == 0 && fogMaxGr <= 0.16f,
                $"Expected heavy OvercastFog to wash ground cover into mist (max(G-R) <= 0.16), got max(G-R)={fogMaxGr:F3}, neon={fogNeon}");
            Check(meadowG * 255f >= 50f && MathF.Abs(meadowB - meadowG) * 255f <= 14f,
                $"Expected OvercastFog meadow G >= 50 sRGB and neutral mist (|B-G| <= 14, no cyan frost), got ({meadowR * 255f:F1},{meadowG * 255f:F1},{meadowB * 255f:F1})");
            Check(charcoalPx <= 400,
                $"Expected <= 400 near-black charcoal understory pixels in OvercastFog, got {charcoalPx}");
        }

        // 5. Live NightClear parity proof (verifies zero midnight fog glow & zero bright green bush clumps: mean sRGB < 35)
        _main.Atmosphere.SnapWeather(WeatherPresets.NightClear);
        for (int f = 0; f < 12; f++)
        {
            elapsed += 0.016f;
            _main.GroundCover.Sync(_main.Terrain, sion, _main.Atmosphere, fogCam, elapsed);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Image? nightImg = GetViewport().GetTexture()?.GetImage();
        Check(nightImg is not null, "Viewport capture returned null for cut21b_pont_chandoline_night_clear.png");
        if (nightImg is not null)
        {
            string nightPath = Path.Combine(outDir, "cut21b_pont_chandoline_night_clear.png");
            Error err = nightImg.SavePng(nightPath);
            Check(err == Error.Ok, $"Failed saving {nightPath}: {err}");
            AnalyzeRegionLuminance(nightImg, 0.10f, 0.90f, 0.55f, 0.92f, out float nR, out float nG, out float nB, out _);
            int nightBrightGreenPx = CountNightGlowingGreenPixels(nightImg, 0.0f, 1.0f, 0.45f, 1.0f);
            float nightMeanSrgb = (0.2126f * nR + 0.7152f * nG + 0.0722f * nB) * 255f;
            GD.Print($"FOLIAGE_VERIFY CAPTURE: cut21b_pont_chandoline_night_clear.png meadowRGB=({nR * 255f:F1},{nG * 255f:F1},{nB * 255f:F1}) meanLumSrgb={nightMeanSrgb:F1} brightGreenPx={nightBrightGreenPx}");
            Check(nightMeanSrgb < 35f,
                $"Expected NightClear meadow mean sRGB < 35 (zero midnight glow), got {nightMeanSrgb:F1}");
            Check(nightBrightGreenPx == 0,
                $"Detected {nightBrightGreenPx} glowing green bush/grass pixels at night (G>0.28 && G-R>0.08)");
        }
        _main.Atmosphere.SnapWeather(WeatherPresets.ClearAlpine);

        // 6. Real Vulkan GPU timestamp gate (must genuinely measure > 0.0 ms, never silently skip!)
        GD.Print($"FOLIAGE_VERIFY INFO: GroundCover GPU time: meadow={pontMeadowGpuMs:F3} ms, max={maxGroundCoverMs:F3} ms (treesBytes={treesBytes:N0} B, total={treesPlusBin:N0} B)");
        Check(pontMeadowGpuMs > 0.0 && pontMeadowGpuMs <= 1.20,
            $"Expected measured Pont-de-Chandoline meadow GroundCover GPU pass in (0.0 .. 1.20] ms on GTX 1070, got {pontMeadowGpuMs:F3} ms");
        Check(maxGroundCoverMs > 0.0 && maxGroundCoverMs <= 1.80,
            $"Expected worst-case closeup GroundCover GPU pass in (0.0 .. 1.80] ms on GTX 1070, got {maxGroundCoverMs:F3} ms");

        // 7. GroundCoverRenderer.SetActive(false) persistence check across Sync
        _main.GroundCover.SetActive(false);
        _main.GroundCover.Sync(_main.Terrain, sion, _main.Atmosphere, fogCam, elapsed + 0.1f);
        Check(!_main.GroundCover.Visible, "Expected GroundCoverRenderer.SetActive(false) to persist across Sync()");
        _main.GroundCover.SetActive(true);
    }

    private static bool TryFindCloseupTreePose(
        SionMapData sion,
        TerrainField terrain,
        out Vector3 camPos,
        out Vector3 lookPt,
        out string info)
    {
        camPos = Vector3.Zero;
        lookPt = Vector3.Zero;
        info = string.Empty;

        // Prefer a mature Platanus, Quercus, or Pinus on relatively flat ground with clear sightline from the sunlit south/southeast
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < sion.Trees.Count; i++)
            {
                var t = sion.Trees.Trees[i];
                if (t.Variant == 2) continue;
                bool preferredSpecies = pass == 0
                    ? (t.Species is SionTreeSpecies.PlatanusAcerifolia or SionTreeSpecies.PlatanusMonumental)
                    : (t.Species is SionTreeSpecies.QuercusPubescens or SionTreeSpecies.PinusSylvestris or SionTreeSpecies.PopulusNigra);
                if (!preferredSpecies) continue;
                if (t.HeightM < 12f || t.HeightM > 23f || t.TrunkRadiusM < 0.30f) continue;
                if (MathF.Abs(t.X) > 650f || MathF.Abs(t.Z) > 650f) continue;

                var (_, ny, _) = terrain.SampleNormal(t.X, t.Z);
                if (ny < 0.96f) continue;

                // Place camera 7.5m southwest (front-lit by Alpine sun) looking at root flare, furrowed bark, and sunlit lower canopy
                float cx = t.X - 4.8f;
                float cz = t.Z + 5.8f;
                if (sion.IsInsideAnyBuildingXz(cx, cz, 4.0f) || sion.IsInsideAnyBuildingXz(t.X - 2.4f, t.Z + 2.9f, 2.5f))
                {
                    continue;
                }

                bool blockedByNeighbor = false;
                for (int j = 0; j < sion.Trees.Count; j++)
                {
                    if (j == i) continue;
                    var o = sion.Trees.Trees[j];
                    float dCamSq = (o.X - cx) * (o.X - cx) + (o.Z - cz) * (o.Z - cz);
                    float dMidSq = (o.X - (t.X - 2.4f)) * (o.X - (t.X - 2.4f)) + (o.Z - (t.Z + 2.9f)) * (o.Z - (t.Z + 2.9f));
                    if (dCamSq < 20f || dMidSq < 12f)
                    {
                        blockedByNeighbor = true;
                        break;
                    }
                }
                if (blockedByNeighbor) continue;

                float camGround = terrain.SampleHeight(cx, cz);
                float treeGround = terrain.SampleHeight(t.X, t.Z);
                if (MathF.Abs(camGround - treeGround) > 1.4f) continue;

                camPos = new Vector3(cx, camGround + 2.1f, cz);
                lookPt = new Vector3(t.X, treeGround + MathF.Min(t.HeightM * 0.24f, 3.6f), t.Z);
                info = $"{t.Species} id={t.TreeId} pos=({t.X:F1},{treeGround:F1},{t.Z:F1}) h={t.HeightM:F1}m r={t.TrunkRadiusM:F2}m";
                return true;
            }
        }
        return false;
    }

    private static void AnalyzeCanopyPixels(
        Image img,
        out int neonAcidPixels,
        out int greenPixels,
        out float maxGreenExcess,
        out float meanGreenLum)
    {
        neonAcidPixels = 0;
        greenPixels = 0;
        maxGreenExcess = 0f;
        double greenLumSum = 0.0;

        int w = img.GetWidth();
        int h = img.GetHeight();
        // Sample every 2nd pixel across full frame for deterministic fast audit
        for (int y = 0; y < h; y += 2)
        {
            for (int x = 0; x < w; x += 2)
            {
                Color c = img.GetPixel(x, y);
                float gMinusR = c.G - c.R;
                float gMinusB = c.G - c.B;
                if (gMinusR > 0.04f && gMinusB > 0.05f && c.G > 0.10f)
                {
                    greenPixels++;
                    greenLumSum += 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
                    if (gMinusR > maxGreenExcess)
                    {
                        maxGreenExcess = gMinusR;
                    }
                    if (c.G > 0.62f && gMinusR > 0.24f && gMinusB > 0.30f)
                    {
                        neonAcidPixels++;
                    }
                }
            }
        }

        meanGreenLum = greenPixels > 0 ? (float)(greenLumSum / greenPixels) : 0f;
    }

    private static void AnalyzeRegionLuminance(
        Image img,
        float x0Frac,
        float x1Frac,
        float y0Frac,
        float y1Frac,
        out float meanR,
        out float meanG,
        out float meanB,
        out int charcoalPixels)
    {
        int w = img.GetWidth();
        int h = img.GetHeight();
        int x0 = Math.Clamp((int)(w * x0Frac), 0, w - 1);
        int x1 = Math.Clamp((int)(w * x1Frac), x0 + 1, w);
        int y0 = Math.Clamp((int)(h * y0Frac), 0, h - 1);
        int y1 = Math.Clamp((int)(h * y1Frac), y0 + 1, h);

        double sr = 0.0, sg = 0.0, sb = 0.0;
        int n = 0;
        charcoalPixels = 0;
        for (int y = y0; y < y1; y += 2)
        {
            for (int x = x0; x < x1; x += 2)
            {
                Color c = img.GetPixel(x, y);
                sr += c.R;
                sg += c.G;
                sb += c.B;
                n++;
                if (c.R < 0.11f && c.G < 0.13f && c.B < 0.12f)
                {
                    charcoalPixels++;
                }
            }
        }
        meanR = n > 0 ? (float)(sr / n) : 0f;
        meanG = n > 0 ? (float)(sg / n) : 0f;
        meanB = n > 0 ? (float)(sb / n) : 0f;
    }

    private static int CountNightGlowingGreenPixels(Image img, float x0Frac, float x1Frac, float y0Frac, float y1Frac)
    {
        int w = img.GetWidth();
        int h = img.GetHeight();
        int x0 = Math.Clamp((int)(w * x0Frac), 0, w - 1);
        int x1 = Math.Clamp((int)(w * x1Frac), x0 + 1, w);
        int y0 = Math.Clamp((int)(h * y0Frac), 0, h - 1);
        int y1 = Math.Clamp((int)(h * y1Frac), y0 + 1, h);

        int count = 0;
        for (int y = y0; y < y1; y += 2)
        {
            for (int x = x0; x < x1; x += 2)
            {
                Color c = img.GetPixel(x, y);
                if (c.G > 0.28f && (c.G - c.R) > 0.08f && (c.G - c.B) > 0.05f)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private void Check(bool condition, string message)
    {
        if (!condition)
        {
            _failures.Add(message);
            GD.PrintErr("FOLIAGE_VERIFY FAIL: " + message);
        }
    }

    private void Finish()
    {
        if (_done) return;
        _done = true;

        if (_failures.Count == 0)
        {
            GD.Print("FOLIAGE_VERIFY PASS");
            GetTree().Quit(0);
        }
        else
        {
            GD.PrintErr($"FOLIAGE_VERIFY FAILED ({_failures.Count} check(s))");
            GetTree().Quit(1);
        }
    }
}
