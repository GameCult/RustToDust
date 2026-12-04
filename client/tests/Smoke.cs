using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client.Tests;

/// <summary>
/// Headless Godot smoke test: instantiates Main, drives 60 frames with throttle + fire + crater stamp,
/// verifies terrain tile baking and Ymir physics integration, and exits with code 0 on pass.
/// <c>godot --headless --path client res://tests/Smoke.tscn</c>
/// </summary>
public partial class Smoke : Node
{
    private const double WatchdogSeconds = 60.0;

    private readonly List<string> _failures = new();
    private Main _main = null!;
    private bool _done;

    public override void _Ready() => _ = RunAsync();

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
            AddChild(_main);

            if (_main.Failure is { } failure)
            {
                Check(false, "Main failed to initialize ArenaSession: " + failure);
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

    private async Task RunScenarioAsync()
    {
        Check(Engine.PhysicsTicksPerSecond == 60, $"Expected 60 physics ticks/sec, got {Engine.PhysicsTicksPerSecond}");
        Check((string)ProjectSettings.GetSetting("physics/3d/physics_engine") == "Dummy", "Godot 3D physics_engine is not Dummy");
        Check(!_main.GetWorld3D().Space.IsValid, "Godot should have no active 3D physics space");
        Check(_main.Terrain.BakedTileCount == 64, $"Expected 64 baked terrain tiles, got {_main.Terrain.BakedTileCount}");

        var player = _main.Session.State.Player;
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

        bool isHeadless = DisplayServer.GetName() == "headless";
        int rebakesBefore = _main.Terrain.DirtyRebakes;
        float cpuBefore = _main.Session.State.Terrain.SampleHeight(-96f, -96f);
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
            foreach (var b in _main.Session.State.Terrain.Brushes)
            {
                if (b.Kind == TerrainBrushKind.Mesa || (b.Kind == TerrainBrushKind.DuneRidge && b.HeightDelta > 0f))
                {
                    float h = _main.Session.State.Terrain.SampleHeight(b.X, b.Z);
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

        _main.Session.State.Terrain.StampCrater(-96f, -96f, radius: 5f, depth: 1.4f);
        _main.Terrain.Sync(_main.Session.State.Terrain);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        float cpuAfter = _main.Session.State.Terrain.SampleHeight(-96f, -96f);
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

        _main.SetPhysicsProcess(true);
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
}
