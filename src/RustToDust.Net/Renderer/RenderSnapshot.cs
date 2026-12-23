using System;
using System.Collections.Generic;
using System.Numerics;
using MessagePack;
using RustToDust.Core;
using RustToDust.Ymir;

namespace RustToDust.Net.Renderer
{
    public enum RenderSnapshotKind : byte
    {
        Keyframe = 0,
        Delta = 1
    }

    [MessagePackObject]
    public sealed class WalkerVisualSnapshotDto
    {
        [Key(0)] public int LegCount { get; set; }
        [Key(1)] public float GeomScale { get; set; }
        [Key(2)] public bool IsDigitigrade { get; set; }
        [Key(3)] public bool IsArachnidUp { get; set; }
        [Key(4)] public float ComPosX { get; set; }
        [Key(5)] public float ComPosY { get; set; }
        [Key(6)] public float ComPosZ { get; set; }
        [Key(7)] public float ComRotX { get; set; }
        [Key(8)] public float ComRotY { get; set; }
        [Key(9)] public float ComRotZ { get; set; }
        [Key(10)] public float ComRotW { get; set; } = 1f;
        [Key(11)] public float PelvisOffsetX { get; set; }
        [Key(12)] public float PelvisOffsetY { get; set; }
        [Key(13)] public float PelvisOffsetZ { get; set; }
        [Key(14)] public float LeanPitch { get; set; }
        [Key(15)] public float LeanRoll { get; set; }
        [Key(16)] public float[] LegAngles { get; set; } = Array.Empty<float>();
        [Key(17)] public float[] FootNormals { get; set; } = Array.Empty<float>();
        [Key(18)] public float[] LoadG { get; set; } = Array.Empty<float>();

        public static WalkerVisualSnapshotDto FromSnapshot(in WalkerVisualSnapshot snap)
        {
            int legs = Math.Clamp(snap.LegCount, 0, 4);
            var angles = new float[legs * 5];
            var normals = new float[legs * 3];
            var loads = new float[legs];
            for (int i = 0; i < legs; i++)
            {
                var a = snap.LegAngles[i];
                int ab = i * 5;
                angles[ab] = a.HipPitch;
                angles[ab + 1] = a.HipRoll;
                angles[ab + 2] = a.KneeFlex;
                angles[ab + 3] = a.HockFlex;
                angles[ab + 4] = a.AnklePitch;

                var n = snap.FootNormal[i];
                int nb = i * 3;
                normals[nb] = n.X;
                normals[nb + 1] = n.Y;
                normals[nb + 2] = n.Z;

                loads[i] = snap.LoadG[i];
            }

            return new WalkerVisualSnapshotDto
            {
                LegCount = legs,
                GeomScale = snap.GeomScale,
                IsDigitigrade = snap.IsDigitigrade,
                IsArachnidUp = snap.IsArachnidUp,
                ComPosX = snap.ComPos.X,
                ComPosY = snap.ComPos.Y,
                ComPosZ = snap.ComPos.Z,
                ComRotX = snap.ComRot.X,
                ComRotY = snap.ComRot.Y,
                ComRotZ = snap.ComRot.Z,
                ComRotW = snap.ComRot.W,
                PelvisOffsetX = snap.PelvisOffset.X,
                PelvisOffsetY = snap.PelvisOffset.Y,
                PelvisOffsetZ = snap.PelvisOffset.Z,
                LeanPitch = snap.LeanPitch,
                LeanRoll = snap.LeanRoll,
                LegAngles = angles,
                FootNormals = normals,
                LoadG = loads
            };
        }

