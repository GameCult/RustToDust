using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core.Navigation;

namespace RustToDust.Core
{
    public enum MatchPhase
    {
        Active = 0,
        Completed = 1,
        Lobby = 2
    }

    public sealed class LobbySlotState
    {
        public int SlotId { get; init; }
        public string Callsign { get; set; } = string.Empty;
        public bool IsHuman { get; set; }
        public bool IsReady { get; set; }
        public byte SquadId { get; set; }
    }

    public sealed class LobbyState
    {
        public const float DefaultCountdownSeconds = 5.0f;

        public LobbyState(
            int contenderCount,
            ArenaMapKind mapKind,
            int seed,
            int? hostSlotId = null,
            int minHumansToAutoStart = 1,
            byte squadSize = 3)
        {
            SelectedMap = mapKind;
            SelectedSeed = seed;
            HostSlotId = hostSlotId;
            MinHumansToAutoStart = Math.Max(1, minHumansToAutoStart);
            SquadSize = (byte)Math.Clamp((int)squadSize, 1, 4);
            Slots = new LobbySlotState[contenderCount];
            for (int i = 0; i < contenderCount; i++)
            {
                Slots[i] = new LobbySlotState
                {
                    SlotId = i,
                    Callsign = string.Empty,
                    SquadId = SquadSize > 1 ? (byte)(i / SquadSize) : (byte)i
                };
            }
            ContenderRoster.AssignLobbyDefaults(seed, SquadSize, Slots);
        }

        public int? HostSlotId { get; set; }
        public int MinHumansToAutoStart { get; set; } = 1;
        public float? CountdownSeconds { get; set; }
        public bool ForceLaunched { get; set; }
        public ArenaMapKind SelectedMap { get; set; }
        public int SelectedSeed { get; set; }
        public byte SquadSize { get; set; } = 3;
        public WeatherMode SelectedWeatherMode { get; set; } = WeatherMode.Clear;
        public TimeOfDayMode SelectedTimeOfDayMode { get; set; } = TimeOfDayMode.Day;
        public LobbySlotState[] Slots { get; }
    }

    public readonly record struct PlayerInput(
        float Throttle,
        float Steer,
        float AimWorldX,
        float AimWorldZ,
        bool Fire,
        bool InteractPickup,
        bool Brake,
        float AimWorldY = float.NaN,
        float VerticalThrottle = 0f,
        byte FireGroupMask = 0,
        TargetSelectionOp TargetOp = TargetSelectionOp.None,
        byte TargetOpSeq = 0,
        ushort ExplicitTargetStableId = 0,
        bool InteractHold = false,
        bool UseRepairPatch = false,
        ushort ExplicitDropId = 0,
        byte UseRepairSeq = 0,
        bool UseNanokit = false)
    {
        public byte EffectiveFireGroupMask =>
            FireGroupMask != 0
                ? WeaponGroupRules.SanitizeCommandMask(FireGroupMask)
                : (Fire ? WeaponGroupRules.AlphaStrikeBit : (byte)0);
    }

    public enum WeaponVisualClass
    {
        KineticLight = 0,
        Autocannon = 1,
        Explosive = 2,
        ThermalBeam = 3,
        GaussRail = 4,
        PlasmaPpc = 5,
        RocketSalvo = 6,
        SwarmSmart = 7
    }

    public enum HitTargetKind
    {
        Terrain,
        StaticCover,
        Contender,
        Spectator
    }

    public readonly record struct TracerEvent(
        float StartX,
        float StartY,
        float StartZ,
        float EndX,
        float EndY,
        float EndZ,
        uint ColorRgba,
        float Ttl,
        WeaponVisualClass WeaponClass = WeaponVisualClass.KineticLight,
        string WeaponId = "",
        int Id = 0);

    public readonly record struct HitFeedbackEvent(
        long EventId,
        float HitX,
        float HitY,
        float HitZ,
        float NormalX,
        float NormalY,
        float NormalZ,
        float SourceX,
        float SourceY,
        float SourceZ,
        HitTargetKind TargetKind,
        int TargetId,
        int CellX,
        int CellY,
        WeaponVisualClass WeaponClass,
        string WeaponId,
        bool IsAirburst,
        float Ttl);

    public readonly record struct ArenaBoxSpec(
        float X,
        float Y,
        float Z,
        float HalfX,
        float HalfY,
        float HalfZ,
        bool IsBoundary);

    public struct PlayerContactMemory
    {
        public bool VisibleToPlayer;
        public float LastSeenAge;
        public float LastSeenX;
        public float LastSeenZ;
        public bool HasEverBeenSeen;
        public bool FaintHorizonPing;

        public PlayerContactMemory()
        {
            LastSeenAge = float.PositiveInfinity;
        }

        public static PlayerContactMemory Empty => new()
        {
            LastSeenAge = float.PositiveInfinity
        };
    }

    public sealed class ObserverDetectionState
    {
        private readonly PlayerContactMemory[] _contenderContacts = new PlayerContactMemory[MatchState.ContenderCount];
        private readonly bool[] _contenderPresent = new bool[MatchState.ContenderCount];
        private PlayerContactMemory[] _spectatorContacts;
        private bool[] _spectatorPresent;
        private readonly Dictionary<int, int> _spectatorSlotById = new();
        private int _nextSpectatorSlot;

        public ObserverDetectionState(int spectatorCapacity = SpectatorRing.DefaultSpectatorCount)
        {
            int cap = Math.Max(SpectatorRing.DefaultSpectatorCount, spectatorCapacity);
            _spectatorContacts = new PlayerContactMemory[cap];
            _spectatorPresent = new bool[cap];
            Array.Fill(_contenderContacts, PlayerContactMemory.Empty);
            Array.Fill(_spectatorContacts, PlayerContactMemory.Empty);
        }

        public int DetectedByCount { get; set; }
        public int ContenderCapacity => _contenderContacts.Length;
        public int SpectatorCapacity => _spectatorContacts.Length;

        public void EnsureSpectatorCapacity(int minCount)
        {
            if (minCount <= _spectatorContacts.Length)
            {
                return;
            }
            int oldLen = _spectatorContacts.Length;
            int nextLen = Math.Max(minCount, oldLen * 2);
            Array.Resize(ref _spectatorContacts, nextLen);
            Array.Resize(ref _spectatorPresent, nextLen);
            for (int i = oldLen; i < nextLen; i++)
            {
                _spectatorContacts[i] = PlayerContactMemory.Empty;
            }
        }

        public ref PlayerContactMemory GetOrCreateContenderContactRef(int contenderId)
        {
            if ((uint)contenderId >= (uint)_contenderContacts.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(contenderId));
            }
            if (!_contenderPresent[contenderId])
            {
                _contenderPresent[contenderId] = true;
                _contenderContacts[contenderId] = PlayerContactMemory.Empty;
            }
            return ref _contenderContacts[contenderId];
        }

        public ref PlayerContactMemory GetOrCreateSpectatorContactRef(int spectatorId)
        {
            if (!_spectatorSlotById.TryGetValue(spectatorId, out int idx))
            {
                idx = _nextSpectatorSlot++;
                _spectatorSlotById[spectatorId] = idx;
            }
            if (idx >= _spectatorContacts.Length)
            {
                EnsureSpectatorCapacity(idx + 1);
            }
            if (!_spectatorPresent[idx])
            {
                _spectatorPresent[idx] = true;
                _spectatorContacts[idx] = PlayerContactMemory.Empty;
            }
            return ref _spectatorContacts[idx];
        }

