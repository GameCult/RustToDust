using System;
using System.Collections.Generic;
using MessagePack;

namespace RustToDust.Core
{
    public enum TerrainStampKind : byte
    {
        Crater = 0,
        Scorch = 1,
        Track = 2,
        Rubble = 3,
        RubbleTalus = 4
    }

    public enum SlotControlReason : byte
    {
        Joined = 0,
        HandedToAi = 1,
        Reclaimed = 2,
        Eliminated = 3
    }

    [Union(0, typeof(ShotFiredEvent))]
    [Union(1, typeof(HitImpactEvent))]
    [Union(2, typeof(TerrainStampEvent))]
    [Union(3, typeof(DropSpawnedEvent))]
    [Union(4, typeof(DropPickedUpEvent))]
    [Union(5, typeof(ContenderLoadoutEvent))]
    [Union(6, typeof(EntitySlotControlEvent))]
    [Union(7, typeof(BroadcastLineEvent))]
    [Union(8, typeof(ContenderEliminatedEvent))]
    [Union(9, typeof(SpectatorDestroyedEvent))]
    [Union(10, typeof(OverheatAlertEvent))]
    [Union(11, typeof(MatchResetEvent))]
    [Union(12, typeof(DropPodEvent))]
    [Union(13, typeof(OrdnanceNodeEvent))]
    [Union(14, typeof(MatchStartedEvent))]
    [Union(15, typeof(BuildingFractureEvent))]
    [Union(16, typeof(TreeStateEvent))]
    [Union(17, typeof(ArenaRepairEvent))]
    [Union(18, typeof(LockedTargetTelemetryEvent))]
    [Union(19, typeof(WeatherUpdatedEvent))]
    [Union(20, typeof(WallBreachEvent))]
    [Union(21, typeof(FloodlightStateEvent))]
    [Union(22, typeof(ContenderRepairEvent))]
    [Union(23, typeof(DroneDestroyedEvent))]
    [Union(24, typeof(SpectatorReinforcedEvent))]
    public interface ISimEvent
    {
    }

    [MessagePackObject]
    public sealed class OrdnanceNodeEvent : ISimEvent
    {
        [Key(0)] public int OrdnanceId { get; set; }
        [Key(1)] public int ParentOrdnanceId { get; set; }
        [Key(2)] public byte Kind { get; set; }
        [Key(3)] public bool IsSpectatorShooter { get; set; }
        [Key(4)] public int ShooterId { get; set; }
        [Key(5)] public ProceduralWeaponKey? WeaponKey { get; set; }
        [Key(6)] public byte NodeDefIndex { get; set; }
        [Key(7)] public float PosX { get; set; }
        [Key(8)] public float PosY { get; set; }
        [Key(9)] public float PosZ { get; set; }
        [Key(10)] public float VelX { get; set; }
        [Key(11)] public float VelY { get; set; }
        [Key(12)] public float VelZ { get; set; }
        [Key(13)] public int TargetEntityId { get; set; } = -1;
        [Key(14)] public bool TargetIsSpectator { get; set; }
        [Key(15)] public float SimTime { get; set; }
        [Key(16)] public byte VisualShape { get; set; }
        [Key(17)] public uint ColorRgba { get; set; }
    }

    public enum DropPodEventKind : byte
    {
        WaveAnnounced = 0,
        PodLaunched = 1,
        PodRetroBurnStart = 2,
        PodTouchdownBlowPetals = 3,
        PodCancelled = 4
    }