        public WalkerVisualSnapshot ToSnapshot()
        {
            int legs = Math.Clamp(LegCount, 0, 4);
            var snap = new WalkerVisualSnapshot
            {
                LegCount = legs,
                GeomScale = GeomScale,
                IsDigitigrade = IsDigitigrade,
                IsArachnidUp = IsArachnidUp,
                ComPos = new Vector3(ComPosX, ComPosY, ComPosZ),
                ComRot = new Quaternion(ComRotX, ComRotY, ComRotZ, ComRotW),
                PelvisOffset = new Vector3(PelvisOffsetX, PelvisOffsetY, PelvisOffsetZ),
                LeanPitch = LeanPitch,
                LeanRoll = LeanRoll
            };

            for (int i = 0; i < legs; i++)
            {
                int ab = i * 5;
                if (LegAngles is not null && ab + 4 < LegAngles.Length)
                {
                    snap.LegAngles[i] = new WalkerLegAngles
                    {
                        HipPitch = LegAngles[ab],
                        HipRoll = LegAngles[ab + 1],
                        KneeFlex = LegAngles[ab + 2],
                        HockFlex = LegAngles[ab + 3],
                        AnklePitch = LegAngles[ab + 4]
                    };
                }

                int nb = i * 3;
                if (FootNormals is not null && nb + 2 < FootNormals.Length)
                {
                    snap.FootNormal[i] = new Vector3(FootNormals[nb], FootNormals[nb + 1], FootNormals[nb + 2]);
                }
                else
                {
                    snap.FootNormal[i] = Vector3.UnitY;
                }

                if (LoadG is not null && i < LoadG.Length)
                {
                    snap.LoadG[i] = LoadG[i];
                }
            }

            return snap;
        }
    }

    [MessagePackObject]
    public sealed class StadiumFootballDto
    {
        [Key(0)] public bool Enabled { get; set; }
        [Key(1)] public float PosX { get; set; }
        [Key(2)] public float PosY { get; set; }
        [Key(3)] public float PosZ { get; set; }
        [Key(4)] public float RotX { get; set; }
        [Key(5)] public float RotY { get; set; }
        [Key(6)] public float RotZ { get; set; }
        [Key(7)] public float RotW { get; set; } = 1f;
        [Key(8)] public float VelX { get; set; }
        [Key(9)] public float VelY { get; set; }
        [Key(10)] public float VelZ { get; set; }
        [Key(11)] public bool GoalScoredThisMatch { get; set; }
        [Key(12)] public int LastTouchedByEntityId { get; set; } = -1;
        [Key(13)] public int LastScoringGoalSign { get; set; }
    }

    [MessagePackObject]
    public sealed class RenderContenderPoseDto
    {
        [Key(0)] public int Id { get; set; }
        [Key(1)] public bool Alive { get; set; }
        [Key(2)] public byte LifecycleByte { get; set; }
        [Key(3)] public bool IsInDropPod { get; set; }
        [Key(4)] public float X { get; set; }
        [Key(5)] public float Y { get; set; }
        [Key(6)] public float Z { get; set; }
        [Key(7)] public float RotX { get; set; }
        [Key(8)] public float RotY { get; set; }
        [Key(9)] public float RotZ { get; set; }
        [Key(10)] public float RotW { get; set; } = 1f;
        [Key(11)] public float VelX { get; set; }
        [Key(12)] public float VelY { get; set; }
        [Key(13)] public float VelZ { get; set; }
        [Key(14)] public float AimYaw { get; set; }
        [Key(15)] public float AimPitchDeg { get; set; }
        [Key(16)] public float Throttle { get; set; }
        [Key(17)] public float Steer { get; set; }
        [Key(18)] public bool Fire { get; set; }
        [Key(19)] public bool Brake { get; set; }
        [Key(20)] public float CoreHp { get; set; }
        [Key(21)] public float MaxThermalRatio { get; set; }
        [Key(22)] public float TargetHoverAltY { get; set; }
        [Key(23)] public WalkerVisualSnapshotDto? Walker { get; set; }
    }

    [MessagePackObject]
    public sealed class RenderSpectatorPoseDto
    {
        [Key(0)] public int Id { get; set; }
        [Key(1)] public bool Alive { get; set; }
        [Key(2)] public byte StanceByte { get; set; }
        [Key(3)] public float X { get; set; }
        [Key(4)] public float Y { get; set; }
        [Key(5)] public float Z { get; set; }
        [Key(6)] public float RotX { get; set; }
        [Key(7)] public float RotY { get; set; }
        [Key(8)] public float RotZ { get; set; }
        [Key(9)] public float RotW { get; set; } = 1f;
        [Key(10)] public float VelX { get; set; }
        [Key(11)] public float VelY { get; set; }
        [Key(12)] public float VelZ { get; set; }
        [Key(13)] public float CoreHp { get; set; }
        [Key(14)] public WalkerVisualSnapshotDto? Walker { get; set; }
    }