        public bool TryGetContenderContact(int contenderId, out PlayerContactMemory mem)
        {
            if ((uint)contenderId < (uint)_contenderContacts.Length && _contenderPresent[contenderId])
            {
                mem = _contenderContacts[contenderId];
                return true;
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public bool TryGetSpectatorContact(int spectatorId, out PlayerContactMemory mem)
        {
            if (_spectatorSlotById.TryGetValue(spectatorId, out int idx) &&
                (uint)idx < (uint)_spectatorContacts.Length &&
                _spectatorPresent[idx])
            {
                mem = _spectatorContacts[idx];
                return true;
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public void SetContenderContact(int contenderId, in PlayerContactMemory mem)
        {
            if ((uint)contenderId >= (uint)_contenderContacts.Length)
            {
                return;
            }
            _contenderPresent[contenderId] = true;
            _contenderContacts[contenderId] = mem;
        }

        public void SetSpectatorContact(int spectatorId, in PlayerContactMemory mem)
        {
            if (!_spectatorSlotById.TryGetValue(spectatorId, out int idx))
            {
                idx = _nextSpectatorSlot++;
                _spectatorSlotById[spectatorId] = idx;
            }
            if (idx >= _spectatorContacts.Length)
            {
                EnsureSpectatorCapacity(idx + 1);
            }
            _spectatorPresent[idx] = true;
            _spectatorContacts[idx] = mem;
        }

        public void RemoveContenderContact(int contenderId)
        {
            if ((uint)contenderId < (uint)_contenderContacts.Length)
            {
                _contenderPresent[contenderId] = false;
                _contenderContacts[contenderId] = PlayerContactMemory.Empty;
            }
        }

        public void RemoveSpectatorContact(int spectatorId)
        {
            if (_spectatorSlotById.TryGetValue(spectatorId, out int idx) &&
                (uint)idx < (uint)_spectatorContacts.Length)
            {
                _spectatorPresent[idx] = false;
                _spectatorContacts[idx] = PlayerContactMemory.Empty;
            }
        }

        public void ClearContenderContacts()
        {
            Array.Clear(_contenderPresent);
            Array.Fill(_contenderContacts, PlayerContactMemory.Empty);
        }

        public void ClearSpectatorContacts()
        {
            _spectatorSlotById.Clear();
            _nextSpectatorSlot = 0;
            Array.Clear(_spectatorPresent);
            Array.Fill(_spectatorContacts, PlayerContactMemory.Empty);
        }

        public void ClearVisibilityFlags()
        {
            for (int i = 0; i < _contenderPresent.Length; i++)
            {
                if (_contenderPresent[i])
                {
                    _contenderContacts[i].VisibleToPlayer = false;
                    _contenderContacts[i].FaintHorizonPing = false;
                }
            }
            for (int i = 0; i < _spectatorPresent.Length; i++)
            {
                if (_spectatorPresent[i])
                {
                    _spectatorContacts[i].VisibleToPlayer = false;
                    _spectatorContacts[i].FaintHorizonPing = false;
                }
            }
        }

        public void ResetAllContactsToUnseen()
        {
            for (int i = 0; i < _contenderPresent.Length; i++)
            {
                if (_contenderPresent[i])
                {
                    _contenderContacts[i].VisibleToPlayer = false;
                    _contenderContacts[i].FaintHorizonPing = false;
                    _contenderContacts[i].HasEverBeenSeen = false;
                    _contenderContacts[i].LastSeenAge = float.PositiveInfinity;
                }
            }
            for (int i = 0; i < _spectatorPresent.Length; i++)
            {
                if (_spectatorPresent[i])
                {
                    _spectatorContacts[i].VisibleToPlayer = false;
                    _spectatorContacts[i].FaintHorizonPing = false;
                    _spectatorContacts[i].HasEverBeenSeen = false;
                    _spectatorContacts[i].LastSeenAge = float.PositiveInfinity;
                }
            }
        }

        public void ResetContenderContactToUnseen(int contenderId)
        {
            if ((uint)contenderId < (uint)_contenderPresent.Length && _contenderPresent[contenderId])
            {
                _contenderContacts[contenderId].VisibleToPlayer = false;
                _contenderContacts[contenderId].FaintHorizonPing = false;
                _contenderContacts[contenderId].HasEverBeenSeen = false;
                _contenderContacts[contenderId].LastSeenAge = float.PositiveInfinity;
            }
        }
    }

    public enum FieldRepairKind : byte
    {
        None = 0,
        SlowPatch = 1,
        InstantCoreKit = 2
    }

    public readonly record struct GearDropTarget(
        float X,
        float Z,
        ChassisSpec? Chassis,
        ModuleSpec? Module,
        FieldRepairKind RepairKind = FieldRepairKind.None,
        bool IsContested = false,
        bool IsSalvagedWreck = false);

    public sealed class GroundDrop
    {
        public GroundDrop(
            int id,
            float x,
            float z,
            ChassisSpec? chassis,
            ModuleSpec? module,
            FieldRepairKind repairKind = FieldRepairKind.None,
            bool isContested = false,
            bool isSalvagedWreck = false,
            float? armorRatio = null,
            float? coreHpRatio = null)
        {
            Id = id;
            X = x;
            Z = z;
            Chassis = chassis;
            Module = module;
            RepairKind = repairKind;
            IsContested = isContested;
            IsSalvagedWreck = isSalvagedWreck;
            ArmorRatio = armorRatio.HasValue
                ? Math.Clamp(armorRatio.Value, 0f, 1f)
                : (isSalvagedWreck ? ChassisGrid.SalvagedWreckArmorRatio : 1.0f);
            CoreHpRatio = coreHpRatio.HasValue
                ? Math.Clamp(coreHpRatio.Value, 0f, 1f)
                : (isSalvagedWreck ? ChassisGrid.SalvagedWreckCoreHpRatio : 1.0f);
        }

        public int Id { get; }
        public float X { get; }
        public float Z { get; }
        public ChassisSpec? Chassis { get; }
        public ModuleSpec? Module { get; }
        public FieldRepairKind RepairKind { get; }
        public bool IsContested { get; }
        public bool IsSalvagedWreck { get; }
        public float ArmorRatio { get; }
        public float CoreHpRatio { get; }
        public byte QuantizedArmorRatioByte => (byte)Math.Clamp(MathF.Round(ArmorRatio * 255f), 0f, 255f);
        public static float DequantizeArmorRatio(byte armorRatioByte) => armorRatioByte / 255f;
        public bool HasPayload => Chassis is not null || Module is not null || RepairKind != FieldRepairKind.None;
        public bool PickedUp { get; set; }
        public float CachedGroundY { get; set; }
        public int CachedGroundTerrainVersion { get; set; }
    }

    public sealed class ContenderState
    {
        public ContenderState(int id, string name, bool isHuman, ChassisGrid grid, float x, float z, float yaw)
        {
            Id = id;
            Name = name;
            IsHuman = isHuman;
            Grid = grid;
            X = x;
            Y = grid.Spec.HalfHeight + 0.1f;
            Z = z;
            Yaw = yaw;
            TargetHoverAltY = grid.Spec.IsVtol ? float.NaN : 0f;
            AimX = x + MathF.Sin(yaw) * 20f;
            AimY = Y;
            AimZ = z + MathF.Cos(yaw) * 20f;
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            CurrRotX = q.X;
            CurrRotY = q.Y;
            CurrRotZ = q.Z;
            CurrRotW = q.W;
            SnapPreviousPose();
            ResetAimTracker(yaw);
        }

        public int Id { get; }
        public string Name { get; set; }
        public bool IsHuman { get; set; }
        public byte SquadId { get; set; }
        public ChassisGrid Grid { get; set; }
        public CosmeticLoadout Cosmetics { get; set; } = CosmeticLoadout.Default;
        public ContenderLifecycle Lifecycle { get; set; } = ContenderLifecycle.Active;
        public int RespawnsRemaining { get; set; } = 1;
        public int? ActivePodId { get; set; }
        public bool HasTouchdownPose { get; set; }
        public bool TouchdownOnRoof { get; set; }
        public int LoadoutVersion { get; set; } = 1;
        public int DamageVersion { get; set; } = 1;
        public float MaxThermalRatio { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Yaw { get; set; }
        public float PrevX { get; set; }
        public float PrevY { get; set; }
        public float PrevZ { get; set; }
        public float PrevRotX { get; set; }
        public float PrevRotY { get; set; }
        public float PrevRotZ { get; set; }
        public float PrevRotW { get; set; } = 1f;
        public float CurrRotX { get; set; }
        public float CurrRotY { get; set; }
        public float CurrRotZ { get; set; }
        public float CurrRotW { get; set; } = 1f;
        public float VelX { get; set; }
        public float VelY { get; set; }
        public float VelZ { get; set; }
        public float AimX { get; set; }
        public float AimY { get; set; }
        public float AimZ { get; set; }
        public PhysicalAimTracker AimTracker;
        public float AiAimSpreadRad { get; set; } = 0.012f;
        public float Speed { get; set; }
        public int Kills { get; set; }
        public bool OverheatWarned { get; set; }

        public float ThrottleCmd { get; set; }
        public float SteerCmd { get; set; }
        public float VerticalThrottleCmd { get; set; }
        public float TargetHoverAltY { get; set; } = float.NaN;
        public bool FireCmd { get; set; }
        public byte FireGroupMaskCmd { get; set; }
        public byte ChainFireGroupMask { get; set; }
        public byte[] ChainFireCursors { get; } = new byte[WeaponGroupRules.GroupCount];
        public float[] ChainFireCooldowns { get; } = new float[WeaponGroupRules.GroupCount];
        public bool BrakeCmd { get; set; }
        public bool IsScrambling { get; set; }
        public sbyte DriveGearSign { get; set; }
        public float DriveReversalHoldTimer { get; set; }
        public float DriveIdleSettleTimer { get; set; }
        public float DriveDriftSnapTimer { get; set; }
        public int? AiTargetContenderId { get; set; }
        public int ContenderKills { get; set; }
        public int SpectatorKills { get; set; }
        public float DamageDealt { get; set; }
        public float ArmorDamageDealt { get; set; }
        public float CoreDamageDealt { get; set; }
        public int ComponentsDestroyed { get; set; }
        public int CoreHits { get; set; }
        public int CoreBreaches { get; set; }
        public int CombatStatsVersion { get; set; }
        public IncomingDamageLedger IncomingDamage { get; } = new();
        public DeathRecapReport? LastDeathRecap { get; set; }
        public int DeathRecapVersion { get; set; }
        public float SpawnedAtTime { get; set; }
        public float BroadcastAttention { get; set; }
        public float LastDroneSwatBroadcastTime { get; set; } = -1000f;
        public int DroneSwatsThisMatch { get; set; }
        public int UpgradesCompleted { get; set; }
        public FieldRepairKind ActiveHoTKind { get; set; }
        public float ActiveHoTRemainingSec { get; set; }
        public float ActiveHoTPauseSec { get; set; }
        public float HoTSyncAccumulatorSec { get; set; }
        public float HoTPendingCoreDelta { get; set; }
        public float HoTPendingArmorDelta { get; set; }

        public void NotifyRepairDamage(float armorDamage, float coreDamage)
        {
            if (ActiveHoTKind == FieldRepairKind.InstantCoreKit &&
                ActiveHoTRemainingSec > 0f &&
                (armorDamage > 0f || coreDamage > 0f))
            {
                ActiveHoTPauseSec = MatchState.InstantCoreKitHoTPauseOnDamageSec;
            }
        }
        public byte StoredNanokits { get; set; }
        public byte StoredRepairPatches { get; set; }
        public FieldRepairKind RepairChannelKind { get; set; }
        public float RepairChannelElapsedSec { get; set; }
        public float RepairChannelStartX { get; set; }
        public float RepairChannelStartZ { get; set; }
        public int ChassisSwapChannelDropId { get; set; }
        public float ChassisSwapChannelSec { get; set; }
        public bool HoldChassisSwapCmd { get; set; }
        public int? PreferredChassisSwapDropId { get; set; }
        public byte LastAppliedUseRepairSeq { get; set; }
        public float HealingDone { get; set; }
        public int RepairPickups { get; set; }
        public int ContestedPickups { get; set; }
        public float? EliminatedAtTime { get; set; }
        public int EliminationOrder { get; set; }
        public float LastDownedAtTime { get; set; }
        public int LastDownedOrder { get; set; }
        public bool AllWeaponsOutOfArc { get; set; }
        public int OutOfArcWeaponCount { get; set; }
        public int InArcWeaponCount { get; set; }
        public int DisabledWeaponCount { get; set; }

        public TargetLockState TargetLock { get; } = new();
        public TargetSelectionOp PendingTargetOp { get; set; }
        public ushort PendingExplicitTargetStableId { get; set; }
        public byte LastAppliedTargetOpSeq { get; set; }

        public bool IsInDropPod => Lifecycle == ContenderLifecycle.Deploying;
        public bool IsGroundedActive => Lifecycle == ContenderLifecycle.Active && !Grid.IsDestroyed;
        public bool WaitingForRespawn => Lifecycle == ContenderLifecycle.WaitingForRespawnWave;
        public bool Alive => !Grid.IsDestroyed && (Lifecycle == ContenderLifecycle.Active || Lifecycle == ContenderLifecycle.Deploying);

        public PlayerMatchStats GetMatchStats(MatchState state)
        {
            if (LastDeathRecap is { } recap && !Alive)
            {
                return new PlayerMatchStats(
                    DamageDealt: DamageDealt,
                    ArmorDamageDealt: ArmorDamageDealt,
                    CoreDamageDealt: CoreDamageDealt,
                    ComponentsDestroyed: ComponentsDestroyed,
                    CoreHits: CoreHits,
                    CoreBreaches: CoreBreaches,
                    Kills: Kills,
                    ContenderKills: ContenderKills,
                    SpectatorKills: SpectatorKills,
                    Placement: recap.MatchStats.Placement > 0 ? recap.MatchStats.Placement : state.ComputePlacement(this),
                    TotalContenders: recap.MatchStats.TotalContenders > 0 ? recap.MatchStats.TotalContenders : state.Contenders.Count,
                    SurvivalTimeSec: recap.MatchStats.SurvivalTimeSec);
            }

            float survival = EliminatedAtTime
                ?? (WaitingForRespawn && LastDownedAtTime > 0f ? LastDownedAtTime : state.Time);
            return new PlayerMatchStats(
                DamageDealt: DamageDealt,
                ArmorDamageDealt: ArmorDamageDealt,
                CoreDamageDealt: CoreDamageDealt,
                ComponentsDestroyed: ComponentsDestroyed,
                CoreHits: CoreHits,
                CoreBreaches: CoreBreaches,
                Kills: Kills,
                ContenderKills: ContenderKills,
                SpectatorKills: SpectatorKills,
                Placement: state.ComputePlacement(this),
                TotalContenders: state.Contenders.Count,
                SurvivalTimeSec: MathF.Max(0f, survival));
        }

        public void ResetForRedrop(ChassisGrid grid, float x, float y, float z, float yaw, float currentTime = 0f)
        {
            Grid = grid;
            X = x;
            Y = y;
            Z = z;
            Yaw = yaw;
            VelX = 0f;
            VelY = 0f;
            VelZ = 0f;
            Speed = 0f;
            ThrottleCmd = 0f;
            SteerCmd = 0f;
            VerticalThrottleCmd = 0f;
            TargetHoverAltY = grid.Spec.IsVtol ? (y - grid.Spec.HalfHeight + MatchRules.VtolDefaultHoverAgl) : 0f;
            FireCmd = false;
            FireGroupMaskCmd = 0;
            ChainFireGroupMask = 0;
            Array.Clear(ChainFireCursors, 0, ChainFireCursors.Length);
            Array.Clear(ChainFireCooldowns, 0, ChainFireCooldowns.Length);
            BrakeCmd = false;
            IsScrambling = false;
            DriveGearSign = 0;
            DriveReversalHoldTimer = 0f;
            DriveIdleSettleTimer = 0f;
            DriveDriftSnapTimer = 0f;
            OverheatWarned = false;
            MaxThermalRatio = 0f;
            BroadcastAttention = 0f;
            ActiveHoTKind = FieldRepairKind.None;
            ActiveHoTRemainingSec = 0f;
            ActiveHoTPauseSec = 0f;
            HoTSyncAccumulatorSec = 0f;
            HoTPendingCoreDelta = 0f;
            HoTPendingArmorDelta = 0f;
            StoredNanokits = 0;
            StoredRepairPatches = 0;
            RepairChannelKind = FieldRepairKind.None;
            RepairChannelElapsedSec = 0f;
            RepairChannelStartX = 0f;
            RepairChannelStartZ = 0f;
            ChassisSwapChannelDropId = 0;
            ChassisSwapChannelSec = 0f;
            HoldChassisSwapCmd = false;
            PreferredChassisSwapDropId = null;
            LastAppliedUseRepairSeq = 0;
            AllWeaponsOutOfArc = false;
            OutOfArcWeaponCount = 0;
            InArcWeaponCount = 0;
            DisabledWeaponCount = 0;
            TargetLock.Clear();
            TargetLock.IncomingMissileLock = false;
            PendingTargetOp = TargetSelectionOp.None;
            PendingExplicitTargetStableId = 0;
            LastAppliedTargetOpSeq = 0;
            HasTouchdownPose = false;
            TouchdownOnRoof = false;
            Lifecycle = ContenderLifecycle.Deploying;
            IncomingDamage.Clear();
            LastDeathRecap = null;
            SpawnedAtTime = currentTime;
            LoadoutVersion++;
            DamageVersion++;
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            CurrRotX = q.X;
            CurrRotY = q.Y;
            CurrRotZ = q.Z;
            CurrRotW = q.W;
            SnapPreviousPose();
            ResetAimTracker(yaw);
        }

        public void SnapPreviousPose()
        {
            PrevX = X;
            PrevY = Y;
            PrevZ = Z;
            PrevRotX = CurrRotX;
            PrevRotY = CurrRotY;
            PrevRotZ = CurrRotZ;
            PrevRotW = CurrRotW;
        }

        public void ResetAimTracker(float yaw)
        {
            AimTracker.Reset(yaw);
            AiAimSpreadRad = AimTracker.DynamicSpreadRad;
            AimX = X + MathF.Sin(yaw) * 25f;
            AimY = Y;
            AimZ = Z + MathF.Cos(yaw) * 25f;
            FireCmd = false;
            FireGroupMaskCmd = 0;
        }
    }

    public sealed class MatchState
    {
        public const int ContenderCount = 12;
        public const float ArenaHalfExtent = 1540f;
        public const float PickupRadius = 7.0f;
        public const float DriveOverRepairRadius = 4.5f;
        public const byte MaxStoredNanokits = 3;
        public const byte MaxStoredRepairPatches = 6;
        public const float InstantCoreKitChannelSec = 2.0f;
        public const float SlowPatchChannelSec = 0.5f;
        public const float RepairChannelMaxDriftM = 0.65f;
        public const float RepairChannelMaxHorizSpeedMps = 1.2f;
        public const float ChassisSwapChannelDurationSec = 0.35f;
        public const float ContactGhostDuration = 5.0f;
        public const float TouristHorizonMaxRange = 420f;
        public const int MaxGunfireHistory = 16;
        public const float GunfirePingTtlSeconds = 12f;

        public const float SionInitialSafeRadius = 1150f;
        public const float SionMinSafeRadius = 120f;

        public readonly record struct GunfireRecord(float X, float Z, float Time);

        private int _nextDropId = 1;
        private long _nextHitEventId = 1;
        private int _nextTracerId = 1;
        private int _nextEliminationOrder;
        private int _nextDownedOrder;
        private readonly GunfireRecord[] _gunfireRing = new GunfireRecord[MaxGunfireHistory];
        private int _gunfireWriteIndex;
        private int _gunfireCount;
        public const float SlowPatchDurationSec = 4.0f;
        public const float SlowPatchCoreFraction = 0.30f;
        public const float SlowPatchArmorFraction = 0.40f;
        public const float InstantCoreKitDurationSec = 12.0f;
        public const float InstantCoreKitCoreFraction = 1.00f;
        public const float InstantCoreKitArmorFraction = 1.00f;
        public const float InstantCoreKitCooldownCelsius = 25.0f;
        public const float InstantCoreKitHoTPauseOnDamageSec = 2.0f;

        public static readonly ChassisSpec[] Wave0ChassisPool =
        {
            Catalog.Hornet,
            Catalog.Ferret,
            Catalog.Kestrel,
            Catalog.Mule,
            Catalog.Raptor,
            Catalog.Spectre
        };

        public static readonly ChassisSpec[] Wave0SionChassisPool =
        {
            Catalog.Hornet,
            Catalog.Ferret,
            Catalog.Kestrel,
            Catalog.Mule,
            Catalog.Raptor,
            Catalog.Spectre,
            Catalog.Hornet,
            Catalog.Ferret,
            Catalog.Mule,
            Catalog.Raptor
        };

        public static bool IsPointWadingInWater(
            SionMapData? sionMap,
            TerrainField terrain,
            ChassisSpec spec,
            float x,
            float y,
            float z,
            bool isGroundedActive)
        {
            if (!isGroundedActive || sionMap is null || spec.IsVtol || !sionMap.IsWaterAt(x, z))
            {
                return false;
            }

            if (sionMap.Ground.PopulatedTileCount > 0)
            {
                if (!sionMap.Ground.TrySampleGroundLowest(x, z, out float bedY, out _, minNormalY: 0.25f))
                {
                    return false;
                }
                float footY = y - MatchRules.GetRideHeight(spec);
                if (footY - bedY > MatchRules.WaterWadingMaxAglMeters)
                {
                    return false;
                }
                if (sionMap.Ground.TrySampleGroundHighest(x, z, out float topY, out _, minNormalY: 0.25f) &&
                    topY > bedY + 0.25f &&
                    footY >= topY - MatchRules.WaterBridgeDeckClearanceMeters)
                {
                    return false;
                }
                return true;
            }

            float terrainY = terrain.SampleHeight(x, z);
            float legacyFootY = y - MatchRules.GetRideHeight(spec);
            if (legacyFootY - terrainY > MatchRules.WaterWadingMaxAglMeters)
            {
                return false;
            }

            float streetY = sionMap.Streets.SampleStreetMaxY(x, z);
            if (float.IsFinite(streetY) &&
                streetY > terrainY + 0.25f &&
                legacyFootY >= streetY - MatchRules.WaterBridgeDeckClearanceMeters)
            {
                return false;
            }

            return true;
        }

        public bool IsContenderWadingInWater(ContenderState c) =>
            IsPointWadingInWater(SionMap, Terrain, c.Grid.Spec, c.X, c.Y, c.Z, c.IsGroundedActive);

        private readonly bool _pendingSkipInitialDrop;
        private readonly List<GearDropTarget> _pendingLootTargets;
        private readonly List<(int ContenderId, float X, float Z, float Yaw)> _pendingContenderTargets;

        public MatchState(
            int seed = 42,
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            bool skipInitialDrop = false,
            bool startInLobby = false,
            byte squadSize = 1,
            ArenaScarLedgerSnapshot? initialScars = null,
            bool enableCameraDrones = true,
            int cameraDroneCount = -1,
            SionMapData? sionMapOverride = null,
            bool buildNavigation = true)
        {
            Seed = seed;
            MapKind = mapKind;
            SquadSize = (byte)Math.Clamp((int)squadSize, 1, 4);
            Weather = WeatherPresets.ForMode(WeatherMode.Clear, mapKind);
            _pendingSkipInitialDrop = skipInitialDrop;
            Rng = new Random(seed);
            Broadcast = new BroadcastFeed();
            Broadcast.BindContenderNameLookup(id =>
                (uint)id < (uint)Contenders.Count ? Contenders[id].Name : $"Contender {id + 1:00}");
            OrbitalDrop = new OrbitalDropSystem(this);
            StadiumFootball.Enabled = mapKind == ArenaMapKind.Sion;
            if (StadiumFootball.Enabled)
            {
                StadiumFootball.ResetToCenter(clearGoalFlag: true);
            }
            _pendingContenderTargets = new List<(int ContenderId, float X, float Z, float Yaw)>(ContenderCount);

            List<GearDropTarget> lootTargets;
            if (mapKind == ArenaMapKind.Sion)
            {
                SionCityCatalog.PrewarmSionSimulationJit();
                SionMap = sionMapOverride ?? SionMapLoader.Load();
                if (SionMap.Trees.Count > 0)
                {
                    SionTrees = new SionTreeDestructionState(SionMap.Trees);
                }
                Terrain = SionMap.Ground.PopulatedTileCount > 0
                    ? TerrainField.LoadGroundCatalog(
                        SionMap.Ground,
                        SionMap.Metadata.SizeMeters,
                        SionMap.Metadata.MinY,
                        SionMap.Metadata.MaxY,
                        (ulong)seed)
                    : TerrainField.LoadSharedHeightmap(
                        SionMap.Metadata.SizeMeters,
                        SionMap.Metadata.GridRes,
                        SionMap.Metadata.TileGrid,
                        SionMap.BaseDem,
                        SionMap.BaseDemMinY,
                        SionMap.BaseDemScale,
                        SionMap.Metadata.MinY,
                        SionMap.Metadata.MaxY,
                        (ulong)seed);
                if (SionMap.CityCatalog is not null)
                {
                    SionCity = new SionCityDestructionState(SionMap.CityCatalog, Terrain);
                }
                if (!Terrain.IsTinMode && (SionMap.Tracks.Count > 0 || SionMap.Crossings.Count > 0))
                {
                    var staticBrushes = new List<TerrainBrush>(SionMap.Tracks.Count + SionMap.Crossings.Count);
                    staticBrushes.AddRange(SionMap.Tracks.Brushes);
                    staticBrushes.AddRange(SionMap.Crossings.Brushes);
                    Terrain.InitializeStaticBrushes(staticBrushes);
                }
                SionFloodlights = new SionFloodlightDestructionState(
                    SionFloodlightCatalog.CreateSionDefault(Terrain, SionMap.Streets));
                SionCuratedProps = new SionCuratedPropDestructionState(
                    SionCuratedPropCatalog.LoadOrCreateForSion(SionMap),
                    SionMap.Props);
                ScarLedger = new ArenaScarLedger(SionMap.AssetFingerprint);
                ArenaCoverBoxes = Array.Empty<ArenaBoxSpec>();
                DesertOutposts = Array.Empty<DesertOutpostSpec>();
                DesertOutpostPieces = Array.Empty<DesertOutpostPiece>();
                float finalCenterX = 0f;
                float finalCenterZ = 0f;
                if (buildNavigation)
                {
                    Occupancy = StaticOccupancy.BuildOrSharePristine(this);
                    Nav = new NavField(this, buildRingField: false);
                    (finalCenterX, finalCenterZ) = RingCentrePicker.Pick(this, seed, Nav);
                }
                else
                {
                    Occupancy = null!;
                    Nav = null!;
                }
                if (initialScars is not null)
                {
                    ApplyPersistentScars(initialScars);
                }
                Spectators = new SpectatorRing(
                    seed + 101,
                    SpectatorRing.DefaultSpectatorCount,
                    initialRadius: SionInitialSafeRadius,
                    minRadius: SionMinSafeRadius,
                    arenaHalfExtent: Terrain.MapHalfExtent,
                    finalCenterX: finalCenterX,
                    finalCenterZ: finalCenterZ);
                if (buildNavigation)
                {
                    Nav.InitializeRingField(this);
                }
                ArenaBoundaryBoxes = BuildBoundaryBoxes(
                    Terrain.MapHalfExtent + 4f,
                    SionMap.Metadata.MinY - 12f,
                    SionMap.Metadata.MaxY + 140f);
                SeatSpectatorsOnSion();
                SpawnContenders();
                AssignDefaultSquadIds();
                ApplySquadFormationTargets();
                lootTargets = BuildInitialLootTargetsSion();
            }
            else
            {
                var (outposts, rawPieces, rawCover) = DesertOutpostLayout.BuildOutposts();
                DesertOutposts = outposts;
                Terrain = TerrainField.Generate((ulong)seed, rawCover, outposts);
                ScarLedger = new ArenaScarLedger($"desert:{seed}");
                ArenaCoverBoxes = SeatBoxesOnTerrain(rawCover, Terrain);
                DesertOutpostPieces = DesertOutpostLayout.SeatPiecesOnTerrain(rawPieces, Terrain, ArenaCoverBoxes);
                float finalCenterX = 0f;
                float finalCenterZ = 0f;
                if (buildNavigation)
                {
                    Occupancy = StaticOccupancy.BuildOrSharePristine(this);
                    Nav = new NavField(this, buildRingField: false);
                    (finalCenterX, finalCenterZ) = RingCentrePicker.Pick(this, seed, Nav);
                }
                else
                {
                    Occupancy = null!;
                    Nav = null!;
                }
                if (initialScars is not null)
                {
                    ApplyPersistentScars(initialScars);
                }
                Spectators = new SpectatorRing(
                    seed + 101,
                    finalCenterX: finalCenterX,
                    finalCenterZ: finalCenterZ);
                if (buildNavigation)
                {
                    Nav.InitializeRingField(this);
                }
                ArenaBoundaryBoxes = BuildBoundaryBoxes(ArenaHalfExtent, -48f, 400f);
                SpawnContenders();
                AssignDefaultSquadIds();
                ApplySquadFormationTargets();
                lootTargets = BuildInitialLootTargetsDesert();
            }

            _pendingLootTargets = lootTargets;
            int specCap = Math.Max(SpectatorRing.DefaultSpectatorCount, Spectators.Spectators.Count);
            for (int i = 0; i < ContenderCount; i++)
            {
                _observerStates[i] = new ObserverDetectionState(specCap);
            }

            int effectiveDroneCount = cameraDroneCount < 0
                ? CameraDroneSwarm.DefaultCountForMap(mapKind)
                : cameraDroneCount;
            if (enableCameraDrones && effectiveDroneCount > 0)
            {
                CameraDrones = new CameraDroneSwarm(seed + 777, this, effectiveDroneCount);
            }

            if (startInLobby)
            {
                Phase = MatchPhase.Lobby;
                Lobby = new LobbyState(ContenderCount, mapKind, seed, squadSize: SquadSize);
                for (int i = 0; i < Contenders.Count; i++)
                {
                    Contenders[i].Lifecycle = ContenderLifecycle.Deploying;
                }
            }
            else if (skipInitialDrop)
            {
                for (int i = 0; i < Contenders.Count; i++)
                {
                    Contenders[i].Lifecycle = ContenderLifecycle.Active;
                }
                for (int i = 0; i < lootTargets.Count; i++)
                {
                    var t = lootTargets[i];
                    if (t.Chassis is not null) SpawnChassisDrop(t.X, t.Z, t.Chassis, t.IsContested, t.IsSalvagedWreck);
                    else if (t.Module is not null) SpawnModuleDrop(t.X, t.Z, t.Module, t.IsContested);
                    else if (t.RepairKind != FieldRepairKind.None) SpawnRepairDrop(t.X, t.Z, t.RepairKind, t.IsContested);
                }
                OrbitalDrop.MarkWave0CompletedImmediately();
                Broadcast.EmitMatchStart(0f, mapKind);
            }
            else
            {
                OrbitalDrop.BeginWave0(_pendingContenderTargets, _pendingLootTargets, DefaultDropSurfaceQuery);
                Broadcast.EmitMatchStart(0f, mapKind);
            }
        }

        public bool StartFromLobby(DropSurfaceQuery? surfaceQuery = null)
        {
            if (Phase != MatchPhase.Lobby)
            {
                return false;
            }

            if (!HasNavigation)
            {
                EnsureNavigationBuilt();
            }

            Phase = MatchPhase.Active;
            Time = 0f;
            WinnerContenderId = null;
            if (Lobby is not null)
            {
                Lobby.CountdownSeconds = null;
                Lobby.ForceLaunched = false;
                for (int i = 0; i < Contenders.Count && i < Lobby.Slots.Length; i++)
                {
                    Contenders[i].SquadId = SquadSize > 1 ? Lobby.Slots[i].SquadId : (byte)i;
                }
            }
            ApplySquadFormationTargets();

            if (_pendingSkipInitialDrop)
            {
                for (int i = 0; i < Contenders.Count; i++)
                {
                    Contenders[i].Lifecycle = ContenderLifecycle.Active;
                }
                for (int i = 0; i < _pendingLootTargets.Count; i++)
                {
                    var t = _pendingLootTargets[i];
                    if (t.Chassis is not null) SpawnChassisDrop(t.X, t.Z, t.Chassis, t.IsContested, t.IsSalvagedWreck);
                    else if (t.Module is not null) SpawnModuleDrop(t.X, t.Z, t.Module, t.IsContested);
                    else if (t.RepairKind != FieldRepairKind.None) SpawnRepairDrop(t.X, t.Z, t.RepairKind, t.IsContested);
                }
                OrbitalDrop.MarkWave0CompletedImmediately();
            }
            else
            {
                OrbitalDrop.BeginWave0(_pendingContenderTargets, _pendingLootTargets, surfaceQuery ?? DefaultDropSurfaceQuery);
            }

            Broadcast.EmitMatchStart(0f, MapKind);
            return true;
        }

        public int Seed { get; }
        public ArenaMapKind MapKind { get; }
        public byte SquadSize { get; }
        public SionMapData? SionMap { get; }
        public WeatherState Weather { get; private set; }

        public void SetWeather(WeatherState next)
        {
            ArgumentNullException.ThrowIfNull(next);
            var sanitized = next.Clone();
            sanitized.Sanitize();
            if (MapKind == ArenaMapKind.Desert && sanitized.Mode == WeatherMode.LiveSion)
            {
                Weather = WeatherPresets.ClearDesert;
                return;
            }
            Weather = sanitized;
        }

        public bool AreAllies(int contenderA, int contenderB) =>
            SquadSize > 1 &&
            contenderA >= 0 && contenderA < Contenders.Count &&
            contenderB >= 0 && contenderB < Contenders.Count &&
            Contenders[contenderA].SquadId == Contenders[contenderB].SquadId;

        public ContenderState? GetSquadLeader(byte squadId)
        {
            ContenderState? best = null;
            for (int i = 0; i < Contenders.Count; i++)
            {
                var c = Contenders[i];
                if (c.SquadId != squadId) continue;
                if (best is null || (c.IsHuman && !best.IsHuman) || (c.IsHuman == best.IsHuman && c.Id < best.Id))
                {
                    best = c;
                }
            }
            return best;
        }

        public int GetSquadMemberRank(int contenderId)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count || SquadSize <= 1)
            {
                return 0;
            }
            var target = Contenders[contenderId];
            int rank = 0;
            for (int i = 0; i < Contenders.Count; i++)
            {
                var c = Contenders[i];
                if (c.Id == target.Id || c.SquadId != target.SquadId) continue;
                if ((c.IsHuman && !target.IsHuman) || (c.IsHuman == target.IsHuman && c.Id < target.Id))
                {
                    rank++;
                }
            }
            return rank;
        }
        public Random Rng { get; }
        public float Time { get; set; }
        public MatchPhase Phase { get; set; } = MatchPhase.Active;
        public LobbyState? Lobby { get; set; }
        public int? WinnerContenderId { get; set; }

        public TerrainField Terrain { get; }
        public ArenaScarLedger ScarLedger { get; }
        public SionCityDestructionState? SionCity { get; }
        public SionTreeDestructionState? SionTrees { get; }
        public SionFloodlightDestructionState? SionFloodlights { get; }
        public SionCuratedPropDestructionState? SionCuratedProps { get; }
        public List<ContenderState> Contenders { get; } = new();

        public void ApplyPersistentScars(ArenaScarLedgerSnapshot snapshot)
        {
            ScarLedger.LoadFromSnapshot(snapshot);
            ScarLedger.ApplyToTerrain(Terrain);
            SionCity?.ApplyScarEntries(ScarLedger.Buildings.Values);
            SionTrees?.ApplyScarEntries(ScarLedger.Trees.Values);
            SionFloodlights?.ApplyScarEntries(ScarLedger.Floodlights.Values);
            SionCuratedProps?.ApplyScarEntries(ScarLedger.CuratedProps.Values);
            if (Nav is not null)
            {
                var terrainScars = ScarLedger.Terrain;
                for (int i = 0; i < terrainScars.Count; i++)
                {
                    var s = terrainScars[i];
                    var kind = (TerrainStampKind)s.Kind;
                    if (kind == TerrainStampKind.Crater ||
                        kind == TerrainStampKind.Rubble ||
                        kind == TerrainStampKind.RubbleTalus)
                    {
                        Nav.MarkDirty(s.X, s.Z, s.Radius + NavField.CellSizeMeters);
                    }
                }
            }
        }

        public bool ApplyBuildingFracture(ushort buildingId, ulong collapsedMask, ulong damagedMask, bool recordInLedger = true)
        {
            if (SionCity is null || !SionCity.ApplyFractureState(buildingId, collapsedMask, damagedMask))
            {
                return false;
            }
            if (recordInLedger)
            {
                ScarLedger.RecordBuildingState(
                    buildingId,
                    SionCity.GetCollapsedMask(buildingId),
                    SionCity.GetDamagedMask(buildingId));
            }
            return true;
        }

        public bool ApplyWallCellBreach(WallBreachEvent ev, bool recordInLedger = true)
        {
            if (SionCity is null)
            {
                return false;
            }
            var (lo, hi) = WallCellState.UnpackMissing11Bytes(ev.MissingMask11);
            var key = new WallCellKey(ev.BuildingId, ev.ZoneIndex, ev.SegIndex, ev.CellU, ev.CellV, ev.MemberKind);
            if (!SionCity.ApplyWallCellMissingMask(key, lo, hi))
            {
                return false;
            }
            if (recordInLedger)
            {
                ScarLedger.RecordWallCellState(in key, lo, hi);
            }
            return true;
        }

        public bool ApplyTreeState(ushort treeId, SionTreeState state, bool recordInLedger = true)
        {
            if (SionTrees is null || !SionTrees.SetState(treeId, state))
            {
                return false;
            }
            if (recordInLedger)
            {
                ScarLedger.RecordTreeState(treeId, (byte)state);
            }
            return true;
        }

        public bool ApplyFloodlightState(ushort towerId, FloodlightState state, float collapseYaw = 0f, bool recordInLedger = true)
        {
            if (SionFloodlights is null || !SionFloodlights.SetState(towerId, state, collapseYaw))
            {
                return false;
            }
            if (recordInLedger)
            {
                ScarLedger.RecordFloodlightState(towerId, (byte)state, SionFloodlights.GetCollapseYaw(towerId));
            }
            return true;
        }

        public bool ApplyCuratedPropState(ushort propId, CuratedPropState state, bool recordInLedger = true)
        {
            if (SionCuratedProps is null || !SionCuratedProps.SetState(propId, state))
            {
                return false;
            }
            if (recordInLedger)
            {
                ScarLedger.RecordCuratedPropState(propId, (byte)state);
            }
            return true;
        }

        public void ApplyTerrainStamp(TerrainStampEvent stamp, bool recordInLedger = true)
        {
            switch ((TerrainStampKind)stamp.Kind)
            {
                case TerrainStampKind.Crater:
                    Terrain.StampCrater(stamp.X, stamp.Z, stamp.Radius, stamp.Depth);
                    Nav?.MarkDirty(stamp.X, stamp.Z, stamp.Radius + 8f);
                    break;
                case TerrainStampKind.Scorch:
                    Terrain.StampScorch(stamp.X, stamp.Z, stamp.Radius);
                    break;
                case TerrainStampKind.Track:
                    Terrain.StampTrack(stamp.X, stamp.Z, stamp.Yaw, stamp.Radius, stamp.Length);
                    return;
                case TerrainStampKind.Rubble:
                    Terrain.StampRubble(stamp.X, stamp.Z, stamp.Radius, stamp.Depth, stamp.Yaw);
                    Nav?.MarkDirty(stamp.X, stamp.Z, stamp.Radius + 8f);
                    break;
                case TerrainStampKind.RubbleTalus:
                    Terrain.StampRubbleTalus(stamp.X, stamp.Z, stamp.Radius, stamp.Depth, stamp.Yaw);
                    Nav?.MarkDirty(stamp.X, stamp.Z, stamp.Radius + 8f);
                    break;
            }
            if (recordInLedger)
            {
                ScarLedger.RecordTerrainStamp(stamp);
            }
        }

        public void RepairArenaScars()
        {
            Terrain.ClearDynamicScars();
            SionCity?.RepairAll();
            SionTrees?.RepairAll();
            SionFloodlights?.RepairAll();
            SionCuratedProps?.RepairAll();
            ScarLedger.Clear();
            Occupancy?.Refresh(this);
            Nav?.MarkAllDirty();
            Nav?.Refresh(this, int.MaxValue);
            if (StadiumFootball.Enabled)
            {
                StadiumFootball.ResetToCenter(clearGoalFlag: true);
            }
        }

        public bool IsSolidBuildingAtXz(float x, float z, float padding = 0f) =>
            SionCity is not null
                ? SionCity.IsSolidBuildingAtXz(x, z, padding)
                : (SionMap is not null && SionMap.IsInsideAnyBuildingXz(x, z, padding));
        public StaticOccupancy Occupancy { get; private set; }
        public NavField Nav { get; private set; }
        public bool HasNavigation => Nav is not null && Occupancy is not null;

        public void EnsureNavigationBuilt()
        {
            if (HasNavigation)
            {
                return;
            }
            Occupancy = StaticOccupancy.BuildOrSharePristine(this);
            Nav = new NavField(this, buildRingField: false);
            (float finalCenterX, float finalCenterZ) = RingCentrePicker.Pick(this, Seed, Nav);
            Spectators.SetReplicatedFinalCenter(finalCenterX, finalCenterZ);
            Nav.InitializeRingField(this);
        }
        public SpectatorRing Spectators { get; }
        public CameraDroneSwarm? CameraDrones { get; }
        public StadiumFootballState StadiumFootball { get; } = new();
        public List<GroundDrop> GroundDrops { get; } = new();
        public List<TracerEvent> Tracers { get; } = new();
        public List<HitFeedbackEvent> HitEvents { get; } = new();
        public BroadcastFeed Broadcast { get; }
        public OrbitalDropSystem OrbitalDrop { get; }
        public List<DropPodLifecycleEvent> PodEvents { get; } = new();
        public IReadOnlyList<ArenaBoxSpec> ArenaCoverBoxes { get; }
        public IReadOnlyList<DesertOutpostSpec> DesertOutposts { get; }
        public IReadOnlyList<DesertOutpostPiece> DesertOutpostPieces { get; }
        public IReadOnlyList<ArenaBoxSpec> ArenaBoundaryBoxes { get; }

        private readonly ObserverDetectionState[] _observerStates = new ObserverDetectionState[ContenderCount];

        public void RecordGunfire(float x, float z)
        {
            _gunfireRing[_gunfireWriteIndex] = new GunfireRecord(x, z, Time);
            _gunfireWriteIndex = (_gunfireWriteIndex + 1) % MaxGunfireHistory;
            if (_gunfireCount < MaxGunfireHistory)
            {
                _gunfireCount++;
            }
        }

        public int CopyRecentGunfireWithin(
            float obsX,
            float obsZ,
            float maxDist,
            float maxAge,
            Span<Bots.BotGunfirePing> dest)
        {
            float maxDistSq = maxDist * maxDist;
            int written = 0;
            for (int offset = 0; offset < _gunfireCount && written < dest.Length; offset++)
            {
                int idx = (_gunfireWriteIndex - 1 - offset + MaxGunfireHistory) % MaxGunfireHistory;
                var rec = _gunfireRing[idx];
                float age = Time - rec.Time;
                if (age < 0f || age > maxAge)
                {
                    continue;
                }

                float dx = rec.X - obsX;
                float dz = rec.Z - obsZ;
                if (dx * dx + dz * dz <= maxDistSq)
                {
                    dest[written++] = new Bots.BotGunfirePing(rec.X, rec.Z, age);
                }
            }
            return written;
        }

        public void RecordContenderDowned(ContenderState contender)
        {
            contender.LastDownedAtTime = Time;
            contender.LastDownedOrder = ++_nextDownedOrder;
        }

        public void RecordContenderEliminated(ContenderState contender)
        {
            contender.EliminatedAtTime ??= Time;
            if (contender.EliminationOrder == 0)
            {
                contender.EliminationOrder = ++_nextEliminationOrder;
            }
        }

        public int ComputePlacement(ContenderState contender)
        {
            int total = Math.Max(1, Contenders.Count);
            if (WinnerContenderId == contender.Id)
            {
                return 1;
            }
            if (contender.EliminationOrder > 0)
            {
                return Math.Clamp(total - contender.EliminationOrder + 1, 1, total);
            }
            int remaining = 0;
            for (int i = 0; i < Contenders.Count; i++)
            {
                if (Contenders[i].EliminationOrder == 0)
                {
                    remaining++;
                }
            }
            return Math.Clamp(remaining, 1, total);
        }

        public void PromoteDeathRecapToFinalElimination(ContenderState contender)
        {
            if (contender.LastDeathRecap is null)
            {
                return;
            }
            contender.LastDeathRecap.IsFinalElimination = true;
            float survival = contender.EliminatedAtTime ?? Time;
            contender.LastDeathRecap.MatchStats = new PlayerMatchStats(
                DamageDealt: contender.DamageDealt,
                ArmorDamageDealt: contender.ArmorDamageDealt,
                CoreDamageDealt: contender.CoreDamageDealt,
                ComponentsDestroyed: contender.ComponentsDestroyed,
                CoreHits: contender.CoreHits,
                CoreBreaches: contender.CoreBreaches,
                Kills: contender.Kills,
                ContenderKills: contender.ContenderKills,
                SpectatorKills: contender.SpectatorKills,
                Placement: ComputePlacement(contender),
                TotalContenders: Contenders.Count,
                SurvivalTimeSec: MathF.Max(0f, survival));
            contender.DeathRecapVersion++;
        }

        public int CountAliveContenders()
        {
            int alive = 0;
            for (int i = 0; i < Contenders.Count; i++)
            {
                if (Contenders[i].Alive)
                {
                    alive++;
                }
            }
            return Math.Clamp(alive, 0, Contenders.Count);
        }

        public event Action<ContenderState>? ChassisSwapped;
        public event Action<ContenderState>? LoadoutChanged;
        public event Action<GroundDrop>? DropSpawned;
        public event Action<int, int>? DropPickedUp;
        public event Action<ContenderState, FieldRepairKind, float, float, float>? RepairApplied;
        public event Action<ContenderState>? ContenderPodTouchedDown;
        public event Action<ContenderState>? ContenderRespawned;

        internal void NotifyContenderPodTouchedDown(ContenderState c) => ContenderPodTouchedDown?.Invoke(c);
        internal void NotifyContenderRespawned(ContenderState c) => ContenderRespawned?.Invoke(c);
        public void NotifyLoadoutChanged(ContenderState c) => LoadoutChanged?.Invoke(c);

        public long AllocateHitEventId() => _nextHitEventId++;
        public int AllocateTracerId() => _nextTracerId++;

        public static WeaponVisualClass ClassifyWeaponVisual(ModuleSpec mod) =>
            mod.VisualClassOverride ?? ClassifyWeaponVisual(mod.Id);

        public static WeaponVisualClass ClassifyWeaponVisual(string weaponId) => weaponId switch
        {
            "autocannon" => WeaponVisualClass.Autocannon,
            "flak" or "recoilless" => WeaponVisualClass.Explosive,
            "gilded_lance" or "touring_plasma" or "aegis_pd" => WeaponVisualClass.ThermalBeam,
            _ when ProceduralWeaponGenerator.TryParseId(weaponId, out var key) => ProceduralWeaponGenerator.Generate(key).VisualClass,
            _ => WeaponVisualClass.KineticLight
        };

        public static bool IsContactOnRadar(in PlayerContactMemory mem) =>
            mem.VisibleToPlayer || mem.FaintHorizonPing || (mem.HasEverBeenSeen && mem.LastSeenAge <= ContactGhostDuration);

        public bool TryGetObserverState(int observerId, out ObserverDetectionState? obs)
        {
            if ((uint)observerId < (uint)_observerStates.Length)
            {
                obs = _observerStates[observerId];
                return obs is not null;
            }
            obs = null;
            return false;
        }

        public ObserverDetectionState GetOrCreateObserverState(int observerId)
        {
            if ((uint)observerId >= (uint)_observerStates.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(observerId));
            }
            return _observerStates[observerId] ??= new ObserverDetectionState(Spectators.Spectators.Count);
        }

        public GroundDrop? FindDropById(int dropId)
        {
            for (int i = 0; i < GroundDrops.Count; i++)
            {
                if (GroundDrops[i].Id == dropId)
                {
                    return GroundDrops[i];
                }
            }
            return null;
        }

        public static bool CanConsumeFieldRepair(ChassisGrid grid) =>
            grid.CoreHp < grid.MaxCoreHp - 0.5f || grid.TotalArmorRatio() < 0.995f;

        public static float GetRepairChannelDurationSec(FieldRepairKind kind) => kind switch
        {
            FieldRepairKind.InstantCoreKit => InstantCoreKitChannelSec,
            FieldRepairKind.SlowPatch => SlowPatchChannelSec,
            _ => 0f
        };

        public GroundDrop SpawnModuleDrop(float x, float z, ModuleSpec module, bool isContested = false, bool isSalvagedWreck = false)
        {
            var drop = new GroundDrop(_nextDropId++, x, z, null, module, FieldRepairKind.None, isContested, isSalvagedWreck);
            GroundDrops.Add(drop);
            DropSpawned?.Invoke(drop);
            return drop;
        }

        public GroundDrop SpawnChassisDrop(
            float x,
            float z,
            ChassisSpec chassis,
            bool isContested = false,
            bool isSalvagedWreck = false,
            float? armorRatio = null,
            float? coreHpRatio = null)
        {
            var drop = new GroundDrop(_nextDropId++, x, z, chassis, null, FieldRepairKind.None, isContested, isSalvagedWreck, armorRatio, coreHpRatio);
            GroundDrops.Add(drop);
            DropSpawned?.Invoke(drop);
            return drop;
        }

        public GroundDrop SpawnRepairDrop(float x, float z, FieldRepairKind repairKind, bool isContested = false)
        {
            if (repairKind == FieldRepairKind.None)
            {
                throw new ArgumentOutOfRangeException(nameof(repairKind), "Repair drop requires a valid FieldRepairKind.");
            }

            var drop = new GroundDrop(_nextDropId++, x, z, null, null, repairKind, isContested, isSalvagedWreck: false);
            GroundDrops.Add(drop);
            DropSpawned?.Invoke(drop);
            return drop;
        }

        public GroundDrop ApplyReplicatedDropSpawned(
            int dropId,
            float x,
            float z,
            ChassisSpec? chassis,
            ModuleSpec? module,
            FieldRepairKind repairKind = FieldRepairKind.None,
            bool isContested = false,
            bool isSalvagedWreck = false,
            float? armorRatio = null)
        {
            for (int i = 0; i < GroundDrops.Count; i++)
            {
                if (GroundDrops[i].Id == dropId)
                {
                    return GroundDrops[i];
                }
            }
            if (dropId >= _nextDropId) _nextDropId = dropId + 1;
            var drop = new GroundDrop(dropId, x, z, chassis, module, repairKind, isContested, isSalvagedWreck, armorRatio);
            GroundDrops.Add(drop);
            return drop;
        }

        public void ApplyReplicatedDropPickedUp(int dropId)
        {
            for (int i = 0; i < GroundDrops.Count; i++)
            {
                if (GroundDrops[i].Id == dropId)
                {
                    GroundDrops[i].PickedUp = true;
                    return;
                }
            }
        }

        public bool TryEquipCargo(int contenderId, int cargoIndex, string hardpointId)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.IsGroundedActive)
            {
                return false;
            }

            var displaced = new List<ModuleSpec>();
            bool ok = contender.Grid.TryEquipFromCargo(cargoIndex, hardpointId, displaced);
            if (!ok)
            {
                return false;
            }

            for (int i = 0; i < displaced.Count; i++)
            {
                (float dropX, float dropZ) = ResolveSideDropPoint(contender, i);
                var displacedDrop = SpawnModuleDrop(dropX, dropZ, displaced[i], isContested: false, isSalvagedWreck: true);
                displacedDrop.CachedGroundY = Terrain.SampleHeight(dropX, dropZ);
                displacedDrop.CachedGroundTerrainVersion = Terrain.StructuralVersion;
            }
            contender.UpgradesCompleted++;
            contender.LoadoutVersion++;
            LoadoutChanged?.Invoke(contender);
            return true;
        }

