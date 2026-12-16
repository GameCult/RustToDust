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
            public Vector2 GetPx(int idx) => _samples[idx].Px;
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
            using var client = new RemoteArenaSession(clientEp, host.LocalPeerId, "DropMP");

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
            int touchdownSeriesIdx = -1;
            bool injectedServerTouchdownShift = false;
            float touchdownCarriedErr = 0f;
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
                    // Inject a realistic 0.90m lateral server landing clearance shift on the exact tick
                    // before server touchdown so Deploying -> Active CorePvs carries a ~0.9m discrepancy
                    // that MUST blend via _predErrorPos instead of hard-snapping.
                    if (!injectedServerTouchdownShift &&
                        host.Session.State.Contenders[slot].Lifecycle == ContenderLifecycle.Deploying)
                    {
                        var srvPod = host.Session.State.OrbitalDrop.ActivePods.FirstOrDefault(
                            p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == slot);
                        if (srvPod is not null && srvPod.Phase == OrbitalPodPhase.RetroBurn && srvPod.LastAgl < 0.08f)
                        {
                            srvPod.X += 0.90f;
                            host.Session.State.Contenders[slot].X = srvPod.X;
                            injectedServerTouchdownShift = true;
                        }
                    }

                    host.StepOnce((long)Math.Round(nowSimMs));
                    Thread.Sleep(1);
                    relay.Pump(nowSimMs);
                    simAccum -= ArenaSession.FixedDt;
                }

                float alpha = (float)(simAccum / ArenaSession.FixedDt);
                relay.Pump(nowSimMs);
                Thread.Sleep(1);
                client.BeginRenderFrame(dtRender, alpha);
                simEvents.Clear();
                client.DrainSimEvents(simEvents);

                if (!touchedDown && local.Lifecycle == ContenderLifecycle.Active)
                {
                    touchedDown = true;
                    touchdownSeriesIdx = beaconSeries.Count;
                }
                if (touchedDown)
                {
                    if (postTouchSec <= 0.12)
                    {
                        float curErr = client.CurrentPredictionError.Length();
                        if (curErr > touchdownCarriedErr) touchdownCarriedErr = curErr;
                    }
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
            Assert.True(injectedServerTouchdownShift, $"MP {renderHz}Hz test failed to inject pre-touchdown server shift.");
            Assert.True(latestRxCount >= 40, $"Expected >= 40 received CorePvs packets under 20 Hz MP, got {latestRxCount}");

            // Measure tight touchdown transition window [td - 3, td + 3] to prove Deploying -> Active blends without hardSnap or 28->22m pop
            int tdPre = Math.Max(1, touchdownSeriesIdx - 3);
            int tdPost = Math.Min(beaconSeries.Count - 2, touchdownSeriesIdx + 3);
            float tdBeaconMaxD2 = ComputeWindowMaxD2(beaconSeries, tdPre, tdPost);

            var podM = podSeries.ComputeMetrics();
            var beaconM = beaconSeries.ComputeMetrics();
            _output.WriteLine($"[MP-20Hz {renderHz}Hz LocalDrop] frames={podM.SampleCount} rx={latestRxCount} parityMax={maxParityPx:F3}px " +
                $"tdCarriedErr={touchdownCarriedErr:F3}m tdBeaconMaxD2={tdBeaconMaxD2:F3}px/f2 " +
                $"podMaxD2={podM.MaxD2Px:F3}px/f2 podP99D2={podM.P99D2Px:F3}px/f2 " +
                $"beaconMaxD2={beaconM.MaxD2Px:F3}@{beaconM.MaxD2FrameIdx} beaconP99D2={beaconM.P99D2Px:F3}px/f2");

            Assert.True(touchdownCarriedErr >= 0.45f,
                $"MP {renderHz}Hz Deploying->Active wiped _predErrorPos (carried={touchdownCarriedErr:F3}m < 0.45m; hardSnap regressed!)");
            float maxTdBeaconD2 = renderHz >= 144 ? 3.0f : 5.5f;
            Assert.True(tdBeaconMaxD2 <= maxTdBeaconD2,
                $"MP {renderHz}Hz touchdown-window beacon max |d2p| {tdBeaconMaxD2:F3} > {maxTdBeaconD2:F1} px/frame^2 (touchdown hardSnap/pop!)");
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

            using var clientA = new RemoteArenaSession(epA, host.LocalPeerId, "ObserverA");
            using var clientB = new RemoteArenaSession(epB, host.LocalPeerId, "DropperB");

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
            {
                if (payload.Length == 0 || (LatestPacketKind)payload[0] != LatestPacketKind.CorePvs)
                {
                    return false;
                }
                int n = ++rxCountA;
                // 33% CorePvs drop (20 Hz effective) + deterministic 2-consecutive-packet drop burst mid-descent
                // (100 ms gap under 90+-15 ms RTT jitter, catching any regression of InterpDelaySec back to 0.050s)
                return (n % 3) == 0 || n == 80 || n == 81 || n == 190 || n == 191;
            };

            float obsGroundY = clientA.ViewState.Terrain.SampleHeight(0f, -180f);
            Vector3 obsCamPos = new(0f, obsGroundY + 12f, -180f);
            Vector3 obsTarget = new(6f, obsGroundY + 90f, 0f);
            Vector3 obsLook = Vector3.Normalize(obsTarget - obsCamPos);
            Vector3 obsRight = Vector3.Normalize(Vector3.Cross(obsLook, Vector3.UnitY));
            var obsCam = new CameraPose(obsCamPos, obsTarget, obsLook, obsRight, 72f, ClientCameraRigMath.NearPlane, ClientCameraRigMath.FarPlane);

            double dtRender = 1.0 / renderHz;
            double simAccum = 0.0;
            bool bTouchedDown = false;
            int bTouchdownSeriesIdx = -1;
            float minPostTouchY = float.MaxValue;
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
                    Thread.Sleep(1);
                    relay.Pump(nowSimMs);
                    host.StepOnce((long)Math.Round(nowSimMs));
                    Thread.Sleep(1);
                    relay.Pump(nowSimMs);
                    simAccum -= ArenaSession.FixedDt;
                }

                float alpha = (float)(simAccum / ArenaSession.FixedDt);
                relay.Pump(nowSimMs);
                Thread.Sleep(1);
                clientA.BeginRenderFrame(dtRender, alpha);
                clientB.BeginRenderFrame(dtRender, alpha);

                var remoteBState = clientA.ViewState.Contenders[slotB];
                if (!bTouchedDown && remoteBState.Lifecycle == ContenderLifecycle.Active)
                {
                    bTouchedDown = true;
                    bTouchdownSeriesIdx = remotePodBSeries.Count;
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
                if (bTouchedDown && hudBPos.Y < minPostTouchY)
                {
                    minPostTouchY = hudBPos.Y;
                }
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
                    // Monitor stalls and upward reversals across ALL descending frames (including retro-burn), not only vy < -20
                    bool isDescending = !bTouchedDown;
                    remotePodBSeries.Add(bPx, isDescending, $"f={frame} y={projectedB.Y:F2} vy={hudBVel.Y:F1} lc={remoteBState.Lifecycle} pod={(podB is not null)} t={clientA.ViewState.Time:F3}");
                }

                if (clientA.TryGetInterpolatedPodPose(supplyPodId, alpha, out var supPos, out _, out var supVel) &&
                    ClientCameraRigMath.PerspectiveProject1080p(supPos, in obsCam, out var supPx, out bool supInFront) && supInFront)
                {
                    supplyPodSeries.Add(supPx, highDescent: supVel.Y < -20f);
                }
            }

            Assert.True(bTouchedDown, $"Remote contender B ({renderHz}Hz) did not complete touchdown.");
            Assert.True(paritySamples >= 40, $"Expected >= 40 HUD-vs-mesh parity frames, got {paritySamples}");

            // Explicit touchdown window [t_td - 0.15s, t_td + 0.25s] catches tracker.SnapNext = true timeline clears!
            int tdWinStart = Math.Max(1, bTouchdownSeriesIdx - (int)(renderHz * 0.15));
            int tdWinEnd = Math.Min(remotePodBSeries.Count - 2, bTouchdownSeriesIdx + (int)(renderHz * 0.25));
            float remoteBTdMaxD2 = ComputeWindowMaxD2(remotePodBSeries, tdWinStart, tdWinEnd);

            var remoteBFinal = clientA.ViewState.Contenders[slotB];
            float tdGroundY = clientA.ViewState.Terrain.SampleHeight(remoteBFinal.X, remoteBFinal.Z);
            float minAllowedY = tdGroundY + remoteBFinal.Grid.Spec.HalfHeight - 0.05f;

            var bMetrics = remotePodBSeries.ComputeMetrics();
            var supMetrics = supplyPodSeries.ComputeMetrics();
            _output.WriteLine($"[RemotePods {renderHz}Hz] paritySamples={paritySamples} parityMax={maxHudMeshParityPx:F3}px " +
                $"remoteB(n={bMetrics.SampleCount}, maxD2={bMetrics.MaxD2Px:F3}@{bMetrics.MaxD2FrameIdx}[{remotePodBSeries.GetTag(bMetrics.MaxD2FrameIdx)}], tdMaxD2={remoteBTdMaxD2:F3}, p99D2={bMetrics.P99D2Px:F3}, maxUpRev={bMetrics.MaxUpwardReversalPx:F3}, maxStall={bMetrics.MaxConsecutiveStallFrames}, minPostY={minPostTouchY:F3} vs floor={minAllowedY:F3}) " +
                $"supply(n={supMetrics.SampleCount}, maxD2={supMetrics.MaxD2Px:F3}, p99D2={supMetrics.P99D2Px:F3}, maxUpRev={supMetrics.MaxUpwardReversalPx:F3})");

            float maxRemoteBD2 = renderHz >= 144 ? 0.45f : 0.55f;
            float p99RemoteBD2 = renderHz >= 144 ? 0.15f : 0.25f;
            Assert.True(maxHudMeshParityPx <= 0.5f, $"Remote pod B HUD vs Mesh parity {maxHudMeshParityPx:F3}px > 0.5px");
            Assert.True(bMetrics.MaxUpwardReversalPx <= 0.5f, $"Remote pod B upward bounce {bMetrics.MaxUpwardReversalPx:F3}px > 0.5px during descent");
            Assert.True(bMetrics.MaxConsecutiveStallFrames <= 1, $"Remote pod B stalled {bMetrics.MaxConsecutiveStallFrames} frames (timeline starvation!)");
            Assert.True(bMetrics.MaxD2Px <= maxRemoteBD2, $"Remote pod B max |d2p| {bMetrics.MaxD2Px:F3} > {maxRemoteBD2:F2} px/frame^2");
            Assert.True(remoteBTdMaxD2 <= 0.40f, $"Remote pod B touchdown-window max |d2p| {remoteBTdMaxD2:F3} > 0.40 px/frame^2 (SnapNext timeline clear regressed!)");
            Assert.True(bMetrics.P99D2Px <= p99RemoteBD2, $"Remote pod B p99 |d2p| {bMetrics.P99D2Px:F3} > {p99RemoteBD2:F2} px/frame^2");
            Assert.True(minPostTouchY >= minAllowedY, $"Remote pod B dipped underground after touchdown ({minPostTouchY:F3} < {minAllowedY:F3}; PCHIP clamp regressed!)");
            Assert.True(supMetrics.SampleCount >= 30, $"Expected >= 30 supply pod samples, got {supMetrics.SampleCount}");
            Assert.True(supMetrics.MaxD2Px <= 2.5f, $"Supply pod max |d2p| {supMetrics.MaxD2Px:F3} > 2.5 px/frame^2");
            Assert.True(supMetrics.P99D2Px <= 0.25f, $"Supply pod p99 |d2p| {supMetrics.P99D2Px:F3} > 0.25 px/frame^2");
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

            using var clientA = new RemoteArenaSession(epA, host.LocalPeerId, "ActiveA");
            using var clientB = new RemoteArenaSession(epB, host.LocalPeerId, "RemoteB");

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

        private static float ComputeWindowMaxD2(ScreenSeries series, int startIdx, int endIdx)
        {
            float maxD2 = 0f;
            int lo = Math.Max(1, startIdx);
            int hi = Math.Min(series.Count - 2, endIdx);
            for (int i = lo; i <= hi; i++)
            {
                Vector2 d2 = series.GetPx(i + 1) - 2f * series.GetPx(i) + series.GetPx(i - 1);
                float mag = d2.Length();
                if (mag > maxD2) maxD2 = mag;
            }
            return maxD2;
        }

        [Fact]
        public void RespawnPodLaunchedBeforeCorePvs_SnapsToLaunchOriginWithoutCrossMapInterpolation()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
            using var relay = new JitteredUdpRelay(new IPEndPoint(IPAddress.Loopback, host.BoundPort), seed: 4042);
            var epA = relay.AddClientEndpoint();
            var epB = relay.AddClientEndpoint();

            using var clientA = new RemoteArenaSession(epA, host.LocalPeerId, "ObserverA");
            using var clientB = new RemoteArenaSession(epB, host.LocalPeerId, "RespawnerB");

            double nowSimMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(PumpUntil(host, relay, new[] { clientA, clientB }, () => clientA.IsJoined && clientB.IsJoined, ref nowSimMs, 320),
                "Both MP clients failed to join.");

            int slotA = clientA.LocalContenderId;
            int slotB = clientB.LocalContenderId;
            ParkOtherContendersAway(host.Session, slotA, slotB);

            // Settle both A and B Active near (-160, -160) so B's old death position is ~240m away from its Wave 1 respawn!
            host.Session.State.OrbitalDrop.CancelContenderPod(slotA, emitEvent: false);
            host.Session.State.OrbitalDrop.CancelContenderPod(slotB, emitEvent: false);
            host.Session.State.Contenders[slotA].Lifecycle = ContenderLifecycle.Active;
            host.Session.State.Contenders[slotB].Lifecycle = ContenderLifecycle.Active;
            host.Session.SetContenderPose(slotA, -120f, -120f, 0f);
            host.Session.SetContenderPose(slotB, -160f, -160f, 0f);
            Assert.True(PumpUntil(
                host,
                relay,
                new[] { clientA, clientB },
                () => clientA.IsContenderVisible(slotB) &&
                      clientB.LocalContender.Lifecycle == ContenderLifecycle.Active &&
                      Vector2.Distance(new Vector2(clientB.LocalContender.X, clientB.LocalContender.Z), new Vector2(-160f, -160f)) < 5f,
                ref nowSimMs,
                160), "Clients did not settle near old position (-160, -160).");

            // Eliminate B at (-160, -160) so it enters WaitingForRespawnWave
            host.Session.ForceEliminateContender(slotB);
            Assert.True(PumpUntil(
                host,
                relay,
                new[] { clientA, clientB },
                () => clientB.LocalContender.Lifecycle == ContenderLifecycle.WaitingForRespawnWave,
                ref nowSimMs,
                120), "Client B did not observe WaitingForRespawnWave.");

            // Drop ALL CorePvs packets on BOTH clients so Schema PodLaunched arrives strictly BEFORE CorePvs!
            clientA.DebugInboundLatestDropFilter = payload =>
                payload.Length > 0 && (LatestPacketKind)payload[0] == LatestPacketKind.CorePvs;
            clientB.DebugInboundLatestDropFilter = payload =>
                payload.Length > 0 && (LatestPacketKind)payload[0] == LatestPacketKind.CorePvs;

            // Launch Wave 1 respawn pod for B far away at (+80, +60) (inside A's 576m PVS, ~325m from old death spot!)
            var serverB = host.Session.State.Contenders[slotB];
            var launched = host.Session.State.OrbitalDrop.LaunchContenderPod(
                serverB,
                waveIndex: 1,
                targetX: 80f,
                targetZ: 60f,
                yaw: 0f,
                host.Session.QueryDropSurface,
                isRespawn: true);
            int launchedPodId = launched.PodId;
            Vector3 launchOrigin = new(launched.X, launched.Y, launched.Z);

            // Wait until BOTH clients receive the Schema PodLaunched event while CorePvs is still blocked
            Assert.True(PumpUntil(
                host,
                relay,
                new[] { clientA, clientB },
                () => clientB.ActivePods.Any(p => p.PodId == launchedPodId) &&
                      clientA.ActivePods.Any(p => p.PodId == launchedPodId),
                ref nowSimMs,
                120), "Clients did not receive Schema PodLaunched before CorePvs.");

            // Verify NEITHER local respawned clientB NOR remote observer clientA interpolates from old death spot (-160, -160)!
            float[] alphas = { 0f, 0.5f, 1f };
            foreach (float a in alphas)
            {
                Assert.True(clientB.TryGetInterpolatedPodPose(launchedPodId, a, out var localPos, out _, out _));
                float localDist = Vector3.Distance(localPos, launchOrigin);
                Assert.True(localDist < 15f,
                    $"Local respawn pod at alpha={a:F1} drifted {localDist:F1}m from launch origin {launchOrigin} (got {localPos}; cross-map interpolation from old death spot!)");

                Assert.True(clientA.TryGetInterpolatedPodPose(launchedPodId, a, out var remotePos, out _, out _));
                float remoteDist = Vector3.Distance(remotePos, launchOrigin);
                Assert.True(remoteDist < 15f,
                    $"Remote respawn pod at alpha={a:F1} drifted {remoteDist:F1}m from launch origin {launchOrigin} (got {remotePos}; stale timeline interpolation from old death spot!)");
            }
            Assert.Equal(Vector3.Zero, clientB.CurrentPredictionError);
            _output.WriteLine($"[RespawnPodLaunchedBeforeCorePvs] launchOrigin={launchOrigin}, verified local & remote alpha=0/0.5/1 snap cleanly with 0 cross-map interpolation.");
        }

        [Fact]
        public void RemoteArenaSession_SyntheticClockBeginRenderFrame_DoesNotFalseTimeoutAgainstWallClock_StillDisconnectsOnRealSilence()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 4, autoRestartSec: 0);
            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "ClockTester");

            // Synthetic clock intentionally lags wall clock by 25,000 ms (> 15,000 ms ClientDisconnectTimeoutMs)
            long syntheticMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 25_000L;
            for (int i = 0; i < 120 && !client.IsJoined; i++)
            {
                syntheticMs += 16;
                host.StepOnce(syntheticMs);
                client.PumpNetwork(syntheticMs);
                Thread.Sleep(2);
            }
            Assert.True(client.IsJoined, "Client failed to join under synthetic clock.");

            // BeginRenderFrame() calls no-arg PumpNetwork() and MUST reuse the active synthetic clock rather than wall clock
            for (int i = 0; i < 5; i++)
            {
                syntheticMs += 16;
                host.StepOnce(syntheticMs);
                Thread.Sleep(2);
                client.PumpNetwork(syntheticMs);
                client.BeginRenderFrame(ArenaSession.FixedDt, 1.0f);
            }
            Thread.Sleep(5);
            client.PumpNetwork(syntheticMs);
            Assert.True(client.IsJoined,
                $"BeginRenderFrame falsely disconnected against wall-clock offset (LastError={client.ConnectionStatus.LastError})");
            Assert.Null(client.ConnectionStatus.LastError);

            // Genuine > 15000 ms silence on the active synthetic clock MUST still disconnect cleanly
            syntheticMs += RemoteArenaSession.ClientDisconnectTimeoutMs + 500;
            client.PumpNetwork(syntheticMs);
            Assert.False(client.IsJoined, "Expected genuine >15000ms silence on active synthetic clock to disconnect.");
            Assert.Equal("Connection timed out", client.ConnectionStatus.LastError);
        }

        [Fact]
        public void AnalyticFrustum_IsSphereInFrustum_AcceptsTeleportedRespawnPodOnFrame0_AndRigResetMatchesWave0()
        {
            const float dropPitchRad = 34f * (MathF.PI / 180f);
            const float groundPitchRad = 5f * (MathF.PI / 180f);
            Vector3 podPos = new(180f, 1190f, -210f);
            const float podRadius = 3.2f;

            // 1. Old ground camera at (0, 110, 0) looking near-horizon along +Z does NOT contain the respawn pod at y=1190
            Span<(Vector3 N, float D)> groundPlanes = stackalloc (Vector3, float)[6];
            Assert.True(RustToDust.Client.TerrainQuadtree.BuildAnalyticFrustumPlanes(
                camPos: new Vector3(0f, 110f, 0f),
                right: new Vector3(-1f, 0f, 0f),
                up: Vector3.UnitY,
                forward: Vector3.UnitZ,
                fovDeg: 62f,
                keepWidth: false,
                aspectWidthOverHeight: 16f / 9f,
                nearDist: 0.55f,
                farDist: 42000f,
                outPlanes: groundPlanes,
                marginScale: 1.03f));
            Assert.False(
                RustToDust.Client.TerrainQuadtree.IsSphereInFrustum(groundPlanes, podPos.X, podPos.Y, podPos.Z, podRadius),
                "Sanity check: pod at 1080m altitude should be outside the pre-teleport ground frustum");

            // 2. Compare Wave 0 initial drop rig vs Wave 1 respawn rig reset from grounded state
            var wave0Rig = default(FollowCameraRigState);
            wave0Rig.Reset(dropPitchRad, initialPodBlend: 1.0f);

            var respawnRig = default(FollowCameraRigState);
            respawnRig.Reset(groundPitchRad, initialPodBlend: 0.0f);
            respawnRig.SmoothedShoulderY = 112f;
            respawnRig.Initialized = true;
            // Entering Deploying triggers SyncLocalDropOrMatchResetTransition -> Reset(34 deg, 1.0)
            respawnRig.Reset(dropPitchRad, initialPodBlend: 1.0f);

            var rigInput = new FollowCameraInput(
                ContenderPos: podPos,
                IsInDropPod: true,
                ChassisId: Catalog.Jackal.Id,
                HalfWidth: Catalog.Jackal.HalfWidth,
                HalfHeight: Catalog.Jackal.HalfHeight,
                HalfLength: Catalog.Jackal.HalfLength,
                CameraYawRad: 0.75f,
                CameraZoom: 1.0f,
                TargetActivePitchRad: groundPitchRad,
                FovDeg: CameraJuiceState.BaseFovDeg,
                Dt: ArenaSession.FixedDt);

            var wave0Pose = ClientCameraRigMath.ComputeFollowCameraPose(in rigInput, ref wave0Rig);
            var respawnPose = ClientCameraRigMath.ComputeFollowCameraPose(in rigInput, ref respawnRig);

            Assert.Equal(wave0Pose.Position, respawnPose.Position);
            Assert.Equal(wave0Pose.LookDir, respawnPose.LookDir);
            Assert.Equal(1.0f, respawnRig.OrbitalPodCamBlend);
            Assert.Equal(dropPitchRad, respawnRig.CameraPitchRad, 4);

            // 3. Build analytic frustum synchronously from the teleported Frame-0 respawn camera pose
            Vector3 fwd = Vector3.Normalize(respawnPose.LookDir);
            Vector3 right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
            Vector3 up = Vector3.Normalize(Vector3.Cross(right, fwd));

            Span<(Vector3 N, float D)> respawnPlanes = stackalloc (Vector3, float)[6];
            Assert.True(RustToDust.Client.TerrainQuadtree.BuildAnalyticFrustumPlanes(
                camPos: respawnPose.Position,
                right: right,
                up: up,
                forward: fwd,
                fovDeg: CameraJuiceState.BaseFovDeg,
                keepWidth: false,
                aspectWidthOverHeight: 16f / 9f,
                nearDist: 0.55f,
                farDist: 42000f,
                outPlanes: respawnPlanes,
                marginScale: 1.03f));

            Assert.True(
                RustToDust.Client.TerrainQuadtree.IsSphereInFrustum(respawnPlanes, podPos.X, podPos.Y, podPos.Z, podRadius),
                "Expected analytic frustum built from teleported respawn camera to accept drop pod on Frame 0");
            _output.WriteLine($"[Cut36cAnalyticFrustum] Teleported Frame-0 camPos={respawnPose.Position}, podPos={podPos}, dist={Vector3.Distance(respawnPose.Position, podPos):F2}m -> ACCEPTED.");
        }
    }
}