    [MessagePackObject]
    public sealed class RenderMatchSnapshotDto
    {
        [Key(0)] public RenderSnapshotKind Kind { get; set; }
        [Key(1)] public uint SnapshotSeq { get; set; }
        [Key(2)] public uint MatchGeneration { get; set; }
        [Key(3)] public float SimTime { get; set; }
        [Key(4)] public float SafeRadius { get; set; }
        [Key(5)] public byte Phase { get; set; }
        [Key(6)] public int? WinnerContenderId { get; set; }
        [Key(7)] public int LocalContenderId { get; set; }
        [Key(8)] public InitialMatchStateDto? Keyframe { get; set; }
        [Key(9)] public WeatherState? Weather { get; set; }
        [Key(10)] public List<RenderContenderPoseDto> Contenders { get; set; } = new();
        [Key(11)] public List<RenderSpectatorPoseDto> Spectators { get; set; } = new();
        [Key(12)] public List<OrbitalPodDto> ActivePods { get; set; } = new();
        [Key(13)] public List<GroundDropDto>? GroundDrops { get; set; }
        [Key(14)] public StadiumFootballDto? StadiumFootball { get; set; }
        [Key(15)] public byte[]? DroneSwarmBlob { get; set; }
        [Key(16)] public List<ISimEvent> Events { get; set; } = new();
    }

    public delegate bool WalkerSnapshotSampler(bool isContender, int id, out WalkerVisualSnapshot snap);

    public static class RenderSnapshotBuilder
    {
        public static byte[] Serialize(RenderMatchSnapshotDto dto) =>
            MessagePackSerializer.Serialize(dto);

        public static RenderMatchSnapshotDto Deserialize(ReadOnlyMemory<byte> payload) =>
            MessagePackSerializer.Deserialize<RenderMatchSnapshotDto>(payload);

        public static RenderMatchSnapshotDto CaptureKeyframe(
            IClientArenaSession session,
            uint snapshotSeq,
            uint matchGeneration,
            IReadOnlyList<ISimEvent>? recentEvents = null)
        {
            ArgumentNullException.ThrowIfNull(session);
            return CaptureKeyframe(
                session.ViewState,
                session.LocalContenderId,
                snapshotSeq,
                matchGeneration,
                recentEvents,
                (bool isContender, int id, out WalkerVisualSnapshot snap) =>
                    session.TrySampleInterpolatedWalkerPose(isContender, id, 1f, out snap));
        }

        public static RenderMatchSnapshotDto CaptureDelta(
            IClientArenaSession session,
            uint snapshotSeq,
            uint matchGeneration,
            IReadOnlyList<ISimEvent>? recentEvents = null,
            bool includeGroundDrops = false)
        {
            ArgumentNullException.ThrowIfNull(session);
            return CaptureDelta(
                session.ViewState,
                session.LocalContenderId,
                snapshotSeq,
                matchGeneration,
                recentEvents,
                (bool isContender, int id, out WalkerVisualSnapshot snap) =>
                    session.TrySampleInterpolatedWalkerPose(isContender, id, 1f, out snap),
                includeGroundDrops);
        }

        public static RenderMatchSnapshotDto CaptureKeyframe(
            MatchState state,
            int localContenderId,
            uint snapshotSeq,
            uint matchGeneration,
            IReadOnlyList<ISimEvent>? recentEvents = null,
            WalkerSnapshotSampler? walkerSampler = null)
        {
            ArgumentNullException.ThrowIfNull(state);

            var initial = BuildInitialMatchStateDto(state, matchGeneration);
            var dto = CaptureCommon(
                RenderSnapshotKind.Keyframe,
                state,
                localContenderId,
                snapshotSeq,
                matchGeneration,
                recentEvents,
                walkerSampler,
                includeGroundDrops: true);
            dto.Keyframe = initial;
            return dto;
        }

