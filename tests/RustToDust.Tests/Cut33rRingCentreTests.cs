using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using GameCult.Networking;
using RustToDust.Core;
using RustToDust.Core.Navigation;
using RustToDust.Net;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut33rRingCentreTests
    {
        [Fact]
        public void RingCentre_EveryDiskContainsFinalDisk()
        {
            foreach (ArenaMapKind mapKind in new[] { ArenaMapKind.Desert, ArenaMapKind.Sion })
            {
                float r0 = mapKind == ArenaMapKind.Sion ? MatchState.SionInitialSafeRadius : SpectatorRing.InitialRadius;
                float rf = mapKind == ArenaMapKind.Sion ? MatchState.SionMinSafeRadius : SpectatorRing.MinRadius;
                float maxCf = 0.6f * (r0 - rf);

                for (int i = 0; i < 200; i++)
                {
                    int seed = 1000 + i * 37;
                    var state = new MatchState(seed, mapKind, skipInitialDrop: true, enableCameraDrones: false);
                    var ring = state.Spectators;
                    float cfx = ring.FinalCenterX;
                    float cfz = ring.FinalCenterZ;
                    float cfNorm = MathF.Sqrt(cfx * cfx + cfz * cfz);
                    Assert.True(cfNorm <= maxCf + 1e-3f,
                        $"{mapKind} seed={seed}: |cf|={cfNorm:F3} exceeded 0.6*(r0-rf)={maxCf:F3}");

                    for (int step = 0; step <= 20; step++)
                    {
                        float r = r0 + (rf - r0) * (step / 20f);
                        var (cx, cz) = ring.CenterAtRadius(r);
                        float distToFinal = MathF.Sqrt((cx - cfx) * (cx - cfx) + (cz - cfz) * (cz - cfz));
                        Assert.True(distToFinal + rf <= r + 1e-3f,
                            $"{mapKind} seed={seed} r={r:F2}: |c(r)-cf|+rf={distToFinal + rf:F4} > r+1e-3");
                    }
                }
            }
        }

        [Fact]
        public void RingCentre_SeedDeterministic_AndVaries()
        {
            foreach (ArenaMapKind mapKind in new[] { ArenaMapKind.Desert, ArenaMapKind.Sion })
            {
                float r0 = mapKind == ArenaMapKind.Sion ? MatchState.SionInitialSafeRadius : SpectatorRing.InitialRadius;
                float rf = mapKind == ArenaMapKind.Sion ? MatchState.SionMinSafeRadius : SpectatorRing.MinRadius;
                float maxCf = 0.6f * (r0 - rf);

                var s1 = new MatchState(2001, mapKind, skipInitialDrop: true, enableCameraDrones: false);
                var s2 = new MatchState(2001, mapKind, skipInitialDrop: true, enableCameraDrones: false);
                Assert.Equal(s1.Spectators.FinalCenterX, s2.Spectators.FinalCenterX);
                Assert.Equal(s1.Spectators.FinalCenterZ, s2.Spectators.FinalCenterZ);

                var distinct = new HashSet<(int, int)>();
                for (int i = 0; i < 32; i++)
                {
                    int seed = 5000 + i * 19;
                    var state = new MatchState(seed, mapKind, skipInitialDrop: true, enableCameraDrones: false);
                    float cfx = state.Spectators.FinalCenterX;
                    float cfz = state.Spectators.FinalCenterZ;
                    float norm = MathF.Sqrt(cfx * cfx + cfz * cfz);
                    Assert.True(norm <= maxCf + 1e-3f,
                        $"{mapKind} seed={seed}: |cf|={norm:F3} exceeded {maxCf:F3}");
                    distinct.Add((BitConverter.SingleToInt32Bits(cfx), BitConverter.SingleToInt32Bits(cfz)));
                }

                Assert.True(distinct.Count >= 20,
                    $"{mapKind}: expected >= 20 distinct final centres across 32 seeds, got {distinct.Count}");
            }

            // Persistent scars applied at construction must NOT alter the picked cf.
            var pristine = new MatchState(777, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var scarred = new MatchState(777, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            scarred.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = pristine.Spectators.FinalCenterX,
                Z = pristine.Spectators.FinalCenterZ,
                Radius = 24f,
                Depth = 8f
            });
            var snap = scarred.ScarLedger.ToSnapshot();
            var reloaded = new MatchState(777, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false, initialScars: snap);
            Assert.Equal(pristine.Spectators.FinalCenterX, reloaded.Spectators.FinalCenterX);
            Assert.Equal(pristine.Spectators.FinalCenterZ, reloaded.Spectators.FinalCenterZ);
        }

        [Fact]
        public void RingCentre_FinalDiskMostlyPassable()
        {
            for (int i = 0; i < 64; i++)
            {
                int seed = 3000 + i * 13;
                var state = new MatchState(seed, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
                float cfx = state.Spectators.FinalCenterX;
                float cfz = state.Spectators.FinalCenterZ;
                float limit = state.Terrain.MapHalfExtent - RingCentrePicker.EdgeMarginMeters;

                Assert.True(MathF.Abs(cfx) + MatchState.SionMinSafeRadius <= limit,
                    $"Sion seed={seed}: |cfx|+rf exceeds MapHalfExtent-40");
                Assert.True(MathF.Abs(cfz) + MatchState.SionMinSafeRadius <= limit,
                    $"Sion seed={seed}: |cfz|+rf exceeds MapHalfExtent-40");

                float passFrac = RingCentrePicker.SampleFinalDiskPassableFraction(
                    state, cfx, cfz, MatchState.SionMinSafeRadius);
                Assert.True(passFrac >= RingCentrePicker.MinPassableFraction,
                    $"Sion seed={seed}: expected >= 70% passable in final disk, got {passFrac * 100f:F1}%");
            }
        }

        [Fact]
        public void OutsideDistance_UsesCentre()
        {
            const float cfx = 240f;
            const float cfz = -180f;
            var ring = new SpectatorRing(
                seed: 99,
                count: 16,
                initialRadius: 560f,
                minRadius: 85f,
                arenaHalfExtent: TerrainField.HalfExtent,
                finalCenterX: cfx,
                finalCenterZ: cfz);

            // At t = 0, SafeCenter == (0, 0)
            Assert.Equal(0f, ring.SafeCenterX, precision: 4);
            Assert.Equal(0f, ring.SafeCenterZ, precision: 4);

            // Shrink all the way to the final radius
            ring.UpdateSafeRadius(SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration);
            Assert.Equal(ring.EndRadius, ring.SafeRadius, precision: 4);
            Assert.Equal(cfx, ring.SafeCenterX, precision: 3);
            Assert.Equal(cfz, ring.SafeCenterZ, precision: 3);

            // Contact at cf is inside at final radius; mirror point -cf is outside.
            Assert.Equal(0f, ring.OutsideDistance(cfx, cfz), precision: 4);
            Assert.True(ring.SignedOutsideDistance(cfx, cfz) < 0f);
            float expectedMirrorOutside = 2f * MathF.Sqrt(cfx * cfx + cfz * cfz) - ring.EndRadius;
            Assert.Equal(expectedMirrorOutside, ring.OutsideDistance(-cfx, -cfz), precision: 2);

            ring.UpdateClearance(new[]
            {
                new RingContact(0, cfx, cfz, Alive: true),
                new RingContact(1, -cfx, -cfz, Alive: true)
            });
            Assert.Equal(0, ring.CountClearedFor(0));
            Assert.True(ring.CountClearedFor(1) > 0);
        }

        [Fact]
        public void InitialMatchStateDto_RoundTripsFinalCentre()
        {
            const float cfx = 312.5f;
            const float cfz = -408.25f;
            var dto = new InitialMatchStateDto
            {
                MatchGeneration = 2,
                Seed = 2001,
                MapKind = (byte)ArenaMapKind.Sion,
                SimTime = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration * 0.5f,
                SafeRadius = 635f,
                FinalRingCenterX = cfx,
                FinalRingCenterZ = cfz
            };

            byte[] rawDtoBytes = MessagePack.MessagePackSerializer.Serialize(dto);
            var rawDecoded = MessagePack.MessagePackSerializer.Deserialize<InitialMatchStateDto>(rawDtoBytes);
            Assert.Equal(cfx, rawDecoded.FinalRingCenterX);
            Assert.Equal(cfz, rawDecoded.FinalRingCenterZ);

            byte[] bytes = SnapshotCodec.SerializeSchemaMessage(new JoinAcceptedMsg { InitialState = dto });
            var accepted = Assert.IsType<JoinAcceptedMsg>(SnapshotCodec.DeserializeSchemaMessage(bytes));
            var decoded = accepted.InitialState;
            Assert.Equal(cfx, decoded.FinalRingCenterX);
            Assert.Equal(cfz, decoded.FinalRingCenterZ);

            // Client SpectatorRing reproduces SafeCenter from replicated final centre + radius (not local seed).
            var clientRing = new SpectatorRing(
                seed: 111,
                count: 16,
                initialRadius: MatchState.SionInitialSafeRadius,
                minRadius: MatchState.SionMinSafeRadius,
                arenaHalfExtent: 1536f,
                finalCenterX: -99f,
                finalCenterZ: 77f);
            clientRing.SetReplicatedFinalCenter(decoded.FinalRingCenterX, decoded.FinalRingCenterZ);
            clientRing.SetReplicatedSafeRadius(decoded.SafeRadius);

            var expectedCenter = clientRing.CenterAtRadius(decoded.SafeRadius);
            Assert.Equal(cfx, clientRing.FinalCenterX);
            Assert.Equal(cfz, clientRing.FinalCenterZ);
            Assert.Equal(expectedCenter.X, clientRing.SafeCenterX, precision: 4);
            Assert.Equal(expectedCenter.Z, clientRing.SafeCenterZ, precision: 4);
            Assert.NotEqual(0f, clientRing.SafeCenterX);
        }

        [Fact]
        public void GroundTraversal_IsOpenAndIsStepPassable_EnforcesBoundsObstaclesAndMobilityCeilings()
        {
            var state = new MatchState(42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);

            // Out of bounds (beyond MapHalfExtent - 2m pad) is not open
            float half = state.Terrain.MapHalfExtent;
            Assert.False(GroundTraversal.IsOpen(state, half - 1.5f, 0f));
            Assert.False(GroundTraversal.IsOpen(state, 0f, -(half - 1.0f)));

            // Inside solid Sion building (+2m pad) is not open
            Assert.NotNull(state.SionMap);
            var bldg = state.SionMap!.Buildings[0];
            Assert.False(GroundTraversal.IsOpen(state, bldg.CenterX, bldg.CenterZ));

            // Desert cover box (+2m pad) is not open
            var desert = new MatchState(42, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            Assert.NotEmpty(desert.ArenaCoverBoxes);
            var box = desert.ArenaCoverBoxes[0];
            Assert.False(GroundTraversal.IsOpen(desert, box.X, box.Z));

            // Calibrated ClimbRise2m / MaxGrade ordering: Tracked >= Wheeled and Walker >= Wheeled
            Assert.True(GroundTraversal.ClimbRise2m(MobilityKind.Walker) >= GroundTraversal.ClimbRise2m(MobilityKind.Wheeled));
            Assert.True(GroundTraversal.ClimbRise2m(MobilityKind.Tracked) >= GroundTraversal.ClimbRise2m(MobilityKind.Wheeled));
            Assert.True(GroundTraversal.MaxGrade(MobilityKind.Walker) >= GroundTraversal.MaxGrade(MobilityKind.Wheeled));
            Assert.True(GroundTraversal.MaxGrade(MobilityKind.Tracked) >= GroundTraversal.MaxGrade(MobilityKind.Wheeled));

            // Real Sion terrain differentiates Tracked (continuous treads), Wheeled, and impassable cliffs along 8m steps
            bool sawWheeledBlockedTrackedPass = false;
            bool sawTooSteep = false;
            for (float x = -1200f; x <= 1200f && !(sawWheeledBlockedTrackedPass && sawTooSteep); x += 8f)
            {
                for (float z = -1200f; z <= 1200f && !(sawWheeledBlockedTrackedPass && sawTooSteep); z += 8f)
                {
                    if (!GroundTraversal.IsOpen(state, x, z) || !GroundTraversal.IsOpen(state, x + 8f, z)) continue;
                    bool t = GroundTraversal.IsStepPassable(state, x, z, x + 8f, z, MobilityKind.Tracked);
                    bool w = GroundTraversal.IsStepPassable(state, x, z, x + 8f, z, MobilityKind.Wheeled);
                    bool k = GroundTraversal.IsStepPassable(state, x, z, x + 8f, z, MobilityKind.Walker);
                    if (t && !w) sawWheeledBlockedTrackedPass = true;
                    if (!t && !w && !k) sawTooSteep = true;
                }
            }
            Assert.True(sawWheeledBlockedTrackedPass, "Expected Sion terrain to have steps passable for Tracked but not Wheeled.");
            Assert.True(sawTooSteep, "Expected Sion terrain to have cliffs impassable for all ground classes.");
        }

        [Fact]
        public void ServerMatchHost_Refuses33aClientAtJoin_AndReplicatesFinalCentreToV9Client()
        {
            Assert.Equal((ushort)9, ServerMatchHost.ProtocolVersion);

            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 2001, ArenaMapKind.Desert, maxHumans: 4, autoRestartSec: 60.0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            // 1. A 33a-era client ("rtd-12a") must be refused at join rather than accepted and desyncing.
            using (var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false })
            {
                sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                using var legacyConn = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
                {
                    Mode = CultNetRudpSocketMode.Client,
                    RuntimeId = "legacy-33a-client",
                    Socket = sock,
                    RemoteEndPoint = ep,
                    ConnectionId = 0x52544431,
                    ResendDelayMs = 100,
                    MaxFragmentBytes = SnapshotCodec.MaxLatestFrameBytes,
                    MaxPayloadBytes = 256 * 1024,
                    MaxPendingReliablePackets = 2048
                });
                legacyConn.Connect();

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                bool sentJoin = false;
                JoinRejectedMsg? rejected = null;
                bool sawAccepted = false;

                for (int step = 0; step < 150 && rejected is null; step++)
                {
                    nowMs += 16;
                    if (legacyConn.Connected && !sentJoin)
                    {
                        sentJoin = true;
                        byte[] payload = SnapshotCodec.SerializeSchemaMessage(new JoinReqMsg
                        {
                            Callsign = "Client33a",
                            ReconnectToken = Guid.Empty,
                            ClientVersion = "rtd-12a"
                        });
                        legacyConn.SendSchema(SnapshotCodec.WrapSchema(payload, producerEpoch: 0, sequence: 1));
                    }

                    host.StepOnce(nowMs);
                    while (legacyConn.TryReceiveOnce(out var frame) && frame is not null)
                    {
                        var rt = SnapshotCodec.Unwrap(frame.Payload);
                        if (string.Equals(frame.ChannelId, SnapshotCodec.ChannelSchema, StringComparison.Ordinal))
                        {
                            var msg = SnapshotCodec.DeserializeSchemaMessage(rt.Payload);
                            if (msg is JoinRejectedMsg rej) rejected = rej;
                            else if (msg is JoinAcceptedMsg) sawAccepted = true;
                        }
                    }
                    Thread.Sleep(2);
                }

                Assert.NotNull(rejected);
                Assert.False(sawAccepted);
                Assert.Contains("rtd-12a", rejected!.Reason, StringComparison.Ordinal);
                Assert.Contains("protocol v9", rejected.Reason, StringComparison.Ordinal);
            }

            // 2. Current v9 client receives server FinalCenter and tracks SafeCenter as radius shrinks.
            using var client = new RemoteArenaSession(ep, "V9Pilot");
            long pumpNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(3000);
            while (DateTimeOffset.UtcNow < deadline && !client.IsJoined)
            {
                pumpNow += 16;
                host.StepOnce(pumpNow);
                client.PumpNetwork();
                Thread.Sleep(2);
            }

            Assert.True(client.IsJoined, $"Expected v9 client to join, error={client.ConnectionStatus.LastError}");
            Assert.Equal(host.Session.State.Spectators.FinalCenterX, client.ViewState.Spectators.FinalCenterX);
            Assert.Equal(host.Session.State.Spectators.FinalCenterZ, client.ViewState.Spectators.FinalCenterZ);

            // Shrink server ring halfway and pump CorePvs snapshot to client.
            host.Session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration * 0.5f;
            host.Session.State.Spectators.UpdateSafeRadius(host.Session.State.Time);

            float expectedCx = host.Session.State.Spectators.SafeCenterX;
            float expectedCz = host.Session.State.Spectators.SafeCenterZ;
            deadline = DateTimeOffset.UtcNow.AddMilliseconds(3000);
            while (DateTimeOffset.UtcNow < deadline &&
                   (MathF.Abs(client.ViewState.Spectators.SafeCenterX - expectedCx) > 0.5f ||
                    MathF.Abs(client.ViewState.Spectators.SafeCenterZ - expectedCz) > 0.5f))
            {
                pumpNow += 16;
                host.StepOnce(pumpNow);
                client.PumpNetwork();
                expectedCx = host.Session.State.Spectators.SafeCenterX;
                expectedCz = host.Session.State.Spectators.SafeCenterZ;
                Thread.Sleep(2);
            }

            Assert.InRange(MathF.Abs(client.ViewState.Spectators.SafeCenterX - expectedCx), 0f, 0.05f);
            Assert.InRange(MathF.Abs(client.ViewState.Spectators.SafeCenterZ - expectedCz), 0f, 0.05f);
        }
    }
}
