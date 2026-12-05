using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using GameCult.Mesh;
using GameCult.Networking;
using RustToDust.Core;
using RustToDust.Ymir;

namespace RustToDust.Net
{
    public sealed class ServerMatchHost : IDisposable
    {
        public const long IdleTimeoutMs = 5000;

        private sealed class ConnectedPeer
        {
            public uint PeerId;
            public CultNetRudpSocketServerPeer TransportPeer = null!;
            public string EndpointKey = string.Empty;
            public Guid ReconnectToken;
            public int AssignedContenderId;
            public string Callsign = string.Empty;
            public long LastHeardUtcMs;
            public uint LastAcceptedInputSeq;
            public uint LastEchoSendMs;
            public bool Active = true;
            public readonly EntityPvsTracker[] ContenderTrackers = new EntityPvsTracker[MatchState.ContenderCount];
            public readonly EntityPvsTracker[] SpectatorTrackers = new EntityPvsTracker[SpectatorRing.DefaultSpectatorCount];
        }

        private struct EntityPvsTracker
        {
            public bool InPvs;
            public bool SnapNext;
            public int AckedLoadoutVersion;
            public int AckedDamageVersion;
        }

        private readonly Socket _socket;
        private readonly CultNetRudpSocketTransportServer _server;
        private readonly Dictionary<string, ConnectedPeer> _peersByEndpoint = new(StringComparer.Ordinal);
        private readonly HashSet<CultNetRudpSocketServerPeer> _retiredTransportPeers = new();
        private readonly Dictionary<Guid, (int SlotId, string Callsign)> _reconnectTokens = new();
        private readonly List<ISimEvent> _stepEvents = new();
        private readonly List<TerrainStampEvent> _terrainStampHistory = new();
        private readonly int _maxHumans;
        private readonly double _autoRestartSec;
        private readonly bool _allowClientReset;
        private readonly int? _hostContenderId;

        private ArenaSession _session;
        private uint _matchGeneration = 1;
        private uint _simTick;
        private uint _snapshotSeq;
        private ulong _eventBatchSeq = 1;
        private long _schemaOutSeq = 1;
        private long _latestOutSeq = 1;
        private uint _nextPeerId = 1;
        private float _roundCompletedElapsed;
        private bool _disposed;

        public ServerMatchHost(
            IPAddress bindAddress,
            int port,
            int seed = 42,
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            int maxHumans = MatchState.ContenderCount,
            double autoRestartSec = 8.0,
            bool allowClientReset = false,
            int? hostContenderId = null)
        {
            _maxHumans = Math.Clamp(maxHumans, 1, MatchState.ContenderCount);
            _autoRestartSec = autoRestartSec;
            _allowClientReset = allowClientReset;
            _hostContenderId = hostContenderId;

            _socket = new Socket(bindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
            {
                Blocking = false
            };
            _socket.Bind(new IPEndPoint(bindAddress, port));
            BoundPort = ((IPEndPoint)_socket.LocalEndPoint!).Port;

            _server = new CultNetRudpSocketTransportServer(new CultNetRudpSocketTransportServerOptions
            {
                RuntimeId = "rtd-server",
                Socket = _socket,
                ConnectionId = 0x52544431,
                ResendDelayMs = 100,
                MaxFragmentBytes = SnapshotCodec.MaxLatestDatagramBytes,
                MaxPayloadBytes = 256 * 1024,
                MaxPendingReliablePackets = 2048
            });
            _server.PeerDisconnected += OnTransportPeerDisconnected;

            _session = new ArenaSession(seed, mapKind, slot0Human: hostContenderId == 0);
            if (hostContenderId.HasValue)
            {
                _session.SetHumanSlot(hostContenderId.Value, true, "Host");
            }
        }

        public int BoundPort { get; }
        public ArenaSession Session => _session;
        public uint MatchGeneration => _matchGeneration;
        public uint SimTick => _simTick;
        public int ConnectedHumanCount => _peersByEndpoint.Count + (_hostContenderId.HasValue ? 1 : 0);
        public event Action<string>? LogMessage;

        public void SetHostInput(in PlayerInput input)
        {
            if (_hostContenderId.HasValue)
            {
                _session.SetHumanInput(_hostContenderId.Value, input);
            }
        }

        public void ResetMatch(int seed, ArenaMapKind mapKind)
        {
            _session.Dispose();
            _session = new ArenaSession(seed, mapKind, slot0Human: _hostContenderId == 0);
            _matchGeneration++;
            _simTick = 0;
            _roundCompletedElapsed = 0f;
            _terrainStampHistory.Clear();
            _stepEvents.Clear();
            _reconnectTokens.Clear();

            if (_hostContenderId.HasValue)
            {
                _session.SetHumanSlot(_hostContenderId.Value, true, "Host");
            }

            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                int slot = peer.AssignedContenderId;
                _session.SetHumanSlot(slot, true, peer.Callsign);
                _reconnectTokens[peer.ReconnectToken] = (slot, peer.Callsign);
                InitPeerTrackers(peer);
                var reset = new MatchResetEvent
                {
                    MatchGeneration = _matchGeneration,
                    Seed = seed,
                    MapKind = (byte)mapKind,
                    AssignedContenderId = slot,
                    FullInitialState = BuildInitialMatchStateDto(slot)
                };
                SendSchemaToPeer(peer, new SimEventBatchMsg
                {
                    BatchSeq = _eventBatchSeq++,
                    SimTick = _simTick,
                    SimTime = _session.State.Time,
                    MatchGeneration = _matchGeneration,
                    Events = new List<ISimEvent> { reset }
                });
            }
        }

