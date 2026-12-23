using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;

namespace RustToDust.Net.Renderer
{
    /// <summary>
    /// Snapshot-driven <see cref="IClientArenaSession"/> for the offscreen renderer daemon
    /// (and deterministic snapshot round-trip tests). Owns no native Ymir physics world;
    /// applies MessagePack <see cref="RenderMatchSnapshotDto"/> keyframes and deltas directly
    /// into a live <see cref="MatchState"/> and performs pure-C# static raycasts.
    /// </summary>
    public sealed class SnapshotArenaSession : IClientArenaSession
    {
        private readonly Func<ArenaMapKind, SionMapData?>? _sharedSionMapProvider;
        private readonly List<ISimEvent> _pendingSimEvents = new(64);
        private readonly Dictionary<int, (WalkerVisualSnapshot Prev, WalkerVisualSnapshot Curr)> _contenderWalkers = new();
        private readonly Dictionary<int, (WalkerVisualSnapshot Prev, WalkerVisualSnapshot Curr)> _spectatorWalkers = new();
        private readonly Dictionary<int, (Vector3 Pos, Quaternion Rot, Vector3 Vel)> _prevPodPoses = new();
        private readonly List<NetCameraDroneRecord> _droneDecodeScratch = new(CameraDroneSwarm.DefaultDroneCount);
        private readonly CameraDroneRenderSample[] _prevDrones = new CameraDroneRenderSample[CameraDroneSwarm.MaxCapacity];
        private readonly CameraDroneRenderSample[] _currDrones = new CameraDroneRenderSample[CameraDroneSwarm.MaxCapacity];
        private int _droneCount;

        private MatchState _viewState;
        private int _localContenderId;
        private uint _matchGeneration;
        private uint _lastSnapshotSeq;
        private bool _hasKeyframe;

        public SnapshotArenaSession(
            Func<ArenaMapKind, SionMapData?>? sharedSionMapProvider = null,
            int initialSeed = 42,
            ArenaMapKind initialMapKind = ArenaMapKind.Desert)
        {
            _sharedSionMapProvider = sharedSionMapProvider;
            SionMapData? sionOverride = initialMapKind == ArenaMapKind.Sion
                ? _sharedSionMapProvider?.Invoke(ArenaMapKind.Sion)
                : null;
            _viewState = new MatchState(
                seed: initialSeed,
                mapKind: initialMapKind,
                skipInitialDrop: true,
                enableCameraDrones: false,
                sionMapOverride: sionOverride,
                buildNavigation: false);
        }

        public MatchState ViewState => _viewState;
        public int LocalContenderId => _localContenderId;
        public ContenderState LocalContender => _viewState.Contenders[Math.Clamp(_localContenderId, 0, _viewState.Contenders.Count - 1)];
        public uint MatchGeneration => _matchGeneration;
        public uint LastSnapshotSeq => _lastSnapshotSeq;
        public bool HasKeyframe => _hasKeyframe;

        public ClientMatchOutcome LocalOutcome
        {
            get
            {
                if (_viewState.Phase != MatchPhase.Completed)
                {
                    return ClientMatchOutcome.Active;
                }
                return _viewState.WinnerContenderId == _localContenderId
                    ? ClientMatchOutcome.Victory
                    : ClientMatchOutcome.Defeat;
            }
        }

        public int LocalDetectedByCount => 0;

        public NetworkStatusSnapshot ConnectionStatus => new(
            NetworkMode.RemoteClient,
            Connected: _hasKeyframe,
            PingMs: 0,
            ConnectedHumans: 1,
            MaxHumans: MatchState.ContenderCount,
            StateLabel: _hasKeyframe ? "Snapshot" : "WaitingKeyframe");

        public IReadOnlyList<OrbitalPod> ActivePods => _viewState.OrbitalDrop.ActivePods;
        public DropWaveState DropWaveState => _viewState.OrbitalDrop.WaveState;
        public IReadOnlyList<DropPodLifecycleEvent> PodEvents => Array.Empty<DropPodLifecycleEvent>();
        public int CameraDroneCapacity => _droneCount;

        public bool ApplySnapshot(RenderMatchSnapshotDto dto)
        {
            ArgumentNullException.ThrowIfNull(dto);

            if (dto.Kind == RenderSnapshotKind.Keyframe)
            {
                if (dto.Keyframe is null)
                {
                    throw new ArgumentException("Keyframe RenderMatchSnapshotDto must include Keyframe InitialMatchStateDto.", nameof(dto));
                }

                ApplyKeyframe(dto, dto.Keyframe);
                return true;
            }

            if (!_hasKeyframe ||
                dto.MatchGeneration != _matchGeneration ||
                dto.SnapshotSeq <= _lastSnapshotSeq)
            {
                return false;
            }

            ApplyDelta(dto);
            return true;
        }

