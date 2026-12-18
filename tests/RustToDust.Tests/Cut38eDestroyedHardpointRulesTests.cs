using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Core.Audio;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests;

public sealed class Cut38eDestroyedHardpointRulesTests
{
    private static (int X, int Y, float LocalRight, float LocalForward, float LocalHeightNorm) IsolateLastOperationalCell(
        ChassisGrid grid,
        HardpointSpec hp)
    {
        int targetX = -1;
        int targetY = -1;
        for (int dy = 0; dy < hp.Height; dy++)
        {
            for (int dx = 0; dx < hp.Width; dx++)
            {
                int cx = hp.X + dx;
                int cy = hp.Y + dy;
                if (!grid.Spec.IsActive(cx, cy))
                {
                    continue;
                }
                if (targetX < 0)
                {
                    targetX = cx;
                    targetY = cy;
                }
                else
                {
                    grid.Armor[cx, cy] = 0f;
                }
            }
        }

        Assert.True(targetX >= 0, $"Hardpoint {hp.Id} had no active cell.");
        float localRight = ((float)targetX / Math.Max(1, grid.Spec.Width - 1)) * 2f - 1f;
        float localForward = 1f - ((float)targetY / Math.Max(1, grid.Spec.Height - 1)) * 2f;
        float localHeightNorm = 1f - ((float)targetY / Math.Max(1, grid.Spec.Height - 1));
        return (targetX, targetY, localRight, localForward, localHeightNorm);
    }

    [Fact]
    public void ApplyHit_StrippingHardpoint_DestroysMountedModuleImmediately_AndBlocksBoltingUntilRepaired()
    {
        var state = new MatchState(seed: 38501, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
        var c = state.Contenders[0];
        c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);
        var grid = c.Grid;

        var wepHp = grid.Spec.Hardpoints.First(h => ChassisGrid.CanFit(h, Catalog.Autocannon));
        Assert.True(grid.TryMount(Catalog.Autocannon, wepHp.Id, grantNewArmorDelta: false));
        Assert.NotNull(grid.GetMountedOn(wepHp.Id));

        var (tx, ty, lr, lf, lh) = IsolateLastOperationalCell(grid, wepHp);
        float cellArmor = grid.Armor[tx, ty];
        int dropsBefore = state.GroundDrops.Count;

        // Fatal strip hit on last backing cell: module is destroyed immediately, not left mounted, not dropped as salvage
        var hit = grid.ApplyHit(lr, lf, lh, cellArmor + 5f, 0f);
        Assert.Equal(1, hit.ComponentsDestroyed);
        Assert.False(grid.IsHardpointOperational(wepHp));
        Assert.Null(grid.GetMountedOn(wepHp.Id));
        Assert.Equal(dropsBefore, state.GroundDrops.Count);

        // TryMount, TryEquipFromCargo, FindFirstEmptyCompatibleHardpoint, and TryQuickBoltOrCargo all reject/skip destroyed slot
        Assert.False(grid.TryMount(Catalog.Mg762, wepHp.Id));
        Assert.Null(grid.GetMountedOn(wepHp.Id));

        grid.Cargo.Clear();
        Assert.True(grid.TryAddCargo(Catalog.Mg762));
        Assert.False(grid.TryEquipFromCargo(0, wepHp.Id));
        Assert.Single(grid.Cargo);
        Assert.Null(grid.GetMountedOn(wepHp.Id));

        // Fill/keep other compatible weapon slots occupied so FindFirstEmptyCompatibleHardpoint must return null
        foreach (var otherHp in grid.Spec.Hardpoints)
        {
            if (otherHp.Id != wepHp.Id && otherHp.Kind == HardpointKind.Weapon && grid.GetMountedOn(otherHp.Id) is null)
            {
                grid.TryMount(Catalog.Mg762, otherHp.Id, grantNewArmorDelta: false);
            }
        }
        Assert.Null(grid.FindFirstEmptyCompatibleHardpoint(Catalog.Mg762));

        grid.Cargo.Clear();
        Assert.True(grid.TryQuickBoltOrCargo(Catalog.Mg762, out string? boltedHp));
        Assert.Null(boltedHp);
        Assert.Null(grid.GetMountedOn(wepHp.Id));
        Assert.Single(grid.Cargo);
    }