        public bool TryJettisonModule(int contenderId, bool isMounted, int cargoIndex, string? hardpointId)
        {
            if ((uint)contenderId >= (uint)Contenders.Count)
            {
                return false;
            }

            if (Phase != MatchPhase.Active)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.IsGroundedActive)
            {
                return false;
            }

            ModuleSpec? removedSpec;
            if (isMounted)
            {
                if (string.IsNullOrEmpty(hardpointId) ||
                    !contender.Grid.TryJettisonMounted(hardpointId, out removedSpec))
                {
                    return false;
                }
            }
            else
            {
                if (!contender.Grid.TryJettisonCargo(cargoIndex, out removedSpec))
                {
                    return false;
                }
            }

            if (removedSpec is null)
            {
                return false;
            }

            (float dropX, float dropZ) = ResolveSideDropPoint(contender);
            var drop = SpawnModuleDrop(dropX, dropZ, removedSpec, isContested: false, isSalvagedWreck: true);
            drop.CachedGroundY = Terrain.SampleHeight(dropX, dropZ);
            drop.CachedGroundTerrainVersion = Terrain.StructuralVersion;

            contender.LoadoutVersion++;
            LoadoutChanged?.Invoke(contender);
            return true;
        }

        private (float X, float Z) ResolveSideDropPoint(ContenderState contender, int ordinalOffset = 0)
        {
            float fwdX = MathF.Sin(contender.Yaw);
            float fwdZ = MathF.Cos(contender.Yaw);
            float rightX = MathF.Cos(contender.Yaw);
            float rightZ = -MathF.Sin(contender.Yaw);
            float baseDist = MathF.Min(
                PickupRadius - 0.5f,
                Math.Clamp(MathF.Max(1.8f, contender.Grid.Spec.HalfWidth + 1.05f), 1.8f, 4.0f) + ordinalOffset * 0.65f);
            float maxB = Terrain.MapHalfExtent - 2.0f;

            const float invSqrt2 = 0.70710678f;
            ReadOnlySpan<float> dirX = stackalloc float[]
            {
                rightX,
                -rightX,
                -fwdX,
                fwdX,
                (rightX + fwdX) * invSqrt2,
                (-rightX + fwdX) * invSqrt2,
                (rightX - fwdX) * invSqrt2,
                (-rightX - fwdX) * invSqrt2
            };
            ReadOnlySpan<float> dirZ = stackalloc float[]
            {
                rightZ,
                -rightZ,
                -fwdZ,
                fwdZ,
                (rightZ + fwdZ) * invSqrt2,
                (-rightZ + fwdZ) * invSqrt2,
                (rightZ - fwdZ) * invSqrt2,
                (-rightZ - fwdZ) * invSqrt2
            };
            ReadOnlySpan<float> scales = stackalloc float[] { 1.0f, 0.60f, 0.35f };
            for (int s = 0; s < scales.Length; s++)
            {
                float r = baseDist * scales[s];
                for (int i = 0; i < 8; i++)
                {
                    float cx = contender.X + dirX[i] * r;
                    float cz = contender.Z + dirZ[i] * r;
                    if (MathF.Abs(cx) <= maxB &&
                        MathF.Abs(cz) <= maxB &&
                        !IsSolidBuildingAtXz(cx, cz, 0.65f) &&
                        !IsNearCoverBox(cx, cz, 0.65f))
                    {
                        return (cx, cz);
                    }
                }
            }

            if (MathF.Abs(contender.X) <= Terrain.MapHalfExtent && MathF.Abs(contender.Z) <= Terrain.MapHalfExtent)
            {
                return (Math.Clamp(contender.X, -maxB, maxB), Math.Clamp(contender.Z, -maxB, maxB));
            }

            return FindClearDropPoint(contender.X + rightX * baseDist, contender.Z + rightZ * baseDist, pad: 0.65f);
        }

        public bool SetWeaponGroupMask(int contenderId, string hardpointId, byte groupMask)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count || string.IsNullOrEmpty(hardpointId))
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.Alive)
            {
                return false;
            }

            var mod = contender.Grid.GetMountedOn(hardpointId);
            if (mod is null || mod.Spec.Kind != HardpointKind.Weapon)
            {
                return false;
            }

            byte sanitized = WeaponGroupRules.SanitizeGroupMask(groupMask);
            if (mod.FireGroupMask == sanitized)
            {
                return true;
            }

            mod.FireGroupMask = sanitized;
            contender.LoadoutVersion++;
            LoadoutChanged?.Invoke(contender);
            return true;
        }

        public bool ToggleChainFireGroup(int contenderId, int groupIndex)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count || (uint)groupIndex >= WeaponGroupRules.GroupCount)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.Alive)
            {
                return false;
            }

            byte bit = WeaponGroupRules.GroupBit(groupIndex);
            contender.ChainFireGroupMask = WeaponGroupRules.SanitizeGroupMask((byte)(contender.ChainFireGroupMask ^ bit));
            contender.ChainFireCooldowns[groupIndex] = 0f;
            contender.LoadoutVersion++;
            LoadoutChanged?.Invoke(contender);
            return true;
        }

        public bool AutoAssignWeaponGroups(int contenderId)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.Alive)
            {
                return false;
            }

            WeaponGroupRules.GenerateWeaponGroups(contender.Grid);
            Array.Clear(contender.ChainFireCursors, 0, contender.ChainFireCursors.Length);
            Array.Clear(contender.ChainFireCooldowns, 0, contender.ChainFireCooldowns.Length);
            contender.LoadoutVersion++;
            LoadoutChanged?.Invoke(contender);
            return true;
        }

        public GroundDrop? FindNearestInteractableDrop(int contenderId, bool includeBlockedRepair = false)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return null;
            }

            var contender = Contenders[contenderId];
            if (!contender.IsGroundedActive)
            {
                return null;
            }

            bool canConsumeRepair = CanConsumeFieldRepair(contender.Grid);
            GroundDrop? nearest = null;
            float bestDistSq = PickupRadius * PickupRadius;
            GroundDrop? nearestBlockedRepair = null;
            float bestBlockedDistSq = PickupRadius * PickupRadius;

            for (int i = 0; i < GroundDrops.Count; i++)
            {
                var d = GroundDrops[i];
                if (d.PickedUp || !d.HasPayload)
                {
                    continue;
                }

                float dx = d.X - contender.X;
                float dz = d.Z - contender.Z;
                float d2 = dx * dx + dz * dz;
                if (d.RepairKind != FieldRepairKind.None && !canConsumeRepair)
                {
                    if (includeBlockedRepair && d2 <= bestBlockedDistSq)
                    {
                        bestBlockedDistSq = d2;
                        nearestBlockedRepair = d;
                    }
                    continue;
                }

                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    nearest = d;
                }
            }

            return nearest ?? (includeBlockedRepair ? nearestBlockedRepair : null);
        }

        public bool TryInteractDropById(int contenderId, int dropId)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.IsGroundedActive)
            {
                return false;
            }

            float maxDistSq = PickupRadius * PickupRadius;
            for (int i = 0; i < GroundDrops.Count; i++)
            {
                var d = GroundDrops[i];
                if (d.Id != dropId || d.PickedUp)
                {
                    continue;
                }

                float dx = d.X - contender.X;
                float dz = d.Z - contender.Z;
                if (dx * dx + dz * dz > maxDistSq)
                {
                    return false;
                }

                if (d.Module is not null)
                {
                    return ExecuteModuleDropPickup(contenderId, contender, d);
                }
                if (d.Chassis is not null)
                {
                    return ExecuteChassisDropSwap(contender, d);
                }
                if (d.RepairKind != FieldRepairKind.None)
                {
                    return TryStoreOrAutoConsumeRepairDrop(contenderId, contender, d);
                }
                return false;
            }

            return false;
        }

        public bool TryInteractNearestDrop(int contenderId) =>
            TryInteractModuleDrop(contenderId, explicitDropId: null);

        public bool TryInteractModuleDrop(int contenderId, int? explicitDropId = null)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.IsGroundedActive)
            {
                return false;
            }

            float maxDistSq = PickupRadius * PickupRadius;
            if (explicitDropId is { } targetId && targetId > 0)
            {
                for (int i = 0; i < GroundDrops.Count; i++)
                {
                    var d = GroundDrops[i];
                    if (d.Id != targetId || d.PickedUp || d.Module is null)
                    {
                        continue;
                    }
                    float dx = d.X - contender.X;
                    float dz = d.Z - contender.Z;
                    if (dx * dx + dz * dz <= maxDistSq)
                    {
                        return ExecuteModuleDropPickup(contenderId, contender, d);
                    }
                    break;
                }
            }

            GroundDrop? best = null;
            int bestPriority = -1;
            float bestDistSq = maxDistSq;
            for (int i = 0; i < GroundDrops.Count; i++)
            {
                var d = GroundDrops[i];
                if (d.PickedUp || d.Module is null)
                {
                    continue;
                }
                float dx = d.X - contender.X;
                float dz = d.Z - contender.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 > maxDistSq)
                {
                    continue;
                }

                int priority = d.Module.IsImperial
                    ? 3
                    : (contender.Grid.FindFirstEmptyCompatibleHardpoint(d.Module) is not null || d.Module.Procedural is not null ? 2 : 1);
                if (priority > bestPriority || (priority == bestPriority && d2 < bestDistSq))
                {
                    bestPriority = priority;
                    bestDistSq = d2;
                    best = d;
                }
            }

            return best is not null && ExecuteModuleDropPickup(contenderId, contender, best);
        }

        public bool TryStoreOrAutoConsumeRepairDrop(int contenderId, ContenderState contender, GroundDrop drop)
        {
            if (drop.PickedUp || drop.RepairKind == FieldRepairKind.None || !contender.IsGroundedActive)
            {
                return false;
            }

            if (drop.RepairKind == FieldRepairKind.InstantCoreKit)
            {
                if (contender.StoredNanokits < MaxStoredNanokits)
                {
                    contender.StoredNanokits++;
                    drop.PickedUp = true;
                    contender.RepairPickups++;
                    if (drop.IsContested) contender.ContestedPickups++;
                    DropPickedUp?.Invoke(drop.Id, contenderId);
                    return true;
                }
                if (!CanConsumeFieldRepair(contender.Grid))
                {
                    return false;
                }
                return ExecuteRepairDropPickup(contenderId, contender, drop);
            }

            if (drop.RepairKind == FieldRepairKind.SlowPatch)
            {
                if (contender.StoredRepairPatches < MaxStoredRepairPatches)
                {
                    contender.StoredRepairPatches++;
                    drop.PickedUp = true;
                    contender.RepairPickups++;
                    if (drop.IsContested) contender.ContestedPickups++;
                    DropPickedUp?.Invoke(drop.Id, contenderId);
                    return true;
                }
                if (!CanConsumeFieldRepair(contender.Grid) || contender.ActiveHoTRemainingSec > 0f)
                {
                    return false;
                }
                return ExecuteRepairDropPickup(contenderId, contender, drop);
            }

            return false;
        }

        public void StepDriveOverRepairs()
        {
            const float radiusSq = DriveOverRepairRadius * DriveOverRepairRadius;
            for (int cIdx = 0; cIdx < Contenders.Count; cIdx++)
            {
                var c = Contenders[cIdx];
                if (!c.IsGroundedActive)
                {
                    continue;
                }

                for (int dIdx = 0; dIdx < GroundDrops.Count; dIdx++)
                {
                    var d = GroundDrops[dIdx];
                    if (d.PickedUp || d.RepairKind == FieldRepairKind.None)
                    {
                        continue;
                    }
                    float dx = d.X - c.X;
                    float dz = d.Z - c.Z;
                    if (dx * dx + dz * dz <= radiusSq)
                    {
                        TryStoreOrAutoConsumeRepairDrop(c.Id, c, d);
                    }
                }
            }
        }

        public static float GetHoTDurationSec(FieldRepairKind kind) => kind switch
        {
            FieldRepairKind.InstantCoreKit => InstantCoreKitDurationSec,
            FieldRepairKind.SlowPatch => SlowPatchDurationSec,
            _ => 0f
        };

        public static float GetHoTCoreRatePerSec(FieldRepairKind kind) => kind switch
        {
            FieldRepairKind.InstantCoreKit => InstantCoreKitCoreFraction / InstantCoreKitDurationSec,
            FieldRepairKind.SlowPatch => SlowPatchCoreFraction / SlowPatchDurationSec,
            _ => 0f
        };

        public static float GetHoTArmorRatePerSec(FieldRepairKind kind) => kind switch
        {
            FieldRepairKind.InstantCoreKit => InstantCoreKitArmorFraction / InstantCoreKitDurationSec,
            FieldRepairKind.SlowPatch => SlowPatchArmorFraction / SlowPatchDurationSec,
            _ => 0f
        };

        public static string? GetRepairAttemptFailureReason(
            ContenderState c,
            FieldRepairKind kind,
            float throttleCmd,
            float verticalThrottleCmd)
        {
            if (kind == FieldRepairKind.None || !c.IsGroundedActive)
            {
                return null;
            }
            if (c.RepairChannelKind != FieldRepairKind.None)
            {
                return "REPAIRING";
            }

            if (kind == FieldRepairKind.SlowPatch)
            {
                if (c.StoredRepairPatches == 0)
                {
                    return "NO REPAIR PATCH";
                }
                if (!CanConsumeFieldRepair(c.Grid))
                {
                    return "FULL HP";
                }
                if (c.ActiveHoTKind == FieldRepairKind.InstantCoreKit && c.ActiveHoTRemainingSec > 0f)
                {
                    return "NANOKIT ACTIVE";
                }
                return null;
            }

            if (kind == FieldRepairKind.InstantCoreKit)
            {
                if (c.StoredNanokits == 0)
                {
                    return "NO REPAIR KIT";
                }
                if (!CanConsumeFieldRepair(c.Grid))
                {
                    return "FULL HP";
                }
                float horizSpeedSq = c.VelX * c.VelX + c.VelZ * c.VelZ;
                if (MathF.Abs(throttleCmd) > 0.1f ||
                    MathF.Abs(verticalThrottleCmd) > 0.1f ||
                    horizSpeedSq > RepairChannelMaxHorizSpeedMps * RepairChannelMaxHorizSpeedMps)
                {
                    return "BRAKE TO REPAIR";
                }
                return null;
            }

            return null;
        }

        public bool TryStartStoredRepairChannel(int contenderId, FieldRepairKind kind)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count || kind == FieldRepairKind.None)
            {
                return false;
            }

            var c = Contenders[contenderId];
            if (!c.IsGroundedActive || GetRepairAttemptFailureReason(c, kind, c.ThrottleCmd, c.VerticalThrottleCmd) is not null)
            {
                return false;
            }

            c.RepairChannelKind = kind;
            c.RepairChannelElapsedSec = 0f;
            c.RepairChannelStartX = c.X;
            c.RepairChannelStartZ = c.Z;
            return true;
        }

        public void StepRepairChannels(float dt)
        {
            if (dt <= 0f)
            {
                return;
            }

            const float maxDriftSq = RepairChannelMaxDriftM * RepairChannelMaxDriftM;
            const float maxSpeedSq = RepairChannelMaxHorizSpeedMps * RepairChannelMaxHorizSpeedMps;

            for (int i = 0; i < Contenders.Count; i++)
            {
                var c = Contenders[i];
                if (c.RepairChannelKind == FieldRepairKind.None)
                {
                    continue;
                }

                if (!c.IsGroundedActive)
                {
                    c.RepairChannelKind = FieldRepairKind.None;
                    c.RepairChannelElapsedSec = 0f;
                    continue;
                }

                bool isNanokit = c.RepairChannelKind == FieldRepairKind.InstantCoreKit;
                bool hasCharge = isNanokit ? c.StoredNanokits > 0 : c.StoredRepairPatches > 0;
                if (!hasCharge)
                {
                    c.RepairChannelKind = FieldRepairKind.None;
                    c.RepairChannelElapsedSec = 0f;
                    continue;
                }

                // Nanokit apply requires staying stationary; Patch is mobile-friendly and never cancels on move or damage.
                if (isNanokit)
                {
                    float dx = c.X - c.RepairChannelStartX;
                    float dz = c.Z - c.RepairChannelStartZ;
                    float horizSpeedSq = c.VelX * c.VelX + c.VelZ * c.VelZ;
                    if (dx * dx + dz * dz > maxDriftSq ||
                        horizSpeedSq > maxSpeedSq ||
                        MathF.Abs(c.ThrottleCmd) > 0.1f ||
                        MathF.Abs(c.VerticalThrottleCmd) > 0.1f)
                    {
                        c.RepairChannelKind = FieldRepairKind.None;
                        c.RepairChannelElapsedSec = 0f;
                        continue;
                    }
                }

                c.RepairChannelElapsedSec += dt;
                float duration = GetRepairChannelDurationSec(c.RepairChannelKind);
                if (c.RepairChannelElapsedSec >= duration - 1e-4f)
                {
                    FieldRepairKind completedKind = c.RepairChannelKind;
                    c.RepairChannelKind = FieldRepairKind.None;
                    c.RepairChannelElapsedSec = 0f;
                    if (completedKind == FieldRepairKind.InstantCoreKit && c.StoredNanokits > 0)
                    {
                        c.StoredNanokits--;
                        ApplyFieldRepair(c, FieldRepairKind.InstantCoreKit);
                    }
                    else if (completedKind == FieldRepairKind.SlowPatch && c.StoredRepairPatches > 0)
                    {
                        if (!(c.ActiveHoTKind == FieldRepairKind.InstantCoreKit && c.ActiveHoTRemainingSec > 0f))
                        {
                            c.StoredRepairPatches--;
                            ApplyFieldRepair(c, FieldRepairKind.SlowPatch);
                        }
                    }
                }
            }
        }

        public void StepChassisSwapChannels(float dt)
        {
            for (int i = 0; i < Contenders.Count; i++)
            {
                var c = Contenders[i];
                StepChassisSwapChannel(c.Id, c.HoldChassisSwapCmd, c.PreferredChassisSwapDropId, dt);
            }
        }

        public bool StepChassisSwapChannel(int contenderId, bool holdSwap, int? preferredDropId, float dt)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.IsGroundedActive || !holdSwap || dt <= 0f)
            {
                contender.ChassisSwapChannelDropId = 0;
                contender.ChassisSwapChannelSec = 0f;
                return false;
            }

            float maxDistSq = PickupRadius * PickupRadius;
            GroundDrop? target = null;
            if (preferredDropId is { } prefId && prefId > 0)
            {
                for (int i = 0; i < GroundDrops.Count; i++)
                {
                    var d = GroundDrops[i];
                    if (d.Id != prefId || d.PickedUp || d.Chassis is null)
                    {
                        continue;
                    }
                    float dx = d.X - contender.X;
                    float dz = d.Z - contender.Z;
                    if (dx * dx + dz * dz <= maxDistSq)
                    {
                        target = d;
                    }
                    break;
                }
            }

            if (target is null)
            {
                float bestDistSq = maxDistSq;
                for (int i = 0; i < GroundDrops.Count; i++)
                {
                    var d = GroundDrops[i];
                    if (d.PickedUp || d.Chassis is null)
                    {
                        continue;
                    }
                    float dx = d.X - contender.X;
                    float dz = d.Z - contender.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 <= bestDistSq)
                    {
                        bestDistSq = d2;
                        target = d;
                    }
                }
            }

            if (target is null)
            {
                contender.ChassisSwapChannelDropId = 0;
                contender.ChassisSwapChannelSec = 0f;
                return false;
            }

            if (contender.ChassisSwapChannelDropId != target.Id)
            {
                contender.ChassisSwapChannelDropId = target.Id;
                contender.ChassisSwapChannelSec = dt;
            }
            else
            {
                contender.ChassisSwapChannelSec += dt;
            }

            if (contender.ChassisSwapChannelSec >= ChassisSwapChannelDurationSec - 1e-4f)
            {
                contender.ChassisSwapChannelDropId = 0;
                contender.ChassisSwapChannelSec = 0f;
                return ExecuteChassisDropSwap(contender, target);
            }

            return false;
        }

        public bool TryPickupNearbyModule(int contenderId)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.IsGroundedActive)
            {
                return false;
            }

            GroundDrop? nearest = null;
            float bestDistSq = PickupRadius * PickupRadius;

            for (int i = 0; i < GroundDrops.Count; i++)
            {
                var d = GroundDrops[i];
                if (d.PickedUp || d.Module is null)
                {
                    continue;
                }

                float dx = d.X - contender.X;
                float dz = d.Z - contender.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    nearest = d;
                }
            }

            return nearest is not null && ExecuteModuleDropPickup(contenderId, contender, nearest);
        }

        public bool TrySwapNearbyChassis(int contenderId, int? preferredDropId = null)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.IsGroundedActive)
            {
                return false;
            }

            GroundDrop? chosen = null;
            float bestDistSq = PickupRadius * PickupRadius;

            for (int i = 0; i < GroundDrops.Count; i++)
            {
                var d = GroundDrops[i];
                if (d.PickedUp || d.Chassis is null)
                {
                    continue;
                }
                if (preferredDropId.HasValue && d.Id != preferredDropId.Value)
                {
                    continue;
                }

                float dx = d.X - contender.X;
                float dz = d.Z - contender.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    chosen = d;
                    if (preferredDropId.HasValue)
                    {
                        break;
                    }
                }
            }

            return chosen is not null && ExecuteChassisDropSwap(contender, chosen);
        }

        private bool ExecuteModuleDropPickup(int contenderId, ContenderState contender, GroundDrop drop)
        {
            if (drop.Module is null)
            {
                return false;
            }

            if (!contender.Grid.TryQuickBoltOrCargo(drop.Module, out string? boltedHardpointId, grantNewArmorDelta: !drop.IsSalvagedWreck))
            {
                return false;
            }

            drop.PickedUp = true;
            if (drop.IsContested)
            {
                contender.ContestedPickups++;
            }
            DropPickedUp?.Invoke(drop.Id, contenderId);
            if (boltedHardpointId is not null)
            {
                contender.UpgradesCompleted++;
                Broadcast.EmitQuickBolt(Time, contenderId, drop.Module.Name, boltedHardpointId);
            }
            contender.LoadoutVersion++;
            LoadoutChanged?.Invoke(contender);
            return true;
        }

        private bool ExecuteChassisDropSwap(ContenderState contender, GroundDrop drop)
        {
            if (drop.Chassis is null)
            {
                return false;
            }

            var oldChassis = contender.Grid.Spec;
            float preSwapArmorRatio = contender.Grid.TotalArmorRatio();
            float preSwapCoreRatio = contender.Grid.MaxCoreHp > 0f ? contender.Grid.CoreHp / contender.Grid.MaxCoreHp : 1f;
            var overflow = contender.Grid.SwapChassis(drop.Chassis, drop.ArmorRatio, drop.CoreHpRatio);
            drop.PickedUp = true;
            if (drop.IsContested)
            {
                contender.ContestedPickups++;
            }
            DropPickedUp?.Invoke(drop.Id, contender.Id);

            float discardedArmorRatio = MathF.Min(preSwapArmorRatio, ChassisGrid.SalvagedWreckArmorRatio);
            float discardedCoreRatio = MathF.Min(preSwapCoreRatio, ChassisGrid.SalvagedWreckCoreHpRatio);
            SpawnChassisDrop(
                contender.X - 2.2f,
                contender.Z - 2.2f,
                oldChassis,
                isContested: false,
                isSalvagedWreck: true,
                armorRatio: discardedArmorRatio,
                coreHpRatio: discardedCoreRatio);
            for (int i = 0; i < overflow.Count; i++)
            {
                SpawnModuleDrop(contender.X + 1.5f + i * 0.7f, contender.Z - 1.5f, overflow[i], isContested: false, isSalvagedWreck: true);
            }

            float groundY = Terrain.SampleHeight(contender.X, contender.Z);
            contender.VerticalThrottleCmd = 0f;
            contender.ChainFireGroupMask = 0;
            Array.Clear(contender.ChainFireCursors, 0, contender.ChainFireCursors.Length);
            Array.Clear(contender.ChainFireCooldowns, 0, contender.ChainFireCooldowns.Length);
            if (contender.Grid.Spec.IsVtol)
            {
                contender.TargetHoverAltY = groundY + MatchRules.VtolDefaultHoverAgl;
                contender.Y = contender.TargetHoverAltY + MatchRules.GetRideHeight(contender.Grid.Spec);
            }
            else
            {
                contender.TargetHoverAltY = 0f;
                contender.Y = groundY + MatchRules.GetRideHeight(contender.Grid.Spec) + (contender.Grid.Spec.IsWalker ? 0.02f : 0.15f);
            }
            contender.SnapPreviousPose();
            contender.ResetAimTracker(contender.Yaw);
            if (Catalog.GetChassisUpgradeScore(drop.Chassis) > Catalog.GetChassisUpgradeScore(oldChassis))
            {
                contender.UpgradesCompleted++;
            }
            contender.LoadoutVersion++;
            contender.DamageVersion++;
            Broadcast.EmitChassisSwap(Time, contender.Id, contender.Grid.Spec.Name);
            ChassisSwapped?.Invoke(contender);
            LoadoutChanged?.Invoke(contender);
            return true;
        }

        private bool ExecuteRepairDropPickup(int contenderId, ContenderState contender, GroundDrop drop)
        {
            if (drop.RepairKind == FieldRepairKind.None || !CanConsumeFieldRepair(contender.Grid))
            {
                return false;
            }

            drop.PickedUp = true;
            contender.RepairPickups++;
            if (drop.IsContested)
            {
                contender.ContestedPickups++;
            }
            DropPickedUp?.Invoke(drop.Id, contenderId);
            ApplyFieldRepair(contender, drop.RepairKind);
            return true;
        }

        public void ApplyFieldRepair(ContenderState contender, FieldRepairKind kind)
        {
            if (!contender.IsGroundedActive || kind == FieldRepairKind.None)
            {
                return;
            }

            if (kind == FieldRepairKind.SlowPatch)
            {
                // Cannot downgrade an active Nanokit HoT with a Patch
                if (contender.ActiveHoTKind == FieldRepairKind.InstantCoreKit && contender.ActiveHoTRemainingSec > 0f)
                {
                    return;
                }
                float flushedCore = contender.HoTPendingCoreDelta;
                float flushedArmor = contender.HoTPendingArmorDelta;
                contender.ActiveHoTKind = FieldRepairKind.SlowPatch;
                contender.ActiveHoTRemainingSec = SlowPatchDurationSec;
                contender.ActiveHoTPauseSec = 0f;
                contender.HoTSyncAccumulatorSec = 0f;
                contender.HoTPendingCoreDelta = 0f;
                contender.HoTPendingArmorDelta = 0f;
                contender.DamageVersion++;
                Broadcast.EmitFieldRepair(Time, contender.Id, FieldRepairKind.SlowPatch);
                RepairApplied?.Invoke(contender, FieldRepairKind.SlowPatch, contender.ActiveHoTRemainingSec, flushedCore, flushedArmor);
            }
            else if (kind == FieldRepairKind.InstantCoreKit)
            {
                // Upgrades any active Patch; flush pending telemetry from prior HoT
                float flushedCore = contender.HoTPendingCoreDelta;
                float flushedArmor = contender.HoTPendingArmorDelta;
                contender.Grid.ApplyProportionalRepair(0f, 0f, InstantCoreKitCooldownCelsius);
                contender.ActiveHoTKind = FieldRepairKind.InstantCoreKit;
                contender.ActiveHoTRemainingSec = InstantCoreKitDurationSec;
                contender.ActiveHoTPauseSec = 0f;
                contender.HoTSyncAccumulatorSec = 0f;
                contender.HoTPendingCoreDelta = 0f;
                contender.HoTPendingArmorDelta = 0f;
                contender.DamageVersion++;
                Broadcast.EmitFieldRepair(Time, contender.Id, FieldRepairKind.InstantCoreKit);
                RepairApplied?.Invoke(contender, FieldRepairKind.InstantCoreKit, contender.ActiveHoTRemainingSec, flushedCore, flushedArmor);
            }
        }

        public void StepFieldRepairs(float dt)
        {
            if (dt <= 0f)
            {
                return;
            }

            for (int i = 0; i < Contenders.Count; i++)
            {
                var c = Contenders[i];
                if (!c.IsGroundedActive)
                {
                    if ((c.ActiveHoTRemainingSec > 0f || c.ActiveHoTKind != FieldRepairKind.None) && (!c.Alive || c.WaitingForRespawn))
                    {
                        c.ActiveHoTKind = FieldRepairKind.None;
                        c.ActiveHoTRemainingSec = 0f;
                        c.ActiveHoTPauseSec = 0f;
                        c.HoTSyncAccumulatorSec = 0f;
                        c.HoTPendingCoreDelta = 0f;
                        c.HoTPendingArmorDelta = 0f;
                    }
                    continue;
                }

                if (c.ActiveHoTRemainingSec <= 0f)
                {
                    if (c.ActiveHoTKind != FieldRepairKind.None)
                    {
                        c.ActiveHoTKind = FieldRepairKind.None;
                        c.ActiveHoTPauseSec = 0f;
                    }
                    continue;
                }

                FieldRepairKind hotKind = c.ActiveHoTKind == FieldRepairKind.None
                    ? FieldRepairKind.SlowPatch
                    : c.ActiveHoTKind;
                c.ActiveHoTKind = hotKind;

                // Nanokit HoT pauses on taking damage; Patch HoT keeps ticking under fire.
                if (c.ActiveHoTPauseSec > 0f)
                {
                    c.ActiveHoTPauseSec = MathF.Max(0f, c.ActiveHoTPauseSec - dt);
                    continue;
                }

                float coreRatePerSec = GetHoTCoreRatePerSec(hotKind);
                float armorRatePerSec = GetHoTArmorRatePerSec(hotKind);
                float stepSec = MathF.Min(dt, c.ActiveHoTRemainingSec);
                c.ActiveHoTRemainingSec = MathF.Max(0f, c.ActiveHoTRemainingSec - dt);
                if (c.ActiveHoTRemainingSec <= 1e-4f)
                {
                    c.ActiveHoTRemainingSec = 0f;
                }

                var (coreDelta, armorDelta) = c.Grid.ApplyProportionalRepair(
                    coreRatePerSec * stepSec,
                    armorRatePerSec * stepSec);
                c.HealingDone += coreDelta + armorDelta;
                c.HoTSyncAccumulatorSec += stepSec;
                c.HoTPendingCoreDelta += coreDelta;
                c.HoTPendingArmorDelta += armorDelta;

                bool finished = c.ActiveHoTRemainingSec <= 0f;
                if (c.HoTSyncAccumulatorSec >= 0.50f || finished)
                {
                    float emittedCore = c.HoTPendingCoreDelta;
                    float emittedArmor = c.HoTPendingArmorDelta;
                    c.HoTSyncAccumulatorSec = 0f;
                    c.HoTPendingCoreDelta = 0f;
                    c.HoTPendingArmorDelta = 0f;
                    if (finished)
                    {
                        c.ActiveHoTKind = FieldRepairKind.None;
                        c.ActiveHoTPauseSec = 0f;
                    }
                    c.DamageVersion++;
                    RepairApplied?.Invoke(c, hotKind, c.ActiveHoTRemainingSec, emittedCore, emittedArmor);
                }
            }
        }

        public bool IsNearCoverBox(float x, float z, float pad)
        {
            for (int i = 0; i < ArenaCoverBoxes.Count; i++)
            {
                var b = ArenaCoverBoxes[i];
                if (MathF.Abs(x - b.X) <= b.HalfX + pad && MathF.Abs(z - b.Z) <= b.HalfZ + pad)
                {
                    return true;
                }
            }
            return false;
        }

        private void PlacePerimeterAnchors(Span<(float X, float Z, float Yaw)> anchors, Random rng, float pad)
        {
            int count = anchors.Length;
            if (count <= 0)
            {
                return;
            }

            const float minSepSq = 220f * 220f;
            bool isSion = MapKind == ArenaMapKind.Sion && SionMap is not null;
            float minR = isSion ? 750f : 760f;
            float maxR = isSion ? 960f : 980f;
            float ringSpan = maxR - minR;

            static float MinDistSq(ReadOnlySpan<(float X, float Z, float Yaw)> placed, int placedCount, float x, float z)
            {
                float minSq = float.PositiveInfinity;
                for (int k = 0; k < placedCount; k++)
                {
                    float dx = x - placed[k].X;
                    float dz = z - placed[k].Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < minSq)
                    {
                        minSq = d2;
                    }
                }
                return minSq;
            }

            float baseAngle = (float)(rng.NextDouble() * MathF.Tau);
            Span<int> sectorOrder = stackalloc int[count];
            for (int i = 0; i < count; i++)
            {
                sectorOrder[i] = i;
            }
            for (int i = count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (sectorOrder[i], sectorOrder[j]) = (sectorOrder[j], sectorOrder[i]);
            }

            bool allSatisfied = false;
            for (int retry = 0; retry < 4 && !allSatisfied; retry++)
            {
                allSatisfied = true;
                float innerBiasR = isSion ? (retry == 0 ? 770f : 830f) : (retry == 0 ? 785f : 845f);
                float innerSpan = maxR - innerBiasR;
                float minCenterNy = retry < 2 ? 0.91f : 0.86f;

                for (int i = 0; i < count; i++)
                {
                    float sectorAngle = baseAngle + (sectorOrder[i] / (float)Math.Max(1, count)) * MathF.Tau;
                    float ax = 0f;
                    float az = 0f;
                    float bestX = 0f;
                    float bestZ = 0f;
                    float bestMinDistSq = -1f;
                    bool found = false;

                    for (int attempt = 0; attempt < 64; attempt++)
                    {
                        float angle = attempt < 18
                            ? sectorAngle + (float)(rng.NextDouble() - 0.5) * (attempt < 4 ? 0.08f : 0.22f)
                            : (float)(rng.NextDouble() * MathF.Tau);
                        float baseR = attempt < 32
                            ? (innerBiasR + (float)rng.NextDouble() * innerSpan)
                            : (minR + (float)rng.NextDouble() * ringSpan);
                        float cx = MathF.Cos(angle) * baseR;
                        float cz = MathF.Sin(angle) * baseR;

                        if (isSion)
                        {
                            float candPad = attempt < 32 ? pad + 4.0f : pad;
                            float candMinNy = attempt < 32 ? 0.90f : 0.84f;
                            (cx, cz) = FindClearSionPoint(cx, cz, candPad, minNy: candMinNy, maxSearchRadius: 200f);
                            float crSq = cx * cx + cz * cz;
                            if (attempt < 48 && (crSq < 750f * 750f || crSq > 1110f * 1110f))
                            {
                                continue;
                            }
                        }
                        else
                        {
                            for (int step = 0; step < 8; step++)
                            {
                                var (_, ny, _) = Terrain.SampleNormal(cx, cz);
                                bool flatPatch = ny >= minCenterNy &&
                                    Terrain.SampleNormal(cx + 8f, cz).Ny >= 0.90f &&
                                    Terrain.SampleNormal(cx - 8f, cz).Ny >= 0.90f &&
                                    Terrain.SampleNormal(cx, cz + 8f).Ny >= 0.90f &&
                                    Terrain.SampleNormal(cx, cz - 8f).Ny >= 0.90f;
                                if (flatPatch && !IsNearCoverBox(cx, cz, 8f))
                                {
                                    break;
                                }
                                float r = minR + ((baseR - minR + step * 23f) % ringSpan);
                                cx = MathF.Cos(angle) * r;
                                cz = MathF.Sin(angle) * r;
                            }

                            if (IsNearCoverBox(cx, cz, 4f))
                            {
                                continue;
                            }
                        }

                        float d2 = MinDistSq(anchors, i, cx, cz);
                        if (d2 > bestMinDistSq)
                        {
                            bestMinDistSq = d2;
                            bestX = cx;
                            bestZ = cz;
                        }
                        if (d2 >= minSepSq)
                        {
                            ax = cx;
                            az = cz;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        allSatisfied = false;
                        ax = bestX;
                        az = bestZ;
                        if (!isSion)
                        {
                            anchors[i] = (ax, az, MathF.Atan2(-ax, -az));
                            break;
                        }
                    }

                    anchors[i] = (ax, az, MathF.Atan2(-ax, -az));
                }
            }

            if (!allSatisfied)
            {
                float rStart = isSion ? 960f : 970f;
                float rEnd = isSion ? 750f : 780f;
                float rStep = isSion ? 50f : 25f;

                for (int i = 0; i < count; i++)
                {
                    float sectorAngle = baseAngle + (sectorOrder[i] / (float)Math.Max(1, count)) * MathF.Tau;
                    float chosenX = MathF.Cos(sectorAngle) * rStart;
                    float chosenZ = MathF.Sin(sectorAngle) * rStart;
                    if (isSion)
                    {
                        (chosenX, chosenZ) = FindClearSionPoint(chosenX, chosenZ, pad, minNy: 0.84f, maxSearchRadius: 180f);
                    }
                    bool placed = false;
                    for (float r = rStart; r >= rEnd && !placed; r -= rStep)
                    {
                        for (int da = 0; da < 10 && !placed; da++)
                        {
                            float ang = sectorAngle + da * 0.03f;
                            float cx = MathF.Cos(ang) * r;
                            float cz = MathF.Sin(ang) * r;
                            if (isSion)
                            {
                                (cx, cz) = FindClearSionPoint(cx, cz, pad, minNy: 0.84f, maxSearchRadius: 180f);
                            }
                            else if (IsNearCoverBox(cx, cz, 4f))
                            {
                                continue;
                            }
                            if (MinDistSq(anchors, i, cx, cz) >= minSepSq)
                            {
                                chosenX = cx;
                                chosenZ = cz;
                                placed = true;
                            }
                        }
                    }
                    anchors[i] = (chosenX, chosenZ, MathF.Atan2(-chosenX, -chosenZ));
                }
            }
        }

        private void SpawnContenders()
        {
            var anchorGrid = Catalog.CreateStarterBuggy();
            float anchorPad = MathF.Max(anchorGrid.Spec.HalfWidth, anchorGrid.Spec.HalfLength) + 2.0f;
            Span<(float X, float Z, float Yaw)> anchors = stackalloc (float X, float Z, float Yaw)[ContenderCount];
            PlacePerimeterAnchors(anchors, Rng, anchorPad);

            // Equal-start: all 12 contenders (player + 11 AI) scatter randomly around the safe-zone perimeter with >= 220m separation.
            Span<ContenderProfile> roster = new ContenderProfile[ContenderCount];
            ContenderRoster.AssignMatchRoster(Seed, SquadSize, ReadOnlySpan<string?>.Empty, roster);
            for (int i = 0; i < ContenderCount; i++)
            {
                var (x, z, yaw) = anchors[i];
                string name = i < roster.Length && roster[i] is not null ? roster[i].Callsign : string.Empty;
                var grid = i == 0 ? anchorGrid : Catalog.CreateStarterBuggy();
                var contender = new ContenderState(i, name, isHuman: false, grid, x, z, yaw);
                contender.Y = Terrain.SampleHeight(x, z) + contender.Grid.Spec.HalfHeight + 0.15f;
                contender.AimY = contender.Y;
                contender.SnapPreviousPose();
                contender.ResetAimTracker(yaw);
                Contenders.Add(contender);
            }
        }

        internal static Random CreateLootRng(int seed, long salt)
        {
            unchecked
            {
                ulong h = (ulong)(uint)seed ^ ((ulong)salt * 0x9E3779B97F4A7C15UL);
                h ^= h >> 30;
                h *= 0xBF58476D1CE4E5B9UL;
                h ^= h >> 27;
                h *= 0x94D049BB133111EBUL;
                h ^= h >> 31;
                return new Random((int)(uint)(h ^ (h >> 32)));
            }
        }

        internal static void ShuffleInPlace<T>(IList<T> items, Random rng)
        {
            for (int i = items.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }
        }

        private ModuleSpec[] BuildWave0ModulePool()
        {
            ulong seed = (ulong)(uint)Seed;
            return new[]
            {
                Catalog.Autocannon, Catalog.Flak,
                Catalog.PointDefenseFlak, Catalog.TurboCore,
                Catalog.CopperRad, Catalog.WeldedPlate,
                ProceduralWeaponGenerator.RollForWave(0, seed, 0).Module,
                ProceduralWeaponGenerator.RollForWave(0, seed, 1).Module,
                Catalog.Autocannon, Catalog.Flak,
                Catalog.PointDefenseFlak, Catalog.DieselCore,
                Catalog.CopperRad, Catalog.WeldedPlate,
                ProceduralWeaponGenerator.RollForWave(0, seed, 2).Module,
                ProceduralWeaponGenerator.RollForWave(0, seed, 3).Module,
                Catalog.Mg762, Catalog.Mg762,
                Catalog.DieselCore, Catalog.CopperRad
            };
        }

        private ModuleSpec[] BuildWave0SionModulePool()
        {
            ulong seed = (ulong)(uint)Seed;
            return new[]
            {
                Catalog.Autocannon, Catalog.Flak,
                Catalog.PointDefenseFlak, Catalog.TurboCore,
                Catalog.CopperRad, Catalog.WeldedPlate,
                ProceduralWeaponGenerator.RollForWave(0, seed, 0).Module,
                ProceduralWeaponGenerator.RollForWave(0, seed, 1).Module,
                Catalog.Autocannon, Catalog.Flak,
                Catalog.PointDefenseFlak, Catalog.DieselCore,
                Catalog.CopperRad, Catalog.WeldedPlate,
                ProceduralWeaponGenerator.RollForWave(0, seed, 2).Module,
                ProceduralWeaponGenerator.RollForWave(0, seed, 3).Module,
                Catalog.Mg762, Catalog.Mg762,
                Catalog.DieselCore, Catalog.CopperRad,
                Catalog.Autocannon, Catalog.Flak,
                Catalog.PointDefenseFlak, Catalog.TurboCore,
                Catalog.CopperRad, Catalog.WeldedPlate,
                ProceduralWeaponGenerator.RollForWave(0, seed, 4).Module,
                ProceduralWeaponGenerator.RollForWave(0, seed, 5).Module,
                Catalog.Autocannon, Catalog.Flak,
                Catalog.PointDefenseFlak, Catalog.DieselCore,
                Catalog.CopperRad, Catalog.WeldedPlate,
                ProceduralWeaponGenerator.RollForWave(0, seed, 6).Module,
                ProceduralWeaponGenerator.RollForWave(0, seed, 7).Module
            };
        }

        private List<GearDropTarget> BuildInitialLootTargetsDesert()
        {
            var lootRng = CreateLootRng(Seed, 0x44455352L);
            var chassisPool = (ChassisSpec[])Wave0ChassisPool.Clone();
            ShuffleInPlace(chassisPool, lootRng);

            ModuleSpec[] salvagePool = BuildWave0ModulePool();
            ShuffleInPlace(salvagePool, lootRng);

            var targets = new List<GearDropTarget>(34);
            // 6 Light/Medium early-skirmish chassis (0 Heavy/Assault at t = 0) across ~130..750m
            float chassisPhase = (float)lootRng.NextDouble() * MathF.Tau;
            float chassisStep = MathF.Tau / chassisPool.Length;
            int chassisBandOffset = lootRng.Next(3);
            for (int i = 0; i < chassisPool.Length; i++)
            {
                float angle = chassisPhase + i * chassisStep + ((float)lootRng.NextDouble() - 0.5f) * (chassisStep * 0.65f);
                float r = 195f + ((i + chassisBandOffset) % 3) * 240f + ((float)lootRng.NextDouble() - 0.5f) * 130f;
                var (dx, dz) = FindClearDropPoint(MathF.Cos(angle) * r, MathF.Sin(angle) * r, 3.5f);
                targets.Add(new GearDropTarget(dx, dz, chassisPool[i], null));
            }

            // 20 Tier-0 modules & Scrap-Frontier Mk-I weapons across ~60..920m
            float modulePhase = (float)lootRng.NextDouble() * MathF.Tau;
            float moduleStep = MathF.Tau / salvagePool.Length;
            int moduleBandOffset = lootRng.Next(5);
            for (int i = 0; i < salvagePool.Length; i++)
            {
                float angle = modulePhase + i * moduleStep + ((float)lootRng.NextDouble() - 0.5f) * (moduleStep * 0.85f);
                float r = 125f + ((i + moduleBandOffset) % 5) * 180f + ((float)lootRng.NextDouble() - 0.5f) * 130f;
                var (mx, mz) = FindClearDropPoint(MathF.Cos(angle) * r, MathF.Sin(angle) * r, 2.5f);
                targets.Add(new GearDropTarget(mx, mz, null, salvagePool[i]));
            }

            // 8 Common Field Repair Patches (SlowPatch only — 0 InstantCoreKit at t = 0) across ~95..855m
            const int repairCount = 8;
            float repairPhase = (float)lootRng.NextDouble() * MathF.Tau;
            float repairStep = MathF.Tau / repairCount;
            int repairBandOffset = lootRng.Next(4);
            for (int i = 0; i < repairCount; i++)
            {
                float angle = repairPhase + i * repairStep + ((float)lootRng.NextDouble() - 0.5f) * (repairStep * 0.70f);
                float r = 160f + ((i + repairBandOffset) % 4) * 208f + ((float)lootRng.NextDouble() - 0.5f) * 130f;
                var (rx, rz) = FindClearDropPoint(MathF.Cos(angle) * r, MathF.Sin(angle) * r, 2.5f);
                targets.Add(new GearDropTarget(rx, rz, null, null, FieldRepairKind.SlowPatch));
            }

            return targets;
        }

        private static IReadOnlyList<ArenaBoxSpec> SeatBoxesOnTerrain(IReadOnlyList<ArenaBoxSpec> raw, TerrainField terrain)
        {
            var seated = new ArenaBoxSpec[raw.Count];
            for (int i = 0; i < raw.Count; i++)
            {
                var b = raw[i];
                float minY = terrain.SampleHeight(b.X, b.Z);
                minY = MathF.Min(minY, terrain.SampleHeight(b.X - b.HalfX, b.Z - b.HalfZ));
                minY = MathF.Min(minY, terrain.SampleHeight(b.X + b.HalfX, b.Z - b.HalfZ));
                minY = MathF.Min(minY, terrain.SampleHeight(b.X - b.HalfX, b.Z + b.HalfZ));
                minY = MathF.Min(minY, terrain.SampleHeight(b.X + b.HalfX, b.Z + b.HalfZ));
                seated[i] = b with { Y = minY + b.HalfY };
            }
            return seated;
        }

        private void SeatSpectatorsOnSion()
        {
            for (int i = 0; i < Spectators.Spectators.Count; i++)
            {
                var spec = Spectators.Spectators[i];
                float pad = MathF.Max(spec.Grid.Spec.HalfWidth, spec.Grid.Spec.HalfLength) + 2.0f;
                (float sx, float sz) = FindClearSionPoint(spec.X, spec.Z, pad, minNy: 0.76f, maxSearchRadius: 220f);
                spec.X = sx;
                spec.Z = sz;
                spec.Y = Terrain.SampleHeight(sx, sz) + MatchRules.GetRideHeight(spec.Grid.Spec) + (spec.Grid.Spec.IsWalker ? 0.02f : 0.15f);
                spec.Yaw = MathF.Atan2(-sx, -sz);
                var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, spec.Yaw);
                spec.CurrRotX = q.X;
                spec.CurrRotY = q.Y;
                spec.CurrRotZ = q.Z;
                spec.CurrRotW = q.W;
                spec.SnapPreviousPose();
                spec.ResetAimTracker(spec.Yaw);
            }
        }

        public static (float FwdOffset, float SideOffset, float AltStagger) GetSquadFormationOffset(int rank) => rank switch
        {
            0 => (8f, 0f, 0f),
            1 => (-6f, -16f, 6f),
            2 => (-6f, 16f, 6f),
            3 => (-20f, 0f, 12f),
            _ => (-20f - (rank - 3) * 14f, 0f, 12f + (rank - 3) * 6f)
        };

        private void AssignDefaultSquadIds()
        {
            for (int i = 0; i < Contenders.Count; i++)
            {
                Contenders[i].SquadId = SquadSize > 1 ? (byte)(i / SquadSize) : (byte)i;
            }
        }

        public void ApplySquadFormationTargets()
        {
            _pendingContenderTargets.Clear();
            if (SquadSize <= 1)
            {
                for (int i = 0; i < Contenders.Count; i++)
                {
                    var c = Contenders[i];
                    c.SquadId = (byte)i;
                    _pendingContenderTargets.Add((c.Id, c.X, c.Z, c.Yaw));
                }
                return;
            }

            var squadsById = new Dictionary<byte, List<ContenderState>>();
            for (int i = 0; i < Contenders.Count; i++)
            {
                var c = Contenders[i];
                if (!squadsById.TryGetValue(c.SquadId, out var list))
                {
                    list = new List<ContenderState>(SquadSize);
                    squadsById[c.SquadId] = list;
                }
                list.Add(c);
            }

            byte slot0Squad = Contenders.Count > 0 ? Contenders[0].SquadId : (byte)0;
            var squadGroups = new List<(byte SquadId, List<ContenderState> Members)>(squadsById.Count);
            foreach (var kv in squadsById)
            {
                kv.Value.Sort(static (a, b) =>
                {
                    int humanCmp = (b.IsHuman ? 1 : 0).CompareTo(a.IsHuman ? 1 : 0);
                    return humanCmp != 0 ? humanCmp : a.Id.CompareTo(b.Id);
                });
                squadGroups.Add((kv.Key, kv.Value));
            }
            squadGroups.Sort((a, b) =>
            {
                if (a.SquadId == slot0Squad && b.SquadId != slot0Squad) return -1;
                if (b.SquadId == slot0Squad && a.SquadId != slot0Squad) return 1;
                return a.SquadId.CompareTo(b.SquadId);
            });

            int squadCount = squadGroups.Count;
            Span<(float X, float Z, float Yaw)> anchors = stackalloc (float X, float Z, float Yaw)[squadCount];
            var squadRng = new Random(Seed ^ (SquadSize * 7919));
            var leader0 = squadGroups[0].Members[0];
            float pad0 = MathF.Max(leader0.Grid.Spec.HalfWidth, leader0.Grid.Spec.HalfLength) + 2.0f;
            PlacePerimeterAnchors(anchors, squadRng, pad0);

            Span<(float X, float Z)> placed = stackalloc (float X, float Z)[Contenders.Count];
            int placedCount = 0;

            for (int s = 0; s < squadCount; s++)
            {
                var (ax, az, aYaw) = anchors[s];
                float sinY = MathF.Sin(aYaw);
                float cosY = MathF.Cos(aYaw);
                var members = squadGroups[s].Members;

                for (int k = 0; k < members.Count; k++)
                {
                    var c = members[k];
                    var (fwdOff, sideOff, _) = GetSquadFormationOffset(k);
                    float rawX = ax + sinY * fwdOff - cosY * sideOff;
                    float rawZ = az + cosY * fwdOff + sinY * sideOff;
                    float pad = MathF.Max(c.Grid.Spec.HalfWidth, c.Grid.Spec.HalfLength) + 2.0f;

                    var (tx, tz) = FindClearSquadMemberPoint(rawX, rawZ, pad, placed, placedCount);
                    placed[placedCount++] = (tx, tz);

                    c.X = tx;
                    c.Z = tz;
                    c.Yaw = aYaw;
                    c.Y = Terrain.SampleHeight(tx, tz) + c.Grid.Spec.HalfHeight + 0.15f;
                    c.AimY = c.Y;
                    c.SnapPreviousPose();
                    c.ResetAimTracker(aYaw);
                }
            }

            for (int i = 0; i < Contenders.Count; i++)
            {
                var c = Contenders[i];
                _pendingContenderTargets.Add((c.Id, c.X, c.Z, c.Yaw));
            }
        }

        private (float X, float Z) FindClearSquadMemberPoint(
            float rawX,
            float rawZ,
            float pad,
            ReadOnlySpan<(float X, float Z)> placed,
            int placedCount)
        {
            float maxB = Terrain.MapHalfExtent - 28f;
            float baseX = Math.Clamp(rawX, -maxB, maxB);
            float baseZ = Math.Clamp(rawZ, -maxB, maxB);

            if (IsClearSquadMemberCandidate(baseX, baseZ, pad, maxB, minNy: 0.76f, placed, placedCount))
            {
                return (baseX, baseZ);
            }

            for (int pass = 0; pass < 2; pass++)
            {
                float minNy = pass == 0 ? 0.76f : 0f;
                for (float r = 4f; r <= 120f; r += 4f)
                {
                    for (int a = 0; a < 16; a++)
                    {
                        float ang = (a / 16f) * MathF.Tau;
                        float cx = Math.Clamp(baseX + MathF.Cos(ang) * r, -maxB, maxB);
                        float cz = Math.Clamp(baseZ + MathF.Sin(ang) * r, -maxB, maxB);
                        if (IsClearSquadMemberCandidate(cx, cz, pad, maxB, minNy, placed, placedCount))
                        {
                            return (cx, cz);
                        }
                    }
                }
            }

            return FindClearDropPoint(baseX, baseZ, pad);
        }

        private bool IsClearSquadMemberCandidate(
            float cx,
            float cz,
            float pad,
            float maxB,
            float minNy,
            ReadOnlySpan<(float X, float Z)> placed,
            int placedCount)
        {
            const float minMemberSepSq = 14.5f * 14.5f;
            if (MathF.Abs(cx) > maxB || MathF.Abs(cz) > maxB) return false;
            if (MapKind == ArenaMapKind.Sion && SionMap is not null)
            {
                if (IsSolidBuildingAtXz(cx, cz, pad)) return false;
                if (minNy > 0f && Terrain.SampleNormal(cx, cz).Ny < minNy) return false;
            }
            else if (IsNearCoverBox(cx, cz, pad))
            {
                return false;
            }
            for (int k = 0; k < placedCount; k++)
            {
                float dx = cx - placed[k].X;
                float dz = cz - placed[k].Z;
                if (dx * dx + dz * dz < minMemberSepSq) return false;
            }
            return true;
        }

        private List<GearDropTarget> BuildInitialLootTargetsSion()
        {
            var lootRng = CreateLootRng(Seed, 0x53494F4EL);
            var chassisPool = (ChassisSpec[])Wave0SionChassisPool.Clone();
            ShuffleInPlace(chassisPool, lootRng);

            ModuleSpec[] salvagePool = BuildWave0SionModulePool();
            ShuffleInPlace(salvagePool, lootRng);

            var targets = new List<GearDropTarget>(60);

            static float SampleSectorAngle(Random rng, float phase, int idx, int count)
            {
                float step = MathF.Tau / Math.Max(1, count);
                return phase + idx * step + ((float)rng.NextDouble() - 0.5f) * (step * 0.65f);
            }

            static float SampleBandRadius(Random rng, float minR, float maxR, int idx, int bandCount)
            {
                float span = maxR - minR;
                float subMin = minR + (idx % Math.Max(1, bandCount)) * (span / Math.Max(1, bandCount));
                float subSpan = span / Math.Max(1, bandCount);
                return subMin + (float)rng.NextDouble() * subSpan;
            }

            // 10 Light/Medium chassis (2 mid-ring [115, 185]m, 4 mid-outer [240, 600]m, 4 perimeter [640, 940]m)
            float midChassisPhase = (float)lootRng.NextDouble() * MathF.Tau;
            float midOuterChassisPhase = (float)lootRng.NextDouble() * MathF.Tau;
            float perimChassisPhase = (float)lootRng.NextDouble() * MathF.Tau;
            for (int i = 0; i < chassisPool.Length; i++)
            {
                var spec = chassisPool[i];
                float pad = MathF.Max(spec.HalfWidth, spec.HalfLength) + 3.5f;
                float angle;
                float r;
                if (i < 2)
                {
                    angle = SampleSectorAngle(lootRng, midChassisPhase, i, 2);
                    r = SampleBandRadius(lootRng, 122f, 178f, i, 2);
                }
                else if (i < 6)
                {
                    int idx = i - 2;
                    angle = SampleSectorAngle(lootRng, midOuterChassisPhase, idx, 4);
                    r = SampleBandRadius(lootRng, 240f, 600f, idx, 2);
                }
                else
                {
                    int idx = i - 6;
                    angle = SampleSectorAngle(lootRng, perimChassisPhase, idx, 4);
                    r = SampleBandRadius(lootRng, 640f, 940f, idx, 2);
                }
                float candX = MathF.Cos(angle) * r;
                float candZ = MathF.Sin(angle) * r;
                (float dx, float dz) = FindClearSionPoint(candX, candZ, pad, minNy: 0.84f, maxSearchRadius: 240f);
                targets.Add(new GearDropTarget(dx, dz, spec, null));
            }

            // 36 Tier-0 modules (6 mid-ring [115, 185]m, 12 mid-outer [240, 600]m, 18 perimeter [640, 940]m)
            float midModPhase = (float)lootRng.NextDouble() * MathF.Tau;
            float midOuterModPhase = (float)lootRng.NextDouble() * MathF.Tau;
            float perimModPhase = (float)lootRng.NextDouble() * MathF.Tau;
            for (int i = 0; i < salvagePool.Length; i++)
            {
                float angle;
                float r;
                if (i < 6)
                {
                    angle = SampleSectorAngle(lootRng, midModPhase, i, 6);
                    r = SampleBandRadius(lootRng, 118f, 182f, i, 2);
                }
                else if (i < 18)
                {
                    int idx = i - 6;
                    angle = SampleSectorAngle(lootRng, midOuterModPhase, idx, 12);
                    r = SampleBandRadius(lootRng, 240f, 600f, idx, 3);
                }
                else
                {
                    int idx = i - 18;
                    angle = SampleSectorAngle(lootRng, perimModPhase, idx, 18);
                    r = SampleBandRadius(lootRng, 640f, 940f, idx, 3);
                }
                float candX = MathF.Cos(angle) * r;
                float candZ = MathF.Sin(angle) * r;
                (float mx, float mz) = FindClearSionPoint(candX, candZ, pad: 2.5f, minNy: 0.84f, maxSearchRadius: 220f);
                targets.Add(new GearDropTarget(mx, mz, null, salvagePool[i]));
            }

            // 14 Common Field Repair Patches (2 mid-ring [115, 185]m, 6 mid-outer [240, 600]m, 6 perimeter [640, 940]m)
            const int repairCount = 14;
            float midRepairPhase = (float)lootRng.NextDouble() * MathF.Tau;
            float midOuterRepairPhase = (float)lootRng.NextDouble() * MathF.Tau;
            float perimRepairPhase = (float)lootRng.NextDouble() * MathF.Tau;
            for (int i = 0; i < repairCount; i++)
            {
                float angle;
                float r;
                if (i < 2)
                {
                    angle = SampleSectorAngle(lootRng, midRepairPhase, i, 2);
                    r = SampleBandRadius(lootRng, 122f, 178f, i, 2);
                }
                else if (i < 8)
                {
                    int idx = i - 2;
                    angle = SampleSectorAngle(lootRng, midOuterRepairPhase, idx, 6);
                    r = SampleBandRadius(lootRng, 240f, 600f, idx, 3);
                }
                else
                {
                    int idx = i - 8;
                    angle = SampleSectorAngle(lootRng, perimRepairPhase, idx, 6);
                    r = SampleBandRadius(lootRng, 640f, 940f, idx, 3);
                }
                float candX = MathF.Cos(angle) * r;
                float candZ = MathF.Sin(angle) * r;
                (float rx, float rz) = FindClearSionPoint(candX, candZ, pad: 2.5f, minNy: 0.84f, maxSearchRadius: 220f);
                targets.Add(new GearDropTarget(rx, rz, null, null, FieldRepairKind.SlowPatch));
            }

            return targets;
        }

        public DropSurfaceSample DefaultDropSurfaceQuery(float x, float z, float footRadius, float referenceMaxY)
        {
            float terrainY = Terrain.SampleHeight(x, z);
            var (nx, ny, nz) = Terrain.SampleNormal(x, z);
            Vector3 normal = new(nx, ny, nz);
            if (normal.LengthSquared() < 1e-4f) normal = Vector3.UnitY;
            else normal = Vector3.Normalize(normal);

            if (SionMap is not null)
            {
                CgaBuildingMeta activeCenterBldg = default;
                float activeRoofY = float.NegativeInfinity;
                bool isOverpassDeck = false;
                bool centerOverBuilding = SionCity is not null
                    ? SionCity.TryGetActiveRoofAt(x, z, 0f, out activeCenterBldg, out activeRoofY, out isOverpassDeck)
                    : SionMap.TryGetBuildingAt(x, z, 0f, out _);
                bool lateralWallOverlap = centerOverBuilding || IsSolidBuildingAtXz(x, z, footRadius);

                float refRoofY = float.NegativeInfinity;
                bool isSingleHouse = false;
                float bHalfX = 0f;
                float bHalfZ = 0f;
                if (SionCity is not null && centerOverBuilding)
                {
                    refRoofY = activeRoofY;
                    isSingleHouse = activeCenterBldg.MicroZone != CgaMicroZone.Fortress &&
                                    activeCenterBldg.ArchStyle == CgaArchStyle.Residential;
                    bHalfX = 0.5f * (activeCenterBldg.BoundsMax.X - activeCenterBldg.BoundsMin.X);
                    bHalfZ = 0.5f * (activeCenterBldg.BoundsMax.Z - activeCenterBldg.BoundsMin.Z);
                }
                else if (SionCity is null && SionMap.TryGetBuildingAt(x, z, 0f, out var centerBldg))
                {
                    refRoofY = centerBldg.RoofY;
                    isSingleHouse = centerBldg.Class == "Gebaeude Einzelhaus";
                    bHalfX = centerBldg.HalfX;
                    bHalfZ = centerBldg.HalfZ;
                }

                if (!centerOverBuilding && lateralWallOverlap)
                {
                    if (SionCity is not null && SionCity.TryGetActiveRoofAt(x, z, footRadius, out var nearBldg, out float nearRoofY))
                    {
                        refRoofY = SionCity.GetCollapsedMask(nearBldg.BuildingId) == 0UL
                            ? MathF.Max(nearRoofY, nearBldg.RoofY)
                            : nearRoofY;
                    }
                    else if (SionMap.TryGetBuildingAt(x, z, footRadius, out var nearFb))
                    {
                        refRoofY = nearFb.RoofY;
                    }
                }

                float buildingTopY = lateralWallOverlap && float.IsFinite(refRoofY)
                    ? MathF.Max(terrainY, refRoofY)
                    : float.NegativeInfinity;

                if (centerOverBuilding && refRoofY > terrainY + 0.25f && refRoofY <= referenceMaxY)
                {
                    bool flat = isOverpassDeck ||
                        (isSingleHouse && bHalfX >= footRadius + 2.2f && bHalfZ >= footRadius + 2.2f);
                    return new DropSurfaceSample(
                        refRoofY,
                        Vector3.UnitY,
                        IsBuildingRoof: true,
                        IsFlatRoofValid: flat,
                        IsInsideBuildingFootprint: true,
                        IsInsideSolidBuilding: refRoofY > referenceMaxY - 0.5f,
                        BuildingTopY: buildingTopY);
                }

                bool isInsideSolid = centerOverBuilding
                    && refRoofY > terrainY + 0.25f
                    && refRoofY > referenceMaxY - 0.5f;

                return new DropSurfaceSample(
                    terrainY,
                    normal,
                    IsBuildingRoof: false,
                    IsFlatRoofValid: false,
                    IsInsideBuildingFootprint: lateralWallOverlap,
                    IsInsideSolidBuilding: isInsideSolid,
                    BuildingTopY: buildingTopY);
            }

            if (ArenaCoverBoxes.Count > 0)
            {
                for (int i = 0; i < ArenaCoverBoxes.Count; i++)
                {
                    var box = ArenaCoverBoxes[i];
                    if (MathF.Abs(x - box.X) <= box.HalfX + footRadius &&
                        MathF.Abs(z - box.Z) <= box.HalfZ + footRadius)
                    {
                        float topY = box.Y + box.HalfY;
                        if (topY <= referenceMaxY)
                        {
                            return new DropSurfaceSample(
                                MathF.Max(terrainY, topY),
                                Vector3.UnitY,
                                IsBuildingRoof: false,
                                IsFlatRoofValid: false,
                                IsInsideBuildingFootprint: true,
                                BuildingTopY: MathF.Max(terrainY, topY));
                        }
                    }
                }
            }

            return new DropSurfaceSample(
                terrainY,
                normal,
                IsBuildingRoof: false,
                IsFlatRoofValid: false,
                IsInsideBuildingFootprint: false);
        }

        public (float X, float Z) FindClearDropPoint(float targetX, float targetZ, float pad)
        {
            if (MapKind == ArenaMapKind.Sion && SionMap is not null)
            {
                return FindClearSionPoint(targetX, targetZ, pad, minNy: 0.72f, maxSearchRadius: 260f);
            }

            float maxB = Terrain.MapHalfExtent - 28f;
            float bx = Math.Clamp(targetX, -maxB, maxB);
            float bz = Math.Clamp(targetZ, -maxB, maxB);
            if (!IsNearCoverBox(bx, bz, pad))
            {
                return (bx, bz);
            }
            for (float r = 6f; r <= 60f; r += 6f)
            {
                for (int a = 0; a < 12; a++)
                {
                    float ang = (a / 12f) * MathF.Tau;
                    float cx = Math.Clamp(bx + MathF.Cos(ang) * r, -maxB, maxB);
                    float cz = Math.Clamp(bz + MathF.Sin(ang) * r, -maxB, maxB);
                    if (!IsNearCoverBox(cx, cz, pad))
                    {
                        return (cx, cz);
                    }
                }
            }
            return (bx, bz);
        }

        private (float X, float Z) FindClearSionPoint(
            float targetX,
            float targetZ,
            float pad,
            float minNy,
            float maxSearchRadius = 240f,
            bool avoidContenders = false,
            bool requireGiantComponent = true)
        {
            float maxB = Terrain.MapHalfExtent - 28f;
            float baseX = Math.Clamp(targetX, -maxB, maxB);
            float baseZ = Math.Clamp(targetZ, -maxB, maxB);

            bool IsSunkenPit(float cx, float cz)
            {
                float centerH = Terrain.SampleHeight(cx, cz);
                const float riseThreshold = 1.5f;
                const float diag = 0.70710678f;
                ReadOnlySpan<(float Dx, float Dz)> dirs = stackalloc (float, float)[]
                {
                    (1f, 0f), (diag, diag), (0f, 1f), (-diag, diag),
                    (-1f, 0f), (-diag, -diag), (0f, -1f), (diag, -diag)
                };

                for (int ri = 0; ri < 2; ri++)
                {
                    float radius = ri == 0 ? 6f : 12f;
                    int higherCount = 0;
                    for (int d = 0; d < 8; d++)
                    {
                        float sx = Math.Clamp(cx + dirs[d].Dx * radius, -maxB, maxB);
                        float sz = Math.Clamp(cz + dirs[d].Dz * radius, -maxB, maxB);
                        if (Terrain.SampleHeight(sx, sz) - centerH >= riseThreshold)
                        {
                            higherCount++;
                        }
                    }
                    if (higherCount >= 6)
                    {
                        return true;
                    }
                }
                return false;
            }

            bool IsValid(float cx, float cz)
            {
                if (MathF.Abs(cx) > maxB || MathF.Abs(cz) > maxB)
                {
                    return false;
                }
                if (!Core.Navigation.GroundTraversal.IsOpen(this, cx, cz))
                {
                    return false;
                }
                if (requireGiantComponent && Nav is not null && !Nav.IsInGiantComponent(Nav.WorldToCellIndex(cx, cz), MobilityKind.Wheeled))
                {
                    return false;
                }
                if (IsSolidBuildingAtXz(cx, cz, pad))
                {
                    return false;
                }
                if (SionMap is not null && SionMap.IsWaterAt(cx, cz, padMeters: pad))
                {
                    if (SionMap.Ground.PopulatedTileCount > 0)
                    {
                        if (!(SionMap.Ground.TrySampleGroundLowest(cx, cz, out float bedY, out _, minNormalY: 0.25f) &&
                              SionMap.Ground.TrySampleGroundHighest(cx, cz, out float topY, out _, minNormalY: 0.25f) &&
                              topY > bedY + 0.25f))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        float streetY = SionMap.Streets.SampleStreetMaxY(cx, cz);
                        if (!(float.IsFinite(streetY) && streetY > Terrain.SampleHeight(cx, cz) + 0.25f))
                        {
                            return false;
                        }
                    }
                }
                if (minNy > 0f && Terrain.SampleNormal(cx, cz).Ny < minNy)
                {
                    return false;
                }
                if (IsSunkenPit(cx, cz))
                {
                    return false;
                }
                if (avoidContenders)
                {
                    for (int k = 0; k < Contenders.Count; k++)
                    {
                        float dx = cx - Contenders[k].X;
                        float dz = cz - Contenders[k].Z;
                        if (dx * dx + dz * dz < 22f * 22f)
                        {
                            return false;
                        }
                    }
                }
                return true;
            }

            if (IsValid(baseX, baseZ))
            {
                return (baseX, baseZ);
            }

            for (float r = 8f; r <= maxSearchRadius; r += 8f)
            {
                for (int a = 0; a < 16; a++)
                {
                    float ang = (a / 16f) * MathF.Tau;
                    float cx = Math.Clamp(baseX + MathF.Cos(ang) * r, -maxB, maxB);
                    float cz = Math.Clamp(baseZ + MathF.Sin(ang) * r, -maxB, maxB);
                    if (IsValid(cx, cz))
                    {
                        return (cx, cz);
                    }
                }
            }

            // Fallback without minNy slope filter if tightly boxed in (keep giant-component filter first)
            if (minNy > 0f)
            {
                return FindClearSionPoint(
                    baseX,
                    baseZ,
                    pad,
                    minNy: 0f,
                    maxSearchRadius: maxSearchRadius + 160f,
                    avoidContenders: false,
                    requireGiantComponent: requireGiantComponent);
            }

            // Last-resort fallback: relax giant component only if zero giant cells exist in expanded ring
            if (requireGiantComponent)
            {
                return FindClearSionPoint(
                    baseX,
                    baseZ,
                    pad,
                    minNy: 0f,
                    maxSearchRadius: maxSearchRadius,
                    avoidContenders: false,
                    requireGiantComponent: false);
            }

            return (baseX, baseZ);
        }

        private static IReadOnlyList<ArenaBoxSpec> BuildBoundaryBoxes(float halfExtent, float minY, float maxY)
        {
            float wallY = 0.5f * (minY + maxY);
            float wallHalfH = MathF.Max(60f, 0.5f * (maxY - minY));
            const float wallHalfThick = 4f;
            float span = halfExtent + wallHalfThick;
            return new ArenaBoxSpec[]
            {
                new(0f, wallY, halfExtent, span, wallHalfH, wallHalfThick, true),
                new(0f, wallY, -halfExtent, span, wallHalfH, wallHalfThick, true),
                new(halfExtent, wallY, 0f, wallHalfThick, wallHalfH, span, true),
                new(-halfExtent, wallY, 0f, wallHalfThick, wallHalfH, span, true)
            };
        }
    }
}