        private void ApplyKeyframe(RenderMatchSnapshotDto dto, InitialMatchStateDto kf)
        {
            _matchGeneration = dto.MatchGeneration;
            _lastSnapshotSeq = dto.SnapshotSeq;
            _hasKeyframe = true;
            _pendingSimEvents.Clear();
            _contenderWalkers.Clear();
            _spectatorWalkers.Clear();
            _prevPodPoses.Clear();
            _droneCount = 0;

            ArenaMapKind mapKind = (ArenaMapKind)kf.MapKind;
            byte squadSize = (byte)Math.Clamp((int)kf.SquadSize, 1, 4);
            SionMapData? sionOverride = mapKind == ArenaMapKind.Sion
                ? _sharedSionMapProvider?.Invoke(ArenaMapKind.Sion)
                : null;

            _viewState = new MatchState(
                seed: kf.Seed,
                mapKind: mapKind,
                skipInitialDrop: true,
                squadSize: squadSize,
                enableCameraDrones: false,
                sionMapOverride: sionOverride,
                buildNavigation: false)
            {
                Time = dto.SimTime,
                Phase = RenderSnapshotBuilder.DecodePhase(dto.Phase),
                WinnerContenderId = dto.WinnerContenderId
            };

            _localContenderId = Math.Clamp(dto.LocalContenderId, 0, _viewState.Contenders.Count - 1);

            if (kf.Weather is not null)
            {
                _viewState.SetWeather(kf.Weather);
            }
            if (dto.Weather is not null)
            {
                _viewState.SetWeather(dto.Weather);
            }

            if (kf.ContenderSquadIds is { Length: > 0 } squadIds)
            {
                int count = Math.Min(squadIds.Length, _viewState.Contenders.Count);
                for (int i = 0; i < count; i++)
                {
                    _viewState.Contenders[i].SquadId = squadIds[i];
                }
            }

            _viewState.Spectators.SetReplicatedFinalCenter(kf.FinalRingCenterX, kf.FinalRingCenterZ);
            _viewState.Spectators.SetReplicatedSafeRadius(dto.SafeRadius > 0f ? dto.SafeRadius : kf.SafeRadius);
            _viewState.OrbitalDrop.ApplyReplicatedWaveState(
                kf.CurrentWaveIndex,
                Math.Min(DropWaveConfig.WaveTimes.Length, kf.CurrentWaveIndex + 1),
                kf.RespawnCutoffReached);

            if (kf.PersistentScars is { Length: > 0 })
            {
                var scarSnap = ArenaScarLedger.DecompressSnapshot(kf.PersistentScars);
                _viewState.ApplyPersistentScars(scarSnap);
            }

            for (int i = 0; i < kf.TerrainStamps.Count; i++)
            {
                _viewState.ApplyTerrainStamp(kf.TerrainStamps[i], recordInLedger: true);
            }

            ApplyGroundDrops(dto.GroundDrops ?? kf.GroundDrops);

            for (int i = 0; i < kf.Contenders.Count; i++)
            {
                var cd = kf.Contenders[i];
                if ((uint)cd.Id >= (uint)_viewState.Contenders.Count) continue;
                var c = _viewState.Contenders[cd.Id];
                c.Name = cd.Name;
                c.IsHuman = cd.IsHuman;
                c.SquadId = cd.SquadId;
                c.Lifecycle = (ContenderLifecycle)cd.LifecycleByte;
                c.RespawnsRemaining = cd.RespawnsRemaining;
                c.X = cd.X;
                c.Y = cd.Y;
                c.Z = cd.Z;
                c.Yaw = cd.Yaw;
                c.Kills = cd.Kills;
                var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, cd.Yaw);
                c.CurrRotX = q.X;
                c.CurrRotY = q.Y;
                c.CurrRotZ = q.Z;
                c.CurrRotW = q.W;
                c.SnapPreviousPose();
                RemoteArenaSession.ApplyLoadoutToContender(c, cd.Loadout);
            }

            for (int i = 0; i < kf.Spectators.Count; i++)
            {
                var sd = kf.Spectators[i];
                int sIdx = sd.SlotIndex >= 0 ? sd.SlotIndex : _viewState.Spectators.ResolveSlotIndex(sd.Id);
                if ((uint)sIdx >= (uint)_viewState.Spectators.Spectators.Count) continue;
                ReplaceSpectatorSlot(sIdx, sd);
            }

            ApplyContenderPoses(dto.Contenders, snapPrevious: true);
            ApplySpectatorPoses(dto.Spectators, snapPrevious: true);
            ApplyPods(dto.ActivePods.Count > 0 ? dto.ActivePods : kf.ActivePods, snapPrevious: true);
            ApplyStadiumFootball(dto.StadiumFootball, snapPrevious: true);
            ApplyDroneSwarmBlob(dto.DroneSwarmBlob ?? kf.InitialDroneSwarmBlob, snapPrevious: true);
            ApplyEvents(dto.Events);
        }