        public void StepOnce(long nowUtcMs)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _stepEvents.Clear();
            PollIncoming(nowUtcMs);
            SweepTimeouts(nowUtcMs);

            _session.Step();
            _simTick++;

            _session.DrainStepEvents(_stepEvents);
            for (int i = 0; i < _stepEvents.Count; i++)
            {
                if (_stepEvents[i] is TerrainStampEvent ts)
                {
                    _terrainStampHistory.Add(ts);
                }
            }

            FlushEventsAndPvsEnter();
            BroadcastSnapshots();
            _server.PollResends();

            if (_autoRestartSec > 0 && _session.State.Phase == MatchPhase.Completed)
            {
                _roundCompletedElapsed += ArenaSession.FixedDt;
                if (_roundCompletedElapsed >= _autoRestartSec)
                {
                    ResetMatch(_session.State.Seed + 1, _session.State.MapKind);
                }
            }
        }

        private void PollIncoming(long nowUtcMs)
        {
            int processed = 0;
            while (processed < 256 && _server.TryReceiveOnce(out var serverFrame))
            {
                processed++;
                if (serverFrame is null || _retiredTransportPeers.Contains(serverFrame.Peer))
                {
                    continue;
                }

                CultMeshRealtimeFrame rtFrame;
                try
                {
                    rtFrame = SnapshotCodec.Unwrap(serverFrame.Frame.Payload);
                }
                catch
                {
                    continue;
                }

                string epKey = serverFrame.Peer.RemoteEndPoint.ToString() ?? string.Empty;

                if (string.Equals(serverFrame.Frame.ChannelId, SnapshotCodec.ChannelSchema, StringComparison.Ordinal))
                {
                    HandleSchemaFrame(serverFrame.Peer, epKey, rtFrame, nowUtcMs);
                }
                else if (string.Equals(serverFrame.Frame.ChannelId, SnapshotCodec.ChannelLatest, StringComparison.Ordinal))
                {
                    HandleLatestFrame(serverFrame.Peer, epKey, rtFrame, nowUtcMs);
                }
            }
        }

        private void HandleSchemaFrame(CultNetRudpSocketServerPeer transportPeer, string epKey, CultMeshRealtimeFrame rtFrame, long nowUtcMs)
        {
            ISchemaWireMessage msg;
            try
            {
                msg = SnapshotCodec.DeserializeSchemaMessage(rtFrame.Payload);
            }
            catch
            {
                return;
            }

            switch (msg)
            {
                case JoinReqMsg join:
                    HandleJoin(transportPeer, epKey, join, nowUtcMs);
                    break;
                case LeaveMsg:
                    if (_peersByEndpoint.TryGetValue(epKey, out var leaving) && ReferenceEquals(leaving.TransportPeer, transportPeer))
                    {
                        RetirePeer(leaving, SlotControlReason.HandedToAi);
                    }
                    break;
                case EquipCargoCmdMsg equip:
                    if (_peersByEndpoint.TryGetValue(epKey, out var eqPeer) && eqPeer.Active && ReferenceEquals(eqPeer.TransportPeer, transportPeer))
                    {
                        eqPeer.LastHeardUtcMs = nowUtcMs;
                        _session.TryEquipCargo(eqPeer.AssignedContenderId, equip.CargoIndex, equip.HardpointId);
                    }
                    break;
                case NewMatchCmdMsg newMatch:
                    if (_peersByEndpoint.TryGetValue(epKey, out var nmPeer) && nmPeer.Active && ReferenceEquals(nmPeer.TransportPeer, transportPeer))
                    {
                        nmPeer.LastHeardUtcMs = nowUtcMs;
                        if (_allowClientReset)
                        {
                            ResetMatch(newMatch.Seed, (ArenaMapKind)newMatch.MapKind);
                        }
                    }
                    break;
            }
        }