        public static RenderMatchSnapshotDto CaptureDelta(
            MatchState state,
            int localContenderId,
            uint snapshotSeq,
            uint matchGeneration,
            IReadOnlyList<ISimEvent>? recentEvents = null,
            WalkerSnapshotSampler? walkerSampler = null,
            bool includeGroundDrops = false)
        {
            ArgumentNullException.ThrowIfNull(state);

            return CaptureCommon(
                RenderSnapshotKind.Delta,
                state,
                localContenderId,
                snapshotSeq,
                matchGeneration,
                recentEvents,
                walkerSampler,
                includeGroundDrops);
        }

        private static RenderMatchSnapshotDto CaptureCommon(
            RenderSnapshotKind kind,
            MatchState state,
            int localContenderId,
            uint snapshotSeq,
            uint matchGeneration,
            IReadOnlyList<ISimEvent>? recentEvents,
            WalkerSnapshotSampler? walkerSampler,
            bool includeGroundDrops)
        {
            var dto = new RenderMatchSnapshotDto
            {
                Kind = kind,
                SnapshotSeq = snapshotSeq,
                MatchGeneration = matchGeneration,
                SimTime = state.Time,
                SafeRadius = state.Spectators.SafeRadius,
                Phase = EncodePhase(state.Phase),
                WinnerContenderId = state.WinnerContenderId,
                LocalContenderId = localContenderId,
                Weather = state.Weather.Clone(),
                Contenders = new List<RenderContenderPoseDto>(state.Contenders.Count),
                Spectators = new List<RenderSpectatorPoseDto>(state.Spectators.Spectators.Count),
                ActivePods = BuildActivePodDtos(state),
                GroundDrops = includeGroundDrops ? BuildGroundDropDtos(state) : null,
                StadiumFootball = BuildStadiumFootballDto(state),
                DroneSwarmBlob = state.CameraDrones is { Count: > 0 } drones
                    ? SnapshotCodec.EncodeInitialDroneSwarmBlob(drones)
                    : null,
                Events = recentEvents is { Count: > 0 }
                    ? new List<ISimEvent>(recentEvents)
                    : new List<ISimEvent>()
            };

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                float dx = c.AimX - c.X;
                float dz = c.AimZ - c.Z;
                float horizDist = MathF.Sqrt(dx * dx + dz * dz);
                float aimYaw = horizDist > 1e-4f ? MathF.Atan2(dx, dz) : c.Yaw;
                float aimPitchDeg = horizDist > 1e-4f
                    ? MathF.Atan2(c.AimY - c.Y, horizDist) * (180f / MathF.PI)
                    : 0f;

                WalkerVisualSnapshotDto? walkerDto = null;
                if (c.Grid.Spec.IsWalker &&
                    walkerSampler is not null &&
                    walkerSampler(true, c.Id, out var ws))
                {
                    walkerDto = WalkerVisualSnapshotDto.FromSnapshot(in ws);
                }

                dto.Contenders.Add(new RenderContenderPoseDto
                {
                    Id = c.Id,
                    Alive = c.Alive,
                    LifecycleByte = (byte)c.Lifecycle,
                    IsInDropPod = c.IsInDropPod,
                    X = c.X,
                    Y = c.Y,
                    Z = c.Z,
                    RotX = c.CurrRotX,
                    RotY = c.CurrRotY,
                    RotZ = c.CurrRotZ,
                    RotW = c.CurrRotW,
                    VelX = c.VelX,
                    VelY = c.VelY,
                    VelZ = c.VelZ,
                    AimYaw = aimYaw,
                    AimPitchDeg = aimPitchDeg,
                    Throttle = c.ThrottleCmd,
                    Steer = c.SteerCmd,
                    Fire = c.FireCmd,
                    Brake = c.BrakeCmd,
                    CoreHp = c.Grid.CoreHp,
                    MaxThermalRatio = c.MaxThermalRatio,
                    TargetHoverAltY = float.IsFinite(c.TargetHoverAltY) ? c.TargetHoverAltY : 0f,
                    Walker = walkerDto
                });
            }