    [MessagePackObject]
    public sealed class DropPodEvent : ISimEvent
    {
        [Key(0)] public long EventId { get; set; }
        [Key(1)] public byte Kind { get; set; }
        [Key(2)] public int WaveIndex { get; set; }
        [Key(3)] public int PodId { get; set; }
        [Key(4)] public byte PodKind { get; set; }
        [Key(5)] public int ContenderId { get; set; } = -1;
        [Key(6)] public float X { get; set; }
        [Key(7)] public float Y { get; set; }
        [Key(8)] public float Z { get; set; }
        [Key(9)] public float VelX { get; set; }
        [Key(10)] public float VelY { get; set; }
        [Key(11)] public float VelZ { get; set; }
        [Key(12)] public float NormalX { get; set; }
        [Key(13)] public float NormalY { get; set; }
        [Key(14)] public float NormalZ { get; set; }
        [Key(15)] public string? ChassisId { get; set; }
        [Key(16)] public string? ModuleId { get; set; }
        [Key(17)] public int DropId { get; set; }
        [Key(18)] public bool RespawnsClosed { get; set; }
        [Key(19)] public int GearCount { get; set; }
        [Key(20)] public int RespawnCount { get; set; }
        [Key(21)] public byte RepairKind { get; set; }
        [Key(22)] public bool IsContested { get; set; }
    }

    [MessagePackObject]
    public sealed class ShotFiredEvent : ISimEvent
    {
        [Key(0)] public int TracerId { get; set; }
        [Key(1)] public bool IsSpectatorShooter { get; set; }
        [Key(2)] public int ShooterId { get; set; }
        [Key(3)] public float StartX { get; set; }
        [Key(4)] public float StartY { get; set; }
        [Key(5)] public float StartZ { get; set; }
        [Key(6)] public float EndX { get; set; }
        [Key(7)] public float EndY { get; set; }
        [Key(8)] public float EndZ { get; set; }
        [Key(9)] public uint ColorRgba { get; set; }
        [Key(10)] public float Ttl { get; set; }
        [Key(11)] public byte WeaponClass { get; set; }
        [Key(12)] public string WeaponId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class HitImpactEvent : ISimEvent
    {
        [Key(0)] public long EventId { get; set; }
        [Key(1)] public float HitX { get; set; }
        [Key(2)] public float HitY { get; set; }
        [Key(3)] public float HitZ { get; set; }
        [Key(4)] public float NormalX { get; set; }
        [Key(5)] public float NormalY { get; set; }
        [Key(6)] public float NormalZ { get; set; }
        [Key(7)] public float SourceX { get; set; }
        [Key(8)] public float SourceY { get; set; }
        [Key(9)] public float SourceZ { get; set; }
        [Key(10)] public byte TargetKind { get; set; }
        [Key(11)] public int TargetId { get; set; }
        [Key(12)] public int CellX { get; set; }
        [Key(13)] public int CellY { get; set; }
        [Key(14)] public byte WeaponClass { get; set; }
        [Key(15)] public string WeaponId { get; set; } = string.Empty;
        [Key(16)] public bool IsAirburst { get; set; }
        [Key(17)] public float Ttl { get; set; }
        [Key(18)] public float NewCellArmor { get; set; }
        [Key(19)] public float NewCellTemp { get; set; }
        [Key(20)] public float NewCoreHp { get; set; }
        [Key(21)] public int HitSequence { get; set; }
        // Cut 5d/6/7 forward contract fields (Ruling 4)
        [Key(22)] public int ShooterId { get; set; }
        [Key(23)] public bool IsContenderShooter { get; set; }
        [Key(24)] public float ArmorDamage { get; set; }
        [Key(25)] public float CoreDamage { get; set; }
        [Key(26)] public bool Killed { get; set; }
    }

    [MessagePackObject]
    public sealed class TerrainStampEvent : ISimEvent
    {
        [Key(0)] public byte Kind { get; set; }
        [Key(1)] public float X { get; set; }
        [Key(2)] public float Z { get; set; }
        [Key(3)] public float Radius { get; set; }
        [Key(4)] public float Depth { get; set; }
        [Key(5)] public float Yaw { get; set; }
        [Key(6)] public float Length { get; set; }
    }