        private void ApplyDelta(RenderMatchSnapshotDto dto)
        {
            _lastSnapshotSeq = dto.SnapshotSeq;
            _localContenderId = Math.Clamp(dto.LocalContenderId, 0, _viewState.Contenders.Count - 1);
            _viewState.Time = dto.SimTime;
            _viewState.Phase = RenderSnapshotBuilder.DecodePhase(dto.Phase);
            _viewState.WinnerContenderId = dto.WinnerContenderId;
            if (dto.SafeRadius > 0f)
            {
                _viewState.Spectators.SetReplicatedSafeRadius(dto.SafeRadius);
            }
            if (dto.Weather is not null)
            {
                _viewState.SetWeather(dto.Weather);
            }

            ApplyContenderPoses(dto.Contenders, snapPrevious: false);
            ApplySpectatorPoses(dto.Spectators, snapPrevious: false);
            ApplyPods(dto.ActivePods, snapPrevious: false);
            if (dto.GroundDrops is not null)
            {
                ApplyGroundDrops(dto.GroundDrops);
            }
            ApplyStadiumFootball(dto.StadiumFootball, snapPrevious: false);
            if (dto.DroneSwarmBlob is not null)
            {
                ApplyDroneSwarmBlob(dto.DroneSwarmBlob, snapPrevious: false);
            }
            ApplyEvents(dto.Events);
        }

        private void ApplyContenderPoses(List<RenderContenderPoseDto> poses, bool snapPrevious)
        {
            for (int i = 0; i < poses.Count; i++)
            {
                var p = poses[i];
                if ((uint)p.Id >= (uint)_viewState.Contenders.Count) continue;
                var c = _viewState.Contenders[p.Id];

                if (!snapPrevious)
                {
                    c.PrevX = c.X;
                    c.PrevY = c.Y;
                    c.PrevZ = c.Z;
                    c.PrevRotX = c.CurrRotX;
                    c.PrevRotY = c.CurrRotY;
                    c.PrevRotZ = c.CurrRotZ;
                    c.PrevRotW = c.CurrRotW;
                }

                c.Lifecycle = (ContenderLifecycle)p.LifecycleByte;
                c.X = p.X;
                c.Y = p.Y;
                c.Z = p.Z;
                Quaternion q = NormalizeOrIdentity(new Quaternion(p.RotX, p.RotY, p.RotZ, p.RotW));
                c.CurrRotX = q.X;
                c.CurrRotY = q.Y;
                c.CurrRotZ = q.Z;
                c.CurrRotW = q.W;
                c.VelX = p.VelX;
                c.VelY = p.VelY;
                c.VelZ = p.VelZ;
                c.Speed = MathF.Sqrt(p.VelX * p.VelX + p.VelZ * p.VelZ);
                Vector3 fwd = Vector3.Transform(Vector3.UnitZ, q);
                c.Yaw = MathF.Atan2(fwd.X, fwd.Z);
                c.AimX = p.X + MathF.Sin(p.AimYaw) * 25f;
                c.AimZ = p.Z + MathF.Cos(p.AimYaw) * 25f;
                c.AimY = p.Y + MathF.Tan(p.AimPitchDeg * (MathF.PI / 180f)) * 25f;
                c.ThrottleCmd = p.Throttle;
                c.SteerCmd = p.Steer;
                c.FireCmd = p.Fire;
                c.BrakeCmd = p.Brake;
                c.MaxThermalRatio = p.MaxThermalRatio;
                c.TargetHoverAltY = p.TargetHoverAltY;

                float coreHp = p.Alive ? p.CoreHp : 0f;
                c.Grid.ApplyReplicatedCoreHp(coreHp);

                if (snapPrevious)
                {
                    c.SnapPreviousPose();
                }

                if (p.Walker is not null)
                {
                    var snap = p.Walker.ToSnapshot();
                    if (!snapPrevious && _contenderWalkers.TryGetValue(p.Id, out var prevEntry))
                    {
                        _contenderWalkers[p.Id] = (prevEntry.Curr, snap);
                    }
                    else
                    {
                        _contenderWalkers[p.Id] = (snap, snap);
                    }
                }
                else
                {
                    _contenderWalkers.Remove(p.Id);
                }
            }
        }

        private void ApplySpectatorPoses(List<RenderSpectatorPoseDto> poses, bool snapPrevious)
        {
            for (int i = 0; i < poses.Count; i++)
            {
                var p = poses[i];
                int sIdx = _viewState.Spectators.ResolveSlotIndex(p.Id);
                if ((uint)sIdx >= (uint)_viewState.Spectators.Spectators.Count) continue;
                var s = _viewState.Spectators.Spectators[sIdx];

                if (!snapPrevious)
                {
                    s.PrevX = s.X;
                    s.PrevY = s.Y;
                    s.PrevZ = s.Z;
                    s.PrevRotX = s.CurrRotX;
                    s.PrevRotY = s.CurrRotY;
                    s.PrevRotZ = s.CurrRotZ;
                    s.PrevRotW = s.CurrRotW;
                }

                s.Stance = (SpectatorStance)p.StanceByte;
                s.X = p.X;
                s.Y = p.Y;
                s.Z = p.Z;
                Quaternion q = NormalizeOrIdentity(new Quaternion(p.RotX, p.RotY, p.RotZ, p.RotW));
                s.CurrRotX = q.X;
                s.CurrRotY = q.Y;
                s.CurrRotZ = q.Z;
                s.CurrRotW = q.W;
                s.VelX = p.VelX;
                s.VelY = p.VelY;
                s.VelZ = p.VelZ;
                Vector3 fwd = Vector3.Transform(Vector3.UnitZ, q);
                s.Yaw = MathF.Atan2(fwd.X, fwd.Z);
                s.Grid.ApplyReplicatedCoreHp(p.Alive ? p.CoreHp : 0f);

                if (snapPrevious)
                {
                    s.SnapPreviousPose();
                }

                if (p.Walker is not null)
                {
                    var snap = p.Walker.ToSnapshot();
                    if (!snapPrevious && _spectatorWalkers.TryGetValue(p.Id, out var prevEntry))
                    {
                        _spectatorWalkers[p.Id] = (prevEntry.Curr, snap);
                    }
                    else
                    {
                        _spectatorWalkers[p.Id] = (snap, snap);
                    }
                }
                else
                {
                    _spectatorWalkers.Remove(p.Id);
                }
            }
        }

