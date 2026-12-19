using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using MessagePack;
using RustToDust.ArenaBench;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut12b3aLootAndRepairTests
    {
        private static readonly string[] HeavyAndAssaultChassisIds =
        {
            "condor", "ironclad", "manticore", "breaker", "mammoth", "paladin", "bastion", "anvil"
        };

        private static readonly string[] Wave0LightMediumChassisIds =
        {
            "hornet", "ferret", "kestrel", "mule", "raptor", "spectre"
        };

        private sealed class DropSpyBrain : IBotBrain
        {
            public string Id => "drop_spy";
            public BotVisibleDrop[] LastVisibleDrops { get; private set; } = Array.Empty<BotVisibleDrop>();
            public BotVisiblePod[] LastVisiblePods { get; private set; } = Array.Empty<BotVisiblePod>();

            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }

            public BotDecision Decide(in BotObservation obs)
            {
                LastVisibleDrops = obs.VisibleDrops.ToArray();
                LastVisiblePods = obs.VisiblePods.ToArray();
                return new BotDecision(0f, 0f, obs.Self.Position.X, obs.Self.Position.Z + 10f, false, true);
            }
        }

        [Theory]
        [InlineData(ArenaMapKind.Desert, 42)]
        [InlineData(ArenaMapKind.Desert, 99)]
        [InlineData(ArenaMapKind.Sion, 42)]
        [InlineData(ArenaMapKind.Sion, 77)]
        public void Wave0_NeverSpawnsHeavyOrAssaultChassisOrWave1ProcWeaponsOrInstantKits(ArenaMapKind mapKind, int seed)
        {
            var state = new MatchState(seed: seed, mapKind: mapKind, skipInitialDrop: true);
            bool isSion = mapKind == ArenaMapKind.Sion;
            int expectedTotal = isSion ? 60 : 34;
            int expectedChassis = isSion ? 10 : 6;
            int expectedModules = isSion ? 36 : 20;
            int expectedRepairs = isSion ? 14 : 8;

            Assert.Equal(expectedTotal, state.GroundDrops.Count);
            Assert.All(state.GroundDrops, d => Assert.True(d.HasPayload));
            Assert.All(state.GroundDrops, d => Assert.False(d.IsContested));

            var chassisIds = state.GroundDrops
                .Where(d => d.Chassis is not null)
                .Select(d => d.Chassis!.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Equal(expectedChassis, state.GroundDrops.Count(d => d.Chassis is not null));
            foreach (string lightMed in Wave0LightMediumChassisIds)
            {
                Assert.Contains(lightMed, chassisIds);
            }
            foreach (string heavy in HeavyAndAssaultChassisIds)
            {
                Assert.DoesNotContain(heavy, chassisIds);
            }

            var modules = state.GroundDrops.Where(d => d.Module is not null).Select(d => d.Module!).ToList();
            Assert.Equal(expectedModules, modules.Count);
            Assert.DoesNotContain(modules, m => string.Equals(m.Id, Catalog.Recoilless.Id, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(modules, m => m.IsImperial);
            foreach (var mod in modules)
            {
                if (mod.Procedural is { } proc)
                {
                    Assert.Equal((byte)0, proc.Key.Tier);
                    Assert.Equal(ManufacturerId.ScrapFrontier, proc.Manufacturer);
                }
            }

            Assert.Equal(expectedRepairs, state.GroundDrops.Count(d => d.RepairKind == FieldRepairKind.SlowPatch));
            Assert.Equal(0, state.GroundDrops.Count(d => d.RepairKind == FieldRepairKind.InstantCoreKit));
        }

        [Fact]
        public void ContestedPatronWaves_DeliverMissing8HeavyAssaultChassisAndInstantKitsInsideCenterRing_AndBypassFogOfWar()
        {
            // Verify exact Waves 1/2/3 pools
            var w1 = OrbitalDropSystem.BuildEscalatingWaveGear(1, 42);
            var w2 = OrbitalDropSystem.BuildEscalatingWaveGear(2, 42);
            var w3 = OrbitalDropSystem.BuildEscalatingWaveGear(3, 42);

            Assert.Equal(10, w1.Count);
            Assert.Equal(10, w2.Count);
            Assert.Equal(8, w3.Count);

            var w1Chassis = w1.Where(x => x.Chassis is not null).Select(x => x.Chassis!.Id).ToHashSet();
            var w2Chassis = w2.Where(x => x.Chassis is not null).Select(x => x.Chassis!.Id).ToHashSet();
            var w3Chassis = w3.Where(x => x.Chassis is not null).Select(x => x.Chassis!.Id).ToHashSet();

            Assert.Equal(new[] { "condor", "manticore", "ironclad" }.OrderBy(x => x), w1Chassis.OrderBy(x => x));
            Assert.Equal(new[] { "breaker", "mammoth", "paladin" }.OrderBy(x => x), w2Chassis.OrderBy(x => x));
            Assert.Equal(new[] { "bastion", "anvil" }.OrderBy(x => x), w3Chassis.OrderBy(x => x));

            Assert.Equal(1, w1.Count(x => x.RepairKind == FieldRepairKind.InstantCoreKit));
            Assert.Equal(1, w1.Count(x => x.RepairKind == FieldRepairKind.SlowPatch));
            Assert.Equal(2, w2.Count(x => x.RepairKind == FieldRepairKind.InstantCoreKit));
            Assert.Equal(2, w3.Count(x => x.RepairKind == FieldRepairKind.InstantCoreKit));

            // Trigger Wave 1 live inside ArenaSession and verify global visibility of IsContested drops/pods
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true);
            var spy = new DropSpyBrain();
            session.SetBotBrain(0, spy);
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
                session.SetContenderPose(i, -620f + i * 8f, -620f);
            }

            // Place observer far on the rim so non-contested drops at origin are out of 345m range
            session.SetContenderPose(0, 560f, 560f);

            // Spawn one non-contested drop at center and one contested drop at center
            var hiddenDrop = session.State.SpawnRepairDrop(0f, 0f, FieldRepairKind.SlowPatch, isContested: false);
            var contestedDrop = session.State.SpawnRepairDrop(10f, 0f, FieldRepairKind.InstantCoreKit, isContested: true);

            // Advance sim past Wave 1 (85s) so Wave 1 launches contested pods and bots observe them next tick
            session.State.Time = DropWaveConfig.WaveTimes[1] - 0.02f;
            session.Step();
            session.Step();
            session.Step();

            var wave1Pods = session.State.OrbitalDrop.ActivePods.Where(p => p.WaveIndex == 1).ToList();
            Assert.Equal(10, wave1Pods.Count);
            Assert.All(wave1Pods, p => Assert.True(p.IsContested));

            // Observer at (560, 560) sees contested drops & contested Wave 1 pods across the arena, NOT hiddenDrop
            Assert.Contains(spy.LastVisibleDrops, d => d.DropId == contestedDrop.Id && d.IsContested && d.RepairKind == FieldRepairKind.InstantCoreKit);
            Assert.DoesNotContain(spy.LastVisibleDrops, d => d.DropId == hiddenDrop.Id);
            Assert.True(spy.LastVisiblePods.Count(p => p.IsContested) >= 10,
                $"Expected all 10 contested Wave 1 pods visible globally, got {spy.LastVisiblePods.Count(p => p.IsContested)}");

            // Deploy pods and verify all Wave 1 drops land inside center ring with IsContested = true
            session.State.OrbitalDrop.DeployAllPodsImmediately(session.QueryDropSurface);
            var landedContested = session.State.GroundDrops.Where(d => d.IsContested && d.Id != contestedDrop.Id).ToList();
            Assert.Equal(10, landedContested.Count);
            float safeR = session.State.Spectators.SafeRadius;
            foreach (var d in landedContested)
            {
                float r = MathF.Sqrt(d.X * d.X + d.Z * d.Z);
                Assert.True(r <= safeR * 0.52f, $"Contested Wave 1 drop landed too far from center: r={r:F1}m vs SafeRadius={safeR:F1}m");
            }
        }

        [Fact]
        public void ContenderKill_DropsInstantCoreKitOnlyWhenKilledByContender_RingDeathDropsSlowPatchOnly()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true);
            int beforeDrops = session.State.GroundDrops.Count;

            // Contender 0 kills Contender 1
            session.ForceEliminateContender(1, killer: session.State.Contenders[0]);
            var killDrops = session.State.GroundDrops.Skip(beforeDrops).ToList();
            Assert.Contains(killDrops, d => d.RepairKind == FieldRepairKind.InstantCoreKit);
            Assert.Contains(killDrops, d => d.RepairKind == FieldRepairKind.SlowPatch);
            var wreckDrop = Assert.Single(killDrops, d => d.Chassis is not null);
            Assert.True(wreckDrop.IsSalvagedWreck);

            // Ring / environment death (killer = null) drops SlowPatch ONLY, ZERO InstantCoreKit
            int beforeRingDeath = session.State.GroundDrops.Count;
            session.ForceEliminateContender(2, killer: null);
            var ringDrops = session.State.GroundDrops.Skip(beforeRingDeath).ToList();
            Assert.DoesNotContain(ringDrops, d => d.RepairKind == FieldRepairKind.InstantCoreKit);
            Assert.Single(ringDrops, d => d.RepairKind == FieldRepairKind.SlowPatch);
            var ringWreck = Assert.Single(ringDrops, d => d.Chassis is not null);
            Assert.True(ringWreck.IsSalvagedWreck);
        }

        [Fact]
        public void SwapChassis_NeverGrantsFreeCoreHpFloor_AndSalvagedWreckStartsAt45PercentArmor()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.Grid.TryQuickBoltOrCargo(Catalog.WeldedPlate, out _);

            // Damage contender down to ~30% CoreHp (well below the deleted 0.75f floor!)
            float targetCore = c.Grid.MaxCoreHp * 0.30f;
            c.Grid.ApplyReplicatedCoreHp(targetCore);
            float preRatio = c.Grid.CoreHp / c.Grid.MaxCoreHp;
            Assert.InRange(preRatio, 0.29f, 0.31f);

            // Spawn salvaged wreck next to contender and swap into it:
            // salvaged wrecks carry 45% Armor & 45% CoreHp (ruling cut-36e-salvaged-wreck-core-hp).
            var wreckDrop = state.SpawnChassisDrop(c.X + 1.0f, c.Z, Catalog.Mule, isContested: false, isSalvagedWreck: true);
            Assert.True(state.TryInteractDropById(c.Id, wreckDrop.Id));

            float postRatio = c.Grid.CoreHp / c.Grid.MaxCoreHp;
            Assert.InRange(postRatio, 0.44f, 0.46f); // exact 45% salvaged core HP!
            Assert.InRange(c.Grid.TotalArmorRatio(), 0.44f, 0.46f); // exact 45% salvaged armor!

            // Old discarded hull must also be flagged IsSalvagedWreck = true and retain clamped pre-swap CoreHp (~0.30)
            var discardedOld = state.GroundDrops[^1];
            Assert.NotNull(discardedOld.Chassis);
            Assert.True(discardedOld.IsSalvagedWreck);
            Assert.InRange(discardedOld.CoreHpRatio, 0.29f, 0.31f);

            // Swapping back onto own discarded hull grants zero free CoreHp heal (stays at ~0.30)
            Assert.True(state.TryInteractDropById(c.Id, discardedOld.Id));
            Assert.InRange(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0.29f, 0.31f);

            // Fresh Orbital Wave chassis drop starts at 100% CoreHp AND 100% Armor
            var freshPodDrop = state.SpawnChassisDrop(c.X + 1.0f, c.Z, Catalog.Paladin, isContested: true, isSalvagedWreck: false);
            Assert.True(state.TryInteractDropById(c.Id, freshPodDrop.Id));

            float afterFreshRatio = c.Grid.CoreHp / c.Grid.MaxCoreHp;
            Assert.InRange(afterFreshRatio, 0.995f, 1.001f);
            Assert.InRange(c.Grid.TotalArmorRatio(), 0.995f, 1.001f);
            Assert.Equal(1, c.ContestedPickups);
        }

        [Fact]
        public void SlowPatch_And_InstantCoreKit_RestoreProportionalArmorAndCore_AndRejectFullHpPickup()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var p = state.Contenders[0];
            for (int i = 1; i < state.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -620f + i * 8f, -620f);
                session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            // 1. Full-HP pickup guard must store up to cap (3 Nanokits / 6 Patches), and reject only once stack is full
            var patchDrop = state.SpawnRepairDrop(p.X + 1.0f, p.Z, FieldRepairKind.SlowPatch);
            var nanoDrop = state.SpawnRepairDrop(p.X - 1.0f, p.Z, FieldRepairKind.InstantCoreKit);
            Assert.True(state.TryInteractDropById(p.Id, patchDrop.Id));
            Assert.True(state.TryInteractDropById(p.Id, nanoDrop.Id));
            Assert.True(patchDrop.PickedUp);
            Assert.True(nanoDrop.PickedUp);
            Assert.Equal((byte)1, p.StoredRepairPatches);
            Assert.Equal((byte)1, p.StoredNanokits);

            p.StoredRepairPatches = MatchState.MaxStoredRepairPatches;
            p.StoredNanokits = MatchState.MaxStoredNanokits;
            var fullPatchDrop = state.SpawnRepairDrop(p.X + 1.2f, p.Z, FieldRepairKind.SlowPatch);
            var fullNanoDrop = state.SpawnRepairDrop(p.X - 1.2f, p.Z, FieldRepairKind.InstantCoreKit);
            Assert.False(state.TryInteractDropById(p.Id, fullPatchDrop.Id));
            Assert.False(state.TryInteractDropById(p.Id, fullNanoDrop.Id));
            Assert.False(fullPatchDrop.PickedUp);
            Assert.False(fullNanoDrop.PickedUp);

            // 2. Injure contender to 20% CoreHp, 10% Armor across all active cells, and heat cells to 120C
            p.Grid.ApplyReplicatedCoreHp(p.Grid.MaxCoreHp * 0.20f);
            for (int y = 0; y < p.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < p.Grid.Spec.Width; x++)
                {
                    if (!p.Grid.Spec.IsActive(x, y)) continue;
                    p.Grid.Armor[x, y] = p.Grid.MaxArmor[x, y] * 0.10f;
                    p.Grid.Temperature[x, y] = 120f;
                }
            }

            // Pick up SlowPatch when stack is full + damaged: applies +30% Core / +40% Armor over 4s
            p.StoredRepairPatches = MatchState.MaxStoredRepairPatches;
            Assert.True(state.TryInteractDropById(p.Id, fullPatchDrop.Id));
            Assert.True(fullPatchDrop.PickedUp);
            Assert.InRange(p.ActiveHoTRemainingSec, 3.9f, 4.1f);
            Assert.Equal(FieldRepairKind.SlowPatch, p.ActiveHoTKind);

            // Step 4 seconds (240 ticks @ 60Hz)
            for (int t = 0; t < 240; t++)
            {
                state.StepFieldRepairs(ArenaSession.FixedDt);
            }
            Assert.Equal(0f, p.ActiveHoTRemainingSec);
            Assert.Equal(FieldRepairKind.None, p.ActiveHoTKind);
            Assert.InRange(p.Grid.CoreHp / p.Grid.MaxCoreHp, 0.49f, 0.51f); // 0.20 + 0.30 = 0.50
            Assert.InRange(p.Grid.TotalArmorRatio(), 0.49f, 0.51f); // 0.10 + 0.40 = 0.50

            // 3. Pick up InstantCoreKit: -25C cooling immediately + HoT to 100% Core / 100% Armor over 12s
            p.Grid.ApplyReplicatedCoreHp(p.Grid.MaxCoreHp * 0.30f);
            for (int y = 0; y < p.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < p.Grid.Spec.Width; x++)
                {
                    if (!p.Grid.Spec.IsActive(x, y)) continue;
                    p.Grid.Armor[x, y] = p.Grid.MaxArmor[x, y] * 0.20f;
                    p.Grid.Temperature[x, y] = 120f;
                }
            }

            p.StoredNanokits = MatchState.MaxStoredNanokits;
            Assert.True(state.TryInteractDropById(p.Id, fullNanoDrop.Id));
            Assert.True(fullNanoDrop.PickedUp);
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.ActiveHoTKind);
            Assert.InRange(p.ActiveHoTRemainingSec, 11.9f, 12.1f);
            for (int y = 0; y < p.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < p.Grid.Spec.Width; x++)
                {
                    if (!p.Grid.Spec.IsActive(x, y)) continue;
                    Assert.InRange(p.Grid.Temperature[x, y], 94.9f, 95.1f); // 120 - 25 = 95C
                }
            }
            for (int t = 0; t < 720; t++)
            {
                state.StepFieldRepairs(ArenaSession.FixedDt);
            }
            Assert.Equal(0f, p.ActiveHoTRemainingSec);
            Assert.Equal(FieldRepairKind.None, p.ActiveHoTKind);
            Assert.InRange(p.Grid.CoreHp / p.Grid.MaxCoreHp, 0.99f, 1.01f);
            Assert.InRange(p.Grid.TotalArmorRatio(), 0.99f, 1.01f);
            Assert.Equal(4, p.RepairPickups);
            Assert.True(p.HealingDone > 0f);
        }

        [Fact]
        public void AllThreeBotArchitectures_PursueRepairDropsWhenDamaged_AndContestCenterDropWhenHealthy()
        {
            IBotBrain[] brains =
            {
                BotRegistry.Create("utility__thermal_brawler"),
                BotRegistry.Create("goap__salvage_scavenger"),
                BotRegistry.Create("bt__zone_controller")
            };

            foreach (var brain in brains)
            {
                // A. Damaged bot actively seeks & picks up nearby InstantCoreKit
                using (var session = new ArenaSession(seed: 17, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true))
                {
                    session.State.GroundDrops.Clear();
                    for (int i = 1; i < session.State.Contenders.Count; i++)
                    {
                        session.SetContenderPose(i, -620f + i * 8f, -620f);
                        session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
                    }

                    session.SetBotBrain(0, brain);
                    session.SetContenderPose(0, 0f, 0f, yaw: 0f);
                    var bot = session.State.Contenders[0];
                    bot.Grid.ApplyReplicatedCoreHp(bot.Grid.MaxCoreHp * 0.40f);
                    for (int y = 0; y < bot.Grid.Spec.Height; y++)
                    {
                        for (int x = 0; x < bot.Grid.Spec.Width; x++)
                        {
                            if (bot.Grid.Spec.IsActive(x, y))
                            {
                                bot.Grid.Armor[x, y] = bot.Grid.MaxArmor[x, y] * 0.35f;
                            }
                        }
                    }

                    var kit = session.State.SpawnRepairDrop(0f, 22f, FieldRepairKind.InstantCoreKit, isContested: false);
                    for (int t = 0; t < 540 && bot.Grid.CoreHp / bot.Grid.MaxCoreHp <= 0.75f; t++)
                    {
                        session.Step();
                    }

                    Assert.True(kit.PickedUp, $"Brain '{brain.Id}' failed to seek and pick up InstantCoreKit when damaged at 22m.");
                    Assert.True(bot.Grid.CoreHp / bot.Grid.MaxCoreHp > 0.75f,
                        $"Brain '{brain.Id}' CoreHp should have jumped after driving over and channeling InstantCoreKit (stored={bot.StoredNanokits}, ch={bot.RepairChannelKind}, elapsed={bot.RepairChannelElapsedSec:F2}).");
                }

                // B. Healthy bot moves inward to contest a far IsContested heavy chassis drop (beyond normal 340m cap)
                using (var session = new ArenaSession(seed: 19, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true))
                {
                    session.State.GroundDrops.Clear();
                    for (int i = 1; i < session.State.Contenders.Count; i++)
                    {
                        session.SetContenderPose(i, -620f + i * 8f, -620f);
                        session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
                    }

                    session.SetBotBrain(0, brain);
                    session.SetContenderPose(0, 0f, -420f, yaw: 0f);
                    var bot = session.State.Contenders[0];
                    bot.Grid.SwapChassis(Catalog.Spectre); // Already upgraded past starter
                    var contestedHeavy = session.State.SpawnChassisDrop(0f, 0f, Catalog.Paladin, isContested: true);

                    float startDist = MathF.Sqrt(bot.X * bot.X + bot.Z * bot.Z);
                    for (int t = 0; t < 180; t++)
                    {
                        session.Step();
                    }
                    float endDist = MathF.Sqrt(bot.X * bot.X + bot.Z * bot.Z);
                    Assert.True(endDist < startDist - 25f,
                        $"Healthy brain '{brain.Id}' should push inward toward contested Paladin at center (startDist={startDist:F1}m, endDist={endDist:F1}m, picked={contestedHeavy.PickedUp}).");
                }
            }
        }

        [Fact]
        public void WireRoundTrip_ReplicatesFieldRepairKind_IsContested_ContenderRepairEvent_AndCorePvsHoT()
        {
            Assert.Equal((ushort)13, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-14a", JoinReqMsg.CurrentClientVersion);

            // 1. SnapshotCodec CorePvs HoT round-trip + <= 1152B guarantee
            var snapState = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
            var localSnap = snapState.Contenders[0];
            localSnap.ActiveHoTRemainingSec = 7.4f;
            byte[] corePvs = SnapshotCodec.EncodeCorePvs(
                1, 10, 20, 1.5f, 5, 50, 450f, MatchPhase.Active, null, 0, 0xFFF,
                localSnap, Vector3.Zero, new List<NetContenderState>(), new List<NetWalkerEntry>(), new List<NetSpectatorState>());
            Assert.True(corePvs.Length <= SnapshotCodec.MaxLatestPayloadBytes);
            Assert.True(SnapshotCodec.TryDecodeCorePvs(corePvs, out var decoded));
            Assert.InRange(decoded.LocalHoTRemainingSec, 7.3f, 7.5f);

            // 2. Full ServerMatchHost <-> RemoteArenaSession round-trip
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, autoRestartSec: 0);
            host.Session.State.OrbitalDrop.DeployAllPodsImmediately(host.Session.QueryDropSurface);
            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "RepairTester");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int t = 0; t < 180 && !client.IsJoined; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                Thread.Sleep(3);
            }
            Assert.True(client.IsJoined, "Client failed to connect to ServerMatchHost on Protocol v5.");

            int localId = client.LocalContenderId;
            var hostLocal = host.Session.State.Contenders[localId];

            // Park rival bots far away and move local player to center plaza (away from SpectatorRing) so nobody shoots our test player
            hostLocal.HasTouchdownPose = false;
            host.Session.SetContenderPose(localId, 0f, 0f, 0f);
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (i == localId) continue;
                host.Session.SetContenderPose(i, -620f + i * 8f, -620f);
                host.Session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            // Spawn a far contested InstantCoreKit (beyond PVS!) and a nearby SlowPatch beyond drive-over radius (5.5m)
            var farContested = host.Session.State.SpawnRepairDrop(
                hostLocal.X + 460f,
                hostLocal.Z,
                FieldRepairKind.InstantCoreKit,
                isContested: true);
            var nearPatch = host.Session.State.SpawnRepairDrop(
                hostLocal.X + 5.5f,
                hostLocal.Z,
                FieldRepairKind.SlowPatch,
                isContested: false);
            hostLocal.StoredRepairPatches = MatchState.MaxStoredRepairPatches;

            // Injure host local player so repair can trigger
            hostLocal.Grid.ApplyReplicatedCoreHp(hostLocal.Grid.MaxCoreHp * 0.45f);
            for (int y = 0; y < hostLocal.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < hostLocal.Grid.Spec.Width; x++)
                {
                    if (hostLocal.Grid.Spec.IsActive(x, y))
                    {
                        hostLocal.Grid.Armor[x, y] = hostLocal.Grid.MaxArmor[x, y] * 0.40f;
                    }
                }
            }

            bool sawRepairEvent = false;
            var collectedEvents = new List<ISimEvent>();

            // Pump host & client so drops replicate, then trigger repair on host
            for (int t = 0; t < 25; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                client.DrainSimEvents(collectedEvents);
                Thread.Sleep(3);
            }

            // Verify far contested drop bypassed PVS and replicated FieldRepairKind + IsContested
            var repContested = client.ViewState.GroundDrops.FirstOrDefault(d => d.Id == farContested.Id);
            Assert.NotNull(repContested);
            Assert.True(repContested!.IsContested);
            Assert.Equal(FieldRepairKind.InstantCoreKit, repContested.RepairKind);

            var repPatch = client.ViewState.GroundDrops.FirstOrDefault(d => d.Id == nearPatch.Id);
            Assert.NotNull(repPatch);
            Assert.Equal(FieldRepairKind.SlowPatch, repPatch!.RepairKind);

            // Apply SlowPatch on host and verify ContenderRepairEvent + CorePvs LocalHoTRemainingSec replicate cleanly
            Assert.True(host.Session.State.TryInteractDropById(localId, nearPatch.Id));

            for (int t = 0; t < 45; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                collectedEvents.Clear();
                client.DrainSimEvents(collectedEvents);
                if (collectedEvents.OfType<ContenderRepairEvent>().Any(e => e.ContenderId == localId))
                {
                    sawRepairEvent = true;
                }
                Thread.Sleep(3);
            }

            Assert.True(sawRepairEvent, "Expected ContenderRepairEvent to replicate to RemoteArenaSession.");
            Assert.True(client.LocalContender.ActiveHoTRemainingSec > 5.0f,
                $"Expected replicated ActiveHoTRemainingSec > 5s, got {client.LocalContender.ActiveHoTRemainingSec:F2}s");
            Assert.True(client.LocalContender.Grid.CoreHp > hostLocal.Grid.MaxCoreHp * 0.45f,
                "Expected RemoteArenaSession CoreHp to heal upward during SlowPatch HoT.");
        }

        [Fact]
        public void SwapChassis_PingPongOnStrippedPaladinGrantsZeroArmor_AndOneHpNeverHealsToFivePercent()
        {
            var state = new MatchState(seed: 1201, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);

            // Strip Paladin to 0% armor
            for (int y = 0; y < c.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < c.Grid.Spec.Width; x++)
                {
                    c.Grid.Armor[x, y] = 0f;
                }
            }
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);

            // Place a salvaged Mule ground drop right beside the contender
            var muleDrop = state.SpawnChassisDrop(c.X + 1.2f, c.Z, Catalog.Mule, isContested: false, isSalvagedWreck: true);

            // Swap 1: Paladin (0%) -> Mule (45%); discarded Paladin MUST retain 0% armor on the ground
            Assert.True(state.TryInteractDropById(0, muleDrop.Id));
            Assert.Equal("mule", c.Grid.Spec.Id);
            var droppedPaladin = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "paladin");
            Assert.Equal(0f, droppedPaladin.ArmorRatio, precision: 4);

            // Strip Mule to 0% armor too, then ping-pong back to Paladin and back to Mule twice
            for (int y = 0; y < c.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < c.Grid.Spec.Width; x++)
                {
                    c.Grid.Armor[x, y] = 0f;
                }
            }
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);

            Assert.True(state.TryInteractDropById(0, droppedPaladin.Id));
            Assert.Equal("paladin", c.Grid.Spec.Id);
            Assert.True(c.Grid.TotalArmorRatio() <= 0.0001f,
                $"Ping-pong swap #1 back onto stripped Paladin gained free armor: {c.Grid.TotalArmorRatio():F4}");

            var droppedMule = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "mule");
            Assert.Equal(0f, droppedMule.ArmorRatio, precision: 4);
            Assert.True(state.TryInteractDropById(0, droppedMule.Id));
            Assert.Equal("mule", c.Grid.Spec.Id);
            Assert.True(c.Grid.TotalArmorRatio() <= 0.0001f,
                $"Ping-pong swap #2 back onto stripped Mule gained free armor: {c.Grid.TotalArmorRatio():F4}");

            // Fresh orbital chassis drop (isSalvagedWreck: false) restores 100% CoreHp & Armor,
            // while the discarded 1 HP hull left on the ground retains ~1 HP so swapping back never heals to 5%
            var freshPaladin = state.SpawnChassisDrop(c.X + 1.0f, c.Z, Catalog.Paladin, isContested: false, isSalvagedWreck: false);
            c.Grid.ApplyReplicatedCoreHp(1.0f);
            float preRatio = c.Grid.CoreHp / c.Grid.MaxCoreHp;
            Assert.True(preRatio < 0.01f);

            Assert.True(state.TryInteractDropById(0, freshPaladin.Id));
            Assert.InRange(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0.995f, 1.001f);
            Assert.InRange(c.Grid.TotalArmorRatio(), 0.995f, 1.001f);

            var discardedOneHpMule = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "mule");
            Assert.True(discardedOneHpMule.CoreHpRatio < 0.01f,
                $"Discarded 1 HP Mule must retain <1% CoreHpRatio, got {discardedOneHpMule.CoreHpRatio:F4}");

            Assert.True(state.TryInteractDropById(0, discardedOneHpMule.Id));
            float expectedMax = MathF.Max(1.0f, c.Grid.MaxCoreHp * preRatio) + 0.05f;
            Assert.True(c.Grid.CoreHp <= expectedMax,
                $"Swapping back onto discarded 1 HP hull healed upward to {c.Grid.CoreHp:F2}/{c.Grid.MaxCoreHp:F2} (ratio={c.Grid.CoreHp / c.Grid.MaxCoreHp:F4})");
            Assert.True(c.Grid.CoreHp < c.Grid.MaxCoreHp * 0.03f,
                $"Expected swapped 1 HP chassis to stay well below 5% floor, got {c.Grid.CoreHp:F2}/{c.Grid.MaxCoreHp:F2}");
        }

        [Fact]
        public void FullHpContender_SkipsCloserRepairKit_AndPicksUpKillPileWeapon()
        {
            var state = new MatchState(seed: 1202, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.Grid.Cargo.Clear();

            // Place repair kits closer than the weapon on a simulated kill pile
            var kit = state.SpawnRepairDrop(c.X + 0.6f, c.Z, FieldRepairKind.InstantCoreKit);
            var patch = state.SpawnRepairDrop(c.X + 1.0f, c.Z, FieldRepairKind.SlowPatch);
            var weapon = state.SpawnModuleDrop(c.X + 2.4f, c.Z, Catalog.Autocannon);

            Assert.False(MatchState.CanConsumeFieldRepair(c.Grid));

            var nearestActionable = state.FindNearestInteractableDrop(0);
            Assert.NotNull(nearestActionable);
            Assert.Equal(weapon.Id, nearestActionable!.Id);

            Assert.True(state.TryInteractNearestDrop(0));
            Assert.True(weapon.PickedUp);
            Assert.False(kit.PickedUp);
            Assert.False(patch.PickedUp);

            // With only repair kits remaining in range at full HP:
            // default interactable query returns null, while HUD query (includeBlockedRepair: true) still finds the kit to display the save hint.
            Assert.Null(state.FindNearestInteractableDrop(0, includeBlockedRepair: false));
            var hudBlockedHint = state.FindNearestInteractableDrop(0, includeBlockedRepair: true);
            Assert.NotNull(hudBlockedHint);
            Assert.Equal(kit.Id, hudBlockedHint!.Id);
        }

        [Fact]
        public void DropPodSteering_FullHpBotsIgnoreRepairDrops_AcrossAllThreeImplementations()
        {
            IBotBrain[] brains =
            {
                BotRegistry.Create("utility__thermal_brawler"),
                new BaselineBotBrain(),
                new SimpleTunedBotBrain()
            };

            foreach (var brain in brains)
            {
                using var session = new ArenaSession(seed: 1203, mapKind: ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: false);
                session.SetBotBrain(0, brain);

                var pod0 = session.State.OrbitalDrop.ActivePods.First(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == 0);
                // Put pod0 near arena center so safe-ring override does not fire
                pod0.X = 0f;
                pod0.Z = 0f;
                pod0.VelX = 0f;
                pod0.VelZ = 0f;

                // Clear all ground drops and place a closer SlowPatch to the west (-22, 0) and a Kestrel chassis to the east (+62, 0)
                session.State.GroundDrops.Clear();
                session.State.SpawnRepairDrop(-22f, 0f, FieldRepairKind.SlowPatch, isContested: false);
                session.State.SpawnChassisDrop(62f, 0f, Catalog.Kestrel, isContested: false, isSalvagedWreck: false);

                float startX = pod0.X;
                for (int t = 0; t < 45 && session.State.Contenders[0].IsInDropPod; t++)
                {
                    session.Step();
                }

                Assert.True(pod0.X > startX + 1.0f,
                    $"Full-HP drop-pod brain '{brain.Id}' failed to steer east toward Kestrel (+62); ended at X={pod0.X:F2} (SlowPatch was at -22).");
            }
        }

        [Fact]
        public void SlowPatchRefresh_FlushesPendingPartialWindowDelta_WithoutLosingTelemetry()
        {
            var state = new MatchState(seed: 1204, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.Grid.ApplyReplicatedCoreHp(c.Grid.MaxCoreHp * 0.40f);
            for (int y = 0; y < c.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < c.Grid.Spec.Width; x++)
                {
                    if (c.Grid.Spec.IsActive(x, y))
                    {
                        c.Grid.Armor[x, y] = c.Grid.MaxArmor[x, y] * 0.40f;
                    }
                }
            }

            var events = new List<(FieldRepairKind Kind, float RemSec, float CoreDelta, float ArmorDelta)>();
            state.RepairApplied += (_, kind, rem, coreD, armorD) => events.Add((kind, rem, coreD, armorD));

            state.ApplyFieldRepair(c, FieldRepairKind.SlowPatch);
            // Step 0.25s (< 0.50s HoT sync interval) so partial-window delta sits in HoTPendingCoreDelta/ArmorDelta
            for (int i = 0; i < 15; i++)
            {
                state.StepFieldRepairs(1f / 60f);
            }
            Assert.True(c.HoTPendingCoreDelta > 0.1f);
            Assert.True(c.HoTPendingArmorDelta > 0.1f);
            float expectedCore = c.HoTPendingCoreDelta;
            float expectedArmor = c.HoTPendingArmorDelta;

            state.ApplyFieldRepair(c, FieldRepairKind.SlowPatch);
            var refreshEvent = events.Last();
            Assert.Equal(FieldRepairKind.SlowPatch, refreshEvent.Kind);
            Assert.Equal(MatchState.SlowPatchDurationSec, refreshEvent.RemSec, precision: 3);
            Assert.Equal(expectedCore, refreshEvent.CoreDelta, precision: 3);
            Assert.Equal(expectedArmor, refreshEvent.ArmorDelta, precision: 3);
            Assert.Equal(0f, c.HoTPendingCoreDelta, precision: 4);
            Assert.Equal(0f, c.HoTPendingArmorDelta, precision: 4);
        }

        [Fact]
        public void ContestedWavePod_RetroBurnEventPropagatesIsContestedAndRepairKind()
        {
            using var session = new ArenaSession(seed: 1205, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            session.State.Time = 84.95f;

            bool sawContestedRetroBurn = false;
            bool sawInstantKitRetroBurn = false;

            for (int tick = 0; tick < 900; tick++)
            {
                session.Step();
                foreach (var ev in session.State.PodEvents)
                {
                    if (ev.Kind == DropPodEventKind.PodRetroBurnStart && ev.WaveIndex == 1)
                    {
                        if (ev.IsContested)
                        {
                            sawContestedRetroBurn = true;
                        }
                        if (ev.IsContested && ev.RepairKind == FieldRepairKind.InstantCoreKit)
                        {
                            sawInstantKitRetroBurn = true;
                        }
                    }
                }
                if (sawContestedRetroBurn && sawInstantKitRetroBurn)
                {
                    break;
                }
            }

            Assert.True(sawContestedRetroBurn, "Expected Wave 1 PodRetroBurnStart event to preserve IsContested=true.");
            Assert.True(sawInstantKitRetroBurn, "Expected Wave 1 InstantCoreKit PodRetroBurnStart event to preserve RepairKind=InstantCoreKit and IsContested=true.");
        }

        [Fact]
        public void ArenaBenchRunner_AggregatesHealingRepairAndContestedPickupsIntoLeaderboardAndTelemetry()
        {
            var opts = new ArenaBenchOptions
            {
                Suite = BenchmarkSuite.Dev,
                Mode = TournamentMode.Ffa,
                Map = MapSelection.Desert,
                WithDrop = false,
                Mirrors = 1,
                MaxSeconds = 12f,
                Threads = 1,
                WriteJsonArtifact = false
            };

            var run = ArenaBenchRunner.Run(
                opts,
                explicitBotIds: new[] { BotRegistry.BaselineBotId },
                explicitSeeds: new[] { new SeedSpec(ArenaMapKind.Desert, 1206) });

            Assert.Single(run.Leaderboard);
            Assert.NotNull(run.MatchTelemetryRows);
            Assert.Equal(12, run.MatchTelemetryRows!.Count);

            var fixture = run.Fixtures[0];
            double expectedAvgHeal = fixture.SlotResults.Average(s => (double)s.HealingDone);
            double expectedAvgRepairs = fixture.SlotResults.Average(s => (double)s.RepairPickups);
            double expectedAvgContested = fixture.SlotResults.Average(s => (double)s.ContestedPickups);

            var entry = run.Leaderboard[0];
            Assert.Equal(expectedAvgHeal, entry.AvgHealingDone, precision: 4);
            Assert.Equal(expectedAvgRepairs, entry.AvgRepairPickups, precision: 4);
            Assert.Equal(expectedAvgContested, entry.AvgContestedPickups, precision: 4);

            for (int i = 0; i < fixture.SlotResults.Length; i++)
            {
                Assert.Equal(fixture.SlotResults[i].HealingDone, run.MatchTelemetryRows[i].HealingDone, precision: 4);
                Assert.Equal(fixture.SlotResults[i].RepairPickups, run.MatchTelemetryRows[i].RepairPickups);
                Assert.Equal(fixture.SlotResults[i].ContestedPickups, run.MatchTelemetryRows[i].ContestedPickups);
            }

            string md = BenchmarkReportWriter.FormatMarkdown(run);
            Assert.Contains("| Heal | Repairs | Contested |", md);
        }

        [Fact]
        public void SwapChassis_ModuleMountAndCargoReEquipPingPong_NeverManufacturesBaseHullArmor()
        {
            var state = new MatchState(seed: 1210, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);

            // Strip Paladin (A) completely to 0% armor
            for (int y = 0; y < c.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < c.Grid.Spec.Width; x++)
                {
                    c.Grid.Armor[x, y] = 0f;
                }
            }
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);

            // Pick up a fresh ground GildedPlate onto stripped A: strict ratio monotonicity keeps 0% cell armor at 0f
            var plateDrop = state.SpawnModuleDrop(c.X + 0.8f, c.Z, Catalog.GildedPlate);
            Assert.True(state.TryInteractDropById(0, plateDrop.Id));
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);

            // Spawn a 0% salvaged Mule (B) drop and swap A -> B -> A
            var muleDrop = state.SpawnChassisDrop(c.X + 1.2f, c.Z, Catalog.Mule, isContested: false, isSalvagedWreck: true, armorRatio: 0f);
            Assert.True(state.TryInteractDropById(0, muleDrop.Id));
            Assert.Equal("mule", c.Grid.Spec.Id);
            var droppedPaladin = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "paladin");
            Assert.Equal(0f, droppedPaladin.ArmorRatio, precision: 4);
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);

            Assert.True(state.TryInteractDropById(0, droppedPaladin.Id));
            Assert.Equal("paladin", c.Grid.Spec.Id);
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);

            // Ensure GildedPlate is in cargo (or add one to cargo) and re-equip from cargo onto an armor hardpoint on A
            var armorHp = c.Grid.Spec.Hardpoints.First(hp => hp.Kind == HardpointKind.Armor);
            c.Grid.Mounted.RemoveAll(m => m.HardpointId == armorHp.Id);
            int plateCargoIdx = c.Grid.Cargo.FindIndex(m => m.Id == Catalog.GildedPlate.Id);
            if (plateCargoIdx < 0)
            {
                c.Grid.Cargo.Clear();
                Assert.True(c.Grid.TryAddCargo(Catalog.GildedPlate));
                plateCargoIdx = 0;
            }
            Assert.False(c.Grid.TryEquipFromCargo(plateCargoIdx, armorHp.Id));
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);

            // Swap A -> B and B -> A again: armor on A MUST remain strictly 0.0f
            var droppedMule = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "mule");
            Assert.Equal(0f, droppedMule.ArmorRatio, precision: 4);
            Assert.True(state.TryInteractDropById(0, droppedMule.Id));
            var droppedPaladin2 = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "paladin");
            Assert.Equal(0f, droppedPaladin2.ArmorRatio, precision: 4);

            Assert.True(state.TryInteractDropById(0, droppedPaladin2.Id));
            Assert.Equal("paladin", c.Grid.Spec.Id);
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);
        }

        [Fact]
        public void RatioMonotonicity_GildedToWeldedSwapNeverExceedsMaxArmorOrBleedsIntoHull()
        {
            var state = new MatchState(seed: 1212, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            var jackal = Catalog.ChassisById["jackal"];
            c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);

            // Damage Paladin to a low operational ratio (5% armor) and put WeldedPlate in cargo
            for (int y = 0; y < c.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < c.Grid.Spec.Width; x++)
                {
                    if (c.Grid.Spec.IsActive(x, y))
                    {
                        c.Grid.Armor[x, y] = c.Grid.MaxArmor[x, y] * 0.05f;
                    }
                }
            }
            c.Grid.Cargo.Clear();
            Assert.True(c.Grid.TryAddCargo(Catalog.WeldedPlate));

            // Pick up fresh ground GildedPlate, then replace it via TryEquipFromCargo(WeldedPlate)
            var gildedDrop = state.SpawnModuleDrop(c.X + 0.8f, c.Z, Catalog.GildedPlate);
            Assert.True(state.TryInteractDropById(0, gildedDrop.Id));

            var mountedGilded = c.Grid.Mounted.First(m => m.Spec.Id == Catalog.GildedPlate.Id);
            int weldedIdx = c.Grid.Cargo.FindIndex(m => m.Id == Catalog.WeldedPlate.Id);
            Assert.True(weldedIdx >= 0);
            Assert.True(c.Grid.TryEquipFromCargo(weldedIdx, mountedGilded.HardpointId));

            // Every cell must satisfy Armor[x,y] <= MaxArmor[x,y] unconditionally
            for (int y = 0; y < c.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < c.Grid.Spec.Width; x++)
                {
                    Assert.True(c.Grid.Armor[x, y] <= c.Grid.MaxArmor[x, y] + 1e-4f,
                        $"Cell ({x},{y}) Armor={c.Grid.Armor[x, y]:F2} exceeded MaxArmor={c.Grid.MaxArmor[x, y]:F2}");
                }
            }
            float preSwapRatio = c.Grid.TotalArmorRatio();
            Assert.InRange(preSwapRatio, 0f, 0.051f);

            // Swap Paladin -> 0% Jackal -> Paladin: final Paladin armor MUST NOT exceed pre-swap ratio
            var jackalDrop = state.SpawnChassisDrop(c.X + 1.1f, c.Z, jackal, isContested: false, isSalvagedWreck: true, armorRatio: 0f);
            Assert.True(state.TryInteractDropById(0, jackalDrop.Id));
            var droppedPaladin = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "paladin");
            Assert.InRange(droppedPaladin.ArmorRatio, 0f, preSwapRatio + 1e-4f);

            Assert.True(state.TryInteractDropById(0, droppedPaladin.Id));
            Assert.Equal("paladin", c.Grid.Spec.Id);
            Assert.InRange(c.Grid.TotalArmorRatio(), 0f, preSwapRatio + 1e-4f);
        }

        [Fact]
        public void RatioMonotonicity_OverflowPlateDropPickupNeverManufacturesFreeArmor()
        {
            var state = new MatchState(seed: 1213, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            var jackal = Catalog.ChassisById["jackal"];
            c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);

            // Mount GildedPlate on Paladin, fill every armor/cargo slot so swapping to smaller Jackal overflows GildedPlate to ground
            var armorHp = c.Grid.Spec.Hardpoints.First(hp => hp.Kind == HardpointKind.Armor);
            Assert.True(c.Grid.TryMount(Catalog.GildedPlate, armorHp.Id));
            // Strip Paladin completely to 0% armor after mounting
            for (int y = 0; y < c.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < c.Grid.Spec.Width; x++)
                {
                    c.Grid.Armor[x, y] = 0f;
                }
            }
            c.Grid.Cargo.Clear();
            while (c.Grid.Cargo.Count < c.Grid.Spec.CargoCapacity)
            {
                Assert.True(c.Grid.TryAddCargo(Catalog.WeldedPlate));
            }

            // Swap to 0% Jackal -> overflows GildedPlate (or extra plates) to ground tagged IsSalvagedWreck=true
            var jackalDrop = state.SpawnChassisDrop(c.X + 1.0f, c.Z, jackal, isContested: false, isSalvagedWreck: true, armorRatio: 0f);
            int dropsBeforeSwap = state.GroundDrops.Count;
            Assert.True(state.TryInteractDropById(0, jackalDrop.Id));

            var overflowPlateDrops = state.GroundDrops.Skip(dropsBeforeSwap)
                .Where(d => !d.PickedUp && d.Module is { ArmorBonus: > 0f })
                .ToList();
            Assert.NotEmpty(overflowPlateDrops);
            Assert.All(overflowPlateDrops, d => Assert.True(d.IsSalvagedWreck));

            // Swap back to dropped Paladin and pick up the overflowed ground plate
            var droppedPaladin = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "paladin");
            Assert.True(state.TryInteractDropById(0, droppedPaladin.Id));
            Assert.Equal("paladin", c.Grid.Spec.Id);
            c.Grid.Mounted.RemoveAll(m => m.HardpointId == armorHp.Id);

            var overflowPlate = overflowPlateDrops[0];
            Assert.True(state.TryInteractDropById(0, overflowPlate.Id));
            Assert.Equal(0f, c.Grid.TotalArmorRatio(), precision: 4);
        }

        [Fact]
        public void RatioMonotonicity_FullHullCargoPlateEquip_PreservesLegitimateHullArmorOnSwap()
        {
            var state = new MatchState(seed: 1214, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            var jackal = Catalog.ChassisById["jackal"];
            c.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);
            Assert.Equal(1.0f, c.Grid.TotalArmorRatio(), precision: 4);

            // Equip GildedPlate from cargo onto 100%-hull Paladin (grantNewArmorDelta: false)
            var armorHp = c.Grid.Spec.Hardpoints.First(hp => hp.Kind == HardpointKind.Armor);
            c.Grid.Cargo.Clear();
            Assert.True(c.Grid.TryAddCargo(Catalog.GildedPlate));
            Assert.True(c.Grid.TryEquipFromCargo(0, armorHp.Id));

            // Swap to Jackal -> discarded Paladin drop MUST retain legitimate base hull armor (> 0.35f, capped at 0.45f)
            var jackalDrop = state.SpawnChassisDrop(c.X + 1.0f, c.Z, jackal, isContested: false, isSalvagedWreck: false, armorRatio: 1.0f);
            Assert.True(state.TryInteractDropById(0, jackalDrop.Id));

            var droppedPaladin = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "paladin");
            Assert.True(droppedPaladin.ArmorRatio > 0.35f,
                $"100%-hull Paladin lost legitimate base hull armor after cargo plate equip: dropped ArmorRatio={droppedPaladin.ArmorRatio:F4}");
            Assert.InRange(droppedPaladin.ArmorRatio, 0.44f, 0.46f);
        }

        [Fact]
        public void SwapChassis_HeavyToLightToHeavyAtOneHp_NeverHealsCoreUpward()
        {
            var state = new MatchState(seed: 1211, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            var anvil = Catalog.ChassisById["anvil"];
            var hornet = Catalog.ChassisById["hornet"];

            c.Grid.SwapChassis(anvil, initialArmorRatio: 1.0f);
            c.Grid.ApplyReplicatedCoreHp(1.0f);
            Assert.Equal(1.0f, c.Grid.CoreHp, precision: 4);

            // Swap Anvil (1 HP) -> salvaged Hornet wreck (45% CoreHp) -> discarded Anvil (retains 1 HP, zero free heal)
            var hornetDrop = state.SpawnChassisDrop(c.X + 1.0f, c.Z, hornet, isContested: false, isSalvagedWreck: true, armorRatio: 0f);
            Assert.True(state.TryInteractDropById(0, hornetDrop.Id));
            Assert.Equal("hornet", c.Grid.Spec.Id);
            Assert.InRange(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0.44f, 0.46f);

            var droppedAnvil = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "anvil");
            Assert.True(state.TryInteractDropById(0, droppedAnvil.Id));
            Assert.Equal("anvil", c.Grid.Spec.Id);
            Assert.True(c.Grid.CoreHp > 0f && c.Grid.CoreHp <= 1.001f,
                $"Heavy->Light->Heavy at 1 HP leaked CoreHp upward: got {c.Grid.CoreHp:F5}");
        }

        [Fact]
        public void WireReplication_ZeroArmorSalvagedWreck_ReplicatesExactArmorRatioAndFitsMtu()
        {
            // 1. Verify DropSpawnedEvent & GroundDropDto wire size with ArmorRatioByte fits well within MTU
            var sampleBatch = new SimEventBatchMsg
            {
                Events = new List<ISimEvent>
                {
                    new DropSpawnedEvent
                    {
                        DropId = 9001,
                        X = 123.4f,
                        Z = -56.7f,
                        ChassisId = "paladin",
                        IsContested = false,
                        IsSalvagedWreck = true,
                        ArmorRatioByte = 0
                    }
                }
            };
            byte[] batchBytes = MessagePackSerializer.Serialize(sampleBatch);
            Assert.True(batchBytes.Length <= 1058, $"Expected DropSpawnedEvent batch <= 1058 B MTU, got {batchBytes.Length} B");

            // 2. Full ServerMatchHost -> RemoteArenaSession replication of InitialMatchStateDto + live DropSpawnedEvent
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 43, ArenaMapKind.Desert, autoRestartSec: 0);
            host.Session.State.OrbitalDrop.DeployAllPodsImmediately(host.Session.QueryDropSurface);

            // Park all contenders away from arena center before spawning pre-join wrecks so bots don't pick them up before JoinReq arrives
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                host.Session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            // Spawn a 0% armor wreck & 45% wreck BEFORE join (replicates via InitialMatchStateDto.GroundDrops)
            var preJoinZeroWreck = host.Session.State.SpawnChassisDrop(
                0f, 0f, Catalog.Paladin, isContested: true, isSalvagedWreck: true, armorRatio: 0f);
            var preJoinHalfWreck = host.Session.State.SpawnChassisDrop(
                4f, 0f, Catalog.Mule, isContested: true, isSalvagedWreck: true, armorRatio: 0.45f);

            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "WreckRatioTester");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int t = 0; t < 180 && !client.IsJoined; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                Thread.Sleep(3);
            }
            Assert.True(client.IsJoined, "Client failed to connect to ServerMatchHost.");

            int localId = client.LocalContenderId;
            var hostLocal = host.Session.State.Contenders[localId];
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (i == localId) continue;
                host.Session.SetContenderPose(i, -620f + i * 8f, -620f);
                host.Session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            for (int t = 0; t < 15; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                Thread.Sleep(3);
            }

            // Verify InitialMatchStateDto replicated exact 0% and ~45% ArmorRatio
            var repPreZero = client.ViewState.GroundDrops.FirstOrDefault(d => d.Id == preJoinZeroWreck.Id);
            Assert.NotNull(repPreZero);
            Assert.Equal(0f, repPreZero!.ArmorRatio, precision: 4);
            Assert.True(repPreZero.IsSalvagedWreck);

            var repPreHalf = client.ViewState.GroundDrops.FirstOrDefault(d => d.Id == preJoinHalfWreck.Id);
            Assert.NotNull(repPreHalf);
            Assert.InRange(repPreHalf!.ArmorRatio, 0.44f, 0.46f);

            // Now perform a live swap on host with a 0%-stripped Paladin so live DropSpawnedEvent replicates
            hostLocal.Grid.SwapChassis(Catalog.Paladin, initialArmorRatio: 1.0f);
            for (int y = 0; y < hostLocal.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < hostLocal.Grid.Spec.Width; x++)
                {
                    hostLocal.Grid.Armor[x, y] = 0f;
                }
            }
            var freshDrop = host.Session.State.SpawnChassisDrop(
                hostLocal.X + 1.5f, hostLocal.Z, Catalog.Kestrel, isContested: false, isSalvagedWreck: false, armorRatio: 1.0f);
            Assert.True(host.Session.State.TryInteractDropById(localId, freshDrop.Id));
            var liveDiscardedPaladin = host.Session.State.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "paladin");
            Assert.Equal(0f, liveDiscardedPaladin.ArmorRatio, precision: 4);

            for (int t = 0; t < 40; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                Thread.Sleep(3);
            }

            var repLiveZero = client.ViewState.GroundDrops.FirstOrDefault(d => d.Id == liveDiscardedPaladin.Id);
            Assert.NotNull(repLiveZero);
            Assert.True(repLiveZero!.IsSalvagedWreck);
            Assert.Equal(0f, repLiveZero.ArmorRatio, precision: 4);
        }
    }
}
