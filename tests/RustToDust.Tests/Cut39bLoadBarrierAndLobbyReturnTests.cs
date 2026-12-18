using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using GameCult.Thing.Contract;
using MessagePack;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.DirectoryService;
using RustToDust.Net;
using RustToDust.ThingBridge;
using RustToDust.Ymir;
using Xunit;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Tests
{
    public sealed class Cut39bLoadBarrierAndLobbyReturnTests
    {
        private static void Pump(ServerMatchHost host, ref long nowMs, int stepMs = 16, params RemoteArenaSession[] clients)
        {
            nowMs += stepMs;
            host.StepOnce(nowMs);
            for (int i = 0; i < clients.Length; i++)
            {
                clients[i].PumpNetwork(nowMs);
            }
        }

        private static void JoinAndWait(ServerMatchHost host, ref long nowMs, params RemoteArenaSession[] clients)
        {
            for (int i = 0; i < 200; i++)
            {
                Pump(host, ref nowMs, 16, clients);
                if (clients.All(c => c.IsJoined))
                {
                    return;
                }
                Thread.Sleep(2);
            }
            Assert.True(clients.All(c => c.IsJoined), "Expected all remote peers to join.");
        }

        private static string? GetNodeId(Node node) => node switch
        {
            BoxNode b => b.Common.Id,
            TextNode t => t.Common.Id,
            ImageNode img => img.Common.Id,
            ButtonNode btn => btn.Common.Id,
            ToggleNode tog => tog.Common.Id,
            SliderNode sld => sld.Common.Id,
            TextInputNode txt => txt.Common.Id,
            SelectNode sel => sel.Common.Id,
            RepeatNode rep => rep.Common.Id,
            OverlayNode ovl => ovl.Common.Id,
            PlotNode plt => plt.Common.Id,
            EmbedNode emb => emb.Common.Id,
            UseNode use => use.Common.Id,
            _ => null
        };

        private static Node? FindNodeById(Node node, string id)
        {
            if (string.Equals(GetNodeId(node), id, StringComparison.Ordinal))
            {
                return node;
            }
            switch (node)
            {
                case BoxNode box:
                    for (int i = 0; i < box.Children.Length; i++)
                    {
                        var hit = FindNodeById(box.Children[i], id);
                        if (hit is not null) return hit;
                    }
                    break;
                case ButtonNode btn:
                    for (int i = 0; i < btn.Content.Length; i++)
                    {
                        var hit = FindNodeById(btn.Content[i], id);
                        if (hit is not null) return hit;
                    }
                    break;
                case OverlayNode ovl:
                    for (int i = 0; i < ovl.Children.Length; i++)
                    {
                        var hit = FindNodeById(ovl.Children[i], id);
                        if (hit is not null) return hit;
                    }
                    break;
                case RepeatNode rep:
                    return FindNodeById(rep.Template, id);
            }
            return null;
        }

        [Fact]
        public void WireCompat_ProtocolVersion12_And_AwaitingLoadBarrierBit_RoundTrips()
        {
            Assert.Equal((ushort)12, ServerMatchHost.ProtocolVersion);
            Assert.Equal(12, new DirectoryHeartbeatRequest().ProtocolVersion);

            var state = new MatchState(seed: 42, ArenaMapKind.Desert, startInLobby: true);
            var c = state.Contenders[0];
            byte[] withBarrier = SnapshotCodec.EncodeCorePvs(
                matchGeneration: 2,
                snapshotSeq: 10,
                simTick: 0,
                simTime: 0f,
                ackedInputSeq: 0,
                echoSendMs: 0,
                safeRadius: 420f,
                phase: MatchPhase.Active,
                winnerContenderId: null,
                detectedByCount: 0,
                contenderPvsMask: 0x01,
                localContender: c,
                localAngVel: default,
                pvsContenders: Array.Empty<NetContenderState>(),
                pvsWalkers: Array.Empty<NetWalkerEntry>(),
                combatSpectators: Array.Empty<NetSpectatorState>(),
                out _,
                awaitingLoadBarrier: true);

            byte[] withoutBarrier = SnapshotCodec.EncodeCorePvs(
                matchGeneration: 2,
                snapshotSeq: 10,
                simTick: 0,
                simTime: 0f,
                ackedInputSeq: 0,
                echoSendMs: 0,
                safeRadius: 420f,
                phase: MatchPhase.Active,
                winnerContenderId: null,
                detectedByCount: 0,
                contenderPvsMask: 0x01,
                localContender: c,
                localAngVel: default,
                pvsContenders: Array.Empty<NetContenderState>(),
                pvsWalkers: Array.Empty<NetWalkerEntry>(),
                combatSpectators: Array.Empty<NetSpectatorState>(),
                out _,
                awaitingLoadBarrier: false);

            Assert.Equal(withoutBarrier.Length, withBarrier.Length);

            var decodedTrue = SnapshotCodec.DecodeCorePvs(withBarrier);
            var decodedFalse = SnapshotCodec.DecodeCorePvs(withoutBarrier);
            Assert.Equal(MatchPhase.Active, decodedTrue.Phase);
            Assert.True(decodedTrue.AwaitingLoadBarrier);
            Assert.False(decodedFalse.AwaitingLoadBarrier);

            byte[] keepaliveBytes = SnapshotCodec.SerializeSchemaMessage(new ClientKeepaliveMsg
            {
                ClientSendMs = 1234,
                LoadedMatchGeneration = 7
            });
            var decodedKeepalive = Assert.IsType<ClientKeepaliveMsg>(SnapshotCodec.DeserializeSchemaMessage(keepaliveBytes));
            Assert.Equal(1234u, decodedKeepalive.ClientSendMs);
            Assert.Equal(7u, decodedKeepalive.LoadedMatchGeneration);
        }

        [Fact]
        public void LoadBarrier_HoldsOrbitalDropUntilPeerSignalsLoaded_ThenAdvancesDescent()
        {
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                maxHumans: 4,
                autoRestartSec: 0,
                allowClientReset: true,
                startInLobby: true,
                minHumansToStart: 1);

            using var peerA = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                host.LocalPeerId,
                "PilotA")
            {
                DeferMapLoadedAck = true
            };
            using var peerB = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                host.LocalPeerId,
                "PilotB")
            {
                DeferMapLoadedAck = true
            };

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            JoinAndWait(host, ref nowMs, peerA, peerB);

            Assert.True(host.SetLobbyReady(peerA.LocalContenderId, true));
            Assert.True(host.SetLobbyReady(peerB.LocalContenderId, true));
            Assert.True(host.LaunchFromLobby(peerA.LocalContenderId));

            // Advance through countdown until MatchPhase.Active triggers
            for (int i = 0; i < 360 && host.Session.State.Phase == MatchPhase.Lobby; i++)
            {
                Pump(host, ref nowMs, 16, peerA, peerB);
                Thread.Sleep(1);
            }
            Assert.Equal(MatchPhase.Active, host.Session.State.Phase);
            Assert.True(host.IsAwaitingLoadBarrier);

            float expectedStartAlt = OrbitalPodPreset.GetContender(ArenaMapKind.Desert).StartAltAgl;
            OrbitalPod? hostPod = host.Session.State.OrbitalDrop.ActivePods
                .FirstOrDefault(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == peerA.LocalContenderId);
            Assert.NotNull(hostPod);
            float initialHostY = hostPod!.Y;
            Assert.True(hostPod.LastAgl >= expectedStartAlt - 8.0f, $"Expected pod LastAgl at StartAltAgl ~{expectedStartAlt} (+/-6m stagger), got {hostPod.LastAgl} (Y={hostPod.Y})");

            // Pump once to deliver initial DropPodEvent to peers before checking frozen remote pod pose
            for (int i = 0; i < 4; i++)
            {
                Pump(host, ref nowMs, 16, peerA, peerB);
            }
            var remotePodA = peerA.ActivePods.FirstOrDefault(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == peerA.LocalContenderId);
            Assert.NotNull(remotePodA);
            float initialRemoteY = remotePodA!.Y;
            Assert.Equal(initialHostY, initialRemoteY, 0.5f);

            // Pump several frames while neither peer has signaled loaded: State.Time and pod stay frozen
            for (int i = 0; i < 30; i++)
            {
                Pump(host, ref nowMs, 16, peerA, peerB);
                peerA.BeginRenderFrame(1.0 / 60.0, 1.0f);
                peerA.SubmitLocalInput(default, isPhysicsTick: true);
                Thread.Sleep(2);
            }

            Assert.True(host.IsAwaitingLoadBarrier);
            Assert.Equal(0f, host.Session.State.Time);
            Assert.Equal(initialHostY, hostPod.Y);
            Assert.True(peerA.IsAwaitingLoadBarrier);
            Assert.True(peerB.IsAwaitingLoadBarrier);
            Assert.Equal(initialRemoteY, remotePodA.Y);

            // Only peerA acks: barrier must still hold waiting on peerB
            peerA.NotifyClientMapLoaded();
            for (int i = 0; i < 15; i++)
            {
                Pump(host, ref nowMs, 16, peerA, peerB);
                Thread.Sleep(2);
            }
            Assert.True(host.IsAwaitingLoadBarrier);
            Assert.Equal(0f, host.Session.State.Time);

            // peerB acks: barrier releases immediately and pods descend
            peerB.NotifyClientMapLoaded();
            for (int i = 0; i < 30 && host.IsAwaitingLoadBarrier; i++)
            {
                Pump(host, ref nowMs, 16, peerA, peerB);
                Thread.Sleep(2);
            }
            Assert.False(host.IsAwaitingLoadBarrier);

            for (int i = 0; i < 20; i++)
            {
                Pump(host, ref nowMs, 16, peerA, peerB);
                Thread.Sleep(2);
            }
            Assert.True(host.Session.State.Time > 0f);
            Assert.True(hostPod.Y < initialHostY, $"Expected pod to descend after barrier release ({hostPod.Y} < {initialHostY})");
            Assert.False(peerA.IsAwaitingLoadBarrier);
            Assert.False(peerB.IsAwaitingLoadBarrier);
        }

        [Fact]
        public void LoadBarrier_BoundedTimeoutReleasesStalledPeer_And_DisconnectReleasesImmediately()
        {
            // 1. Bounded timeout release
            using (var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 77,
                mapKind: ArenaMapKind.Desert,
                maxHumans: 4,
                autoRestartSec: 0,
                allowClientReset: true,
                startInLobby: true,
                minHumansToStart: 1,
                loadBarrierTimeoutMs: 400))
            {
                using var stalledPeer = new RemoteArenaSession(
                    new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                    host.LocalPeerId,
                    "Stalled")
                {
                    DeferMapLoadedAck = true
                };

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                JoinAndWait(host, ref nowMs, stalledPeer);

                Assert.True(host.LaunchFromLobby(stalledPeer.LocalContenderId));
                for (int i = 0; i < 360 && host.Session.State.Phase == MatchPhase.Lobby; i++)
                {
                    Pump(host, ref nowMs, 16, stalledPeer);
                    Thread.Sleep(1);
                }
                Assert.Equal(MatchPhase.Active, host.Session.State.Phase);
                Assert.True(host.IsAwaitingLoadBarrier);

                // Under timeout (160ms < 400ms): still held
                for (int i = 0; i < 10; i++)
                {
                    Pump(host, ref nowMs, 16, stalledPeer);
                }
                Assert.True(host.IsAwaitingLoadBarrier);
                Assert.Equal(0f, host.Session.State.Time);

                // Cross 400ms timeout: releases automatically
                for (int i = 0; i < 20 && host.IsAwaitingLoadBarrier; i++)
                {
                    Pump(host, ref nowMs, 20, stalledPeer);
                }
                Assert.False(host.IsAwaitingLoadBarrier);
                Assert.True(host.Session.State.Time > 0f);
            }

            // 2. Stalled peer disconnecting releases remaining loaded peers immediately
            using (var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 88,
                mapKind: ArenaMapKind.Desert,
                maxHumans: 4,
                autoRestartSec: 0,
                allowClientReset: true,
                startInLobby: true,
                minHumansToStart: 1,
                loadBarrierTimeoutMs: 60_000))
            {
                using var readyPeer = new RemoteArenaSession(
                    new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                    host.LocalPeerId,
                    "ReadyOne")
                {
                    DeferMapLoadedAck = true
                };
                var stalledPeer = new RemoteArenaSession(
                    new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                    host.LocalPeerId,
                    "Crasher")
                {
                    DeferMapLoadedAck = true
                };

                try
                {
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    JoinAndWait(host, ref nowMs, readyPeer, stalledPeer);
                    Assert.True(host.LaunchFromLobby(readyPeer.LocalContenderId));
                    for (int i = 0; i < 360 && host.Session.State.Phase == MatchPhase.Lobby; i++)
                    {
                        Pump(host, ref nowMs, 16, readyPeer, stalledPeer);
                        Thread.Sleep(1);
                    }
                    Assert.True(host.IsAwaitingLoadBarrier);

                    readyPeer.NotifyClientMapLoaded();
                    for (int i = 0; i < 10; i++)
                    {
                        Pump(host, ref nowMs, 16, readyPeer, stalledPeer);
                        Thread.Sleep(2);
                    }
                    Assert.True(host.IsAwaitingLoadBarrier);

                    stalledPeer.DisconnectGracefully("Simulated crash");
                    stalledPeer.Dispose();

                    for (int i = 0; i < 40 && host.IsAwaitingLoadBarrier; i++)
                    {
                        Pump(host, ref nowMs, 16, readyPeer);
                        Thread.Sleep(2);
                    }
                    Assert.False(host.IsAwaitingLoadBarrier);
                    Assert.True(host.Session.State.Time > 0f);
                }
                finally
                {
                    stalledPeer.Dispose();
                }
            }
        }

        [Fact]
        public void ReturnToLobby_PreservesConnectedHumansCallsignsAndSquadIds_ResetsReadyFlags()
        {
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 101,
                mapKind: ArenaMapKind.Desert,
                maxHumans: 6,
                autoRestartSec: 0.05,
                allowClientReset: true,
                startInLobby: true,
                minHumansToStart: 1,
                restartToLobby: true,
                squadSize: 3);

            using var peerA = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "Vanguard");
            using var peerB = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "Sentinel");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            JoinAndWait(host, ref nowMs, peerA, peerB);

            // Move peerB to squad 2 so we prove non-default SquadId survives post-match return
            Assert.True(host.MovePeerToSquad(peerB.LocalContenderId, 2));
            byte peerASquad = host.Session.State.Contenders[peerA.LocalContenderId].SquadId;
            byte peerBSquad = host.Session.State.Contenders[peerB.LocalContenderId].SquadId;
            Assert.Equal((byte)2, peerBSquad);

            Assert.True(host.SetLobbyReady(peerA.LocalContenderId, true));
            Assert.True(host.SetLobbyReady(peerB.LocalContenderId, true));
            Assert.True(host.LaunchFromLobby(peerA.LocalContenderId));

            for (int i = 0; i < 360 && host.Session.State.Phase == MatchPhase.Lobby; i++)
            {
                Pump(host, ref nowMs, 16, peerA, peerB);
                Thread.Sleep(1);
            }
            Assert.Equal(MatchPhase.Active, host.Session.State.Phase);

            // Complete the match
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (host.Session.State.Contenders[i].SquadId != peerASquad)
                {
                    host.Session.State.Contenders[i].RespawnsRemaining = 0;
                    host.Session.ForceEliminateContender(i, killer: host.Session.State.Contenders[peerA.LocalContenderId]);
                }
            }
            MatchRules.UpdateMatchOutcome(host.Session.State);
            Assert.Equal(MatchPhase.Completed, host.Session.State.Phase);

            // Step past autoRestartSec (0.05s) -> must return to MatchPhase.Lobby, NOT MatchPhase.Active
            for (int i = 0; i < 40; i++)
            {
                Pump(host, ref nowMs, 16, peerA, peerB);
                Thread.Sleep(2);
            }

            Assert.Equal(MatchPhase.Lobby, host.Session.State.Phase);
            Assert.Equal(MatchPhase.Lobby, peerA.ViewState.Phase);
            Assert.Equal(MatchPhase.Lobby, peerB.ViewState.Phase);
            Assert.NotNull(host.Lobby);
            Assert.NotNull(peerA.LobbyState);
            Assert.NotNull(peerB.LobbyState);

            var slotA = host.Lobby!.Slots[peerA.LocalContenderId];
            var slotB = host.Lobby!.Slots[peerB.LocalContenderId];
            Assert.True(slotA.IsHuman);
            Assert.Equal("Vanguard", slotA.Callsign);
            Assert.Equal(peerASquad, slotA.SquadId);
            Assert.False(slotA.IsReady);

            Assert.True(slotB.IsHuman);
            Assert.Equal("Sentinel", slotB.Callsign);
            Assert.Equal((byte)2, slotB.SquadId);
            Assert.False(slotB.IsReady);

            // Remote client view of lobby matches server slots
            var clientSlotB = peerA.LobbyState!.Slots[peerB.LocalContenderId];
            Assert.True(clientSlotB.IsHuman);
            Assert.Equal("Sentinel", clientSlotB.Callsign);
            Assert.Equal((byte)2, clientSlotB.SquadId);
            Assert.False(clientSlotB.IsReady);

            // ListenHost RequestNewMatch also returns to Lobby when started in Lobby
            using var listenHost = new ListenHostArenaSession(
                IPAddress.Loopback,
                0,
                seed: 55,
                mapKind: ArenaMapKind.Desert,
                startInLobby: true);
            Assert.True(listenHost.RequestLobbyStart());
            for (int i = 0; i < 360 && listenHost.ViewState.Phase == MatchPhase.Lobby; i++)
            {
                listenHost.SubmitLocalInput(default, isPhysicsTick: true);
            }
            Assert.Equal(MatchPhase.Active, listenHost.ViewState.Phase);
            listenHost.RequestNewMatch(56, ArenaMapKind.Desert);
            Assert.Equal(MatchPhase.Lobby, listenHost.ViewState.Phase);
        }

        [Fact]
        public void LobbySurfaceBuilder_ErrorBanner_WrapsAndClipsInsideModal()
        {
            var doc = LobbySurfaceBuilder.BuildLobbySurface();
            var cdBox = Assert.IsType<BoxNode>(FindNodeById(doc.Root, "lobby_cd_box"));
            var widthPct = Assert.IsType<DimensionPercent>(cdBox.Style.Size.Width);
            Assert.Equal(100.0, widthPct.Value);
            var maxW = Assert.IsType<DimensionPx>(cdBox.Style.MaxSize.Width);
            Assert.Equal(994.0, maxW.Value);
            Assert.IsType<OverflowClip>(cdBox.Style.Overflow);
            Assert.IsType<ItemAlignStretch>(cdBox.Style.AlignItems);

            string[] labelIds = { "lobby_cd_lbl_c", "lobby_cd_lbl_g", "lobby_cd_lbl_o", "lobby_cd_lbl_r" };
            for (int i = 0; i < labelIds.Length; i++)
            {
                var lbl = Assert.IsType<TextNode>(FindNodeById(doc.Root, labelIds[i]));
                Assert.True(lbl.Wrap, $"{labelIds[i]} must wrap long error messages");
                Assert.Equal(2, lbl.MaxLines);
            }
        }
    }
}