        private void HandleJoin(CultNetRudpSocketServerPeer transportPeer, string epKey, JoinReqMsg join, long nowUtcMs)
        {
            if (_peersByEndpoint.TryGetValue(epKey, out var existing))
            {
                if (ReferenceEquals(existing.TransportPeer, transportPeer) && existing.Active)
                {
                    existing.LastHeardUtcMs = nowUtcMs;
                    SendJoinAccepted(existing);
                    return;
                }
                RetirePeer(existing, SlotControlReason.HandedToAi);
            }

            string callsign = string.IsNullOrWhiteSpace(join.Callsign) ? $"Pilot-{_nextPeerId}" : join.Callsign.Trim();
            if (callsign.Length > 24) callsign = callsign.Substring(0, 24);

            int slotId = -1;
            SlotControlReason reason = SlotControlReason.Joined;

            if (join.ReconnectToken != Guid.Empty && _reconnectTokens.TryGetValue(join.ReconnectToken, out var saved))
            {
                if (saved.SlotId >= 0 && saved.SlotId < _session.State.Contenders.Count)
                {
                    var cand = _session.State.Contenders[saved.SlotId];
                    if (cand.Alive && !cand.IsHuman && saved.SlotId != _hostContenderId)
                    {
                        slotId = saved.SlotId;
                        reason = SlotControlReason.Reclaimed;
                    }
                }
            }

            if (slotId < 0)
            {
                if (ConnectedHumanCount >= _maxHumans)
                {
                    SendSchemaRaw(transportPeer, new JoinRejectedMsg { Reason = "Server human capacity reached." });
                    return;
                }

                for (int i = 0; i < _session.State.Contenders.Count; i++)
                {
                    if (i == _hostContenderId) continue;
                    var c = _session.State.Contenders[i];
                    if (c.Alive && !c.IsHuman)
                    {
                        slotId = i;
                        break;
                    }
                }
            }

            if (slotId < 0)
            {
                SendSchemaRaw(transportPeer, new JoinRejectedMsg { Reason = "No alive contender slots available." });
                return;
            }

            Guid token = join.ReconnectToken != Guid.Empty ? join.ReconnectToken : Guid.NewGuid();
            _reconnectTokens[token] = (slotId, callsign);
            _session.SetHumanSlot(slotId, true, callsign);

            var peer = new ConnectedPeer
            {
                PeerId = _nextPeerId++,
                TransportPeer = transportPeer,
                EndpointKey = epKey,
                ReconnectToken = token,
                AssignedContenderId = slotId,
                Callsign = callsign,
                LastHeardUtcMs = nowUtcMs
            };
            InitPeerTrackers(peer);
            _peersByEndpoint[epKey] = peer;

            SendJoinAccepted(peer);
            LogMessage?.Invoke($"[tick {_simTick}] Peer #{peer.PeerId} '{callsign}' joined slot {slotId} ({epKey}), humans={ConnectedHumanCount}/{_maxHumans}");

            _stepEvents.Add(new EntitySlotControlEvent
            {
                ContenderId = slotId,
                IsHuman = true,
                Name = callsign,
                Reason = (byte)reason
            });
        }

        private void HandleLatestFrame(CultNetRudpSocketServerPeer transportPeer, string epKey, CultMeshRealtimeFrame rtFrame, long nowUtcMs)
        {
            if (!_peersByEndpoint.TryGetValue(epKey, out var peer) || !peer.Active || !ReferenceEquals(peer.TransportPeer, transportPeer))
            {
                return;
            }

            peer.LastHeardUtcMs = nowUtcMs;
            ClientInputPacket pkt;
            try
            {
                pkt = SnapshotCodec.DecodeClientInput(rtFrame.Payload.Span);
            }
            catch
            {
                return;
            }

            if (pkt.MatchGeneration != _matchGeneration || pkt.InputSeq <= peer.LastAcceptedInputSeq)
            {
                return;
            }

            peer.LastAcceptedInputSeq = pkt.InputSeq;
            peer.LastEchoSendMs = pkt.ClientSendMs;
            _session.SetHumanInput(peer.AssignedContenderId, pkt.Input);
        }