    [MessagePackObject]
    public sealed class DropSpawnedEvent : ISimEvent
    {
        [Key(0)] public int DropId { get; set; }
        [Key(1)] public float X { get; set; }
        [Key(2)] public float Z { get; set; }
        [Key(3)] public string? ChassisId { get; set; }
        [Key(4)] public string? ModuleId { get; set; }
        [Key(5)] public byte RepairKind { get; set; }
        [Key(6)] public bool IsContested { get; set; }
        [Key(7)] public bool IsSalvagedWreck { get; set; }
        [Key(8)] public byte ArmorRatioByte { get; set; } = 255;
    }

    [MessagePackObject]
    public sealed class DropPickedUpEvent : ISimEvent
    {
        [Key(0)] public int DropId { get; set; }
        [Key(1)] public int ContenderId { get; set; }
        [Key(2)] public byte RepairKind { get; set; }
        [Key(3)] public bool IsContested { get; set; }
    }

    [MessagePackObject]
    public sealed class ContenderRepairEvent : ISimEvent
    {
        [Key(0)] public int ContenderId { get; set; }
        [Key(1)] public byte RepairKind { get; set; }
        [Key(2)] public float NewCoreHp { get; set; }
        [Key(3)] public byte[] ArmorBytes { get; set; } = Array.Empty<byte>();
        [Key(4)] public float HoTRemainingSec { get; set; }
        [Key(5)] public float CoreDelta { get; set; }
        [Key(6)] public float ArmorDelta { get; set; }
    }

    [MessagePackObject]
    public sealed class MountedSlotDto
    {
        [Key(0)] public string ModuleId { get; set; } = string.Empty;
        [Key(1)] public string HardpointId { get; set; } = string.Empty;
        [Key(2)] public byte FireGroupMask { get; set; } = WeaponGroupRules.DefaultGroupMask;
    }

    [MessagePackObject]
    public sealed class ContenderLoadoutEvent : ISimEvent
    {
        [Key(0)] public int ContenderId { get; set; }
        [Key(1)] public int LoadoutVersion { get; set; }
        [Key(2)] public string ChassisId { get; set; } = string.Empty;
        [Key(3)] public float CoreHp { get; set; }
        [Key(4)] public float MaxCoreHp { get; set; }
        [Key(5)] public byte[] ArmorBytes { get; set; } = Array.Empty<byte>();
        [Key(6)] public List<MountedSlotDto> Mounted { get; set; } = new();
        [Key(7)] public List<string>? CargoIds { get; set; }
        [Key(8)] public byte ChainFireGroupMask { get; set; }
        [Key(9)] public ulong PackedCosmetics { get; set; }
    }

    [MessagePackObject]
    public sealed class EntitySlotControlEvent : ISimEvent
    {
        [Key(0)] public int ContenderId { get; set; }
        [Key(1)] public bool IsHuman { get; set; }
        [Key(2)] public string Name { get; set; } = string.Empty;
        [Key(3)] public byte Reason { get; set; }
    }

