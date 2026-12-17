using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Core.Navigation;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut33jVtolEscalationAndDropSpawnsTests
    {
        private readonly ITestOutputHelper _output;

        public Cut33jVtolEscalationAndDropSpawnsTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class IdleBotBrain : IBotBrain
        {
            public string Id => "idle_stub";

            public void Reset(int matchSeed, int contenderId, int brainSeed, ArenaMapKind mapKind) { }

            public BotDecision Decide(in BotObservation obs) =>
                new(0f, 0f, obs.Self.Position.X, obs.Self.Position.Z, false, Brake: true);
        }

        private static bool WaitForJoin(ServerMatchHost host, long nowMs, out long nextMs, params RemoteArenaSession[] clients)
        {
            nextMs = nowMs;
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                nextMs += 16;
                host.StepOnce(nextMs);
                bool allJoined = true;
                for (int i = 0; i < clients.Length; i++)
                {
                    clients[i].BeginRenderFrame(1.0 / 60.0, 1f);
                    if (!clients[i].IsJoined)
                    {
                        allJoined = false;
                    }
                }
                if (allJoined)
                {
                    return true;
                }
                Thread.Sleep(2);
            }
            return false;
        }

        private static void StepBoth(ServerMatchHost host, ref long nowMs, int ticks, params RemoteArenaSession[] clients)
        {
            for (int t = 0; t < ticks; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                for (int i = 0; i < clients.Length; i++)
                {
                    clients[i].SubmitLocalInput(default, isPhysicsTick: true);
                    clients[i].BeginRenderFrame(1.0 / 60.0, 1f);
                }
            }
        }

        [Fact]
        public void Cut33j_StepEscalation_RetiresIdleLowerTierSlotWhenAllAlive_KeepsBodyBudgetCap()
        {
            var ring = new SpectatorRing(seed: 515);
            Assert.Equal(SpectatorRing.DefaultSpectatorCount, ring.Spectators.Count);
            Assert.All(ring.Spectators, s => Assert.True(s.Alive));

            float outX = ring.SafeCenterX + ring.SafeRadius + 200f;
            float outZ = ring.SafeCenterZ;
            var contacts = new[] { new RingContact(0, outX, outZ, Alive: true, Y: 2f) };
            var reqs = new ReinforcementRequest[4];
            const float dt = 1f / 60f;

            // Advance until aggro >= VtolAggro (70f) and observe live-slot upgrade retirements including Condor.
            var emitted = new List<ReinforcementRequest>();
            for (int t = 0; t < 60 * 30; t++)
            {
                ring.UpdateClearance(contacts, dt, static (_, _) => true);
                int count = ring.StepEscalation(dt, contacts, reqs);
                for (int r = 0; r < count; r++)
                {
                    var req = reqs[r];
                    Assert.True(req.RetiresAliveSlot);
                    var retired = ring.Spectators[req.SlotIndex];
                    Assert.False(retired.HasTargetLos);
                    Assert.NotEqual(SpectatorStance.Provoked, retired.Stance);

                    int newId = ring.AllocateNextSpectatorId();
                    var fresh = SpectatorLoadouts.CreateSpectatorState(
                        newId, req.GearTier, req.Chassis, 0f, 35f, ring.Seed, newId - 1000);
                    fresh.Stance = SpectatorStance.Cleared;
                    fresh.TargetContenderId = req.ContenderId;
                    ring.ReplaceSlot(req.SlotIndex, fresh, allowReplaceAlive: req.RetiresAliveSlot);
                    emitted.Add(req);
                }
            }

            Assert.Equal(SpectatorRing.DefaultSpectatorCount, ring.Spectators.Count);
            Assert.Contains(emitted, r => r.Chassis.Id == Catalog.Condor.Id);
            Assert.True(ring.GetContenderClearanceAggro(0) >= RingEscalation.Default.VtolAggro);

            // ReplaceSlot must still throw when allowReplaceAlive is false on a live slot.
            var dummy = SpectatorLoadouts.CreateSpectatorState(9999, 2, Catalog.Condor, 0f, 35f, 1, 999);
            Assert.Throws<InvalidOperationException>(() => ring.ReplaceSlot(0, dummy));

            // Negative/selection guard A: when every slot except slot 17 is Provoked,
            // only slot 17 can be retired; once slot 17 is Provoked too, 0 requests emit.
            var guardedRing = new SpectatorRing(seed: 909);
            for (int i = 0; i < guardedRing.Spectators.Count; i++)
            {
                if (i == 17)
                {
                    guardedRing.Spectators[i].HasTargetLos = false;
                    guardedRing.Spectators[i].Stance = SpectatorStance.Neutral;
                    continue;
                }
                guardedRing.Spectators[i].Stance = SpectatorStance.Provoked;
                guardedRing.Spectators[i].TargetContenderId = 0;
                guardedRing.Spectators[i].HasTargetLos = i % 2 == 0;
            }

            // Build aggro above Tier2/VtolAggro with hasLos=false so slot 17 stays Neutral and !HasTargetLos.
            for (int t = 0; t < 60 * 12; t++)
            {
                guardedRing.UpdateClearance(contacts, dt, static (_, _) => false);
            }
            Assert.True(guardedRing.GetContenderClearanceAggro(0) >= RingEscalation.Default.VtolAggro);

            int pickedCount = 0;
            int pickedSlot = -1;
            for (int t = 0; t < 60 * 6 && pickedCount == 0; t++)
            {
                guardedRing.UpdateClearance(contacts, dt, static (_, _) => false);
                int c = guardedRing.StepEscalation(dt, contacts, reqs);
                if (c > 0)
                {
                    pickedCount = c;
                    pickedSlot = reqs[0].SlotIndex;
                    Assert.True(reqs[0].RetiresAliveSlot);
                    Assert.Equal(Catalog.Condor.Id, reqs[0].Chassis.Id);
                    var fresh17 = SpectatorLoadouts.CreateSpectatorState(
                        guardedRing.AllocateNextSpectatorId(), reqs[0].GearTier, reqs[0].Chassis, 0f, 35f, guardedRing.Seed, 17);
                    fresh17.Stance = SpectatorStance.Provoked;
                    fresh17.HasTargetLos = true;
                    fresh17.TargetContenderId = 0;
                    guardedRing.ReplaceSlot(pickedSlot, fresh17, allowReplaceAlive: true);
                }
            }
            Assert.Equal(1, pickedCount);
            Assert.Equal(17, pickedSlot);

            for (int t = 0; t < 60 * 6; t++)
            {
                guardedRing.UpdateClearance(contacts, dt, static (_, _) => false);
                Assert.Equal(0, guardedRing.StepEscalation(dt, contacts, reqs));
            }

            // Negative/selection guard B: Cleared slots with HasTargetLos == true are never retired even when aggro > 700 (56+ hunters allowed).
            var losRing = new SpectatorRing(seed: 910);
            for (int t = 0; t < 60 * 45; t++)
            {
                losRing.UpdateClearance(contacts, dt, static (_, _) => true);
            }
            Assert.True(RingEscalation.HuntersAllowed(losRing.GetContenderClearanceAggro(0)) >= SpectatorRing.DefaultSpectatorCount);
            for (int i = 0; i < losRing.Spectators.Count; i++)
            {
                losRing.Spectators[i].Stance = SpectatorStance.Cleared;
                losRing.Spectators[i].TargetContenderId = 0;
                losRing.Spectators[i].HasTargetLos = true;
            }
            Assert.Equal(0, losRing.StepEscalation(dt, contacts, reqs));
        }

        [Fact]
        public void Cut33j_VtolCondorSpectator_ZeroStatMultipliers_FliesOverSionBuildings_KillsOccludedOffender()
        {
            using var session = new ArenaSession(
                seed: 2001,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 1,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: true);

            session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
            session.State.Spectators.UpdateSafeRadius(session.State.Time);
            var ring = session.State.Spectators;

            // Find an occluded giant-component outside-ring spot on Sion (offset ~300m) for Contender 0.
            float targetRadius = ring.SafeRadius + 300f;
            float outX = 0f, outZ = 0f;
            bool foundOcc = false;
            for (int step = 0; step < 72; step++)
            {
                float ang = 0.35f + step * (MathF.Tau / 72f);
                float cx = ring.SafeCenterX + MathF.Cos(ang) * targetRadius;
                float cz = ring.SafeCenterZ + MathF.Sin(ang) * targetRadius;
                if (!GroundTraversal.IsOpen(session.State, cx, cz) ||
                    !session.State.Nav.IsInGiantComponent(session.State.Nav.WorldToCellIndex(cx, cz), Catalog.Anvil.Mobility))
                {
                    continue;
                }
                float cy = session.State.Terrain.SampleHeight(cx, cz) + Catalog.Anvil.Height * 0.72f;
                bool anyLos = false;
                for (int s = 0; s < ring.Spectators.Count; s++)
                {
                    var sp = ring.Spectators[s];
                    float sy = sp.Y + sp.Grid.Spec.Height * 0.72f;
                    if (session.HasLineOfSight(sp.X, sy, sp.Z, cx, cy, cz))
                    {
                        anyLos = true;
                        break;
                    }
                }
                if (!anyLos)
                {
                    outX = cx;
                    outZ = cz;
                    foundOcc = true;
                    break;
                }
            }
            Assert.True(foundOcc, "Expected an occluded outside-ring position on Sion seed 2001.");

            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new IdleBotBrain());
                session.State.Contenders[i].RespawnsRemaining = 0;
                if (i == 0)
                {
                    session.SetContenderPose(0, outX, outZ, 0f);
                }
                else
                {
                    session.SetContenderPose(i, ring.SafeCenterX, ring.SafeCenterZ, 0f);
                }
            }

            bool condorSpawned = false;
            bool condorAirborneAboveRoofOrGround = false;
            bool parityVerified = false;
            var events = new List<ISimEvent>(32);

            for (int tick = 0; tick < 90 * 60 && session.State.Contenders[0].Alive; tick++)
            {
                events.Clear();
                session.Step();
                session.DrainStepEvents(events);

                for (int e = 0; e < events.Count; e++)
                {
                    if (events[e] is SpectatorReinforcedEvent sre &&
                        sre.ChassisId == Catalog.Condor.Id)
                    {
                        condorSpawned = true;
                        var spec = ring.Spectators[sre.SlotIndex];
                        Assert.Equal(Catalog.Condor.Id, spec.Grid.Spec.Id);
                        Assert.True(float.IsFinite(spec.TargetHoverAltY));
                        float baseGround = session.State.Terrain.SampleHeight(spec.X, spec.Z);
                        if (session.State.SionCity is not null &&
                            session.State.SionCity.TryGetActiveRoofAt(spec.X, spec.Z, MathF.Max(Catalog.Condor.HalfWidth, Catalog.Condor.HalfLength) + 2f, out _, out float roofY))
                        {
                            baseGround = MathF.Max(baseGround, roofY);
                        }
                        Assert.True(spec.TargetHoverAltY >= baseGround + BotNavigationController.VtolMinSafeAgl - 0.1f);
                        Assert.True(spec.Y > baseGround + Catalog.Condor.HalfHeight);

                        if (!parityVerified)
                        {
                            // Exact ChassisGrid stat parity, zero stat multipliers, real Tier-2/3 weapons.
                            var refGrid = new ChassisGrid(Catalog.Condor);
                            foreach (var m in spec.Grid.Mounted)
                            {
                                Assert.True(refGrid.TryMount(m.Spec, m.HardpointId));
                            }
                            Assert.Equal(refGrid.MaxCoreHp, spec.Grid.MaxCoreHp, precision: 4);
                            var coldCondor = SpectatorLoadouts.CreateSpectatorState(9999, 2, Catalog.Condor, 0f, 35f, 2001, 1);
                            var coldRef = new ChassisGrid(Catalog.Condor);
                            foreach (var m in coldCondor.Grid.Mounted)
                            {
                                Assert.True(coldRef.TryMount(m.Spec, m.HardpointId));
                            }
                            Assert.Equal(coldRef.ComputeEngineSpeedFactor(), coldCondor.Grid.ComputeEngineSpeedFactor(), precision: 6);
                            for (int y = 0; y < Catalog.Condor.Height; y++)
                            {
                                for (int x = 0; x < Catalog.Condor.Width; x++)
                                {
                                    Assert.Equal(refGrid.MaxArmor[x, y], spec.Grid.MaxArmor[x, y], precision: 4);
                                }
                            }
                            Assert.Contains(spec.Grid.Mounted, m =>
                                m.Spec.Kind == HardpointKind.Weapon &&
                                ProceduralWeaponGenerator.TryParseId(m.Spec.Id, out var key) &&
                                key.Tier >= 2);
                            parityVerified = true;
                        }
                    }
                }

                for (int s = 0; s < ring.Spectators.Count; s++)
                {
                    var sp = ring.Spectators[s];
                    if (!sp.Alive || !sp.Grid.Spec.IsVtol)
                    {
                        continue;
                    }
                    float terrainY = session.State.Terrain.SampleHeight(sp.X, sp.Z);
                    if (session.State.SionCity is not null &&
                        session.State.SionCity.TryGetActiveRoofAt(sp.X, sp.Z, 2f, out _, out float roofY) &&
                        sp.Y - sp.Grid.Spec.HalfHeight >= roofY + BotNavigationController.VtolMinSafeAgl - 0.5f)
                    {
                        condorAirborneAboveRoofOrGround = true;
                    }
                    else if (sp.Y - sp.Grid.Spec.HalfHeight >= terrainY + 18f)
                    {
                        condorAirborneAboveRoofOrGround = true;
                    }
                }
            }

            _output.WriteLine($"Sion 2001 occluded offender: alive={session.State.Contenders[0].Alive}, t={session.State.Time:F2}s, condorSpawned={condorSpawned}, aboveRoofOrHigh={condorAirborneAboveRoofOrGround}");
            Assert.True(condorSpawned, "Expected Condor VTOL spectator reinforcement on Sion occluded offender.");
            Assert.True(parityVerified);
            Assert.True(condorAirborneAboveRoofOrGround, "Expected Condor VTOL to climb cleanly to high AGL / over roofs.");
            Assert.False(session.State.Contenders[0].Alive, "Occluded Sion outside-ring offender must be eliminated within 90s.");
        }

        [Fact]
        public void Cut33j_VtolReinforcement_ReplicatesCleanlyToRemoteClient()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 303, ArenaMapKind.Desert, autoRestartSec: 0);
            host.Session.State.OrbitalDrop.DeployAllPodsImmediately(host.Session.QueryDropSurface);
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                host.Session.SetBotBrain(i, new IdleBotBrain());
            }

            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
            using var clientA = new RemoteArenaSession(ep, host.LocalPeerId, "VtolObserver");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(WaitForJoin(host, nowMs, out nowMs, clientA), "ClientA failed to join.");

            int localA = clientA.LocalContenderId;
            var ring = host.Session.State.Spectators;
            Assert.All(ring.Spectators, s => Assert.True(s.Alive));

            // Keep cA outside ring on +X (within PVS of reinforcements) with heavy hull & topped-up HP until an alive slot retires into Condor.
            var cA = host.Session.State.Contenders[localA];
            cA.Grid.SwapChassis(Catalog.Anvil);
            foreach (var hp in cA.Grid.Spec.Hardpoints)
            {
                if (hp.Kind == HardpointKind.Engine) cA.Grid.TryMount(Catalog.NobleCore, hp.Id);
                else if (hp.Kind == HardpointKind.Armor) cA.Grid.TryMount(Catalog.GildedPlate, hp.Id);
            }
            float outX = ring.SafeCenterX + ring.SafeRadius + 165f;
            float outZ = ring.SafeCenterZ;
            host.Session.SetContenderPose(localA, outX, outZ, MathF.PI);
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (i == localA) continue;
                host.Session.SetContenderPose(i, ring.SafeCenterX, ring.SafeCenterZ, 0f);
            }

            var clientAEvents = new List<ISimEvent>(32);
            SpectatorReinforcedEvent? condorSre = null;
            int allSreCount = 0;

            for (int t = 0; t < 60 * 25 && condorSre is null; t++)
            {
                Assert.True(cA.Alive, $"cA died at t={t} before Condor reinforcement (aggro={ring.GetContenderClearanceAggro(localA):F1})");
                host.Session.SetContenderPose(localA, outX, outZ, MathF.PI);
                cA.Grid.ApplyReplicatedRepair(cA.Grid.MaxCoreHp, ReadOnlySpan<byte>.Empty);

                StepBoth(host, ref nowMs, 1, clientA);
                if ((t & 7) == 7) Thread.Sleep(1);
                clientA.DrainSimEvents(clientAEvents);
                foreach (var sre in clientAEvents.OfType<SpectatorReinforcedEvent>())
                {
                    allSreCount++;
                    if (sre.ChassisId == Catalog.Condor.Id)
                    {
                        condorSre = sre;
                        break;
                    }
                }
                clientAEvents.Clear();
            }

            int serverCondors = ring.Spectators.Count(s => s.Alive && s.Grid.Spec.Id == Catalog.Condor.Id);
            Assert.True(
                condorSre is not null,
                $"Condor SRE not received on clientA: phase={host.Session.State.Phase}, cA.Alive={cA.Alive}, grounded={cA.IsGroundedActive}, aggro={ring.GetContenderClearanceAggro(localA):F1}, serverCondors={serverCondors}, allSreCount={allSreCount}");
            Assert.True(condorSre!.InPvs, "Expected Condor reinforcement to be in clientA PVS.");
            StepBoth(host, ref nowMs, 6, clientA);

            int slot = condorSre.SlotIndex;
            var serverCondor = ring.Spectators[slot];
            var clientCondor = clientA.ViewState.Spectators.Spectators[slot];

            Assert.Equal(Catalog.Condor.Id, serverCondor.Grid.Spec.Id);
            Assert.Equal(serverCondor.Id, clientCondor.Id);
            Assert.Equal(Catalog.Condor.Id, clientCondor.Grid.Spec.Id);
            Assert.Equal(serverCondor.Grid.Mounted.Count, clientCondor.Grid.Mounted.Count);
            Assert.Contains(clientCondor.Grid.Mounted, m => m.Spec.Kind == HardpointKind.Weapon);
            float groundY = host.Session.State.Terrain.SampleHeight(serverCondor.X, serverCondor.Z);
            Assert.True(clientCondor.Y > groundY + Catalog.Condor.HalfHeight + 2f,
                $"Expected airborne Y on client, got {clientCondor.Y:F2} (ground={groundY:F2})");
            Assert.True(float.IsFinite(clientCondor.TargetHoverAltY) && clientCondor.TargetHoverAltY >= groundY + BotNavigationController.VtolMinSafeAgl - 0.5f,
                $"Expected valid TargetHoverAltY on client, got {clientCondor.TargetHoverAltY:F2}");

            // Late-joiner receives InitialMatchStateDto with Condor chassis/weapons/airborne pose intact.
            using var lateJoiner = new RemoteArenaSession(ep, host.LocalPeerId, "VtolLateJoiner");
            Assert.True(WaitForJoin(host, nowMs, out nowMs, clientA, lateJoiner), "Late-joiner failed to join.");
            var lateCondor = lateJoiner.ViewState.Spectators.Spectators[slot];
            Assert.Equal(serverCondor.Id, lateCondor.Id);
            Assert.Equal(Catalog.Condor.Id, lateCondor.Grid.Spec.Id);
            Assert.Equal(serverCondor.Grid.Mounted.Count, lateCondor.Grid.Mounted.Count);
            if (lateCondor.Y > 0f)
            {
                Assert.True(float.IsFinite(lateCondor.TargetHoverAltY) && lateCondor.TargetHoverAltY >= groundY + BotNavigationController.VtolMinSafeAgl - 1.5f);
            }
        }

        [Theory]
        [InlineData(6257)]
        [InlineData(2111)]
        [InlineData(2103)]
        public void Cut33j_FindClearSionPoint_RequiresIsOpenAndGiantComponent_OnSionSeeds(int seed)
        {
            var state = new MatchState(
                seed: seed,
                mapKind: ArenaMapKind.Sion,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 1,
                enableCameraDrones: false);

            // All initial contenders must spawn on GroundTraversal.IsOpen & Wheeled giant component.
            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                Assert.True(GroundTraversal.IsOpen(state, c.X, c.Z),
                    $"Seed {seed}: Contender {i} ({c.X:F1},{c.Z:F1}) not GroundTraversal.IsOpen.");
                Assert.True(
                    state.Nav.IsInGiantComponent(state.Nav.WorldToCellIndex(c.X, c.Z), MobilityKind.Wheeled),
                    $"Seed {seed}: Contender {i} ({c.X:F1},{c.Z:F1}) not in Wheeled giant component.");
            }

            // Probe FindClearDropPoint directly on both giant and non-giant/blocked Sion coordinates.
            int nonGiantProbes = 0;
            for (int cell = 0; cell < state.Nav.CellCount && nonGiantProbes < 25; cell += 97)
            {
                if (state.Nav.IsInGiantComponent(cell, MobilityKind.Wheeled))
                {
                    continue;
                }
                nonGiantProbes++;
                state.Nav.CellToWorld(cell, out float px, out float pz);
                var (rx, rz) = state.FindClearDropPoint(px, pz, pad: 3.5f);
                Assert.True(GroundTraversal.IsOpen(state, rx, rz),
                    $"Seed {seed}: FindClearDropPoint({px:F1},{pz:F1}) -> ({rx:F1},{rz:F1}) not IsOpen.");
                Assert.True(
                    state.Nav.IsInGiantComponent(state.Nav.WorldToCellIndex(rx, rz), MobilityKind.Wheeled),
                    $"Seed {seed}: FindClearDropPoint({px:F1},{pz:F1}) -> ({rx:F1},{rz:F1}) not in Wheeled giant component.");
            }
            Assert.True(nonGiantProbes > 0, $"Expected non-giant cells to exist on Sion seed {seed} for probe.");
        }

        [Fact]
        public void Cut33j_VtolCondor_LateralApproachToTallSionBuildings_ZeroRoofCushionCatapult()
        {
            // Part A: Contender Condor flying laterally at 18m AGL toward sion_0040 (roof ~30.7m)
            using (var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 1,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: false))
            {
                var b40 = session.State.SionMap!.Buildings.First(b => b.Id == "sion_0040");
                Assert.True(b40.RoofY >= 28f, $"Expected tall sion_0040 roof, got {b40.RoofY:F2}m");

                var c0 = session.State.Contenders[0];
                c0.Grid.SwapChassis(Catalog.Condor);
                foreach (var hp in c0.Grid.Spec.Hardpoints)
                {
                    if (hp.Kind == HardpointKind.Engine) c0.Grid.TryMount(Catalog.NobleCore, hp.Id);
                    else if (hp.Kind == HardpointKind.Radiator) c0.Grid.TryMount(Catalog.GoldRadiator, hp.Id);
                    else if (hp.Kind == HardpointKind.Armor) c0.Grid.TryMount(Catalog.GildedPlate, hp.Id);
                }

                float startX = b40.CenterX;
                float startZ = b40.CenterZ - b40.HalfZ - 24f;
                float startTerrainY = session.State.Terrain.SampleHeight(startX, startZ);
                float wallApproachAgl = MathF.Max(4f, 18f - startTerrainY);
                session.SetContenderPose(0, startX, startZ, yaw: 0f, vtolHoverAgl: wallApproachAgl);
                float startY = c0.Y;

                float maxVelY = float.NegativeInfinity;
                float maxY = float.NegativeInfinity;

                for (int t = 0; t < 360; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1f,
                        Steer: 0f,
                        AimWorldX: b40.CenterX,
                        AimWorldZ: b40.CenterZ + 60f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false,
                        VerticalThrottle: 0f));
                    session.Step();

                    if (c0.VelY > maxVelY) maxVelY = c0.VelY;
                    if (c0.Y > maxY) maxY = c0.Y;
                    Assert.True(c0.VelY <= 18f, $"Contender Condor VelY spiked at t={t}: VelY={c0.VelY:F2} m/s (Y={c0.Y:F2}m)");
                    Assert.True(c0.Y <= startY + 2.0f && c0.Y < b40.RoofY,
                        $"Contender Condor exhibited roof-cushion lift at t={t}: Y={c0.Y:F2}m (startY={startY:F2}m, roofY={b40.RoofY:F2}m)");
                }

                _output.WriteLine($"Contender Condor vs sion_0040 (roof={b40.RoofY:F1}m): finalZ={c0.Z:F1}m (start={startZ:F1}m, southWall={b40.CenterZ - b40.HalfZ:F1}m), maxVelY={maxVelY:F2} m/s, maxY={maxY:F2}m");
                Assert.True(c0.Z > startZ + 10f && c0.Z <= b40.CenterZ - b40.HalfZ + 2.0f,
                    $"Expected contender Condor to stop cleanly at sion_0040 wall with zero roof-cushion lift, got Z={c0.Z:F1} (southWall={b40.CenterZ - b40.HalfZ:F1})");
            }

            // Part B: Escalated Spectator Condor flying laterally at 20m AGL toward sion_1181 (roof ~46.3m)
            using (var session = new ArenaSession(
                seed: 2001,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 1,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: true))
            {
                session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
                session.State.Spectators.UpdateSafeRadius(session.State.Time);
                var ring = session.State.Spectators;

                var b1181 = session.State.SionMap!.Buildings.First(b => b.Id == "sion_1181");
                Assert.True(b1181.RoofY >= 40f, $"Expected tall sion_1181 roof, got {b1181.RoofY:F2}m");

                float targetX = b1181.CenterX;
                float targetZ = b1181.CenterZ + b1181.HalfZ + 28f;
                for (int i = 0; i < session.State.Contenders.Count; i++)
                {
                    session.SetBotBrain(i, new IdleBotBrain());
                    session.State.Contenders[i].RespawnsRemaining = 0;
                    if (i == 0)
                    {
                        session.SetContenderPose(0, targetX, targetZ, MathF.PI);
                    }
                    else
                    {
                        session.SetContenderPose(i, ring.SafeCenterX, ring.SafeCenterZ, 0f);
                    }
                }

                var c0 = session.State.Contenders[0];
                SpectatorState? condorSpec = null;
                var events = new List<ISimEvent>(32);
                for (int t = 0; t < 60 * 25 && condorSpec is null; t++)
                {
                    c0.Grid.ApplyReplicatedRepair(c0.Grid.MaxCoreHp, ReadOnlySpan<byte>.Empty);
                    events.Clear();
                    session.Step();
                    session.DrainStepEvents(events);
                    var sre = events.OfType<SpectatorReinforcedEvent>().FirstOrDefault(e => e.ChassisId == Catalog.Condor.Id);
                    if (sre is not null)
                    {
                        condorSpec = ring.Spectators[sre.SlotIndex];
                    }
                }
                Assert.NotNull(condorSpec);

                // Reposition the escalated Condor spectator south of sion_1181 at 20m AGL so its AI flies directly at the 46.3m building.
                float specStartX = b1181.CenterX;
                float specStartZ = b1181.CenterZ - b1181.HalfZ - 26f;
                float terrY = session.State.Terrain.SampleHeight(specStartX, specStartZ);
                condorSpec!.TargetHoverAltY = terrY + 20f;
                session.SetSpectatorPose(condorSpec.Id, specStartX, specStartZ, yaw: 0f);
                condorSpec.Stance = SpectatorStance.Cleared;
                condorSpec.TargetContenderId = 0;
                condorSpec.HasTargetLos = false;
                condorSpec.LastKnownTargetX = targetX;
                condorSpec.LastKnownTargetY = c0.Y;
                condorSpec.LastKnownTargetZ = targetZ;
                condorSpec.TimeSinceLastSeen = 0f;

                float maxVelY = float.NegativeInfinity;
                float maxY = float.NegativeInfinity;
                float maxCeiling = b1181.RoofY + Catalog.Condor.HoverMaxAltitudeM + 10f;

                for (int t = 0; t < 420; t++)
                {
                    c0.Grid.ApplyReplicatedRepair(c0.Grid.MaxCoreHp, ReadOnlySpan<byte>.Empty);
                    session.Step();

                    if (condorSpec.VelY > maxVelY) maxVelY = condorSpec.VelY;
                    if (condorSpec.Y > maxY) maxY = condorSpec.Y;
                    Assert.True(condorSpec.VelY <= 18f, $"Spectator Condor VelY spiked at t={t}: VelY={condorSpec.VelY:F2} m/s (Y={condorSpec.Y:F2}m)");
                    Assert.True(condorSpec.Y <= maxCeiling, $"Spectator Condor catapulted at t={t}: Y={condorSpec.Y:F2}m > {maxCeiling:F2}m");
                }

                _output.WriteLine($"Spectator Condor vs sion_1181 (roof={b1181.RoofY:F1}m): finalZ={condorSpec.Z:F1}m (start={specStartZ:F1}m), maxVelY={maxVelY:F2} m/s, maxY={maxY:F2}m");
                Assert.True(condorSpec.Z > specStartZ + 15f, $"Expected spectator Condor to advance toward/over sion_1181, stayed at Z={condorSpec.Z:F1} (start={specStartZ:F1})");
            }
        }
    }
}
