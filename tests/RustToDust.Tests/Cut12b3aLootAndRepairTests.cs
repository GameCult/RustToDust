using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.ArenaBots;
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

            Assert.Equal(34, state.GroundDrops.Count);
            Assert.All(state.GroundDrops, d => Assert.True(d.HasPayload));
            Assert.All(state.GroundDrops, d => Assert.False(d.IsContested));

            var chassisIds = state.GroundDrops
                .Where(d => d.Chassis is not null)
                .Select(d => d.Chassis!.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Equal(6, state.GroundDrops.Count(d => d.Chassis is not null));
            foreach (string lightMed in Wave0LightMediumChassisIds)
            {
                Assert.Contains(lightMed, chassisIds);
            }
            foreach (string heavy in HeavyAndAssaultChassisIds)
            {
                Assert.DoesNotContain(heavy, chassisIds);
            }

            var modules = state.GroundDrops.Where(d => d.Module is not null).Select(d => d.Module!).ToList();
            Assert.Equal(20, modules.Count);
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

            Assert.Equal(8, state.GroundDrops.Count(d => d.RepairKind == FieldRepairKind.SlowPatch));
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

            // Spawn salvaged wreck next to contender and swap into it
            var wreckDrop = state.SpawnChassisDrop(c.X + 1.0f, c.Z, Catalog.Mule, isContested: false, isSalvagedWreck: true);
            Assert.True(state.TryInteractDropById(c.Id, wreckDrop.Id));

            float postRatio = c.Grid.CoreHp / c.Grid.MaxCoreHp;
            Assert.InRange(postRatio, 0.29f, 0.31f); // NO 0.75f free heal floor!
            Assert.InRange(c.Grid.TotalArmorRatio(), 0.44f, 0.46f); // exact 45% salvaged armor!

            // Old discarded hull must also be flagged IsSalvagedWreck = true
            var discardedOld = state.GroundDrops[^1];
            Assert.NotNull(discardedOld.Chassis);
            Assert.True(discardedOld.IsSalvagedWreck);

            // Fresh Orbital Wave chassis drop starts at 100% armor while still preserving exact CoreHp ratio
            var freshPodDrop = state.SpawnChassisDrop(c.X + 1.0f, c.Z, Catalog.Paladin, isContested: true, isSalvagedWreck: false);
            Assert.True(state.TryInteractDropById(c.Id, freshPodDrop.Id));

            float afterFreshRatio = c.Grid.CoreHp / c.Grid.MaxCoreHp;
            Assert.InRange(afterFreshRatio, 0.29f, 0.31f);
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

            // 1. Full-HP pickup guard must reject both SlowPatch and InstantCoreKit without consuming them
            var patchDrop = state.SpawnRepairDrop(p.X + 1.0f, p.Z, FieldRepairKind.SlowPatch);
            var nanoDrop = state.SpawnRepairDrop(p.X - 1.0f, p.Z, FieldRepairKind.InstantCoreKit);
            Assert.False(state.TryInteractDropById(p.Id, patchDrop.Id));
            Assert.False(state.TryInteractDropById(p.Id, nanoDrop.Id));
            Assert.False(patchDrop.PickedUp);
            Assert.False(nanoDrop.PickedUp);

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

            // Pick up SlowPatch: applies +30% Core / +40% Armor over 10s
            Assert.True(state.TryInteractDropById(p.Id, patchDrop.Id));
            Assert.True(patchDrop.PickedUp);
            Assert.InRange(p.ActiveHoTRemainingSec, 9.9f, 10.1f);

            // Step 10 seconds (600 ticks @ 60Hz)
            for (int t = 0; t < 600; t++)
            {
                state.StepFieldRepairs(ArenaSession.FixedDt);
            }
            Assert.Equal(0f, p.ActiveHoTRemainingSec);
            Assert.InRange(p.Grid.CoreHp / p.Grid.MaxCoreHp, 0.49f, 0.51f); // 0.20 + 0.30 = 0.50
            Assert.InRange(p.Grid.TotalArmorRatio(), 0.49f, 0.51f); // 0.10 + 0.40 = 0.50

            // 3. Pick up InstantCoreKit: immediate +45% Core / +60% Armor (clamped to 1.0) & -25C cooling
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

            Assert.True(state.TryInteractDropById(p.Id, nanoDrop.Id));
            Assert.True(nanoDrop.PickedUp);
            Assert.InRange(p.Grid.CoreHp / p.Grid.MaxCoreHp, 0.74f, 0.76f); // 0.30 + 0.45 = 0.75
            Assert.InRange(p.Grid.TotalArmorRatio(), 0.79f, 0.81f); // 0.20 + 0.60 = 0.80
            for (int y = 0; y < p.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < p.Grid.Spec.Width; x++)
                {
                    if (!p.Grid.Spec.IsActive(x, y)) continue;
                    Assert.InRange(p.Grid.Temperature[x, y], 94.9f, 95.1f); // 120 - 25 = 95C
                }
            }
            Assert.Equal(2, p.RepairPickups);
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
                    for (int t = 0; t < 240 && !kit.PickedUp; t++)
                    {
                        session.Step();
                    }

                    Assert.True(kit.PickedUp, $"Brain '{brain.Id}' failed to seek and pick up InstantCoreKit when damaged at 22m.");
                    Assert.True(bot.Grid.CoreHp / bot.Grid.MaxCoreHp > 0.75f,
                        $"Brain '{brain.Id}' CoreHp should have jumped after picking up InstantCoreKit.");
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
            Assert.Equal((ushort)5, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-10a", JoinReqMsg.CurrentClientVersion);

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
            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), "RepairTester");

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

            // Park rival bots far away so nobody kills our test player
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (i == localId) continue;
                host.Session.SetContenderPose(i, -620f + i * 8f, -620f);
                host.Session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            // Spawn a far contested InstantCoreKit (beyond PVS!) and a nearby SlowPatch
            var farContested = host.Session.State.SpawnRepairDrop(
                hostLocal.X + 460f,
                hostLocal.Z,
                FieldRepairKind.InstantCoreKit,
                isContested: true);
            var nearPatch = host.Session.State.SpawnRepairDrop(
                hostLocal.X + 1.5f,
                hostLocal.Z,
                FieldRepairKind.SlowPatch,
                isContested: false);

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
    }
}