    [MessagePackObject]
    public sealed class BroadcastLineEvent : ISimEvent
    {
        [Key(0)] public float Timestamp { get; set; }
        [Key(1)] public byte Kind { get; set; }
        [Key(2)] public string Text { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class ContenderEliminatedEvent : ISimEvent
    {
        [Key(0)] public int VictimId { get; set; }
        [Key(1)] public int KillerId { get; set; }
        [Key(2)] public bool IsSpectatorKiller { get; set; }
        [Key(3)] public int KillerKills { get; set; }
        [Key(4)] public byte VictimLifecycleByte { get; set; }
    }

    [MessagePackObject]
    public sealed class SpectatorDestroyedEvent : ISimEvent
    {
        [Key(0)] public int SpectatorId { get; set; }
        [Key(1)] public int KillerContenderId { get; set; }
        [Key(2)] public int KillerKills { get; set; }
    }

    [MessagePackObject]
    public sealed class OverheatAlertEvent : ISimEvent
    {
        [Key(0)] public int ContenderId { get; set; }
        [Key(1)] public bool IsOverheating { get; set; }
    }

    [MessagePackObject]
    public sealed class ContenderInitialDto
    {
        [Key(0)] public int Id { get; set; }
        [Key(1)] public string Name { get; set; } = string.Empty;
        [Key(2)] public bool IsHuman { get; set; }
        [Key(3)] public float X { get; set; }
        [Key(4)] public float Y { get; set; }
        [Key(5)] public float Z { get; set; }
        [Key(6)] public float Yaw { get; set; }
        [Key(7)] public int Kills { get; set; }
        [Key(8)] public ContenderLoadoutEvent Loadout { get; set; } = new();
        [Key(9)] public byte LifecycleByte { get; set; }
        [Key(10)] public byte RespawnsRemaining { get; set; }
        [Key(11)] public byte SquadId { get; set; }
    }

    [MessagePackObject]
    public sealed class OrbitalPodDto
    {
        [Key(0)] public int PodId { get; set; }
        [Key(1)] public byte PodKind { get; set; }
        [Key(2)] public byte Phase { get; set; }
        [Key(3)] public int WaveIndex { get; set; }
        [Key(4)] public int ContenderId { get; set; } = -1;
        [Key(5)] public float X { get; set; }
        [Key(6)] public float Y { get; set; }
        [Key(7)] public float Z { get; set; }
        [Key(8)] public float VelX { get; set; }
        [Key(9)] public float VelY { get; set; }
        [Key(10)] public float VelZ { get; set; }
        [Key(11)] public float Yaw { get; set; }
        [Key(12)] public string? ChassisId { get; set; }
        [Key(13)] public string? ModuleId { get; set; }
        [Key(14)] public byte RepairKind { get; set; }
        [Key(15)] public bool IsContested { get; set; }
    }

    [MessagePackObject]
    public sealed class SpectatorInitialDto
    {
        [Key(0)] public int Id { get; set; }
        [Key(1)] public byte Tier { get; set; }
        [Key(2)] public byte Stance { get; set; }
        [Key(3)] public float X { get; set; }
        [Key(4)] public float Y { get; set; }
        [Key(5)] public float Z { get; set; }
        [Key(6)] public float Yaw { get; set; }
        [Key(7)] public string ChassisId { get; set; } = string.Empty;
        [Key(8)] public float CoreHp { get; set; }
        [Key(9)] public float MaxCoreHp { get; set; }
        [Key(10)] public byte[] ArmorBytes { get; set; } = Array.Empty<byte>();
        [Key(11)] public List<MountedSlotDto> Mounted { get; set; } = new();
        [Key(12)] public int SlotIndex { get; set; } = -1;
        [Key(13)] public bool InPvs { get; set; } = true;
    }

    [MessagePackObject]
    public sealed class GroundDropDto
    {
        [Key(0)] public int Id { get; set; }
        [Key(1)] public float X { get; set; }
        [Key(2)] public float Z { get; set; }
        [Key(3)] public string? ChassisId { get; set; }
        [Key(4)] public string? ModuleId { get; set; }
        [Key(5)] public bool PickedUp { get; set; }
        [Key(6)] public byte RepairKind { get; set; }
        [Key(7)] public bool IsContested { get; set; }
        [Key(8)] public bool IsSalvagedWreck { get; set; }
        [Key(9)] public byte ArmorRatioByte { get; set; } = 255;
    }

    [MessagePackObject]
    public sealed class InitialMatchStateDto
    {
        [Key(0)] public uint MatchGeneration { get; set; }
        [Key(1)] public int Seed { get; set; }
        [Key(2)] public byte MapKind { get; set; }
        [Key(3)] public float SimTime { get; set; }
        [Key(4)] public float SafeRadius { get; set; }
        [Key(5)] public byte Phase { get; set; }
        [Key(6)] public int? WinnerContenderId { get; set; }
        [Key(7)] public List<ContenderInitialDto> Contenders { get; set; } = new();
        [Key(8)] public List<SpectatorInitialDto> Spectators { get; set; } = new();
        [Key(9)] public List<GroundDropDto> GroundDrops { get; set; } = new();
        [Key(10)] public List<TerrainStampEvent> TerrainStamps { get; set; } = new();
        [Key(11)] public int ConnectedHumans { get; set; }
        [Key(12)] public int CurrentWaveIndex { get; set; }
        [Key(13)] public bool RespawnCutoffReached { get; set; }
        [Key(14)] public List<OrbitalPodDto> ActivePods { get; set; } = new();
        [Key(15)] public LobbySnapshotDto? Lobby { get; set; }
        [Key(16)] public byte SquadSize { get; set; } = 1;
        [Key(17)] public byte[]? ContenderSquadIds { get; set; }
        [Key(18)] public byte[]? PersistentScars { get; set; }
        [Key(19)] public WeatherState? Weather { get; set; }
        [Key(20)] public byte[]? InitialDroneSwarmBlob { get; set; }
        [Key(21)] public float FinalRingCenterX { get; set; }
        [Key(22)] public float FinalRingCenterZ { get; set; }
        [Key(23)] public string MapAssetHash { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class LobbySlotDto
    {
        [Key(0)] public int SlotId { get; set; }
        [Key(1)] public string Callsign { get; set; } = string.Empty;
        [Key(2)] public bool IsHuman { get; set; }
        [Key(3)] public bool IsReady { get; set; }
        [Key(4)] public byte SquadId { get; set; }
        [Key(5)] public ulong PackedCosmetics { get; set; }
    }

    [MessagePackObject]
    public sealed class LobbySnapshotDto
    {
        [Key(0)] public int? HostSlotId { get; set; }
        [Key(1)] public int MinHumansToAutoStart { get; set; } = 1;
        [Key(2)] public float? CountdownSeconds { get; set; }
        [Key(3)] public bool ForceLaunched { get; set; }
        [Key(4)] public byte SelectedMap { get; set; }
        [Key(5)] public int SelectedSeed { get; set; }
        [Key(6)] public List<LobbySlotDto> Slots { get; set; } = new();
        [Key(7)] public byte SquadSize { get; set; } = 3;
        [Key(8)] public byte SelectedWeatherMode { get; set; }
        [Key(9)] public WeatherState? Weather { get; set; }
        [Key(10)] public byte SelectedTimeOfDayMode { get; set; }
    }

    [MessagePackObject]
    public sealed class MatchStartedEvent : ISimEvent
    {
        [Key(0)] public uint MatchGeneration { get; set; }
        [Key(1)] public byte MapKind { get; set; }
        [Key(2)] public int Seed { get; set; }
    }

    [MessagePackObject]
    public sealed class MatchResetEvent : ISimEvent
    {
        [Key(0)] public uint MatchGeneration { get; set; }
        [Key(1)] public int Seed { get; set; }
        [Key(2)] public byte MapKind { get; set; }
        [Key(3)] public int AssignedContenderId { get; set; }
        [Key(4)] public InitialMatchStateDto FullInitialState { get; set; } = new();
    }

    [Union(0, typeof(JoinReqMsg))]
    [Union(1, typeof(JoinAcceptedMsg))]
    [Union(2, typeof(JoinRejectedMsg))]
    [Union(3, typeof(LeaveMsg))]
    [Union(4, typeof(EquipCargoCmdMsg))]
    [Union(5, typeof(NewMatchCmdMsg))]
    [Union(6, typeof(SimEventBatchMsg))]
    [Union(7, typeof(EntitySyncSnapshotMsg))]
    [Union(8, typeof(InteractCmdMsg))]
    [Union(9, typeof(LobbyReadyCmdMsg))]
    [Union(10, typeof(LobbyConfigCmdMsg))]
    [Union(11, typeof(LobbyStartCmdMsg))]
    [Union(12, typeof(LobbySnapshotMsg))]
    [Union(13, typeof(ClientKeepaliveMsg))]
    [Union(14, typeof(LobbySquadCmdMsg))]
    [Union(15, typeof(RepairArenaCmdMsg))]
    [Union(16, typeof(SetWeaponGroupsCmdMsg))]
    [Union(17, typeof(SetWeatherModeCmdMsg))]
    [Union(18, typeof(JoinChallengeMsg))]
    [Union(19, typeof(JettisonModuleCmdMsg))]
    public interface ISchemaWireMessage
    {
    }

    [MessagePackObject]
    public sealed class JoinChallengeMsg : ISchemaWireMessage
    {
        [Key(0)] public byte[] ServerNonce { get; set; } = Array.Empty<byte>();
        [Key(1)] public uint PeerSessionSalt { get; set; }
        [Key(2)] public uint MatchGeneration { get; set; }
        [Key(3)] public long ChallengeExpiresUnix { get; set; }
        [Key(4)] public byte[] ChallengeMac { get; set; } = Array.Empty<byte>();
    }

    [MessagePackObject]
    public sealed class JoinReqMsg : ISchemaWireMessage
    {
        public const string CurrentClientVersion = "rtd-14a";

        [Key(0)] public string Callsign { get; set; } = string.Empty;
        [Key(1)] public Guid ReconnectToken { get; set; }
        [Key(2)] public string ClientVersion { get; set; } = CurrentClientVersion;
        [Key(3)] public ulong PackedRequestedCosmetics { get; set; }
        [Key(4)] public bool RequestCosmeticChallenge { get; set; }
        [Key(5)] public byte[]? EntitlementTokenBytes { get; set; }
        [Key(6)] public byte[]? ChallengePopSignature { get; set; }
        [Key(7)] public JoinChallengeMsg? ChallengeEcho { get; set; }
        [Key(8)] public string MapAssetHash { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class JoinAcceptedMsg : ISchemaWireMessage
    {
        [Key(0)] public uint PeerId { get; set; }
        [Key(1)] public Guid ReconnectToken { get; set; }
        [Key(2)] public int AssignedContenderId { get; set; }
        [Key(3)] public uint MatchGeneration { get; set; }
        [Key(4)] public InitialMatchStateDto InitialState { get; set; } = new();
    }

    [MessagePackObject]
    public sealed class JoinRejectedMsg : ISchemaWireMessage
    {
        [Key(0)] public string Reason { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class LeaveMsg : ISchemaWireMessage
    {
        [Key(0)] public string Reason { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class EquipCargoCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
        [Key(1)] public int CargoIndex { get; set; }
        [Key(2)] public string HardpointId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class JettisonModuleCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
        [Key(1)] public bool IsMounted { get; set; }
        [Key(2)] public int CargoIndex { get; set; }
        [Key(3)] public string HardpointId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class NewMatchCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
        [Key(1)] public int Seed { get; set; }
        [Key(2)] public byte MapKind { get; set; }
    }

    [MessagePackObject]
    public sealed class InteractCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public ushort ReqSeq { get; set; }
        [Key(1)] public ushort ExplicitDropId { get; set; }
    }

    [MessagePackObject]
    public sealed class SimEventBatchMsg : ISchemaWireMessage
    {
        [Key(0)] public ulong BatchSeq { get; set; }
        [Key(1)] public uint SimTick { get; set; }
        [Key(2)] public float SimTime { get; set; }
        [Key(3)] public uint MatchGeneration { get; set; }
        [Key(4)] public List<ISimEvent> Events { get; set; } = new();
    }

    [MessagePackObject]
    public sealed class EntitySyncSnapshotMsg : ISchemaWireMessage
    {
        [Key(0)] public bool IsContender { get; set; }
        [Key(1)] public int EntityId { get; set; }
        [Key(2)] public bool Alive { get; set; }
        [Key(3)] public float PosX { get; set; }
        [Key(4)] public float PosY { get; set; }
        [Key(5)] public float PosZ { get; set; }
        [Key(6)] public float Yaw { get; set; }
        [Key(7)] public float CoreHp { get; set; }
        [Key(8)] public float MaxCoreHp { get; set; }
        [Key(9)] public byte[] ArmorBytes { get; set; } = Array.Empty<byte>();
        [Key(10)] public ContenderLoadoutEvent? ContenderLoadout { get; set; }
    }

    [MessagePackObject]
    public sealed class LobbyReadyCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
        [Key(1)] public bool IsReady { get; set; }
    }

    [MessagePackObject]
    public sealed class LobbyConfigCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
        [Key(1)] public int Seed { get; set; }
        [Key(2)] public byte MapKind { get; set; }
        [Key(3)] public byte SquadSize { get; set; } = 3;
    }

    [MessagePackObject]
    public sealed class LobbySquadCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
        [Key(1)] public byte TargetSquadId { get; set; }
    }

    [MessagePackObject]
    public sealed class LobbyStartCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
    }

    [MessagePackObject]
    public sealed class LobbySnapshotMsg : ISchemaWireMessage
    {
        [Key(0)] public uint MatchGeneration { get; set; }
        [Key(1)] public LobbySnapshotDto Snapshot { get; set; } = new();
    }

    [MessagePackObject]
    public sealed class BuildingFractureEvent : ISimEvent
    {
        [Key(0)] public ushort BuildingId { get; set; }
        [Key(1)] public ulong CollapsedMask { get; set; }
        [Key(2)] public ulong DamagedMask { get; set; }
        [Key(3)] public ulong NewlyCollapsedMask { get; set; }
        [Key(4)] public float ImpactX { get; set; }
        [Key(5)] public float ImpactY { get; set; }
        [Key(6)] public float ImpactZ { get; set; }
        [Key(7)] public byte MaterialClass { get; set; }
    }

    [MessagePackObject]
    public sealed class TreeStateEvent : ISimEvent
    {
        [Key(0)] public ushort TreeId { get; set; }
        [Key(1)] public byte State { get; set; }
        [Key(2)] public float ImpactX { get; set; }
        [Key(3)] public float ImpactY { get; set; }
        [Key(4)] public float ImpactZ { get; set; }
        [Key(5)] public bool IsCrackOnly { get; set; }
    }

    [MessagePackObject]
    public sealed class ArenaRepairEvent : ISimEvent
    {
        [Key(0)] public uint LedgerRevision { get; set; }
    }

    [MessagePackObject]
    public sealed class RepairArenaCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
    }

    [MessagePackObject]
    public sealed class ClientKeepaliveMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ClientSendMs { get; set; }
    }

    public enum WeaponGroupCmdAction : byte
    {
        SetModuleMask = 0,
        ToggleChainFire = 1,
        AutoAssign = 2
    }

    [MessagePackObject]
    public sealed class SetWeaponGroupsCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
        [Key(1)] public byte ActionKind { get; set; }
        [Key(2)] public string HardpointId { get; set; } = string.Empty;
        [Key(3)] public byte GroupMask { get; set; }
        [Key(4)] public int GroupIndex { get; set; }
    }