            var specs = state.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                WalkerVisualSnapshotDto? walkerDto = null;
                if (s.Grid.Spec.IsWalker &&
                    walkerSampler is not null &&
                    walkerSampler(false, s.Id, out var ws))
                {
                    walkerDto = WalkerVisualSnapshotDto.FromSnapshot(in ws);
                }

                dto.Spectators.Add(new RenderSpectatorPoseDto
                {
                    Id = s.Id,
                    Alive = s.Alive,
                    StanceByte = (byte)s.Stance,
                    X = s.X,
                    Y = s.Y,
                    Z = s.Z,
                    RotX = s.CurrRotX,
                    RotY = s.CurrRotY,
                    RotZ = s.CurrRotZ,
                    RotW = s.CurrRotW,
                    VelX = s.VelX,
                    VelY = s.VelY,
                    VelZ = s.VelZ,
                    CoreHp = s.Grid.CoreHp,
                    Walker = walkerDto
                });
            }

            return dto;
        }

        private static InitialMatchStateDto BuildInitialMatchStateDto(MatchState state, uint matchGeneration)
        {
            var squadIds = new byte[state.Contenders.Count];
            for (int i = 0; i < squadIds.Length; i++)
            {
                squadIds[i] = state.Contenders[i].SquadId;
            }

            int humanCount = 0;
            for (int i = 0; i < state.Contenders.Count; i++)
            {
                if (state.Contenders[i].IsHuman)
                {
                    humanCount++;
                }
            }

            var dto = new InitialMatchStateDto
            {
                MatchGeneration = matchGeneration,
                Seed = state.Seed,
                MapKind = (byte)state.MapKind,
                SquadSize = state.SquadSize,
                ContenderSquadIds = squadIds,
                SimTime = state.Time,
                SafeRadius = state.Spectators.SafeRadius,
                FinalRingCenterX = state.Spectators.FinalCenterX,
                FinalRingCenterZ = state.Spectators.FinalCenterZ,
                Phase = EncodePhase(state.Phase),
                WinnerContenderId = state.WinnerContenderId,
                ConnectedHumans = Math.Max(1, humanCount),
                CurrentWaveIndex = state.OrbitalDrop.CurrentWaveIndex,
                RespawnCutoffReached = state.OrbitalDrop.RespawnCutoffReached,
                Weather = state.Weather.Clone(),
                MapAssetHash = state.SionMap?.AssetFingerprint ?? string.Empty,
                ActivePods = BuildActivePodDtos(state),
                GroundDrops = BuildGroundDropDtos(state)
            };

            var scarSnap = state.ScarLedger.ToSnapshot();
            if (scarSnap.Terrain.Count > 0 ||
                scarSnap.Buildings.Count > 0 ||
                scarSnap.Trees.Count > 0 ||
                (scarSnap.Floodlights is { Count: > 0 }) ||
                (scarSnap.CuratedProps is { Count: > 0 }))
            {
                dto.PersistentScars = ArenaScarLedger.CompressSnapshot(scarSnap);
            }

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                dto.Contenders.Add(new ContenderInitialDto
                {
                    Id = c.Id,
                    Name = c.Name,
                    IsHuman = c.IsHuman,
                    X = c.X,
                    Y = c.Y,
                    Z = c.Z,
                    Yaw = c.Yaw,
                    Kills = c.Kills,
                    Loadout = ArenaSession.BuildContenderLoadoutEvent(c, includeCargo: true),
                    LifecycleByte = (byte)c.Lifecycle,
                    RespawnsRemaining = (byte)Math.Clamp(c.RespawnsRemaining, 0, 255),
                    SquadId = c.SquadId
                });
            }

            var specs = state.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                var mounted = new List<MountedSlotDto>(s.Grid.Mounted.Count);
                for (int m = 0; m < s.Grid.Mounted.Count; m++)
                {
                    mounted.Add(new MountedSlotDto
                    {
                        ModuleId = s.Grid.Mounted[m].Spec.Id,
                        HardpointId = s.Grid.Mounted[m].HardpointId,
                        FireGroupMask = s.Grid.Mounted[m].FireGroupMask
                    });
                }
                dto.Spectators.Add(new SpectatorInitialDto
                {
                    Id = s.Id,
                    SlotIndex = i,
                    InPvs = true,
                    Tier = (byte)s.Tier,
                    Stance = (byte)s.Stance,
                    X = s.X,
                    Y = s.Y,
                    Z = s.Z,
                    Yaw = s.Yaw,
                    ChassisId = s.Grid.Spec.Id,
                    CoreHp = s.Grid.CoreHp,
                    MaxCoreHp = s.Grid.MaxCoreHp,
                    ArmorBytes = s.Grid.QuantizeArmorBytes(),
                    Mounted = mounted
                });
            }

            if (state.CameraDrones is { Count: > 0 } drones)
            {
                dto.InitialDroneSwarmBlob = SnapshotCodec.EncodeInitialDroneSwarmBlob(drones);
            }

            return dto;
        }

        private static List<OrbitalPodDto> BuildActivePodDtos(MatchState state)
        {
            var activePods = state.OrbitalDrop.ActivePods;
            var list = new List<OrbitalPodDto>(activePods.Count);
            for (int i = 0; i < activePods.Count; i++)
            {
                var pod = activePods[i];
                list.Add(new OrbitalPodDto
                {
                    PodId = pod.PodId,
                    PodKind = (byte)pod.PodKind,
                    Phase = (byte)pod.Phase,
                    WaveIndex = pod.WaveIndex,
                    ContenderId = pod.ContenderId,
                    X = pod.X,
                    Y = pod.Y,
                    Z = pod.Z,
                    VelX = pod.VelX,
                    VelY = pod.VelY,
                    VelZ = pod.VelZ,
                    Yaw = pod.Yaw,
                    ChassisId = pod.Chassis?.Id,
                    ModuleId = pod.Module?.Id,
                    RepairKind = (byte)pod.RepairKind,
                    IsContested = pod.IsContested
                });
            }
            return list;
        }

        private static List<GroundDropDto> BuildGroundDropDtos(MatchState state)
        {
            var list = new List<GroundDropDto>(state.GroundDrops.Count);
            for (int i = 0; i < state.GroundDrops.Count; i++)
            {
                var d = state.GroundDrops[i];
                list.Add(new GroundDropDto
                {
                    Id = d.Id,
                    X = d.X,
                    Z = d.Z,
                    ChassisId = d.Chassis?.Id,
                    ModuleId = d.Module?.Id,
                    PickedUp = d.PickedUp,
                    RepairKind = (byte)d.RepairKind,
                    IsContested = d.IsContested,
                    IsSalvagedWreck = d.IsSalvagedWreck,
                    ArmorRatioByte = d.QuantizedArmorRatioByte
                });
            }
            return list;
        }

        private static StadiumFootballDto? BuildStadiumFootballDto(MatchState state)
        {
            var sf = state.StadiumFootball;
            if (!sf.Enabled)
            {
                return null;
            }
            return new StadiumFootballDto
            {
                Enabled = true,
                PosX = sf.PosX,
                PosY = sf.PosY,
                PosZ = sf.PosZ,
                RotX = sf.RotX,
                RotY = sf.RotY,
                RotZ = sf.RotZ,
                RotW = sf.RotW,
                VelX = sf.VelX,
                VelY = sf.VelY,
                VelZ = sf.VelZ,
                GoalScoredThisMatch = sf.GoalScoredThisMatch,
                LastTouchedByEntityId = sf.LastTouchedByEntityId,
                LastScoringGoalSign = sf.LastScoringGoalSign
            };
        }

        internal static byte EncodePhase(MatchPhase phase) => phase switch
        {
            MatchPhase.Completed => 1,
            MatchPhase.Lobby => 2,
            _ => 0
        };

        internal static MatchPhase DecodePhase(byte phase) => phase switch
        {
            1 => MatchPhase.Completed,
            2 => MatchPhase.Lobby,
            _ => MatchPhase.Active
        };
    }
}
