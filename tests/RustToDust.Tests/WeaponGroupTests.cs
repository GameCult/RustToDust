using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class WeaponGroupTests
    {
        [Fact]
        public void GenerateWeaponGroups_MultiWeaponChassis_ClustersByTypeAndSortsAscendingByRange()
        {
            // Anvil (4 weapons, 1x2 hardpoints): Flak (105m), Mg762 (165m), Autocannon (210m), GildedLance (285m)
            var anvil = new ChassisGrid(Catalog.Anvil);
            Assert.True(anvil.TryMount(Catalog.GildedLance, "hp.weapon.siege_l"));
            Assert.True(anvil.TryMount(Catalog.Flak, "hp.weapon.sponson_l"));
            Assert.True(anvil.TryMount(Catalog.Autocannon, "hp.weapon.siege_r"));
            Assert.True(anvil.TryMount(Catalog.Mg762, "hp.weapon.sponson_r"));

            WeaponGroupRules.GenerateWeaponGroups(anvil);

            Assert.Equal(0x01, anvil.GetMountedOn("hp.weapon.sponson_l")!.FireGroupMask); // Flak 105m -> G1
            Assert.Equal(0x02, anvil.GetMountedOn("hp.weapon.sponson_r")!.FireGroupMask); // Mg762 165m -> G2
            Assert.Equal(0x04, anvil.GetMountedOn("hp.weapon.siege_r")!.FireGroupMask);   // Autocannon 210m -> G3
            Assert.Equal(0x08, anvil.GetMountedOn("hp.weapon.siege_l")!.FireGroupMask);   // GildedLance 285m -> G4

            // Paladin (4 weapons, 2 identical pairs): TouringPlasma (210m) x2, GildedLance (285m) x2
            var paladin = new ChassisGrid(Catalog.Paladin);
            Assert.True(paladin.TryMount(Catalog.GildedLance, "hp.weapon.arm_l"));
            Assert.True(paladin.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"));
            Assert.True(paladin.TryMount(Catalog.GildedLance, "hp.weapon.arm_r"));
            Assert.True(paladin.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_r"));

            WeaponGroupRules.GenerateWeaponGroups(paladin);

            Assert.Equal(0x01, paladin.GetMountedOn("hp.weapon.sh_l")!.FireGroupMask);
            Assert.Equal(0x01, paladin.GetMountedOn("hp.weapon.sh_r")!.FireGroupMask);
            Assert.Equal(0x02, paladin.GetMountedOn("hp.weapon.arm_l")!.FireGroupMask);
            Assert.Equal(0x02, paladin.GetMountedOn("hp.weapon.arm_r")!.FireGroupMask);

            // Bastion (default loadout) and Jackal (starter buggy)
            var bastion = Catalog.CreateWithDefaultLoadout(Catalog.Bastion);
            foreach (var mod in bastion.Mounted)
            {
                if (mod.Spec.Kind == HardpointKind.Weapon)
                {
                    Assert.NotEqual(0, mod.FireGroupMask);
                    Assert.Equal(0, mod.FireGroupMask & ~WeaponGroupRules.AllGroupsMask);
                }
            }

            var jackal = Catalog.CreateStarterBuggy();
            Assert.Equal(0x01, jackal.GetMountedOn("hp.weapon.roof")!.FireGroupMask);
        }

        [Fact]
        public void AssignNewlyBoltedWeapon_OptionA_PreservesManualEditsAndClustersMatches()
        {
            var grid = new ChassisGrid(Catalog.Paladin);
            Assert.True(grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"));
            WeaponGroupRules.GenerateWeaponGroups(grid);

            // Player manually moves sh_l from G1 (0x01) to G3 (0x04)
            grid.GetMountedOn("hp.weapon.sh_l")!.FireGroupMask = 0x04;

            // Mid-match quick-bolt of another TouringPlasma must inherit G3 (0x04) and NOT clobber sh_l
            Assert.True(grid.TryQuickBoltOrCargo(Catalog.TouringPlasma, out string? hp2));
            Assert.NotNull(hp2);
            Assert.Equal(0x04, grid.GetMountedOn("hp.weapon.sh_l")!.FireGroupMask);
            Assert.Equal(0x04, grid.GetMountedOn(hp2!)!.FireGroupMask);

            // Mid-match quick-bolt of distinct weapon (GildedLance, 285m) picks first unused group (G1 = 0x01)
            Assert.True(grid.TryQuickBoltOrCargo(Catalog.GildedLance, out string? hp3));
            Assert.NotNull(hp3);
            Assert.Equal(0x01, grid.GetMountedOn(hp3!)!.FireGroupMask);
            Assert.Equal(0x04, grid.GetMountedOn("hp.weapon.sh_l")!.FireGroupMask);

            // Equipping from cargo onto fourth weapon slot with another distinct weapon (Flak, 105m) picks next unused (G2 = 0x02)
            Assert.True(grid.TryAddCargo(Catalog.Flak));
            Assert.True(grid.TryEquipFromCargo(0, "hp.weapon.arm_r"));
            Assert.Equal(0x02, grid.GetMountedOn("hp.weapon.arm_r")!.FireGroupMask);
            Assert.Equal(0x04, grid.GetMountedOn("hp.weapon.sh_l")!.FireGroupMask);

            // SwapChassis re-runs GenerateWeaponGroups cleanly
            grid.SwapChassis(Catalog.Bastion);
            foreach (var mod in grid.Mounted)
            {
                if (mod.Spec.Kind == HardpointKind.Weapon)
                {
                    Assert.NotEqual(0, mod.FireGroupMask);
                }
            }
        }

        [Fact]
        public void FireMountedWeapons_RespectsFireGroupMask_AndPreservesLegacyAlphaFallback()
        {
            using var session = new ArenaSession(seed: 101, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            session.State.SpawnChassisDrop(player.X, player.Z, Catalog.Paladin);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            player.Grid.Mounted.Clear();
            Assert.True(player.Grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"));
            Assert.True(player.Grid.TryMount(Catalog.GildedLance, "hp.weapon.arm_l"));
            Assert.True(player.Grid.TryMount(Catalog.NobleCore, "hp.engine.chest"));
            Assert.True(player.Grid.TryMount(Catalog.GoldRadiator, "hp.radiator.back_l"));
            WeaponGroupRules.GenerateWeaponGroups(player.Grid);
            session.SetContenderPose(0, player.X, player.Z, player.Yaw);

            var g1Wep = player.Grid.GetMountedOn("hp.weapon.sh_l")!;
            var g2Wep = player.Grid.GetMountedOn("hp.weapon.arm_l")!;
            Assert.Equal(0x01, g1Wep.FireGroupMask);
            Assert.Equal(0x02, g2Wep.FireGroupMask);

            float aimX = player.X + MathF.Sin(player.Yaw) * 40f;
            float aimZ = player.Z + MathF.Cos(player.Yaw) * 40f;
            float aimY = player.Y + player.Grid.Spec.HalfHeight * 0.25f;

            // Fire ONLY Group 1 -> G2 weapon must remain at Cooldown == 0 and AmbientTemp
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f, Steer: 0f, AimWorldX: aimX, AimWorldZ: aimZ,
                Fire: true, InteractPickup: false, Brake: true, AimWorldY: aimY, FireGroupMask: 0x01));
            session.Step();

            Assert.True(g1Wep.Cooldown > 0f, "Expected G1 weapon to fire and enter cooldown");
            Assert.Equal(0f, g2Wep.Cooldown);
            Assert.Equal(ChassisGrid.AmbientTemp, g2Wep.CurrentTemp, 2);

            // Wait for cooldown to clear
            for (int i = 0; i < 60; i++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, aimX, aimZ, false, false, true, AimWorldY: aimY));
                session.Step();
            }
            Assert.Equal(0f, g1Wep.Cooldown);
            Assert.Equal(0f, g2Wep.Cooldown);

            // Legacy Fire=true with FireGroupMask=0 must fire BOTH weapons (Alpha compatibility)
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f, Steer: 0f, AimWorldX: aimX, AimWorldZ: aimZ,
                Fire: true, InteractPickup: false, Brake: true, AimWorldY: aimY, FireGroupMask: 0));
            session.Step();

            Assert.True(g1Wep.Cooldown > 0f, "Expected G1 weapon to fire on legacy Fire=true");
            Assert.True(g2Wep.Cooldown > 0f, "Expected G2 weapon to fire on legacy Fire=true");
        }

        [Fact]
        public void FireMountedWeapons_ChainFire_CyclesRoundRobinAcrossGroupWeapons()
        {
            using var session = new ArenaSession(seed: 202, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            player.Grid.SwapChassis(Catalog.Paladin);
            player.Grid.Mounted.Clear();
            Assert.True(player.Grid.TryMount(Catalog.GildedLance, "hp.weapon.arm_l"));
            Assert.True(player.Grid.TryMount(Catalog.GildedLance, "hp.weapon.arm_r"));
            Assert.True(player.Grid.TryMount(Catalog.NobleCore, "hp.engine.chest"));
            WeaponGroupRules.GenerateWeaponGroups(player.Grid);

            var left = player.Grid.GetMountedOn("hp.weapon.arm_l")!;
            var right = player.Grid.GetMountedOn("hp.weapon.arm_r")!;
            Assert.Equal(0x01, left.FireGroupMask);
            Assert.Equal(0x01, right.FireGroupMask);

            Assert.True(session.ToggleChainFireGroup(0, 0));
            Assert.Equal(0x01, player.ChainFireGroupMask);

            float aimX = player.X + MathF.Sin(player.Yaw) * 40f;
            float aimZ = player.Z + MathF.Cos(player.Yaw) * 40f;

            // Tick 1: only first weapon fires
            session.SetHumanInput(0, new PlayerInput(0f, 0f, aimX, aimZ, true, false, true, FireGroupMask: 0x01));
            session.Step();
            Assert.True(left.Cooldown > 0f, "Expected first weapon in G1 to fire on tick 1");
            Assert.Equal(0f, right.Cooldown);

            // Step 3 ticks (~0.05s): chain stagger cooldown still active -> second weapon has not fired yet
            for (int i = 0; i < 3; i++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, aimX, aimZ, true, false, true, FireGroupMask: 0x01));
                session.Step();
            }
            Assert.Equal(0f, right.Cooldown);

            // Step until ~0.35s total so stagger (~0.275s for 0.55s / 2) expires -> second weapon fires
            for (int i = 0; i < 20; i++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, aimX, aimZ, true, false, true, FireGroupMask: 0x01));
                session.Step();
            }
            Assert.True(right.Cooldown > 0f, "Expected second weapon in G1 to fire on next chain step");
        }

        [Fact]
        public void PointDefense_RemainsAutonomousWhenWeaponAssignedToUnpressedGroup()
        {
            using var session = new ArenaSession(seed: 303, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            session.SetContenderPose(0, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Bastion);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            player.Grid.Mounted.Clear();
            Assert.True(player.Grid.TryMount(Catalog.PointDefenseFlak, "hp.weapon.turret_pd"));
            Assert.True(player.Grid.TryMount(Catalog.NobleCore, "hp.engine.core"));
            var pd = player.Grid.GetMountedOn("hp.weapon.turret_pd")!;
            pd.FireGroupMask = 0x20; // G6 only

            // Put an enemy VTOL airborne in clear line of sight above player
            var enemy = session.State.Contenders[1];
            session.SetContenderPose(enemy.Id, 15f, 25f, MathF.PI);
            session.State.SpawnChassisDrop(15f, 25f, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(enemy.Id));
            enemy.Grid.Mounted.RemoveAll(m => m.Spec.Kind == HardpointKind.Weapon);
            session.SetContenderPose(enemy.Id, 15f, 25f, MathF.PI, vtolHoverAgl: 28f);

            // Player does NOT press any fire trigger (Fire=false, FireGroupMask=0)
            for (int t = 0; t < 35; t++)
            {
                enemy.TargetHoverAltY = session.State.Terrain.SampleHeight(enemy.X, enemy.Z) + 28f;
                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, -40f, Fire: false, InteractPickup: false, Brake: true, FireGroupMask: 0));
                session.Step();
                if (pd.Cooldown > 0f)
                {
                    break;
                }
            }

            Assert.True(pd.Cooldown > 0f || session.State.Tracers.Count > 0,
                "Expected autonomous Point Defense to engage airborne VTOL regardless of G6 manual group assignment");
        }

        [Fact]
        public void ClientInputPacket_36ByteRoundTrip_PreservesFireGroupMaskAndLegacyCompat()
        {
            var input = new PlayerInput(
                Throttle: 0.75f,
                Steer: -0.25f,
                AimWorldX: 120.5f,
                AimWorldZ: -45.25f,
                Fire: true,
                InteractPickup: false,
                Brake: true,
                AimWorldY: 14.5f,
                VerticalThrottle: 0.5f,
                FireGroupMask: 0x25); // G1 | G3 | G6

            byte[] encoded = SnapshotCodec.EncodeClientInput(new ClientInputPacket(3, 77, 9999, input, InteractSeq: 12));
            Assert.Equal(41, encoded.Length);

            Assert.True(SnapshotCodec.TryDecodeClientInput(encoded, out var decoded));
            Assert.Equal((byte)0x25, decoded.Input.FireGroupMask);
            Assert.Equal((byte)0x25, decoded.Input.EffectiveFireGroupMask);
            Assert.True(decoded.Input.Fire);
            Assert.Equal(12, decoded.InteractSeq);

            // Legacy 32-byte packet with Fire=true decodes with AlphaStrikeBit fallback
            byte[] legacy32 = encoded[..32];
            Assert.True(SnapshotCodec.TryDecodeClientInput(legacy32, out var legacyDecoded));
            Assert.True(legacyDecoded.Input.Fire);
            Assert.Equal(WeaponGroupRules.AlphaStrikeBit, legacyDecoded.Input.EffectiveFireGroupMask);
        }

        [Fact]
        public void RealUdpLoopback_SetWeaponGroupsCmd_SyncsMasksAndChainFireToAuthoritativeServerAndClient()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "GroupPilot");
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
            serverContender.Grid.SwapChassis(Catalog.Paladin);
            serverContender.Grid.Mounted.Clear();
            serverContender.Grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l");
            serverContender.Grid.TryMount(Catalog.GildedLance, "hp.weapon.arm_l");
            serverContender.Grid.TryMount(Catalog.NobleCore, "hp.engine.chest");
            WeaponGroupRules.GenerateWeaponGroups(serverContender.Grid);
            serverContender.LoadoutVersion++;
            host.Session.SetContenderPose(slot, serverContender.X, serverContender.Z, 0f);

            // Push initial loadout via Cargo/AutoAssign sync
            Assert.True(client.RequestAutoAssignWeaponGroups());
            for (int t = 0; t < 25; t++)
            {
                client.SubmitLocalInput(new PlayerInput(0f, 0f, 0f, 30f, false, false, true), true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                Thread.Sleep(2);
            }

            // Toggle sh_l to G4 (0x08) and toggle Chain Fire on G2 (groupIndex = 1)
            Assert.True(client.RequestSetWeaponGroupMask("hp.weapon.sh_l", 0x08));
            Assert.True(client.RequestToggleChainFireGroup(1));

            for (int t = 0; t < 40; t++)
            {
                client.SubmitLocalInput(new PlayerInput(0f, 0f, 0f, 30f, false, false, true), true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                Thread.Sleep(2);
            }

            Assert.Equal((byte)0x08, serverContender.Grid.GetMountedOn("hp.weapon.sh_l")!.FireGroupMask);
            Assert.Equal((byte)0x02, serverContender.ChainFireGroupMask);
            Assert.Equal((byte)0x08, client.LocalContender.Grid.GetMountedOn("hp.weapon.sh_l")!.FireGroupMask);
            Assert.Equal((byte)0x02, client.LocalContender.ChainFireGroupMask);
        }
    }
}