        private void SweepTimeouts(long nowUtcMs)
        {
            List<ConnectedPeer>? timedOut = null;
            foreach (var peer in _peersByEndpoint.Values)
            {
                if (peer.Active && (nowUtcMs - peer.LastHeardUtcMs) > IdleTimeoutMs)
                {
                    timedOut ??= new List<ConnectedPeer>();
                    timedOut.Add(peer);
                }
            }
            if (timedOut is null) return;
            for (int i = 0; i < timedOut.Count; i++)
            {
                RetirePeer(timedOut[i], SlotControlReason.HandedToAi);
            }
        }

        private void OnTransportPeerDisconnected(CultNetRudpSocketServerPeer transportPeer)
        {
            string epKey = transportPeer.RemoteEndPoint.ToString() ?? string.Empty;
            if (_peersByEndpoint.TryGetValue(epKey, out var peer) && ReferenceEquals(peer.TransportPeer, transportPeer))
            {
                RetirePeer(peer, SlotControlReason.HandedToAi);
            }
        }

        private void RetirePeer(ConnectedPeer peer, SlotControlReason reason)
        {
            if (!peer.Active) return;
            peer.Active = false;
            _peersByEndpoint.Remove(peer.EndpointKey);
            _retiredTransportPeers.Add(peer.TransportPeer);

            int slot = peer.AssignedContenderId;
            if (slot >= 0 && slot < _session.State.Contenders.Count)
            {
                _session.SetHumanSlot(slot, false);
                var c = _session.State.Contenders[slot];
                _stepEvents.Add(new EntitySlotControlEvent
                {
                    ContenderId = slot,
                    IsHuman = false,
                    Name = c.Name,
                    Reason = (byte)reason
                });
            }
            LogMessage?.Invoke($"[tick {_simTick}] Peer #{peer.PeerId} '{peer.Callsign}' disconnected from slot {slot} ({reason}), humans={ConnectedHumanCount}/{_maxHumans}");
        }

        private void InitPeerTrackers(ConnectedPeer peer)
        {
            for (int i = 0; i < _session.State.Contenders.Count; i++)
            {
                var c = _session.State.Contenders[i];
                bool inPvs = _session.IsEntityInPeerPvs(peer.AssignedContenderId, true, c.Id);
                peer.ContenderTrackers[i] = new EntityPvsTracker
                {
                    InPvs = inPvs,
                    SnapNext = false,
                    AckedLoadoutVersion = c.LoadoutVersion,
                    AckedDamageVersion = c.DamageVersion
                };
            }
            for (int i = 0; i < _session.State.Spectators.Spectators.Count; i++)
            {
                var s = _session.State.Spectators.Spectators[i];
                bool inPvs = _session.IsEntityInPeerPvs(peer.AssignedContenderId, false, s.Id);
                peer.SpectatorTrackers[i] = new EntityPvsTracker
                {
                    InPvs = inPvs,
                    SnapNext = false,
                    AckedLoadoutVersion = 1,
                    AckedDamageVersion = s.Grid.HitSequence
                };
            }
        }