        private void ApplyPods(List<OrbitalPodDto> pods, bool snapPrevious)
        {
            if (snapPrevious)
            {
                _prevPodPoses.Clear();
            }
            else
            {
                _prevPodPoses.Clear();
                var curPods = _viewState.OrbitalDrop.ActivePods;
                for (int i = 0; i < curPods.Count; i++)
                {
                    var pod = curPods[i];
                    _prevPodPoses[pod.PodId] = (
                        new Vector3(pod.X, pod.Y, pod.Z),
                        Quaternion.CreateFromAxisAngle(Vector3.UnitY, pod.Yaw),
                        new Vector3(pod.VelX, pod.VelY, pod.VelZ));
                }
            }

            _viewState.OrbitalDrop.ApplyReplicatedActivePods(pods, QueryDropSurface);
        }

        private void ApplyGroundDrops(List<GroundDropDto> drops)
        {
            _viewState.GroundDrops.Clear();
            for (int i = 0; i < drops.Count; i++)
            {
                var gd = drops[i];
                var d = _viewState.ApplyReplicatedDropSpawned(
                    gd.Id,
                    gd.X,
                    gd.Z,
                    gd.ChassisId is not null && Catalog.ChassisById.TryGetValue(gd.ChassisId, out var cs) ? cs : null,
                    Catalog.TryGetModule(gd.ModuleId, out var ms) ? ms : null,
                    (FieldRepairKind)gd.RepairKind,
                    gd.IsContested,
                    gd.IsSalvagedWreck,
                    GroundDrop.DequantizeArmorRatio(gd.ArmorRatioByte));
                d.PickedUp = gd.PickedUp;
            }
        }

        private void ApplyStadiumFootball(StadiumFootballDto? sf, bool snapPrevious)
        {
            if (sf is null || !_viewState.StadiumFootball.Enabled)
            {
                return;
            }
            _viewState.StadiumFootball.GoalScoredThisMatch = sf.GoalScoredThisMatch;
            _viewState.StadiumFootball.LastTouchedByEntityId = sf.LastTouchedByEntityId;
            _viewState.StadiumFootball.LastScoringGoalSign = sf.LastScoringGoalSign;
            Quaternion q = NormalizeOrIdentity(new Quaternion(sf.RotX, sf.RotY, sf.RotZ, sf.RotW));
            _viewState.StadiumFootball.ApplyPose(
                new Vector3(sf.PosX, sf.PosY, sf.PosZ),
                q,
                new Vector3(sf.VelX, sf.VelY, sf.VelZ),
                snapPrev: snapPrevious);
        }

        private void ApplyDroneSwarmBlob(byte[]? blob, bool snapPrevious)
        {
            if (blob is null || blob.Length < 2)
            {
                return;
            }

            int prevCount = _droneCount;
            if (!snapPrevious && prevCount > 0)
            {
                Array.Copy(_currDrones, _prevDrones, prevCount);
            }

            ushort count = SnapshotCodec.DecodeInitialDroneSwarmBlob(blob, _droneDecodeScratch);
            int clamped = Math.Min((int)count, CameraDroneSwarm.MaxCapacity);
            _droneCount = clamped;

            for (int i = 0; i < _droneDecodeScratch.Count && i < clamped; i++)
            {
                var rec = _droneDecodeScratch[i];
                var sample = new CameraDroneRenderSample(
                    DroneId: rec.DroneId,
                    Pos: rec.Pos,
                    Vel: rec.Vel,
                    Yaw: rec.Yaw,
                    Pitch: rec.Pitch,
                    Lifecycle: rec.Lifecycle,
                    Intensity: rec.Intensity,
                    HealthQuarter: rec.HealthQuarter,
                    SpotlightOn: rec.SpotlightOn);
                _currDrones[i] = sample;
                if (snapPrevious || i >= prevCount)
                {
                    _prevDrones[i] = sample;
                }
            }
        }

