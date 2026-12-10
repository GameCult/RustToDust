using System;
using System.Collections.Generic;
using System.Numerics;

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
                    Callsign = $"Contender {i + 1:00}",
                    SquadId = SquadSize > 1 ? (byte)(i / SquadSize) : (byte)i
                };
            }
        }

        public int? HostSlotId { get; set; }
        public int MinHumansToAutoStart { get; set; } = 1;
        public float? CountdownSeconds { get; set; }
        public bool ForceLaunched { get; set; }
        public ArenaMapKind SelectedMap { get; set; }
        public int SelectedSeed { get; set; }
        public byte SquadSize { get; set; } = 3;
        public WeatherMode SelectedWeatherMode { get; set; } = WeatherMode.Clear;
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
        ushort ExplicitTargetStableId = 0)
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

        public static int SpectatorIndexFromId(int spectatorId) =>
            spectatorId >= 1000 ? spectatorId - 1000 : spectatorId;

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
            int idx = SpectatorIndexFromId(spectatorId);
            if (idx < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(spectatorId));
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
            int idx = SpectatorIndexFromId(spectatorId);
            if ((uint)idx < (uint)_spectatorContacts.Length && _spectatorPresent[idx])
            {
                mem = _spectatorContacts[idx];
                return true;
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public bool TryGetSpectatorContactByIndex(int spectatorIndex, out PlayerContactMemory mem)
        {
            if ((uint)spectatorIndex < (uint)_spectatorContacts.Length && _spectatorPresent[spectatorIndex])
            {
                mem = _spectatorContacts[spectatorIndex];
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
            int idx = SpectatorIndexFromId(spectatorId);
            if (idx < 0)
            {
                return;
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
            int idx = SpectatorIndexFromId(spectatorId);
            if ((uint)idx < (uint)_spectatorContacts.Length)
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
            float? armorRatio = null)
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
        public int? AiTargetContenderId { get; set; }
        public int ContenderKills { get; set; }
        public int SpectatorKills { get; set; }
        public float DamageDealt { get; set; }
        public float BroadcastAttention { get; set; }
        public float LastDroneSwatBroadcastTime { get; set; } = -1000f;
        public int DroneSwatsThisMatch { get; set; }
        public int UpgradesCompleted { get; set; }
        public float ActiveHoTRemainingSec { get; set; }
        public float HoTSyncAccumulatorSec { get; set; }
        public float HoTPendingCoreDelta { get; set; }
        public float HoTPendingArmorDelta { get; set; }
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

        public void ResetForRedrop(ChassisGrid grid, float x, float y, float z, float yaw)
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
            float defaultAgl = Math.Clamp(MatchRules.VtolDefaultHoverAgl, MatchRules.VtolMinClearanceAgl, MathF.Max(MatchRules.VtolMinClearanceAgl, grid.Spec.HoverMaxAltitudeM));
            TargetHoverAltY = grid.Spec.IsVtol ? (y - grid.Spec.HalfHeight + defaultAgl) : 0f;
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
            OverheatWarned = false;
            MaxThermalRatio = 0f;
            BroadcastAttention = 0f;
            ActiveHoTRemainingSec = 0f;
            HoTSyncAccumulatorSec = 0f;
            HoTPendingCoreDelta = 0f;
            HoTPendingArmorDelta = 0f;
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
        public const float ArenaHalfExtent = 772f;
        public const float PickupRadius = 7.0f;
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
        public const float SlowPatchDurationSec = 10.0f;
        public const float SlowPatchCoreFraction = 0.30f;
        public const float SlowPatchArmorFraction = 0.40f;
        public const float InstantCoreKitCoreFraction = 0.45f;
        public const float InstantCoreKitArmorFraction = 0.60f;
        public const float InstantCoreKitCooldownCelsius = 25.0f;

        public static readonly ChassisSpec[] Wave0ChassisPool =
        {
            Catalog.Hornet,
            Catalog.Ferret,
            Catalog.Kestrel,
            Catalog.Mule,
            Catalog.Raptor,
            Catalog.Spectre
        };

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
            int cameraDroneCount = CameraDroneSwarm.DefaultDroneCount)
        {
            Seed = seed;
            MapKind = mapKind;
            SquadSize = (byte)Math.Clamp((int)squadSize, 1, 4);
            Weather = WeatherPresets.ForMode(WeatherMode.Clear, mapKind);
            _pendingSkipInitialDrop = skipInitialDrop;
            Rng = new Random(seed);
            Broadcast = new BroadcastFeed();
            OrbitalDrop = new OrbitalDropSystem(this);
            _pendingContenderTargets = new List<(int ContenderId, float X, float Z, float Yaw)>(ContenderCount);

            List<GearDropTarget> lootTargets;
            if (mapKind == ArenaMapKind.Sion)
            {
                SionMap = SionMapLoader.Load();
                if (SionMap.CityCatalog is not null)
                {
                    SionCity = new SionCityDestructionState(SionMap.CityCatalog);
                }
                if (SionMap.Trees.Count > 0)
                {
                    SionTrees = new SionTreeDestructionState(SionMap.Trees);
                }
                Terrain = TerrainField.LoadSharedHeightmap(
                    SionMap.Metadata.SizeMeters,
                    SionMap.Metadata.GridRes,
                    SionMap.Metadata.TileGrid,
                    SionMap.BaseDem,
                    SionMap.BaseDemMinY,
                    SionMap.BaseDemScale,
                    SionMap.Metadata.MinY,
                    SionMap.Metadata.MaxY,
                    (ulong)seed);
                if (SionMap.Tracks.Count > 0)
                {
                    Terrain.InitializeStaticBrushes(SionMap.Tracks.Brushes);
                }
                SionFloodlights = new SionFloodlightDestructionState(
                    SionFloodlightCatalog.CreateSionDefault(Terrain, SionMap.Streets));
                ScarLedger = new ArenaScarLedger(SionMap.AssetFingerprint);
                if (initialScars is not null)
                {
                    ApplyPersistentScars(initialScars);
                }
                Spectators = new SpectatorRing(
                    seed + 101,
                    SpectatorRing.DefaultSpectatorCount,
                    initialRadius: SionInitialSafeRadius,
                    minRadius: SionMinSafeRadius,
                    arenaHalfExtent: Terrain.MapHalfExtent);
                ArenaCoverBoxes = Array.Empty<ArenaBoxSpec>();
                ArenaBoundaryBoxes = BuildBoundaryBoxes(
                    Terrain.MapHalfExtent + 4f,
                    SionMap.Metadata.MinY - 12f,
                    SionMap.Metadata.MaxY + 140f);
                SeatSpectatorsOnSion();
                SpawnContendersSion();
                AssignDefaultSquadIds();
                ApplySquadFormationTargets();
                lootTargets = BuildInitialLootTargetsSion();
            }
            else
            {
                Spectators = new SpectatorRing(seed + 101);
                var rawCover = BuildCoverBoxes();
                Terrain = TerrainField.Generate((ulong)seed, rawCover);
                ScarLedger = new ArenaScarLedger($"desert:{seed}");
                if (initialScars is not null)
                {
                    ApplyPersistentScars(initialScars);
                }
                ArenaCoverBoxes = SeatBoxesOnTerrain(rawCover, Terrain);
                ArenaBoundaryBoxes = BuildBoundaryBoxes(ArenaHalfExtent, -48f, 72f);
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

            if (enableCameraDrones && cameraDroneCount > 0)
            {
                CameraDrones = new CameraDroneSwarm(seed + 777, this, cameraDroneCount);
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
        public List<ContenderState> Contenders { get; } = new();

        public void ApplyPersistentScars(ArenaScarLedgerSnapshot snapshot)
        {
            ScarLedger.LoadFromSnapshot(snapshot);
            ScarLedger.ApplyToTerrain(Terrain);
            SionCity?.ApplyScarEntries(ScarLedger.Buildings.Values);
            SionTrees?.ApplyScarEntries(ScarLedger.Trees.Values);
            SionFloodlights?.ApplyScarEntries(ScarLedger.Floodlights.Values);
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

        public void ApplyTerrainStamp(TerrainStampEvent stamp, bool recordInLedger = true)
        {
            switch ((TerrainStampKind)stamp.Kind)
            {
                case TerrainStampKind.Crater:
                    Terrain.StampCrater(stamp.X, stamp.Z, stamp.Radius, stamp.Depth);
                    break;
                case TerrainStampKind.Scorch:
                    Terrain.StampScorch(stamp.X, stamp.Z, stamp.Radius);
                    break;
                case TerrainStampKind.Track:
                    Terrain.StampTrack(stamp.X, stamp.Z, stamp.Yaw, stamp.Radius, stamp.Length);
                    return;
                case TerrainStampKind.Rubble:
                    Terrain.StampRubble(stamp.X, stamp.Z, stamp.Radius, stamp.Depth, stamp.Yaw);
                    break;
                case TerrainStampKind.RubbleTalus:
                    Terrain.StampRubbleTalus(stamp.X, stamp.Z, stamp.Radius, stamp.Depth, stamp.Yaw);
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
            ScarLedger.Clear();
        }

        public bool IsSolidBuildingAtXz(float x, float z, float padding = 0f) =>
            SionCity is not null
                ? SionCity.IsSolidBuildingAtXz(x, z, padding)
                : (SionMap is not null && SionMap.IsInsideAnyBuildingXz(x, z, padding));
        public SpectatorRing Spectators { get; }
        public CameraDroneSwarm? CameraDrones { get; }
        public List<GroundDrop> GroundDrops { get; } = new();
        public List<TracerEvent> Tracers { get; } = new();
        public List<HitFeedbackEvent> HitEvents { get; } = new();
        public BroadcastFeed Broadcast { get; }
        public OrbitalDropSystem OrbitalDrop { get; }
        public List<DropPodLifecycleEvent> PodEvents { get; } = new();
        public IReadOnlyList<ArenaBoxSpec> ArenaCoverBoxes { get; }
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

        public event Action<ContenderState>? ChassisSwapped;
        public event Action<ContenderState>? LoadoutChanged;
        public event Action<GroundDrop>? DropSpawned;
        public event Action<int, int>? DropPickedUp;
        public event Action<ContenderState, FieldRepairKind, float, float, float>? RepairApplied;
        public event Action<ContenderState>? ContenderPodTouchedDown;
        public event Action<ContenderState>? ContenderRespawned;

        internal void NotifyContenderPodTouchedDown(ContenderState c) => ContenderPodTouchedDown?.Invoke(c);
        internal void NotifyContenderRespawned(ContenderState c) => ContenderRespawned?.Invoke(c);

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
            float? armorRatio = null)
        {
            var drop = new GroundDrop(_nextDropId++, x, z, chassis, null, FieldRepairKind.None, isContested, isSalvagedWreck, armorRatio);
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
                    return ExecuteRepairDropPickup(contenderId, contender, d);
                }
                return false;
            }

            return false;
        }

        public bool TryInteractNearestDrop(int contenderId)
        {
            var nearest = FindNearestInteractableDrop(contenderId);
            if (nearest is null)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (nearest.Module is not null)
            {
                return ExecuteModuleDropPickup(contenderId, contender, nearest);
            }
            if (nearest.Chassis is not null)
            {
                return ExecuteChassisDropSwap(contender, nearest);
            }
            if (nearest.RepairKind != FieldRepairKind.None)
            {
                return ExecuteRepairDropPickup(contenderId, contender, nearest);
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
            var overflow = contender.Grid.SwapChassis(drop.Chassis, drop.ArmorRatio);
            drop.PickedUp = true;
            if (drop.IsContested)
            {
                contender.ContestedPickups++;
            }
            DropPickedUp?.Invoke(drop.Id, contender.Id);

            float discardedArmorRatio = MathF.Min(preSwapArmorRatio, ChassisGrid.SalvagedWreckArmorRatio);
            SpawnChassisDrop(contender.X - 2.2f, contender.Z - 2.2f, oldChassis, isContested: false, isSalvagedWreck: true, armorRatio: discardedArmorRatio);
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
                float defaultAgl = Math.Clamp(MatchRules.VtolDefaultHoverAgl, MatchRules.VtolMinClearanceAgl, MathF.Max(MatchRules.VtolMinClearanceAgl, contender.Grid.Spec.HoverMaxAltitudeM));
                contender.TargetHoverAltY = groundY + defaultAgl;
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
                float flushedCore = contender.HoTPendingCoreDelta;
                float flushedArmor = contender.HoTPendingArmorDelta;
                contender.ActiveHoTRemainingSec = SlowPatchDurationSec;
                contender.HoTSyncAccumulatorSec = 0f;
                contender.HoTPendingCoreDelta = 0f;
                contender.HoTPendingArmorDelta = 0f;
                contender.DamageVersion++;
                Broadcast.EmitFieldRepair(Time, contender.Id, FieldRepairKind.SlowPatch);
                RepairApplied?.Invoke(contender, FieldRepairKind.SlowPatch, contender.ActiveHoTRemainingSec, flushedCore, flushedArmor);
            }
            else if (kind == FieldRepairKind.InstantCoreKit)
            {
                var (coreDelta, armorDelta) = contender.Grid.ApplyProportionalRepair(
                    InstantCoreKitCoreFraction,
                    InstantCoreKitArmorFraction,
                    InstantCoreKitCooldownCelsius);
                contender.HealingDone += coreDelta + armorDelta;
                contender.DamageVersion++;
                Broadcast.EmitFieldRepair(Time, contender.Id, FieldRepairKind.InstantCoreKit);
                RepairApplied?.Invoke(contender, FieldRepairKind.InstantCoreKit, contender.ActiveHoTRemainingSec, coreDelta, armorDelta);
            }
        }

        public void StepFieldRepairs(float dt)
        {
            if (dt <= 0f)
            {
                return;
            }

            const float coreRatePerSec = SlowPatchCoreFraction / SlowPatchDurationSec;
            const float armorRatePerSec = SlowPatchArmorFraction / SlowPatchDurationSec;

            for (int i = 0; i < Contenders.Count; i++)
            {
                var c = Contenders[i];
                if (!c.IsGroundedActive)
                {
                    if (c.ActiveHoTRemainingSec > 0f && (!c.Alive || c.WaitingForRespawn))
                    {
                        c.ActiveHoTRemainingSec = 0f;
                        c.HoTSyncAccumulatorSec = 0f;
                        c.HoTPendingCoreDelta = 0f;
                        c.HoTPendingArmorDelta = 0f;
                    }
                    continue;
                }

                if (c.ActiveHoTRemainingSec <= 0f)
                {
                    continue;
                }

                float stepSec = MathF.Min(dt, c.ActiveHoTRemainingSec);
                c.ActiveHoTRemainingSec = MathF.Max(0f, c.ActiveHoTRemainingSec - dt);

                var (coreDelta, armorDelta) = c.Grid.ApplyProportionalRepair(
                    coreRatePerSec * stepSec,
                    armorRatePerSec * stepSec);
                c.HealingDone += coreDelta + armorDelta;
                c.HoTSyncAccumulatorSec += stepSec;
                c.HoTPendingCoreDelta += coreDelta;
                c.HoTPendingArmorDelta += armorDelta;

                if (c.HoTSyncAccumulatorSec >= 0.50f || c.ActiveHoTRemainingSec <= 0f)
                {
                    float emittedCore = c.HoTPendingCoreDelta;
                    float emittedArmor = c.HoTPendingArmorDelta;
                    c.HoTSyncAccumulatorSec = 0f;
                    c.HoTPendingCoreDelta = 0f;
                    c.HoTPendingArmorDelta = 0f;
                    c.DamageVersion++;
                    RepairApplied?.Invoke(c, FieldRepairKind.SlowPatch, c.ActiveHoTRemainingSec, emittedCore, emittedArmor);
                }
            }
        }

        private float MinDistSqToPlacedContenders(float x, float z)
        {
            float minSq = float.PositiveInfinity;
            for (int k = 0; k < Contenders.Count; k++)
            {
                float dx = x - Contenders[k].X;
                float dz = z - Contenders[k].Z;
                float d2 = dx * dx + dz * dz;
                if (d2 < minSq)
                {
                    minSq = d2;
                }
            }
            return minSq;
        }

        private bool IsSionSpawnOccludedFromPlayer(ContenderState player, float cx, float cz, ChassisSpec spec)
        {
            float cY = Terrain.SampleHeight(cx, cz) + MatchRules.GetRideHeight(spec) + (spec.IsWalker ? 0.02f : 0.15f);
            float pEyeY = MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec);
            float cAimY = MatchRules.GetTargetAimY(cY, spec);
            float dx = cx - player.X;
            float dy = cAimY - pEyeY;
            float dz = cz - player.Z;
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (dist <= 0.25f)
            {
                return false;
            }
            float invD = 1f / dist;
            float nx = dx * invD;
            float ny = dy * invD;
            float nz = dz * invD;
            if (Terrain.Raycast(player.X, pEyeY, player.Z, nx, ny, nz, MathF.Max(0.1f, dist - 0.5f), out _, out _, out _, out _))
            {
                return true;
            }
            return SionMap is not null && SionMap.IntersectsAnyBuildingAabb(player.X, pEyeY, player.Z, nx, ny, nz, dist);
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

        private void SpawnContenders()
        {
            const float minSepSq = 220f * 220f;
            const float minR = 210f;
            const float maxR = 540f;
            const float ringSpan = maxR - minR;

            static float MinDistSqTo(ReadOnlySpan<(float X, float Z)> placed, int count, float x, float z)
            {
                float minSq = float.PositiveInfinity;
                for (int k = 0; k < count; k++)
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

            Span<(float X, float Z)> coords = stackalloc (float X, float Z)[ContenderCount];
            bool allSatisfied = false;

            // Equal-start: all 12 contenders (player + 11 AI) spawn in stock Jackals with >= 220m pairwise separation.
            // Retry up to 4 passes (increasing outer-ring bias) before falling back to deterministic outer dodecagon.
            for (int retry = 0; retry < 4 && !allSatisfied; retry++)
            {
                allSatisfied = true;
                float innerBiasR = retry == 0 ? 350f : 430f;
                float innerSpanR = maxR - innerBiasR;

                for (int i = 0; i < ContenderCount; i++)
                {
                    float x = 0f;
                    float z = 0f;
                    float bestX = 0f;
                    float bestZ = 0f;
                    float bestMinDistSq = -1f;
                    bool found = false;
                    float sectorAngle = (i / (float)ContenderCount) * MathF.Tau;

                    for (int attempt = 0; attempt < 64; attempt++)
                    {
                        float angle = attempt < 12
                            ? sectorAngle + (float)(Rng.NextDouble() - 0.5) * (attempt == 0 ? 0.16f : 0.42f)
                            : (float)(Rng.NextDouble() * MathF.Tau);
                        float baseR = attempt < 32
                            ? (innerBiasR + (float)Rng.NextDouble() * innerSpanR)
                            : (minR + (float)Rng.NextDouble() * ringSpan);
                        float cx = MathF.Cos(angle) * baseR;
                        float cz = MathF.Sin(angle) * baseR;

                        // Nudge radially inside [minR, maxR] if landing on a slope, dune wall, or cover box
                        for (int step = 0; step < 8; step++)
                        {
                            var (_, ny, _) = Terrain.SampleNormal(cx, cz);
                            bool flatPatch = ny >= 0.96f &&
                                Terrain.SampleNormal(cx + 10f, cz).Ny >= 0.93f &&
                                Terrain.SampleNormal(cx - 10f, cz).Ny >= 0.93f &&
                                Terrain.SampleNormal(cx, cz + 10f).Ny >= 0.93f &&
                                Terrain.SampleNormal(cx, cz - 10f).Ny >= 0.93f;
                            if (flatPatch && !IsNearCoverBox(cx, cz, 8f))
                            {
                                break;
                            }
                            float r = minR + ((baseR - minR + step * 37f) % ringSpan);
                            cx = MathF.Cos(angle) * r;
                            cz = MathF.Sin(angle) * r;
                        }

                        if (IsNearCoverBox(cx, cz, 4f))
                        {
                            continue;
                        }

                        float minDistSq = MinDistSqTo(coords, i, cx, cz);
                        if (minDistSq > bestMinDistSq)
                        {
                            bestMinDistSq = minDistSq;
                            bestX = cx;
                            bestZ = cz;
                        }
                        if (minDistSq >= minSepSq)
                        {
                            x = cx;
                            z = cz;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        for (int pass = 0; pass < 2 && !found; pass++)
                        {
                            float minNy = pass == 0 ? 0.88f : 0f;
                            for (float r = maxR; r >= 180f && !found; r -= 12f)
                            {
                                for (int a = 0; a < 96; a++)
                                {
                                    float ang = sectorAngle + (a / 96f) * MathF.Tau;
                                    float cx = MathF.Cos(ang) * r;
                                    float cz = MathF.Sin(ang) * r;
                                    if (minNy > 0f && Terrain.SampleNormal(cx, cz).Ny < minNy)
                                    {
                                        continue;
                                    }
                                    if (IsNearCoverBox(cx, cz, 4f))
                                    {
                                        continue;
                                    }
                                    if (MinDistSqTo(coords, i, cx, cz) >= minSepSq)
                                    {
                                        x = cx;
                                        z = cz;
                                        found = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    if (!found)
                    {
                        allSatisfied = false;
                        x = bestX;
                        z = bestZ;
                        break;
                    }

                    coords[i] = (x, z);
                }
            }

            if (!allSatisfied)
            {
                // Deterministic outer dodecagon fallback: chord at r=500m is 258.8m (> 220m)
                for (int i = 0; i < ContenderCount; i++)
                {
                    float sectorAngle = (i / (float)ContenderCount) * MathF.Tau;
                    float chosenX = MathF.Cos(sectorAngle) * 500f;
                    float chosenZ = MathF.Sin(sectorAngle) * 500f;
                    bool placed = false;
                    for (float r = 510f; r >= 460f && !placed; r -= 10f)
                    {
                        for (int da = 0; da < 5 && !placed; da++)
                        {
                            float ang = sectorAngle + (da - 2) * 0.02f;
                            float cx = MathF.Cos(ang) * r;
                            float cz = MathF.Sin(ang) * r;
                            if (!IsNearCoverBox(cx, cz, 4f) && MinDistSqTo(coords, i, cx, cz) >= minSepSq)
                            {
                                chosenX = cx;
                                chosenZ = cz;
                                placed = true;
                            }
                        }
                    }
                    coords[i] = (chosenX, chosenZ);
                }
            }

            for (int i = 0; i < ContenderCount; i++)
            {
                float x = coords[i].X;
                float z = coords[i].Z;

                float yaw = MathF.Atan2(-x, -z);
                string name = $"Contender {i + 1:00}";
                var grid = Catalog.CreateStarterBuggy();
                var contender = new ContenderState(i, name, isHuman: false, grid, x, z, yaw);
                contender.Y = Terrain.SampleHeight(x, z) + contender.Grid.Spec.HalfHeight + 0.15f;
                contender.AimY = contender.Y;
                contender.SnapPreviousPose();
                contender.ResetAimTracker(yaw);
                Contenders.Add(contender);
            }
        }

        private ModuleSpec[] BuildWave0ModulePool() => new[]
        {
            Catalog.Autocannon, Catalog.Flak,
            Catalog.PointDefenseFlak, Catalog.TurboCore,
            Catalog.CopperRad, Catalog.WeldedPlate,
            ProceduralWeaponGenerator.RollForWave(0, (ulong)Seed, 0).Module,
            ProceduralWeaponGenerator.RollForWave(0, (ulong)Seed, 1).Module,
            Catalog.Autocannon, Catalog.Flak,
            Catalog.PointDefenseFlak, Catalog.DieselCore,
            Catalog.CopperRad, Catalog.WeldedPlate,
            ProceduralWeaponGenerator.RollForWave(0, (ulong)Seed, 2).Module,
            ProceduralWeaponGenerator.RollForWave(0, (ulong)Seed, 3).Module,
            Catalog.Mg762, Catalog.Mg762,
            Catalog.DieselCore, Catalog.CopperRad
        };

        private List<GearDropTarget> BuildInitialLootTargetsDesert()
        {
            var targets = new List<GearDropTarget>(34);
            // 6 Light/Medium early-skirmish chassis (0 Heavy/Assault at t = 0)
            for (int i = 0; i < Wave0ChassisPool.Length; i++)
            {
                float angle = (i / (float)Wave0ChassisPool.Length) * MathF.Tau + 0.35f;
                float r = 115f + (i % 3) * 110f;
                var (dx, dz) = FindClearDropPoint(MathF.Cos(angle) * r, MathF.Sin(angle) * r, 3.5f);
                targets.Add(new GearDropTarget(dx, dz, Wave0ChassisPool[i], null));
            }

            // 20 Tier-0 modules & Scrap-Frontier Mk-I weapons (0 Recoilless, 0 Mk-II+, 0 Imperial)
            ModuleSpec[] salvagePool = BuildWave0ModulePool();
            for (int i = 0; i < salvagePool.Length; i++)
            {
                float angle = (i / (float)salvagePool.Length) * MathF.Tau + 0.19f;
                float r = 75f + (i % 5) * 85f;
                var (mx, mz) = FindClearDropPoint(MathF.Cos(angle) * r, MathF.Sin(angle) * r, 2.5f);
                targets.Add(new GearDropTarget(mx, mz, null, salvagePool[i]));
            }

            // 8 Common Field Repair Patches (SlowPatch only — 0 InstantCoreKit at t = 0)
            const int repairCount = 8;
            for (int i = 0; i < repairCount; i++)
            {
                float angle = (i / (float)repairCount) * MathF.Tau + 0.62f;
                float r = 95f + (i % 4) * 95f;
                var (rx, rz) = FindClearDropPoint(MathF.Cos(angle) * r, MathF.Sin(angle) * r, 2.5f);
                targets.Add(new GearDropTarget(rx, rz, null, null, FieldRepairKind.SlowPatch));
            }

            return targets;
        }

        private static IReadOnlyList<ArenaBoxSpec> BuildCoverBoxes()
        {
            // 36 deterministic ruin walls / cover blocks spaced >= 90m apart across the 1.5km valley
            var boxes = new List<ArenaBoxSpec>(36);

            // Inner plaza ring (4 blocks at r = 68m)
            for (int i = 0; i < 4; i++)
            {
                float a = (i / 4f) * MathF.Tau + 0.35f;
                bool rot = i % 2 == 0;
                boxes.Add(new ArenaBoxSpec(
                    MathF.Cos(a) * 68f, 2.0f, MathF.Sin(a) * 68f,
                    rot ? 5.2f : 1.6f, 2.0f, rot ? 1.6f : 5.2f, false));
            }

            // Inner-mid ruins (8 blocks at r = 175m)
            for (int i = 0; i < 8; i++)
            {
                float a = (i / 8f) * MathF.Tau + 0.15f;
                bool bunker = i % 3 == 0;
                boxes.Add(new ArenaBoxSpec(
                    MathF.Cos(a) * 175f, 2.3f, MathF.Sin(a) * 175f,
                    bunker ? 3.8f : (i % 2 == 0 ? 5.8f : 1.8f),
                    2.3f,
                    bunker ? 3.8f : (i % 2 == 0 ? 1.8f : 5.8f),
                    false));
            }

            // Mid-valley pass ruins (12 blocks at r = 335m)
            for (int i = 0; i < 12; i++)
            {
                float a = (i / 12f) * MathF.Tau + 0.22f;
                bool bunker = i % 2 == 0;
                boxes.Add(new ArenaBoxSpec(
                    MathF.Cos(a) * 335f, 2.4f, MathF.Sin(a) * 335f,
                    bunker ? 4.0f : 6.0f, 2.4f, bunker ? 4.0f : 1.8f, false));
            }

            // Outer rim ruins (12 blocks at r = 515m)
            for (int i = 0; i < 12; i++)
            {
                float a = (i / 12f) * MathF.Tau + 0.08f;
                bool tall = i % 3 == 0;
                boxes.Add(new ArenaBoxSpec(
                    MathF.Cos(a) * 515f, tall ? 2.8f : 2.2f, MathF.Sin(a) * 515f,
                    tall ? 3.6f : 5.6f, tall ? 2.8f : 2.2f, tall ? 3.6f : 1.8f, false));
            }

            return boxes;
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

        private void SpawnContendersSion()
        {
            const float minSepSq = 220f * 220f;
            const float preferOccludedDistSq = 380f * 380f;

            // Slot 0 starts in the open Sion Old Town / Rhone plaza facing Basilique de Valere & Chateau de Tourbillon.
            var anchorGrid = Catalog.CreateStarterBuggy();
            float anchorPad = MathF.Max(anchorGrid.Spec.HalfWidth, anchorGrid.Spec.HalfLength) + 2.0f;
            (float px, float pz) = FindClearSionPoint(-60f, 360f, anchorPad, minNy: 0.84f, maxSearchRadius: 120f);
            float pYaw = MathF.Atan2(150f - px, -260f - pz);
            var anchor = new ContenderState(0, "Contender 01", isHuman: false, anchorGrid, px, pz, pYaw);
            anchor.Y = Terrain.SampleHeight(px, pz) + anchorGrid.Spec.HalfHeight + 0.15f;
            anchor.AimY = anchor.Y;
            anchor.SnapPreviousPose();
            anchor.ResetAimTracker(pYaw);
            Contenders.Add(anchor);

            for (int i = 1; i < ContenderCount; i++)
            {
                var grid = Catalog.CreateStarterBuggy();
                float pad = MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) + 2.0f;

                float x = 0f;
                float z = 0f;
                bool found = false;
                bool hasOpenCloseCandidate = false;
                float openCloseX = 0f;
                float openCloseZ = 0f;
                float bestFallbackX = 0f;
                float bestFallbackZ = 0f;
                float bestFallbackMinDistSq = -1f;

                for (int attempt = 0; attempt < 48; attempt++)
                {
                    float angle = attempt == 0
                        ? ((i - 1) / (float)(ContenderCount - 1)) * MathF.Tau + (float)(Rng.NextDouble() - 0.5) * 0.25f
                        : (float)(Rng.NextDouble() * MathF.Tau);
                    float r = attempt < 24
                        ? (240f + (float)Rng.NextDouble() * 680f)
                        : (440f + (float)Rng.NextDouble() * 480f);
                    float candX = MathF.Cos(angle) * r;
                    float candZ = MathF.Sin(angle) * r;

                    (float cx, float cz) = FindClearSionPoint(candX, candZ, pad, minNy: 0.84f, maxSearchRadius: 280f, avoidContenders: false);
                    float minDistSq = MinDistSqToPlacedContenders(cx, cz);
                    if (minDistSq > bestFallbackMinDistSq)
                    {
                        bestFallbackMinDistSq = minDistSq;
                        bestFallbackX = cx;
                        bestFallbackZ = cz;
                    }
                    if (minDistSq < minSepSq)
                    {
                        continue;
                    }

                    float playerDistSq = (cx - px) * (cx - px) + (cz - pz) * (cz - pz);
                    if (playerDistSq >= preferOccludedDistSq || IsSionSpawnOccludedFromPlayer(anchor, cx, cz, grid.Spec))
                    {
                        x = cx;
                        z = cz;
                        found = true;
                        break;
                    }

                    if (!hasOpenCloseCandidate)
                    {
                        openCloseX = cx;
                        openCloseZ = cz;
                        hasOpenCloseCandidate = true;
                    }
                }

                if (!found)
                {
                    if (hasOpenCloseCandidate)
                    {
                        x = openCloseX;
                        z = openCloseZ;
                        found = true;
                    }
                    else
                    {
                        float[] scanRadii = { 900f, 780f, 640f, 500f };
                        for (int rIdx = 0; rIdx < scanRadii.Length && !found; rIdx++)
                        {
                            float r = scanRadii[rIdx];
                            for (int a = 0; a < 36; a++)
                            {
                                float ang = (a / 36f) * MathF.Tau;
                                (float cx, float cz) = FindClearSionPoint(
                                    MathF.Cos(ang) * r,
                                    MathF.Sin(ang) * r,
                                    pad,
                                    minNy: 0.84f,
                                    maxSearchRadius: 240f,
                                    avoidContenders: false);
                                if (MinDistSqToPlacedContenders(cx, cz) >= minSepSq)
                                {
                                    x = cx;
                                    z = cz;
                                    found = true;
                                    break;
                                }
                            }
                        }
                    }
                }

                if (!found)
                {
                    x = bestFallbackX;
                    z = bestFallbackZ;
                }

                float yaw = MathF.Atan2(-x, -z);
                var contender = new ContenderState(i, $"Contender {i + 1:00}", isHuman: false, grid, x, z, yaw);
                contender.Y = Terrain.SampleHeight(x, z) + grid.Spec.HalfHeight + 0.15f;
                contender.AimY = contender.Y;
                contender.SnapPreviousPose();
                contender.ResetAimTracker(yaw);
                Contenders.Add(contender);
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
            const float minAnchorSepSq = 220f * 220f;

            static float MinAnchorDistSq(ReadOnlySpan<(float X, float Z, float Yaw)> placed, int count, float x, float z)
            {
                float minSq = float.PositiveInfinity;
                for (int k = 0; k < count; k++)
                {
                    float dx = x - placed[k].X;
                    float dz = z - placed[k].Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < minSq) minSq = d2;
                }
                return minSq;
            }

            if (MapKind == ArenaMapKind.Sion && SionMap is not null)
            {
                var leader0 = squadGroups[0].Members[0];
                float pad0 = MathF.Max(leader0.Grid.Spec.HalfWidth, leader0.Grid.Spec.HalfLength) + 2.0f;
                (float px, float pz) = FindClearSionPoint(-60f, 360f, pad0, minNy: 0.84f, maxSearchRadius: 120f);
                float pYaw = MathF.Atan2(150f - px, -260f - pz);
                anchors[0] = (px, pz, pYaw);

                for (int s = 1; s < squadCount; s++)
                {
                    var leader = squadGroups[s].Members[0];
                    float pad = MathF.Max(leader.Grid.Spec.HalfWidth, leader.Grid.Spec.HalfLength) + 2.0f;
                    float ax = 0f, az = 0f;
                    bool found = false;
                    float bestX = 0f, bestZ = 0f, bestMinDistSq = -1f;

                    for (int attempt = 0; attempt < 48; attempt++)
                    {
                        float angle = attempt == 0
                            ? ((s - 1) / (float)Math.Max(1, squadCount - 1)) * MathF.Tau + (float)(squadRng.NextDouble() - 0.5) * 0.25f
                            : (float)(squadRng.NextDouble() * MathF.Tau);
                        float r = attempt < 24
                            ? (260f + (float)squadRng.NextDouble() * 640f)
                            : (440f + (float)squadRng.NextDouble() * 480f);
                        (float cx, float cz) = FindClearSionPoint(
                            MathF.Cos(angle) * r,
                            MathF.Sin(angle) * r,
                            pad,
                            minNy: 0.84f,
                            maxSearchRadius: 280f,
                            avoidContenders: false);
                        float d2 = MinAnchorDistSq(anchors, s, cx, cz);
                        if (d2 > bestMinDistSq)
                        {
                            bestMinDistSq = d2;
                            bestX = cx;
                            bestZ = cz;
                        }
                        if (d2 >= minAnchorSepSq)
                        {
                            ax = cx;
                            az = cz;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        float[] scanRadii = { 900f, 780f, 640f, 500f };
                        for (int rIdx = 0; rIdx < scanRadii.Length && !found; rIdx++)
                        {
                            float r = scanRadii[rIdx];
                            for (int a = 0; a < 36; a++)
                            {
                                float ang = (a / 36f) * MathF.Tau;
                                (float cx, float cz) = FindClearSionPoint(
                                    MathF.Cos(ang) * r,
                                    MathF.Sin(ang) * r,
                                    pad,
                                    minNy: 0.84f,
                                    maxSearchRadius: 240f,
                                    avoidContenders: false);
                                if (MinAnchorDistSq(anchors, s, cx, cz) >= minAnchorSepSq)
                                {
                                    ax = cx;
                                    az = cz;
                                    found = true;
                                    break;
                                }
                            }
                        }
                    }

                    if (!found)
                    {
                        ax = bestX;
                        az = bestZ;
                    }
                    anchors[s] = (ax, az, MathF.Atan2(-ax, -az));
                }
            }
            else
            {
                const float minR = 210f;
                const float maxR = 540f;
                const float ringSpan = maxR - minR;

                for (int s = 0; s < squadCount; s++)
                {
                    float ax = 0f, az = 0f;
                    bool found = false;
                    float bestX = 0f, bestZ = 0f, bestMinDistSq = -1f;
                    float sectorAngle = (s / (float)Math.Max(1, squadCount)) * MathF.Tau;

                    for (int attempt = 0; attempt < 64; attempt++)
                    {
                        float angle = attempt < 12
                            ? sectorAngle + (float)(squadRng.NextDouble() - 0.5) * (attempt == 0 ? 0.16f : 0.42f)
                            : (float)(squadRng.NextDouble() * MathF.Tau);
                        float baseR = attempt < 32
                            ? (350f + (float)squadRng.NextDouble() * (maxR - 350f))
                            : (minR + (float)squadRng.NextDouble() * ringSpan);
                        float cx = MathF.Cos(angle) * baseR;
                        float cz = MathF.Sin(angle) * baseR;

                        for (int step = 0; step < 8; step++)
                        {
                            var (_, ny, _) = Terrain.SampleNormal(cx, cz);
                            if (ny >= 0.94f && !IsNearCoverBox(cx, cz, 8f))
                            {
                                break;
                            }
                            float r = minR + ((baseR - minR + step * 37f) % ringSpan);
                            cx = MathF.Cos(angle) * r;
                            cz = MathF.Sin(angle) * r;
                        }

                        if (IsNearCoverBox(cx, cz, 4f)) continue;

                        float d2 = MinAnchorDistSq(anchors, s, cx, cz);
                        if (d2 > bestMinDistSq)
                        {
                            bestMinDistSq = d2;
                            bestX = cx;
                            bestZ = cz;
                        }
                        if (d2 >= minAnchorSepSq)
                        {
                            ax = cx;
                            az = cz;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        for (float r = maxR; r >= 200f && !found; r -= 20f)
                        {
                            for (int a = 0; a < 48; a++)
                            {
                                float ang = sectorAngle + (a / 48f) * MathF.Tau;
                                float cx = MathF.Cos(ang) * r;
                                float cz = MathF.Sin(ang) * r;
                                if (!IsNearCoverBox(cx, cz, 4f) && MinAnchorDistSq(anchors, s, cx, cz) >= minAnchorSepSq)
                                {
                                    ax = cx;
                                    az = cz;
                                    found = true;
                                    break;
                                }
                            }
                        }
                    }

                    if (!found)
                    {
                        ax = bestX;
                        az = bestZ;
                    }
                    anchors[s] = (ax, az, MathF.Atan2(-ax, -az));
                }
            }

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
            var targets = new List<GearDropTarget>(34);
            var p = Contenders[0];
            float pYaw = p.Yaw;

            // 6 Light/Medium early-skirmish chassis (2 near P0, 2 in 110-190m ring sector, 2 outer)
            for (int i = 0; i < Wave0ChassisPool.Length; i++)
            {
                var spec = Wave0ChassisPool[i];
                float pad = MathF.Max(spec.HalfWidth, spec.HalfLength) + 3.5f;
                float candX;
                float candZ;
                if (i < 2)
                {
                    float localAng = pYaw + (i == 0 ? -0.55f : 0.55f);
                    float localR = 32f + i * 14f;
                    candX = p.X + MathF.Sin(localAng) * localR;
                    candZ = p.Z + MathF.Cos(localAng) * localR;
                }
                else if (i < 4)
                {
                    float angle = ((i - 2) / 2f) * MathF.Tau + 0.45f;
                    float r = 126f + (i - 2) * 38f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }
                else
                {
                    int outerIdx = i - 4;
                    float angle = (outerIdx / 2f) * MathF.Tau + 1.05f;
                    float r = 285f + outerIdx * 155f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }
                (float dx, float dz) = FindClearSionPoint(candX, candZ, pad, minNy: 0.84f, maxSearchRadius: 240f);
                targets.Add(new GearDropTarget(dx, dz, spec, null));
            }

            // 20 Tier-0 modules (2 near P0, 4 in 110-190m ring sector, 14 outer)
            ModuleSpec[] salvagePool = BuildWave0ModulePool();
            for (int i = 0; i < salvagePool.Length; i++)
            {
                float candX;
                float candZ;
                if (i < 2)
                {
                    float ang = pYaw + (i == 0 ? -0.4f : 0.4f);
                    candX = p.X + MathF.Sin(ang) * 24f;
                    candZ = p.Z + MathF.Cos(ang) * 24f;
                }
                else if (i < 6)
                {
                    float angle = ((i - 2) / 4f) * MathF.Tau + 0.25f;
                    float r = 118f + (i - 2) * 20f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }
                else
                {
                    int outerIdx = i - 6;
                    int outerCount = salvagePool.Length - 6;
                    float angle = (outerIdx / (float)Math.Max(1, outerCount)) * MathF.Tau + 0.19f;
                    float r = 260f + (outerIdx % 4) * 185f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }
                (float mx, float mz) = FindClearSionPoint(candX, candZ, pad: 2.5f, minNy: 0.84f, maxSearchRadius: 220f);
                targets.Add(new GearDropTarget(mx, mz, null, salvagePool[i]));
            }

            // 8 Common Field Repair Patches (2 in 110-190m ring sector, 6 outer)
            const int repairCount = 8;
            for (int i = 0; i < repairCount; i++)
            {
                float candX;
                float candZ;
                if (i < 2)
                {
                    float angle = (i / 2f) * MathF.Tau + 1.05f;
                    float r = 132f + i * 38f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }
                else
                {
                    int outerIdx = i - 2;
                    float angle = (outerIdx / (float)(repairCount - 2)) * MathF.Tau + 0.62f;
                    float r = 270f + (outerIdx % 3) * 190f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }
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
            bool avoidContenders = false)
        {
            float maxB = Terrain.MapHalfExtent - 28f;
            float baseX = Math.Clamp(targetX, -maxB, maxB);
            float baseZ = Math.Clamp(targetZ, -maxB, maxB);

            bool IsValid(float cx, float cz)
            {
                if (MathF.Abs(cx) > maxB || MathF.Abs(cz) > maxB)
                {
                    return false;
                }
                if (IsSolidBuildingAtXz(cx, cz, pad))
                {
                    return false;
                }
                if (minNy > 0f && Terrain.SampleNormal(cx, cz).Ny < minNy)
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

            // Fallback without minNy slope filter if tightly boxed in
            if (minNy > 0f)
            {
                return FindClearSionPoint(baseX, baseZ, pad, minNy: 0f, maxSearchRadius: maxSearchRadius + 160f, avoidContenders: false);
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