        private void FlushEventsAndPvsEnter()
        {
            if (_peersByEndpoint.Count == 0) return;

            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                int obsId = peer.AssignedContenderId;

                // Check PVS-enter resyncs
                for (int i = 0; i < _session.State.Contenders.Count; i++)
                {
                    var c = _session.State.Contenders[i];
                    bool inPvs = _session.IsEntityInPeerPvs(obsId, true, c.Id);
                    ref var tracker = ref peer.ContenderTrackers[i];
                    if (inPvs && !tracker.InPvs)
                    {
                        tracker.SnapNext = true;
                        if (tracker.AckedLoadoutVersion != c.LoadoutVersion || tracker.AckedDamageVersion != c.DamageVersion)
                        {
                            tracker.AckedLoadoutVersion = c.LoadoutVersion;
                            tracker.AckedDamageVersion = c.DamageVersion;
                            SendSchemaToPeer(peer, new EntitySyncSnapshotMsg
                            {
                                IsContender = true,
                                EntityId = c.Id,
                                Alive = c.Alive,
                                PosX = c.X, PosY = c.Y, PosZ = c.Z, Yaw = c.Yaw,
                                CoreHp = c.Grid.CoreHp,
                                MaxCoreHp = c.Grid.MaxCoreHp,
                                ArmorBytes = c.Grid.QuantizeArmorBytes(),
                                ContenderLoadout = ArenaSession.BuildContenderLoadoutEvent(c, includeCargo: c.Id == obsId)
                            });
                        }
                    }
                    tracker.InPvs = inPvs;
                }

                for (int i = 0; i < _session.State.Spectators.Spectators.Count; i++)
                {
                    var s = _session.State.Spectators.Spectators[i];
                    bool inPvs = _session.IsEntityInPeerPvs(obsId, false, s.Id);
                    ref var tracker = ref peer.SpectatorTrackers[i];
                    if (inPvs && !tracker.InPvs)
                    {
                        tracker.SnapNext = true;
                        if (tracker.AckedDamageVersion != s.Grid.HitSequence)
                        {
                            tracker.AckedDamageVersion = s.Grid.HitSequence;
                            SendSchemaToPeer(peer, new EntitySyncSnapshotMsg
                            {
                                IsContender = false,
                                EntityId = s.Id,
                                Alive = s.Alive,
                                PosX = s.X, PosY = s.Y, PosZ = s.Z, Yaw = s.Yaw,
                                CoreHp = s.Grid.CoreHp,
                                MaxCoreHp = s.Grid.MaxCoreHp,
                                ArmorBytes = s.Grid.QuantizeArmorBytes()
                            });
                        }
                    }
                    tracker.InPvs = inPvs;
                }

                if (_stepEvents.Count == 0) continue;

                var obs = _session.State.Contenders[obsId];
                var filtered = new List<ISimEvent>(_stepEvents.Count);
                for (int e = 0; e < _stepEvents.Count; e++)
                {
                    var ev = _stepEvents[e];
                    switch (ev)
                    {
                        case ContenderLoadoutEvent loadout:
                            if (loadout.ContenderId == obsId || _session.IsEntityInPeerPvs(obsId, true, loadout.ContenderId))
                            {
                                var c = _session.State.Contenders[loadout.ContenderId];
                                peer.ContenderTrackers[loadout.ContenderId].AckedLoadoutVersion = c.LoadoutVersion;
                                filtered.Add(loadout.ContenderId == obsId
                                    ? loadout
                                    : ArenaSession.BuildContenderLoadoutEvent(c, includeCargo: false));
                            }
                            break;
                        case ShotFiredEvent shot:
                            bool shooterVisible = _session.IsEntityInPeerPvs(obsId, !shot.IsSpectatorShooter, shot.ShooterId);
                            float dxEnd = shot.EndX - obs.X;
                            float dzEnd = shot.EndZ - obs.Z;
                            if (shooterVisible || (dxEnd * dxEnd + dzEnd * dzEnd) <= 85f * 85f)
                            {
                                filtered.Add(shot);
                            }
                            break;
                        case HitImpactEvent hit:
                            if (hit.TargetKind == (byte)HitTargetKind.Contender && hit.TargetId >= 0 && hit.TargetId < peer.ContenderTrackers.Length)
                            {
                                if (hit.TargetId == obsId || _session.IsEntityInPeerPvs(obsId, true, hit.TargetId))
                                {
                                    peer.ContenderTrackers[hit.TargetId].AckedDamageVersion = _session.State.Contenders[hit.TargetId].DamageVersion;
                                    filtered.Add(hit);
                                }
                            }
                            else if (hit.TargetKind == (byte)HitTargetKind.Spectator)
                            {
                                int specIdx = hit.TargetId >= 1000 ? hit.TargetId - 1000 : hit.TargetId;
                                if (specIdx >= 0 && specIdx < peer.SpectatorTrackers.Length &&
                                    _session.IsEntityInPeerPvs(obsId, false, specIdx))
                                {
                                    peer.SpectatorTrackers[specIdx].AckedDamageVersion = _session.State.Spectators.Spectators[specIdx].Grid.HitSequence;
                                    filtered.Add(hit);
                                }
                            }
                            else
                            {
                                filtered.Add(hit);
                            }
                            break;
                        default:
                            filtered.Add(ev);
                            break;
                    }
                }

                if (filtered.Count > 0)
                {
                    SendSchemaToPeer(peer, new SimEventBatchMsg
                    {
                        BatchSeq = _eventBatchSeq++,
                        SimTick = _simTick,
                        SimTime = _session.State.Time,
                        MatchGeneration = _matchGeneration,
                        Events = filtered
                    });
                }
            }
        }

        private void BroadcastSnapshots()
        {
            if (_peersByEndpoint.Count == 0) return;

            bool sendCore = (_simTick % 2) == 0;   // 30 Hz
            bool sendRadar = (_simTick % 6) == 0;  // 10 Hz
            if (!sendCore && !sendRadar) return;

            if (sendCore) _snapshotSeq++;

            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                int obsId = peer.AssignedContenderId;
                var local = _session.State.Contenders[obsId];

                if (sendCore)
                {
                    SendCoreAndOrbit(peer, local);
                }

                if (sendRadar)
                {
                    SendRadar(peer, obsId);
                }
            }
        }

        private void SendCoreAndOrbit(ConnectedPeer peer, ContenderState local)
        {
            int obsId = local.Id;
            ushort pvsMask = 0;
            var pvsContenders = new List<NetContenderState>(MatchState.ContenderCount);
            var walkerCandidates = new List<(float DistSq, NetWalkerEntry Entry)>(12);
            var combatSpecs = new List<NetSpectatorState>(12);
            var neutralSpecsHalf = new List<NetSpectatorState>(28);

            for (int i = 0; i < _session.State.Contenders.Count; i++)
            {
                var c = _session.State.Contenders[i];
                if (c.Id == obsId)
                {
                    pvsMask |= (ushort)(1 << c.Id);
                    if (c.Grid.Spec.IsWalker && _session.TrySampleInterpolatedWalkerPose(true, c.Id, 1f, out var lw))
                    {
                        walkerCandidates.Add((0f, new NetWalkerEntry { IsContender = true, EntityId = (byte)c.Id, Snapshot = lw }));
                    }
                    continue;
                }

                if (!_session.IsEntityInPeerPvs(obsId, true, c.Id))
                {
                    continue;
                }

                pvsMask |= (ushort)(1 << c.Id);
                bool snap = peer.ContenderTrackers[c.Id].SnapNext;
                peer.ContenderTrackers[c.Id].SnapNext = false;

                float pitchDeg = MatchRules.ComputeLocalPitchDeg(
                    new Vector3(c.AimX - c.X, (float.IsNaN(c.AimY) ? c.Y : c.AimY) - c.Y, c.AimZ - c.Z),
                    new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW));

                pvsContenders.Add(new NetContenderState
                {
                    SlotId = (byte)c.Id,
                    Alive = c.Alive,
                    IsHuman = c.IsHuman,
                    Fire = c.FireCmd,
                    Brake = c.BrakeCmd,
                    Snap = snap,
                    Pos = new Vector3(c.X, c.Y, c.Z),
                    Rot = new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW),
                    Vel = new Vector3(c.VelX, c.VelY, c.VelZ),
                    AimYaw = MathF.Atan2(c.AimX - c.X, c.AimZ - c.Z),
                    AimPitchDeg = pitchDeg,
                    Throttle = c.ThrottleCmd,
                    Steer = c.SteerCmd,
                    CoreHpRatio = c.Grid.MaxCoreHp > 0f ? c.Grid.CoreHp / c.Grid.MaxCoreHp : 0f,
                    MaxThermalRatio = c.MaxThermalRatio
                });

                float d2 = (c.X - local.X) * (c.X - local.X) + (c.Z - local.Z) * (c.Z - local.Z);
                if (c.Alive && c.Grid.Spec.IsWalker && d2 <= 220f * 220f &&
                    _session.TrySampleInterpolatedWalkerPose(true, c.Id, 1f, out var ws))
                {
                    walkerCandidates.Add((d2, new NetWalkerEntry { IsContender = true, EntityId = (byte)c.Id, Snapshot = ws }));
                }
            }

            byte halfIndex = (byte)(_snapshotSeq & 1);
            var specs = _session.State.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                if (!_session.IsEntityInPeerPvs(obsId, false, i))
                {
                    continue;
                }

                bool snap = peer.SpectatorTrackers[i].SnapNext;
                peer.SpectatorTrackers[i].SnapNext = false;

                var ns = new NetSpectatorState
                {
                    Id = (byte)i,
                    Alive = s.Alive,
                    Stance = s.Stance,
                    Snap = snap,
                    TargetContenderId = (sbyte)(s.TargetContenderId ?? -1),
                    Pos = new Vector3(s.X, s.Y, s.Z),
                    Rot = new Quaternion(s.CurrRotX, s.CurrRotY, s.CurrRotZ, s.CurrRotW),
                    Vel = new Vector3(s.VelX, s.VelY, s.VelZ)
                };

                if (s.Stance != SpectatorStance.Neutral)
                {
                    combatSpecs.Add(ns);
                    float d2 = (s.X - local.X) * (s.X - local.X) + (s.Z - local.Z) * (s.Z - local.Z);
                    if (s.Alive && s.Grid.Spec.IsWalker && d2 <= 220f * 220f &&
                        _session.TrySampleInterpolatedWalkerPose(false, s.Id, 1f, out var sws))
                    {
                        walkerCandidates.Add((d2, new NetWalkerEntry { IsContender = false, EntityId = (byte)i, Snapshot = sws }));
                    }
                }
                else if ((i & 1) == halfIndex)
                {
                    neutralSpecsHalf.Add(ns);
                }
            }

            walkerCandidates.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
            var walkers = new List<NetWalkerEntry>(walkerCandidates.Count);
            for (int i = 0; i < walkerCandidates.Count; i++)
            {
                walkers.Add(walkerCandidates[i].Entry);
            }

            Vector3 localAngVel = Vector3.Zero;
            var body = _session.GetContenderBody(local.Id);
            if (body is { } bHandle)
            {
                var v = _session.World.View;
                localAngVel = new Vector3(v.AngularVelocityX[bHandle.Lane], v.AngularVelocityY[bHandle.Lane], v.AngularVelocityZ[bHandle.Lane]);
            }

            byte detectedBy = _session.State.ObserverStates.TryGetValue(obsId, out var obsState)
                ? (byte)Math.Clamp(obsState.DetectedByCount, 0, 255)
                : (byte)0;

            byte[] corePayload = SnapshotCodec.EncodeCorePvs(
                _matchGeneration,
                _snapshotSeq,
                _simTick,
                _session.State.Time,
                peer.LastAcceptedInputSeq,
                peer.LastEchoSendMs,
                _session.State.Spectators.SafeRadius,
                _session.State.Phase,
                _session.State.WinnerContenderId,
                detectedBy,
                pvsMask,
                local,
                localAngVel,
                pvsContenders,
                walkers,
                combatSpecs);

            SendLatestToPeer(peer, corePayload);

            if (neutralSpecsHalf.Count > 0)
            {
                byte[] orbitPayload = SnapshotCodec.EncodeSpectatorOrbitHalf(
                    _matchGeneration,
                    _snapshotSeq,
                    halfIndex,
                    neutralSpecsHalf);
                SendLatestToPeer(peer, orbitPayload);
            }
        }

        private void SendRadar(ConnectedPeer peer, int obsId)
        {
            if (!_session.State.ObserverStates.TryGetValue(obsId, out var obsState))
            {
                return;
            }

            var cList = new List<NetRadarContact>(12);
            foreach (var kv in obsState.ContenderContacts)
            {
                if (!MatchState.IsContactOnRadar(kv.Value)) continue;
                cList.Add(new NetRadarContact
                {
                    EntityId = (byte)kv.Key,
                    Visible = kv.Value.VisibleToPlayer,
                    FaintHorizon = kv.Value.FaintHorizonPing,
                    HasEverBeenSeen = kv.Value.HasEverBeenSeen,
                    LastSeenAge = kv.Value.LastSeenAge,
                    LastSeenX = kv.Value.LastSeenX,
                    LastSeenZ = kv.Value.LastSeenZ
                });
            }

            var sList = new List<NetRadarContact>(32);
            foreach (var kv in obsState.SpectatorContacts)
            {
                if (!MatchState.IsContactOnRadar(kv.Value)) continue;
                int specIdx = kv.Key >= 1000 ? kv.Key - 1000 : kv.Key;
                if (specIdx < 0 || specIdx >= _session.State.Spectators.Spectators.Count) continue;
                sList.Add(new NetRadarContact
                {
                    EntityId = (byte)specIdx,
                    Visible = kv.Value.VisibleToPlayer,
                    FaintHorizon = kv.Value.FaintHorizonPing,
                    HasEverBeenSeen = kv.Value.HasEverBeenSeen,
                    LastSeenAge = kv.Value.LastSeenAge,
                    LastSeenX = kv.Value.LastSeenX,
                    LastSeenZ = kv.Value.LastSeenZ
                });
            }

            byte[] payload = SnapshotCodec.EncodeRadarContacts(_matchGeneration, _snapshotSeq, cList, sList);
            SendLatestToPeer(peer, payload);
        }

        private void SendJoinAccepted(ConnectedPeer peer)
        {
            var msg = new JoinAcceptedMsg
            {
                PeerId = peer.PeerId,
                ReconnectToken = peer.ReconnectToken,
                AssignedContenderId = peer.AssignedContenderId,
                MatchGeneration = _matchGeneration,
                InitialState = BuildInitialMatchStateDto(peer.AssignedContenderId)
            };
            SendSchemaToPeer(peer, msg);
        }

        private InitialMatchStateDto BuildInitialMatchStateDto(int forContenderId)
        {
            var dto = new InitialMatchStateDto
            {
                MatchGeneration = _matchGeneration,
                Seed = _session.State.Seed,
                MapKind = (byte)_session.State.MapKind,
                SimTime = _session.State.Time,
                SafeRadius = _session.State.Spectators.SafeRadius,
                Phase = (byte)(_session.State.Phase == MatchPhase.Completed ? 1 : 0),
                WinnerContenderId = _session.State.WinnerContenderId,
                TerrainStamps = new List<TerrainStampEvent>(_terrainStampHistory)
            };

            for (int i = 0; i < _session.State.Contenders.Count; i++)
            {
                var c = _session.State.Contenders[i];
                dto.Contenders.Add(new ContenderInitialDto
                {
                    Id = c.Id,
                    Name = c.Name,
                    IsHuman = c.IsHuman,
                    X = c.X, Y = c.Y, Z = c.Z, Yaw = c.Yaw,
                    Kills = c.Kills,
                    Loadout = ArenaSession.BuildContenderLoadoutEvent(c, includeCargo: c.Id == forContenderId)
                });
            }

            for (int i = 0; i < _session.State.Spectators.Spectators.Count; i++)
            {
                var s = _session.State.Spectators.Spectators[i];
                var mounted = new List<MountedSlotDto>(s.Grid.Mounted.Count);
                for (int m = 0; m < s.Grid.Mounted.Count; m++)
                {
                    mounted.Add(new MountedSlotDto { ModuleId = s.Grid.Mounted[m].Spec.Id, HardpointId = s.Grid.Mounted[m].HardpointId });
                }
                dto.Spectators.Add(new SpectatorInitialDto
                {
                    Id = s.Id,
                    Tier = (byte)s.Tier,
                    Stance = (byte)s.Stance,
                    X = s.X, Y = s.Y, Z = s.Z, Yaw = s.Yaw,
                    ChassisId = s.Grid.Spec.Id,
                    CoreHp = s.Grid.CoreHp,
                    MaxCoreHp = s.Grid.MaxCoreHp,
                    ArmorBytes = s.Grid.QuantizeArmorBytes(),
                    Mounted = mounted
                });
            }

            for (int i = 0; i < _session.State.GroundDrops.Count; i++)
            {
                var d = _session.State.GroundDrops[i];
                dto.GroundDrops.Add(new GroundDropDto
                {
                    Id = d.Id,
                    X = d.X,
                    Z = d.Z,
                    ChassisId = d.Chassis?.Id,
                    ModuleId = d.Module?.Id,
                    PickedUp = d.PickedUp
                });
            }

            return dto;
        }

        private void SendSchemaToPeer(ConnectedPeer peer, ISchemaWireMessage msg)
        {
            if (!peer.Active || _retiredTransportPeers.Contains(peer.TransportPeer)) return;
            SendSchemaRaw(peer.TransportPeer, msg);
        }

        private void SendSchemaRaw(CultNetRudpSocketServerPeer transportPeer, ISchemaWireMessage msg)
        {
            byte[] payload = SnapshotCodec.SerializeSchemaMessage(msg);
            byte[] wire = SnapshotCodec.WrapSchema(payload, _matchGeneration, _schemaOutSeq++);
            try
            {
                _server.SendSchema(transportPeer, wire);
            }
            catch
            {
                // Transport peer will be swept by timeout/disconnect
            }
        }

        private void SendLatestToPeer(ConnectedPeer peer, byte[] payload)
        {
            if (!peer.Active || _retiredTransportPeers.Contains(peer.TransportPeer)) return;
            byte[] wire = SnapshotCodec.WrapLatest(payload, _matchGeneration, _latestOutSeq++);
            try
            {
                _server.Send(peer.TransportPeer, SnapshotCodec.ChannelLatest, wire);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _server.PeerDisconnected -= OnTransportPeerDisconnected;
            _server.Dispose();
            _socket.Dispose();
            _session.Dispose();
        }
    }
}
