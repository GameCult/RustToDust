using System;
using System.Numerics;

namespace RustToDust.Core.Bots
{
    public readonly record struct BotSelfState(
        int SlotId,
        byte SquadId,
        byte SquadSize,
        int SquadRank,
        ContenderLifecycle Lifecycle,
        int RespawnsRemaining,
        int Kills,
        Vector3 Position,
        Vector3 Velocity,
        Quaternion Rotation,
        float Yaw,
        float Speed,
        ChassisSpec Chassis,
        float CoreHp,
        float MaxCoreHp,
        float TotalArmorRatio,
        float MaxThermalRatio,
        float LegIntegrity,
        int LoadoutVersion,
        int DamageVersion,
        float AimX,
        float AimY,
        float AimZ,
        int DetectedByCount,
        bool AllWeaponsOutOfArc,
        int InArcWeaponCount,
        int OutOfArcWeaponCount,
        int DisabledWeaponCount,
        float TargetHoverAltY,
        bool InDropPod,
        OrbitalPodPhase PodPhase,
        int PodWaveIndex,
        Vector3 PodPosition,
        Vector3 PodVelocity,
        float PodYaw,
        Vector2 PodLookForward,
        float PodLastAgl,
        float PodTargetX,
        float PodTargetZ,
        bool AllowFlatRoofLanding,
        float ActiveHoTRemainingSec = 0f,
        float RingClearanceAggro = 0f,
        bool IsScrambling = false,
        byte StoredNanokits = 0,
        byte StoredRepairPatches = 0,
        FieldRepairKind RepairChannelKind = FieldRepairKind.None,
        float RepairChannelProgress = 0f,
        float ChassisSwapChannelProgress = 0f,
        FieldRepairKind ActiveHoTKind = FieldRepairKind.None,
        float ActiveHoTPauseSec = 0f);

    public readonly record struct BotMountedSlot(
        string HardpointId,
        ModuleSpec Spec,
        float Cooldown,
        float CurrentTemp,
        float CurrentPerformance,
        bool IsOperational,
        float MinPitchDeg,
        float MaxPitchDeg,
        byte FireGroupMask = WeaponGroupRules.DefaultGroupMask,
        bool ThermalLocked = false);

    public readonly record struct BotAllyState(
        int SlotId,
        bool IsSquadLeader,
        int SquadRank,
        ContenderLifecycle Lifecycle,
        Vector3 Position,
        Vector3 Velocity,
        float Yaw,
        string ChassisId,
        float CoreHpRatio,
        float TotalArmorRatio,
        float MaxThermalRatio,
        int? TargetContenderId,
        bool InDropPod,
        OrbitalPodPhase PodPhase,
        Vector3 PodPosition,
        Vector3 PodVelocity,
        float PodYaw,
        Vector2 PodLookForward,
        float PodLastAgl);

    public readonly record struct BotVisibleContender(
        int SlotId,
        byte SquadId,
        Vector3 Position,
        Vector3 AimPosition,
        Vector3 Velocity,
        float Yaw,
        ChassisSpec Chassis,
        float CoreHpRatio,
        float TotalArmorRatio,
        float MaxThermalRatio,
        Vector3 AimPoint = default,
        bool IsFiring = false);

    public readonly record struct BotRadarGhost(
        float LastSeenX,
        float LastSeenZ,
        float LastSeenAge,
        bool FaintHorizonPing,
        int EntityId,
        bool IsSpectator);

    public readonly record struct BotVisibleSpectator(
        int SpectatorId,
        SpectatorTier Tier,
        SpectatorStance Stance,
        Vector3 Position,
        Vector3 AimPosition,
        Vector3 Velocity,
        float CoreHpRatio,
        float TotalArmorRatio,
        bool IsTargetingSelf);

    public readonly record struct BotVisibleDrop(
        int DropId,
        float X,
        float Y,
        float Z,
        ChassisSpec? Chassis,
        ModuleSpec? Module,
        int ChassisUpgradeScore,
        FieldRepairKind RepairKind = FieldRepairKind.None,
        bool IsContested = false);

    public readonly record struct BotVisibleOrdnance(
        int OrdnanceId,
        OrdnanceMotion Motion,
        OrdnanceVisualShape VisualShape,
        Vector3 Position,
        Vector3 Velocity,
        float ThreatRadius,
        bool IsHostile,
        bool IsTargetingSelf);

    public readonly record struct BotVisiblePod(
        int PodId,
        OrbitalPodKind PodKind,
        int ContenderId,
        OrbitalPodPhase Phase,
        Vector3 Position,
        Vector3 Velocity,
        ChassisSpec? Chassis,
        ModuleSpec? Module,
        FieldRepairKind RepairKind = FieldRepairKind.None,
        bool IsContested = false);

    public readonly record struct BotGunfirePing(
        float X,
        float Z,
        float AgeSeconds);

    public readonly record struct BotMatchContext(
        float MatchTime,
        float Dt,
        float MaxSimTime,
        ArenaMapKind MapKind,
        float ArenaHalfExtent,
        byte SquadSize,
        float SafeRingCenterX,
        float SafeRingCenterZ,
        float SafeRingRadius,
        float SafeRingStartRadius,
        float SafeRingEndRadius,
        float SafeRingShrinkRateMps,
        float GraceRemainingSec,
        DropWaveState DropWave,
        float SafeRingFinalCenterX = 0f,
        float SafeRingFinalCenterZ = 0f);

    public readonly record struct BotSpectatorContext(
        SpectatorTier Tier,
        SpectatorStance Stance,
        int? AssignedTargetContenderId,
        bool HasTargetLos,
        float LastKnownTargetX,
        float LastKnownTargetY,
        float LastKnownTargetZ,
        float TimeSinceLastSeen,
        float PerimeterSlotX,
        float PerimeterSlotZ,
        float RingOffset,
        bool AllowHeavyReplan = true);

    public readonly ref struct BotObservation
    {
        public BotSelfState Self { get; init; }
        public ReadOnlySpan<BotMountedSlot> Mounted { get; init; }
        public ReadOnlySpan<ModuleSpec> Cargo { get; init; }
        public ReadOnlySpan<BotAllyState> Allies { get; init; }
        public ReadOnlySpan<BotVisibleContender> VisibleContenders { get; init; }
        public ReadOnlySpan<BotRadarGhost> RadarGhosts { get; init; }
        public ReadOnlySpan<BotVisibleSpectator> VisibleSpectators { get; init; }
        public ReadOnlySpan<BotVisibleDrop> VisibleDrops { get; init; }
        public ReadOnlySpan<BotVisibleOrdnance> VisibleOrdnance { get; init; }
        public ReadOnlySpan<BotVisiblePod> VisiblePods { get; init; }
        public ReadOnlySpan<BotGunfirePing> GunfirePings { get; init; }
        public BotMatchContext Match { get; init; }
        public IBotWorldQuery World { get; init; }
        public BotSpectatorContext? Spectator { get; init; }
    }
}