    [MessagePackObject]
    public sealed class LockedTargetTelemetryEvent : ISimEvent
    {
        [Key(0)] public ushort TargetStableId { get; set; }
        [Key(1)] public string Name { get; set; } = string.Empty;
        [Key(2)] public string ChassisId { get; set; } = string.Empty;
        [Key(3)] public float CoreHp { get; set; }
        [Key(4)] public float MaxCoreHp { get; set; }
        [Key(5)] public byte[] ArmorBytes { get; set; } = Array.Empty<byte>();
        [Key(6)] public int DamageVersion { get; set; }
        [Key(7)] public float VelX { get; set; }
        [Key(8)] public float VelY { get; set; }
        [Key(9)] public float VelZ { get; set; }
        [Key(10)] public float MaxThermalRatio { get; set; }
    }

    [MessagePackObject]
    public sealed class WeatherUpdatedEvent : ISimEvent
    {
        [Key(0)] public WeatherState Weather { get; set; } = new();
    }

    [MessagePackObject]
    public sealed class SetWeatherModeCmdMsg : ISchemaWireMessage
    {
        [Key(0)] public uint ReqSeq { get; set; }
        [Key(1)] public byte WeatherMode { get; set; }
        [Key(2)] public byte? TimeOfDayMode { get; set; }
    }