    [Fact]
    public void ApplyHit_StrippingEngineAndRadiator_RemovesModulesAndMaintainsCoherentSimState()
    {
        var grid = new ChassisGrid(Catalog.Paladin);
        var engHp = grid.Spec.Hardpoints.First(h => h.Kind == HardpointKind.Engine);
        var radHp = grid.Spec.Hardpoints.First(h => h.Kind == HardpointKind.Radiator);
        Assert.True(grid.TryMount(Catalog.NobleCore, engHp.Id, grantNewArmorDelta: false));
        Assert.True(grid.TryMount(Catalog.GoldRadiator, radHp.Id, grantNewArmorDelta: false));

        float thrustBefore = grid.ComputeDriveThrust();

        var (ex, ey, elr, elf, elh) = IsolateLastOperationalCell(grid, engHp);
        var engHit = grid.ApplyHit(elr, elf, elh, grid.Armor[ex, ey] + 10f, 0f);
        Assert.Equal(1, engHit.ComponentsDestroyed);
        Assert.Null(grid.GetMountedOn(engHp.Id));
        Assert.False(grid.IsHardpointOperational(engHp));
        Assert.True(grid.ComputeDriveThrust() < thrustBefore);

        var (rx, ry, rlr, rlf, rlh) = IsolateLastOperationalCell(grid, radHp);
        var radHit = grid.ApplyHit(rlr, rlf, rlh, grid.Armor[rx, ry] + 10f, 0f);
        Assert.Equal(1, radHit.ComponentsDestroyed);
        Assert.Null(grid.GetMountedOn(radHp.Id));
        Assert.False(grid.IsHardpointOperational(radHp));

        // StepHeat & telemetry remain finite and coherent after Engine + Radiator removal
        grid.StepHeat(0.1f);
        Assert.True(float.IsFinite(grid.ComputeDriveThrust()));
        Assert.True(float.IsFinite(grid.ComputeMaxThermalRatio()));
    }

    [Fact]
    public void FieldRepair_SlowPatchAndInstantCoreKit_RestoreEmptyOperationalFrameWithoutResurrectingDestroyedModule()
    {
        foreach (var repairKind in new[] { FieldRepairKind.SlowPatch, FieldRepairKind.InstantCoreKit })
        {
            var state = new MatchState(seed: 38502 + (int)repairKind, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);

            var wepHp = c.Grid.Spec.Hardpoints.First(h => ChassisGrid.CanFit(h, Catalog.Autocannon));
            Assert.True(c.Grid.TryMount(Catalog.Autocannon, wepHp.Id, grantNewArmorDelta: false));

            var (tx, ty, lr, lf, lh) = IsolateLastOperationalCell(c.Grid, wepHp);
            var hit = c.Grid.ApplyHit(lr, lf, lh, c.Grid.Armor[tx, ty] + 10f, 0f);
            Assert.Equal(1, hit.ComponentsDestroyed);
            Assert.False(c.Grid.IsHardpointOperational(wepHp));
            Assert.Null(c.Grid.GetMountedOn(wepHp.Id));

            // Repair via SlowPatch HoT or InstantCoreKit
            state.ApplyFieldRepair(c, repairKind);
            if (repairKind == FieldRepairKind.SlowPatch)
            {
                for (int t = 0; t < 30; t++)
                {
                    state.StepFieldRepairs(0.1f);
                }
            }

            // Hardpoint is operational again, STILL EMPTY (never resurrected Autocannon), and accepts a newly bolted module
            Assert.True(c.Grid.IsHardpointOperational(wepHp));
            Assert.Null(c.Grid.GetMountedOn(wepHp.Id));

            c.Grid.Cargo.Clear();
            Assert.True(c.Grid.TryAddCargo(Catalog.Mg762));
            Assert.True(state.TryEquipCargo(0, 0, wepHp.Id));
            Assert.Equal(Catalog.Mg762.Id, c.Grid.GetMountedOn(wepHp.Id)?.Spec.Id);
        }
    }

    [Fact]
    public void HardpointLossTracker_FiresOnSoloStrip_AndNeverFalseFiresOnJettisonCargoSwapChassisSwapOrRespawn()
    {
        var state = new MatchState(seed: 38503, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
        var c = state.Contenders[0];
        c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);

        var wepHps = c.Grid.Spec.Hardpoints.Where(h => ChassisGrid.CanFit(h, Catalog.Autocannon)).Take(2).ToArray();
        Assert.Equal(2, wepHps.Length);
        Assert.True(c.Grid.TryMount(Catalog.Autocannon, wepHps[0].Id, grantNewArmorDelta: false));
        Assert.True(c.Grid.TryMount(Catalog.GildedLance, wepHps[1].Id, grantNewArmorDelta: false));

        var tracker = new HardpointLossTracker();
        // Initial seed returns false
        Assert.False(tracker.Poll(c, out _, out _));

        // 1. Voluntary jettison on operational hardpoint -> MUST NOT trigger
        Assert.True(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: wepHps[0].Id));
        Assert.False(tracker.Poll(c, out _, out _));