        private void ApplyEvents(List<ISimEvent> events)
        {
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                switch (ev)
                {
                    case ShotFiredEvent shot:
                        _viewState.Tracers.Add(new TracerEvent(
                            shot.StartX, shot.StartY, shot.StartZ,
                            shot.EndX, shot.EndY, shot.EndZ,
                            shot.ColorRgba,
                            shot.Ttl,
                            (WeaponVisualClass)shot.WeaponClass,
                            shot.WeaponId,
                            shot.TracerId));
                        break;
                    case HitImpactEvent hit:
                        _viewState.HitEvents.Add(new HitFeedbackEvent(
                            hit.EventId,
                            hit.HitX, hit.HitY, hit.HitZ,
                            hit.NormalX, hit.NormalY, hit.NormalZ,
                            hit.SourceX, hit.SourceY, hit.SourceZ,
                            (HitTargetKind)hit.TargetKind,
                            hit.TargetId,
                            hit.CellX, hit.CellY,
                            (WeaponVisualClass)hit.WeaponClass,
                            hit.WeaponId,
                            hit.IsAirburst,
                            hit.Ttl));
                        if (hit.TargetKind == (byte)HitTargetKind.Contender &&
                            (uint)hit.TargetId < (uint)_viewState.Contenders.Count)
                        {
                            _viewState.Contenders[hit.TargetId].Grid.ApplyReplicatedDamage(
                                hit.CellX, hit.CellY, hit.NewCellArmor, hit.NewCellTemp, hit.NewCoreHp, hit.HitSequence);
                        }
                        else if (hit.TargetKind == (byte)HitTargetKind.Spectator)
                        {
                            int sIdx = _viewState.Spectators.ResolveSlotIndex(hit.TargetId);
                            if ((uint)sIdx < (uint)_viewState.Spectators.Spectators.Count)
                            {
                                _viewState.Spectators.Spectators[sIdx].Grid.ApplyReplicatedDamage(
                                    hit.CellX, hit.CellY, hit.NewCellArmor, hit.NewCellTemp, hit.NewCoreHp, hit.HitSequence);
                            }
                        }
                        break;
                    case TerrainStampEvent stamp:
                        _viewState.ApplyTerrainStamp(stamp, recordInLedger: true);
                        break;
                    case BuildingFractureEvent bldgEv:
                        _viewState.ApplyBuildingFracture(bldgEv.BuildingId, bldgEv.CollapsedMask, bldgEv.DamagedMask, recordInLedger: true);
                        break;
                    case WallBreachEvent wallEv:
                        _viewState.ApplyWallCellBreach(wallEv, recordInLedger: true);
                        break;
                    case TreeStateEvent treeEv:
                        if (!treeEv.IsCrackOnly)
                        {
                            _viewState.ApplyTreeState(treeEv.TreeId, (SionTreeState)treeEv.State, recordInLedger: true);
                        }
                        break;
                    case FloodlightStateEvent floodEv:
                        _viewState.ApplyFloodlightState(floodEv.TowerId, (FloodlightState)floodEv.State, floodEv.CollapseYaw, recordInLedger: true);
                        break;
                    case CuratedPropStateEvent propEv:
                        if (!propEv.IsCrackOnly)
                        {
                            _viewState.ApplyCuratedPropState(propEv.PropId, (CuratedPropState)propEv.State, recordInLedger: true);
                        }
                        break;
                    case ArenaRepairEvent:
                        _viewState.RepairArenaScars();
                        break;
                    case ContenderLoadoutEvent cl:
                        if ((uint)cl.ContenderId < (uint)_viewState.Contenders.Count)
                        {
                            RemoteArenaSession.ApplyLoadoutToContender(_viewState.Contenders[cl.ContenderId], cl);
                        }
                        break;
                    case ContenderRepairEvent cr:
                        if ((uint)cr.ContenderId < (uint)_viewState.Contenders.Count)
                        {
                            var c = _viewState.Contenders[cr.ContenderId];
                            c.Grid.ApplyReplicatedRepair(cr.NewCoreHp, cr.ArmorBytes);
                            c.ActiveHoTRemainingSec = cr.HoTRemainingSec;
                            c.ActiveHoTKind = (FieldRepairKind)cr.HoTKind;
                            c.ActiveHoTPauseSec = cr.HoTPauseSec;
                        }
                        break;
                    case WeatherUpdatedEvent wu:
                        if (wu.Weather is not null)
                        {
                            _viewState.SetWeather(wu.Weather);
                        }
                        break;
                    case DropSpawnedEvent ds:
                        _viewState.ApplyReplicatedDropSpawned(
                            ds.DropId,
                            ds.X,
                            ds.Z,
                            ds.ChassisId is not null && Catalog.ChassisById.TryGetValue(ds.ChassisId, out var cs) ? cs : null,
                            Catalog.TryGetModule(ds.ModuleId, out var ms) ? ms : null,
                            (FieldRepairKind)ds.RepairKind,
                            ds.IsContested,
                            ds.IsSalvagedWreck,
                            GroundDrop.DequantizeArmorRatio(ds.ArmorRatioByte));
                        break;
                    case DropPickedUpEvent dp:
                        for (int d = 0; d < _viewState.GroundDrops.Count; d++)
                        {
                            if (_viewState.GroundDrops[d].Id == dp.DropId)
                            {
                                _viewState.GroundDrops[d].PickedUp = true;
                                break;
                            }
                        }
                        break;
                    case StadiumFootballStateEvent sf:
                        if (_viewState.StadiumFootball.Enabled)
                        {
                            _viewState.StadiumFootball.GoalScoredThisMatch = sf.GoalScoredThisMatch;
                            _viewState.StadiumFootball.LastTouchedByEntityId = sf.LastTouchedByEntityId;
                            Quaternion q = NormalizeOrIdentity(new Quaternion(sf.RotX, sf.RotY, sf.RotZ, sf.RotW));
                            _viewState.StadiumFootball.ApplyPose(
                                new Vector3(sf.PosX, sf.PosY, sf.PosZ),
                                q,
                                new Vector3(sf.VelX, sf.VelY, sf.VelZ),
                                snapPrev: sf.SnapPrev);
                        }
                        break;
                    case StadiumGoalEvent sg:
                        if (_viewState.StadiumFootball.Enabled)
                        {
                            _viewState.StadiumFootball.GoalScoredThisMatch = true;
                            _viewState.StadiumFootball.LastScoringGoalSign = sg.GoalSign;
                        }
                        break;
                }

                _pendingSimEvents.Add(ev);
            }
        }

        private void ReplaceSpectatorSlot(int slotIndex, SpectatorInitialDto sd)
        {
            var prev = _viewState.Spectators.Spectators[slotIndex];
            if (!Catalog.TryGetChassisSpecOrExemplar(sd.ChassisId, out var spec))
            {
                spec = prev.Grid.Spec;
            }
            var grid = new ChassisGrid(spec);
            float resolvedMaxCore = sd.MaxCoreHp > 0f ? sd.MaxCoreHp : grid.MaxCoreHp;
            float resolvedCore = sd.CoreHp >= 0f ? sd.CoreHp : resolvedMaxCore;
            var mounted = new List<(string, string, byte)>(sd.Mounted.Count);
            for (int m = 0; m < sd.Mounted.Count; m++)
            {
                mounted.Add((sd.Mounted[m].ModuleId, sd.Mounted[m].HardpointId, sd.Mounted[m].FireGroupMask));
            }

            if (sd.ArmorBytes is null || sd.ArmorBytes.Length == 0)
            {
                int cellCount = spec.Width * spec.Height;
                Span<byte> fullArmor = cellCount <= 256 ? stackalloc byte[cellCount] : new byte[cellCount];
                fullArmor.Fill(byte.MaxValue);
                grid.ApplyReplicatedLoadout(
                    spec,
                    resolvedCore,
                    resolvedMaxCore,
                    fullArmor,
                    mounted,
                    null,
                    id => Catalog.TryGetModule(id, out var ms) ? ms : null);
            }
            else
            {
                grid.ApplyReplicatedLoadout(
                    spec,
                    resolvedCore,
                    resolvedMaxCore,
                    sd.ArmorBytes,
                    mounted,
                    null,
                    id => Catalog.TryGetModule(id, out var ms) ? ms : null);
            }

            var tier = (SpectatorTier)sd.Tier;
            var (radarSig, aimSpread, maxSpeed, prefRange) = SpectatorLoadouts.GetTierDefaults(tier, grid.Spec);
            var fresh = new SpectatorState(
                sd.Id,
                tier,
                grid,
                prev.RingAngle,
                prev.RingOffset,
                radarSig,
                aimSpread,
                maxSpeed,
                prefRange)
            {
                Stance = (SpectatorStance)sd.Stance,
                X = sd.X,
                Y = sd.Y,
                Z = sd.Z,
                Yaw = sd.Yaw,
                TargetHoverAltY = grid.Spec.IsVtol ? (sd.Y - grid.Spec.HalfHeight) : 0f
            };
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, sd.Yaw);
            fresh.CurrRotX = q.X;
            fresh.CurrRotY = q.Y;
            fresh.CurrRotZ = q.Z;
            fresh.CurrRotW = q.W;
            fresh.SnapPreviousPose();
            _viewState.Spectators.ApplyReplicatedSlotReplacement(slotIndex, fresh);
        }

        private DropSurfaceSample QueryDropSurface(float x, float z, float footRadius, float referenceMaxY)
        {
            float y = _viewState.Terrain.SampleHeight(x, z);
            var (nx, ny, nz) = _viewState.Terrain.SampleNormal(x, z);
            return new DropSurfaceSample(
                SurfaceY: y,
                Normal: new Vector3(nx, ny, nz),
                IsBuildingRoof: false,
                IsFlatRoofValid: false,
                IsInsideBuildingFootprint: false);
        }

        public bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem)
        {
            if ((uint)contenderId < (uint)_viewState.Contenders.Count)
            {
                var c = _viewState.Contenders[contenderId];
                mem = new PlayerContactMemory
                {
                    VisibleToPlayer = true,
                    HasEverBeenSeen = true,
                    LastSeenAge = 0f,
                    LastSeenX = c.X,
                    LastSeenZ = c.Z
                };
                return true;
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem)
        {
            int idx = _viewState.Spectators.ResolveSlotIndex(spectatorId);
            if ((uint)idx < (uint)_viewState.Spectators.Spectators.Count)
            {
                var s = _viewState.Spectators.Spectators[idx];
                mem = new PlayerContactMemory
                {
                    VisibleToPlayer = true,
                    HasEverBeenSeen = true,
                    LastSeenAge = 0f,
                    LastSeenX = s.X,
                    LastSeenZ = s.Z
                };
                return true;
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public bool IsContenderVisible(int contenderId) =>
            (uint)contenderId < (uint)_viewState.Contenders.Count;

        public bool IsSpectatorVisible(int spectatorId) =>
            _viewState.Spectators.ResolveSlotIndex(spectatorId) >= 0;

        public void BeginRenderFrame(double dt, float physicsAlpha)
        {
        }

        public void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick)
        {
        }

        public void DrainSimEvents(List<ISimEvent> dest)
        {
            ArgumentNullException.ThrowIfNull(dest);
            if (_pendingSimEvents.Count == 0)
            {
                return;
            }
            dest.AddRange(_pendingSimEvents);
            _pendingSimEvents.Clear();
        }

        public bool RequestEquipCargo(int cargoIndex, string hardpointId) => false;
        public bool RequestJettisonCargo(int cargoIndex) => false;
        public bool RequestJettisonMounted(string hardpointId) => false;
        public bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask) => false;
        public bool RequestToggleChainFireGroup(int groupIndex) => false;
        public bool RequestAutoAssignWeaponGroups() => false;
        public void RequestNewMatch(int seed, ArenaMapKind mapKind) { }

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha)
        {
            if ((uint)contenderId >= (uint)_viewState.Contenders.Count)
            {
                return (Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            }
            var c = _viewState.Contenders[contenderId];
            float t = Math.Clamp(alpha, 0f, 1f);
            Vector3 p0 = new(c.PrevX, c.PrevY, c.PrevZ);
            Vector3 p1 = new(c.X, c.Y, c.Z);
            Quaternion q0 = NormalizeOrIdentity(new Quaternion(c.PrevRotX, c.PrevRotY, c.PrevRotZ, c.PrevRotW));
            Quaternion q1 = NormalizeOrIdentity(new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW));
            Vector3 vel = new(c.VelX, c.VelY, c.VelZ);
            if (Vector3.DistanceSquared(p0, p1) > 256f)
            {
                return (p1, q1, vel);
            }
            return (Vector3.Lerp(p0, p1, t), SlerpShortest(q0, q1, t), vel);
        }

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha)
        {
            int idx = _viewState.Spectators.ResolveSlotIndex(spectatorId);
            if ((uint)idx >= (uint)_viewState.Spectators.Spectators.Count)
            {
                return (Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            }
            var s = _viewState.Spectators.Spectators[idx];
            float t = Math.Clamp(alpha, 0f, 1f);
            Vector3 p0 = new(s.PrevX, s.PrevY, s.PrevZ);
            Vector3 p1 = new(s.X, s.Y, s.Z);
            Quaternion q0 = NormalizeOrIdentity(new Quaternion(s.PrevRotX, s.PrevRotY, s.PrevRotZ, s.PrevRotW));
            Quaternion q1 = NormalizeOrIdentity(new Quaternion(s.CurrRotX, s.CurrRotY, s.CurrRotZ, s.CurrRotW));
            Vector3 vel = new(s.VelX, s.VelY, s.VelZ);
            if (Vector3.DistanceSquared(p0, p1) > 256f)
            {
                return (p1, q1, vel);
            }
            return (Vector3.Lerp(p0, p1, t), SlerpShortest(q0, q1, t), vel);
        }

        public bool TryGetInterpolatedPodPose(int podId, float alpha, out Vector3 pos, out Quaternion rot, out Vector3 vel)
        {
            var pods = _viewState.OrbitalDrop.ActivePods;
            for (int i = 0; i < pods.Count; i++)
            {
                var pod = pods[i];
                if (pod.PodId != podId) continue;

                Vector3 p1 = new(pod.X, pod.Y, pod.Z);
                Quaternion q1 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, pod.Yaw);
                Vector3 v1 = new(pod.VelX, pod.VelY, pod.VelZ);
                if (_prevPodPoses.TryGetValue(podId, out var prev) &&
                    Vector3.DistanceSquared(prev.Pos, p1) <= 400f)
                {
                    float t = Math.Clamp(alpha, 0f, 1f);
                    pos = Vector3.Lerp(prev.Pos, p1, t);
                    rot = SlerpShortest(prev.Rot, q1, t);
                    vel = Vector3.Lerp(prev.Vel, v1, t);
                    return true;
                }

                pos = p1;
                rot = q1;
                vel = v1;
                return true;
            }

            pos = Vector3.Zero;
            rot = Quaternion.Identity;
            vel = Vector3.Zero;
            return false;
        }

        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap)
        {
            var map = isContender ? _contenderWalkers : _spectatorWalkers;
            if (map.TryGetValue(id, out var entry))
            {
                snap = WalkerVisualSnapshot.Interpolate(in entry.Prev, in entry.Curr, alpha);
                return true;
            }
            snap = default;
            return false;
        }

        public int SampleInterpolatedCameraDrones(float alpha, Span<CameraDroneRenderSample> dest)
        {
            int count = Math.Min(_droneCount, dest.Length);
            float t = Math.Clamp(alpha, 0f, 1f);
            for (int i = 0; i < count; i++)
            {
                ref readonly var a = ref _prevDrones[i];
                ref readonly var b = ref _currDrones[i];
                if (a.DroneId != b.DroneId || Vector3.DistanceSquared(a.Pos, b.Pos) > 256f)
                {
                    dest[i] = b;
                }
                else
                {
                    dest[i] = new CameraDroneRenderSample(
                        DroneId: b.DroneId,
                        Pos: Vector3.Lerp(a.Pos, b.Pos, t),
                        Vel: Vector3.Lerp(a.Vel, b.Vel, t),
                        Yaw: LerpAngle(a.Yaw, b.Yaw, t),
                        Pitch: a.Pitch + (b.Pitch - a.Pitch) * t,
                        Lifecycle: b.Lifecycle,
                        Intensity: b.Intensity,
                        HealthQuarter: b.HealthQuarter,
                        SpotlightOn: b.SpotlightOn);
                }
            }
            return count;
        }

        public ClientRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation) =>
            CastStaticWorldRayClosest(origin, translation);

        public ClientRayHit CastStaticWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
            {
                return new ClientRayHit(false, 0UL, Vector3.Zero, Vector3.UnitY, 1f);
            }

            float maxDist = translation.Length();
            if (!float.IsFinite(maxDist) || maxDist <= 1e-5f)
            {
                return new ClientRayHit(false, 0UL, Vector3.Zero, Vector3.UnitY, 1f);
            }

            Vector3 dir = translation / maxDist;
            float bestDist = maxDist;
            bool hit = false;
            Vector3 bestPoint = Vector3.Zero;
            Vector3 bestNormal = Vector3.UnitY;

            if (_viewState.Terrain.Raycast(
                    origin.X, origin.Y, origin.Z,
                    dir.X, dir.Y, dir.Z,
                    bestDist,
                    out float tx, out float ty, out float tz, out float tDist) &&
                tDist <= bestDist)
            {
                hit = true;
                bestDist = tDist;
                bestPoint = new Vector3(tx, ty, tz);
                var (nx, ny, nz) = _viewState.Terrain.SampleNormal(tx, tz);
                bestNormal = new Vector3(nx, ny, nz);
            }

            if (_viewState.SionCity is { } sionCity &&
                sionCity.TryRaycastBuildings(
                    origin.X, origin.Y, origin.Z,
                    dir.X, dir.Y, dir.Z,
                    bestDist,
                    out float bDist) &&
                bDist < bestDist)
            {
                hit = true;
                bestDist = bDist;
                bestPoint = origin + dir * bDist;
                bestNormal = -dir;
            }

            var coverBoxes = _viewState.ArenaCoverBoxes;
            for (int i = 0; i < coverBoxes.Count; i++)
            {
                var box = coverBoxes[i];
                if (SionCityDestructionState.TryRaycastAabb(
                        origin.X, origin.Y, origin.Z,
                        dir.X, dir.Y, dir.Z,
                        bestDist,
                        new Vector3(box.X - box.HalfX, box.Y - box.HalfY, box.Z - box.HalfZ),
                        new Vector3(box.X + box.HalfX, box.Y + box.HalfY, box.Z + box.HalfZ),
                        out float boxDist,
                        out Vector3 boxNormal) &&
                    boxDist < bestDist)
                {
                    hit = true;
                    bestDist = boxDist;
                    bestPoint = origin + dir * boxDist;
                    bestNormal = boxNormal;
                }
            }

            if (!hit)
            {
                return new ClientRayHit(false, 0UL, Vector3.Zero, Vector3.UnitY, 1f);
            }

            return new ClientRayHit(
                Hit: true,
                StableId: 0UL,
                Point: bestPoint,
                Normal: bestNormal,
                Fraction: Math.Clamp(bestDist / maxDist, 0f, 1f));
        }

        public void Dispose()
        {
            _pendingSimEvents.Clear();
            _contenderWalkers.Clear();
            _spectatorWalkers.Clear();
            _prevPodPoses.Clear();
        }

        private static Quaternion NormalizeOrIdentity(Quaternion q)
        {
            float lenSq = q.LengthSquared();
            return lenSq > 1e-6f && float.IsFinite(lenSq) ? Quaternion.Normalize(q) : Quaternion.Identity;
        }

        private static Quaternion SlerpShortest(Quaternion a, Quaternion b, float t)
        {
            if (Quaternion.Dot(a, b) < 0f)
            {
                b = -b;
            }
            return Quaternion.Slerp(a, b, t);
        }

        private static float LerpAngle(float a, float b, float t)
        {
            float diff = (b - a) % MathF.Tau;
            if (diff > MathF.PI) diff -= MathF.Tau;
            if (diff < -MathF.PI) diff += MathF.Tau;
            return a + diff * t;
        }
    }
}
