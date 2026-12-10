using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using GameCult.Networking;
using RustToDust.Core;
using RustToDust.DirectoryService;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut30DragDropAndJettisonTests
    {
        [Fact]
        public void JettisonCargo_RemovesSlotAndSpawnsGroundedClearCrate_PickableAndZeroFreeArmor()
        {
            // 1. Desert map: jettison cargo item -> crate within PickupRadius, IsSalvagedWreck, CachedGroundY
            var desert = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
            var c = desert.Contenders[0];
            c.Grid.Cargo.Clear();
            Assert.True(c.Grid.TryAddCargo(Catalog.WeldedPlate));
            int dropsBefore = desert.GroundDrops.Count;

            bool ok = desert.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null);
            Assert.True(ok);
            Assert.Empty(c.Grid.Cargo);
            Assert.Equal(dropsBefore + 1, desert.GroundDrops.Count);

            var drop = desert.GroundDrops[^1];
            Assert.True(drop.IsSalvagedWreck);
            Assert.Equal(Catalog.WeldedPlate, drop.Module);
            Assert.Equal(desert.Terrain.SampleHeight(drop.X, drop.Z), drop.CachedGroundY, 3);
            float dx = drop.X - c.X;
            float dz = drop.Z - c.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            Assert.True(dist <= MatchState.PickupRadius, $"Expected jettisoned drop within PickupRadius ({MatchState.PickupRadius}), got {dist}");

            // 2. Sion map: displaced/jettisoned crate is clear of solid Sion buildings
            var sion = new MatchState(seed: 101, ArenaMapKind.Sion, skipInitialDrop: true);
            var sc = sion.Contenders[0];
            sc.Grid.Cargo.Clear();
            Assert.True(sc.Grid.TryAddCargo(Catalog.Autocannon));
            int sionDropsBefore = sion.GroundDrops.Count;

            Assert.True(sion.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null));
            Assert.Equal(sionDropsBefore + 1, sion.GroundDrops.Count);
            var sdrop = sion.GroundDrops[^1];
            Assert.True(sdrop.IsSalvagedWreck);
            Assert.False(sion.IsSolidBuildingAtXz(sdrop.X, sdrop.Z, 0.85f));
            Assert.Equal(sion.Terrain.SampleHeight(sdrop.X, sdrop.Z), sdrop.CachedGroundY, 3);

            // 3. TryEquipCargo moves replaced weapon to cargo and preserves loadout coherence on Sion
            sc.Grid.SwapChassis(Catalog.Paladin);
            Assert.True(sc.Grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"));
            sc.Grid.Cargo.Clear();
            Assert.True(sc.Grid.TryAddCargo(Catalog.Mg762));
            Assert.True(sion.TryEquipCargo(0, 0, "hp.weapon.sh_l"));
            Assert.Equal(Catalog.Mg762, sc.Grid.GetMountedOn("hp.weapon.sh_l")?.Spec);
            Assert.Contains(Catalog.TouringPlasma, sc.Grid.Cargo);
        }

        [Fact]
        public void JettisonMounted_WeaponRadiatorArmor_UpdatesGridWeaponGroupsThermalAndSpawnsCrate()
        {
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var state = session.State;
            var c = state.Contenders[0];
            var grid = c.Grid;
            grid.SwapChassis(Catalog.Paladin);
            Assert.True(grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"));
            Assert.True(grid.TryMount(Catalog.GildedLance, "hp.weapon.arm_l"));
            Assert.True(grid.TryMount(Catalog.NobleCore, "hp.engine.chest"));
            Assert.True(grid.TryMount(Catalog.GoldRadiator, "hp.radiator.back_l"));
            Assert.True(grid.TryMount(Catalog.WeldedPlate, "hp.armor.legs"));
            WeaponGroupRules.GenerateWeaponGroups(grid);
            Assert.True(state.ToggleChainFireGroup(0, 0));

            static float MeanActiveTemp(ChassisGrid g)
            {
                float sum = 0f;
                int count = 0;
                for (int y = 0; y < g.Spec.Height; y++)
                {
                    for (int x = 0; x < g.Spec.Width; x++)
                    {
                        if (g.Spec.IsActive(x, y))
                        {
                            sum += g.Temperature[x, y];
                            count++;
                        }
                    }
                }
                return count > 0 ? sum / count : ChassisGrid.AmbientTemp;
            }

            // Heat grid cells above ambient
            for (int y = 0; y < grid.Spec.Height; y++)
            {
                for (int x = 0; x < grid.Spec.Width; x++)
                {
                    if (grid.Spec.IsActive(x, y))
                    {
                        grid.Temperature[x, y] = 58f;
                    }
                }
            }

            float tempBeforeRadJettison = grid.Temperature[1, 1];
            int loadoutVersionBefore = c.LoadoutVersion;
            int loadoutEvents = 0;
            state.LoadoutChanged += _ => loadoutEvents++;

            // 1. Jettison mounted weapon + step chain-fire safely
            Assert.True(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: "hp.weapon.sh_l"));
            Assert.Null(grid.GetMountedOn("hp.weapon.sh_l"));
            Assert.True(c.LoadoutVersion > loadoutVersionBefore);
            Assert.Equal(1, loadoutEvents);
            Assert.Equal(Catalog.TouringPlasma, state.GroundDrops[^1].Module);
            Assert.True(state.GroundDrops[^1].IsSalvagedWreck);

            session.SetHumanInput(0, new PlayerInput(0f, 0f, c.X + 20f, c.Z + 20f, Fire: true, InteractPickup: false, Brake: false, FireGroupMask: 0x01));
            session.Step(); // Must not throw on ChainFireCursors[0] % mountedCount

            // 2. Jettison mounted radiator -> preserves hull temperature, updates thermal mass
            float avgTempBefore = MeanActiveTemp(grid);
            Assert.True(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: "hp.radiator.back_l"));
            Assert.Null(grid.GetMountedOn("hp.radiator.back_l"));
            Assert.True(grid.Temperature[1, 1] >= tempBeforeRadJettison - 0.1f,
                $"Hull cell temperature should be preserved when radiator unmounts (was {tempBeforeRadJettison}, now {grid.Temperature[1, 1]})");
            Assert.True(MeanActiveTemp(grid) >= avgTempBefore - 1f);

            // 3. Jettison mounted armor -> MaxArmor decreases and ratio is preserved without healing
            float maxArmorLegsBefore = grid.MaxArmor[grid.FindHardpoint("hp.armor.legs")!.X, grid.FindHardpoint("hp.armor.legs")!.Y];
            float ratioBefore = grid.TotalArmorRatio();
            Assert.True(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: "hp.armor.legs"));
            Assert.Null(grid.GetMountedOn("hp.armor.legs"));
            float maxArmorLegsAfter = grid.MaxArmor[grid.FindHardpoint("hp.armor.legs")!.X, grid.FindHardpoint("hp.armor.legs")!.Y];
            Assert.True(maxArmorLegsAfter < maxArmorLegsBefore);
            Assert.True(grid.TotalArmorRatio() <= ratioBefore + 1e-4f);
        }

        [Fact]
        public void JettisonMounted_LastEngineRefused_SingleAndDualEngineInvariants()
        {
            // 1. Single-engine chassis (Jackal) strictly refuses jettisoning its sole engine
            var singleState = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
            var jackal = singleState.Contenders[0];
            jackal.Grid.SwapChassis(Catalog.Jackal);
            string jackalEngineHp = string.Empty;
            for (int i = 0; i < jackal.Grid.Spec.Hardpoints.Length; i++)
            {
                if (jackal.Grid.Spec.Hardpoints[i].Kind == HardpointKind.Engine)
                {
                    jackalEngineHp = jackal.Grid.Spec.Hardpoints[i].Id;
                    break;
                }
            }
            Assert.False(string.IsNullOrEmpty(jackalEngineHp));
            Assert.True(jackal.Grid.TryMount(Catalog.DieselCore, jackalEngineHp));
            int dropsBefore = singleState.GroundDrops.Count;

            Assert.False(jackal.Grid.CanJettisonMounted(jackalEngineHp));
            Assert.False(singleState.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: jackalEngineHp));
            Assert.NotNull(jackal.Grid.GetMountedOn(jackalEngineHp));
            Assert.Equal(dropsBefore, singleState.GroundDrops.Count);

            // 2. Dual-engine chassis allows jettisoning first engine, then locks last engine
            var dualHardpoints = new HardpointSpec[Catalog.Jackal.Hardpoints.Length + 1];
            Array.Copy(Catalog.Jackal.Hardpoints, dualHardpoints, Catalog.Jackal.Hardpoints.Length);
            dualHardpoints[^1] = new HardpointSpec("hp.engine.aux", HardpointKind.Engine, 0, 0, 1, 1, ArmorBonus: 0f);
            var dualChassis = Catalog.Jackal with { Id = "jackal-dual", Hardpoints = dualHardpoints };

            var dualState = new MatchState(seed: 43, ArenaMapKind.Desert, skipInitialDrop: true);
            var dualContender = dualState.Contenders[0];
            dualContender.Grid.SwapChassis(dualChassis);
            Assert.True(dualContender.Grid.TryMount(Catalog.DieselCore, jackalEngineHp));
            Assert.True(dualContender.Grid.TryMount(Catalog.DieselCore, "hp.engine.aux"));
            Assert.Equal(2, dualContender.Grid.CountMountedKind(HardpointKind.Engine));

            int dualDropsBefore = dualState.GroundDrops.Count;
            Assert.True(dualContender.Grid.CanJettisonMounted("hp.engine.aux"));
            Assert.True(dualState.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: "hp.engine.aux"));
            Assert.Equal(1, dualContender.Grid.CountMountedKind(HardpointKind.Engine));
            Assert.Equal(dualDropsBefore + 1, dualState.GroundDrops.Count);

            // Remaining sole engine is now locked
            Assert.False(dualContender.Grid.CanJettisonMounted(jackalEngineHp));
            Assert.False(dualState.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: jackalEngineHp));
            Assert.Equal(1, dualContender.Grid.CountMountedKind(HardpointKind.Engine));
            Assert.Equal(dualDropsBefore + 1, dualState.GroundDrops.Count);
        }

        [Fact]
        public void ArmorPlateExploit_RepeatedJettisonPickupAndBolt_GrantsZeroNetArmorHeal()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            var grid = c.Grid;
            grid.SwapChassis(Catalog.Paladin);
            Assert.True(grid.TryMount(Catalog.NobleCore, "hp.engine.chest"));
            Assert.True(grid.TryMount(Catalog.WeldedPlate, "hp.armor.legs"));
            // Leave hp.armor.torso empty and at 100% hull armor

            // Damage hp.armor.legs to 0% and partial 50% on torso cell (partially damaged slot check)
            var legsHp = grid.FindHardpoint("hp.armor.legs")!;
            for (int dy = 0; dy < legsHp.Height; dy++)
            {
                for (int dx = 0; dx < legsHp.Width; dx++)
                {
                    int x = legsHp.X + dx;
                    int y = legsHp.Y + dy;
                    if (grid.Spec.IsActive(x, y))
                    {
                        grid.Armor[x, y] = 0f;
                    }
                }
            }
            var torsoHp = grid.FindHardpoint("hp.armor.torso")!;
            grid.Armor[torsoHp.X, torsoHp.Y] *= 0.5f;

            int w = grid.Spec.Width;
            int h = grid.Spec.Height;
            float[,] baselineArmor = new float[w, h];
            float[,] baselineCellRatio = new float[w, h];
            float baselineRawArmor = 0f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    baselineArmor[x, y] = grid.Armor[x, y];
                    baselineCellRatio[x, y] = grid.MaxArmor[x, y] > 1e-4f ? grid.Armor[x, y] / grid.MaxArmor[x, y] : 0f;
                    baselineRawArmor += grid.Armor[x, y];
                }
            }
            float baselineRatio = grid.TotalArmorRatio();

            void AssertNoArmorGain(bool checkTotalRatio)
            {
                float rawSum = 0f;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        rawSum += grid.Armor[x, y];
                        Assert.True(grid.Armor[x, y] <= baselineArmor[x, y] + 1e-4f,
                            $"Armor exploit at ({x},{y}): {grid.Armor[x, y]} > baseline {baselineArmor[x, y]}");
                        Assert.True(grid.Armor[x, y] <= grid.MaxArmor[x, y] + 1e-4f);
                        float cellRatio = grid.MaxArmor[x, y] > 1e-4f ? grid.Armor[x, y] / grid.MaxArmor[x, y] : 0f;
                        Assert.True(cellRatio <= baselineCellRatio[x, y] + 1e-4f,
                            $"Cell armor ratio exploit at ({x},{y}): {cellRatio} > baseline {baselineCellRatio[x, y]}");
                    }
                }
                Assert.True(rawSum <= baselineRawArmor + 1e-4f,
                    $"Total raw armor increased from {baselineRawArmor} to {rawSum}");
                if (checkTotalRatio)
                {
                    Assert.True(grid.TotalArmorRatio() <= baselineRatio + 1e-4f,
                        $"Total armor ratio increased from {baselineRatio} to {grid.TotalArmorRatio()}");
                }
            }

            // 3 cycles of jettison -> pickup/auto-bolt -> cargo -> equip
            for (int cycle = 0; cycle < 3; cycle++)
            {
                string mountedSlot = grid.GetMountedOn("hp.armor.legs") is not null ? "hp.armor.legs" : "hp.armor.torso";
                Assert.True(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: mountedSlot));
                var drop = state.GroundDrops[^1];
                Assert.True(drop.IsSalvagedWreck);
                AssertNoArmorGain(checkTotalRatio: false);

                c.X = drop.X;
                c.Z = drop.Z;
                Assert.True(state.TryInteractDropById(0, drop.Id));
                AssertNoArmorGain(checkTotalRatio: true);
            }

            // Also test cargo -> jettison -> pickup to cargo (when all armor slots are full) -> TryEquipCargo
            Assert.True(grid.TryMount(Catalog.WeldedPlate, "hp.armor.legs", grantNewArmorDelta: false));
            Assert.True(grid.TryMount(Catalog.WeldedPlate, "hp.armor.torso", grantNewArmorDelta: false));
            // Re-snapshot after mounting both for the cargo-jettison-rebolt sub-check
            baselineRawArmor = 0f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    baselineArmor[x, y] = grid.Armor[x, y];
                    baselineCellRatio[x, y] = grid.MaxArmor[x, y] > 1e-4f ? grid.Armor[x, y] / grid.MaxArmor[x, y] : 0f;
                    baselineRawArmor += grid.Armor[x, y];
                }
            }
            baselineRatio = grid.TotalArmorRatio();

            grid.Cargo.Clear();
            Assert.True(grid.TryAddCargo(Catalog.WeldedPlate));
            Assert.True(state.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null));
            var cargoDrop = state.GroundDrops[^1];
            Assert.True(cargoDrop.IsSalvagedWreck);
            c.X = cargoDrop.X;
            c.Z = cargoDrop.Z;
            Assert.True(state.TryInteractDropById(0, cargoDrop.Id)); // Goes to cargo because both armor slots are occupied
            Assert.Single(grid.Cargo);
            AssertNoArmorGain(checkTotalRatio: true);

            Assert.True(state.TryEquipCargo(0, 0, "hp.armor.torso"));
            AssertNoArmorGain(checkTotalRatio: true);
        }

        [Fact]
        public void Jettison_RefusedWhenDeadOrInDropPod()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.Grid.SwapChassis(Catalog.Paladin);
            Assert.True(c.Grid.TryMount(Catalog.NobleCore, "hp.engine.chest"));
            Assert.True(c.Grid.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"));
            c.Grid.Cargo.Clear();
            Assert.True(c.Grid.TryAddCargo(Catalog.Autocannon));
            int dropsBefore = state.GroundDrops.Count;

            // 1. In drop pod (Deploying)
            c.Lifecycle = ContenderLifecycle.Deploying;
            Assert.False(c.IsGroundedActive);
            Assert.False(state.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null));
            Assert.False(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: "hp.weapon.sh_l"));

            // 2. WaitingForRespawnWave
            c.Lifecycle = ContenderLifecycle.WaitingForRespawnWave;
            Assert.False(state.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null));
            Assert.False(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: "hp.weapon.sh_l"));

            // 3. Dead (CoreHp = 0)
            c.Lifecycle = ContenderLifecycle.Active;
            c.Grid.ApplyReplicatedCoreHp(0f);
            Assert.True(c.Grid.IsDestroyed);
            Assert.False(c.IsGroundedActive);
            Assert.False(state.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null));
            Assert.False(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: "hp.weapon.sh_l"));

            // 4. MatchPhase.Completed refuses jettison even while alive & grounded
            c.Grid.ApplyReplicatedCoreHp(c.Grid.MaxCoreHp);
            Assert.True(c.IsGroundedActive);
            state.Phase = MatchPhase.Completed;
            Assert.False(state.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null));
            Assert.False(state.TryJettisonModule(0, isMounted: true, cargoIndex: -1, hardpointId: "hp.weapon.sh_l"));

            Assert.Single(c.Grid.Cargo);
            Assert.NotNull(c.Grid.GetMountedOn("hp.weapon.sh_l"));
            Assert.Equal(dropsBefore, state.GroundDrops.Count);
        }

        [Fact]
        public void ResolveSideDropPoint_SionTightAlleysAndNearBorders_AlwaysWithinPickupRadius()
        {
            var sionPoints = new (float X, float Z)[]
            {
                (-352f, -184f),
                (-160f, 164f),
                (-244f, -304f),
                (-1468.9f, -1003.3f),
                (1518f, 0f)
            };

            var sion = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true);
            var sc = sion.Contenders[0];
            sc.Grid.SwapChassis(Catalog.Bastion);
            sc.Grid.Cargo.Clear();

            foreach (var pt in sionPoints)
            {
                foreach (float yaw in new[] { 0f, 0.78f, 1.57f })
                {
                    sc.X = pt.X;
                    sc.Z = pt.Z;
                    sc.Yaw = yaw;
                    Assert.True(sion.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null) == false);
                    Assert.True(sc.Grid.TryAddCargo(Catalog.Autocannon));
                    Assert.True(sion.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null));
                    var drop = sion.GroundDrops[^1];
                    float dx = drop.X - sc.X;
                    float dz = drop.Z - sc.Z;
                    float dist = MathF.Sqrt(dx * dx + dz * dz);
                    Assert.True(dist <= MatchState.PickupRadius,
                        $"Sion Bastion jettison at ({pt.X}, {pt.Z}) yaw={yaw} spawned drop {dist:F2}m away (> {MatchState.PickupRadius}m)");
                    Assert.True(MathF.Abs(drop.X) <= sion.Terrain.MapHalfExtent && MathF.Abs(drop.Z) <= sion.Terrain.MapHalfExtent);
                    Assert.Equal(sion.Terrain.SampleHeight(drop.X, drop.Z), drop.CachedGroundY, 3);
                }
            }

            // Desert near-border check
            var desert = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
            var dc = desert.Contenders[0];
            dc.Grid.SwapChassis(Catalog.Bastion);
            dc.Grid.Cargo.Clear();
            dc.X = 753f;
            dc.Z = 0f;
            dc.Yaw = 0f;
            Assert.True(dc.Grid.TryAddCargo(Catalog.Autocannon));
            Assert.True(desert.TryJettisonModule(0, isMounted: false, cargoIndex: 0, hardpointId: null));
            var ddrop = desert.GroundDrops[^1];
            float dDist = MathF.Sqrt((ddrop.X - dc.X) * (ddrop.X - dc.X) + (ddrop.Z - dc.Z) * (ddrop.Z - dc.Z));
            Assert.True(dDist <= MatchState.PickupRadius,
                $"Desert near-border Bastion jettison spawned drop {dDist:F2}m away (> {MatchState.PickupRadius}m)");
            Assert.True(MathF.Abs(ddrop.X) <= desert.Terrain.MapHalfExtent && MathF.Abs(ddrop.Z) <= desert.Terrain.MapHalfExtent);
        }

        [Fact]
        public void MultiplayerUdp_RemoteJettisonReplicatesToPeer_AndServerRejectsForgedPackets()
        {
            // Protocol v7 / rtd-12a pins
            Assert.Equal((ushort)7, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-12a", JoinReqMsg.CurrentClientVersion);
            Assert.Equal(7, new DirectoryHeartbeatRequest().ProtocolVersion);
            Assert.Equal(7, new DirectoryHeartbeatSnapshot("Test", "127.0.0.1", 7777, "desert", 42, 0, 12, "Active", 0).ProtocolVersion);

            // ListenHost local check
            using (var listenHost = new ListenHostArenaSession(IPAddress.Loopback, 0, seed: 42, mapKind: ArenaMapKind.Desert, maxHumans: 4))
            {
                listenHost.Host.Session.SetContenderPose(0, listenHost.LocalContender.X, listenHost.LocalContender.Z, 0f);
                var hostGrid = listenHost.LocalContender.Grid;
                hostGrid.Cargo.Clear();
                Assert.True(hostGrid.TryAddCargo(Catalog.Autocannon));
                Assert.True(listenHost.RequestJettisonCargo(0));
                Assert.Empty(hostGrid.Cargo);
                string? hostWeaponHp = null;
                foreach (var m in hostGrid.Mounted)
                {
                    if (m.Spec.Kind == HardpointKind.Weapon)
                    {
                        hostWeaponHp = m.HardpointId;
                        break;
                    }
                }
                Assert.NotNull(hostWeaponHp);
                Assert.True(listenHost.RequestJettisonMounted(hostWeaponHp!));
                Assert.Null(hostGrid.GetMountedOn(hostWeaponHp!));
            }

            // Real UDP ServerMatchHost + two RemoteArenaSession clients
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 6, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var clientA = new RemoteArenaSession(ep, "Alpha");
            using var clientB = new RemoteArenaSession(ep, "Bravo");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(PumpUntil(host, new[] { clientA, clientB }, () => clientA.IsJoined && clientB.IsJoined, ref nowMs, 3000));

            int slotA = clientA.LocalContenderId;
            int slotB = clientB.LocalContenderId;
            Assert.NotEqual(slotA, slotB);

            var clearA = host.Session.State.FindClearDropPoint(0f, 0f, 6f);
            var clearB = host.Session.State.FindClearDropPoint(clearA.X, clearA.Z + 18f, 6f);
            host.Session.State.GroundDrops.Clear();
            var serverGridA = host.Session.State.Contenders[slotA].Grid;
            serverGridA.SwapChassis(Catalog.Paladin);
            Assert.True(serverGridA.TryMount(Catalog.NobleCore, "hp.engine.chest"));
            Assert.True(serverGridA.TryMount(Catalog.TouringPlasma, "hp.weapon.sh_l"));
            serverGridA.Cargo.Clear();
            Assert.True(serverGridA.TryAddCargo(Catalog.Autocannon));
            Assert.True(serverGridA.TryAddCargo(Catalog.CopperRad));
            host.Session.SetContenderPose(slotA, clearA.X, clearA.Z, 0f);
            host.Session.SetContenderPose(slotB, clearB.X, clearB.Z, MathF.PI);
            Assert.True(host.Session.TryEquipCargo(slotA, 1, "hp.radiator.back_l"));

            int expectedInitialCargo = serverGridA.Cargo.Count;
            Assert.True(PumpUntil(
                host,
                new[] { clientA, clientB },
                () => clientA.LocalContender.Grid.Spec.Id == Catalog.Paladin.Id &&
                      clientA.LocalContender.Grid.Cargo.Count == expectedInitialCargo &&
                      clientA.LocalContender.IsGroundedActive &&
                      clientB.ViewState.Contenders[slotA].Grid.GetMountedOn("hp.weapon.sh_l") is not null,
                ref nowMs,
                3000),
                $"Clients should receive initial Paladin loadout (A.spec={clientA.LocalContender.Grid.Spec.Id}, A.cargo={clientA.LocalContender.Grid.Cargo.Count}, expectedCargo={expectedInitialCargo}, A.grounded={clientA.LocalContender.IsGroundedActive}, B.sh_l={clientB.ViewState.Contenders[slotA].Grid.GetMountedOn("hp.weapon.sh_l")?.Spec.Id}, pvsBA={host.Session.IsEntityInPeerPvs(slotB, true, slotA)})");

            // 1. Remote clientA jettisons cargo #0 -> replicates to clientB, while clientA cargo remains private
            int dropsBeforeCargo = host.Session.State.GroundDrops.Count;
            Assert.True(clientA.RequestJettisonCargo(0));
            Assert.True(PumpUntil(
                host,
                new[] { clientA, clientB },
                () => clientA.LocalContender.Grid.Cargo.Count == expectedInitialCargo - 1 &&
                      host.Session.State.GroundDrops.Count == dropsBeforeCargo + 1 &&
                      clientB.ViewState.GroundDrops.Count >= host.Session.State.GroundDrops.Count,
                ref nowMs,
                3000), "Remote cargo jettison should replicate DropSpawnedEvent & CargoIds update");
            Assert.Empty(clientB.ViewState.Contenders[slotA].Grid.Cargo);
            Assert.Equal(Catalog.Autocannon, clientB.ViewState.GroundDrops[^1].Module);
            Assert.True(clientB.ViewState.GroundDrops[^1].IsSalvagedWreck);

            // 2. Remote clientA jettisons mounted weapon -> replicates unmounted slot & spawned crate to clientB
            int dropsBeforeMounted = host.Session.State.GroundDrops.Count;
            Assert.True(clientA.RequestJettisonMounted("hp.weapon.sh_l"));
            Assert.True(PumpUntil(
                host,
                new[] { clientA, clientB },
                () => clientA.LocalContender.Grid.GetMountedOn("hp.weapon.sh_l") is null &&
                      clientB.ViewState.Contenders[slotA].Grid.GetMountedOn("hp.weapon.sh_l") is null &&
                      host.Session.State.GroundDrops.Count == dropsBeforeMounted + 1 &&
                      clientB.ViewState.GroundDrops.Count >= host.Session.State.GroundDrops.Count,
                ref nowMs,
                3000), "Remote mounted jettison should replicate unmounted weapon & DropSpawnedEvent to peer");
            Assert.Equal(Catalog.TouringPlasma, clientB.ViewState.GroundDrops[^1].Module);

            // 3. Forged raw wire packet tests via CultNetRudpSocketTransportConnection
            using var rawSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            rawSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            using var attacker = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                Mode = CultNetRudpSocketMode.Client,
                RuntimeId = "cut30-forger",
                Socket = rawSock,
                RemoteEndPoint = ep,
                ConnectionId = 0x52544431,
                ResendDelayMs = 100,
                MaxFragmentBytes = SnapshotCodec.MaxLatestFrameBytes,
                MaxPayloadBytes = 256 * 1024,
                MaxPendingReliablePackets = 2048
            });
            attacker.Connect();

            bool attackerJoined = false;
            int attackerSlot = -1;
            uint schemaSeq = 1;
            bool sentJoin = false;
            var joinDeadline = DateTimeOffset.UtcNow.AddMilliseconds(3000);
            while (DateTimeOffset.UtcNow < joinDeadline && !attackerJoined)
            {
                nowMs += 16;
                if (attacker.Connected && !sentJoin)
                {
                    sentJoin = true;
                    byte[] jp = SnapshotCodec.SerializeSchemaMessage(new JoinReqMsg
                    {
                        Callsign = "Forger",
                        ReconnectToken = Guid.Empty,
                        ClientVersion = JoinReqMsg.CurrentClientVersion
                    });
                    attacker.SendSchema(SnapshotCodec.WrapSchema(jp, 0, schemaSeq++));
                }
                host.StepOnce(nowMs);
                while (attacker.TryReceiveOnce(out var frame) && frame is not null)
                {
                    if (string.Equals(frame.ChannelId, SnapshotCodec.ChannelSchema, StringComparison.Ordinal))
                    {
                        var rt = SnapshotCodec.Unwrap(frame.Payload);
                        if (SnapshotCodec.DeserializeSchemaMessage(rt.Payload) is JoinAcceptedMsg ja)
                        {
                            attackerJoined = true;
                            attackerSlot = ja.AssignedContenderId;
                        }
                    }
                }
                Thread.Sleep(1);
            }
            Assert.True(attackerJoined && attackerSlot >= 0);

            var attackerContender = host.Session.State.Contenders[attackerSlot];
            host.Session.SetContenderPose(attackerSlot, attackerContender.X + 40f, attackerContender.Z + 40f, 0f);
            attackerContender.Grid.SwapChassis(Catalog.Paladin);
            Assert.True(attackerContender.Grid.TryMount(Catalog.NobleCore, "hp.engine.chest"));
            attackerContender.Grid.Cargo.Clear();
            for (int i = 0; i < 10; i++)
            {
                if (attackerContender.Grid.Cargo.Count < attackerContender.Grid.Spec.CargoCapacity)
                {
                    attackerContender.Grid.TryAddCargo(Catalog.Autocannon);
                }
            }
            int dropsBeforeForged = host.Session.State.GroundDrops.Count;
            int cargoBeforeForged = attackerContender.Grid.Cargo.Count;

            void SendForged(JettisonModuleCmdMsg cmd)
            {
                byte[] p = SnapshotCodec.SerializeSchemaMessage(cmd);
                attacker.SendSchema(SnapshotCodec.WrapSchema(p, 1, schemaSeq++));
            }

            // Reject ReqSeq == 0, out-of-bounds cargo (-1, 999), unknown hardpoint, sole engine
            SendForged(new JettisonModuleCmdMsg { ReqSeq = 0, IsMounted = false, CargoIndex = 0 });
            SendForged(new JettisonModuleCmdMsg { ReqSeq = 1, IsMounted = false, CargoIndex = -1 });
            SendForged(new JettisonModuleCmdMsg { ReqSeq = 2, IsMounted = false, CargoIndex = 999 });
            SendForged(new JettisonModuleCmdMsg { ReqSeq = 3, IsMounted = true, CargoIndex = -1, HardpointId = "hp.does.not.exist" });
            SendForged(new JettisonModuleCmdMsg { ReqSeq = 4, IsMounted = true, CargoIndex = -1, HardpointId = "hp.engine.chest" });
            // Replayed ReqSeq <= 4 must also be rejected even with valid CargoIndex = 0
            SendForged(new JettisonModuleCmdMsg { ReqSeq = 4, IsMounted = false, CargoIndex = 0 });

            for (int i = 0; i < 15; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                while (attacker.TryReceiveOnce(out _)) { }
                Thread.Sleep(1);
            }

            Assert.Equal(dropsBeforeForged, host.Session.State.GroundDrops.Count);
            Assert.Equal(cargoBeforeForged, attackerContender.Grid.Cargo.Count);
            Assert.NotNull(attackerContender.Grid.GetMountedOn("hp.engine.chest"));

            // Burst > 8 valid jettisons in < 1000ms: only <= 8 total commands within window can pass
            // Note attacker already consumed 4 window slots (ReqSeq 1..4) in the current 1000ms window!
            // Advance 1100ms to start a clean 1000ms window, then send 12 valid ReqSeq commands.
            nowMs += 1100;
            host.StepOnce(nowMs);
            int dropsBeforeBurst = host.Session.State.GroundDrops.Count;
            attackerContender.Grid.Cargo.Clear();
            for (int i = 0; i < 12; i++)
            {
                attackerContender.Grid.TryAddCargo(Catalog.Autocannon);
            }
            for (uint seq = 10; seq < 22; seq++)
            {
                SendForged(new JettisonModuleCmdMsg { ReqSeq = seq, IsMounted = false, CargoIndex = 0 });
            }
            for (int i = 0; i < 15; i++)
            {
                nowMs += 10;
                host.StepOnce(nowMs);
                while (attacker.TryReceiveOnce(out _)) { }
                Thread.Sleep(1);
            }
            int acceptedBurst = host.Session.State.GroundDrops.Count - dropsBeforeBurst;
            Assert.True(acceptedBurst <= 8, $"Per-peer burst limiter must cap jettisons at <= 8/sec, accepted {acceptedBurst}");
        }

        private static bool PumpUntil(
            ServerMatchHost host,
            RemoteArenaSession[] clients,
            Func<bool> condition,
            ref long nowMs,
            int timeoutMs)
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTimeOffset.UtcNow < deadline)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                for (int i = 0; i < clients.Length; i++)
                {
                    clients[i].PumpNetwork();
                }
                if (condition()) return true;
                Thread.Sleep(2);
            }
            return condition();
        }
    }
}
