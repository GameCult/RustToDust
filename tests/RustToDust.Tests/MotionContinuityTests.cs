using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    /// <summary>
    /// Cut 22 deterministic screen-space 1st/2nd-derivative motion continuity tests at 1920x1080 perspective.
    /// Exercises real production ArenaSession / LocalArenaSession / ServerMatchHost / RemoteArenaSession /
    /// IClientArenaSession.GetInterpolatedContenderPose / TryGetInterpolatedPodPose / ClientCameraRigMath
    /// with async 73 Hz and 144 Hz render over 60 Hz sim and jittered 20 Hz UDP loopback (90 ms +- 15 ms RTT, 33% drop).
    /// </summary>
    public sealed class MotionContinuityTests
    {
        private readonly ITestOutputHelper _output;

        public MotionContinuityTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class JitteredUdpRelay : IDisposable
        {
            private sealed class Channel : IDisposable
            {
                public readonly Socket ProxyToClient;
                public readonly Socket ProxyToServer;
                public readonly IPEndPoint ClientFacingEp;
                public readonly List<(double DeliverMs, byte[] Data)> Uplink = new();
                public readonly List<(double DeliverMs, byte[] Data)> Downlink = new();
                public EndPoint? ClientEp;

                public Channel()
                {
                    ProxyToClient = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
                    ProxyToServer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
                    ProxyToClient.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    ProxyToServer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    ClientFacingEp = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)ProxyToClient.LocalEndPoint!).Port);
                }

                public void Dispose()
                {
                    ProxyToClient.Dispose();
                    ProxyToServer.Dispose();
                }
            }

            private readonly IPEndPoint _serverEp;
            private readonly List<Channel> _channels = new();
            private readonly Random _rng;
            private readonly byte[] _buf = new byte[8192];

            public bool JitterEnabled { get; set; }
            public double MeanOneWayMs { get; set; } = 45.0; // 90 ms RTT
            public double JitterHalfRangeMs { get; set; } = 7.5; // +-15 ms RTT jitter

            public JitteredUdpRelay(IPEndPoint serverEp, int seed)
            {
                _serverEp = serverEp;
                _rng = new Random(seed);
            }

            public IPEndPoint AddClientEndpoint()
            {
                var ch = new Channel();
                _channels.Add(ch);
                return ch.ClientFacingEp;
            }

            private double SampleOneWayMs()
            {
                if (!JitterEnabled) return 0.0;
                return MeanOneWayMs + (_rng.NextDouble() * 2.0 - 1.0) * JitterHalfRangeMs;
            }

            public void Pump(double nowSimMs)
            {
                for (int c = 0; c < _channels.Count; c++)
                {
                    var ch = _channels[c];
                    // One shared burst jitter sample per pump tick so back-to-back same-tick datagrams
                    // (e.g. CorePvs + SpectatorOrbitHalf emitted together) experience realistic network jitter
                    // rather than 50% intra-tick inversion; still allow occasional (~4%) out-of-order packets.
                    double upDelay = SampleOneWayMs();
                    while (ch.ProxyToClient.Available > 0)
                    {
                        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        int n = ch.ProxyToClient.ReceiveFrom(_buf, ref from);
                        ch.ClientEp = from;
                        double d = JitterEnabled && _rng.NextDouble() < 0.04 ? SampleOneWayMs() : upDelay;
                        ch.Uplink.Add((nowSimMs + d, _buf.AsSpan(0, n).ToArray()));
                    }
                    double downDelay = SampleOneWayMs();
                    while (ch.ProxyToServer.Available > 0)
                    {
                        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        int n = ch.ProxyToServer.ReceiveFrom(_buf, ref from);
                        double d = JitterEnabled && _rng.NextDouble() < 0.04 ? SampleOneWayMs() : downDelay;
                        ch.Downlink.Add((nowSimMs + d, _buf.AsSpan(0, n).ToArray()));
                    }

                    for (int i = 0; i < ch.Uplink.Count;)
                    {
                        if (ch.Uplink[i].DeliverMs <= nowSimMs)
                        {
                            ch.ProxyToServer.SendTo(ch.Uplink[i].Data, _serverEp);
                            ch.Uplink.RemoveAt(i);
                        }
                        else
                        {
                            i++;
                        }
                    }

                    if (ch.ClientEp is not null)
                    {
                        for (int i = 0; i < ch.Downlink.Count;)
                        {
                            if (ch.Downlink[i].DeliverMs <= nowSimMs)
                            {
                                ch.ProxyToClient.SendTo(ch.Downlink[i].Data, ch.ClientEp);
                                ch.Downlink.RemoveAt(i);
                            }
                            else
                            {
                                i++;
                            }
                        }
                    }
                }
            }

            public void Dispose()
            {
                for (int i = 0; i < _channels.Count; i++)
                {
                    _channels[i].Dispose();
                }
                _channels.Clear();
            }
        }

        private readonly record struct ContinuityMetrics(
            int SampleCount,
            float MaxStepPx,
            float MaxD2Px,
            int MaxD2FrameIdx,
            float P99D2Px,
            float MaxUpwardReversalPx,
            int MaxUpwardRevFrameIdx,
            int MaxConsecutiveStallFrames);

        private sealed class ScreenSeries
        {
            private readonly List<(Vector2 Px, bool HighDescent, string? Tag)> _samples = new(2048);

            public void Add(Vector2 screenPx, bool highDescent = false, string? tag = null)
            {
                _samples.Add((screenPx, highDescent, tag));
            }

            public int Count => _samples.Count;
            public string? GetTag(int idx) => (idx >= 0 && idx < _samples.Count) ? _samples[idx].Tag : null;

            public ContinuityMetrics ComputeMetrics()
            {
                if (_samples.Count < 3)
                {
                    return new ContinuityMetrics(_samples.Count, 0f, 0f, -1, 0f, 0f, -1, 0);
                }

                float maxStep = 0f;
                float maxD2 = 0f;
                int maxD2Idx = -1;
                float maxUpwardRev = 0f;
                int maxUpRevIdx = -1;
                int curStall = 0;
                int maxStall = 0;
                var d2List = new List<float>(_samples.Count - 2);

                for (int i = 1; i < _samples.Count; i++)
                {
                    Vector2 dp = _samples[i].Px - _samples[i - 1].Px;
                    float step = dp.Length();
                    if (step > maxStep) maxStep = step;

                    if (_samples[i].HighDescent && _samples[i - 1].HighDescent)
                    {
                        // In 1080p screen coords +Y is downward; upward bounce during falling descent has dp.Y < 0
                        if (dp.Y < 0f && -dp.Y > maxUpwardRev)
                        {
                            maxUpwardRev = -dp.Y;
                            maxUpRevIdx = i;
                        }
                        if (MathF.Abs(dp.Y) < 1e-4f)
                        {
                            curStall++;
                            if (curStall > maxStall) maxStall = curStall;
                        }
                        else
                        {
                            curStall = 0;
                        }
                    }
                    else
                    {
                        curStall = 0;
                    }
                }

                for (int i = 1; i < _samples.Count - 1; i++)
                {
                    Vector2 d2 = _samples[i + 1].Px - 2f * _samples[i].Px + _samples[i - 1].Px;
                    float mag = d2.Length();
                    if (mag > maxD2)
                    {
                        maxD2 = mag;
                        maxD2Idx = i;
                    }
                    d2List.Add(mag);
                }

                d2List.Sort();
                int p99Idx = Math.Clamp((int)Math.Floor((d2List.Count - 1) * 0.99), 0, d2List.Count - 1);
                return new ContinuityMetrics(_samples.Count, maxStep, maxD2, maxD2Idx, d2List[p99Idx], maxUpwardRev, maxUpRevIdx, maxStall);
            }
        }

        private static bool PumpUntil(
            ServerMatchHost host,
            JitteredUdpRelay relay,
            RemoteArenaSession[] clients,
            Func<bool> predicate,
            ref double nowSimMs,
            int maxIterations = 240)
        {
            for (int iter = 0; iter < maxIterations; iter++)
            {
                if (predicate()) return true;
                nowSimMs += 16.6666667;
                relay.Pump(nowSimMs);
                host.StepOnce((long)Math.Round(nowSimMs));
                relay.Pump(nowSimMs);
                for (int i = 0; i < clients.Length; i++)
                {
                    clients[i].PumpNetwork((long)Math.Round(nowSimMs));
                }
                Thread.Sleep(1);
            }
            return predicate();
        }

        private static void ParkOtherContendersAway(ArenaSession session, params int[] excludeSlots)
        {
            var excluded = new HashSet<int>(excludeSlots);
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                if (excluded.Contains(i)) continue;
                session.State.OrbitalDrop.CancelContenderPod(i, emitEvent: false);
                session.SetContenderPose(i, 360f + i * 14f, 360f, 0f);
                session.State.Contenders[i].Lifecycle = ContenderLifecycle.Eliminated;
                session.State.Contenders[i].Grid.ApplyReplicatedDamage(0, 0, 0f, 0f, 0f, session.State.Contenders[i].Grid.HitSequence + 1);
            }
        }

        [Fact]
        public void LocalDropPod_DescentRetroAndTouchdown_SoloAndJittered20HzMp_ContinuousScreenDerivatives()
        {
            int[] renderRates = { 73, 144 };

            foreach (int renderHz in renderRates)
            {
                RunLocalDropSolo(renderHz);
                RunLocalDropJitteredMp(renderHz);
            }
        }

        private void RunLocalDropSolo(int renderHz)
        {
            using var session = new LocalArenaSession(seed: 42, ArenaMapKind.Desert, callsign: "DropSolo", skipInitialDrop: false);
            ParkOtherContendersAway(session.Inner, 0);

            // Launch a clean contender drop pod directly over open desert terrain at (0, 0)
            var local = session.LocalContender;
            session.Inner.State.OrbitalDrop.LaunchContenderPod(
                local,
                waveIndex: 0,
                targetX: 0f,
                targetZ: 0f,
                yaw: 0f,
                session.Inner.QueryDropSurface,
                isRespawn: false);
            local.SnapPreviousPose();

            var pod = session.ActivePods.First(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == 0);
            float groundY = session.ViewState.Terrain.SampleHeight(0f, 240f);
            Vector3 groundBeacon = new(0f, groundY + 12f, 240f);

            var rigState = default(FollowCameraRigState);
            rigState.Reset(34f * (MathF.PI / 180f), initialPodBlend: 1.0f);
            var juice = new CameraJuiceState();
            var simEvents = new List<ISimEvent>(32);

            double dtRender = 1.0 / renderHz;
            double simAccum = 0.0;
            bool touchedDown = false;
            double postTouchSec = 0.0;
            float maxParityPx = 0f;
            var podSeries = new ScreenSeries();
            var beaconSeries = new ScreenSeries();

            for (int frame = 0; frame < renderHz * 16 && postTouchSec < 0.6; frame++)
            {
                simAccum += dtRender;
                while (simAccum >= ArenaSession.FixedDt)
                {
                    var input = new PlayerInput(
                        Throttle: local.IsInDropPod ? 0.35f : 0f,
                        Steer: 0f,
                        AimWorldX: 0f,
                        AimWorldZ: 120f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false);
                    session.SubmitLocalInput(in input, isPhysicsTick: true);
                    simAccum -= ArenaSession.FixedDt;
                }

                float alpha = (float)(simAccum / ArenaSession.FixedDt);
                session.BeginRenderFrame(dtRender, alpha);
                simEvents.Clear();
                session.DrainSimEvents(simEvents);

                if (!touchedDown && local.Lifecycle == ContenderLifecycle.Active)
                {
                    touchedDown = true;
                }
                if (touchedDown)
                {
                    postTouchSec += dtRender;
                }

                var (cPos, _, cVel) = session.GetInterpolatedContenderPose(0, alpha);
                OrbitalPodPhase phase = pod.Phase;
                juice.Update(
                    (float)dtRender,
                    local.Speed,
                    isVtol: false,
                    isInDropPod: local.IsInDropPod,
                    podPhase: phase);

                var rigInput = new FollowCameraInput(
                    ContenderPos: cPos,
                    IsInDropPod: local.IsInDropPod,
                    ChassisId: local.Grid.Spec.Id,
                    HalfWidth: local.Grid.Spec.HalfWidth,
                    HalfHeight: local.Grid.Spec.HalfHeight,
                    HalfLength: local.Grid.Spec.HalfLength,
                    CameraYawRad: 0f,
                    CameraZoom: 1.0f,
                    TargetActivePitchRad: 12f * (MathF.PI / 180f),
                    FovDeg: CameraJuiceState.BaseFovDeg + juice.FovOffsetDeg,
                    Dt: (float)dtRender);
                var camPose = ClientCameraRigMath.ComputeFollowCameraPose(
                    in rigInput,
                    ref rigState,
                    sampleTerrainHeight: session.ViewState.Terrain.SampleHeight);

                Vector3 trackedPos = cPos;
                if (local.IsInDropPod && session.TryGetInterpolatedPodPose(pod.PodId, alpha, out var podPos, out _, out _))
                {
                    Vector3 podCenter = new(podPos.X, podPos.Y + local.Grid.Spec.HalfHeight, podPos.Z);
                    Assert.True(ClientCameraRigMath.PerspectiveProject1080p(podCenter, in camPose, out var podPx, out _));
                    Assert.True(ClientCameraRigMath.PerspectiveProject1080p(cPos, in camPose, out var camTrackedPx, out _));
                    float parity = Vector2.Distance(podPx, camTrackedPx);
                    if (parity > maxParityPx) maxParityPx = parity;
                    trackedPos = podCenter;
                }

                // Skip first 2 warmup frames while initial rig state settles
                if (frame >= 2)
                {
                    Assert.True(ClientCameraRigMath.PerspectiveProject1080p(trackedPos, in camPose, out var targetPx, out _));
                    podSeries.Add(targetPx);

                    if (ClientCameraRigMath.PerspectiveProject1080p(groundBeacon, in camPose, out var beaconPx, out bool inFront) && inFront)
                    {
                        beaconSeries.Add(beaconPx, false, $"f={frame} lc={local.Lifecycle} podY={cPos.Y:F2} pitch={rigState.CameraPitchRad:F3} fov={camPose.FovDeg:F2} blend={rigState.OrbitalPodCamBlend:F3}");
                    }
                }
            }

            Assert.True(touchedDown, $"Solo {renderHz}Hz drop pod did not touch down.");
            var podM = podSeries.ComputeMetrics();
            var beaconM = beaconSeries.ComputeMetrics();
            _output.WriteLine($"[Solo {renderHz}Hz LocalDrop] frames={podM.SampleCount} parityMax={maxParityPx:F3}px " +
                $"podMaxD2={podM.MaxD2Px:F3}px/f2 podP99D2={podM.P99D2Px:F3}px/f2 " +
                $"beaconMaxD2={beaconM.MaxD2Px:F3}px/f2 beaconP99D2={beaconM.P99D2Px:F3}px/f2");

            Assert.True(maxParityPx <= 0.5f, $"Solo {renderHz}Hz pod mesh vs contender parity {maxParityPx:F3}px > 0.5px");
            Assert.True(podM.MaxD2Px <= 8.0f, $"Solo {renderHz}Hz pod max |d2p| {podM.MaxD2Px:F3} > 8.0 px/frame^2");
            Assert.True(podM.P99D2Px <= 2.0f, $"Solo {renderHz}Hz pod p99 |d2p| {podM.P99D2Px:F3} > 2.0 px/frame^2");
            Assert.True(beaconM.MaxD2Px <= 8.0f, $"Solo {renderHz}Hz ground beacon max |d2p| {beaconM.MaxD2Px:F3} > 8.0 px/frame^2 (camera jump!)");
            Assert.True(beaconM.P99D2Px <= 2.0f, $"Solo {renderHz}Hz ground beacon p99 |d2p| {beaconM.P99D2Px:F3} > 2.0 px/frame^2");
        }

        private void RunLocalDropJitteredMp(int renderHz)
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
            using var relay = new JitteredUdpRelay(new IPEndPoint(IPAddress.Loopback, host.BoundPort), seed: 1000 + renderHz);
            var clientEp = relay.AddClientEndpoint();
            using var client = new RemoteArenaSession(clientEp, "DropMP");

            double nowSimMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(PumpUntil(host, relay, new[] { client }, () => client.IsJoined, ref nowSimMs, 300), "MP client failed to join.");

            int slot = client.LocalContenderId;
            ParkOtherContendersAway(host.Session, slot);

            // Launch fresh orbital drop pod on authoritative server
            var serverContender = host.Session.State.Contenders[slot];
            host.Session.State.OrbitalDrop.LaunchContenderPod(
                serverContender,
                waveIndex: 1,
                targetX: 0f,
                targetZ: 0f,
                yaw: 0f,
                host.Session.QueryDropSurface,
                isRespawn: false);
            serverContender.SnapPreviousPose();

            // Wait cleanly until client receives Deploying state and local pod before turning on 90ms+-15ms jitter + 33% drop
            Assert.True(PumpUntil(
                host,
                relay,
                new[] { client },
                () => client.LocalContender.IsInDropPod &&
                      client.ActivePods.Any(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == slot),
                ref nowSimMs,
                180), "MP client did not receive launched local drop pod.");

            relay.JitterEnabled = true;
            int latestRxCount = 0;
            client.DebugInboundLatestDropFilter = payload =>
                payload.Length > 0 &&
                (LatestPacketKind)payload[0] == LatestPacketKind.CorePvs &&
                (++latestRxCount % 3) == 0; // 33% CorePvs drop -> 20 Hz effective

            var local = client.LocalContender;
            float groundY = client.ViewState.Terrain.SampleHeight(0f, 240f);
            Vector3 groundBeacon = new(0f, groundY + 12f, 240f);

            var rigState = default(FollowCameraRigState);
            rigState.Reset(34f * (MathF.PI / 180f), initialPodBlend: 1.0f);
            var juice = new CameraJuiceState();
            var simEvents = new List<ISimEvent>(32);

            double dtRender = 1.0 / renderHz;
            double simAccum = 0.0;
            bool touchedDown = false;
            double postTouchSec = 0.0;
            float maxParityPx = 0f;
            var podSeries = new ScreenSeries();
            var beaconSeries = new ScreenSeries();

            for (int frame = 0; frame < renderHz * 16 && postTouchSec < 0.6; frame++)
            {
                simAccum += dtRender;
                while (simAccum >= ArenaSession.FixedDt)
                {
                    nowSimMs += ArenaSession.FixedDt * 1000.0;
                    var input = new PlayerInput(
                        Throttle: local.IsInDropPod ? 0.30f : 0f,
                        Steer: 0f,
                        AimWorldX: 0f,
                        AimWorldZ: 120f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false);
                    client.SubmitLocalInput(in input, isPhysicsTick: true);
                    relay.Pump(nowSimMs);
                    host.StepOnce((long)Math.Round(nowSimMs));
                    relay.Pump(nowSimMs);
                    simAccum -= ArenaSession.FixedDt;
                }

                float alpha = (float)(simAccum / ArenaSession.FixedDt);
                relay.Pump(nowSimMs);
                client.BeginRenderFrame(dtRender, alpha);
                simEvents.Clear();
                client.DrainSimEvents(simEvents);

                if (!touchedDown && local.Lifecycle == ContenderLifecycle.Active)
                {
                    touchedDown = true;
                }
                if (touchedDown)
                {
                    postTouchSec += dtRender;
                }

                var (cPos, _, _) = client.GetInterpolatedContenderPose(slot, alpha);
                OrbitalPod? localPod = null;
                for (int i = 0; i < client.ActivePods.Count; i++)
                {
                    if (client.ActivePods[i].PodKind == OrbitalPodKind.Contender && client.ActivePods[i].ContenderId == slot)
                    {
                        localPod = client.ActivePods[i];
                        break;
                    }
                }

                juice.Update(
                    (float)dtRender,
                    local.Speed,
                    isVtol: false,
                    isInDropPod: local.IsInDropPod,
                    podPhase: localPod?.Phase ?? OrbitalPodPhase.Freefall);

                var rigInput = new FollowCameraInput(
                    ContenderPos: cPos,
                    IsInDropPod: local.IsInDropPod,
                    ChassisId: local.Grid.Spec.Id,
                    HalfWidth: local.Grid.Spec.HalfWidth,
                    HalfHeight: local.Grid.Spec.HalfHeight,
                    HalfLength: local.Grid.Spec.HalfLength,
                    CameraYawRad: 0f,
                    CameraZoom: 1.0f,
                    TargetActivePitchRad: 12f * (MathF.PI / 180f),
                    FovDeg: CameraJuiceState.BaseFovDeg + juice.FovOffsetDeg,
                    Dt: (float)dtRender);
                var camPose = ClientCameraRigMath.ComputeFollowCameraPose(
                    in rigInput,
                    ref rigState,
                    sampleTerrainHeight: client.ViewState.Terrain.SampleHeight);

                Vector3 trackedPos = cPos;
                if (local.IsInDropPod && localPod is not null &&
                    client.TryGetInterpolatedPodPose(localPod.PodId, alpha, out var podPos, out _, out _))
                {
                    Vector3 podCenter = new(podPos.X, podPos.Y + local.Grid.Spec.HalfHeight, podPos.Z);
                    Assert.True(ClientCameraRigMath.PerspectiveProject1080p(podCenter, in camPose, out var podPx, out _));
                    Assert.True(ClientCameraRigMath.PerspectiveProject1080p(cPos, in camPose, out var camTrackedPx, out _));
                    float parity = Vector2.Distance(podPx, camTrackedPx);
                    if (parity > maxParityPx) maxParityPx = parity;
                    trackedPos = podCenter;
                }

                // Skip initial 10 frames (~100ms) while initial half-RTT EMA locks after enabling jitter
                if (frame >= Math.Max(10, renderHz / 6))
                {
                    Assert.True(ClientCameraRigMath.PerspectiveProject1080p(trackedPos, in camPose, out var targetPx, out _));
                    podSeries.Add(targetPx);

                    if (ClientCameraRigMath.PerspectiveProject1080p(groundBeacon, in camPose, out var beaconPx, out bool inFront) && inFront)
                    {
                        beaconSeries.Add(beaconPx, false, $"f={frame} lc={local.Lifecycle} podY={cPos.Y:F2} camY={camPose.Position.Y:F2} err={client.CurrentPredictionError.Length():F3} phase={(localPod?.Phase.ToString() ?? "None")} fov={camPose.FovDeg:F2} rx={latestRxCount} t={client.ViewState.Time:F3}");
                    }
                }
            }

            Assert.True(touchedDown, $"MP {renderHz}Hz local drop pod did not touch down.");
            Assert.True(latestRxCount >= 40, $"Expected >= 40 received CorePvs packets under 20 Hz MP, got {latestRxCount}");

            var podM = podSeries.ComputeMetrics();
            var beaconM = beaconSeries.ComputeMetrics();
            _output.WriteLine($"[MP-20Hz {renderHz}Hz LocalDrop] frames={podM.SampleCount} rx={latestRxCount} parityMax={maxParityPx:F3}px " +
                $"podMaxD2={podM.MaxD2Px:F3}px/f2 podP99D2={podM.P99D2Px:F3}px/f2 " +
                $"beaconMaxD2={beaconM.MaxD2Px:F3}@{beaconM.MaxD2FrameIdx} beaconP99D2={beaconM.P99D2Px:F3}px/f2");
            if (beaconM.MaxD2Px > 8.0f)
            {
                for (int k = Math.Max(0, beaconM.MaxD2FrameIdx - 3); k <= Math.Min(beaconSeries.Count - 1, beaconM.MaxD2FrameIdx + 3); k++)
                {
                    _output.WriteLine($"  beacon[{k}]: {beaconSeries.GetTag(k)}");
                }
            }

            Assert.True(maxParityPx <= 0.5f, $"MP {renderHz}Hz local pod mesh vs camera parity {maxParityPx:F3}px > 0.5px");
            Assert.True(podM.MaxD2Px <= 8.0f, $"MP {renderHz}Hz local pod max |d2p| {podM.MaxD2Px:F3} > 8.0 px/frame^2");
            Assert.True(podM.P99D2Px <= 2.0f, $"MP {renderHz}Hz local pod p99 |d2p| {podM.P99D2Px:F3} > 2.0 px/frame^2");
            Assert.True(beaconM.MaxD2Px <= 8.0f, $"MP {renderHz}Hz ground beacon max |d2p| {beaconM.MaxD2Px:F3} > 8.0 px/frame^2 (camera jump!)");
            Assert.True(beaconM.P99D2Px <= 2.0f, $"MP {renderHz}Hz ground beacon p99 |d2p| {beaconM.P99D2Px:F3} > 2.0 px/frame^2");
        }

        [Fact]
        public void RemoteContenderAndSupplyPods_Jittered20HzMp_MonotoneDescentAndHudParity()
        {
            int[] renderRates = { 73, 144 };
            foreach (int renderHz in renderRates)
            {
                RunRemoteContenderAndSupplyPods(renderHz);
            }
        }

        private void RunRemoteContenderAndSupplyPods(int renderHz)
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
            using var relay = new JitteredUdpRelay(new IPEndPoint(IPAddress.Loopback, host.BoundPort), seed: 2000 + renderHz);
            var epA = relay.AddClientEndpoint();
            var epB = relay.AddClientEndpoint();

            using var clientA = new RemoteArenaSession(epA, "ObserverA");
            using var clientB = new RemoteArenaSession(epB, "DropperB");

            double nowSimMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(PumpUntil(host, relay, new[] { clientA, clientB }, () => clientA.IsJoined && clientB.IsJoined, ref nowSimMs, 320),
                "Both MP clients failed to join.");

            int slotA = clientA.LocalContenderId;
            int slotB = clientB.LocalContenderId;
            ParkOtherContendersAway(host.Session, slotA, slotB);

            // Park observer A Active at (0, groundY, -180) looking straight +Z toward the drop zone at (0, *, 0)
            host.Session.State.OrbitalDrop.CancelContenderPod(slotA, emitEvent: false);
            host.Session.State.Contenders[slotA].Lifecycle = ContenderLifecycle.Active;
            host.Session.SetContenderPose(slotA, 0f, -180f, 0f);

            // Launch remote contender B drop pod at (0, 0) and a Supply/Gear drop pod at (18, 0)
            var serverB = host.Session.State.Contenders[slotB];
            host.Session.State.OrbitalDrop.LaunchContenderPod(
                serverB,
                waveIndex: 1,
                targetX: 0f,
                targetZ: 0f,
                yaw: 0f,
                host.Session.QueryDropSurface,
                isRespawn: false);
            serverB.SnapPreviousPose();

            var serverSupply = host.Session.State.OrbitalDrop.LaunchGearPod(
                waveIndex: 1,
                targetX: 18f,
                targetZ: 0f,
                chassis: null,
                module: Catalog.Autocannon,
                host.Session.QueryDropSurface);
            int supplyPodId = serverSupply.PodId;

            // Pump a few frames so observer A sees both pods and populates initial timeline before enabling 20Hz jitter
            Assert.True(PumpUntil(
                host,
                relay,
                new[] { clientA, clientB },
                () => clientA.IsContenderVisible(slotB) &&
                      clientA.ActivePods.Any(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == slotB) &&
                      clientA.ActivePods.Any(p => p.PodId == supplyPodId),
                ref nowSimMs,
                200), "Observer A did not receive remote contender B pod and supply pod.");

            relay.JitterEnabled = true;
            int rxCountA = 0;
            clientA.DebugInboundLatestDropFilter = payload =>
                payload.Length > 0 &&
                (LatestPacketKind)payload[0] == LatestPacketKind.CorePvs &&
                (++rxCountA % 3) == 0; // 33% CorePvs drop -> 20 Hz effective

            float obsGroundY = clientA.ViewState.Terrain.SampleHeight(0f, -180f);
            Vector3 obsCamPos = new(0f, obsGroundY + 12f, -180f);
            Vector3 obsTarget = new(6f, obsGroundY + 90f, 0f);
            Vector3 obsLook = Vector3.Normalize(obsTarget - obsCamPos);
            Vector3 obsRight = Vector3.Normalize(Vector3.Cross(obsLook, Vector3.UnitY));
            var obsCam = new CameraPose(obsCamPos, obsTarget, obsLook, obsRight, 72f, ClientCameraRigMath.NearPlane, ClientCameraRigMath.FarPlane);

            double dtRender = 1.0 / renderHz;
            double simAccum = 0.0;
            bool bTouchedDown = false;
            double postTouchSec = 0.0;
            float maxHudMeshParityPx = 0f;
            int paritySamples = 0;
            var remotePodBSeries = new ScreenSeries();
            var supplyPodSeries = new ScreenSeries();

            for (int frame = 0; frame < renderHz * 16 && postTouchSec < 0.5; frame++)
            {
                simAccum += dtRender;
                while (simAccum >= ArenaSession.FixedDt)
                {
                    nowSimMs += ArenaSession.FixedDt * 1000.0;
                    var idleA = new PlayerInput(0f, 0f, 0f, 0f, false, false, false);
                    var steerB = new PlayerInput(0.25f, 0f, 0f, 120f, false, false, false);
                    clientA.SubmitLocalInput(in idleA, isPhysicsTick: true);
                    clientB.SubmitLocalInput(in steerB, isPhysicsTick: true);
                    relay.Pump(nowSimMs);
                    host.StepOnce((long)Math.Round(nowSimMs));
                    relay.Pump(nowSimMs);
                    simAccum -= ArenaSession.FixedDt;
                }

                float alpha = (float)(simAccum / ArenaSession.FixedDt);
                relay.Pump(nowSimMs);
                clientA.BeginRenderFrame(dtRender, alpha);
                clientB.BeginRenderFrame(dtRender, alpha);

                var remoteBState = clientA.ViewState.Contenders[slotB];
                if (!bTouchedDown && remoteBState.Lifecycle == ContenderLifecycle.Active)
                {
                    bTouchedDown = true;
                }
                if (bTouchedDown)
                {
                    postTouchSec += dtRender;
                }

                // Warm up 12 frames so Hermite timeline has >= 3 bracketing samples under 85 ms interp delay
                if (frame < Math.Max(12, renderHz / 5))
                {
                    continue;
                }

                var (hudBPos, _, hudBVel) = clientA.GetInterpolatedContenderPose(slotB, alpha);
                OrbitalPod? podB = null;
                for (int i = 0; i < clientA.ActivePods.Count; i++)
                {
                    if (clientA.ActivePods[i].PodKind == OrbitalPodKind.Contender && clientA.ActivePods[i].ContenderId == slotB)
                    {
                        podB = clientA.ActivePods[i];
                        break;
                    }
                }

                Vector3 projectedB = hudBPos;
                if (podB is not null && clientA.TryGetInterpolatedPodPose(podB.PodId, alpha, out var podBPos, out _, out _))
                {
                    Vector3 podBCenter = new(podBPos.X, podBPos.Y + remoteBState.Grid.Spec.HalfHeight, podBPos.Z);
                    if (ClientCameraRigMath.PerspectiveProject1080p(podBCenter, in obsCam, out var podBPx, out bool podInFront) &&
                        ClientCameraRigMath.PerspectiveProject1080p(hudBPos, in obsCam, out var hudBPx, out bool hudInFront) &&
                        podInFront && hudInFront)
                    {
                        float parity = Vector2.Distance(podBPx, hudBPx);
                        if (parity > maxHudMeshParityPx) maxHudMeshParityPx = parity;
                        paritySamples++;
                    }
                    projectedB = podBCenter;
                }

                if (ClientCameraRigMath.PerspectiveProject1080p(projectedB, in obsCam, out var bPx, out bool bInFront) && bInFront)
                {
                    bool highDescent = !bTouchedDown && hudBVel.Y < -20f;
                    remotePodBSeries.Add(bPx, highDescent, $"f={frame} y={projectedB.Y:F2} vy={hudBVel.Y:F1} lc={remoteBState.Lifecycle} pod={(podB is not null)} t={clientA.ViewState.Time:F3}");
                }

                if (clientA.TryGetInterpolatedPodPose(supplyPodId, alpha, out var supPos, out _, out var supVel) &&
                    ClientCameraRigMath.PerspectiveProject1080p(supPos, in obsCam, out var supPx, out bool supInFront) && supInFront)
                {
                    supplyPodSeries.Add(supPx, highDescent: supVel.Y < -20f);
                }
            }

            Assert.True(bTouchedDown, $"Remote contender B ({renderHz}Hz) did not complete touchdown.");
            Assert.True(paritySamples >= 40, $"Expected >= 40 HUD-vs-mesh parity frames, got {paritySamples}");

            var bMetrics = remotePodBSeries.ComputeMetrics();
            var supMetrics = supplyPodSeries.ComputeMetrics();
            _output.WriteLine($"[RemotePods {renderHz}Hz] paritySamples={paritySamples} parityMax={maxHudMeshParityPx:F3}px " +
                $"remoteB(n={bMetrics.SampleCount}, maxD2={bMetrics.MaxD2Px:F3}@{bMetrics.MaxD2FrameIdx}[{remotePodBSeries.GetTag(bMetrics.MaxD2FrameIdx)}], p99D2={bMetrics.P99D2Px:F3}, maxUpRev={bMetrics.MaxUpwardReversalPx:F3}@{bMetrics.MaxUpwardRevFrameIdx}[{remotePodBSeries.GetTag(bMetrics.MaxUpwardRevFrameIdx)}], maxStall={bMetrics.MaxConsecutiveStallFrames}) " +
                $"supply(n={supMetrics.SampleCount}, maxD2={supMetrics.MaxD2Px:F3}, p99D2={supMetrics.P99D2Px:F3}, maxUpRev={supMetrics.MaxUpwardReversalPx:F3})");
            if (bMetrics.MaxConsecutiveStallFrames > 1)
            {
                for (int k = Math.Max(0, bMetrics.MaxD2FrameIdx - 8); k <= Math.Min(remotePodBSeries.Count - 1, bMetrics.MaxD2FrameIdx + 3); k++)
                {
                    _output.WriteLine($"  remoteB[{k}]: {remotePodBSeries.GetTag(k)}");
                }
            }

            Assert.True(maxHudMeshParityPx <= 0.5f, $"Remote pod B HUD vs Mesh parity {maxHudMeshParityPx:F3}px > 0.5px");
            Assert.True(bMetrics.MaxUpwardReversalPx <= 1.5f, $"Remote pod B upward bounce {bMetrics.MaxUpwardReversalPx:F3}px > 1.5px during descent");
            Assert.True(bMetrics.MaxConsecutiveStallFrames <= 1, $"Remote pod B stalled {bMetrics.MaxConsecutiveStallFrames} frames (timeline starvation!)");
            Assert.True(bMetrics.MaxD2Px <= 12.0f, $"Remote pod B max |d2p| {bMetrics.MaxD2Px:F3} > 12.0 px/frame^2");
            Assert.True(bMetrics.P99D2Px <= 2.0f, $"Remote pod B p99 |d2p| {bMetrics.P99D2Px:F3} > 2.0 px/frame^2");
            Assert.True(supMetrics.SampleCount >= 30, $"Expected >= 30 supply pod samples, got {supMetrics.SampleCount}");
            Assert.True(supMetrics.MaxD2Px <= 8.0f, $"Supply pod max |d2p| {supMetrics.MaxD2Px:F3} > 8.0 px/frame^2");
            Assert.True(supMetrics.P99D2Px <= 2.0f, $"Supply pod p99 |d2p| {supMetrics.P99D2Px:F3} > 2.0 px/frame^2");
        }

        [Fact]
        public void ActiveMechWalkSprintTurn_Async144HzAndJittered20HzMp_ContinuousScreenDerivatives()
        {
            ChassisSpec[] chassisList = { Catalog.Jackal, Catalog.Paladin };
            foreach (var spec in chassisList)
            {
                RunActiveMechSolo144Hz(spec);
                RunActiveMechJittered20HzMp144Hz(spec);
            }
        }

        private void RunActiveMechSolo144Hz(ChassisSpec spec)
        {
            using var session = new LocalArenaSession(seed: 42, ArenaMapKind.Desert, callsign: "ActiveSolo", skipInitialDrop: true);
            ParkOtherContendersAway(session.Inner, 0);
            session.Inner.SetContenderPose(0, 0f, -40f, 0f);
            session.Inner.State.SpawnChassisDrop(0f, -40f, spec);
            Assert.True(session.Inner.TrySwapNearbyChassis(0));

            // Settle 20 ticks on flat terrain
            for (int t = 0; t < 20; t++)
            {
                session.SubmitLocalInput(new PlayerInput(0f, 0f, 0f, 80f, false, false, false), true);
            }

            const int renderHz = 144;
            double dtRender = 1.0 / renderHz;
            double simAccum = 0.0;
            float yaw = 0f;
            var rigState = default(FollowCameraRigState);
            rigState.Reset(12f * (MathF.PI / 180f), initialPodBlend: 0f);

            float pylonY = session.ViewState.Terrain.SampleHeight(0f, 0f);
            Vector3 pylon = new(0f, pylonY + 4f, 0f);
            var pylonSeries = new ScreenSeries();

            for (int frame = 0; frame < renderHz * 2; frame++)
            {
                yaw += 0.28f * (float)dtRender;
                simAccum += dtRender;
                while (simAccum >= ArenaSession.FixedDt)
                {
                    float aimX = MathF.Sin(yaw) * 120f;
                    float aimZ = MathF.Cos(yaw) * 120f;
                    var input = new PlayerInput(
                        Throttle: 1.0f,
                        Steer: 0.25f,
                        AimWorldX: session.LocalContender.X + aimX,
                        AimWorldZ: session.LocalContender.Z + aimZ,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false);
                    session.SubmitLocalInput(in input, isPhysicsTick: true);
                    simAccum -= ArenaSession.FixedDt;
                }

                float alpha = (float)(simAccum / ArenaSession.FixedDt);
                session.BeginRenderFrame(dtRender, alpha);
                var (cPos, _, _) = session.GetInterpolatedContenderPose(0, alpha);
                var rigInput = new FollowCameraInput(
                    ContenderPos: cPos,
                    IsInDropPod: false,
                    ChassisId: session.LocalContender.Grid.Spec.Id,
                    HalfWidth: spec.HalfWidth,
                    HalfHeight: spec.HalfHeight,
                    HalfLength: spec.HalfLength,
                    CameraYawRad: yaw,
                    CameraZoom: 1.0f,
                    TargetActivePitchRad: 12f * (MathF.PI / 180f),
                    FovDeg: CameraJuiceState.BaseFovDeg,
                    Dt: (float)dtRender);
                var camPose = ClientCameraRigMath.ComputeFollowCameraPose(
                    in rigInput,
                    ref rigState,
                    sampleTerrainHeight: session.ViewState.Terrain.SampleHeight);

                if (frame >= 8 && ClientCameraRigMath.PerspectiveProject1080p(pylon, in camPose, out var px, out bool inFront) && inFront)
                {
                    pylonSeries.Add(px);
                }
            }

            var m = pylonSeries.ComputeMetrics();
            _output.WriteLine($"[ActiveSolo 144Hz {spec.Id}] frames={m.SampleCount} pylonMaxD2={m.MaxD2Px:F3}px/f2 pylonP99D2={m.P99D2Px:F3}px/f2");
            Assert.True(m.SampleCount >= 80, $"Expected >= 80 solo active frames for {spec.Id}, got {m.SampleCount}");
            Assert.True(m.MaxD2Px <= 6.0f, $"Solo 144Hz {spec.Id} pylon max |d2p| {m.MaxD2Px:F3} > 6.0 px/frame^2");
            Assert.True(m.P99D2Px <= 1.5f, $"Solo 144Hz {spec.Id} pylon p99 |d2p| {m.P99D2Px:F3} > 1.5 px/frame^2");
        }

        private void RunActiveMechJittered20HzMp144Hz(ChassisSpec spec)
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
            using var relay = new JitteredUdpRelay(new IPEndPoint(IPAddress.Loopback, host.BoundPort), seed: 3000 + spec.Id.Length * 17);
            var epA = relay.AddClientEndpoint();
            var epB = relay.AddClientEndpoint();

            using var clientA = new RemoteArenaSession(epA, "ActiveA");
            using var clientB = new RemoteArenaSession(epB, "RemoteB");

            double nowSimMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(PumpUntil(host, relay, new[] { clientA, clientB }, () => clientA.IsJoined && clientB.IsJoined, ref nowSimMs, 320),
                "Active MP clients failed to join.");

            int slotA = clientA.LocalContenderId;
            int slotB = clientB.LocalContenderId;
            ParkOtherContendersAway(host.Session, slotA, slotB);

            // Place both A and B Active on open desert; swap both to target chassis
            host.Session.State.OrbitalDrop.CancelContenderPod(slotA, emitEvent: false);
            host.Session.State.OrbitalDrop.CancelContenderPod(slotB, emitEvent: false);
            host.Session.State.Contenders[slotA].Lifecycle = ContenderLifecycle.Active;
            host.Session.State.Contenders[slotB].Lifecycle = ContenderLifecycle.Active;
            host.Session.SetContenderPose(slotA, 0f, -45f, 0f);
            host.Session.SetContenderPose(slotB, -18f, 15f, MathF.PI * 0.5f);

            host.Session.State.SpawnChassisDrop(0f, -45f, spec);
            Assert.True(host.Session.TrySwapNearbyChassis(slotA));
            host.Session.State.SpawnChassisDrop(-18f, 15f, spec);
            Assert.True(host.Session.TrySwapNearbyChassis(slotB));

            Assert.True(PumpUntil(
                host,
                relay,
                new[] { clientA, clientB },
                () => clientA.LocalContender.Lifecycle == ContenderLifecycle.Active &&
                      string.Equals(clientA.LocalContender.Grid.Spec.Id, spec.Id, StringComparison.Ordinal) &&
                      clientA.IsContenderVisible(slotB),
                ref nowSimMs,
                160), $"Clients did not settle onto chassis {spec.Id}.");

            // Turn on 90ms +- 15ms jitter and 33% CorePvs packet drop (20 Hz effective)
            relay.JitterEnabled = true;
            int rxCountA = 0;
            clientA.DebugInboundLatestDropFilter = payload =>
                payload.Length > 0 &&
                (LatestPacketKind)payload[0] == LatestPacketKind.CorePvs &&
                (++rxCountA % 3) == 0;

            const int renderHz = 144;
            double dtRender = 1.0 / renderHz;
            double simAccum = 0.0;
            float yaw = 0f;
            var rigState = default(FollowCameraRigState);
            rigState.Reset(12f * (MathF.PI / 180f), initialPodBlend: 0f);

            float pylonY = clientA.ViewState.Terrain.SampleHeight(0f, -5f);
            Vector3 pylon = new(0f, pylonY + 4f, -5f);
            var pylonSeries = new ScreenSeries();
            var remoteSeries = new ScreenSeries();

            for (int frame = 0; frame < (int)(renderHz * 2.5); frame++)
            {
                yaw += 0.14f * (float)dtRender;
                simAccum += dtRender;
                while (simAccum >= ArenaSession.FixedDt)
                {
                    nowSimMs += ArenaSession.FixedDt * 1000.0;
                    var locA = clientA.LocalContender;
                    var inputA = new PlayerInput(
                        Throttle: 0.90f,
                        Steer: 0.22f,
                        AimWorldX: locA.X + MathF.Sin(yaw) * 120f,
                        AimWorldZ: locA.Z + MathF.Cos(yaw) * 120f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false);
                    var locB = clientB.LocalContender;
                    var inputB = new PlayerInput(
                        Throttle: 0.85f,
                        Steer: 0.12f,
                        AimWorldX: locB.X + 120f,
                        AimWorldZ: locB.Z,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false);
                    clientA.SubmitLocalInput(in inputA, isPhysicsTick: true);
                    clientB.SubmitLocalInput(in inputB, isPhysicsTick: true);
                    relay.Pump(nowSimMs);
                    host.StepOnce((long)Math.Round(nowSimMs));
                    relay.Pump(nowSimMs);
                    simAccum -= ArenaSession.FixedDt;
                }

                float alpha = (float)(simAccum / ArenaSession.FixedDt);
                relay.Pump(nowSimMs);
                clientA.BeginRenderFrame(dtRender, alpha);
                clientB.BeginRenderFrame(dtRender, alpha);

                var (cPosA, _, _) = clientA.GetInterpolatedContenderPose(slotA, alpha);
                var rigInput = new FollowCameraInput(
                    ContenderPos: cPosA,
                    IsInDropPod: false,
                    ChassisId: spec.Id,
                    HalfWidth: spec.HalfWidth,
                    HalfHeight: spec.HalfHeight,
                    HalfLength: spec.HalfLength,
                    CameraYawRad: yaw,
                    CameraZoom: 1.0f,
                    TargetActivePitchRad: 12f * (MathF.PI / 180f),
                    FovDeg: CameraJuiceState.BaseFovDeg,
                    Dt: (float)dtRender);
                var camPose = ClientCameraRigMath.ComputeFollowCameraPose(
                    in rigInput,
                    ref rigState,
                    sampleTerrainHeight: clientA.ViewState.Terrain.SampleHeight);

                // Warm up 24 frames (~166ms) so jittered 20Hz queue & timeline reach steady-state
                if (frame < 24)
                {
                    continue;
                }

                if (ClientCameraRigMath.PerspectiveProject1080p(pylon, in camPose, out var pylonPx, out bool pylonInFront) && pylonInFront)
                {
                    pylonSeries.Add(pylonPx);
                }

                var (cPosB, _, _) = clientA.GetInterpolatedContenderPose(slotB, alpha);
                if (ClientCameraRigMath.PerspectiveProject1080p(cPosB, in camPose, out var bPx, out bool bInFront) && bInFront)
                {
                    remoteSeries.Add(bPx, false, $"f={frame} pos=({cPosB.X:F2},{cPosB.Y:F2},{cPosB.Z:F2}) t={clientA.ViewState.Time:F3}");
                }
            }

            var pylonM = pylonSeries.ComputeMetrics();
            var remoteM = remoteSeries.ComputeMetrics();
            _output.WriteLine($"[ActiveMP-20Hz 144Hz {spec.Id}] rx={rxCountA} " +
                $"pylon(n={pylonM.SampleCount}, maxD2={pylonM.MaxD2Px:F3}, p99D2={pylonM.P99D2Px:F3}) " +
                $"remoteB(n={remoteM.SampleCount}, maxD2={remoteM.MaxD2Px:F3}@{remoteM.MaxD2FrameIdx}[{remoteSeries.GetTag(remoteM.MaxD2FrameIdx)}], p99D2={remoteM.P99D2Px:F3})");

            Assert.True(rxCountA >= 35, $"Expected >= 35 received CorePvs packets for {spec.Id}, got {rxCountA}");
            Assert.True(pylonM.SampleCount >= 80, $"Expected >= 80 pylon frames for {spec.Id}, got {pylonM.SampleCount}");
            Assert.True(remoteM.SampleCount >= 80, $"Expected >= 80 remote mech frames for {spec.Id}, got {remoteM.SampleCount}");
            Assert.True(pylonM.MaxD2Px <= 6.0f, $"MP 144Hz {spec.Id} local reconciliation pylon max |d2p| {pylonM.MaxD2Px:F3} > 6.0 px/frame^2");
            Assert.True(pylonM.P99D2Px <= 1.5f, $"MP 144Hz {spec.Id} local reconciliation pylon p99 |d2p| {pylonM.P99D2Px:F3} > 1.5 px/frame^2");
            Assert.True(remoteM.MaxD2Px <= 6.0f, $"MP 144Hz {spec.Id} remote mech max |d2p| {remoteM.MaxD2Px:F3} > 6.0 px/frame^2");
            Assert.True(remoteM.P99D2Px <= 2.0f, $"MP 144Hz {spec.Id} remote mech p99 |d2p| {remoteM.P99D2Px:F3} > 2.0 px/frame^2");
        }
    }
}