    [MessagePackObject]
    public sealed class WallBreachEvent : ISimEvent
    {
        [Key(0)] public ushort BuildingId { get; set; }
        [Key(1)] public byte ZoneIndex { get; set; }
        [Key(2)] public byte SegIndex { get; set; }
        [Key(3)] public short CellU { get; set; }
        [Key(4)] public short CellV { get; set; }
        [Key(5)] public byte[] MissingMask11 { get; set; } = Array.Empty<byte>();
        [Key(6)] public byte[] NewlyDetachedMask11 { get; set; } = Array.Empty<byte>();
        [Key(7)] public float HitX { get; set; }
        [Key(8)] public float HitY { get; set; }
        [Key(9)] public float HitZ { get; set; }
        [Key(10)] public float Impulse { get; set; }
        [Key(11)] public byte MemberKind { get; set; }
    }

    [MessagePackObject]
    public sealed class FloodlightStateEvent : ISimEvent
    {
        [Key(0)] public ushort TowerId { get; set; }
        [Key(1)] public byte State { get; set; }
        [Key(2)] public float CollapseYaw { get; set; }
        [Key(3)] public float HitX { get; set; }
        [Key(4)] public float HitY { get; set; }
        [Key(5)] public float HitZ { get; set; }
    }

    [MessagePackObject]
    public sealed class DroneDestroyedEvent : ISimEvent
    {
        [Key(0)] public ushort DroneId { get; set; }
        [Key(1)] public int KillerContenderId { get; set; } = -1;
        [Key(2)] public byte KillKind { get; set; }
        [Key(3)] public float X { get; set; }
        [Key(4)] public float Y { get; set; }
        [Key(5)] public float Z { get; set; }
        [Key(6)] public float ImpulseX { get; set; }
        [Key(7)] public float ImpulseY { get; set; }
        [Key(8)] public float ImpulseZ { get; set; }
        [Key(9)] public uint ServerDroneSeq { get; set; }
    }

    [MessagePackObject]
    public sealed class SpectatorReinforcedEvent : ISimEvent
    {
        [Key(0)] public int SpectatorId { get; set; }
        [Key(1)] public int SlotIndex { get; set; }
        [Key(2)] public byte Tier { get; set; }
        [Key(3)] public string ChassisId { get; set; } = string.Empty;
        [Key(4)] public string[] ModuleIds { get; set; } = Array.Empty<string>();
        [Key(5)] public float X { get; set; }
        [Key(6)] public float Y { get; set; }
        [Key(7)] public float Z { get; set; }
        [Key(8)] public float Yaw { get; set; }
        [Key(9)] public int TargetContenderId { get; set; } = -1;
        [Key(10)] public List<MountedSlotDto> Mounted { get; set; } = new();
        [Key(11)] public float VelX { get; set; }
        [Key(12)] public float VelY { get; set; }
        [Key(13)] public float VelZ { get; set; }
        [Key(14)] public byte Stance { get; set; }
        [Key(15)] public bool InPvs { get; set; } = true;
    }
}
