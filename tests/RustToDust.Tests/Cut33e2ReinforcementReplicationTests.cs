using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using MessagePack;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Core.Navigation;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut33e2ReinforcementReplicationTests
    {
        private static readonly MessagePackSerializerOptions WireOpts = MessagePackSerializerOptions.Standard;

        private static bool WaitForJoin(ServerMatchHost host, long nowMs, out long nextMs, params RemoteArenaSession[] clients)
        {
            nextMs = nowMs;
            var deadline = DateTime.UtcNow.AddSeconds(5);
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
                    clients[i].BeginRenderFrame(1.0 / 60.0, 1f);
                }
                Thread.Sleep(1);
            }
        }

        private static (float X, float Z) FindPassableAtRadius(
            MatchState state,
            float cx,
            float cz,
            float radius,
            float baseAngle,
            MobilityKind mobility)
        {
            for (int step = 0; step < 36; step++)
            {
                int dir = (step & 1) == 0 ? 1 : -1;
                float ang = baseAngle + dir * (step / 2) * (MathF.Tau / 36f);
                float px = cx + MathF.Cos(ang) * radius;
                float pz = cz + MathF.Sin(ang) * radius;
                if (GroundTraversal.IsOpen(state, px, pz))
                {
                    return (px, pz);
                }
            }
            return (cx + MathF.Cos(baseAngle) * radius, cz + MathF.Sin(baseAngle) * radius);
        }

        private static void AssertSpectatorLoadoutMatches(SpectatorState server, SpectatorState client, string context)
        {
            Assert.Equal(server.Id, client.Id);
            Assert.Equal(server.Tier, client.Tier);
            Assert.Equal(server.Grid.Spec.Id, client.Grid.Spec.Id);
            Assert.Equal(server.Grid.MaxCoreHp, client.Grid.MaxCoreHp, precision: 3);
            Assert.Equal(server.Grid.Mounted.Count, client.Grid.Mounted.Count);

            for (int i = 0; i < server.Grid.Mounted.Count; i++)
            {
                var sm = server.Grid.Mounted[i];
                var cm = client.Grid.Mounted[i];
                Assert.True(
                    string.Equals(sm.Spec.Id, cm.Spec.Id, StringComparison.OrdinalIgnoreCase),
                    $"{context}: mounted[{i}] module mismatch server={sm.Spec.Id} client={cm.Spec.Id}");
                Assert.Equal(sm.HardpointId, cm.HardpointId);
                Assert.Equal(sm.FireGroupMask, cm.FireGroupMask);
            }
        }

        [Fact]
        public void Cut33e2_ProtocolVersionIs10Rtd14a_RoundTripsNewFields()
        {
            Assert.Equal((ushort)10, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-14a", JoinReqMsg.CurrentClientVersion);

            var procKey = new ProceduralWeaponKey(0xCAFEBABE12345678UL, 1, (byte)WeaponArchetypeKind.FlakBurstCannon, 2, 0);
            string procId = procKey.ToString();

            var sre = new SpectatorReinforcedEvent
            {
                SpectatorId = 1072,
                SlotIndex = 7,
                Tier = (byte)SpectatorTier.Exemplar,
                ChassisId = Catalog.Bastion.Id,
                ModuleIds = new[] { procId, Catalog.NobleCore.Id },
                Mounted = new List<MountedSlotDto>
                {
                    new() { ModuleId = procId, HardpointId = "hp.weapon.turret", FireGroupMask = 3 },
                    new() { ModuleId = Catalog.NobleCore.Id, HardpointId = "hp.engine.rear", FireGroupMask = 0 }
                },
                X = 123.5f,
                Y = 4.25f,
                Z = -456.75f,
                Yaw = 1.15f,
                VelX = 2.5f,
                VelY = -0.1f,
                VelZ = -3.75f,
                Stance = (byte)SpectatorStance.Cleared,
                TargetContenderId = 2,
                InPvs = false
            };

            byte[] sreBytes = MessagePackSerializer.Serialize<ISimEvent>(sre, WireOpts);
            var sreRt = Assert.IsType<SpectatorReinforcedEvent>(MessagePackSerializer.Deserialize<ISimEvent>(sreBytes, WireOpts));
            Assert.Equal(1072, sreRt.SpectatorId);
            Assert.Equal(7, sreRt.SlotIndex);
            Assert.Equal((byte)SpectatorTier.Exemplar, sreRt.Tier);
            Assert.Equal(Catalog.Bastion.Id, sreRt.ChassisId);
            Assert.Equal(2, sreRt.Mounted.Count);
            Assert.Equal(procId, sreRt.Mounted[0].ModuleId);
            Assert.Equal("hp.weapon.turret", sreRt.Mounted[0].HardpointId);
            Assert.Equal((byte)3, sreRt.Mounted[0].FireGroupMask);
            Assert.Equal(2.5f, sreRt.VelX, precision: 4);
            Assert.Equal(-0.1f, sreRt.VelY, precision: 4);
            Assert.Equal(-3.75f, sreRt.VelZ, precision: 4);
            Assert.Equal((byte)SpectatorStance.Cleared, sreRt.Stance);
            Assert.Equal(2, sreRt.TargetContenderId);
            Assert.False(sreRt.InPvs);

            var initDto = new SpectatorInitialDto
            {
                Id = 1088,
                SlotIndex = 11,
                InPvs = false,
                Tier = (byte)SpectatorTier.Patron,
                Stance = (byte)SpectatorStance.Cleared,
                X = 0f,
                Y = 0f,
                Z = 0f,
                Yaw = 0f,
                ChassisId = Catalog.Breaker.Id,
                CoreHp = 180f,
                MaxCoreHp = 180f,
                ArmorBytes = new byte[] { 255, 255 },
                Mounted = new List<MountedSlotDto>
                {
                    new() { ModuleId = procId, HardpointId = "hp.weapon.roof", FireGroupMask = 5 }
                }
            };

            byte[] dtoBytes = MessagePackSerializer.Serialize(initDto, WireOpts);
            var dtoRt = MessagePackSerializer.Deserialize<SpectatorInitialDto>(dtoBytes, WireOpts);
            Assert.Equal(1088, dtoRt.Id);
            Assert.Equal(11, dtoRt.SlotIndex);
            Assert.False(dtoRt.InPvs);
            Assert.Equal((byte)5, dtoRt.Mounted[0].FireGroupMask);

            var ring = new SpectatorRing(seed: 1337);
            Assert.Equal(0, ring.ResolveSlotIndex(0));
            Assert.Equal(55, ring.ResolveSlotIndex(55));
            Assert.Equal(0, ring.ResolveSlotIndex(1000));
            Assert.Equal(15, ring.ResolveSlotIndex(1015));
            Assert.Equal(-1, ring.ResolveSlotIndex(-1));
            Assert.Equal(-1, ring.ResolveSlotIndex(999));

            int oldId = ring.Spectators[3].Id;
            var replaced = SpectatorLoadouts.CreateSpectatorState(
                id: 1099,
                gearTier: 2,
                chassis: Catalog.Bastion,
                angle: 0f,
                ringOffset: 30f,
                matchSeed: 99,
                serial: 99);
            ring.ApplyReplicatedSlotReplacement(3, replaced);
            Assert.Equal(3, ring.ResolveSlotIndex(1099));
            Assert.Equal(-1, ring.ResolveSlotIndex(oldId));

            // Consecutive replacements on slot 0 must keep resolving latest ID and rejecting every retired ID
            int slot0InitialId = ring.Spectators[0].Id;
            int[] consecutiveIds = { 1056, 1072, 1098, 1115, 1136 };
            var retiredIds = new List<int> { slot0InitialId };
            for (int r = 0; r < consecutiveIds.Length; r++)
            {
                int nextId = consecutiveIds[r];
                var nextSpec = SpectatorLoadouts.CreateSpectatorState(
                    id: nextId,
                    gearTier: 3,
                    chassis: Catalog.Anvil,
                    angle: 0f,
                    ringOffset: 30f,
                    matchSeed: 100 + r,
                    serial: 56 + r);
                ring.ApplyReplicatedSlotReplacement(0, nextSpec);
                Assert.Equal(0, ring.ResolveSlotIndex(nextId));
                for (int prev = 0; prev < retiredIds.Count; prev++)
                {
                    Assert.Equal(-1, ring.ResolveSlotIndex(retiredIds[prev]));
                }
                retiredIds.Add(nextId);
            }
            Assert.Equal(-1, ring.ResolveSlotIndex(ring.Spectators.Count));
            Assert.Equal(-1, ring.ResolveSlotIndex(999));
            Assert.Equal(-1, ring.ResolveSlotIndex(int.MinValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => ring.ApplyReplicatedSlotReplacement(-1, replaced));
            Assert.Throws<ArgumentOutOfRangeException>(() => ring.ApplyReplicatedSlotReplacement(ring.Spectators.Count, replaced));
        }

        [Fact]
        public void Cut33e2_LiveReinforcement_ReplicatesIdTierChassisWeaponsAndPose()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 101, ArenaMapKind.Desert, autoRestartSec: 0);
            host.Session.State.OrbitalDrop.DeployAllPodsImmediately(host.Session.QueryDropSurface);
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                host.Session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
            using var clientA = new RemoteArenaSession(ep, host.LocalPeerId, "ReinforceObserverInPvs");
            using var clientB = new RemoteArenaSession(ep, host.LocalPeerId, "ReinforceObserverOutOfPvs");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(WaitForJoin(host, nowMs, out nowMs, clientA, clientB), "Both peers failed to join.");

            int localA = clientA.LocalContenderId;
            int localB = clientB.LocalContenderId;
            var ring = host.Session.State.Spectators;

            // Place clientA outside the ring on +X so it builds high ClearanceAggro (>= Tier 2 procedural gear)
            // while remaining within ~90m clear LOS of the +X ring perimeter spawn; place clientB on the far opposite side (-X)
            // with OvercastFog sensor limit so clientB is strictly out of PVS of +X reinforcements while clientA stays in PVS.
            host.ApplyAuthoritativeWeather(WeatherPresets.OvercastFog, emitEvent: false);
            var cA = host.Session.State.Contenders[localA];
            var cB = host.Session.State.Contenders[localB];
            (float ax, float az) = FindPassableAtRadius(host.Session.State, ring.SafeCenterX, ring.SafeCenterZ, ring.SafeRadius + 145f, 0f, cA.Grid.Spec.Mobility);
            (float bx, float bz) = FindPassableAtRadius(host.Session.State, ring.SafeCenterX, ring.SafeCenterZ, ring.SafeRadius + 240f, MathF.PI, cB.Grid.Spec.Mobility);
            host.Session.SetContenderPose(localA, ax, az, MathF.PI);
            host.Session.SetContenderPose(localB, bx, bz, 0f);
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (i == localA || i == localB) continue;
                host.Session.SetContenderPose(i, ring.SafeCenterX, ring.SafeCenterZ, 0f);
            }

            // Pick slot 0 (which spawns near angle 0 / +X) and destroy it so slot 0 is the sole free slot for reinforcement.
            const int targetSlot = 0;
            var oldSpec = ring.Spectators[targetSlot];
            int oldSpecId = oldSpec.Id;
            var sink = (IOrdnanceTargetSink)host.Session;
            sink.ApplyDirectHit(
                ArenaSession.SpectatorStableIdBase + (ulong)oldSpecId,
                (oldSpec.X, oldSpec.Y, oldSpec.Z),
                Vector3.UnitZ,
                new Vector3(cA.X, cA.Y, cA.Z),
                WeaponVisualClass.Autocannon,
                "test_kill",
                isAirburst: false,
                damage: 50000f,
                heatTransfer: 0f,
                shooterContender: cA,
                shooterLabel: cA.Name,
                isSpectatorShooter: false,
                shooterEntityId: localA);
            Assert.False(ring.Spectators[targetSlot].Alive);

            // Step until reinforcement spawns in targetSlot and clientA receives SpectatorReinforcedEvent.
            // Keep cA outside ring (+X) with topped-up CoreHp so hunters cannot eliminate cA before reinforcing.
            var clientAEvents = new List<ISimEvent>(32);
            var clientBEvents = new List<ISimEvent>(32);
            SpectatorReinforcedEvent? clientAReceivedSre = null;
            SpectatorReinforcedEvent? clientBReceivedSre = null;

            for (int t = 0; t < 60 * 15; t++)
            {
                // Maintain cA outside ring on +X and cB inside ring at far -X once aggro builds, or keep cB inside safe ring
                // so only cA triggers reinforcement for targetSlot.
                host.Session.SetContenderPose(localA, ax, az, MathF.Atan2(ring.SafeCenterX - ax, ring.SafeCenterZ - az));
                host.Session.SetContenderPose(localB, ring.SafeCenterX - 350f, ring.SafeCenterZ, MathF.PI);
                cA.Grid.ApplyReplicatedRepair(cA.Grid.MaxCoreHp, ReadOnlySpan<byte>.Empty);

                StepBoth(host, ref nowMs, 1, clientA, clientB);
                clientA.DrainSimEvents(clientAEvents);
                clientB.DrainSimEvents(clientBEvents);

                clientAReceivedSre ??= clientAEvents.OfType<SpectatorReinforcedEvent>().FirstOrDefault(e => e.SlotIndex == targetSlot);
                clientBReceivedSre ??= clientBEvents.OfType<SpectatorReinforcedEvent>().FirstOrDefault(e => e.SlotIndex == targetSlot);
                clientAEvents.Clear();
                clientBEvents.Clear();

                if (clientAReceivedSre is not null && clientBReceivedSre is not null)
                {
                    break;
                }
            }

            Assert.NotNull(clientAReceivedSre);
            Assert.NotNull(clientBReceivedSre);

            var serverSpec = ring.Spectators[targetSlot];
            Assert.True(serverSpec.Id >= 1056, $"Expected reinforced id >= 1056, got {serverSpec.Id}");
            Assert.NotEqual(oldSpecId, serverSpec.Id);

            // Wait >= 6 ticks so both 30 Hz Core/Orbit and 10 Hz RadarContacts snapshots flush after reinforcement.
            StepBoth(host, ref nowMs, 8, clientA, clientB);

            // Client A (in PVS): full SpectatorReinforcedEvent + ViewState + visibility + interpolated pose parity
            Assert.True(
                clientAReceivedSre!.InPvs,
                $"Expected clientAReceivedSre.InPvs=true; cA=({cA.X:F1},{cA.Y:F1},{cA.Z:F1}) spec=({serverSpec.X:F1},{serverSpec.Y:F1},{serverSpec.Z:F1}) pvsNow={host.Session.IsEntityInPeerPvs(localA, false, targetSlot)}");
            Assert.Equal(serverSpec.Id, clientAReceivedSre.SpectatorId);
            Assert.True(clientAReceivedSre.Mounted.Count > 0);
            Assert.Contains(clientAReceivedSre.Mounted, m => ProceduralWeaponGenerator.TryParseId(m.ModuleId, out _));

            var clientASpec = clientA.ViewState.Spectators.Spectators[targetSlot];
            AssertSpectatorLoadoutMatches(serverSpec, clientASpec, "Live clientA");
            Assert.True(clientASpec.Alive);
            Assert.True(clientASpec.Grid.CoreHp > 0f);
            Assert.True(clientA.IsSpectatorVisible(serverSpec.Id), "In-PVS reinforced spectator must be visible on clientA");
            Assert.False(clientA.IsSpectatorVisible(oldSpecId), "Retired spectator ID must not resolve to slot visibility");

            var (interpPos, _, _) = clientA.GetInterpolatedSpectatorPose(serverSpec.Id, 1f);
            float posDelta = Vector3.Distance(interpPos, new Vector3(serverSpec.X, serverSpec.Y, serverSpec.Z));
            Assert.True(posDelta < 8f, $"ClientA interpolated pose {interpPos} too far from server ({serverSpec.X}, {serverSpec.Y}, {serverSpec.Z}), delta={posDelta:F2}");

            var (retiredPos, _, _) = clientA.GetInterpolatedSpectatorPose(oldSpecId, 1f);
            Assert.Equal(Vector3.Zero, retiredPos);

            // Client B (out of PVS at spawn): receives id/tier/chassis/weapons with zeroed coordinates & hidden visibility
            bool bInPvs = host.Session.IsEntityInPeerPvs(localB, false, targetSlot);
            Assert.False(bInPvs, "clientB on opposite side of arena under OvercastFog must start out of PVS");
            Assert.False(clientBReceivedSre!.InPvs);
            Assert.Equal(0f, clientBReceivedSre.X);
            Assert.Equal(0f, clientBReceivedSre.Y);
            Assert.Equal(0f, clientBReceivedSre.Z);
            Assert.Equal(0f, clientBReceivedSre.Yaw);
            Assert.Equal(0f, clientBReceivedSre.VelX);
            Assert.Equal(0f, clientBReceivedSre.VelY);
            Assert.Equal(0f, clientBReceivedSre.VelZ);
            Assert.Equal(-1, clientBReceivedSre.TargetContenderId);

            var clientBSpec = clientB.ViewState.Spectators.Spectators[targetSlot];
            AssertSpectatorLoadoutMatches(serverSpec, clientBSpec, "Live out-of-PVS clientB");
            Assert.False(clientB.IsSpectatorVisible(serverSpec.Id));

            // Reinforced spectator must appear in server and clientA RadarContacts (not dropped by SendRadar/SpectatorIndexFromId)
            Assert.True(
                host.Session.State.TryGetObserverState(localA, out var obsA) &&
                obsA is not null &&
                obsA.TryGetSpectatorContact(serverSpec.Id, out var srvRadarA) &&
                srvRadarA.VisibleToPlayer,
                $"Server observer {localA} must track reinforced spectator {serverSpec.Id} as visible");
            Assert.True(
                clientA.TryGetLocalSpectatorContact(serverSpec.Id, out var cliRadarA) &&
                cliRadarA.VisibleToPlayer,
                $"ClientA RadarContacts must include reinforced spectator {serverSpec.Id}");
            Assert.False(
                clientA.TryGetLocalSpectatorContact(oldSpecId, out var retiredRadarA) && retiredRadarA.VisibleToPlayer,
                $"Retired spectator {oldSpecId} must not remain live-visible on ClientA radar");

            // Move clientB into PVS of serverSpec -> live out-of-PVS SpectatorReinforcedEvent must reveal visibility, pose, and radar!
            host.Session.SetContenderPose(localB, serverSpec.X + 45f, serverSpec.Z, MathF.Atan2(-45f, 0f));
            StepBoth(host, ref nowMs, 8, clientA, clientB);
            Assert.True(host.Session.IsEntityInPeerPvs(localB, false, targetSlot));
            Assert.True(clientB.IsSpectatorVisible(serverSpec.Id), "Live out-of-PVS reinforced spectator must reveal upon PVS entry");
            var (bRevealedPos, _, _) = clientB.GetInterpolatedSpectatorPose(serverSpec.Id, 1f);
            float bDelta = Vector3.Distance(bRevealedPos, new Vector3(serverSpec.X, serverSpec.Y, serverSpec.Z));
            Assert.True(bDelta < 8f, $"ClientB revealed pose {bRevealedPos} too far from server ({serverSpec.X}, {serverSpec.Y}, {serverSpec.Z}), delta={bDelta:F2}");
            Assert.True(
                clientB.TryGetLocalSpectatorContact(serverSpec.Id, out var cliRadarB) &&
                cliRadarB.VisibleToPlayer,
                $"ClientB RadarContacts must include reinforced spectator {serverSpec.Id} after PVS entry");

            // Now deal non-lethal hit and then lethal hit to the reinforced spectator (targeting new Id >= 1056)
            // and verify HitImpactEvent and SpectatorDestroyedEvent update clientA's replicated slot!
            clientA.DrainSimEvents(clientAEvents);
            clientAEvents.Clear();

            float hpBeforeHit = serverSpec.Grid.CoreHp;
            float armorSumBeforeHit = 0f;
            for (int y = 0; y < clientASpec.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < clientASpec.Grid.Spec.Width; x++)
                {
                    if (clientASpec.Grid.Spec.IsActive(x, y))
                    {
                        armorSumBeforeHit += clientASpec.Grid.Armor[x, y];
                    }
                }
            }
            sink.ApplyDirectHit(
                ArenaSession.SpectatorStableIdBase + (ulong)serverSpec.Id,
                (serverSpec.X, serverSpec.Y, serverSpec.Z),
                Vector3.UnitZ,
                new Vector3(cA.X, cA.Y, cA.Z),
                WeaponVisualClass.Autocannon,
                "test_hit_reinforced",
                isAirburst: false,
                damage: 25f,
                heatTransfer: 0f,
                shooterContender: cA,
                shooterLabel: cA.Name,
                isSpectatorShooter: false,
                shooterEntityId: localA);

            StepBoth(host, ref nowMs, 4, clientA, clientB);
            clientA.DrainSimEvents(clientAEvents);
            var repHit = clientAEvents.OfType<HitImpactEvent>()
                .FirstOrDefault(hit => hit.TargetKind == (byte)HitTargetKind.Spectator && hit.TargetId == serverSpec.Id);
            Assert.NotNull(repHit);
            float armorSumAfterHit = 0f;
            for (int y = 0; y < clientASpec.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < clientASpec.Grid.Spec.Width; x++)
                {
                    if (clientASpec.Grid.Spec.IsActive(x, y))
                    {
                        armorSumAfterHit += clientASpec.Grid.Armor[x, y];
                    }
                }
            }
            Assert.True(
                clientASpec.Grid.CoreHp < hpBeforeHit || armorSumAfterHit < armorSumBeforeHit,
                "HitImpactEvent targeting reinforced spectator Id must reduce client CoreHp or Armor");
            Assert.Equal(serverSpec.Grid.CoreHp, clientASpec.Grid.CoreHp, precision: 2);

            clientAEvents.Clear();
            sink.ApplyDirectHit(
                ArenaSession.SpectatorStableIdBase + (ulong)serverSpec.Id,
                (serverSpec.X, serverSpec.Y, serverSpec.Z),
                Vector3.UnitZ,
                new Vector3(cA.X, cA.Y, cA.Z),
                WeaponVisualClass.Autocannon,
                "test_destroy_reinforced",
                isAirburst: false,
                damage: 50000f,
                heatTransfer: 0f,
                shooterContender: cA,
                shooterLabel: cA.Name,
                isSpectatorShooter: false,
                shooterEntityId: localA);

            StepBoth(host, ref nowMs, 4, clientA, clientB);
            clientA.DrainSimEvents(clientAEvents);
            Assert.Contains(clientAEvents, ev => ev is SpectatorDestroyedEvent sdet && sdet.SpectatorId == serverSpec.Id);
            Assert.False(clientA.ViewState.Spectators.Spectators[targetSlot].Alive,
                "SpectatorDestroyedEvent targeting reinforced spectator Id must mark client slot dead");
        }

        [Fact]
        public void Cut33e2_LateJoinAndReconnect_ReplicatesReplacedSlotsInAndOutOfPvs()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 202, ArenaMapKind.Desert, autoRestartSec: 0);
            host.Session.State.OrbitalDrop.DeployAllPodsImmediately(host.Session.QueryDropSurface);
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                host.Session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
            using var clientA = new RemoteArenaSession(ep, host.LocalPeerId, "InitialPeer");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(WaitForJoin(host, nowMs, out nowMs, clientA));

            int localA = clientA.LocalContenderId;
            var ring = host.Session.State.Spectators;
            var cA = host.Session.State.Contenders[localA];
            int botOutIdx = (localA + 1) % host.Session.State.Contenders.Count;
            var cOut = host.Session.State.Contenders[botOutIdx];

            // Position cA outside ring on +X (angle 0) and cOut outside ring on -X (angle pi).
            (float ax, float az) = FindPassableAtRadius(host.Session.State, ring.SafeCenterX, ring.SafeCenterZ, ring.SafeRadius + 240f, 0f, cA.Grid.Spec.Mobility);
            (float bx, float bz) = FindPassableAtRadius(host.Session.State, ring.SafeCenterX, ring.SafeCenterZ, ring.SafeRadius + 240f, MathF.PI, cOut.Grid.Spec.Mobility);
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (i == localA)
                {
                    host.Session.SetContenderPose(i, ax, az, MathF.PI);
                }
                else if (i == botOutIdx)
                {
                    host.Session.SetContenderPose(i, bx, bz, 0f);
                }
                else
                {
                    host.Session.SetContenderPose(i, ring.SafeCenterX, ring.SafeCenterZ, 0f);
                }
            }

            // Destroy slot 0 (+X side) and slot 28 (-X side) so both reinforce via live sim.
            const int inPvsSlot = 0;
            const int outPvsSlot = 28;
            var sink = (IOrdnanceTargetSink)host.Session;
            foreach (int slot in new[] { inPvsSlot, outPvsSlot })
            {
                var sp = ring.Spectators[slot];
                sink.ApplyDirectHit(
                    ArenaSession.SpectatorStableIdBase + (ulong)sp.Id,
                    (sp.X, sp.Y, sp.Z),
                    Vector3.UnitZ,
                    new Vector3(cA.X, cA.Y, cA.Z),
                    WeaponVisualClass.Autocannon,
                    "test_kill_pre_latejoin",
                    isAirburst: false,
                    damage: 50000f,
                    heatTransfer: 0f,
                    shooterContender: cA,
                    shooterLabel: cA.Name,
                    isSpectatorShooter: false,
                    shooterEntityId: localA);
            }

            for (int t = 0; t < 60 * 15; t++)
            {
                host.Session.SetContenderPose(localA, ax, az, MathF.PI);
                host.Session.SetContenderPose(botOutIdx, bx, bz, 0f);
                cA.Grid.ApplyReplicatedRepair(cA.Grid.MaxCoreHp, ReadOnlySpan<byte>.Empty);
                cOut.Grid.ApplyReplicatedRepair(cOut.Grid.MaxCoreHp, ReadOnlySpan<byte>.Empty);

                StepBoth(host, ref nowMs, 1, clientA);
                if (ring.Spectators[inPvsSlot].Id >= 1056 && ring.Spectators[outPvsSlot].Id >= 1056)
                {
                    break;
                }
            }

            var inSpec = ring.Spectators[inPvsSlot];
            var outSpec = ring.Spectators[outPvsSlot];
            Assert.True(inSpec.Id >= 1056, "inPvsSlot should have reinforced");
            Assert.True(outSpec.Id >= 1056, "outPvsSlot should have reinforced");

            // Keep inSpec near +X (visible to +X peers) and outSpec near -X (far across desert from +X peers),
            // and force dark/dusty sight limit if needed so outSpec is strictly out of PVS for +X observers while inSpec is in PVS.
            host.ApplyAuthoritativeWeather(WeatherPresets.OvercastFog, emitEvent: false);
            host.Session.SetSpectatorPose(inSpec.Id, ax - 90f, az, 0f);
            host.Session.SetSpectatorPose(outSpec.Id, bx + 90f, bz, 0f);
            host.Session.SetContenderPose(localA, ax, az, MathF.PI);
            StepBoth(host, ref nowMs, 4, clientA);

            Assert.True(host.Session.IsEntityInPeerPvs(localA, false, inPvsSlot));
            Assert.False(host.Session.IsEntityInPeerPvs(localA, false, outPvsSlot));

            // 1. Late-join a fresh peer at (+X) -> must see inPvsSlot AND receive outPvsSlot metadata with zeroed coordinates
            using var lateClient = new RemoteArenaSession(ep, host.LocalPeerId, "LateJoiner");
            Assert.True(WaitForJoin(host, nowMs, out nowMs, clientA, lateClient));
            int lateId = lateClient.LocalContenderId;
            var latePos = host.Session.State.Contenders[lateId];
            host.Session.SetContenderPose(lateId, ax, az + 12f, MathF.PI);
            // Step once before rejoin? Wait: InitialMatchStateDto already ran on join; check what PVS lateId had on join,
            // and also reconnect clientA at the known +X pose so both in-PVS and out-of-PVS InitialMatchStateDto branches are verified!
            Guid tokenA = clientA.ReconnectToken;
            clientA.DisconnectGracefully("Cut33e2Reconnect");
            clientA.Dispose();
            StepBoth(host, ref nowMs, 10, lateClient);

            using var rejoinClientA = new RemoteArenaSession(ep, host.LocalPeerId, "InitialPeer", tokenA);
            Assert.True(WaitForJoin(host, nowMs, out nowMs, lateClient, rejoinClientA));

            // Verify rejoinClientA received both replaced slots via InitialMatchStateDto
            AssertSpectatorLoadoutMatches(inSpec, rejoinClientA.ViewState.Spectators.Spectators[inPvsSlot], "Reconnect in-PVS");
            AssertSpectatorLoadoutMatches(outSpec, rejoinClientA.ViewState.Spectators.Spectators[outPvsSlot], "Reconnect out-of-PVS");
            Assert.True(rejoinClientA.IsSpectatorVisible(inSpec.Id));
            Assert.False(rejoinClientA.IsSpectatorVisible(outSpec.Id));
            Assert.Equal(0f, rejoinClientA.ViewState.Spectators.Spectators[outPvsSlot].X);
            Assert.Equal(0f, rejoinClientA.ViewState.Spectators.Spectators[outPvsSlot].Y);
            Assert.Equal(0f, rejoinClientA.ViewState.Spectators.Spectators[outPvsSlot].Z);
            Assert.Equal(0f, rejoinClientA.ViewState.Spectators.Spectators[outPvsSlot].Yaw);

            // Verify lateClient also has both replaced slots' metadata/loadouts
            AssertSpectatorLoadoutMatches(inSpec, lateClient.ViewState.Spectators.Spectators[inPvsSlot], "LateJoin in-PVS");
            AssertSpectatorLoadoutMatches(outSpec, lateClient.ViewState.Spectators.Spectators[outPvsSlot], "LateJoin out-of-PVS");

            // Now move rejoinClientA next to outSpec on -X and verify PVS entry reveals outSpec with its true pose
            host.Session.SetContenderPose(localA, bx, bz, 0f);
            host.Session.SetSpectatorPose(outSpec.Id, bx + 90f, bz, 0f);
            StepBoth(host, ref nowMs, 6, lateClient, rejoinClientA);

            Assert.True(host.Session.IsEntityInPeerPvs(localA, false, outPvsSlot));
            Assert.True(rejoinClientA.IsSpectatorVisible(outSpec.Id), "Out-of-PVS replaced slot must become visible upon entering PVS");
            var (revealedPos, _, _) = rejoinClientA.GetInterpolatedSpectatorPose(outSpec.Id, 1f);
            Assert.True(Vector3.Distance(revealedPos, new Vector3(outSpec.X, outSpec.Y, outSpec.Z)) < 8f,
                $"Revealed pose {revealedPos} did not snap to server ({outSpec.X}, {outSpec.Y}, {outSpec.Z})");
        }

        private sealed class StaleIdClientSessionStub : IClientArenaSession
        {
            private readonly ObserverDetectionState _contacts = new();
            public StaleIdClientSessionStub()
            {
                ViewState = new MatchState(seed: 77, ArenaMapKind.Desert, skipInitialDrop: true);
                ConnectionStatus = new NetworkStatusSnapshot(NetworkMode.ListenHost, true, 0, 1, 12, "Active");
            }

            public MatchState ViewState { get; }
            public int LocalContenderId => 0;
            public ContenderState LocalContender => ViewState.Contenders[0];
            public ClientMatchOutcome LocalOutcome => ClientMatchOutcome.Active;
            public int LocalDetectedByCount => 0;
            public NetworkStatusSnapshot ConnectionStatus { get; }
            public IReadOnlyList<OrbitalPod> ActivePods => Array.Empty<OrbitalPod>();
            public DropWaveState DropWaveState => default;
            public IReadOnlyList<DropPodLifecycleEvent> PodEvents => Array.Empty<DropPodLifecycleEvent>();
            public bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem) => _contacts.TryGetContenderContact(contenderId, out mem);
            public bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem) => _contacts.TryGetSpectatorContact(spectatorId, out mem);
            public bool IsContenderVisible(int contenderId) => true;
            public bool IsSpectatorVisible(int spectatorId) => true;
            public void BeginRenderFrame(double dt, float physicsAlpha) { }
            public void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick) { }
            public void DrainSimEvents(List<ISimEvent> dest) { }
            public bool RequestEquipCargo(int cargoIndex, string hardpointId) => false;
            public bool RequestJettisonCargo(int cargoIndex) => false;
            public bool RequestJettisonMounted(string hardpointId) => false;
            public bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask) => false;
            public bool RequestToggleChainFireGroup(int groupIndex) => false;
            public bool RequestAutoAssignWeaponGroups() => false;
            public void RequestNewMatch(int seed, ArenaMapKind mapKind) { }
            public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha) => (Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha) => (Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            public bool TryGetInterpolatedPodPose(int podId, float alpha, out Vector3 pos, out Quaternion rot, out Vector3 vel)
            {
                pos = Vector3.Zero;
                rot = Quaternion.Identity;
                vel = Vector3.Zero;
                return false;
            }
            public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap)
            {
                snap = default;
                return false;
            }
            public ClientRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation) => default;
            public void Dispose() { }
        }

        [Fact]
        public void Cut33e2_ClientJuice_RejectsRetiredSpectatorIdAfterSlotReplacement()
        {
            using var session = new StaleIdClientSessionStub();
            int oldId = session.ViewState.Spectators.Spectators[0].Id;
            var fresh = SpectatorLoadouts.CreateSpectatorState(
                id: 1056,
                gearTier: 2,
                chassis: Catalog.Breaker,
                angle: 0f,
                ringOffset: 30f,
                matchSeed: 77,
                serial: 56);
            fresh.X = 10f;
            fresh.Y = 0f;
            fresh.Z = 0f;
            session.ViewState.Spectators.ApplyReplicatedSlotReplacement(0, fresh);

            var juice = new CameraJuiceState();
            juice.ConsumeEvents(
                new ISimEvent[] { new SpectatorDestroyedEvent { SpectatorId = oldId, KillerContenderId = 0 } },
                localContenderId: 0,
                localPos: Vector3.Zero,
                session: session);
            Assert.Equal(0f, juice.Trauma);

            juice.ConsumeEvents(
                new ISimEvent[] { new SpectatorDestroyedEvent { SpectatorId = 1056, KillerContenderId = 0 } },
                localContenderId: 0,
                localPos: Vector3.Zero,
                session: session);
            Assert.True(juice.Trauma > 0f, "Live reinforced spectator ID must trigger death trauma");
        }
    }
}
