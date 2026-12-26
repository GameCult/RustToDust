using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using RustToDust.Core;
using RustToDust.Core.Navigation;
using RustToDust.Net;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut37qRemoteConnectAndHardeningTests
    {
        private readonly ITestOutputHelper _output;

        public Cut37qRemoteConnectAndHardeningTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void SionMatchState_WithoutNavigation_WarmCompletesUnder600ms_AndNullNavGuardsHold()
        {
            SionMapData sion = SionMapLoader.Load();
            var warmup = new MatchState(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                skipInitialDrop: true,
                enableCameraDrones: false,
                sionMapOverride: sion,
                buildNavigation: false);
            Assert.False(warmup.HasNavigation);

            var sw = Stopwatch.StartNew();
            var state = new MatchState(
                seed: 43,
                mapKind: ArenaMapKind.Sion,
                skipInitialDrop: true,
                enableCameraDrones: false,
                sionMapOverride: sion,
                buildNavigation: false);
            sw.Stop();

            double elapsedMs = sw.Elapsed.TotalMilliseconds;
            _output.WriteLine($"[Cut37q] Warm Sion MatchState(buildNavigation: false) elapsed={elapsedMs:F1}ms");
            Assert.True(elapsedMs < 600.0, $"Expected warm Sion MatchState(buildNavigation: false) < 600ms, got {elapsedMs:F1}ms");
            Assert.Null(state.Nav);
            Assert.Null(state.Occupancy);
            Assert.False(state.HasNavigation);

            state.RepairArenaScars();
            var (clearX, clearZ) = state.FindClearDropPoint(0f, 0f, 3.0f);
            Assert.True(float.IsFinite(clearX) && float.IsFinite(clearZ));
            Assert.False(state.IsSolidBuildingAtXz(clearX, clearZ, GroundTraversal.ObstaclePadMeters));
            Assert.True(GroundTraversal.IsOpen(state, clearX, clearZ));

            var desert = new MatchState(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                skipInitialDrop: true,
                enableCameraDrones: false,
                buildNavigation: false);
            Assert.Null(desert.Nav);
            Assert.Null(desert.Occupancy);
            Assert.False(desert.HasNavigation);
            desert.RepairArenaScars();
            var (dX, dZ) = desert.FindClearDropPoint(0f, 0f, 3.0f);
            Assert.True(GroundTraversal.IsOpen(desert, dX, dZ));
        }

        [Fact]
        public void RemoteArenaSession_WarmSionJoin_AppliesInitialStateUnder600ms_WithoutNav_AndEmitsJoinFrameKeepalive()
        {
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                maxHumans: 4,
                allowClientReset: true,
                startInLobby: true);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            // Warm Sion loader & JIT before timed join.
            using (var warmClient = new RemoteArenaSession(ep, host.LocalPeerId, "WarmupPilot"))
            {
                long warmMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                for (int i = 0; i < 200 && !warmClient.IsJoined; i++)
                {
                    warmMs += 16;
                    host.StepOnce(warmMs);
                    warmClient.PumpNetwork(warmMs);
                    Thread.Sleep(2);
                }
                Assert.True(warmClient.IsJoined, "Warmup Sion join failed");
                Assert.False(warmClient.ViewState.HasNavigation);
                Assert.Null(warmClient.ViewState.Nav);
                Assert.Null(warmClient.ViewState.Occupancy);
            }

            // Timed warm join + join-frame ClientKeepaliveMsg verification.
            long t0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "TimedPilot");
            long nowMs = t0;

            // Connect and send JoinReqMsg; host admits peer with LastHeardUtcMs = joinHandledMs.
            long joinHandledMs = 0;
            for (int i = 0; i < 100 && host.ConnectedHumanCount < 1; i++)
            {
                nowMs += 16;
                client.PumpNetwork(nowMs);
                host.StepOnce(nowMs);
                if (host.ConnectedHumanCount >= 1)
                {
                    joinHandledMs = nowMs;
                    break;
                }
                Thread.Sleep(2);
            }
            Assert.Equal(1, host.ConnectedHumanCount);

            // Simulate 4s client-side delay before client drains JoinAcceptedMsg;
            // client must immediately send ClientKeepaliveMsg on that join frame.
            nowMs = joinHandledMs + 4000;
            double joinPumpMs = 0;
            for (int i = 0; i < 100 && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                var sw = Stopwatch.StartNew();
                client.PumpNetwork(nowMs);
                sw.Stop();
                if (client.IsJoined)
                {
                    joinPumpMs = sw.Elapsed.TotalMilliseconds;
                    break;
                }
                Thread.Sleep(2);
            }
            Assert.True(client.IsJoined, "Timed Sion join failed");
            Assert.Equal(MatchPhase.Lobby, client.ViewState.Phase);
            Assert.Equal(0, client.PredTileSync.ResidentTileCount);
            Assert.Equal(0, client.PredTileSync.ResidentStreetTileCount);
            Assert.False(client.ViewState.HasNavigation);
            Assert.Null(client.ViewState.Nav);
            Assert.Null(client.ViewState.Occupancy);
            _output.WriteLine($"[Cut37q] Warm Sion JoinAccepted+ApplyInitialMatchState PumpNetwork={joinPumpMs:F1}ms");
            Assert.True(joinPumpMs < 600.0, $"Expected warm Sion JoinAccepted PumpNetwork < 600ms, got {joinPumpMs:F1}ms");

            // Host pumps to receive the join-frame ClientKeepaliveMsg at joinHandledMs + ~4016ms,
            // then advances to joinHandledMs + 16500ms (> 15000ms from initial JoinReq, < 15000ms from join-frame keepalive).
            // Zero further client.PumpNetwork calls are made, proving the join-frame keepalive refreshed LastHeardUtcMs.
            for (int i = 0; i < 25; i++)
            {
                Thread.Sleep(2);
                host.StepOnce(nowMs + 16);
            }
            host.StepOnce(joinHandledMs + 16500);
            Assert.Equal(1, host.ConnectedHumanCount);
        }

        [Fact]
        public void RemoteArenaSession_SionLobbyToActive_LazilyPopulatesPredictionTiles()
        {
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                maxHumans: 4,
                allowClientReset: true,
                startInLobby: true);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "TransitionPilot");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < 200 && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }
            Assert.True(client.IsJoined);
            Assert.Equal(MatchPhase.Lobby, client.ViewState.Phase);
            Assert.Equal(0, client.PredTileSync.ResidentTileCount);
            Assert.Equal(0, client.PredTileSync.ResidentStreetTileCount);

            Assert.True(host.LaunchFromLobby(client.LocalContenderId));
            Assert.True(host.LaunchFromLobby(client.LocalContenderId));
            for (int i = 0; i < 200 && client.ViewState.Phase == MatchPhase.Lobby; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }

            Assert.Equal(MatchPhase.Active, client.ViewState.Phase);
            if (client.ViewState.Terrain.IsTinMode)
            {
                Assert.Equal(0, client.PredTileSync.ResidentTileCount);
                Assert.InRange(client.PredTileSync.ResidentStreetTileCount, 1, 9);
            }
            else
            {
                Assert.InRange(client.PredTileSync.ResidentTileCount, 1, 9);
            }
        }

        [Fact]
        public void TimeoutsAndWirePins_Match15000msAndProtocol10Rtd14a()
        {
            Assert.Equal(15000L, ServerMatchHost.IdleTimeoutMs);
            Assert.Equal(15000L, RemoteArenaSession.ClientDisconnectTimeoutMs);
            Assert.Equal((ushort)14, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-14a", JoinReqMsg.CurrentClientVersion);
        }
    }
}