        // 2. Cargo swap on operational hardpoint -> MUST NOT trigger
        c.Grid.Cargo.Clear();
        Assert.True(c.Grid.TryAddCargo(Catalog.Mg762));
        Assert.True(state.TryEquipCargo(0, 0, wepHps[1].Id));
        Assert.False(tracker.Poll(c, out _, out _));

        // 3. Chassis swap -> MUST NOT trigger
        c.Grid.SwapChassis(Catalog.Jackal, initialArmorRatio: 1.0f);
        Assert.False(tracker.Poll(c, out _, out _));

        // 4. Respawn transition (dead -> alive) -> MUST NOT trigger
        c.Lifecycle = ContenderLifecycle.WaitingForRespawnWave;
        Assert.False(tracker.Poll(c, out _, out _));
        c.Lifecycle = ContenderLifecycle.Active;
        c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);
        var targetHp = c.Grid.Spec.Hardpoints.First(h => ChassisGrid.CanFit(h, Catalog.GildedLance));
        Assert.True(c.Grid.TryMount(Catalog.GildedLance, targetHp.Id, grantNewArmorDelta: false));
        Assert.False(tracker.Poll(c, out _, out _));

        // 5. Real hardpoint strip via ApplyHit -> MUST fire once with module name and hardpoint id
        var (tx, ty, lr, lf, lh) = IsolateLastOperationalCell(c.Grid, targetHp);
        var hit = c.Grid.ApplyHit(lr, lf, lh, c.Grid.Armor[tx, ty] + 5f, 0f);
        Assert.Equal(1, hit.ComponentsDestroyed);

        Assert.True(tracker.Poll(c, out string? modName, out string? hpId));
        Assert.Equal(Catalog.GildedLance.Name, modName);
        Assert.Equal(targetHp.Id, hpId);

        // Subsequent poll does not re-fire
        Assert.False(tracker.Poll(c, out _, out _));
    }

    [Fact]
    public void RealUdpLoopback_ArenaSessionApplyHitToTarget_ReplicatesDestroyedHardpointAndTriggersRemoteTracker()
    {
        using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 38504, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
        var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
        using var client = new RemoteArenaSession(ep, host.LocalPeerId, "LossPilot");

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 200 && !client.IsJoined; i++)
        {
            nowMs += 16;
            host.StepOnce(nowMs);
            client.BeginRenderFrame(1.0 / 60.0, 1f);
            Thread.Sleep(2);
        }
        Assert.True(client.IsJoined, "Client should join ServerMatchHost");

        int slot = client.LocalContenderId;
        var serverContender = host.Session.State.Contenders[slot];
        if (serverContender.IsInDropPod)
        {
            serverContender.ActivePodId = null;
            serverContender.Lifecycle = ContenderLifecycle.Active;
        }
        serverContender.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);
        var targetHp = serverContender.Grid.Spec.Hardpoints.First(h => ChassisGrid.CanFit(h, Catalog.GildedLance));
        serverContender.Grid.Mounted.RemoveAll(m => m.HardpointId == targetHp.Id);
        Assert.True(serverContender.Grid.TryMount(Catalog.GildedLance, targetHp.Id, grantNewArmorDelta: false));
        serverContender.LoadoutVersion++;
        host.Session.State.NotifyLoadoutChanged(serverContender);
        host.Session.SetContenderPose(slot, serverContender.X, serverContender.Z, 0f);

        for (int t = 0; t < 25; t++)
        {
            client.SubmitLocalInput(new PlayerInput(0f, 0f, serverContender.X, serverContender.Z + 20f, false, false, true), true);
            nowMs += 16;
            host.StepOnce(nowMs);
            client.BeginRenderFrame(1.0 / 60.0, 1f);
            Thread.Sleep(2);
        }

        Assert.Equal(Catalog.GildedLance.Id, client.LocalContender.Grid.GetMountedOn(targetHp.Id)?.Spec.Id);
        var remoteTracker = new HardpointLossTracker();
        Assert.False(remoteTracker.Poll(client.LocalContender, out _, out _));

        // Leave only 1 operational cell on targetHp with low armor so a single ApplyDirectHit strips it
        var (tx, ty, _, _, _) = IsolateLastOperationalCell(serverContender.Grid, targetHp);
        serverContender.Grid.Armor[tx, ty] = 5f;
        serverContender.DamageVersion++;

        // Aim direct hit at the cell world position or center of target
        var sink = (IOrdnanceTargetSink)host.Session;
        ulong targetStable = ArenaSession.ContenderStableIdBase + (ulong)slot;
        int loadoutVerBefore = serverContender.LoadoutVersion;

        // Isolate all cells of the chassis except (tx, ty) or directly strip via ApplyDirectHit hitting (tx, ty):
        // To guarantee ResolveHitCell lands on (tx, ty), zero out all other cells on the chassis except (tx, ty)
        // or compute exact local hit point matching ComputeLocalHitCoords.
        var spec = serverContender.Grid.Spec;
        float normX = ((float)tx / Math.Max(1, spec.Width - 1)) * 2f - 1f;
        float normY = 1f - ((float)ty / Math.Max(1, spec.Height - 1));
        float worldHitX = serverContender.X - normX * spec.HalfWidth;
        float worldHitY = serverContender.Y - spec.HalfHeight + normY * (spec.HalfHeight * 2f);
        float worldHitZ = serverContender.Z + spec.HalfLength;

        sink.ApplyDirectHit(
            targetStable,
            (worldHitX, worldHitY, worldHitZ),
            new Vector3(0f, 0f, -1f),
            new Vector3(serverContender.X, serverContender.Y, serverContender.Z + 30f),
            WeaponVisualClass.Autocannon,
            Catalog.Autocannon.Id,
            isAirburst: false,
            damage: 25f,
            heatTransfer: 0f,
            shooterContender: null,
            shooterLabel: "Bot",
            isSpectatorShooter: false,
            shooterEntityId: -1);

        Assert.True(serverContender.LoadoutVersion > loadoutVerBefore);
        Assert.Null(serverContender.Grid.GetMountedOn(targetHp.Id));
        Assert.False(serverContender.Grid.IsHardpointOperational(targetHp));

        bool detected = false;
        string? detectedMod = null;
        string? detectedHp = null;
        for (int t = 0; t < 40; t++)
        {
            nowMs += 16;
            host.StepOnce(nowMs);
            client.BeginRenderFrame(1.0 / 60.0, 1f);
            if (!detected && remoteTracker.Poll(client.LocalContender, out string? m, out string? h))
            {
                detected = true;
                detectedMod = m;
                detectedHp = h;
                break;
            }
            Thread.Sleep(2);
        }

        Assert.True(detected, "Remote client HardpointLossTracker should detect destroyed hardpoint over replicated snapshot.");
        Assert.Equal(Catalog.GildedLance.Name, detectedMod);
        Assert.Equal(targetHp.Id, detectedHp);
        Assert.Null(client.LocalContender.Grid.GetMountedOn(targetHp.Id));
        Assert.False(client.LocalContender.Grid.IsHardpointOperational(targetHp.Id));
    }

    [Fact]
    public void PcmSynth_ComponentDestroyedCue_SynthesizesCleanNonClippingAudio()
    {
        Assert.Contains(PcmSynth.CueRegistry, x => x.Cue == ProceduralCueId.ComponentDestroyed && x.Key == "component_destroyed");

        var dry = PcmSynth.Synthesize(ProceduralCueId.ComponentDestroyed, wetMixMode: false);
        var wet = PcmSynth.Synthesize(ProceduralCueId.ComponentDestroyed, wetMixMode: true);

        Assert.False(dry.IsLoop);
        Assert.False(wet.IsLoop);
        Assert.True(dry.Samples.Length >= (int)(0.40f * PcmSynth.SampleRate));
        Assert.True(wet.Samples.Length > dry.Samples.Length);

        float peak = 0f;
        double sumSq = 0.0;
        for (int i = 0; i < wet.Samples.Length; i++)
        {
            float s = wet.Samples[i];
            Assert.True(float.IsFinite(s));
            float a = MathF.Abs(s);
            if (a > peak) peak = a;
            sumSq += s * s;
        }
        double rms = Math.Sqrt(sumSq / wet.Samples.Length);
        Assert.True(rms > 0.01, $"component_destroyed RMS too quiet: {rms:F5}");
        Assert.True(peak <= 0.95f, $"component_destroyed peak exceeded 0.95: {peak:F4}");
    }
}
