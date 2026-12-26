using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Tasks;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Core.Navigation;
using Ymir.Box3D;

namespace RustToDust.Ymir
{
    public readonly record struct ContenderCollisionRecord(
        ulong OtherStableId,
        string Kind,
        float ApproachSpeed,
        float Impulse,
        float PointX,
        float PointY,
        float PointZ,
        float SimTimeSec);

    public sealed class ArenaSession : IDisposable, IOrdnanceTargetSink
    {
        public const float FixedDt = 1f / 60f;
        public const int SubStepCount = 4;
        public const int WorldBodyCapacity = 1024;

        internal const ulong GroundStableId = 1;
        internal const ulong StaticBoxStableIdBase = 10;
        public const ulong StadiumPitchMeshStableId = 901;
        internal const ulong StaticMeshStableIdBase = 100;
        public const ulong ContenderStableIdBase = TargetStableIds.ContenderBase;
        public const ulong SpectatorStableIdBase = TargetStableIds.SpectatorBase;
        public const ulong StadiumFootballStableId = 8_500;

        private readonly Box3DSoaWorld _world;
        private readonly Box3DPhysicsTileSync _tileSync = new();
        private readonly Func<int, bool> _isBuildingTileActivated;
        private readonly Func<int, bool> _isTreeTileActivated;
        private readonly Func<int, bool> _isFloodlightTileActivated;
        private readonly Dictionary<int, Box3DSoaBodyHandle> _contenderBodies = new();
        private readonly Dictionary<int, Box3DSoaBodyHandle> _spectatorBodies = new();
        private readonly Dictionary<int, WalkerState> _contenderWalkers = new();
        private readonly Dictionary<int, WalkerState> _spectatorWalkers = new();
        private readonly HashSet<int> _sleepingSpectatorWalkers = new();
        private readonly Dictionary<ulong, (bool IsContender, int Index)> _entityByStableId = new();
        private readonly float[] _trackDistAccum = new float[MatchState.ContenderCount];
        private readonly PlayerInput[] _humanInputs = new PlayerInput[MatchState.ContenderCount];
        private readonly bool[] _pendingInteract = new bool[MatchState.ContenderCount];
        private readonly ushort[] _pendingExplicitDropId = new ushort[MatchState.ContenderCount];
        private readonly bool[] _pendingUseRepairPatch = new bool[MatchState.ContenderCount];
        private readonly bool[] _pendingUseNanokit = new bool[MatchState.ContenderCount];
        private readonly byte[] _pendingUseRepairSeq = new byte[MatchState.ContenderCount];
        private readonly bool[,] _contenderPvs = new bool[MatchState.ContenderCount, MatchState.ContenderCount];
        private bool[,] _spectatorPvs;
        private readonly bool[,] _directContenderLos = new bool[MatchState.ContenderCount, MatchState.ContenderCount];
        private sealed class BotObservationScratch
        {
            public readonly BotMountedSlot[] Mounted = new BotMountedSlot[16];
            public readonly ModuleSpec[] Cargo = new ModuleSpec[16];
            public readonly BotAllyState[] Allies = new BotAllyState[MatchState.ContenderCount];
            public readonly BotVisibleContender[] Contenders = new BotVisibleContender[MatchState.ContenderCount];
            public BotRadarGhost[] Ghosts = new BotRadarGhost[MatchState.ContenderCount + SpectatorRing.DefaultSpectatorCount + 16];
            public BotVisibleSpectator[] Spectators = new BotVisibleSpectator[SpectatorRing.DefaultSpectatorCount + 16];
            public BotVisibleDrop[] Drops = new BotVisibleDrop[128];
            public readonly BotVisibleOrdnance[] Ordnance = new BotVisibleOrdnance[OrdnanceRuntime.PoolCapacity];
            public BotVisiblePod[] Pods = new BotVisiblePod[64];
            public readonly BotGunfirePing[] Gunfire = new BotGunfirePing[MatchState.MaxGunfireHistory];
        }

        private struct DropLosCacheEntry
        {
            public int DropId;
            public ulong WorldGeoVersion;
            public int PoseEpoch;
            public float EyeX;
            public float EyeY;
            public float EyeZ;
            public bool Visible;
        }

        private readonly IBotBrain?[] _botBrains = new IBotBrain?[MatchState.ContenderCount];
        private readonly bool[] _externalEinheriControlled = new bool[MatchState.ContenderCount];
        private readonly BotSlotTelemetry[] _botTelemetry = new BotSlotTelemetry[MatchState.ContenderCount];
        private readonly ReinforcementRequest[] _reinforcementScratch = new ReinforcementRequest[MatchState.ContenderCount];
        private readonly BotWorldQueryAdapter[] _worldQueries = new BotWorldQueryAdapter[MatchState.ContenderCount];
        private readonly BotObservationScratch[] _botObsScratch = new BotObservationScratch[MatchState.ContenderCount];
        private readonly DropLosCacheEntry[][] _botDropLosCache = new DropLosCacheEntry[MatchState.ContenderCount][];
        private readonly int[] _botPoseEpochs = new int[MatchState.ContenderCount];
        private readonly BotDecision[] _botDecisionsScratch = new BotDecision[MatchState.ContenderCount];
        private readonly bool[] _botHasDecisionScratch = new bool[MatchState.ContenderCount];
        private readonly long[] _botDecisionTimingScratch = new long[MatchState.ContenderCount];
        private readonly Func<SpectatorState, IBotBrain> _spectatorBrainFactory;
        private readonly int _sessionSeed;
        private IBotBrain[] _specBrains;
        private BotWorldQueryAdapter[] _specWorldQueries;
        private BotObservationScratch[] _specObsScratch;
        private BotDecision[] _specCachedDecisions;
        private bool[] _specHasCachedDecision;
        private bool[] _specEvalThisTick;
        private bool[] _specAllowHeavyReplan;
        private bool[] _specWantsHeavyReplan;
        private bool[] _specPendingRingReplan;
        private bool[] _specAiSleeping;
        private SpectatorStance[] _specPrevStance;
        private float[] _specSleepSafeRadius;
        private int[] _specLastEvalTick;
        private long[] _specDecisionCalls;
        private int[] _activeSpecIndices;
        private int _specDecisionTick;
        private int _specReplanCursor;
        private int _specLastTickHeavyReplans;
        private long _specTotalDecisionCalls;
        private readonly bool _enableParallelAi;
        private readonly bool _enableBackgroundCollisionWarm;
        private int _simStepTick;
        private readonly List<ISimEvent> _stepEvents = new();
        private readonly List<BuildingFractureEvent> _buildingFractureScratch = new(16);
        private readonly List<TerrainStampEvent> _buildingRubbleScratch = new(16);
        private readonly List<WallBreachEvent> _wallBreachScratch = new(16);
        private readonly List<TreeStateEvent> _treeEventsScratch = new(16);
        private readonly List<FloodlightStateEvent> _floodlightEventsScratch = new(8);
        private readonly List<CuratedPropStateEvent> _curatedPropEventsScratch = new(16);
        private readonly List<CuratedPropStateEvent> _secondaryPropEventsScratch = new(16);
        private readonly List<Vector3> _explosivePropPopCentersScratch = new(4);
        private bool _inSecondaryPropBlast;
        private readonly List<DroneDestroyedNotice> _droneDestroyedScratch = new(8);
        private readonly List<OrdnanceNetEvent> _ordnanceNetScratch = new(64);
        private readonly List<MountedModule> _mountedFireScratch = new(16);
        private readonly Func<float, float, float, float, float, float, bool> _hasLineOfSightFunc;
        private readonly Func<int, IBotBrain>? _botBrainFactory;
        private long _forwardedPodEventId;
        private bool _detectionMemoriesDirty;
        private float _lastDetectionSensorRange = -1f;
        private Box3DSoaBodyHandle _stadiumFootballBody;
        private bool _hasStadiumFootballBody;
        private int _stadiumFootballSyncTick;
        private Vector3 _lastSentFootballPos;
        private Quaternion _lastSentFootballRot = Quaternion.Identity;
        private bool _lastSentGoalScored;
        private bool _disposed;

        public ArenaSession(
            int seed = 42,
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            bool slot0Human = false,
            bool skipInitialDrop = false,
            bool startInLobby = false,
            byte squadSize = 1,
            ArenaScarLedgerSnapshot? initialScars = null,
            Func<int, IBotBrain>? botBrainFactory = null,
            bool recordStepEvents = true,
            bool enableBackgroundCollisionWarm = true,
            bool enableParallelAi = true,
            Func<SpectatorState, IBotBrain>? spectatorBrainFactory = null,
            bool enableCameraDrones = true,
            int cameraDroneCount = -1,
            bool buildNavigation = true)
        {
            RecordStepEvents = recordStepEvents;
            _enableParallelAi = enableParallelAi;
            _enableBackgroundCollisionWarm = enableBackgroundCollisionWarm;
            _sessionSeed = seed;
            _isBuildingTileActivated = _tileSync.IsBuildingTileActivated;
            _isTreeTileActivated = _tileSync.IsTreeTileActivated;
            _isFloodlightTileActivated = _tileSync.IsFloodlightTileActivated;
            _hasLineOfSightFunc = HasLineOfSight;
            _botBrainFactory = botBrainFactory;
            _spectatorBrainFactory = spectatorBrainFactory ?? (s => LiveBotRoster.CreateBrainForSpectator(seed, s.Tier, s.Id));
            State = new MatchState(seed, mapKind, skipInitialDrop, startInLobby, squadSize, initialScars, enableCameraDrones, cameraDroneCount, buildNavigation: buildNavigation);
            Ordnance = new OrdnanceRuntime(this);
            int initialSpecCount = State.Spectators.Spectators.Count;
            _spectatorPvs = new bool[MatchState.ContenderCount, initialSpecCount];
            _forwardedPodEventId = State.PodEvents.Count > 0 ? State.PodEvents[^1].EventId : 0;

            for (int i = 0; i < MatchState.ContenderCount; i++)
            {
                _botObsScratch[i] = new BotObservationScratch();
                _botDropLosCache[i] = new DropLosCacheEntry[128];
                _botPoseEpochs[i] = 1;
            }

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                _worldQueries[i] = new BotWorldQueryAdapter(this, i, isSpectator: false);
                var brain = botBrainFactory is not null ? botBrainFactory(i) : new BaselineBotBrain();
                brain.Reset(seed, i, State.Contenders[i].SquadId, mapKind);
                _botBrains[i] = brain;
            }

            _specBrains = new IBotBrain[initialSpecCount];
            _specWorldQueries = new BotWorldQueryAdapter[initialSpecCount];
            _specObsScratch = new BotObservationScratch[initialSpecCount];
            _specCachedDecisions = new BotDecision[initialSpecCount];
            _specHasCachedDecision = new bool[initialSpecCount];
            _specEvalThisTick = new bool[initialSpecCount];
            _specAllowHeavyReplan = new bool[initialSpecCount];
            _specWantsHeavyReplan = new bool[initialSpecCount];
            _specPendingRingReplan = new bool[initialSpecCount];
            _specAiSleeping = new bool[initialSpecCount];
            _specPrevStance = new SpectatorStance[initialSpecCount];
            _specSleepSafeRadius = new float[initialSpecCount];
            _specLastEvalTick = new int[initialSpecCount];
            _specDecisionCalls = new long[initialSpecCount];
            _activeSpecIndices = new int[initialSpecCount];
            for (int i = 0; i < initialSpecCount; i++)
            {
                var spec = State.Spectators.Spectators[i];
                _specWorldQueries[i] = new BotWorldQueryAdapter(this, i, isSpectator: true);
                _specObsScratch[i] = new BotObservationScratch();
                var sBrain = _spectatorBrainFactory(spec);
                sBrain.Reset(seed, spec.Id, 250, mapKind);
                _specBrains[i] = sBrain;
                _specPrevStance[i] = spec.Stance;
                _specSleepSafeRadius[i] = State.Spectators.SafeRadius;
            }

            State.ChassisSwapped += OnContenderChassisSwapped;
            State.LoadoutChanged += OnContenderLoadoutChanged;
            State.ContenderRespawned += OnContenderLoadoutChanged;
            State.DropSpawned += OnDropSpawned;
            State.DropPickedUp += OnDropPickedUp;
            State.RepairApplied += OnContenderRepairApplied;
            State.ContenderPodTouchedDown += OnContenderPodTouchedDown;
            State.Broadcast.LineEmitted += OnBroadcastLineEmitted;

            if (slot0Human && State.Contenders.Count > 0)
            {
                State.Contenders[0].IsHuman = true;
                State.Contenders[0].Name = "Contender 01 (You)";
                if (State.Contenders[0].ActivePodId is { } podId)
                {
                    foreach (var p in State.OrbitalDrop.ActivePods)
                    {
                        if (p.PodId == podId)
                        {
                            p.AllowFlatRoofLanding = State.MapKind == ArenaMapKind.Sion;
                            break;
                        }
                    }
                }
            }
            if (State.Lobby is { } initLobby)
            {
                for (int i = 0; i < State.Contenders.Count && i < initLobby.Slots.Length; i++)
                {
                    initLobby.Slots[i].IsHuman = State.Contenders[i].IsHuman;
                    initLobby.Slots[i].Callsign = State.Contenders[i].Name;
                }
            }

            _world = new Box3DSoaWorld(
                capacity: WorldBodyCapacity,
                gravityX: 0f,
                gravityY: -20f,
                gravityZ: 0f);

            BuildStaticArena(_world, State, _tileSync, warmAllActors: true);
            SpawnContenderBodies();
            SpawnSpectatorBodies();
            SpawnStadiumFootballBody();
            UpdateObserverDetectionMemories();
            if (enableBackgroundCollisionWarm && State.MapKind == ArenaMapKind.Sion && State.SionCity is not null)
            {
                int focusCount = Math.Min(State.Contenders.Count, 32);
                Span<(float X, float Z)> focusPoints = stackalloc (float X, float Z)[Math.Max(1, focusCount)];
                if (focusCount > 0)
                {
                    for (int i = 0; i < focusCount; i++)
                    {
                        focusPoints[i] = (State.Contenders[i].X, State.Contenders[i].Z);
                    }
                }
                else
                {
                    focusPoints[0] = (0f, 0f);
                }
                if (State.SionMap?.Ground is { PopulatedTileCount: > 0 } ground)
                {
                    _tileSync.StartBackgroundCollisionWarm(
                        State.Terrain,
                        State.SionCity.Catalog,
                        ground,
                        focusPoints);
                }
                else
                {
                    _tileSync.StartBackgroundCollisionWarm(
                        State.Terrain,
                        State.SionCity.Catalog,
                        State.SionMap?.Streets,
                        focusPoints);
                }
            }
        }

        public static bool PerfEnabled;
        public static double PerfRingMs;
        public static double PerfNavMs;
        public static double PerfAiMs;
        public static double PerfDriveMs;
        public static double PerfWorldMs;
        public static double PerfBodySyncMs;
        public static double PerfDetectMs;
        public static double PerfWeaponsMs;
        public static double PerfDronesMs;

        public MatchState State { get; }
        public OrdnanceRuntime Ordnance { get; }
        public Box3DSoaWorld World => _world;
        public Box3DPhysicsTileSync TileSync => _tileSync;
        public bool EnableNetworkPvs { get; set; } = true;
        public bool RecordStepEvents { get; set; } = true;
        public bool ForceNoSpectatorLosForTest { get; set; }

        public void SetBotBrain(int contenderId, IBotBrain brain)
        {
            if (contenderId < 0 || contenderId >= State.Contenders.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(contenderId));
            }
            ArgumentNullException.ThrowIfNull(brain);
            brain.Reset(State.Seed, contenderId, State.Contenders[contenderId].SquadId, State.MapKind);
            _botBrains[contenderId] = brain;
            _externalEinheriControlled[contenderId] = false;
            _botTelemetry[contenderId] = default;
        }

        internal int SimStepTick => _simStepTick;

        internal void SetExternalEinheriControlled(int contenderId, bool controlled)
        {
            if ((uint)contenderId >= (uint)State.Contenders.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(contenderId));
            }
            _externalEinheriControlled[contenderId] = controlled;
        }

        internal IBotWorldQuery GetBotWorldQuery(int contenderId)
        {
            if ((uint)contenderId >= (uint)_worldQueries.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(contenderId));
            }
            return _worldQueries[contenderId];
        }

        internal BotObservation PrepareAndBuildBotObservation(int contenderId)
        {
            if ((uint)contenderId >= (uint)State.Contenders.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(contenderId));
            }
            if (_detectionMemoriesDirty ||
                MathF.Abs(_lastDetectionSensorRange - TargetLockState.GetEffectiveMaxTargetRangeM(State)) > 0.01f)
            {
                UpdateObserverDetectionMemories(advanceAge: false);
                _detectionMemoriesDirty = false;
            }

            int terrainVer = State.Terrain.StructuralVersion;
            var drops = State.GroundDrops;
            for (int d = 0; d < drops.Count; d++)
            {
                var drop = drops[d];
                if (!drop.PickedUp && drop.HasPayload && drop.CachedGroundTerrainVersion != terrainVer)
                {
                    drop.CachedGroundY = State.Terrain.SampleHeight(drop.X, drop.Z);
                    drop.CachedGroundTerrainVersion = terrainVer;
                }
            }

            EnsureBotObsScratchCapacity(drops.Count, State.OrbitalDrop.ActivePods.Count, State.Spectators.Spectators.Count);
            ulong worldGeoVersion = ((ulong)(uint)(State.SionCity?.ColVersion ?? 0) << 32) | (uint)terrainVer;
            return BuildBotObservation(
                State.Contenders[contenderId],
                _botObsScratch[contenderId],
                _botDropLosCache[contenderId],
                worldGeoVersion);
        }

        public BotSlotTelemetry GetBotTelemetry(int contenderId)
        {
            if (contenderId < 0 || contenderId >= _botTelemetry.Length)
            {
                return default;
            }
            return _botTelemetry[contenderId];
        }

        private void EmitStepEvent(ISimEvent ev)
        {
            if (RecordStepEvents)
            {
                _stepEvents.Add(ev);
            }
        }

        public void RepairArenaScars()
        {
            _tileSync.ClearAllPendingDirtyTiles();
            State.RepairArenaScars();
            if (State.Terrain.IsHeightmapMode)
            {
                int dirtyResidentCount = _tileSync.CountDirtyResidentTiles(State.Terrain);
                if (dirtyResidentCount > 0)
                {
                    int budget = _world.FreeBodySlots >= dirtyResidentCount + 32
                        ? dirtyResidentCount
                        : 4;
                    _tileSync.FlushDirtyHeightfields(_world, State.Terrain, maxTilesPerTick: budget);
                }
            }
            if (State.SionCity is not null)
            {
                _tileSync.FlushDirtyBuildingTiles(_world, State.SionCity, maxTilesPerTick: 256);
            }
            if (State.SionTrees is not null)
            {
                _tileSync.FlushDirtyTreeTiles(_world, State.SionTrees, maxTilesPerTick: 256);
            }
            if (State.SionFloodlights is not null)
            {
                _tileSync.FlushDirtyFloodlightTiles(_world, State.SionFloodlights, maxTilesPerTick: 256);
            }
            if (State.StadiumFootball.Enabled)
            {
                ResetStadiumFootballBodyToCenter(clearGoalFlag: true, emitEvent: true);
            }
            BumpAllContenderPoseEpochs();
        }

        private void BumpContenderPoseEpoch(int contenderId)
        {
            if ((uint)contenderId < (uint)_botPoseEpochs.Length)
            {
                _botPoseEpochs[contenderId]++;
            }
        }

        private void BumpAllContenderPoseEpochs()
        {
            for (int i = 0; i < _botPoseEpochs.Length; i++)
            {
                _botPoseEpochs[i]++;
            }
        }

        public static bool IsStaticWorldStableId(ulong stableId) =>
            !TargetStableIds.IsCameraDrone(stableId) &&
            (stableId < ContenderStableIdBase || stableId >= Box3DPhysicsTileSync.HeightfieldTileStableIdBase);

        public static bool IsStaticBuildingOrCoverStableId(ulong stableId) =>
            (stableId >= StaticMeshStableIdBase && stableId < ContenderStableIdBase) ||
            (stableId >= Box3DPhysicsTileSync.BuildingTileStableIdBase && stableId < Box3DPhysicsTileSync.TreeTileStableIdBase);

        public static bool IsStaticDriveSurfaceStableId(ulong stableId) =>
            IsStaticBuildingOrCoverStableId(stableId) ||
            Box3DPhysicsTileSync.IsStreetTileStableId(stableId);

        public Box3DSoaRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            var hit = _world.CastRayClosest((origin.X, origin.Y, origin.Z), (translation.X, translation.Y, translation.Z));
            if (State.CameraDrones is { Count: > 0 } drones)
            {
                float len = translation.Length();
                if (len > 1e-5f)
                {
                    float maxDist = hit.Hit ? len * hit.Fraction : len;
                    Vector3 dir = translation / len;
                    if (drones.TryRaycastClosest(origin, dir, maxDist, out ushort droneId, out float hitDist, out Vector3 hitPt, out Vector3 hitNorm))
                    {
                        float frac = Math.Clamp(hitDist / len, 0f, 1f);
                        return new Box3DSoaRayHit(
                            Hit: true,
                            Lane: -1,
                            StableId: TargetStableIds.ForCameraDrone(droneId),
                            Point: (hitPt.X, hitPt.Y, hitPt.Z),
                            Normal: (hitNorm.X, hitNorm.Y, hitNorm.Z),
                            Fraction: frac);
                    }
                }
            }
            return hit;
        }

        public Box3DSoaShapeCastHit CastStaticWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            return _world.CastCapsuleClosest(
                (origin.X, origin.Y, origin.Z),
                radius: 0.02f,
                halfLength: 0f,
                (translation.X, translation.Y, translation.Z),
                ignoreLane: -1,
                Box3DSoaQueryMask.Static);
        }

        public void SetHumanSlot(int contenderId, bool isHuman, string? callsign = null)
        {
            if (contenderId < 0 || contenderId >= State.Contenders.Count)
            {
                return;
            }
            int contenderCount = State.Contenders.Count;
            var c = State.Contenders[contenderId];
            string prevPrimaryName = c.Name;
            bool changed = c.IsHuman != isHuman || (callsign is not null && !string.Equals(c.Name, callsign, StringComparison.Ordinal));
            c.IsHuman = isHuman;

            Span<string?> humanCallsigns = new string?[contenderCount];
            for (int i = 0; i < contenderCount; i++)
            {
                if (i == contenderId)
                {
                    humanCallsigns[i] = isHuman ? (callsign ?? c.Name) : null;
                }
                else
                {
                    humanCallsigns[i] = State.Contenders[i].IsHuman ? State.Contenders[i].Name : null;
                }
            }

            Span<ContenderProfile> assigned = new ContenderProfile[MatchState.ContenderCount];
            ContenderRoster.AssignMatchRoster(State.Seed, State.SquadSize, humanCallsigns, assigned);

            // Track all callsigns currently committed across all 12 contenders (human + untouched AI)
            // so any reverting or colliding AI slot receives a guaranteed-unique profile.
            Span<string?> usedNames = new string?[contenderCount];
            int usedCount = 0;
            Span<bool> needsAiReassign = stackalloc bool[contenderCount];

            for (int i = 0; i < contenderCount; i++)
            {
                string? hName = humanCallsigns[i];
                if (!string.IsNullOrWhiteSpace(hName))
                {
                    usedNames[usedCount++] = hName.Trim();
                }
            }

            if (callsign is not null)
            {
                c.Name = callsign;
                if (!isHuman && !string.IsNullOrWhiteSpace(callsign))
                {
                    usedNames[usedCount++] = callsign.Trim();
                }
            }
            else if (!isHuman)
            {
                needsAiReassign[contenderId] = true;
            }

            for (int k = 0; k < contenderCount; k++)
            {
                if (k == contenderId) continue;
                var other = State.Contenders[k];
                if (other.IsHuman) continue;

                string trimmedOther = other.Name?.Trim() ?? string.Empty;
                if (trimmedOther.Length == 0 || ContainsCallsignIgnoreCase(usedNames.Slice(0, usedCount), trimmedOther))
                {
                    needsAiReassign[k] = true;
                }
                else
                {
                    usedNames[usedCount++] = trimmedOther;
                }
            }

            if (!isHuman && needsAiReassign[contenderId])
            {
                string picked = PickUniqueAiCallsign(contenderId, assigned, usedNames.Slice(0, usedCount));
                c.Name = picked;
                usedNames[usedCount++] = picked;
                if (!string.Equals(prevPrimaryName, c.Name, StringComparison.Ordinal))
                {
                    changed = true;
                }
            }

            _humanInputs[contenderId] = default;
            _externalEinheriControlled[contenderId] = false;
            _pendingInteract[contenderId] = false;
            _pendingExplicitDropId[contenderId] = 0;
            _pendingUseRepairPatch[contenderId] = false;
            _pendingUseNanokit[contenderId] = false;
            _pendingUseRepairSeq[contenderId] = 0;
            c.ThrottleCmd = 0f;
            c.SteerCmd = 0f;
            c.VerticalThrottleCmd = 0f;
            c.FireCmd = false;
            c.BrakeCmd = false;
            c.ResetAimTracker(c.Yaw);

            if (!isHuman)
            {
                var nextBrain = _botBrainFactory is not null ? _botBrainFactory(contenderId) : _botBrains[contenderId];
                nextBrain?.Reset(State.Seed, contenderId, c.SquadId, State.MapKind);
                _botBrains[contenderId] = nextBrain!;
                _botTelemetry[contenderId] = default;
            }
            else
            {
                State.GetOrCreateObserverState(contenderId);
            }
            if (State.Lobby is { } lobby && contenderId >= 0 && contenderId < lobby.Slots.Length)
            {
                lobby.Slots[contenderId].IsHuman = isHuman;
                lobby.Slots[contenderId].Callsign = c.Name;
                if (!isHuman)
                {
                    lobby.Slots[contenderId].IsReady = false;
                }
            }

            // Reassign any AI slot that was blank or collided with a human or another AI callsign.
            for (int k = 0; k < contenderCount; k++)
            {
                if (k == contenderId || !needsAiReassign[k]) continue;
                var other = State.Contenders[k];
                if (other.IsHuman) continue;

                string picked = PickUniqueAiCallsign(k, assigned, usedNames.Slice(0, usedCount));
                other.Name = picked;
                usedNames[usedCount++] = picked;
                if (State.Lobby is { } syncLobby && k < syncLobby.Slots.Length)
                {
                    syncLobby.Slots[k].Callsign = other.Name;
                }
                var updatedBrain = _botBrainFactory is not null ? _botBrainFactory(k) : _botBrains[k];
                updatedBrain?.Reset(State.Seed, k, other.SquadId, State.MapKind);
                _botBrains[k] = updatedBrain!;
                _botTelemetry[k] = default;
                changed = true;
            }
            if (c.ActivePodId is { } activePodId)
            {
                for (int p = 0; p < State.OrbitalDrop.ActivePods.Count; p++)
                {
                    if (State.OrbitalDrop.ActivePods[p].PodId == activePodId)
                    {
                        State.OrbitalDrop.ActivePods[p].AllowFlatRoofLanding = isHuman && State.MapKind == ArenaMapKind.Sion;
                        break;
                    }
                }
            }

            if (changed)
            {
                _detectionMemoriesDirty = true;
                UpdateObserverDetectionMemories(advanceAge: false);
                _detectionMemoriesDirty = false;
            }
        }

        private static bool ContainsCallsignIgnoreCase(ReadOnlySpan<string?> usedNames, string candidate)
        {
            string trimmed = candidate.Trim();
            for (int i = 0; i < usedNames.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(usedNames[i]) &&
                    string.Equals(usedNames[i]!.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static string PickUniqueAiCallsign(
            int slotIndex,
            ReadOnlySpan<ContenderProfile> assigned,
            ReadOnlySpan<string?> usedNames)
        {
            if ((uint)slotIndex < (uint)assigned.Length &&
                !ContainsCallsignIgnoreCase(usedNames, assigned[slotIndex].Callsign))
            {
                return assigned[slotIndex].Callsign;
            }

            string? preferredSlotKey = (uint)slotIndex < (uint)assigned.Length
                ? assigned[slotIndex].SlotKey
                : null;

            if (preferredSlotKey is not null)
            {
                for (int i = 0; i < assigned.Length; i++)
                {
                    if (string.Equals(assigned[i].SlotKey, preferredSlotKey, StringComparison.Ordinal) &&
                        !ContainsCallsignIgnoreCase(usedNames, assigned[i].Callsign))
                    {
                        return assigned[i].Callsign;
                    }
                }
            }

            for (int i = 0; i < assigned.Length; i++)
            {
                if (!ContainsCallsignIgnoreCase(usedNames, assigned[i].Callsign))
                {
                    return assigned[i].Callsign;
                }
            }

            var profiles = ContenderRoster.Profiles;
            if (preferredSlotKey is not null)
            {
                for (int i = 0; i < profiles.Count; i++)
                {
                    var p = profiles[(i + slotIndex) % profiles.Count];
                    if (string.Equals(p.SlotKey, preferredSlotKey, StringComparison.Ordinal) &&
                        !ContainsCallsignIgnoreCase(usedNames, p.Callsign))
                    {
                        return p.Callsign;
                    }
                }
            }

            for (int i = 0; i < profiles.Count; i++)
            {
                var p = profiles[(i + slotIndex) % profiles.Count];
                if (!ContainsCallsignIgnoreCase(usedNames, p.Callsign))
                {
                    return p.Callsign;
                }
            }

            return $"Pilot-{slotIndex + 1}";
        }

        public void SetHumanInput(int contenderId, in PlayerInput input)
        {
            if (contenderId < 0 || contenderId >= _humanInputs.Length)
            {
                return;
            }
            _humanInputs[contenderId] = input;
            if (input.InteractPickup)
            {
                _pendingInteract[contenderId] = true;
                if (input.ExplicitDropId != 0)
                {
                    _pendingExplicitDropId[contenderId] = input.ExplicitDropId;
                }
            }
            if (input.UseRepairPatch || input.UseNanokit)
            {
                if (input.UseRepairSeq != 0 && input.UseRepairSeq != _pendingUseRepairSeq[contenderId])
                {
                    _pendingUseRepairPatch[contenderId] = input.UseRepairPatch;
                    _pendingUseNanokit[contenderId] = input.UseNanokit;
                    _pendingUseRepairSeq[contenderId] = input.UseRepairSeq;
                }
                else
                {
                    if (input.UseRepairPatch) _pendingUseRepairPatch[contenderId] = true;
                    if (input.UseNanokit) _pendingUseNanokit[contenderId] = true;
                    if (input.UseRepairSeq != 0)
                    {
                        _pendingUseRepairSeq[contenderId] = input.UseRepairSeq;
                    }
                }
            }
        }

        public void TriggerHumanInteract(int contenderId, ushort explicitDropId = 0)
        {
            if (contenderId >= 0 && contenderId < _pendingInteract.Length)
            {
                _pendingInteract[contenderId] = true;
                if (explicitDropId != 0)
                {
                    _pendingExplicitDropId[contenderId] = explicitDropId;
                }
            }
        }

        public float? GetWalkerSimTime(bool isContender, int id)
        {
            var dict = isContender ? _contenderWalkers : _spectatorWalkers;
            return dict.TryGetValue(id, out var ws) && ws.Initialized ? ws.SimTime : null;
        }

        public void DrainStepEvents(List<ISimEvent> dest)
        {
            if (_stepEvents.Count == 0)
            {
                return;
            }
            dest.AddRange(_stepEvents);
            _stepEvents.Clear();
        }

        public bool IsEntityInPeerPvs(int observerContenderId, bool isContender, int entityId)
        {
            if (observerContenderId < 0 || observerContenderId >= MatchState.ContenderCount)
            {
                return false;
            }
            if (isContender)
            {
                return entityId >= 0 && entityId < MatchState.ContenderCount && _contenderPvs[observerContenderId, entityId];
            }
            int specIdx = State.Spectators.ResolveSlotIndex(entityId);
            return specIdx >= 0 && specIdx < _spectatorPvs.GetLength(1) && _spectatorPvs[observerContenderId, specIdx];
        }

        public bool IsPointInPeerPvs(int observerContenderId, float tx, float ty, float tz)
        {
            if (observerContenderId < 0 || observerContenderId >= State.Contenders.Count)
            {
                return false;
            }
            var obs = State.Contenders[observerContenderId];
            if (!obs.Alive)
            {
                return false;
            }
            float obsEyeY = MatchRules.GetObserverEyeY(obs.Y, obs.Grid.Spec);
            return HasLineOfSight(obs.X, obsEyeY, obs.Z, tx, ty, tz) ||
                   HasLineOfSight(obs.X, obsEyeY + 1.0f, obs.Z, tx, ty + 0.5f, tz);
        }

        public bool TryEquipCargo(int contenderId, int cargoIndex, string hardpointId) =>
            State.TryEquipCargo(contenderId, cargoIndex, hardpointId);

        public bool TryJettisonModule(int contenderId, bool isMounted, int cargoIndex, string? hardpointId) =>
            State.TryJettisonModule(contenderId, isMounted, cargoIndex, hardpointId);

        public bool SetWeaponGroupMask(int contenderId, string hardpointId, byte groupMask) =>
            State.SetWeaponGroupMask(contenderId, hardpointId, groupMask);

        public bool ToggleChainFireGroup(int contenderId, int groupIndex) =>
            State.ToggleChainFireGroup(contenderId, groupIndex);

        public bool AutoAssignWeaponGroups(int contenderId) =>
            State.AutoAssignWeaponGroups(contenderId);

        public bool TrySwapNearbyChassis(int contenderId) =>
            State.TrySwapNearbyChassis(contenderId);

        private void OnDropSpawned(GroundDrop drop)
        {
            if (!RecordStepEvents) return;
            _stepEvents.Add(new DropSpawnedEvent
            {
                DropId = drop.Id,
                X = drop.X,
                Z = drop.Z,
                ChassisId = drop.Chassis?.Id,
                ModuleId = drop.Module?.Id,
                RepairKind = (byte)drop.RepairKind,
                IsContested = drop.IsContested,
                IsSalvagedWreck = drop.IsSalvagedWreck,
                ArmorRatioByte = drop.QuantizedArmorRatioByte
            });
        }

        private void OnDropPickedUp(int dropId, int contenderId)
        {
            if (!RecordStepEvents) return;
            var drop = State.FindDropById(dropId);
            _stepEvents.Add(new DropPickedUpEvent
            {
                DropId = dropId,
                ContenderId = contenderId,
                RepairKind = (byte)(drop?.RepairKind ?? FieldRepairKind.None),
                IsContested = drop?.IsContested ?? false
            });
        }

        private void OnContenderRepairApplied(
            ContenderState c,
            FieldRepairKind kind,
            float hotRemainingSec,
            float coreDelta,
            float armorDelta)
        {
            if (!RecordStepEvents) return;
            _stepEvents.Add(new ContenderRepairEvent
            {
                ContenderId = c.Id,
                RepairKind = (byte)kind,
                NewCoreHp = c.Grid.CoreHp,
                ArmorBytes = c.Grid.QuantizeArmorBytes(),
                HoTRemainingSec = hotRemainingSec,
                CoreDelta = coreDelta,
                ArmorDelta = armorDelta,
                HoTKind = (byte)c.ActiveHoTKind,
                HoTPauseSec = c.ActiveHoTPauseSec
            });
        }

        private void OnContenderLoadoutChanged(ContenderState c)
        {
            BumpContenderPoseEpoch(c.Id);
            _detectionMemoriesDirty = true;
            if (!RecordStepEvents) return;
            _stepEvents.Add(BuildContenderLoadoutEvent(c, includeCargo: true));
        }

        private void OnBroadcastLineEmitted(BroadcastLine line)
        {
            if (!RecordStepEvents) return;
            _stepEvents.Add(new BroadcastLineEvent
            {
                Timestamp = line.Timestamp,
                Kind = (byte)line.Kind,
                Text = line.Text
            });
        }

        public static ContenderLoadoutEvent BuildContenderLoadoutEvent(ContenderState c, bool includeCargo)
        {
            var mounted = new List<MountedSlotDto>(c.Grid.Mounted.Count);
            for (int i = 0; i < c.Grid.Mounted.Count; i++)
            {
                var m = c.Grid.Mounted[i];
                mounted.Add(new MountedSlotDto
                {
                    ModuleId = m.Spec.Id,
                    HardpointId = m.HardpointId,
                    FireGroupMask = m.FireGroupMask
                });
            }

            List<string>? cargo = null;
            if (includeCargo)
            {
                cargo = new List<string>(c.Grid.Cargo.Count);
                for (int i = 0; i < c.Grid.Cargo.Count; i++)
                {
                    cargo.Add(c.Grid.Cargo[i].Id);
                }
            }

            return new ContenderLoadoutEvent
            {
                ContenderId = c.Id,
                LoadoutVersion = c.LoadoutVersion,
                ChassisId = c.Grid.Spec.Id,
                CoreHp = c.Grid.CoreHp,
                MaxCoreHp = c.Grid.MaxCoreHp,
                ArmorBytes = c.Grid.QuantizeArmorBytes(),
                Mounted = mounted,
                CargoIds = cargo,
                ChainFireGroupMask = c.ChainFireGroupMask,
                PackedCosmetics = CosmeticCatalog.PackWire(c.Cosmetics)
            };
        }

        public Box3DSoaBodyHandle? GetContenderBody(int contenderId) =>
            _contenderBodies.TryGetValue(contenderId, out var h) ? h : null;

        public Box3DSoaBodyHandle? GetSpectatorBody(int spectatorId) =>
            _spectatorBodies.TryGetValue(spectatorId, out var h) ? h : null;

        public bool IsContenderGrounded(int contenderId)
        {
            if (contenderId < 0 || contenderId >= State.Contenders.Count)
            {
                return false;
            }
            var c = State.Contenders[contenderId];
            if (!c.IsGroundedActive)
            {
                return false;
            }
            if (c.Grid.Spec.IsWalker && _contenderWalkers.TryGetValue(contenderId, out var ws))
            {
                return ws.Grounded;
            }
            float groundY = State.Terrain.SampleHeight(c.X, c.Z);
            float bottomY = c.Y - c.Grid.Spec.HalfHeight;
            if (c.Grid.Spec.IsVtol)
            {
                return (bottomY - groundY) <= 0.35f &&
                       _contenderBodies.TryGetValue(contenderId, out var vh) &&
                       _world.View.ContactCount[vh.Lane] > 0;
            }
            return (_contenderBodies.TryGetValue(contenderId, out var h) && _world.View.ContactCount[h.Lane] > 0) ||
                   (bottomY - groundY) <= 0.45f;
        }

        public void CollectContenderCollisionHits(int contenderId, List<ContenderCollisionRecord> dest, int maxEvents = 32)
        {
            if (dest.Count >= maxEvents || !_contenderBodies.TryGetValue(contenderId, out var handle))
            {
                return;
            }
            int lane = handle.Lane;
            var hits = _world.Facts.Hit;
            for (int i = 0; i < hits.Length && dest.Count < maxEvents; i++)
            {
                ref readonly var hit = ref hits[i];
                ulong otherId;
                if (hit.LaneA == lane)
                {
                    otherId = hit.StableIdB;
                }
                else if (hit.LaneB == lane)
                {
                    otherId = hit.StableIdA;
                }
                else
                {
                    continue;
                }

                dest.Add(new ContenderCollisionRecord(
                    OtherStableId: otherId,
                    Kind: ClassifyCollisionStableId(otherId),
                    ApproachSpeed: hit.ApproachSpeed,
                    Impulse: hit.Impulse,
                    PointX: hit.PointX,
                    PointY: hit.PointY,
                    PointZ: hit.PointZ,
                    SimTimeSec: State.Time));
            }
        }

        private static string ClassifyCollisionStableId(ulong stableId)
        {
            if (stableId == GroundStableId || Box3DPhysicsTileSync.IsHeightfieldTileStableId(stableId))
            {
                return "terrain";
            }
            if (stableId == StadiumPitchMeshStableId || Box3DPhysicsTileSync.IsStreetTileStableId(stableId))
            {
                return "street";
            }
            if (Box3DPhysicsTileSync.IsTreeTileStableId(stableId))
            {
                return "tree";
            }
            if (IsStaticBuildingOrCoverStableId(stableId))
            {
                return "building";
            }
            if (TargetStableIds.TryDecode(stableId, out var kind, out _))
            {
                return kind == TargetKind.Contender ? "contender" : "spectator";
            }
            return "static";
        }

        public void SetContenderPose(int contenderId, float x, float z, float? yaw = null, float? vtolHoverAgl = null)
        {
            if (contenderId < 0 || contenderId >= State.Contenders.Count)
            {
                return;
            }
            var c = State.Contenders[contenderId];
            State.OrbitalDrop.CancelContenderPod(contenderId);
            if (c.Lifecycle == ContenderLifecycle.Deploying || c.Lifecycle == ContenderLifecycle.WaitingForRespawnWave)
            {
                c.Lifecycle = ContenderLifecycle.Active;
                c.HasTouchdownPose = false;
                c.TouchdownOnRoof = false;
            }
            c.X = x;
            c.Z = z;
            if (yaw.HasValue) c.Yaw = yaw.Value;
            if (vtolHoverAgl.HasValue && c.Grid.Spec.IsVtol)
            {
                c.TargetHoverAltY = State.Terrain.SampleHeight(x, z) + MathF.Max(0f, vtolHoverAgl.Value);
            }
            c.DriveGearSign = 0;
            c.DriveReversalHoldTimer = 0f;
            c.DriveIdleSettleTimer = 0f;
            c.DriveDriftSnapTimer = 0f;

            if (_contenderBodies.TryGetValue(contenderId, out var oldHandle))
            {
                _world.RemoveBody(oldHandle);
                _contenderBodies.Remove(contenderId);
            }
            _contenderWalkers.Remove(contenderId);
            if (State.Terrain.IsHeightmapMode || State.Terrain.IsTinMode)
            {
                if (State.Terrain.IsHeightmapMode)
                {
                    _tileSync.EnsureTileRegion(_world, State.Terrain, x, z, halfTileRadius: 1);
                }
                if (State.Terrain.IsTinMode && State.SionMap?.Ground is { PopulatedTileCount: > 0 } ground)
                {
                    State.Terrain.MapWorldToTile(x, z, out int cx, out int cz);
                    for (int tz = Math.Max(0, cz - 1); tz <= Math.Min(SionGroundCatalog.TileGrid - 1, cz + 1); tz++)
                    {
                        for (int tx = Math.Max(0, cx - 1); tx <= Math.Min(SionGroundCatalog.TileGrid - 1, cx + 1); tx++)
                        {
                            _tileSync.EnsureStreetTileResident(_world, ground, tx, tz, State.Terrain);
                        }
                    }
                }
                if (State.SionCity is not null)
                {
                    _tileSync.EnsureBuildingTileResidentForWorldPos(_world, State.SionCity, x, z, rebuildDirtyResident: false);
                }
            }
            if (c.IsGroundedActive)
            {
                SpawnContenderBody(c);
            }
            else
            {
                c.SnapPreviousPose();
                c.ResetAimTracker(c.Yaw);
            }
            BumpContenderPoseEpoch(contenderId);
            _detectionMemoriesDirty = true;
        }

        public void SetSpectatorPose(int spectatorId, float x, float z, float? yaw = null)
        {
            SpectatorState? spec = null;
            int index = -1;
            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                if (State.Spectators.Spectators[i].Id == spectatorId)
                {
                    spec = State.Spectators.Spectators[i];
                    index = i;
                    break;
                }
            }
            if (spec is null)
            {
                return;
            }

            spec.X = x;
            spec.Z = z;
            if (yaw.HasValue) spec.Yaw = yaw.Value;
            ResetSpectatorSlotRuntime(index, spec, previousSpectatorId: spectatorId, recreateBrain: false);
        }

        private void ResetSpectatorSlotRuntime(int index, SpectatorState spec, int previousSpectatorId, bool recreateBrain)
        {
            if (_spectatorBodies.TryGetValue(previousSpectatorId, out var oldHandle))
            {
                _world.RemoveBody(oldHandle);
                _spectatorBodies.Remove(previousSpectatorId);
            }
            _spectatorWalkers.Remove(previousSpectatorId);
            _sleepingSpectatorWalkers.Remove(previousSpectatorId);
            if (previousSpectatorId != spec.Id)
            {
                _entityByStableId.Remove(SpectatorStableIdBase + (ulong)previousSpectatorId);
                if (_spectatorBodies.TryGetValue(spec.Id, out var dupHandle))
                {
                    _world.RemoveBody(dupHandle);
                    _spectatorBodies.Remove(spec.Id);
                }
                _spectatorWalkers.Remove(spec.Id);
                _sleepingSpectatorWalkers.Remove(spec.Id);
            }

            if ((uint)index < (uint)_specAiSleeping.Length)
            {
                _specAiSleeping[index] = false;
                _specHasCachedDecision[index] = false;
                _specPendingRingReplan[index] = false;
                _specLastEvalTick[index] = 0;
                _specSleepSafeRadius[index] = State.Spectators.SafeRadius;
                _specPrevStance[index] = spec.Stance;
                if (recreateBrain)
                {
                    _specDecisionCalls[index] = 0;
                    _specBrains[index] = _spectatorBrainFactory(spec);
                }
                _specBrains[index].Reset(_sessionSeed, spec.Id, 250, State.MapKind);
            }
            spec.HasNeutralAnchor = false;
            if (spec.Alive)
            {
                SpawnSpectatorBody(index, spec);
            }
            else
            {
                spec.SnapPreviousPose();
                spec.ResetAimTracker(spec.Yaw);
            }
            _detectionMemoriesDirty = true;
        }

        public int LastTickSpectatorHeavyReplans => _specLastTickHeavyReplans;
        public long TotalSpectatorDecisionCalls => _specTotalDecisionCalls;
        public int SleepingSpectatorCount => _sleepingSpectatorWalkers.Count;
        public int LastTickSpectatorHeatSteps { get; private set; }
        public double LastStepBotBrainsMs { get; private set; }
        public double LastNavRefreshMs { get; private set; }
        public double MaxNavRefreshMs { get; private set; }

        public bool IsSpectatorSleeping(int spectatorId) => _sleepingSpectatorWalkers.Contains(spectatorId);

        public long GetSpectatorDecisionCalls(int spectatorId)
        {
            var specs = State.Spectators.Spectators;
            for (int i = 0; i < specs.Count && i < _specDecisionCalls.Length; i++)
            {
                if (specs[i].Id == spectatorId)
                {
                    return _specDecisionCalls[i];
                }
            }
            return 0;
        }

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha)
        {
            float t = Math.Clamp(alpha, 0f, 1f);
            if (contenderId < 0 || contenderId >= State.Contenders.Count)
            {
                return (Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            }

            var c = State.Contenders[contenderId];
            var prevPos = new Vector3(c.PrevX, c.PrevY, c.PrevZ);
            var currPos = new Vector3(c.X, c.Y, c.Z);
            var prevQ = new Quaternion(c.PrevRotX, c.PrevRotY, c.PrevRotZ, c.PrevRotW);
            var currQ = new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW);
            prevQ = prevQ.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(prevQ);
            currQ = currQ.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(currQ);
            if (Quaternion.Dot(prevQ, currQ) < 0f)
            {
                currQ = -currQ;
            }

            return (
                Vector3.Lerp(prevPos, currPos, t),
                Quaternion.Slerp(prevQ, currQ, t),
                new Vector3(c.VelX, c.VelY, c.VelZ));
        }

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha)
        {
            float t = Math.Clamp(alpha, 0f, 1f);
            SpectatorState? spec = null;
            var list = State.Spectators.Spectators;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Id == spectatorId)
                {
                    spec = list[i];
                    break;
                }
            }
            if (spec is null)
            {
                return (Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            }

            var prevPos = new Vector3(spec.PrevX, spec.PrevY, spec.PrevZ);
            var currPos = new Vector3(spec.X, spec.Y, spec.Z);
            var prevQ = new Quaternion(spec.PrevRotX, spec.PrevRotY, spec.PrevRotZ, spec.PrevRotW);
            var currQ = new Quaternion(spec.CurrRotX, spec.CurrRotY, spec.CurrRotZ, spec.CurrRotW);
            prevQ = prevQ.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(prevQ);
            currQ = currQ.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(currQ);
            if (Quaternion.Dot(prevQ, currQ) < 0f)
            {
                currQ = -currQ;
            }

            return (
                Vector3.Lerp(prevPos, currPos, t),
                Quaternion.Slerp(prevQ, currQ, t),
                new Vector3(spec.VelX, spec.VelY, spec.VelZ));
        }

        public bool TryGetInterpolatedPodPose(int podId, float alpha, out Vector3 pos, out Quaternion rot, out Vector3 vel)
        {
            var pods = State.OrbitalDrop.ActivePods;
            OrbitalPod? pod = null;
            for (int i = 0; i < pods.Count; i++)
            {
                if (pods[i].PodId == podId && pods[i].Phase != OrbitalPodPhase.Popped)
                {
                    pod = pods[i];
                    break;
                }
            }
            if (pod is null)
            {
                pos = default;
                rot = Quaternion.Identity;
                vel = default;
                return false;
            }

            if (pod.PodKind == OrbitalPodKind.Contender &&
                pod.ContenderId >= 0 &&
                pod.ContenderId < State.Contenders.Count)
            {
                var c = State.Contenders[pod.ContenderId];
                var (cPos, cRot, cVel) = GetInterpolatedContenderPose(pod.ContenderId, alpha);
                pos = new Vector3(cPos.X, cPos.Y - c.Grid.Spec.HalfHeight, cPos.Z);
                rot = cRot;
                vel = cVel;
                return true;
            }

            float t = Math.Clamp(alpha, 0f, 1f);
            var prevPos = new Vector3(pod.PrevX, pod.PrevY, pod.PrevZ);
            var currPos = new Vector3(pod.X, pod.Y, pod.Z);
            var prevQ = new Quaternion(pod.PrevRotX, pod.PrevRotY, pod.PrevRotZ, pod.PrevRotW);
            var currQ = new Quaternion(pod.CurrRotX, pod.CurrRotY, pod.CurrRotZ, pod.CurrRotW);
            prevQ = prevQ.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(prevQ);
            currQ = currQ.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(currQ);
            if (Quaternion.Dot(prevQ, currQ) < 0f)
            {
                currQ = -currQ;
            }

            pos = Vector3.Lerp(prevPos, currPos, t);
            rot = Quaternion.Slerp(prevQ, currQ, t);
            vel = new Vector3(pod.VelX, pod.VelY, pod.VelZ);
            return true;
        }

        public WalkerState? GetWalkerState(bool isContender, int id) =>
            isContender
                ? (_contenderWalkers.TryGetValue(id, out var cw) ? cw : null)
                : (_spectatorWalkers.TryGetValue(id, out var sw) ? sw : null);

        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap)
        {
            var dict = isContender ? _contenderWalkers : _spectatorWalkers;
            if (!dict.TryGetValue(id, out var ws) || !ws.Initialized || ws.SkippedGaitIk)
            {
                snap = default;
                return false;
            }
            snap = WalkerVisualSnapshot.Interpolate(in ws.PrevSnap, in ws.CurrSnap, alpha);
            return true;
        }

        public void AddWalkerRecoilImpulse(bool isContender, int id, Vector3 shotDirWorld, float weaponDamage)
        {
            var dict = isContender ? _contenderWalkers : _spectatorWalkers;
            if (!dict.TryGetValue(id, out var ws))
            {
                return;
            }
            Quaternion qBody = Quaternion.Identity;
            if (isContender && id >= 0 && id < State.Contenders.Count)
            {
                var c = State.Contenders[id];
                qBody = new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW);
            }
            else if (!isContender && _spectatorBodies.TryGetValue(id, out var handle))
            {
                var v = _world.View;
                int lane = handle.Lane;
                qBody = new Quaternion(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
            }
            if (qBody.LengthSquared() < 1e-6f)
            {
                qBody = Quaternion.Identity;
            }
            else
            {
                qBody = Quaternion.Normalize(qBody);
            }
            ws.AddRecoilImpulse(shotDirWorld, qBody, weaponDamage);
        }

        public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz)
        {
            var delta = new Vector3(bx - ax, by - ay, bz - az);
            float dist = delta.Length();
            if (dist <= 0.25f)
            {
                return true;
            }

            Vector3 dir = delta / dist;
            // Only static cover/boundary boxes, terrain, and Sion building meshes block LOS.
            if (IntersectsAnyStaticBox(ax, ay, az, dir.X, dir.Y, dir.Z, dist))
            {
                return false;
            }

            if (State.SionCity is { } sionCity)
            {
                if (sionCity.IsRayBlockedByBuildings(ax, ay, az, dir.X, dir.Y, dir.Z, dist, decodeColdTiles: false, isTileResident: _isBuildingTileActivated))
                {
                    return false;
                }
            }
            if (State.Terrain.Raycast(
                ax, ay, az,
                dir.X, dir.Y, dir.Z,
                MathF.Max(0.1f, dist - 0.5f),
                out _, out _, out _, out _))
            {
                return false;
            }
            if (State.SionCity is null &&
                State.SionMap is { } sionMap &&
                sionMap.IntersectsAnyBuildingAabb(ax, ay, az, dir.X, dir.Y, dir.Z, dist))
            {
                if (CastWorldRayStaticBlocked(ax, ay, az, dir, dist, out _))
                {
                    return false;
                }
            }

            return true;
        }

        private bool RaycastStaticWorld(Vector3 origin, Vector3 dir, float maxDistance, out float hitDistance)
        {
            float bestDist = maxDistance;
            bool hit = false;

            var boxes = State.ArenaCoverBoxes;
            for (int i = 0; i < boxes.Count; i++)
            {
                if (RayIntersectsAabb(origin.X, origin.Y, origin.Z, dir.X, dir.Y, dir.Z, bestDist, boxes[i], out float tHit) &&
                    tHit < bestDist)
                {
                    bestDist = tHit;
                    hit = true;
                }
            }

            var bounds = State.ArenaBoundaryBoxes;
            for (int i = 0; i < bounds.Count; i++)
            {
                if (RayIntersectsAabb(origin.X, origin.Y, origin.Z, dir.X, dir.Y, dir.Z, bestDist, bounds[i], out float tHit) &&
                    tHit < bestDist)
                {
                    bestDist = tHit;
                    hit = true;
                }
            }

            if (State.Terrain.Raycast(
                origin.X, origin.Y, origin.Z,
                dir.X, dir.Y, dir.Z,
                bestDist,
                out float tx, out float ty, out float tz, out _))
            {
                float td = Vector3.Distance(origin, new Vector3(tx, ty, tz));
                if (td < bestDist)
                {
                    bestDist = td;
                    hit = true;
                }
            }

            if (State.SionCity is { } sionCity)
            {
                if (sionCity.TryRaycastBuildings(origin.X, origin.Y, origin.Z, dir.X, dir.Y, dir.Z, bestDist, out float bldgDist) &&
                    bldgDist < bestDist)
                {
                    bestDist = bldgDist;
                    hit = true;
                }
            }
            else if (State.SionMap is { } sionMap &&
                     sionMap.IntersectsAnyBuildingAabb(origin.X, origin.Y, origin.Z, dir.X, dir.Y, dir.Z, bestDist) &&
                     CastWorldRayStaticBlocked(origin.X, origin.Y, origin.Z, dir, bestDist, out float worldDist) &&
                     worldDist < bestDist)
            {
                bestDist = worldDist;
                hit = true;
            }

            hitDistance = hit ? bestDist : maxDistance;
            return hit;
        }

        private bool CastWorldRayStaticBlocked(float ax, float ay, float az, Vector3 dir, float maxDist, out float hitDist)
        {
            Vector3 origin = new(ax, ay, az);
            Vector3 castOrigin = origin;
            float remaining = maxDist;
            for (int hop = 0; hop < 16 && remaining > 0.25f; hop++)
            {
                var hit = _world.CastRayClosest(
                    (castOrigin.X, castOrigin.Y, castOrigin.Z),
                    (dir.X * remaining, dir.Y * remaining, dir.Z * remaining));
                if (!hit.Hit)
                {
                    break;
                }
                var hitPt = new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z);
                if (IsStaticBuildingOrCoverStableId(hit.StableId) || Box3DPhysicsTileSync.IsTerrainGroundStableId(State.Terrain, hit.StableId))
                {
                    hitDist = Vector3.Distance(origin, hitPt);
                    return true;
                }

                float step = Vector3.Distance(castOrigin, hitPt) + 0.25f;
                castOrigin += dir * step;
                remaining -= step;
            }
            hitDist = maxDist;
            return false;
        }

        private bool IntersectsAnyStaticBox(float ox, float oy, float oz, float dx, float dy, float dz, float maxDist)
        {
            var boxes = State.ArenaCoverBoxes;
            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                if (RayIntersectsAabb(ox, oy, oz, dx, dy, dz, maxDist, b, out _))
                {
                    return true;
                }
            }
            var bounds = State.ArenaBoundaryBoxes;
            for (int i = 0; i < bounds.Count; i++)
            {
                var b = bounds[i];
                if (RayIntersectsAabb(ox, oy, oz, dx, dy, dz, maxDist, b, out _))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool RayIntersectsAabb(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDist,
            in ArenaBoxSpec box,
            out float tHit)
        {
            float tMin = 0f;
            float tMax = maxDist;

            if (!SlabTest(ox, dx, box.X - box.HalfX, box.X + box.HalfX, ref tMin, ref tMax) ||
                !SlabTest(oy, dy, box.Y - box.HalfY, box.Y + box.HalfY, ref tMin, ref tMax) ||
                !SlabTest(oz, dz, box.Z - box.HalfZ, box.Z + box.HalfZ, ref tMin, ref tMax))
            {
                tHit = maxDist;
                return false;
            }

            tHit = tMin;
            return tMax >= tMin;
        }

        private static bool SlabTest(float o, float d, float minB, float maxB, ref float tMin, ref float tMax)
        {
            if (MathF.Abs(d) < 1e-6f)
            {
                return o >= minB && o <= maxB;
            }
            float invD = 1f / d;
            float t1 = (minB - o) * invD;
            float t2 = (maxB - o) * invD;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = MathF.Max(tMin, t1);
            tMax = MathF.Min(tMax, t2);
            return tMax >= tMin;
        }

        private void SnapshotPreviousPoses()
        {
            State.OrbitalDrop.SnapshotPreviousPoses();
            State.CameraDrones?.SnapshotPreviousPoses();
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                State.Contenders[i].SnapPreviousPose();
            }
            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                State.Spectators.Spectators[i].SnapPreviousPose();
            }
            foreach (var ws in _contenderWalkers.Values)
            {
                if (ws.Initialized)
                {
                    ws.SnapshotPrev();
                }
            }
            foreach (var ws in _spectatorWalkers.Values)
            {
                if (ws.Initialized)
                {
                    ws.SnapshotPrev();
                }
            }
        }

        public void Step()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            SnapshotPreviousPoses();

            if (State.Phase == MatchPhase.Lobby)
            {
                MatchRules.AdvanceTracers(State, FixedDt);
                MatchRules.AdvanceHitEvents(State, FixedDt);
                FlushPodEventsToStepEvents();
                return;
            }

            State.Time += FixedDt;
            MatchRules.AdvanceTracers(State, FixedDt);
            MatchRules.AdvanceHitEvents(State, FixedDt);
            State.Spectators.UpdateSafeRadius(State.Time);
            State.Spectators.AdvancePerimeterOrbits(FixedDt);

            int subSteps = State.MapKind == ArenaMapKind.Sion ? 1 : SubStepCount;

            void ApplyAllHumanInputs()
            {
                for (int i = 0; i < State.Contenders.Count; i++)
                {
                    var c = State.Contenders[i];
                    if (!c.IsHuman || _externalEinheriControlled[i])
                    {
                        continue;
                    }
                    var inp = _humanInputs[i];
                    bool interact = _pendingInteract[i];
                    ushort explicitDropId = _pendingExplicitDropId[i];
                    _pendingInteract[i] = false;
                    _pendingExplicitDropId[i] = 0;
                    bool useRepairPatch = _pendingUseRepairPatch[i] || inp.UseRepairPatch;
                    bool useNanokit = _pendingUseNanokit[i] || inp.UseNanokit;
                    byte useRepairSeq = _pendingUseRepairSeq[i] != 0 ? _pendingUseRepairSeq[i] : inp.UseRepairSeq;
                    _pendingUseRepairPatch[i] = false;
                    _pendingUseNanokit[i] = false;
                    _pendingUseRepairSeq[i] = 0;
                    MatchRules.ApplyHumanInput(State, i, inp with
                    {
                        InteractPickup = interact,
                        ExplicitDropId = interact && explicitDropId != 0 ? explicitDropId : inp.ExplicitDropId,
                        UseRepairPatch = useRepairPatch,
                        UseNanokit = useNanokit,
                        UseRepairSeq = useRepairSeq
                    });
                    if (inp.TargetOp != TargetSelectionOp.None || inp.ExplicitTargetStableId != 0 || inp.UseRepairPatch || inp.UseNanokit || inp.UseRepairSeq != 0)
                    {
                        _humanInputs[i] = inp with
                        {
                            TargetOp = TargetSelectionOp.None,
                            ExplicitTargetStableId = 0,
                            UseRepairPatch = false,
                            UseNanokit = false,
                            UseRepairSeq = 0
                        };
                    }
                }
            }

            _simStepTick++;
            _tileSync.BeginStepBudget();

            if (!PerfEnabled)
            {
                UpdateRingClearance();
                State.Nav.StepAsyncRefresh(State, asyncEnabled: _enableBackgroundCollisionWarm);
                LastNavRefreshMs = State.Nav.LastRefreshMs;
                if (LastNavRefreshMs > MaxNavRefreshMs) MaxNavRefreshMs = LastNavRefreshMs;
                ApplyAllHumanInputs();
                StepBotBrains();
                State.OrbitalDrop.Step(FixedDt, QueryDropSurface, OnPodTouchedDown);

                EnsureActivePhysicsTilesAndFlush();
                ApplyPhysicsDrives();
                PreStepVehicleTreeTrampleSweep();
                PreStepCuratedPropTrampleSweep();
                _world.Step(FixedDt, subSteps);
                PostStepWalkers();
                SyncBodiesFromWorld();
                StepStadiumFootball(FixedDt);

                UpdateObserverDetectionMemories(advanceAge: true);
                _detectionMemoriesDirty = false;
                StepTargetLocks(FixedDt);
                State.StepDriveOverRepairs();
                State.StepRepairChannels(FixedDt);
                State.StepChassisSwapChannels(FixedDt);
                State.StepFieldRepairs(FixedDt);
                StepThermalAndCooldowns();
                ProcessWeapons();
                UpdateIncomingMissileWarnings();
                StepCameraDronesAndCollectSightings();
                FlushPodEventsToStepEvents();
                MatchRules.UpdateMatchOutcome(State);
                return;
            }

            double toMs = 1000.0 / Stopwatch.Frequency;
            long t0 = Stopwatch.GetTimestamp();
            UpdateRingClearance();
            long tNav0 = Stopwatch.GetTimestamp();
            State.Nav.StepAsyncRefresh(State, asyncEnabled: _enableBackgroundCollisionWarm);
            long t1 = Stopwatch.GetTimestamp();
            double navRefreshMs = (t1 - tNav0) * toMs;
            LastNavRefreshMs = navRefreshMs;
            if (navRefreshMs > MaxNavRefreshMs) MaxNavRefreshMs = navRefreshMs;
            ApplyAllHumanInputs();
            StepBotBrains();
            State.OrbitalDrop.Step(FixedDt, QueryDropSurface, OnPodTouchedDown);
            long t2 = Stopwatch.GetTimestamp();
            EnsureActivePhysicsTilesAndFlush();
            ApplyPhysicsDrives();
            PreStepVehicleTreeTrampleSweep();
            PreStepCuratedPropTrampleSweep();
            long t3 = Stopwatch.GetTimestamp();
            _world.Step(FixedDt, subSteps);
            PostStepWalkers();
            long t4 = Stopwatch.GetTimestamp();
            SyncBodiesFromWorld();
            StepStadiumFootball(FixedDt);
            long t5 = Stopwatch.GetTimestamp();
            UpdateObserverDetectionMemories(advanceAge: true);
            _detectionMemoriesDirty = false;
            StepTargetLocks(FixedDt);
            long t6 = Stopwatch.GetTimestamp();
            State.StepDriveOverRepairs();
            State.StepRepairChannels(FixedDt);
            State.StepChassisSwapChannels(FixedDt);
            State.StepFieldRepairs(FixedDt);
            StepThermalAndCooldowns();
            ProcessWeapons();
            UpdateIncomingMissileWarnings();
            long t7 = Stopwatch.GetTimestamp();
            StepCameraDronesAndCollectSightings();
            long t8 = Stopwatch.GetTimestamp();
            FlushPodEventsToStepEvents();
            MatchRules.UpdateMatchOutcome(State);

            PerfRingMs += (tNav0 - t0) * toMs;
            PerfNavMs += navRefreshMs;
            PerfAiMs += (t2 - t1) * toMs;
            PerfDriveMs += (t3 - t2) * toMs;
            PerfWorldMs += (t4 - t3) * toMs;
            PerfBodySyncMs += (t5 - t4) * toMs;
            PerfDetectMs += (t6 - t5) * toMs;
            PerfWeaponsMs += (t7 - t6) * toMs;
            PerfDronesMs += (t8 - t7) * toMs;
        }

        public bool StartFromLobby(uint matchGeneration = 1)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (State.Phase != MatchPhase.Lobby)
            {
                return false;
            }

            if (!State.HasNavigation)
            {
                State.EnsureNavigationBuilt();
            }

            foreach (var kv in _contenderBodies)
            {
                _world.RemoveBody(kv.Value);
            }
            _contenderBodies.Clear();
            _contenderWalkers.Clear();

            if (!State.StartFromLobby(QueryDropSurface))
            {
                return false;
            }

            SpawnContenderBodies();
            SpawnStadiumFootballBody();
            FlushPodEventsToStepEvents();
            EmitStepEvent(new MatchStartedEvent
            {
                MatchGeneration = matchGeneration,
                MapKind = (byte)State.MapKind,
                Seed = State.Seed
            });
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                _botBrains[i]?.Reset(State.Seed, i, State.Contenders[i].SquadId, State.MapKind);
                _botTelemetry[i] = default;
            }
            BumpAllContenderPoseEpochs();
            UpdateObserverDetectionMemories(advanceAge: false);
            _detectionMemoriesDirty = false;
            return true;
        }

        public static void BuildStaticArena(Box3DSoaWorld world, MatchState state, Box3DPhysicsTileSync? tileSync = null, bool warmAllActors = true)
        {
            if (state.MapKind == ArenaMapKind.Sion && state.SionMap is { } sion)
            {
                SionCityCatalog.PrewarmSionSimulationJit();
                if (state.SionCity is not null)
                {
                    _ = WallAssemblyRecipe.LoadValereOrThrow();
                }
                if (tileSync is not null && warmAllActors && (state.Terrain.IsHeightmapMode || state.Terrain.IsTinMode))
                {
                    Span<bool> needed = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
                    Span<bool> immediate = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
                    Span<bool> neededBldg = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
                    Span<bool> immediateBldg = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
                    MarkPhysicsOccupancyTiles(state, needed, immediate, neededBldg, immediateBldg);
                    tileSync.SyncNeededTiles(world, state.Terrain, needed, immediate);
                    tileSync.SyncNeededBuildingTiles(world, state.SionCity, neededBldg, immediateBldg);
                    tileSync.SyncNeededTreeTiles(world, state.SionTrees, needed, immediate);
                    tileSync.SyncNeededFloodlightTiles(world, state.SionFloodlights, needed, immediate);
                    Span<bool> streetNeeded = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
                    MarkStreetOccupancyTiles(state, streetNeeded);
                    if (sion.Ground.PopulatedTileCount > 0)
                    {
                        tileSync.SyncNeededStreetTiles(world, sion.Ground, streetNeeded, immediate, terrain: state.Terrain);
                    }
                    else
                    {
                        tileSync.SyncNeededStreetTiles(world, sion.Streets, streetNeeded, immediate, terrain: state.Terrain);
                    }
                }

                ulong boxId = StaticBoxStableIdBase;
                for (int i = 0; i < state.ArenaBoundaryBoxes.Count; i++)
                {
                    var b = state.ArenaBoundaryBoxes[i];
                    world.AddStaticBox(
                        boxId++,
                        (b.X, b.Y, b.Z),
                        (b.HalfX, b.HalfY, b.HalfZ),
                        friction: 0.35f,
                        restitution: 0.1f);
                }

                if (state.StadiumFootball.Enabled)
                {
                    SionStadiumFootball.BuildPitchDeckCollisionMesh(out var pitchVerts, out var pitchIndices);
                    world.AddStaticMesh(
                        StadiumPitchMeshStableId,
                        (0f, 0f, 0f),
                        pitchVerts,
                        pitchIndices,
                        friction: 0.48f,
                        restitution: 0.08f);
                }
                return;
            }

            // Desert safety floor slab at y = -20m below the lowest possible terrain valley (-18m);
            // primary terrain support comes from 4-corner spring-damper sampling of State.Terrain.
            world.AddStaticBox(
                GroundStableId,
                (0f, -20f, 0f),
                (800f, 1f, 800f),
                friction: 0.25f,
                restitution: 0.05f);

            ulong nextId = StaticBoxStableIdBase;
            for (int i = 0; i < state.ArenaBoundaryBoxes.Count; i++)
            {
                var b = state.ArenaBoundaryBoxes[i];
                world.AddStaticBox(
                    nextId++,
                    (b.X, b.Y, b.Z),
                    (b.HalfX, b.HalfY, b.HalfZ),
                    friction: 0.35f,
                    restitution: 0.1f);
            }

            for (int i = 0; i < state.ArenaCoverBoxes.Count; i++)
            {
                var b = state.ArenaCoverBoxes[i];
                world.AddStaticBox(
                    nextId++,
                    (b.X, b.Y, b.Z),
                    (b.HalfX, b.HalfY, b.HalfZ),
                    friction: 0.4f,
                    restitution: 0.05f);
            }
        }

        private void SpawnContenderBodies()
        {
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (c.IsGroundedActive)
                {
                    SpawnContenderBody(c);
                }
            }
        }

        private void OnContenderPodTouchedDown(ContenderState c)
        {
            BumpContenderPoseEpoch(c.Id);
            if (_contenderBodies.TryGetValue(c.Id, out var oldHandle))
            {
                _world.RemoveBody(oldHandle);
                _contenderBodies.Remove(c.Id);
            }
            _contenderWalkers.Remove(c.Id);
            if (State.TryGetObserverState(c.Id, out var ownObs) && ownObs is not null)
            {
                ownObs.DetectedByCount = 0;
                ownObs.ResetAllContactsToUnseen();
            }
            for (int o = 0; o < State.Contenders.Count; o++)
            {
                if (State.TryGetObserverState(State.Contenders[o].Id, out var otherObs) && otherObs is not null)
                {
                    otherObs.ResetContenderContactToUnseen(c.Id);
                }
            }
            if (c.IsGroundedActive)
            {
                if (State.Terrain.IsHeightmapMode || State.Terrain.IsTinMode)
                {
                    if (c.IsHuman)
                    {
                        _tileSync.EnsureTileRegion(_world, State.Terrain, c.X, c.Z, halfTileRadius: 1, rebuildDirtyResident: false);
                        _tileSync.EnsureBuildingTileResidentForWorldPos(_world, State.SionCity, c.X, c.Z, rebuildDirtyResident: false);
                        if (State.SionMap?.Ground is { PopulatedTileCount: > 0 } ground)
                        {
                            State.Terrain.MapWorldToTile(c.X, c.Z, out int cx, out int cz);
                            for (int tz = Math.Max(0, cz - 1); tz <= Math.Min(SionGroundCatalog.TileGrid - 1, cz + 1); tz++)
                            {
                                for (int tx = Math.Max(0, cx - 1); tx <= Math.Min(SionGroundCatalog.TileGrid - 1, cx + 1); tx++)
                                {
                                    _tileSync.EnsureStreetTileResident(_world, ground, tx, tz, State.Terrain);
                                }
                            }
                        }
                        else
                        {
                            _tileSync.EnsureStreetTileResidentForWorldPos(_world, State.SionMap?.Streets, c.X, c.Z, State.Terrain);
                        }
                        _tileSync.EnsureTreeTileResident(_world, State.SionTrees,
                            Math.Clamp((int)MathF.Floor((c.X + SionTreeCatalog.ArenaHalfExtent) / SionTreeCatalog.TileSizeMeters), 0, SionTreeCatalog.TileGrid - 1),
                            Math.Clamp((int)MathF.Floor((c.Z + SionTreeCatalog.ArenaHalfExtent) / SionTreeCatalog.TileSizeMeters), 0, SionTreeCatalog.TileGrid - 1));
                        _tileSync.EnsureFloodlightTileResident(_world, State.SionFloodlights,
                            Math.Clamp((int)MathF.Floor((c.X + SionFloodlightCatalog.ArenaHalfExtent) / SionFloodlightCatalog.TileSizeMeters), 0, SionFloodlightCatalog.TileGrid - 1),
                            Math.Clamp((int)MathF.Floor((c.Z + SionFloodlightCatalog.ArenaHalfExtent) / SionFloodlightCatalog.TileSizeMeters), 0, SionFloodlightCatalog.TileGrid - 1));
                    }
                    else
                    {
                        _tileSync.EnsureTileRegion(_world, State.Terrain, c.X, c.Z, halfTileRadius: 0, rebuildDirtyResident: false);
                        _tileSync.EnsureBuildingTileResidentForWorldPos(_world, State.SionCity, c.X, c.Z, rebuildDirtyResident: false);
                        if (State.SionMap?.Ground is { PopulatedTileCount: > 0 } ground)
                        {
                            _tileSync.EnsureStreetTileResidentForWorldPos(_world, ground, c.X, c.Z, State.Terrain);
                        }
                        else
                        {
                            _tileSync.EnsureStreetTileResidentForWorldPos(_world, State.SionMap?.Streets, c.X, c.Z, State.Terrain);
                        }
                    }
                }
                SpawnContenderBody(c);
            }
        }

        private void OnPodTouchedDown(OrbitalPod pod, DropSurfaceSample sample)
        {
            if (RecordStepEvents && !sample.IsBuildingRoof)
            {
                float craterR = pod.PodKind == OrbitalPodKind.Contender ? 3.4f : 2.1f;
                float scorchR = pod.PodKind == OrbitalPodKind.Contender ? 4.2f : 2.6f;
                _stepEvents.Add(new TerrainStampEvent { Kind = (byte)TerrainStampKind.Crater, X = pod.X, Z = pod.Z, Radius = craterR, Depth = 0.32f });
                _stepEvents.Add(new TerrainStampEvent { Kind = (byte)TerrainStampKind.Scorch, X = pod.X, Z = pod.Z, Radius = scorchR });
            }
        }

        private void FlushPodEventsToStepEvents()
        {
            var podEvents = State.PodEvents;
            for (int i = 0; i < podEvents.Count; i++)
            {
                var ev = podEvents[i];
                if (ev.EventId <= _forwardedPodEventId)
                {
                    continue;
                }
                _forwardedPodEventId = ev.EventId;
                if (!RecordStepEvents)
                {
                    continue;
                }
                _stepEvents.Add(new DropPodEvent
                {
                    EventId = ev.EventId,
                    Kind = (byte)ev.Kind,
                    WaveIndex = ev.WaveIndex,
                    PodId = ev.PodId,
                    PodKind = (byte)ev.PodKind,
                    ContenderId = ev.ContenderId,
                    X = ev.X,
                    Y = ev.Y,
                    Z = ev.Z,
                    VelX = ev.VelX,
                    VelY = ev.VelY,
                    VelZ = ev.VelZ,
                    NormalX = ev.SurfaceNormal.X,
                    NormalY = ev.SurfaceNormal.Y,
                    NormalZ = ev.SurfaceNormal.Z,
                    ChassisId = ev.ChassisId,
                    ModuleId = ev.ModuleId,
                    DropId = ev.DropId,
                    RespawnsClosed = ev.RespawnsClosed,
                    GearCount = ev.GearCount,
                    RespawnCount = ev.RespawnCount,
                    RepairKind = (byte)ev.RepairKind,
                    IsContested = ev.IsContested
                });
            }
        }

        private static void MarkPhysicsOccupancyTiles(
            MatchState state,
            Span<bool> needed,
            Span<bool> immediate = default,
            Span<bool> neededBuildings = default,
            Span<bool> immediateBuildings = default)
        {
            needed.Clear();
            if (!immediate.IsEmpty)
            {
                immediate.Clear();
            }
            if (!neededBuildings.IsEmpty)
            {
                neededBuildings.Clear();
            }
            if (!immediateBuildings.IsEmpty)
            {
                immediateBuildings.Clear();
            }
            var terrain = state.Terrain;
            var city = state.SionCity;
            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (!c.IsGroundedActive)
                {
                    continue;
                }
                if (!immediate.IsEmpty)
                {
                    Box3DPhysicsTileSync.MarkTileFootprint(terrain, immediate, c.X, c.Z, marginMeters: 0f);
                }
                if (!immediateBuildings.IsEmpty)
                {
                    Box3DPhysicsTileSync.MarkTileFootprint(terrain, immediateBuildings, c.X, c.Z, marginMeters: 0f);
                    city?.MarkOwnerTilesNear(c.X, c.Z, 2.5f, immediateBuildings);
                }
                float bMargin = c.IsHuman ? 28f : 16f;
                Box3DPhysicsTileSync.MarkTileFootprint(terrain, needed, c.X, c.Z, marginMeters: bMargin);
                if (!neededBuildings.IsEmpty)
                {
                    float bldgMargin = c.IsHuman ? 192f : 72f;
                    Box3DPhysicsTileSync.MarkTileFootprint(terrain, neededBuildings, c.X, c.Z, marginMeters: bldgMargin);
                    city?.MarkOwnerTilesNear(c.X, c.Z, bldgMargin, neededBuildings);
                }
            }
            for (int i = 0; i < state.Spectators.Spectators.Count; i++)
            {
                var s = state.Spectators.Spectators[i];
                if (s.Alive && s.Stance != SpectatorStance.Neutral)
                {
                    if (!immediate.IsEmpty)
                    {
                        Box3DPhysicsTileSync.MarkTileFootprint(terrain, immediate, s.X, s.Z, marginMeters: 0f);
                    }
                    if (!immediateBuildings.IsEmpty)
                    {
                        Box3DPhysicsTileSync.MarkTileFootprint(terrain, immediateBuildings, s.X, s.Z, marginMeters: 0f);
                        city?.MarkOwnerTilesNear(s.X, s.Z, 2.5f, immediateBuildings);
                    }
                    Box3DPhysicsTileSync.MarkTileFootprint(terrain, needed, s.X, s.Z, marginMeters: 8f);
                    if (!neededBuildings.IsEmpty)
                    {
                        Box3DPhysicsTileSync.MarkTileFootprint(terrain, neededBuildings, s.X, s.Z, marginMeters: 4f);
                        city?.MarkOwnerTilesNear(s.X, s.Z, 4f, neededBuildings);
                    }
                }
            }
            for (int i = 0; i < state.OrbitalDrop.ActivePods.Count; i++)
            {
                var pod = state.OrbitalDrop.ActivePods[i];
                float podAlt = pod.Y - terrain.SampleHeight(pod.X, pod.Z);
                float prefetchAlt = pod.PodKind == OrbitalPodKind.Contender ? 400f : 220f;
                if (podAlt <= prefetchAlt)
                {
                    if (podAlt <= 80f)
                    {
                        if (!immediate.IsEmpty)
                        {
                            Box3DPhysicsTileSync.MarkTileRegion(terrain, immediate, pod.X, pod.Z, halfTileRadius: 0);
                        }
                        if (!immediateBuildings.IsEmpty)
                        {
                            Box3DPhysicsTileSync.MarkTileRegion(terrain, immediateBuildings, pod.X, pod.Z, halfTileRadius: 0);
                            city?.MarkOwnerTilesNear(pod.X, pod.Z, 2.5f, immediateBuildings);
                        }
                    }
                    Box3DPhysicsTileSync.MarkTileRegion(terrain, needed, pod.X, pod.Z, halfTileRadius: 0);
                    if (!neededBuildings.IsEmpty)
                    {
                        Box3DPhysicsTileSync.MarkTileRegion(terrain, neededBuildings, pod.X, pod.Z, halfTileRadius: 0);
                        city?.MarkOwnerTilesNear(pod.X, pod.Z, 4f, neededBuildings);
                    }
                }
            }
        }

        private static void MarkStreetOccupancyTiles(MatchState state, Span<bool> streetNeeded)
        {
            streetNeeded.Clear();
            var terrain = state.Terrain;
            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (c.IsGroundedActive)
                {
                    Box3DPhysicsTileSync.MarkTileFootprint(terrain, streetNeeded, c.X, c.Z, marginMeters: 48f);
                }
            }
            for (int i = 0; i < state.Spectators.Spectators.Count; i++)
            {
                var s = state.Spectators.Spectators[i];
                if (s.Alive && s.Stance != SpectatorStance.Neutral)
                {
                    Box3DPhysicsTileSync.MarkTileFootprint(terrain, streetNeeded, s.X, s.Z, marginMeters: 8f);
                }
            }
            for (int i = 0; i < state.OrbitalDrop.ActivePods.Count; i++)
            {
                var pod = state.OrbitalDrop.ActivePods[i];
                float prefetchAlt = pod.PodKind == OrbitalPodKind.Contender ? 400f : 220f;
                if (pod.Y - terrain.SampleHeight(pod.X, pod.Z) <= prefetchAlt)
                {
                    Box3DPhysicsTileSync.MarkTileRegion(terrain, streetNeeded, pod.X, pod.Z, halfTileRadius: 0);
                }
            }
        }

        private static int CollectTileFlushFocusPoints(MatchState state, Span<(float X, float Z)> dst)
        {
            int count = 0;
            for (int i = 0; i < state.Contenders.Count && count < dst.Length; i++)
            {
                var c = state.Contenders[i];
                if (c.IsHuman && c.IsGroundedActive)
                {
                    dst[count++] = (c.X, c.Z);
                }
            }
            for (int i = 0; i < state.OrbitalDrop.ActivePods.Count && count < dst.Length; i++)
            {
                var pod = state.OrbitalDrop.ActivePods[i];
                if (pod.PodKind == OrbitalPodKind.Contender &&
                    pod.ContenderId >= 0 &&
                    pod.ContenderId < state.Contenders.Count &&
                    state.Contenders[pod.ContenderId].IsHuman)
                {
                    dst[count++] = (pod.X, pod.Z);
                }
            }
            for (int i = 0; i < state.OrbitalDrop.ActivePods.Count && count < dst.Length; i++)
            {
                var pod = state.OrbitalDrop.ActivePods[i];
                if (pod.PodKind == OrbitalPodKind.Contender &&
                    (pod.ContenderId < 0 ||
                     pod.ContenderId >= state.Contenders.Count ||
                     !state.Contenders[pod.ContenderId].IsHuman))
                {
                    dst[count++] = (pod.X, pod.Z);
                }
            }
            for (int i = 0; i < state.Contenders.Count && count < dst.Length; i++)
            {
                var c = state.Contenders[i];
                if (!c.IsHuman && c.IsGroundedActive)
                {
                    dst[count++] = (c.X, c.Z);
                }
            }
            if (count > 0)
            {
                return count;
            }
            for (int i = 0; i < state.OrbitalDrop.ActivePods.Count && count < dst.Length; i++)
            {
                var pod = state.OrbitalDrop.ActivePods[i];
                if (pod.PodKind != OrbitalPodKind.Contender)
                {
                    dst[count++] = (pod.X, pod.Z);
                }
            }
            return count;
        }

        private void EnsureActivePhysicsTilesAndFlush()
        {
            if (!State.Terrain.IsHeightmapMode && !State.Terrain.IsTinMode)
            {
                return;
            }
            Span<bool> needed = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
            Span<bool> immediate = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
            Span<bool> neededBldg = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
            Span<bool> immediateBldg = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
            MarkPhysicsOccupancyTiles(State, needed, immediate, neededBldg, immediateBldg);
            Span<(float X, float Z)> focusBuf = stackalloc (float, float)[32];
            int focusCount = CollectTileFlushFocusPoints(State, focusBuf);
            ReadOnlySpan<(float X, float Z)> focus = focusBuf.Slice(0, focusCount);
            if (State.Terrain.IsHeightmapMode)
            {
                _tileSync.SyncNeededTiles(_world, State.Terrain, needed, immediate, maxNewPrefetchPerTick: 1, maxImmediatePerTick: 4, focus);
                _tileSync.StepDirtyHeightfieldTiles(
                    _world,
                    State.Terrain,
                    _simStepTick,
                    focus,
                    maxSwapsPerTick: 1,
                    asyncWorkerEnabled: _enableBackgroundCollisionWarm);
            }
            if (State.SionCity is not null)
            {
                _tileSync.SyncNeededBuildingTiles(_world, State.SionCity, neededBldg, immediateBldg, maxNewPrefetchPerTick: 2, maxImmediatePerTick: 2, focus, asyncPrefetchFallback: _enableBackgroundCollisionWarm);
            }
            if (State.SionTrees is not null)
            {
                _tileSync.SyncNeededTreeTiles(_world, State.SionTrees, needed, immediate, maxNewPrefetchPerTick: 1, maxImmediatePerTick: 2, focus);
                _tileSync.StepDirtyTreeTiles(
                    _world,
                    State.SionTrees,
                    _simStepTick,
                    focus,
                    maxSwapsPerTick: 1,
                    asyncWorkerEnabled: _enableBackgroundCollisionWarm);
            }
            if (State.SionFloodlights is not null)
            {
                _tileSync.SyncNeededFloodlightTiles(_world, State.SionFloodlights, needed, immediate, maxNewPrefetchPerTick: 2, maxImmediatePerTick: 2, focus);
                _tileSync.StepDirtyFloodlightTiles(
                    _world,
                    State.SionFloodlights,
                    _simStepTick,
                    focus,
                    maxSwapsPerTick: 1,
                    asyncWorkerEnabled: _enableBackgroundCollisionWarm);
            }
            if (State.SionMap is { Ground.PopulatedTileCount: > 0 })
            {
                Span<bool> streetNeeded = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
                MarkStreetOccupancyTiles(State, streetNeeded);
                _tileSync.SyncNeededStreetTiles(_world, State.SionMap.Ground, streetNeeded, immediate, maxNewPrefetchPerTick: 1, State.Terrain, maxImmediatePerTick: 2, focus, asyncPrefetchFallback: _enableBackgroundCollisionWarm);
            }
            else if (State.SionMap is { Streets.PopulatedTileCount: > 0 })
            {
                Span<bool> streetNeeded = stackalloc bool[Box3DPhysicsTileSync.MaxTiles];
                MarkStreetOccupancyTiles(State, streetNeeded);
                _tileSync.SyncNeededStreetTiles(_world, State.SionMap.Streets, streetNeeded, immediate, maxNewPrefetchPerTick: 1, State.Terrain, maxImmediatePerTick: 2, focus, asyncPrefetchFallback: _enableBackgroundCollisionWarm);
            }
            if (_world.FreeBodySlots < 128)
            {
                _tileSync.EvictExcessDistantTilesIfLowSlots(_world, minFreeSlots: 128, maxEvict: 4);
            }
        }

        public DropSurfaceSample QueryDropSurface(float x, float z, float footRadius, float referenceMaxY)
        {
            return QueryDropSurface(State, _world, x, z, footRadius, referenceMaxY, _tileSync);
        }

        public static DropSurfaceSample QueryDropSurface(
            MatchState state,
            Box3DSoaWorld? world,
            float x,
            float z,
            float footRadius,
            float referenceMaxY,
            Box3DPhysicsTileSync? tileSync = null)
        {
            float terrainY = state.Terrain.SampleHeight(x, z);
            var (nx, ny, nz) = state.Terrain.SampleNormal(x, z);
            Vector3 terrainNorm = new(nx, ny, nz);
            if (terrainNorm.LengthSquared() < 1e-4f) terrainNorm = Vector3.UnitY;
            else terrainNorm = Vector3.Normalize(terrainNorm);

            if (state.MapKind == ArenaMapKind.Sion && state.SionMap is { } sionMap)
            {
                bool centerOverBuilding;
                bool isOverpassDeck = false;
                float queryRoofY = terrainY;
                if (state.SionCity is { } sionCity)
                {
                    centerOverBuilding = sionCity.TryGetActiveRoofAt(x, z, 0f, out _, out float activeRoofY, out isOverpassDeck);
                    if (centerOverBuilding)
                    {
                        queryRoofY = activeRoofY;
                    }
                }
                else
                {
                    centerOverBuilding = sionMap.TryGetBuildingAt(x, z, 0f, out var cb);
                    if (centerOverBuilding)
                    {
                        queryRoofY = cb.RoofY;
                    }
                }
                bool lateralWallOverlap = centerOverBuilding || state.IsSolidBuildingAtXz(x, z, footRadius);
                if (!centerOverBuilding && lateralWallOverlap)
                {
                    if (state.SionCity is { } sc &&
                        sc.TryGetActiveRoofAt(x, z, footRadius, out var nearBldg, out float nearRoofY, out bool nearOverpass))
                    {
                        queryRoofY = sc.GetCollapsedMask(nearBldg.BuildingId) == 0UL
                            ? MathF.Max(nearRoofY, nearBldg.RoofY)
                            : nearRoofY;
                        isOverpassDeck |= nearOverpass;
                    }
                    else if (sionMap.TryGetBuildingAt(x, z, footRadius, out var fb))
                    {
                        queryRoofY = fb.RoofY;
                    }
                }

                if (!lateralWallOverlap)
                {
                    return new DropSurfaceSample(
                        terrainY,
                        terrainNorm,
                        IsBuildingRoof: false,
                        IsFlatRoofValid: false,
                        IsInsideBuildingFootprint: false,
                        IsInsideSolidBuilding: false);
                }

                if (world is not null)
                {
                    if (tileSync is not null && state.SionCity is not null)
                    {
                        tileSync.EnsureBuildingTileResidentForWorldPos(world, state.SionCity, x, z, rebuildDirtyResident: false);
                    }
                    if (centerOverBuilding || referenceMaxY < queryRoofY + 2.0f)
                    {
                        float castStartY = MathF.Max(referenceMaxY, queryRoofY + 6f);
                        float castSpan = MathF.Max(20f, castStartY - (terrainY - 12f));
                        var centerHit = world.CastRayClosest((x, castStartY, z), (0f, -castSpan, 0f));
                        if (centerHit.Hit && IsStaticBuildingOrCoverStableId(centerHit.StableId))
                        {
                            float roofY = centerHit.Point.Y;
                            bool isInsideSolid = roofY > terrainY + 0.1f && roofY > referenceMaxY - 0.5f;
                            if (roofY > referenceMaxY || roofY <= terrainY + 0.1f)
                            {
                                return new DropSurfaceSample(
                                    terrainY,
                                    terrainNorm,
                                    IsBuildingRoof: false,
                                    IsFlatRoofValid: false,
                                    IsInsideBuildingFootprint: true,
                                    IsInsideSolidBuilding: isInsideSolid,
                                    BuildingTopY: MathF.Max(queryRoofY, roofY));
                            }

                            Vector3 roofNorm = new(centerHit.Normal.X, centerHit.Normal.Y, centerHit.Normal.Z);
                            if (roofNorm.LengthSquared() < 1e-4f) roofNorm = Vector3.UnitY;
                            else roofNorm = Vector3.Normalize(roofNorm);

                            bool flatValid = false;
                            if (roofNorm.Y >= 0.90f && referenceMaxY <= roofY + 85.0f)
                            {
                                flatValid = true;
                                float r = MathF.Max(0.8f, footRadius);
                                ReadOnlySpan<(float Ox, float Oz)> offsets = stackalloc (float, float)[]
                                {
                                    (-r, -r), (r, -r), (-r, r), (r, r)
                                };
                                for (int k = 0; k < 4; k++)
                                {
                                    float cx = x + offsets[k].Ox;
                                    float cz = z + offsets[k].Oz;
                                    var cornerHit = world.CastRayClosest((cx, roofY + 2.5f, cz), (0f, -5.0f, 0f));
                                    if (!cornerHit.Hit ||
                                        !IsStaticBuildingOrCoverStableId(cornerHit.StableId) ||
                                        MathF.Abs(cornerHit.Point.Y - roofY) > 0.45f)
                                    {
                                        flatValid = false;
                                        break;
                                    }
                                    var aboveHit = world.CastRayClosest((cx, roofY + 60f, cz), (0f, -58f, 0f));
                                    if (aboveHit.Hit &&
                                        IsStaticBuildingOrCoverStableId(aboveHit.StableId) &&
                                        aboveHit.Point.Y > roofY + 0.6f)
                                    {
                                        flatValid = false;
                                        break;
                                    }
                                }
                            }

                            return new DropSurfaceSample(
                                MathF.Max(terrainY, roofY),
                                roofNorm,
                                IsBuildingRoof: true,
                                IsFlatRoofValid: flatValid,
                                IsInsideBuildingFootprint: true,
                                IsInsideSolidBuilding: isInsideSolid,
                                BuildingTopY: MathF.Max(terrainY, roofY));
                        }
                    }

                    return new DropSurfaceSample(
                        terrainY,
                        terrainNorm,
                        IsBuildingRoof: false,
                        IsFlatRoofValid: false,
                        IsInsideBuildingFootprint: lateralWallOverlap,
                        IsInsideSolidBuilding: false,
                        BuildingTopY: MathF.Max(terrainY, queryRoofY));
                }
            }

            return state.DefaultDropSurfaceQuery(x, z, footRadius, referenceMaxY);
        }

        public static float GetPhysicsHalfHeight(ChassisSpec spec) =>
            MatchRules.GetPhysicsHalfHeight(spec);

        private void SpawnContenderBody(ContenderState c)
        {
            if (!c.IsGroundedActive)
            {
                return;
            }
            var spec = c.Grid.Spec;
            float physHalfH = GetPhysicsHalfHeight(spec);
            Quaternion q;
            float spawnY;
            float initVelY = 0f;
            ulong stableId = ContenderStableIdBase + (ulong)c.Id;

            if (c.HasTouchdownPose)
            {
                var qRaw = new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW);
                qRaw = qRaw.LengthSquared() < 1e-6f ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, c.Yaw) : Quaternion.Normalize(qRaw);
                if (spec.IsWalker)
                {
                    var fwdYaw = Vector3.Transform(Vector3.UnitZ, qRaw);
                    float yaw = (fwdYaw.X * fwdYaw.X + fwdYaw.Z * fwdYaw.Z) > 1e-6f ? MathF.Atan2(fwdYaw.X, fwdYaw.Z) : c.Yaw;
                    q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
                    c.Yaw = yaw;
                    float terrY = State.Terrain.SampleHeight(c.X, c.Z);
                    var surf = WalkerLocomotion.SampleGroundAt(State.Terrain, _world, c.X, c.Z, MathF.Max(c.Y + physHalfH + 4f, terrY + 6.0f));
                    float surfaceY = MathF.Max(terrY, surf.SurfaceY);
                    WalkerLocomotion.GetWalkerCapsuleParams(spec, out float spawnCapR, out float spawnCapHalfL);
                    float minSpawnY = surfaceY + spawnCapHalfL + spawnCapR / Math.Clamp(surf.Normal.Y, 0.78f, 1f) + 0.02f;
                    spawnY = MathF.Max(c.Y, minSpawnY);
                    c.Y = spawnY;
                }
                else
                {
                    q = qRaw;
                    spawnY = c.Y;
                }
                initVelY = spec.IsWalker ? c.VelY : MathF.Max(c.VelY, -0.4f);
            }
            else
            {
                q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, c.Yaw);
                if (spec.IsWalker)
                {
                    float terrY = State.Terrain.SampleHeight(c.X, c.Z);
                    var surf = WalkerLocomotion.SampleGroundAt(State.Terrain, _world, c.X, c.Z, terrY + 6.0f);
                    WalkerLocomotion.GetWalkerCapsuleParams(spec, out float spawnCapR, out float spawnCapHalfL);
                    spawnY = MathF.Max(terrY, surf.SurfaceY) + spawnCapHalfL + spawnCapR / Math.Clamp(surf.Normal.Y, 0.78f, 1f) + 0.02f;
                }
                else
                {
                    float groundY = State.Terrain.SampleHeight(c.X, c.Z);
                    if (spec.IsVtol)
                    {
                        float bottomY = float.IsFinite(c.TargetHoverAltY)
                            ? MathF.Max(c.TargetHoverAltY, groundY)
                            : groundY + MatchRules.VtolDefaultHoverAgl;
                        c.TargetHoverAltY = bottomY;
                        spawnY = bottomY + spec.HalfHeight;
                    }
                    else
                    {
                        if (State.MapKind == ArenaMapKind.Sion)
                        {
                            var stHit = _world.CastRayClosest((c.X, groundY + 4.0f, c.Z), (0f, -6.0f, 0f));
                            if (stHit.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(stHit.StableId))
                            {
                                groundY = MathF.Max(groundY, stHit.Point.Y);
                            }
                        }
                        spawnY = groundY + spec.HalfHeight + 0.15f;
                    }
                }
                c.Y = spawnY;
            }

            Box3DSoaBodyHandle handle;
            if (spec.IsWalker)
            {
                WalkerLocomotion.GetWalkerCapsuleParams(spec, out float capR, out float capHalfL);
                float density = WalkerLocomotion.GetWalkerCapsuleDensity(spec, capR, capHalfL);
                handle = _world.AddCapsule(
                    stableId,
                    (c.X, spawnY, c.Z),
                    capR,
                    capHalfL,
                    density,
                    (q.X, q.Y, q.Z, q.W),
                    friction: 0.0f,
                    restitution: 0.0f,
                    flags: Box3DSoaBodyFlags.LockAngularX
                         | Box3DSoaBodyFlags.LockAngularZ
                         | Box3DSoaBodyFlags.DisableContactRecycling);
            }
            else
            {
                float volume = 8f * spec.HalfWidth * physHalfH * spec.HalfLength;
                float density = spec.MassKg / MathF.Max(0.1f, volume);
                handle = _world.AddBox(
                    stableId,
                    (c.X, spawnY, c.Z),
                    (spec.HalfWidth, physHalfH, spec.HalfLength),
                    density,
                    (q.X, q.Y, q.Z, q.W),
                    friction: 0.2f,
                    restitution: 0.1f);
            }

            _contenderBodies[c.Id] = handle;
            _entityByStableId[stableId] = (true, c.Id);
            c.CurrRotX = q.X;
            c.CurrRotY = q.Y;
            c.CurrRotZ = q.Z;
            c.CurrRotW = q.W;
            c.VelX = 0f;
            c.VelY = initVelY;
            c.VelZ = 0f;
            if (MathF.Abs(initVelY) > 1e-3f)
            {
                float mass = _world.View.Mass[handle.Lane];
                if (mass > 0f)
                {
                    _world.ApplyImpulse(handle.Lane, (0f, initVelY * mass, 0f), (c.X, spawnY, c.Z));
                }
            }
            c.SnapPreviousPose();
            c.ResetAimTracker(c.Yaw);

            if (spec.IsWalker)
            {
                var ws = new WalkerState(spec);
                ws.InitializePose(new Vector3(c.X, spawnY, c.Z), q, spec.MassKg, State.Terrain, _world, handle.Lane);
                if (initVelY > 0.25f)
                {
                    ws.NotifyExternalUpwardImpulse(initVelY);
                }
                _contenderWalkers[c.Id] = ws;
            }
            else
            {
                _contenderWalkers.Remove(c.Id);
            }
        }

        private void OnContenderChassisSwapped(ContenderState c)
        {
            c.HasTouchdownPose = false;
            c.TouchdownOnRoof = false;
            if (_contenderBodies.TryGetValue(c.Id, out var oldHandle))
            {
                _world.RemoveBody(oldHandle);
                _contenderBodies.Remove(c.Id);
            }
            _contenderWalkers.Remove(c.Id);
            if (c.IsGroundedActive)
            {
                SpawnContenderBody(c);
            }
            else
            {
                c.SnapPreviousPose();
                c.ResetAimTracker(c.Yaw);
            }
            BumpContenderPoseEpoch(c.Id);
            _detectionMemoriesDirty = true;
        }

        private void SpawnSpectatorBodies()
        {
            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                SpawnSpectatorBody(i, State.Spectators.Spectators[i]);
            }
        }

        private void SpawnSpectatorBody(int index, SpectatorState s)
        {
            var spec = s.Grid.Spec;
            float physHalfH = GetPhysicsHalfHeight(spec);
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, s.Yaw);
            ulong stableId = SpectatorStableIdBase + (ulong)s.Id;
            float spawnY;

            Box3DSoaBodyHandle handle;
            if (spec.IsWalker)
            {
                float terrY = State.Terrain.SampleHeight(s.X, s.Z);
                var surf = WalkerLocomotion.SampleGroundAt(State.Terrain, _world, s.X, s.Z, terrY + 6.0f);
                spawnY = MathF.Max(terrY, surf.SurfaceY) + physHalfH + 0.02f;
                s.Y = spawnY;

                WalkerLocomotion.GetWalkerCapsuleParams(spec, out float capR, out float capHalfL);
                float density = WalkerLocomotion.GetWalkerCapsuleDensity(spec, capR, capHalfL);
                handle = _world.AddCapsule(
                    stableId,
                    (s.X, spawnY, s.Z),
                    capR,
                    capHalfL,
                    density,
                    (q.X, q.Y, q.Z, q.W),
                    friction: 0.0f,
                    restitution: 0.0f,
                    flags: Box3DSoaBodyFlags.LockAngularX
                         | Box3DSoaBodyFlags.LockAngularZ
                         | Box3DSoaBodyFlags.DisableContactRecycling);
            }
            else
            {
                float volume = 8f * spec.HalfWidth * physHalfH * spec.HalfLength;
                float density = spec.MassKg / MathF.Max(0.1f, volume);
                if (spec.IsVtol)
                {
                    float groundY = State.Terrain.SampleHeight(s.X, s.Z);
                    if (State.SionCity is not null &&
                        State.SionCity.TryGetActiveRoofAt(s.X, s.Z, MathF.Max(spec.HalfWidth, spec.HalfLength) + 2f, out _, out float roofY))
                    {
                        groundY = MathF.Max(groundY, roofY);
                    }
                    s.TargetHoverAltY = float.IsFinite(s.TargetHoverAltY)
                        ? MathF.Max(s.TargetHoverAltY, groundY)
                        : groundY + MatchRules.VtolDefaultHoverAgl;
                    spawnY = s.TargetHoverAltY + spec.HalfHeight;
                }
                else
                {
                    spawnY = State.Terrain.SampleHeight(s.X, s.Z) + spec.HalfHeight + 0.15f;
                }
                s.Y = spawnY;
                handle = _world.AddBox(
                    stableId,
                    (s.X, spawnY, s.Z),
                    (spec.HalfWidth, physHalfH, spec.HalfLength),
                    density,
                    (q.X, q.Y, q.Z, q.W),
                    friction: 0.2f,
                    restitution: 0.1f);
            }

            _spectatorBodies[s.Id] = handle;
            _entityByStableId[stableId] = (false, index);
            s.CurrRotX = q.X;
            s.CurrRotY = q.Y;
            s.CurrRotZ = q.Z;
            s.CurrRotW = q.W;
            s.VelX = 0f;
            s.VelY = 0f;
            s.VelZ = 0f;
            s.SnapPreviousPose();
            s.ResetAimTracker(s.Yaw);

            if (spec.IsWalker)
            {
                var ws = new WalkerState(spec);
                ws.InitializePose(new Vector3(s.X, spawnY, s.Z), q, spec.MassKg, State.Terrain, _world, handle.Lane);
                _spectatorWalkers[s.Id] = ws;
            }
            else
            {
                _spectatorWalkers.Remove(s.Id);
            }
        }

        private void StepCameraDronesAndCollectSightings()
        {
            var drones = State.CameraDrones;
            if (drones is null)
            {
                return;
            }

            drones.Step(FixedDt, State, State.Terrain.MapHalfExtent, _hasLineOfSightFunc);
            if (!drones.LastStepWasReassignTick || State.Contenders.Count == 0)
            {
                return;
            }

            Span<BroadcastSighting> sightings = stackalloc BroadcastSighting[State.Contenders.Count];
            int count = drones.CollectSightings(State, _hasLineOfSightFunc, sightings);
            for (int i = 0; i < count; i++)
            {
                ref readonly var s = ref sightings[i];
                State.Spectators.ReportBroadcastSighting(s.ContenderId, s.X, s.Y, s.Z);
            }
        }

        private void UpdateRingClearance()
        {
            Span<RingContact> contacts = stackalloc RingContact[State.Contenders.Count];
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                contacts[i] = new RingContact(c.Id, c.X, c.Z, c.IsGroundedActive, c.Y, c.Grid.Spec.HalfHeight, MatchRules.GetRideHeight(c.Grid.Spec));
            }
            State.Spectators.UpdateClearance(contacts, FixedDt, HasSpectatorLos);

            int reqCount = State.Spectators.StepEscalation(FixedDt, contacts, _reinforcementScratch);
            for (int i = 0; i < reqCount; i++)
            {
                MaterializeReinforcement(in _reinforcementScratch[i]);
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (s.Alive && s.Stance != SpectatorStance.Neutral && !s.BroadcastWakeupEmitted && s.TargetContenderId.HasValue)
                {
                    s.BroadcastWakeupEmitted = true;
                    if (s.Stance == SpectatorStance.Provoked)
                    {
                        if (s.Tier == SpectatorTier.Tourist)
                        {
                            State.Broadcast.EmitTouristPull(State.Time, s.TargetContenderId.Value);
                        }
                        else if (s.Tier == SpectatorTier.Exemplar)
                        {
                            State.Broadcast.EmitExemplarWakeup(State.Time, s.TargetContenderId.Value);
                        }
                    }
                    else if (s.Tier == SpectatorTier.Patron)
                    {
                        State.Broadcast.EmitPatronClearance(State.Time, s.TargetContenderId.Value);
                    }
                }
                else if (s.Stance == SpectatorStance.Neutral)
                {
                    s.BroadcastWakeupEmitted = false;
                }
            }
        }

        private void MaterializeReinforcement(in ReinforcementRequest req)
        {
            if ((uint)req.ContenderId >= (uint)State.Contenders.Count ||
                (uint)req.SlotIndex >= (uint)State.Spectators.Spectators.Count)
            {
                return;
            }

            var ring = State.Spectators;
            var contender = State.Contenders[req.ContenderId];
            int newId = ring.AllocateNextSpectatorId();
            int serial = newId - 1000;

            ulong hash = unchecked((ulong)(uint)State.Seed * 0x9E3779B97F4A7C15UL)
                       ^ unchecked((ulong)(uint)serial * 0xBF58476D1CE4E5B9UL);
            hash = (hash ^ (hash >> 30)) * 0xBF58476D1CE4E5B9UL;
            hash = (hash ^ (hash >> 27)) * 0x94D049BB133111EBUL;
            hash ^= hash >> 31;
            float ringOffset = 25f + (float)((hash & 0xFFFFFFUL) / (double)0x1000000UL) * 50f;

            float baseAngle = MathF.Atan2(contender.Z - ring.SafeCenterZ, contender.X - ring.SafeCenterX);
            float perimeterR = ring.SafeRadius + ringOffset;
            var mobility = req.Chassis.Mobility;

            const float minContenderClearanceSq = 80f * 80f;
            const int halfSteps = 36;
            const float stepRad = MathF.Tau / 72f;
            float bound = MathF.Max(20f, State.Terrain.MapHalfExtent - 4f);

            bool foundFull = false;
            bool foundPassable = false;
            float chosenAngle = baseAngle;
            float chosenX = ring.SafeCenterX + MathF.Cos(baseAngle) * perimeterR;
            float chosenZ = ring.SafeCenterZ + MathF.Sin(baseAngle) * perimeterR;
            float fallbackX = chosenX;
            float fallbackZ = chosenZ;
            float fallbackAngle = baseAngle;

            for (int s = 0; s <= halfSteps && !foundFull; s++)
            {
                int dirCount = s == 0 || s == halfSteps ? 1 : 2;
                for (int d = 0; d < dirCount; d++)
                {
                    float ang = baseAngle + (d == 0 ? s : -s) * stepRad;
                    float cx = ring.SafeCenterX + MathF.Cos(ang) * perimeterR;
                    float cz = ring.SafeCenterZ + MathF.Sin(ang) * perimeterR;
                    if (mobility == MobilityKind.Vtol)
                    {
                        if (MathF.Abs(cx) > bound || MathF.Abs(cz) > bound)
                        {
                            continue;
                        }
                    }
                    else if (!Core.Navigation.GroundTraversal.IsOpen(State, cx, cz) ||
                             !State.Nav.IsInGiantComponent(State.Nav.WorldToCellIndex(cx, cz), mobility))
                    {
                        continue;
                    }

                    if (!foundPassable)
                    {
                        foundPassable = true;
                        fallbackX = cx;
                        fallbackZ = cz;
                        fallbackAngle = ang;
                    }

                    bool clearOfAllContenders = true;
                    for (int cIdx = 0; cIdx < State.Contenders.Count; cIdx++)
                    {
                        var c = State.Contenders[cIdx];
                        if (!c.IsGroundedActive)
                        {
                            continue;
                        }
                        float dx = cx - c.X;
                        float dz = cz - c.Z;
                        if (dx * dx + dz * dz < minContenderClearanceSq)
                        {
                            clearOfAllContenders = false;
                            break;
                        }
                    }

                    if (clearOfAllContenders)
                    {
                        foundFull = true;
                        chosenX = cx;
                        chosenZ = cz;
                        chosenAngle = ang;
                        break;
                    }
                }
            }

            if (!foundFull)
            {
                if (foundPassable)
                {
                    chosenX = fallbackX;
                    chosenZ = fallbackZ;
                    chosenAngle = fallbackAngle;
                }
                else
                {
                    chosenX = Math.Clamp(chosenX, -bound, bound);
                    chosenZ = Math.Clamp(chosenZ, -bound, bound);
                }
            }

            var fresh = SpectatorLoadouts.CreateSpectatorState(
                newId,
                req.GearTier,
                req.Chassis,
                chosenAngle,
                ringOffset,
                State.Seed,
                serial);
            fresh.X = chosenX;
            fresh.Z = chosenZ;
            fresh.Yaw = MathF.Atan2(contender.X - chosenX, contender.Z - chosenZ);
            fresh.Stance = SpectatorStance.Cleared;
            fresh.TargetContenderId = req.ContenderId;

            int oldId = ring.Spectators[req.SlotIndex].Id;
            ring.ReplaceSlot(req.SlotIndex, fresh, allowReplaceAlive: req.RetiresAliveSlot);
            ResetSpectatorSlotRuntime(req.SlotIndex, fresh, previousSpectatorId: oldId, recreateBrain: true);

            if (RecordStepEvents)
            {
                var moduleIds = new string[fresh.Grid.Mounted.Count];
                var mounted = new List<MountedSlotDto>(fresh.Grid.Mounted.Count);
                for (int m = 0; m < fresh.Grid.Mounted.Count; m++)
                {
                    var mod = fresh.Grid.Mounted[m];
                    moduleIds[m] = mod.Spec.Id;
                    mounted.Add(new MountedSlotDto
                    {
                        ModuleId = mod.Spec.Id,
                        HardpointId = mod.HardpointId,
                        FireGroupMask = mod.FireGroupMask
                    });
                }
                _stepEvents.Add(new SpectatorReinforcedEvent
                {
                    SpectatorId = fresh.Id,
                    SlotIndex = req.SlotIndex,
                    Tier = (byte)fresh.Tier,
                    ChassisId = fresh.Grid.Spec.Id,
                    ModuleIds = moduleIds,
                    X = fresh.X,
                    Y = fresh.Y,
                    Z = fresh.Z,
                    Yaw = fresh.Yaw,
                    TargetContenderId = req.ContenderId,
                    Mounted = mounted,
                    VelX = fresh.VelX,
                    VelY = fresh.VelY,
                    VelZ = fresh.VelZ,
                    Stance = (byte)fresh.Stance,
                    InPvs = true
                });
            }
        }

        private bool HasSpectatorLos(SpectatorState spec, RingContact target)
        {
            if (ForceNoSpectatorLosForTest)
            {
                return false;
            }
            float dx = target.X - spec.X;
            float dz = target.Z - spec.Z;
            if (dx * dx + dz * dz > 550f * 550f)
            {
                return false;
            }
            return HasLineOfSight(
                spec.X, MatchRules.GetObserverEyeY(spec.Y, spec.Grid.Spec), spec.Z,
                target.X, MatchRules.GetTargetAimY(target.Y, target.HalfHeight, target.RideHeight), target.Z);
        }

        public static void StepContenderPhysicsDrive(
            ContenderState c,
            Box3DSoaWorld world,
            Box3DSoaBodyHandle body,
            TerrainField terrain,
            ArenaMapKind mapKind,
            WalkerState? walker,
            float dt,
            bool injectEngineHeat,
            SionStreetCatalog? streets = null,
            SionCityDestructionState? sionCity = null,
            SionMapData? sionMap = null)
        {
            var view = world.View;
            int lane = body.Lane;
            float mass = view.Mass[lane];
            if (mass <= 0f)
            {
                return;
            }

            if (c.Grid.Spec.IsVtol)
            {
                var pos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
                var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                var vel = new Vector3(view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
                var angVel = new Vector3(view.AngularVelocityX[lane], view.AngularVelocityY[lane], view.AngularVelocityZ[lane]);
                c.IsScrambling = false;
                c.DriveGearSign = 0;
                c.DriveReversalHoldTimer = 0f;
                c.DriveIdleSettleTimer = 0f;
                c.DriveDriftSnapTimer = 0f;
                float targetHoverAltY = c.TargetHoverAltY;
                ApplyVtolFlightDrive(
                    c.Grid,
                    c.ThrottleCmd,
                    c.SteerCmd,
                    c.VerticalThrottleCmd,
                    c.BrakeCmd,
                    c.AimX,
                    c.AimZ,
                    ref targetHoverAltY,
                    lane,
                    mass,
                    pos,
                    q,
                    vel,
                    angVel,
                    view,
                    dt,
                    injectEngineHeat);
                c.TargetHoverAltY = targetHoverAltY;
                return;
            }

            bool isScrambling = c.IsScrambling;
            sbyte gearSign = c.DriveGearSign;
            float revHold = c.DriveReversalHoldTimer;
            float idleSettle = c.DriveIdleSettleTimer;
            float driftSnap = c.DriveDriftSnapTimer;

            StepChassisPhysicsDrive(
                c.Grid,
                c.IsGroundedActive,
                c.ThrottleCmd,
                c.SteerCmd,
                c.VerticalThrottleCmd,
                c.BrakeCmd,
                ref isScrambling,
                ref gearSign,
                ref revHold,
                ref idleSettle,
                ref driftSnap,
                world,
                body,
                terrain,
                mapKind,
                walker,
                dt,
                injectEngineHeat,
                allowWalkerStaticSweep: true,
                streets,
                sionMap);

            c.IsScrambling = isScrambling;
            c.DriveGearSign = gearSign;
            c.DriveReversalHoldTimer = revHold;
            c.DriveIdleSettleTimer = idleSettle;
            c.DriveDriftSnapTimer = driftSnap;
        }

        private static void StepChassisPhysicsDrive(
            ChassisGrid grid,
            bool isGroundedActive,
            float throttleCmd,
            float steerCmd,
            float verticalThrottleCmd,
            bool brakeCmd,
            ref bool isScrambling,
            ref sbyte driveGearSign,
            ref float driveReversalHoldTimer,
            ref float driveIdleSettleTimer,
            ref float driveDriftSnapTimer,
            Box3DSoaWorld world,
            Box3DSoaBodyHandle body,
            TerrainField terrain,
            ArenaMapKind mapKind,
            WalkerState? walker,
            float dt,
            bool injectEngineHeat,
            bool allowWalkerStaticSweep,
            SionStreetCatalog? streets = null,
            SionMapData? sionMap = null)
        {
            var view = world.View;
            int lane = body.Lane;
            float mass = view.Mass[lane];
            if (mass <= 0f)
            {
                return;
            }

            var pos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
            var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
            var vel = new Vector3(view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
            var angVel = new Vector3(view.AngularVelocityX[lane], view.AngularVelocityY[lane], view.AngularVelocityZ[lane]);

            bool isWadingWater = MatchState.IsPointWadingInWater(
                sionMap, terrain, grid.Spec, pos.X, pos.Y, pos.Z, isGroundedActive);

            bool scrambleCmd = ContenderScramble.IsScrambleCommanded(
                grid.Spec, verticalThrottleCmd, throttleCmd, steerCmd);

            if (grid.Spec.IsWalker && walker is not null)
            {
                var wFwd = Vector3.Transform(Vector3.UnitZ, q);
                wFwd.Y = 0f;
                wFwd = wFwd.LengthSquared() < 1e-4f ? Vector3.UnitZ : Vector3.Normalize(wFwd);
                float wMaxSpeed = MathF.Max(4f, grid.Spec.MaxSpeed) * grid.LegIntegrity * grid.ComputeEngineSpeedFactor() *
                    (isWadingWater ? MatchRules.WaterWadingWalkerSpeedScale : 1f);
                Vector3 desiredHorizVel = wFwd * (throttleCmd * wMaxSpeed);
                float horizSpeed = MathF.Sqrt(vel.X * vel.X + vel.Z * vel.Z);
                float wTargetYawVel = MatchRules.ComputeWalkerTargetYawRate(
                    grid.Spec,
                    horizSpeed,
                    steerCmd,
                    grid.ComputeTurnRate(),
                    gripScale: 1f,
                    isScrambling: walker.IsScrambling);

                WalkerLocomotion.PreStepWalker(
                    walker, grid, terrain, world, body, mass,
                    desiredHorizVel, wTargetYawVel, brakeCmd, dt,
                    allowStaticWorldSweep: allowWalkerStaticSweep,
                    scrambleCommanded: scrambleCmd);

                bool walkerScrambling = walker.IsScrambling;
                isScrambling = walkerScrambling;
                driveGearSign = 0;
                driveReversalHoldTimer = 0f;
                driveIdleSettleTimer = 0f;

                if (injectEngineHeat && (MathF.Abs(throttleCmd) > 0.05f || walkerScrambling))
                {
                    bool walkerClimbActive = ContenderScramble.IsClimbDriveActive(grid.Spec, walkerScrambling, throttleCmd);
                    float heatMult = ContenderScramble.ComputeEngineHeatMultiplier(grid.Spec, walkerScrambling, throttleCmd);
                    if (!walkerClimbActive)
                    {
                        heatMult *= ContenderScramble.NormalCruiseEngineHeatScale;
                    }
                    for (int m = 0; m < grid.Mounted.Count; m++)
                    {
                        var mod = grid.Mounted[m];
                        if (mod.Spec.Kind == HardpointKind.Engine && mod.Spec.HeatOutput > 0f)
                        {
                            grid.InjectHardpointHeat(mod.HardpointId, mod.Spec.HeatOutput * heatMult * dt);
                        }
                    }
                }
                return;
            }

            float horizSpdNow = MathF.Sqrt(vel.X * vel.X + vel.Z * vel.Z);
            sbyte rawWantSign = MathF.Abs(throttleCmd) > 0.05f ? (sbyte)(throttleCmd > 0f ? 1 : -1) : (sbyte)0;
            bool opposingGear = driveGearSign != 0 && rawWantSign == -driveGearSign;
            Vector3 probeFwd = Vector3.Transform(Vector3.UnitZ, q);
            probeFwd.Y = 0f;
            if (probeFwd.LengthSquared() > 1e-4f) probeFwd = Vector3.Normalize(probeFwd);
            else probeFwd = Vector3.UnitZ;
            float probeOff = MathF.Min(2.4f, grid.Spec.HalfLength);
            var (_, nyC, _) = terrain.SampleNormal(pos.X, pos.Z);
            var (_, nyF, _) = terrain.SampleNormal(pos.X + probeFwd.X * probeOff, pos.Z + probeFwd.Z * probeOff);
            var (_, nyB, _) = terrain.SampleNormal(pos.X - probeFwd.X * probeOff, pos.Z - probeFwd.Z * probeOff);
            bool onSteepBank = nyC < 0.85f || nyF < 0.85f || nyB < 0.85f;
            bool flatScrambleReversalBlocked = opposingGear && !onSteepBank;
            bool lowSpeedForScramble = !flatScrambleReversalBlocked &&
                                       ((isScrambling && horizSpdNow <= 3.25f) ||
                                        horizSpdNow <= 2.50f);
            bool scramblePermitted = scrambleCmd && lowSpeedForScramble && driveReversalHoldTimer <= 0f;

            ComputeTerrainSupport(
                pos, q, vel, angVel, mass, grid.Spec, terrain, mapKind, dt,
                out Vector3 supportForce,
                out Vector3 supportTorque,
                out Vector3 terrainNormal,
                out int groundedCorners,
                world,
                streets,
                scrambleCommanded: scramblePermitted,
                selfLane: lane,
                out bool bellyContact);

            bool scrambleActive = scramblePermitted && isGroundedActive && (groundedCorners > 0 || bellyContact);
            isScrambling = scrambleActive;

            var forward = Vector3.Transform(Vector3.UnitZ, q);
            forward.Y = 0f;
            if (forward.LengthSquared() < 1e-4f) forward = Vector3.UnitZ;
            else forward = Vector3.Normalize(forward);

            var right = Vector3.Cross(forward, Vector3.UnitY);
            var up = Vector3.Transform(Vector3.UnitY, q);

            Vector3 driveForward = forward;
            Vector3 driveRight = right;
            if (groundedCorners > 0 || bellyContact)
            {
                Vector3 fSlope = forward - terrainNormal * Vector3.Dot(forward, terrainNormal);
                if (fSlope.LengthSquared() > 1e-4f) driveForward = Vector3.Normalize(fSlope);
                Vector3 rSlope = right - terrainNormal * Vector3.Dot(right, terrainNormal);
                if (rSlope.LengthSquared() > 1e-4f) driveRight = Vector3.Normalize(rSlope);
            }

            bool isTracked = grid.Spec.Mobility == MobilityKind.Tracked;
            float thrust = grid.ComputeDriveThrust();
            float wadingSpeedScale = isWadingWater
                ? (isTracked ? MatchRules.WaterWadingTrackedSpeedScale : MatchRules.WaterWadingWheeledSpeedScale)
                : 1f;
            float maxSpeed = MathF.Max(4f, grid.Spec.MaxSpeed) * grid.ComputeEngineSpeedFactor() * wadingSpeedScale;
            float reverseMaxSpeed = MatchRules.GetGroundReverseMaxSpeed(grid.Spec, maxSpeed);
            float forwardSpeed = Vector3.Dot(vel, driveForward);
            float driveThrottleCmd = throttleCmd < 0f
                ? throttleCmd * (reverseMaxSpeed / maxSpeed)
                : throttleCmd;
            float lateralSpeed = Vector3.Dot(vel, driveRight);
            float gripScale = ContenderScramble.ComputeGroundDriveGripScale(grid.Spec.Mobility, groundedCorners, bellyContact);

            Vector3 force = supportForce;
            Vector3 effectiveDriveFwd = driveForward;
            float cliffGuardNy = scrambleActive
                ? ContenderScramble.GroundDriveMaxSlopeNormalY
                : (isTracked ? ContenderScramble.TrackedNormalDriveCliffGuardNy : ContenderScramble.NormalGroundDriveCliffGuardNy);
            bool blockedBySteepCliff = false;
            float lipReach = ContenderScramble.ComputeGroundDriveLipReach(grid.Spec);
            float normalLipReach = ContenderScramble.ComputeNormalDriveLipReach(grid.Spec);
            float chassisBottomY = pos.Y - grid.Spec.HalfHeight;
            float driveSign = MathF.Abs(throttleCmd) > ContenderScramble.CommandThrottleThreshold ? MathF.Sign(throttleCmd) : 1f;

            if ((groundedCorners > 0 || bellyContact) && terrainNormal.Y < cliffGuardNy)
            {
                Vector3 cliffHoriz = new Vector3(terrainNormal.X, 0f, terrainNormal.Z);
                if (cliffHoriz.LengthSquared() > 1e-4f)
                {
                    cliffHoriz = Vector3.Normalize(cliffHoriz);
                    float intoCliff = Vector3.Dot(effectiveDriveFwd * driveSign, cliffHoriz);
                    if (intoCliff < 0f &&
                        !(MathF.Abs(throttleCmd) > ContenderScramble.CommandThrottleThreshold &&
                          IsShortClimbableLipAhead(
                              terrain, pos, forward * driveSign, chassisBottomY,
                              scrambleActive ? lipReach : normalLipReach,
                              grid.Spec.HalfLength * 0.55f,
                              requireUpwardLip: !scrambleActive && groundedCorners > 0)))
                    {
                        float fwdInto = Vector3.Dot(effectiveDriveFwd, cliffHoriz);
                        effectiveDriveFwd -= cliffHoriz * fwdInto;
                        effectiveDriveFwd.Y = MathF.Min(effectiveDriveFwd.Y, 0.25f);
                        blockedBySteepCliff = true;
                    }
                }
            }

            Vector3 rightingNormal = terrainNormal;
            if ((scrambleActive || isTracked) && MathF.Abs(throttleCmd) > ContenderScramble.CommandThrottleThreshold && !blockedBySteepCliff)
            {
                Vector3 probeDir = forward * driveSign;
                float axleDist = grid.Spec.HalfLength * 0.85f;
                float bumperDist = grid.Spec.HalfLength + 0.45f;
                float aheadMinNy = scrambleActive
                    ? ContenderScramble.GroundDriveMaxSlopeNormalY
                    : ContenderScramble.TrackedNormalDriveCliffGuardNy;
                float aheadLipReach = scrambleActive ? lipReach : normalLipReach;
                Vector3? bestAheadClimbN = null;

                for (int pIdx = 0; pIdx < 2; pIdx++)
                {
                    float d = pIdx == 0 ? axleDist : bumperDist;
                    float px = pos.X + probeDir.X * d;
                    float pz = pos.Z + probeDir.Z * d;
                    var (anx, any, anz) = terrain.SampleNormal(px, pz);
                    Vector3 aheadTerrN = new(anx, any, anz);
                    if (aheadTerrN.LengthSquared() <= 1e-4f) continue;
                    aheadTerrN = Vector3.Normalize(aheadTerrN);
                    Vector3 cliffHoriz = new Vector3(aheadTerrN.X, 0f, aheadTerrN.Z);
                    bool facesAgainstDrive = cliffHoriz.LengthSquared() > 1e-4f &&
                                             Vector3.Dot(probeDir, Vector3.Normalize(cliffHoriz)) < -0.15f;
                    if (isTracked && facesAgainstDrive && aheadTerrN.Y < 0.94f)
                    {
                        float probeTopY = MathF.Max(pos.Y + 0.5f, chassisBottomY + aheadLipReach + 0.35f);
                        float probeDrop = MathF.Max(2.5f, (probeTopY - chassisBottomY) + 1.5f);
                        var aheadStatic = world.CastCapsuleClosest(
                            (px, probeTopY, pz),
                            0.12f,
                            0f,
                            (0f, -probeDrop, 0f),
                            ignoreLane: lane,
                            Box3DSoaQueryMask.Static);
                        if (aheadStatic.Hit &&
                            !aheadStatic.StartedSolid &&
                            IsStaticDriveSurfaceStableId(aheadStatic.StableId) &&
                            aheadStatic.Point.Y <= chassisBottomY + aheadLipReach + 0.35f)
                        {
                            Vector3 sn = new(aheadStatic.Normal.X, aheadStatic.Normal.Y, aheadStatic.Normal.Z);
                            if (sn.LengthSquared() > 1e-4f)
                            {
                                sn = Vector3.Normalize(sn);
                                if (sn.Y >= 0.50f)
                                {
                                    aheadTerrN = sn;
                                    cliffHoriz = new Vector3(aheadTerrN.X, 0f, aheadTerrN.Z);
                                    facesAgainstDrive = cliffHoriz.LengthSquared() > 1e-4f &&
                                                        Vector3.Dot(probeDir, Vector3.Normalize(cliffHoriz)) < -0.15f;
                                }
                            }
                        }
                    }
                    if (aheadTerrN.Y < aheadMinNy &&
                        facesAgainstDrive &&
                        !IsShortClimbableLipAhead(terrain, pos, probeDir, chassisBottomY, aheadLipReach, d))
                    {
                        blockedBySteepCliff = true;
                        break;
                    }
                    if (facesAgainstDrive && aheadTerrN.Y < 0.94f &&
                        (bestAheadClimbN is null || aheadTerrN.Y < bestAheadClimbN.Value.Y))
                    {
                        bestAheadClimbN = aheadTerrN;
                    }
                }

                if (!blockedBySteepCliff &&
                    bestAheadClimbN is { } climbN &&
                    climbN.Y >= aheadMinNy &&
                    (climbN.Y < terrainNormal.Y || effectiveDriveFwd.Y * driveSign < -0.02f))
                {
                    rightingNormal = climbN;
                    Vector3 fClimb = forward - climbN * Vector3.Dot(forward, climbN);
                    if (fClimb.LengthSquared() > 1e-4f)
                    {
                        effectiveDriveFwd = Vector3.Normalize(fClimb);
                        forwardSpeed = Vector3.Dot(vel, effectiveDriveFwd);
                    }
                }
            }

            float extraPitchTorque = 0f;
            float fullClutchDwell = Math.Clamp(0.14f + 0.045f * (mass / 1000f), 0.16f, 0.36f);
            if (scrambleActive)
            {
                driveReversalHoldTimer = 0f;
                if (onSteepBank)
                {
                    driveGearSign = 0;
                    driveIdleSettleTimer = 0f;
                }
                else if (rawWantSign == 0)
                {
                    if (driveGearSign != 0 && MathF.Abs(forwardSpeed) < 0.60f)
                    {
                        driveIdleSettleTimer += dt;
                        if (driveIdleSettleTimer >= fullClutchDwell)
                        {
                            driveGearSign = 0;
                            driveIdleSettleTimer = 0f;
                        }
                    }
                    else
                    {
                        driveIdleSettleTimer = 0f;
                    }
                }
                else
                {
                    driveIdleSettleTimer = 0f;
                    if (driveGearSign == 0 && forwardSpeed * rawWantSign > 0.35f)
                    {
                        driveGearSign = rawWantSign;
                    }
                }
                if (!blockedBySteepCliff && MathF.Abs(throttleCmd) > 0.05f)
                {
                    float enginePerf = grid.ComputeEngineThermalPerformance();
                    float vLowMag = ContenderScramble.ComputeGroundDriveScrambleSpeed(grid.Spec, grid.LegIntegrity, enginePerf);
                    float vLow = vLowMag * driveSign;

                    bool overSpeed = forwardSpeed * driveSign > vLowMag;
                    float neededAccel = overSpeed
                        ? (vLow - forwardSpeed) / (dt * 1.5f)
                        : (vLow - forwardSpeed) / (dt * 4f);
                    if (!overSpeed)
                    {
                        if (effectiveDriveFwd.Y * driveSign > 0f)
                        {
                            neededAccel += WalkerState.ArenaGravity * effectiveDriveFwd.Y;
                        }
                        else
                        {
                            float aheadDist = MathF.Min(grid.Spec.HalfLength * 0.95f, 2.6f);
                            Vector3 aheadDir = forward * driveSign;
                            float hHere = terrain.SampleHeight(pos.X, pos.Z);
                            float hAhead = terrain.SampleHeight(pos.X + aheadDir.X * aheadDist, pos.Z + aheadDir.Z * aheadDist);
                            if (hAhead > hHere + 0.05f)
                            {
                                float sinRise = Math.Clamp((hAhead - hHere) / MathF.Sqrt(aheadDist * aheadDist + (hAhead - hHere) * (hAhead - hHere)), 0f, 0.848f);
                                neededAccel += WalkerState.ArenaGravity * sinRise * driveSign;
                            }
                        }
                    }

                    float maxLowGearForce = MathF.Max(thrust * 2.5f, mass * (WalkerState.ArenaGravity * 1.35f + 14f));
                    float lowGearForce = Math.Clamp(mass * neededAccel, -maxLowGearForce, maxLowGearForce);
                    float lowGearGrip = MathF.Max(gripScale, 0.80f);
                    force += effectiveDriveFwd * (lowGearForce * lowGearGrip);
                    if (overSpeed)
                    {
                        float hSpd = MathF.Sqrt(vel.X * vel.X + vel.Z * vel.Z);
                        if (hSpd > vLowMag + 0.15f)
                        {
                            float excess = hSpd - vLowMag;
                            force.X -= (vel.X / hSpd) * mass * excess * 18f;
                            force.Z -= (vel.Z / hSpd) * mass * excess * 18f;
                        }
                    }

                    float vLowMagForLip = vLowMag;
                    ApplyLowLipCreepLift(
                        world, terrain, lane, grid.Spec, pos, vel, forward, driveSign,
                        lipReach, vLowMagForLip, allowRampClimb: true, mass,
                        ref force, ref extraPitchTorque);
                }
                else if (blockedBySteepCliff)
                {
                    force -= effectiveDriveFwd * (forwardSpeed * mass * 4.5f * gripScale);
                }
                else
                {
                    force += effectiveDriveFwd * (driveThrottleCmd * thrust - (thrust / maxSpeed) * forwardSpeed) * gripScale;
                }
            }
            else
            {
                sbyte wantSign = rawWantSign;
                if (driveReversalHoldTimer > 0f)
                {
                    driveReversalHoldTimer = MathF.Max(0f, driveReversalHoldTimer - dt);
                    driveIdleSettleTimer = 0f;
                    force -= new Vector3(vel.X, 0f, vel.Z) * (mass * 12f * gripScale);
                }
                else if (driveGearSign != 0 && wantSign == -driveGearSign && groundedCorners > 0)
                {
                    float vAlongGear = forwardSpeed * driveGearSign;
                    if (vAlongGear > 0.60f)
                    {
                        driveIdleSettleTimer = 0f;
                        float maxStopForce = vAlongGear * mass / dt;
                        float brakeForce = MathF.Min((thrust * 1.25f + mass * 7.5f) * gripScale, maxStopForce);
                        force -= effectiveDriveFwd * (driveGearSign * brakeForce);
                    }
                    else
                    {
                        float remDwell = MathF.Max(0f, fullClutchDwell - driveIdleSettleTimer);
                        driveIdleSettleTimer = 0f;
                        driveGearSign = 0;
                        if (remDwell > 1e-3f)
                        {
                            driveReversalHoldTimer = remDwell;
                            force -= new Vector3(vel.X, 0f, vel.Z) * (mass * 12f * gripScale);
                        }
                        else
                        {
                            force += effectiveDriveFwd * (driveThrottleCmd * thrust - (thrust / maxSpeed) * forwardSpeed) * gripScale;
                        }
                    }
                }
                else
                {
                    if (wantSign != 0)
                    {
                        if (driveGearSign == 0)
                        {
                            driveIdleSettleTimer = 0f;
                            if (forwardSpeed * wantSign > 0.75f)
                            {
                                driveGearSign = wantSign;
                            }
                        }
                        else if (driveGearSign == wantSign)
                        {
                            if (forwardSpeed * wantSign < 0.60f)
                            {
                                driveIdleSettleTimer += dt;
                                if (driveIdleSettleTimer >= fullClutchDwell)
                                {
                                    driveGearSign = 0;
                                    driveIdleSettleTimer = 0f;
                                }
                            }
                            else
                            {
                                driveIdleSettleTimer = 0f;
                            }
                        }
                    }
                    else if (driveGearSign != 0 && MathF.Abs(forwardSpeed) < 0.60f)
                    {
                        driveIdleSettleTimer += dt;
                        if (driveIdleSettleTimer >= fullClutchDwell)
                        {
                            driveGearSign = 0;
                            driveIdleSettleTimer = 0f;
                        }
                    }
                    else
                    {
                        driveIdleSettleTimer = 0f;
                    }

                    if (isTracked && blockedBySteepCliff)
                    {
                        force -= effectiveDriveFwd * (forwardSpeed * mass * 4.5f * gripScale);
                    }
                    else
                    {
                        force += effectiveDriveFwd * (driveThrottleCmd * thrust - (thrust / maxSpeed) * forwardSpeed) * gripScale;
                    }
                    if (isTracked && !blockedBySteepCliff && gripScale > 0f && MathF.Abs(throttleCmd) > ContenderScramble.CommandThrottleThreshold)
                    {
                        float tSign = MathF.Sign(throttleCmd);
                        float uphillSin = MathF.Max(0f, effectiveDriveFwd.Y * tSign);
                        float compForce = ContenderScramble.ComputeTrackedUphillTorqueCompensation(
                            mass, WalkerState.ArenaGravity, uphillSin, throttleCmd, forwardSpeed * tSign, maxSpeed);
                        if (compForce > 0f)
                        {
                            force += effectiveDriveFwd * (tSign * compForce * gripScale);
                        }
                    }
                }
            }
            bool isWheeled = grid.Spec.Mobility == MobilityKind.Wheeled;
            bool isHandbrakeDrift = MatchRules.IsWheeledHandbrakeDrifting(
                grid.Spec,
                brakeCmd,
                horizSpdNow,
                forwardSpeed,
                driveGearSign,
                throttleCmd,
                steerCmd,
                groundedCorners,
                scrambleActive);
            if (isHandbrakeDrift)
            {
                driveDriftSnapTimer = 0.28f;
                force -= driveRight * (lateralSpeed * mass * 1.50f * gripScale);
                var horizVel = new Vector3(vel.X, 0f, vel.Z);
                force -= horizVel * (mass * 0.40f * gripScale);
            }
            else
            {
                if (!isWheeled || scrambleActive || brakeCmd || throttleCmd < -0.10f)
                {
                    driveDriftSnapTimer = 0f;
                }
                else if (driveDriftSnapTimer > 0f)
                {
                    driveDriftSnapTimer = MathF.Max(0f, driveDriftSnapTimer - dt);
                }

                bool snapTraction = isWheeled &&
                                    !scrambleActive &&
                                    !brakeCmd &&
                                    driveDriftSnapTimer > 0f &&
                                    groundedCorners > 0 &&
                                    MathF.Abs(lateralSpeed) > 1.5f &&
                                    horizSpdNow > 4.0f &&
                                    throttleCmd >= -0.10f &&
                                    (driveGearSign >= 0 || forwardSpeed > -2.5f);
                float lateralDampingRate = snapTraction ? 11.5f : 8.5f;
                force -= driveRight * (lateralSpeed * mass * lateralDampingRate * gripScale);
                if (snapTraction)
                {
                    float targetExitSpeed = MathF.Min(maxSpeed, horizSpdNow * 0.95f);
                    if (forwardSpeed < targetExitSpeed)
                    {
                        float transferAccel = MathF.Min(
                            MathF.Min(MathF.Abs(lateralSpeed) * 14.0f * gripScale, 85f),
                            (targetExitSpeed - forwardSpeed) / dt);
                        force += effectiveDriveFwd * (mass * transferAccel);
                    }
                }

                if (brakeCmd && groundedCorners > 0)
                {
                    var horizVel = new Vector3(vel.X, 0f, vel.Z);
                    force -= horizVel * (mass * 7f);
                }
            }

            if (isWadingWater && (groundedCorners > 0 || bellyContact))
            {
                force.X -= vel.X * (mass * MatchRules.WaterWadingLinearDragRate);
                force.Z -= vel.Z * (mass * MatchRules.WaterWadingLinearDragRate);
            }

            bool climbDriveActive = ContenderScramble.IsClimbDriveActive(grid.Spec, scrambleActive, throttleCmd, blockedBySteepCliff);
            if (injectEngineHeat && (MathF.Abs(throttleCmd) > ContenderScramble.CommandThrottleThreshold || climbDriveActive))
            {
                float heatMult = ContenderScramble.ComputeEngineHeatMultiplier(grid.Spec, scrambleActive, throttleCmd, blockedBySteepCliff);
                if (!climbDriveActive)
                {
                    heatMult *= ContenderScramble.NormalCruiseEngineHeatScale;
                }
                for (int m = 0; m < grid.Mounted.Count; m++)
                {
                    var mod = grid.Mounted[m];
                    if (mod.Spec.Kind == HardpointKind.Engine && mod.Spec.HeatOutput > 0f)
                    {
                        grid.InjectHardpointHeat(mod.HardpointId, mod.Spec.HeatOutput * heatMult * dt);
                    }
                }
            }

            float turnRate = grid.ComputeTurnRate();

            Vector3 torque = ComputeRightingTorque(grid.Spec, q, up, angVel, mass, rightingNormal, supportTorque, terrainBlend: 0.85f);
            if (MathF.Abs(extraPitchTorque) > 1e-3f)
            {
                torque += right * extraPitchTorque;
            }
            float uprightScale = Math.Clamp((up.Y - 0.15f) / 0.35f, 0f, 1f);
            bool hasGroundYawSupport = groundedCorners > 0 || bellyContact;
            float yawGroundScale = hasGroundYawSupport ? uprightScale : 0f;
            if (yawGroundScale > 0f)
            {
                float effectiveTurnRate = scrambleActive ? turnRate * 0.75f : turnRate;
                float lowGearBoost = (scrambleActive && !blockedBySteepCliff) ? 1.75f : 1.0f;
                float yawTorque;
                if (isWheeled)
                {
                    float steerForwardSpeed = (throttleCmd > 0.10f && driveGearSign > 0 && forwardSpeed < 0f && forwardSpeed > -1.25f)
                        ? 0f
                        : forwardSpeed;
                    float targetYawVel = isHandbrakeDrift
                        ? MatchRules.ComputeWheeledDriftTargetYawRate(grid.Spec, steerCmd, effectiveTurnRate, gripScale)
                        : MatchRules.ComputeWheeledTargetYawRate(grid.Spec, steerForwardSpeed, steerCmd, effectiveTurnRate, gripScale);
                    yawTorque = ComputeMassScaledYawTorqueForTarget(
                        mass,
                        effectiveTurnRate,
                        targetYawVel,
                        angVel.Y,
                        view.Size0[lane],
                        view.Size2[lane],
                        lowGearTorqueBoost: isHandbrakeDrift ? 1.35f : lowGearBoost);
                }
                else
                {
                    yawTorque = ComputeMassScaledYawTorque(
                        mass,
                        effectiveTurnRate,
                        steerCmd,
                        angVel.Y,
                        view.Size0[lane],
                        view.Size2[lane],
                        lowGearTorqueBoost: lowGearBoost);
                }
                torque.Y = yawTorque * yawGroundScale;
            }
            else
            {
                float hxYaw = view.Size0[lane];
                float hzYaw = view.Size2[lane];
                float iy = mass * (hxYaw * hxYaw + hzYaw * hzYaw) / 3f;
                torque.Y = -iy * Math.Clamp(angVel.Y * 2.0f, -6f, 6f);
            }

            view.ForceX[lane] = force.X;
            view.ForceY[lane] = force.Y;
            view.ForceZ[lane] = force.Z;
            view.TorqueX[lane] = torque.X;
            view.TorqueY[lane] = torque.Y;
            view.TorqueZ[lane] = torque.Z;
        }

        private static void ApplyLowLipCreepLift(
            Box3DSoaWorld world,
            TerrainField terrain,
            int lane,
            ChassisSpec spec,
            Vector3 pos,
            Vector3 vel,
            Vector3 forward,
            float driveSign,
            float maxLipReach,
            float vLowMag,
            bool allowRampClimb,
            float mass,
            ref Vector3 force,
            ref float extraPitchTorque)
        {
            Vector3 noseDir = forward * driveSign;
            float bumperProbeR = allowRampClimb
                ? MathF.Min(0.45f, spec.HalfHeight * 0.45f)
                : MathF.Min(0.42f, spec.HalfHeight * 0.42f);
            float footY = pos.Y - spec.HalfHeight;
            Vector3 bumperOrigin = allowRampClimb
                ? pos + noseDir * (spec.HalfLength * 0.50f) - new Vector3(0f, spec.HalfHeight * 0.30f, 0f)
                : new Vector3(
                    pos.X + noseDir.X * (spec.HalfLength * 0.50f),
                    footY + bumperProbeR + 0.08f,
                    pos.Z + noseDir.Z * (spec.HalfLength * 0.50f));
            var bumperHit = world.CastCapsuleClosest(
                (bumperOrigin.X, bumperOrigin.Y, bumperOrigin.Z),
                bumperProbeR,
                0f,
                (noseDir.X * (spec.HalfLength * 0.70f + 0.45f), 0f, noseDir.Z * (spec.HalfLength * 0.70f + 0.45f)),
                ignoreLane: lane,
                Box3DSoaQueryMask.Static);
            if (!bumperHit.Hit ||
                bumperHit.StableId == GroundStableId ||
                Box3DPhysicsTileSync.IsTreeTileStableId(bumperHit.StableId) ||
                bumperHit.Normal.Y >= 0.78f)
            {
                return;
            }

            bool climbableRampContact = allowRampClimb && bumperHit.Normal.Y >= ContenderScramble.GroundDriveMaxSlopeNormalY;
            bool shelfOk = false;
            if (!climbableRampContact)
            {
                float shelfX = bumperHit.Point.X + noseDir.X * 0.45f;
                float shelfZ = bumperHit.Point.Z + noseDir.Z * 0.45f;
                float castTopY = footY + maxLipReach + 0.25f;
                float castSpan = maxLipReach + 0.45f;
                var shelfHit = world.CastCapsuleClosest(
                    (shelfX, castTopY, shelfZ),
                    0.15f,
                    0f,
                    (0f, -castSpan, 0f),
                    ignoreLane: lane,
                    Box3DSoaQueryMask.Static);
                shelfOk = shelfHit.Hit &&
                          !shelfHit.StartedSolid &&
                          shelfHit.Normal.Y >= 0.78f &&
                          (shelfHit.Point.Y - footY) > 0.15f &&
                          (shelfHit.Point.Y - footY) <= maxLipReach;
                if (!shelfOk && !shelfHit.Hit && !shelfHit.StartedSolid)
                {
                    float tShelfY = terrain.SampleHeight(shelfX, shelfZ);
                    var (_, sny, _) = terrain.SampleNormal(shelfX, shelfZ);
                    if (sny >= 0.78f && (tShelfY - footY) > 0.15f && (tShelfY - footY) <= maxLipReach)
                    {
                        shelfOk = true;
                    }
                }
            }

            if ((climbableRampContact || shelfOk) && vel.Y < 1.55f)
            {
                float targetCreepVy = climbableRampContact ? MathF.Min(1.45f, vLowMag * 0.90f) : 1.35f;
                float creepLift = Math.Clamp((targetCreepVy - vel.Y) * mass * 10f, 0f, mass * 26f);
                force.Y += creepLift;
                extraPitchTorque = -driveSign * mass * 3.5f;
            }
        }

        private static bool IsShortClimbableLipAhead(
            TerrainField terrain,
            Vector3 pos,
            Vector3 probeDir,
            float chassisBottomY,
            float lipReach,
            float startDist,
            bool requireUpwardLip = false)
        {
            float d0 = MathF.Max(0.45f, startDist);
            float h0 = terrain.SampleHeight(pos.X + probeDir.X * d0, pos.Z + probeDir.Z * d0);
            float h1 = terrain.SampleHeight(pos.X + probeDir.X * (d0 + 0.75f), pos.Z + probeDir.Z * (d0 + 0.75f));
            float h2 = terrain.SampleHeight(pos.X + probeDir.X * (d0 + 1.50f), pos.Z + probeDir.Z * (d0 + 1.50f));
            float dY0 = h0 - chassisBottomY;
            float dY1 = h1 - chassisBottomY;
            float dY2 = h2 - chassisBottomY;
            if ((requireUpwardLip && MathF.Max(dY0, MathF.Max(dY1, dY2)) <= 0.05f) ||
                dY0 > lipReach + 0.15f || dY1 > lipReach + 0.25f || dY2 > lipReach + 0.35f)
            {
                return false;
            }
            var (_, ny1, _) = terrain.SampleNormal(pos.X + probeDir.X * (d0 + 0.75f), pos.Z + probeDir.Z * (d0 + 0.75f));
            var (_, ny2, _) = terrain.SampleNormal(pos.X + probeDir.X * (d0 + 1.50f), pos.Z + probeDir.Z * (d0 + 1.50f));
            return ny1 >= ContenderScramble.GroundDriveMaxSlopeNormalY ||
                   ny2 >= ContenderScramble.GroundDriveMaxSlopeNormalY ||
                   dY2 <= dY1 + 0.12f;
        }

        private static float ComputeMassScaledYawTorque(
            float mass,
            float turnRate,
            float steerCmd,
            float curAngVelY,
            float halfExtentX,
            float halfExtentZ,
            float lowGearTorqueBoost = 1.0f) =>
            ComputeMassScaledYawTorqueForTarget(
                mass,
                turnRate,
                targetYawVel: -steerCmd * turnRate,
                curAngVelY,
                halfExtentX,
                halfExtentZ,
                lowGearTorqueBoost);

        private static float ComputeMassScaledYawTorqueForTarget(
            float mass,
            float turnRate,
            float targetYawVel,
            float curAngVelY,
            float halfExtentX,
            float halfExtentZ,
            float lowGearTorqueBoost = 1.0f)
        {
            float iy = mass * (halfExtentX * halfExtentX + halfExtentZ * halfExtentZ) / 3f;
            float yawMassFactor = Math.Clamp(MathF.Pow(1400f / MathF.Max(600f, mass), 0.42f), 0.42f, 1.35f);
            bool isZeroSteer = MathF.Abs(targetYawVel) < 1e-3f;
            bool isReversing = !isZeroSteer && curAngVelY * targetYawVel < -0.05f;
            float maxYawAccel = Math.Clamp(turnRate * (4.1f * yawMassFactor), 5.5f, 26.0f) * lowGearTorqueBoost;
            float gain = isZeroSteer
                ? 26.0f * Math.Clamp(yawMassFactor, 1.0f, 1.25f)
                : (isReversing ? 16.0f : 13.5f) * yawMassFactor * lowGearTorqueBoost;
            float maxAlpha = isZeroSteer ? maxYawAccel * 1.45f : (isReversing ? maxYawAccel * 1.15f : maxYawAccel);
            float desiredAlpha = (targetYawVel - curAngVelY) * gain;
            return iy * Math.Clamp(desiredAlpha, -maxAlpha, maxAlpha);
        }

        private void PreStepVehicleTreeTrampleSweep()
        {
            if (State.SionTrees is not { } trees || trees.Catalog.Count == 0)
            {
                return;
            }

            bool anySnapped = false;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive || c.Grid.Spec.IsVtol || c.TouchdownOnRoof ||
                    !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }
                if (SweepEntityTreeTrample(handle, c.Grid.Spec, trees))
                {
                    anySnapped = true;
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || s.Grid.Spec.IsVtol ||
                    _sleepingSpectatorWalkers.Contains(s.Id) ||
                    !_spectatorBodies.TryGetValue(s.Id, out var handle))
                {
                    continue;
                }
                if (SweepEntityTreeTrample(handle, s.Grid.Spec, trees))
                {
                    anySnapped = true;
                }
            }

            if (anySnapped && _world.FreeBodySlots < 16)
            {
                _tileSync.EvictExcessDistantTilesIfLowSlots(_world, minFreeSlots: 32, maxEvict: 4);
            }
        }

        private bool SweepEntityTreeTrample(Box3DSoaBodyHandle handle, ChassisSpec spec, SionTreeDestructionState trees)
        {
            var view = _world.View;
            int lane = handle.Lane;
            float px = view.PositionX[lane];
            float py = view.PositionY[lane];
            float pz = view.PositionZ[lane];
            float groundY = State.Terrain.SampleHeight(px, pz);
            if (py - spec.HalfHeight > groundY + 3.5f)
            {
                return false;
            }

            float vx = view.VelocityX[lane];
            float vz = view.VelocityZ[lane];
            float wRad;
            if (spec.IsWalker)
            {
                WalkerLocomotion.GetWalkerCapsuleParams(spec, out float capR, out _);
                wRad = capR + 0.15f;
            }
            else
            {
                wRad = MathF.Max(spec.HalfWidth, spec.HalfLength);
            }

            _treeEventsScratch.Clear();
            var res = trees.ApplyWalkerTrample(
                px, pz, wRad, spec.MassKg, vx, vz, FixedDt,
                _treeEventsScratch, State.Time);
            if (_treeEventsScratch.Count > 0)
            {
                EmitTreeStateEvents(_treeEventsScratch);
            }
            if (res.SnappedCount > 0)
            {
                _world.SetBodyMotion(
                    handle,
                    linearVelocity: (vx * res.SpeedRetention, view.VelocityY[lane], vz * res.SpeedRetention));
                return true;
            }
            return false;
        }

        private void PreStepCuratedPropTrampleSweep()
        {
            if (State.SionCuratedProps is not { } props || !props.HasAnyProps)
            {
                return;
            }

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive || c.Grid.Spec.IsVtol ||
                    !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }
                SweepEntityCuratedPropTrample(handle, c.Grid.Spec, props);
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || s.Grid.Spec.IsVtol ||
                    _sleepingSpectatorWalkers.Contains(s.Id) ||
                    !_spectatorBodies.TryGetValue(s.Id, out var handle))
                {
                    continue;
                }
                SweepEntityCuratedPropTrample(handle, s.Grid.Spec, props);
            }
        }

        private void SweepEntityCuratedPropTrample(Box3DSoaBodyHandle handle, ChassisSpec spec, SionCuratedPropDestructionState props)
        {
            var view = _world.View;
            int lane = handle.Lane;
            float px = view.PositionX[lane];
            float py = view.PositionY[lane];
            float pz = view.PositionZ[lane];
            float vx = view.VelocityX[lane];
            float vz = view.VelocityZ[lane];

            float wRad;
            if (spec.IsWalker)
            {
                WalkerLocomotion.GetWalkerCapsuleParams(spec, out float capR, out _);
                wRad = capR + 0.15f;
            }
            else
            {
                wRad = MathF.Max(spec.HalfWidth, spec.HalfLength);
            }

            float walkerMinY = py - spec.HalfHeight;
            float walkerMaxY = py + spec.HalfHeight;

            _curatedPropEventsScratch.Clear();
            var res = props.ApplyWalkerTrample(
                px, walkerMinY, walkerMaxY, pz, wRad, spec.MassKg, vx, vz, FixedDt,
                _curatedPropEventsScratch, State.Time);
            if (_curatedPropEventsScratch.Count > 0)
            {
                EmitCuratedPropStateEvents(_curatedPropEventsScratch);
            }
            if (res.DestroyedCount > 0)
            {
                _world.SetBodyMotion(
                    handle,
                    linearVelocity: (vx * res.SpeedRetention, view.VelocityY[lane], vz * res.SpeedRetention));
            }
        }

        private void ApplyPhysicsDrives()
        {
            var view = _world.View;

            // Contenders
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive || !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }

                WalkerState? ws = null;
                if (c.Grid.Spec.IsWalker && !_contenderWalkers.TryGetValue(c.Id, out ws))
                {
                    int lane = handle.Lane;
                    float mass = view.Mass[lane];
                    if (mass <= 0f) continue;
                    ws = new WalkerState(c.Grid.Spec);
                    ws.InitializePose(
                        new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]),
                        new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]),
                        mass,
                        State.Terrain,
                        _world,
                        lane);
                    _contenderWalkers[c.Id] = ws;
                }

                StepContenderPhysicsDrive(c, _world, handle, State.Terrain, State.MapKind, ws, FixedDt, injectEngineHeat: true, State.SionMap?.Streets, State.SionCity, State.SionMap);
            }

            // Spectators (unified Cut 25 StepChassisPhysicsDrive + zero-cost settled Neutral sleep)
            _sleepingSpectatorWalkers.Clear();
            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || !_spectatorBodies.TryGetValue(s.Id, out var handle))
                {
                    continue;
                }

                int lane = handle.Lane;
                float mass = view.Mass[lane];
                if (mass <= 0f)
                {
                    continue;
                }

                var pos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
                var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                var vel = new Vector3(view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
                var angVel = new Vector3(view.AngularVelocityX[lane], view.AngularVelocityY[lane], view.AngularVelocityZ[lane]);
                var up = Vector3.Transform(Vector3.UnitY, q);

                WalkerState? ws = null;
                if (s.Grid.Spec.IsWalker && !_spectatorWalkers.TryGetValue(s.Id, out ws))
                {
                    ws = new WalkerState(s.Grid.Spec);
                    ws.InitializePose(pos, q, mass, State.Terrain, _world, lane);
                    _spectatorWalkers[s.Id] = ws;
                }

                bool pendingRingReplan = (uint)i < (uint)_specPendingRingReplan.Length && _specPendingRingReplan[i];
                bool brainHoldingPerch = s.Stance == SpectatorStance.Neutral &&
                    s.Tier != SpectatorTier.Tourist &&
                    !pendingRingReplan &&
                    s.BrakeCmd &&
                    MathF.Abs(s.ThrottleCmd) < 0.05f &&
                    MathF.Abs(s.SteerCmd) < 0.05f &&
                    (uint)i < (uint)_specHasCachedDecision.Length &&
                    _specHasCachedDecision[i];

                bool settledBody = !s.Grid.Spec.IsVtol &&
                    brainHoldingPerch &&
                    vel.LengthSquared() < 0.04f &&
                    angVel.LengthSquared() < 0.04f &&
                    up.Y > 0.72f &&
                    (!s.Grid.Spec.IsWalker || (ws is not null && ws.Grounded && !ws.PreStepHadUpwardImpulse));

                if (settledBody)
                {
                    bool residentSionHf = (State.Terrain.IsHeightmapMode || State.Terrain.IsTinMode) &&
                        _tileSync.HasResidentHeightfieldAt(State.Terrain, pos.X, pos.Z);

                    if (residentSionHf)
                    {
                        view.ForceX[lane] = 0f;
                        view.ForceY[lane] = 0f;
                        view.ForceZ[lane] = 0f;
                        view.TorqueX[lane] = 0f;
                        view.TorqueY[lane] = 0f;
                        view.TorqueZ[lane] = 0f;
                    }
                    else
                    {
                        view.ForceX[lane] = -vel.X * (mass * 8f);
                        view.ForceY[lane] = -mass * _world.Gravity.Y - vel.Y * (mass * 12f);
                        view.ForceZ[lane] = -vel.Z * (mass * 8f);
                        view.TorqueX[lane] = -angVel.X * (mass * 4f);
                        view.TorqueY[lane] = -angVel.Y * (mass * 4f);
                        view.TorqueZ[lane] = -angVel.Z * (mass * 4f);
                    }

                    _sleepingSpectatorWalkers.Add(s.Id);
                    if ((uint)i < (uint)_specAiSleeping.Length && !_specAiSleeping[i])
                    {
                        _specAiSleeping[i] = true;
                        _specSleepSafeRadius[i] = State.Spectators.SafeRadius;
                    }
                    s.NeutralAnchorX = pos.X;
                    s.NeutralAnchorZ = pos.Z;
                    s.NeutralAnchorSafeRadius = State.Spectators.SafeRadius;
                    s.HasNeutralAnchor = true;
                    s.IsScrambling = false;
                    continue;
                }

                if ((uint)i < (uint)_specAiSleeping.Length)
                {
                    _specAiSleeping[i] = false;
                }

                bool allowSpecStaticSweep = s.Stance != SpectatorStance.Neutral ||
                    _tileSync.HasResidentFloorOrBuildingNear(State.Terrain, pos.X, pos.Z);
                bool injectHeat = s.Stance != SpectatorStance.Neutral;

                if (s.Grid.Spec.IsVtol)
                {
                    s.IsScrambling = false;
                    s.DriveGearSign = 0;
                    s.DriveReversalHoldTimer = 0f;
                    s.DriveIdleSettleTimer = 0f;
                    s.DriveDriftSnapTimer = 0f;
                    float targetHoverAltY = s.TargetHoverAltY;
                    ApplyVtolFlightDrive(
                        s.Grid,
                        s.ThrottleCmd,
                        s.SteerCmd,
                        s.VerticalThrottleCmd,
                        s.BrakeCmd,
                        s.AimX,
                        s.AimZ,
                        ref targetHoverAltY,
                        lane,
                        mass,
                        pos,
                        q,
                        vel,
                        angVel,
                        view,
                        FixedDt,
                        injectHeat);
                    s.TargetHoverAltY = targetHoverAltY;
                    continue;
                }

                bool isScrambling = s.IsScrambling;
                sbyte gearSign = s.DriveGearSign;
                float revHold = s.DriveReversalHoldTimer;
                float idleSettle = s.DriveIdleSettleTimer;
                float driftSnap = s.DriveDriftSnapTimer;

                StepChassisPhysicsDrive(
                    s.Grid,
                    isGroundedActive: true,
                    s.ThrottleCmd,
                    s.SteerCmd,
                    s.VerticalThrottleCmd,
                    s.BrakeCmd,
                    ref isScrambling,
                    ref gearSign,
                    ref revHold,
                    ref idleSettle,
                    ref driftSnap,
                    _world,
                    handle,
                    State.Terrain,
                    State.MapKind,
                    ws,
                    FixedDt,
                    injectEngineHeat: injectHeat,
                    allowWalkerStaticSweep: allowSpecStaticSweep,
                    State.SionMap?.Streets,
                    State.SionMap);

                s.IsScrambling = isScrambling;
                s.DriveGearSign = gearSign;
                s.DriveReversalHoldTimer = revHold;
                s.DriveIdleSettleTimer = idleSettle;
                s.DriveDriftSnapTimer = driftSnap;
            }
        }

        public static void EnforceGroundAndIntactBuildingContainmentForBody(
            Box3DSoaWorld world,
            Box3DSoaBodyHandle handle,
            ChassisSpec spec,
            TerrainField terrain,
            SionCityDestructionState? sionCity,
            WalkerState? walker,
            bool hasResidentHeightfield,
            bool allowStaticFloorClamp)
        {
            var view = world.View;
            int lane = handle.Lane;
            float px = view.PositionX[lane];
            float py = view.PositionY[lane];
            float pz = view.PositionZ[lane];
            float vx = view.VelocityX[lane];
            float vy = view.VelocityY[lane];
            float vz = view.VelocityZ[lane];
            float physHalfH = GetPhysicsHalfHeight(spec);
            bool modified = false;

            bool isHeightmap = terrain.IsHeightmapMode || terrain.IsTinMode;
            if (!isHeightmap)
            {
                if (spec.IsVtol)
                {
                    var q = new Quaternion(
                        view.RotationX[lane],
                        view.RotationY[lane],
                        view.RotationZ[lane],
                        view.RotationW[lane]);
                    var fwd = Vector3.Transform(Vector3.UnitZ, q);
                    fwd.Y = 0f;
                    fwd = fwd.LengthSquared() > 1e-4f ? Vector3.Normalize(fwd) : Vector3.UnitZ;
                    var right = Vector3.Cross(fwd, Vector3.UnitY);

                    float bottomY = py - physHalfH;
                    for (int iter = 0; iter < 3; iter++)
                    {
                        Vector2 pushSum = Vector2.Zero;
                        int wallHits = 0;
                        for (int sx = -1; sx <= 1; sx += 2)
                        {
                            for (int sz = -1; sz <= 1; sz += 2)
                            {
                                float cx = px + fwd.X * (sz * spec.HalfLength) + right.X * (sx * spec.HalfWidth);
                                float cz = pz + fwd.Z * (sz * spec.HalfLength) + right.Z * (sx * spec.HalfWidth);
                                float cornerTerrY = terrain.SampleHeight(cx, cz);
                                if (cornerTerrY > bottomY + 0.85f)
                                {
                                    var (cnx, _, cnz) = terrain.SampleNormal(cx, cz);
                                    Vector2 outDir = new(cnx, cnz);
                                    if (outDir.LengthSquared() < 1e-4f)
                                    {
                                        outDir = new Vector2(px - cx, pz - cz);
                                    }
                                    if (outDir.LengthSquared() > 1e-6f)
                                    {
                                        pushSum += Vector2.Normalize(outDir);
                                        wallHits++;
                                    }
                                }
                            }
                        }
                        if (wallHits == 0 || pushSum.LengthSquared() < 1e-6f)
                        {
                            break;
                        }
                        Vector2 pushN = Vector2.Normalize(pushSum);
                        float pushDist = 0.50f;
                        for (float d = 0.10f; d <= 1.50f; d += 0.10f)
                        {
                            bool clear = true;
                            float tx = px + pushN.X * d;
                            float tz = pz + pushN.Y * d;
                            for (int sx = -1; sx <= 1 && clear; sx += 2)
                            {
                                for (int sz = -1; sz <= 1; sz += 2)
                                {
                                    float cx = tx + fwd.X * (sz * spec.HalfLength) + right.X * (sx * spec.HalfWidth);
                                    float cz = tz + fwd.Z * (sz * spec.HalfLength) + right.Z * (sx * spec.HalfWidth);
                                    if (terrain.SampleHeight(cx, cz) > bottomY + 0.85f)
                                    {
                                        clear = false;
                                        break;
                                    }
                                }
                            }
                            if (clear)
                            {
                                pushDist = d;
                                break;
                            }
                        }
                        px += pushN.X * pushDist;
                        pz += pushN.Y * pushDist;
                        float vnHoriz = vx * pushN.X + vz * pushN.Y;
                        if (vnHoriz < 0f)
                        {
                            vx -= pushN.X * vnHoriz;
                            vz -= pushN.Y * vnHoriz;
                        }
                        modified = true;
                    }

                    float maxFloorY = terrain.SampleHeight(px, pz);
                    for (int sx = -1; sx <= 1; sx += 2)
                    {
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            float cx = px + fwd.X * (sz * spec.HalfLength) + right.X * (sx * spec.HalfWidth);
                            float cz = pz + fwd.Z * (sz * spec.HalfLength) + right.Z * (sx * spec.HalfWidth);
                            float cornerTerrY = terrain.SampleHeight(cx, cz);
                            if (cornerTerrY <= bottomY + 0.85f && cornerTerrY > maxFloorY)
                            {
                                maxFloorY = cornerTerrY;
                            }
                        }
                    }
                    if (py - physHalfH < maxFloorY)
                    {
                        py = maxFloorY + physHalfH;
                        var (nx, ny, nz) = terrain.SampleNormal(px, pz);
                        Vector3 tNorm = new(nx, ny, nz);
                        tNorm = tNorm.LengthSquared() > 1e-6f ? Vector3.Normalize(tNorm) : Vector3.UnitY;
                        float vn = vx * tNorm.X + vy * tNorm.Y + vz * tNorm.Z;
                        if (vn < 0f)
                        {
                            vx -= tNorm.X * vn;
                            vy -= tNorm.Y * vn;
                            vz -= tNorm.Z * vn;
                        }
                        if (vy < 0f)
                        {
                            vy = 0f;
                        }
                        modified = true;
                    }
                }
                else
                {
                    float terrY = terrain.SampleHeight(px, pz);
                    if (py - physHalfH < terrY - 0.04f)
                    {
                        py = terrY + physHalfH;
                        var (nx, ny, nz) = terrain.SampleNormal(px, pz);
                        Vector3 tNorm = new(nx, ny, nz);
                        tNorm = tNorm.LengthSquared() > 1e-6f ? Vector3.Normalize(tNorm) : Vector3.UnitY;
                        float vn = vx * tNorm.X + vy * tNorm.Y + vz * tNorm.Z;
                        if (vn < 0f)
                        {
                            vx -= tNorm.X * vn;
                            vy -= tNorm.Y * vn;
                            vz -= tNorm.Z * vn;
                        }
                        if (vy < 0f)
                        {
                            vy = 0f;
                        }
                        if (walker is not null)
                        {
                            walker.Grounded = true;
                            walker.IsAirborne = false;
                        }
                        modified = true;
                    }
                }
            }
            else if (!hasResidentHeightfield && (allowStaticFloorClamp || spec.IsVtol))
            {
                float minY = terrain.SampleHeight(px, pz) + spec.HalfHeight;
                if (py < minY)
                {
                    py = minY;
                    if (vy < 0f) vy = 0f;
                    modified = true;
                }
            }

            if (sionCity is not null)
            {
                float wallPad;
                if (spec.IsWalker)
                {
                    WalkerLocomotion.GetWalkerCapsuleParams(spec, out float capR, out _);
                    wallPad = capR * 0.50f;
                }
                else
                {
                    wallPad = MathF.Min(0.45f, MathF.Min(spec.HalfWidth, spec.HalfLength) * 0.35f);
                }
                float yBottom = py - physHalfH;
                float yTop = py + physHalfH;
                if (sionCity.TryResolveIntactBuildingOverlap(px, yBottom, yTop, pz, wallPad, out float rx, out float rz, out Vector2 pushN))
                {
                    float minY = terrain.SampleHeight(rx, rz) + physHalfH + 0.02f;
                    if ((!isHeightmap || !hasResidentHeightfield) && py < minY)
                    {
                        py = minY;
                        if (vy < 0f) vy = 0f;
                    }
                    float vn = vx * pushN.X + vz * pushN.Y;
                    if (vn < 0f)
                    {
                        vx -= pushN.X * vn;
                        vz -= pushN.Y * vn;
                    }
                    if (walker is not null)
                    {
                        walker.TranslateHoriz(rx - px, rz - pz);
                    }
                    px = rx;
                    pz = rz;
                    modified = true;
                }
            }

            if (spec.IsVtol)
            {
                float bodyMargin = MathF.Max(spec.HalfWidth, spec.HalfLength);
                float horizBound = MathF.Max(16f, terrain.MapHalfExtent - bodyMargin);
                if (px < -horizBound)
                {
                    px = -horizBound;
                    if (vx < 0f) vx = 0f;
                    modified = true;
                }
                else if (px > horizBound)
                {
                    px = horizBound;
                    if (vx > 0f) vx = 0f;
                    modified = true;
                }

                if (pz < -horizBound)
                {
                    pz = -horizBound;
                    if (vz < 0f) vz = 0f;
                    modified = true;
                }
                else if (pz > horizBound)
                {
                    pz = horizBound;
                    if (vz > 0f) vz = 0f;
                    modified = true;
                }
            }

            if (modified)
            {
                world.SetBodyMotion(
                    handle,
                    position: (px, py, pz),
                    linearVelocity: (vx, vy, vz));
            }
        }

        private void EnforceGroundAndIntactBuildingContainment()
        {
            var view = _world.View;
            var sionCity = State.SionCity;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive || !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }
                if (view.Mass[handle.Lane] <= 0f) continue;
                _contenderWalkers.TryGetValue(c.Id, out var ws);
                float px = view.PositionX[handle.Lane];
                float pz = view.PositionZ[handle.Lane];
                bool hasResidentHf = _tileSync.HasResidentHeightfieldAt(State.Terrain, px, pz);
                EnforceGroundAndIntactBuildingContainmentForBody(
                    _world, handle, c.Grid.Spec, State.Terrain, sionCity, ws, hasResidentHf, allowStaticFloorClamp: false);
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || _sleepingSpectatorWalkers.Contains(s.Id) ||
                    !_spectatorBodies.TryGetValue(s.Id, out var handle))
                {
                    continue;
                }
                if (view.Mass[handle.Lane] <= 0f) continue;
                _spectatorWalkers.TryGetValue(s.Id, out var ws);
                float px = view.PositionX[handle.Lane];
                float pz = view.PositionZ[handle.Lane];
                bool hasResidentHf = _tileSync.HasResidentHeightfieldAt(State.Terrain, px, pz);
                EnforceGroundAndIntactBuildingContainmentForBody(
                    _world, handle, s.Grid.Spec, State.Terrain, sionCity, ws, hasResidentHf,
                    allowStaticFloorClamp: s.Stance == SpectatorStance.Neutral);
            }
        }

        private void PostStepWalkers()
        {
            EnforceGroundAndIntactBuildingContainment();

            var view = _world.View;
            bool isHeightmap = State.Terrain.IsHeightmapMode || State.Terrain.IsTinMode;
            float nearEdge = State.Terrain.MapHalfExtent - 16f;
            var sionCity = State.SionCity;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive || !c.Grid.Spec.IsWalker ||
                    !_contenderBodies.TryGetValue(c.Id, out var handle) ||
                    !_contenderWalkers.TryGetValue(c.Id, out var ws))
                {
                    continue;
                }
                float mass = view.Mass[handle.Lane];
                if (mass <= 0f) continue;
                float px = view.PositionX[handle.Lane];
                float pz = view.PositionZ[handle.Lane];
                bool allowGaitSweep = !isHeightmap ||
                                      MathF.Abs(px) >= nearEdge ||
                                      MathF.Abs(pz) >= nearEdge ||
                                      (sionCity is not null && sionCity.HasBuildingNear(px, pz, 4.5f));
                WalkerLocomotion.PostStepWalker(ws, c.Grid, State.Terrain, _world, handle, mass, FixedDt, allowStaticWorldSweep: true, allowGaitStaticSweep: allowGaitSweep);
            }

            bool hasHumanObserver = false;
            for (int hi = 0; hi < State.Contenders.Count; hi++)
            {
                if (State.Contenders[hi].IsHuman && State.Contenders[hi].IsGroundedActive)
                {
                    hasHumanObserver = true;
                    break;
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || !_spectatorBodies.TryGetValue(s.Id, out var handle))
                {
                    continue;
                }
                int lane = handle.Lane;
                float mass = view.Mass[lane];
                if (mass <= 0f) continue;

                float px = view.PositionX[lane];
                float pz = view.PositionZ[lane];
                bool hasResidentHf = _tileSync.HasResidentHeightfieldAt(State.Terrain, px, pz);

                if (s.Grid.Spec.IsWalker && _spectatorWalkers.TryGetValue(s.Id, out var ws))
                {
                    if (_sleepingSpectatorWalkers.Contains(s.Id))
                    {
                        continue;
                    }
                    bool stationaryNeutral = isHeightmap &&
                        s.Stance == SpectatorStance.Neutral &&
                        ws.Grounded &&
                        !ws.PreStepHadUpwardImpulse &&
                        hasResidentHf &&
                        (view.VelocityX[lane] * view.VelocityX[lane] + view.VelocityZ[lane] * view.VelocityZ[lane]) < 0.01f &&
                        MathF.Abs(view.VelocityY[lane]) < 0.05f &&
                        (sionCity is null || !sionCity.HasBuildingNear(px, pz, 4.5f));
                    bool allowSweep = !stationaryNeutral && _tileSync.HasResidentFloorOrBuildingNear(State.Terrain, px, pz);
                    bool allowGaitSweep = allowSweep && (
                        !isHeightmap ||
                        MathF.Abs(px) >= nearEdge ||
                        MathF.Abs(pz) >= nearEdge ||
                        (sionCity is not null && sionCity.HasBuildingNear(px, pz, 4.5f)));
                    bool skipGaitIk = false;
                    if (hasHumanObserver && s.Stance == SpectatorStance.Neutral)
                    {
                        float minD2 = float.PositiveInfinity;
                        for (int hi = 0; hi < State.Contenders.Count; hi++)
                        {
                            var hc = State.Contenders[hi];
                            if (!hc.IsHuman || !hc.IsGroundedActive) continue;
                            float ddx = px - view.PositionX[_contenderBodies[hc.Id].Lane];
                            float ddz = pz - view.PositionZ[_contenderBodies[hc.Id].Lane];
                            float d2 = ddx * ddx + ddz * ddz;
                            if (d2 < minD2) minD2 = d2;
                        }
                        skipGaitIk = minD2 > 75f * 75f;
                    }
                    WalkerLocomotion.PostStepWalker(ws, s.Grid, State.Terrain, _world, handle, mass, FixedDt, allowSweep, allowGaitSweep, hasResidentHf, skipGaitIk);
                }
            }
        }

        private static void ApplyVtolFlightDrive(
            ChassisGrid grid,
            float throttleCmd,
            float steerCmd,
            float verticalThrottleCmd,
            bool brakeCmd,
            float aimX,
            float aimZ,
            ref float targetHoverAltY,
            int lane,
            float mass,
            Vector3 pos,
            Quaternion q,
            Vector3 vel,
            Vector3 angVel,
            Box3DSoaView view,
            float dt,
            bool injectEngineHeat)
        {
            var spec = grid.Spec;
            var forward = Vector3.Transform(Vector3.UnitZ, q);
            forward.Y = 0f;
            if (forward.LengthSquared() < 1e-4f) forward = Vector3.UnitZ;
            else forward = Vector3.Normalize(forward);
            var right = Vector3.Cross(forward, Vector3.UnitY);
            var up = Vector3.Transform(Vector3.UnitY, q);

            Vector3 horizVel = new Vector3(vel.X, 0f, vel.Z);

            const float verticalSpeed = 14f;
            float enginePerf = grid.ComputeEngineThermalPerformance();
            float bottomY = pos.Y - spec.HalfHeight;

            if (!float.IsFinite(targetHoverAltY))
            {
                targetHoverAltY = bottomY;
            }

            if (verticalThrottleCmd > 0f)
            {
                targetHoverAltY += verticalThrottleCmd * verticalSpeed * enginePerf * dt;
            }
            else if (verticalThrottleCmd < 0f)
            {
                targetHoverAltY += verticalThrottleCmd * verticalSpeed * dt;
                if (vel.Y > -1.0f && targetHoverAltY < bottomY - 0.5f)
                {
                    targetHoverAltY = bottomY - 0.5f;
                }
            }

            // When overheated / thermally degraded lift causes the craft to sink below its setpoint,
            // pull TargetHoverAltY down to track actual bottomY so cooling back down never catapults upward.
            if (enginePerf < 0.5f && bottomY < targetHoverAltY && vel.Y < 0f && verticalThrottleCmd <= 0f)
            {
                targetHoverAltY = bottomY;
            }

            float targetCenterY = targetHoverAltY + spec.HalfHeight;
            float altErr = targetCenterY - pos.Y;

            // Hover lift authority scales with engine thermal performance (overheated 0.00 -> loses climb authority and sinks gently)
            float hoverSupportFrac = Math.Clamp(enginePerf / 0.25f, 0f, 1f);
            float baseHoverAccel = 20f * (0.85f + 0.15f * hoverSupportFrac);
            float altGain = 32f * enginePerf;
            float maxEngineLift = mass * (17.5f + 30.5f * enginePerf);
            float desiredVelY = 0f;
            if (verticalThrottleCmd > 0f)
            {
                desiredVelY = verticalThrottleCmd * verticalSpeed * enginePerf;
            }
            else if (verticalThrottleCmd < 0f)
            {
                desiredVelY = verticalThrottleCmd * verticalSpeed;
            }
            // Clamp downward hover thrust >= 0 (gravity-only descent — never slam down when flying off a cliff)
            float rawHover = mass * (baseHoverAccel + altErr * altGain - (vel.Y - desiredVelY) * 14f);
            float hoverForceY = Math.Clamp(rawHover, 0f, maxEngineLift);

            float thrust = grid.ComputeDriveThrust();
            float maxSpeed = MathF.Max(6f, spec.MaxSpeed) * grid.ComputeEngineSpeedFactor();
            Vector3 wishHorizVel = MatchRules.ComputeVtolWishHorizontalVelocity(
                forward,
                right,
                throttleCmd,
                steerCmd,
                maxSpeed,
                out float effThrottle,
                out float effSteer);
            float lateralSpeed = Vector3.Dot(horizVel, right);

            Vector3 force = Vector3.UnitY * hoverForceY;
            Vector3 driveForce = (wishHorizVel - horizVel) * (thrust / maxSpeed);
            force += driveForce;
            float wishSpeedSq = wishHorizVel.LengthSquared();
            if (wishSpeedSq > 1e-4f)
            {
                Vector3 wishDir = wishHorizVel / MathF.Sqrt(wishSpeedSq);
                Vector3 perpVel = horizVel - wishDir * Vector3.Dot(horizVel, wishDir);
                force -= perpVel * (mass * 2.4f);
            }
            else
            {
                force -= horizVel * (mass * 1.4f);
            }
            if (brakeCmd)
            {
                force -= horizVel * (mass * 3.5f);
            }

            // Engine heat from hover lift + horizontal thrust (cruise stays net-cool; sustained climb works the core)
            if (injectEngineHeat)
            {
                float liftWork = 0.25f * ContenderScramble.NormalCruiseEngineHeatScale + 0.80f * MathF.Abs(verticalThrottleCmd);
                float horizDemand = MathF.Sqrt(effThrottle * effThrottle + effSteer * effSteer) * ContenderScramble.NormalCruiseEngineHeatScale;
                float heatFraction = MathF.Max(horizDemand, liftWork);
                for (int m = 0; m < grid.Mounted.Count; m++)
                {
                    var mod = grid.Mounted[m];
                    if (mod.Spec.Kind == HardpointKind.Engine && mod.Spec.HeatOutput > 0f)
                    {
                        grid.InjectHardpointHeat(mod.HardpointId, mod.Spec.HeatOutput * heatFraction * dt);
                    }
                }
            }

            float turnRate = grid.ComputeTurnRate();
            float hullYaw = MathF.Atan2(forward.X, forward.Z);
            float targetYawVel = MatchRules.ComputeVtolTargetYawRate(spec, hullYaw, aimX, aimZ, pos.X, pos.Z, turnRate);

            // Strafe bank (+right), lateral acceleration flare, subtle mouse-turn bank, and nose pitch into thrust
            float wishLat = effSteer * maxSpeed * MatchRules.VtolStrafeSpeedScale;
            float latAccelFlare = Math.Clamp((wishLat - lateralSpeed) / MathF.Max(10f, maxSpeed), -1f, 1f) * 0.06f;
            float normYawRate = turnRate > 1e-3f ? Math.Clamp(targetYawVel / turnRate, -1f, 1f) : 0f;
            float turnBank = -normYawRate * 0.06f;
            float bankRad = Math.Clamp(effSteer * 0.22f + latAccelFlare + turnBank, -0.32f, 0.32f);
            float nosePitchRad = effThrottle * 0.11f;
            Vector3 desiredUp = Vector3.Normalize(Vector3.UnitY + right * MathF.Sin(bankRad) + forward * MathF.Sin(nosePitchRad));

            Vector3 tiltAxis = Vector3.Cross(up, desiredUp);
            float maxFoot = MathF.Max(spec.HalfWidth, spec.HalfLength);
            float iTilt = MathF.Max(1f, (spec.HalfHeight * spec.HalfHeight + maxFoot * maxFoot) / 3f);
            Vector3 torque = tiltAxis * (mass * 30f * iTilt) - new Vector3(angVel.X, 0f, angVel.Z) * (mass * 9.5f * iTilt);

            torque.Y = ComputeMassScaledYawTorqueForTarget(mass, turnRate, targetYawVel, angVel.Y, view.Size0[lane], view.Size2[lane]);

            view.ForceX[lane] = force.X;
            view.ForceY[lane] = force.Y;
            view.ForceZ[lane] = force.Z;
            view.TorqueX[lane] = torque.X;
            view.TorqueY[lane] = torque.Y;
            view.TorqueZ[lane] = torque.Z;
        }

        private static Vector3 ComputeRightingTorque(
            ChassisSpec spec,
            Quaternion q,
            Vector3 up,
            Vector3 angVel,
            float mass,
            Vector3 terrainNormal,
            Vector3 supportTorque,
            float terrainBlend)
        {
            Vector3 desiredUp = Vector3.Normalize(Vector3.Lerp(Vector3.UnitY, terrainNormal, terrainBlend));

            const float maxDesiredTiltRad = MathF.PI * 38f / 180f;   // 38 degrees max slope alignment so cliff walls don't back-flip vehicles
            {
                float dotY = Math.Clamp(desiredUp.Y, -1f, 1f);
                if (MathF.Acos(dotY) > maxDesiredTiltRad)
                {
                    Vector3 horiz = new Vector3(desiredUp.X, 0f, desiredUp.Z);
                    float hLen = horiz.Length();
                    desiredUp = hLen > 1e-4f
                        ? Vector3.UnitY * MathF.Cos(maxDesiredTiltRad) + (horiz / hLen) * MathF.Sin(maxDesiredTiltRad)
                        : Vector3.UnitY;
                }
            }

            float upDot = Vector3.Dot(up, desiredUp);
            Vector3 tiltAxis = Vector3.Cross(up, desiredUp);
            if (upDot < 0.2f)
            {
                Vector3 fallbackAxis = Vector3.Transform(Vector3.UnitZ, q);
                fallbackAxis.Y = 0f;
                fallbackAxis = fallbackAxis.LengthSquared() > 1e-4f
                    ? Vector3.Normalize(fallbackAxis)
                    : Vector3.UnitX;

                float axisLen = tiltAxis.Length();
                Vector3 recoveryDir = axisLen > 0.15f ? tiltAxis / axisLen : fallbackAxis;
                tiltAxis = recoveryDir * MathF.Max(axisLen, 1.0f);
            }

            float maxFoot = MathF.Max(spec.HalfWidth, spec.HalfLength);
            float iTilt = MathF.Max(1f, (spec.HalfHeight * spec.HalfHeight + maxFoot * maxFoot) / 3f);
            float rightingGain = 28f * iTilt;
            float dampingGain = 8.5f * iTilt;

            const float tiltLimitRad = MathF.PI * 48f / 180f;
            float worldTiltRad = MathF.Acos(Math.Clamp(up.Y, -1f, 1f));
            Vector3 arrestTorque = Vector3.Zero;
            if (worldTiltRad > tiltLimitRad)
            {
                Vector3 toUpright = Vector3.Cross(up, Vector3.UnitY);
                if (toUpright.LengthSquared() > 1e-6f)
                {
                    Vector3 uprightDir = Vector3.Normalize(toUpright);
                    float supOut = Vector3.Dot(supportTorque, uprightDir);
                    if (supOut < 0f)
                    {
                        supportTorque -= uprightDir * supOut;
                    }

                    float angOut = Vector3.Dot(new Vector3(angVel.X, 0f, angVel.Z), uprightDir);
                    if (angOut < 0f)
                    {
                        arrestTorque = uprightDir * (-angOut * mass * iTilt * 18f);
                    }
                }

                rightingGain *= 1f + (worldTiltRad - tiltLimitRad) * 4f;
            }

            return supportTorque + arrestTorque + tiltAxis * (mass * rightingGain) - new Vector3(angVel.X, 0f, angVel.Z) * (mass * dampingGain);
        }

        private static void ComputeTerrainSupport(
            Vector3 pos,
            Quaternion q,
            Vector3 vel,
            Vector3 angVel,
            float mass,
            ChassisSpec spec,
            TerrainField terrain,
            ArenaMapKind mapKind,
            float dt,
            out Vector3 supportForce,
            out Vector3 supportTorque,
            out Vector3 terrainNormal,
            out int groundedCorners,
            Box3DSoaWorld? world = null,
            SionStreetCatalog? streets = null)
        {
            ComputeTerrainSupport(
                pos, q, vel, angVel, mass, spec, terrain, mapKind, dt,
                out supportForce, out supportTorque, out terrainNormal, out groundedCorners,
                world, streets, scrambleCommanded: false, selfLane: -1, out _);
        }

        private static void ComputeTerrainSupport(
            Vector3 pos,
            Quaternion q,
            Vector3 vel,
            Vector3 angVel,
            float mass,
            ChassisSpec spec,
            TerrainField terrain,
            ArenaMapKind mapKind,
            float dt,
            out Vector3 supportForce,
            out Vector3 supportTorque,
            out Vector3 terrainNormal,
            out int groundedCorners,
            Box3DSoaWorld? world,
            SionStreetCatalog? streets,
            bool scrambleCommanded,
            int selfLane,
            out bool bellyContact)
        {
            supportForce = Vector3.Zero;
            supportTorque = Vector3.Zero;
            groundedCorners = 0;
            bellyContact = false;

            var (nx, ny, nz) = terrain.SampleNormal(pos.X, pos.Z);
            terrainNormal = new Vector3(nx, ny, nz);

            bool isSion = mapKind == ArenaMapKind.Sion;
            bool isTin = terrain.IsTinMode;
            float ghCenterRaw = terrain.SampleHeight(pos.X, pos.Z);
            float centerGap = (pos.Y - spec.HalfHeight) - ghCenterRaw;
            bool checkRoofSupport = isSion && world is not null &&
                (centerGap > 1.5f || (isTin && ghCenterRaw > pos.Y + 0.5f));
            bool centerUnderOverpass = isTin && ghCenterRaw > pos.Y + 0.5f;
            float streetLift = 0f;
            if (checkRoofSupport)
            {
                int ignoreLane = selfLane >= 0 ? selfLane : -1;
                var centerRoof = world!.CastCapsuleClosest(
                    (pos.X, pos.Y + 0.5f, pos.Z),
                    0.12f,
                    0f,
                    (0f, -6.0f, 0f),
                    ignoreLane: ignoreLane,
                    Box3DSoaQueryMask.Static);
                if (centerRoof.Hit &&
                    !centerRoof.StartedSolid &&
                    IsStaticDriveSurfaceStableId(centerRoof.StableId))
                {
                    ghCenterRaw = centerUnderOverpass
                        ? centerRoof.Point.Y
                        : MathF.Max(ghCenterRaw, centerRoof.Point.Y);
                    Vector3 rn = new(centerRoof.Normal.X, centerRoof.Normal.Y, centerRoof.Normal.Z);
                    if (rn.LengthSquared() > 1e-4f)
                    {
                        terrainNormal = Vector3.Normalize(rn);
                    }
                    centerGap = (pos.Y - spec.HalfHeight) - ghCenterRaw;
                }
                else
                {
                    checkRoofSupport = false;
                    if (centerUnderOverpass)
                    {
                        ghCenterRaw = float.NegativeInfinity;
                        centerGap = float.PositiveInfinity;
                    }
                }
            }
            if (!isTin && !checkRoofSupport && isSion && streets is not null && centerGap <= 1.5f)
            {
                float streetY = streets.SampleStreetMaxY(pos.X, pos.Z);
                if (streetY > ghCenterRaw)
                {
                    streetLift = MathF.Min(0.45f, streetY - ghCenterRaw);
                    ghCenterRaw += streetLift;
                    centerGap = (pos.Y - spec.HalfHeight) - ghCenterRaw;
                    if (world is not null)
                    {
                        var streetHit = world.CastCapsuleClosest(
                            (pos.X, pos.Y - spec.HalfHeight + 0.75f, pos.Z),
                            0.12f,
                            0f,
                            (0f, -1.50f, 0f),
                            ignoreLane: selfLane,
                            Box3DSoaQueryMask.Static);
                        if (streetHit.Hit &&
                            !streetHit.StartedSolid &&
                            Box3DPhysicsTileSync.IsStreetTileStableId(streetHit.StableId))
                        {
                            Vector3 sn = new(streetHit.Normal.X, streetHit.Normal.Y, streetHit.Normal.Z);
                            if (sn.LengthSquared() > 1e-4f)
                            {
                                sn = Vector3.Normalize(sn);
                                if (sn.Y >= 0.50f)
                                {
                                    terrainNormal = sn;
                                }
                            }
                        }
                    }
                }
            }

            // Blend smoothly from pure vertical on flat ground to surface normal on steep mesa/dune slopes
            float slopeBlend = Math.Clamp((0.985f - terrainNormal.Y) / 0.18f, 0f, 1f);
            Vector3 supportDir = Vector3.Normalize(Vector3.Lerp(Vector3.UnitY, terrainNormal, slopeBlend));
            float orthoScale = MathF.Max(0.35f, terrainNormal.Y);

            float hx = MathF.Min(spec.HalfWidth * 0.9f, 2.4f);
            float hz = MathF.Min(spec.HalfLength * 0.9f, 2.8f);
            float bottomY = -spec.HalfHeight;
            float restTravel = isSion ? 0.22f : 0.20f;
            float kSpring = mass * (isSion ? 95f : 85f);
            float cDamp = mass * (isSion ? 12.0f : 10.5f);
            float maxPen = 0f;

            Span<Vector3> corners = stackalloc Vector3[4]
            {
                new Vector3(-hx, bottomY, -hz),
                new Vector3( hx, bottomY, -hz),
                new Vector3(-hx, bottomY,  hz),
                new Vector3( hx, bottomY,  hz)
            };

            for (int k = 0; k < 4; k++)
            {
                Vector3 r = Vector3.Transform(corners[k], q);
                Vector3 wp = pos + r;
                float gh = isTin ? terrain.SampleHeight(wp.X, wp.Z) : (terrain.SampleHeight(wp.X, wp.Z) + streetLift);
                bool cornerUnderOverpass = isTin && gh > pos.Y + 0.5f;
                if (world is not null && (checkRoofSupport || cornerUnderOverpass))
                {
                    var cornerRoof = world.CastCapsuleClosest(
                        (wp.X, pos.Y + 0.5f, wp.Z),
                        0.12f,
                        0f,
                        (0f, -6.0f, 0f),
                        ignoreLane: selfLane >= 0 ? selfLane : -1,
                        Box3DSoaQueryMask.Static);
                    if (cornerRoof.Hit &&
                        !cornerRoof.StartedSolid &&
                        IsStaticDriveSurfaceStableId(cornerRoof.StableId))
                    {
                        gh = (centerUnderOverpass || cornerUnderOverpass) ? cornerRoof.Point.Y : MathF.Max(gh, cornerRoof.Point.Y);
                    }
                    else if (cornerUnderOverpass)
                    {
                        gh = float.NegativeInfinity;
                    }
                }
                float pen = (gh + restTravel) - wp.Y;
                if (pen > 0f)
                {
                    groundedCorners++;
                    maxPen = MathF.Max(maxPen, pen);
                    float vCornerN = Vector3.Dot(vel + Vector3.Cross(angVel, r), supportDir);
                    float penEff = pen * orthoScale;
                    float bumpExtra = (!isSion && pen > 0.20f) ? mass * 220f * (pen - 0.20f) : 0f;
                    float fN = Math.Clamp(kSpring * penEff + bumpExtra - cDamp * vCornerN, 0f, mass * (isSion ? 42f : 65f));
                    Vector3 cornerForce = supportDir * fN;
                    supportForce += cornerForce;
                    supportTorque += Vector3.Cross(r, cornerForce);
                }
            }

            // 4 local edge-midpoint terrain probes catch narrow ditch lips/berms under chassis flanks/axles without altering flat-ground suspension
            Span<Vector3> edgeMidpoints = stackalloc Vector3[4]
            {
                new Vector3(-hx, bottomY, 0f),
                new Vector3( hx, bottomY, 0f),
                new Vector3(0f, bottomY, -hz),
                new Vector3(0f, bottomY,  hz)
            };
            int prevCorners = groundedCorners;
            for (int k = 0; k < 4; k++)
            {
                Vector3 r = Vector3.Transform(edgeMidpoints[k], q);
                Vector3 wp = pos + r;
                float gh = isTin ? terrain.SampleHeight(wp.X, wp.Z) : (terrain.SampleHeight(wp.X, wp.Z) + streetLift);
                bool midUnderOverpass = isTin && gh > pos.Y + 0.5f;
                if (world is not null && (checkRoofSupport || midUnderOverpass))
                {
                    var midRoof = world.CastCapsuleClosest(
                        (wp.X, pos.Y + 0.5f, wp.Z),
                        0.12f,
                        0f,
                        (0f, -6.0f, 0f),
                        ignoreLane: selfLane >= 0 ? selfLane : -1,
                        Box3DSoaQueryMask.Static);
                    if (midRoof.Hit &&
                        !midRoof.StartedSolid &&
                        IsStaticDriveSurfaceStableId(midRoof.StableId))
                    {
                        gh = (centerUnderOverpass || midUnderOverpass) ? midRoof.Point.Y : MathF.Max(gh, midRoof.Point.Y);
                    }
                    else if (midUnderOverpass)
                    {
                        gh = float.NegativeInfinity;
                    }
                }
                float pen = (gh + 0.14f) - wp.Y;
                if (pen > 0f)
                {
                    bellyContact = true;
                    maxPen = MathF.Max(maxPen, pen);
                    if (prevCorners == 0 && pen > 0.02f)
                    {
                        float vMidN = Vector3.Dot(vel, supportDir);
                        float penEff = pen * orthoScale;
                        float fN = Math.Clamp(kSpring * 0.55f * penEff - cDamp * 0.55f * vMidN, 0f, mass * (isSion ? 24f : 36f));
                        supportForce += supportDir * fN;
                    }
                }
            }

            // Center skid-plate bump-stop prevents belly clipping when straddling sharp ridge crests at speed
            float ghCenter = ghCenterRaw;
            float centerPen = (ghCenter + 0.08f) - (pos.Y - spec.HalfHeight);
            if (!isSion && centerPen > 0f)
            {
                groundedCorners = Math.Max(groundedCorners, 1);
                bellyContact = true;
                maxPen = MathF.Max(maxPen, centerPen);
                float vCenterN = Vector3.Dot(vel, supportDir);
                float centerExtra = centerPen > 0.20f ? mass * 220f * (centerPen - 0.20f) : 0f;
                float fCenter = Math.Clamp(mass * 120f * (centerPen * orthoScale) + centerExtra - mass * 10f * vCenterN, 0f, mass * 65f);
                supportForce += supportDir * fCenter;
            }
            else if (isSion && centerPen > 0f)
            {
                groundedCorners = Math.Max(groundedCorners, 1);
                bellyContact = true;
                if (scrambleCommanded)
                {
                    float vCenterN = Vector3.Dot(vel, supportDir);
                    float fBelly = Math.Clamp(mass * 45f * centerPen - mass * 8f * vCenterN, 0f, mass * 26f);
                    supportForce += supportDir * fBelly;
                }
            }

            // Check short downward static probes at center + 4 outer wheel/track corners + 4 edge midpoints
            // when scrambling OR when < 2 corners have terrain support so chassis resting on static Box3D slabs/rocks
            // or wedged/bridging steep canal rims get honest traction without mid-air grip.
            if ((scrambleCommanded || groundedCorners < 2) && world is not null && selfLane >= 0)
            {
                float probeR = MathF.Min(0.35f, MathF.Min(spec.HalfWidth, spec.HalfLength) * 0.40f);
                float maxGap = scrambleCommanded ? 0.55f : 0.22f;
                float probeSpan = spec.HalfHeight + maxGap;
                float pxOff = spec.HalfWidth * 0.92f;
                float pzOff = spec.HalfLength * 0.92f;
                Span<Vector3> localProbes = stackalloc Vector3[9]
                {
                    new(0f,     -spec.HalfHeight, 0f),
                    new(-pxOff, -spec.HalfHeight, -pzOff),
                    new( pxOff, -spec.HalfHeight, -pzOff),
                    new(-pxOff, -spec.HalfHeight,  pzOff),
                    new( pxOff, -spec.HalfHeight,  pzOff),
                    new(-pxOff, -spec.HalfHeight, 0f),
                    new( pxOff, -spec.HalfHeight, 0f),
                    new(0f,     -spec.HalfHeight, -pzOff),
                    new(0f,     -spec.HalfHeight,  pzOff)
                };
                float bestStaticBoxPen = 0f;
                for (int pi = 0; pi < localProbes.Length; pi++)
                {
                    Vector3 pBottom = pos + Vector3.Transform(localProbes[pi], q);
                    var bellyHit = world.CastCapsuleClosest(
                        (pBottom.X, pBottom.Y + spec.HalfHeight, pBottom.Z),
                        probeR,
                        0f,
                        (0f, -probeSpan, 0f),
                        ignoreLane: selfLane,
                        Box3DSoaQueryMask.Static);
                    float probeGap = pBottom.Y - bellyHit.Point.Y;
                    if (bellyHit.Hit &&
                        !Box3DPhysicsTileSync.IsTreeTileStableId(bellyHit.StableId) &&
                        probeGap <= maxGap)
                    {
                        Vector3 bn = new(bellyHit.Normal.X, bellyHit.Normal.Y, bellyHit.Normal.Z);
                        if (bn.LengthSquared() > 1e-4f)
                        {
                            bn = Vector3.Normalize(bn);
                            bool steepRimRest = scrambleCommanded && bn.Y >= 0.22f && probeGap <= 0.14f && MathF.Abs(vel.Y) <= 1.5f;
                            if (bn.Y >= 0.45f || steepRimRest)
                            {
                                bellyContact = true;
                                if (bn.Y >= 0.45f && groundedCorners == 0 && bn.Y < terrainNormal.Y)
                                {
                                    terrainNormal = bn;
                                }
                                if (groundedCorners == 0 &&
                                    bn.Y >= 0.45f &&
                                    !Box3DPhysicsTileSync.IsTerrainGroundStableId(terrain, bellyHit.StableId))
                                {
                                    float boxPen = (bellyHit.Point.Y + restTravel * 0.75f) - pBottom.Y;
                                    if (boxPen > bestStaticBoxPen)
                                    {
                                        bestStaticBoxPen = boxPen;
                                    }
                                }
                            }
                        }
                    }
                }
                if (bestStaticBoxPen > 0f)
                {
                    float vBoxN = Vector3.Dot(vel, Vector3.UnitY);
                    float fBox = Math.Clamp(mass * 120f * bestStaticBoxPen - mass * 12f * vBoxN, 0f, mass * 40f);
                    supportForce.Y += fBox;
                }
            }

            // Prevent large overhangs from catapulting the chassis when the belly center is already well above ground
            if (centerGap > 1.2f && supportForce.Y > 0f)
            {
                float overhangAtten = Math.Clamp(1f - (centerGap - 1.2f) / 1.8f, 0f, 1f);
                supportForce *= overhangAtten;
                supportTorque *= overhangAtten;
            }

            // Base lift attenuation on normal separation velocity vDotN rather than world vel.Y so steep uphill
            // climbs (vDotN <= 0) retain full support while separating crests (vDotN > 2.0) don't sky-launch.
            float vDotN = Vector3.Dot(vel, terrainNormal);
            float sepScale = vDotN > 2.0f ? Math.Clamp(1f - (vDotN - 2.0f) / 2.0f, 0f, 1f) : 1f;
            float maxSpringY = vDotN > 2.0f ? mass * 20f * sepScale : mass * (isSion ? 48f : 75f);
            if (supportForce.Y > maxSpringY && supportForce.Y > 1e-4f)
            {
                supportForce *= maxSpringY / supportForce.Y;
            }

            // On Desert (flat safety slab only), arrest inward velocity into sloped terrain.
            // On Sion, Ymir's StaticHeightField handles rigid normal contact directly without double-bouncing.
            if (!isSion && maxPen > 0f && vDotN < 0f)
            {
                float deflectMag = MathF.Min(-vDotN * mass * 42f, -vDotN * mass / dt);
                supportForce += terrainNormal * deflectMag;
            }
        }

        public static void SyncContenderPoseFromLane(ContenderState c, Box3DSoaView view, int lane, WalkerState? walker)
        {
            c.X = view.PositionX[lane];
            c.Y = view.PositionY[lane];
            c.Z = view.PositionZ[lane];
            c.CurrRotX = view.RotationX[lane];
            c.CurrRotY = view.RotationY[lane];
            c.CurrRotZ = view.RotationZ[lane];
            c.CurrRotW = view.RotationW[lane];
            var q = new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW);
            var forward = Vector3.Transform(Vector3.UnitZ, q);
            c.Yaw = MathF.Atan2(forward.X, forward.Z);
            float vx = view.VelocityX[lane];
            float vy = view.VelocityY[lane];
            float vz = view.VelocityZ[lane];
            c.VelX = vx;
            c.VelY = vy;
            c.VelZ = vz;
            c.Speed = MathF.Sqrt(vx * vx + vz * vz);
            if (walker is not null)
            {
                walker.SyncBodyPoseOnly(new Vector3(c.X, c.Y, c.Z), Quaternion.Normalize(q), view.Mass[lane]);
            }
        }

        private void SyncBodiesFromWorld()
        {
            var view = _world.View;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive || !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }

                int lane = handle.Lane;
                float prevX = c.X;
                float prevZ = c.Z;
                _contenderWalkers.TryGetValue(c.Id, out var ws);
                SyncContenderPoseFromLane(c, view, lane, ws);

                float stepDist = MathF.Sqrt((c.X - prevX) * (c.X - prevX) + (c.Z - prevZ) * (c.Z - prevZ));
                float groundY = State.Terrain.SampleHeight(c.X, c.Z);
                if (c.Speed > 2.0f && !c.TouchdownOnRoof && c.Y - MatchRules.GetRideHeight(c.Grid.Spec) <= groundY + 0.65f)
                {
                    _trackDistAccum[i] += stepDist;
                    if (_trackDistAccum[i] >= 2.2f)
                    {
                        _trackDistAccum[i] = 0f;
                        State.Terrain.StampTrack(c.X, c.Z, c.Yaw, MathF.Max(2.6f, c.Grid.Spec.HalfWidth * 2.1f), 3.4f);
                    }
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || !_spectatorBodies.TryGetValue(s.Id, out var handle))
                {
                    continue;
                }

                int lane = handle.Lane;
                s.X = view.PositionX[lane];
                s.Y = view.PositionY[lane];
                s.Z = view.PositionZ[lane];
                s.CurrRotX = view.RotationX[lane];
                s.CurrRotY = view.RotationY[lane];
                s.CurrRotZ = view.RotationZ[lane];
                s.CurrRotW = view.RotationW[lane];
                s.VelX = view.VelocityX[lane];
                s.VelY = view.VelocityY[lane];
                s.VelZ = view.VelocityZ[lane];
                var q = new Quaternion(s.CurrRotX, s.CurrRotY, s.CurrRotZ, s.CurrRotW);
                var forward = Vector3.Transform(Vector3.UnitZ, q);
                s.Yaw = MathF.Atan2(forward.X, forward.Z);
                if (_spectatorWalkers.TryGetValue(s.Id, out var ws))
                {
                    ws.SyncBodyPoseOnly(new Vector3(s.X, s.Y, s.Z), Quaternion.Normalize(q), view.Mass[lane]);
                }
            }
        }

        public Box3DSoaBodyHandle? GetStadiumFootballBody() =>
            _hasStadiumFootballBody ? _stadiumFootballBody : null;

        public void KickStadiumFootball(Vector3 impulse, Vector3? worldPoint = null, int? kickerContenderId = null)
        {
            if (!State.StadiumFootball.Enabled || !_hasStadiumFootballBody)
            {
                return;
            }
            if (kickerContenderId.HasValue && kickerContenderId.Value >= 0 && kickerContenderId.Value < State.Contenders.Count)
            {
                State.StadiumFootball.LastTouchedByEntityId = kickerContenderId.Value;
                State.StadiumFootball.LastTouchTime = State.Time;
            }
            Vector3 pt = worldPoint ?? State.StadiumFootball.Position;
            _world.ApplyImpulse(
                _stadiumFootballBody.Lane,
                (impulse.X, impulse.Y, impulse.Z),
                (pt.X, pt.Y, pt.Z));
        }

        private void SpawnStadiumFootballBody()
        {
            if (_hasStadiumFootballBody)
            {
                _world.RemoveBody(_stadiumFootballBody);
                _stadiumFootballBody = default;
                _hasStadiumFootballBody = false;
            }
            if (!State.StadiumFootball.Enabled)
            {
                return;
            }

            State.StadiumFootball.ResetToCenter(clearGoalFlag: true);
            Vector3 pos = State.StadiumFootball.Position;
            _stadiumFootballBody = _world.AddSphere(
                StadiumFootballStableId,
                (pos.X, pos.Y, pos.Z),
                SionStadiumFootball.BallRadius,
                SionStadiumFootball.BallDensity,
                velocity: (0f, 0f, 0f),
                friction: SionStadiumFootball.BallFriction,
                restitution: SionStadiumFootball.BallRestitution,
                rollingResistance: SionStadiumFootball.BallRollingResistance);
            _hasStadiumFootballBody = true;
            _lastSentFootballPos = pos;
            _lastSentFootballRot = Quaternion.Identity;
            _lastSentGoalScored = false;
            _stadiumFootballSyncTick = 0;
        }

        private void ResetStadiumFootballBodyToCenter(bool clearGoalFlag, bool emitEvent)
        {
            if (!State.StadiumFootball.Enabled)
            {
                return;
            }

            State.StadiumFootball.ResetToCenter(clearGoalFlag: clearGoalFlag);
            Vector3 c = State.StadiumFootball.Position;
            if (_hasStadiumFootballBody)
            {
                _world.SetBodyMotion(
                    _stadiumFootballBody,
                    position: (c.X, c.Y, c.Z),
                    rotation: (0f, 0f, 0f, 1f),
                    linearVelocity: (0f, 0f, 0f),
                    angularVelocity: (0f, 0f, 0f));
            }
            else
            {
                SpawnStadiumFootballBody();
            }

            _lastSentFootballPos = c;
            _lastSentFootballRot = Quaternion.Identity;
            _lastSentGoalScored = State.StadiumFootball.GoalScoredThisMatch;
            if (emitEvent)
            {
                EmitStadiumFootballStateEvent(snapPrev: true);
            }
        }

        private void ApplyFootballWeaponImpulse(
            Vector3 dir,
            Vector3 hitPoint,
            float damage,
            string weaponId,
            ContenderState? shooterContender,
            bool isSplash = false)
        {
            if (!State.StadiumFootball.Enabled || !_hasStadiumFootballBody)
            {
                return;
            }

            if (shooterContender is not null)
            {
                State.StadiumFootball.LastTouchedByEntityId = shooterContender.Id;
                State.StadiumFootball.LastTouchTime = State.Time;
            }

            Vector3 nDir = dir.LengthSquared() > 1e-5f ? Vector3.Normalize(dir) : Vector3.UnitZ;
            bool isVuvuzela = string.Equals(weaponId, Catalog.TourbillonVuvuzela.Id, StringComparison.OrdinalIgnoreCase);
            float baseMag = isVuvuzela
                ? MathF.Max(340f, damage * 38f)
                : Math.Clamp(damage * (isSplash ? 28f : 24f), 220f, 3800f);
            Vector3 kickDir = Vector3.Normalize(new Vector3(nDir.X, MathF.Max(0.18f, nDir.Y + 0.25f), nDir.Z));
            _world.ApplyImpulse(
                _stadiumFootballBody.Lane,
                (kickDir.X * baseMag, kickDir.Y * baseMag, kickDir.Z * baseMag),
                (hitPoint.X, hitPoint.Y, hitPoint.Z));
        }

        private void StepStadiumFootball(float dt)
        {
            if (!State.StadiumFootball.Enabled || !_hasStadiumFootballBody)
            {
                return;
            }

            int lane = _stadiumFootballBody.Lane;
            var view = _world.View;
            Vector3 pos = new(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
            Quaternion rot = Quaternion.Normalize(new Quaternion(
                view.RotationX[lane],
                view.RotationY[lane],
                view.RotationZ[lane],
                view.RotationW[lane]));
            Vector3 vel = new(view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
            Vector3 angVel = new(view.AngularVelocityX[lane], view.AngularVelocityY[lane], view.AngularVelocityZ[lane]);

            // 1. Track last-touched contender from Box3D contact & hit facts + lively vehicle dribble impulse
            int touchedContenderId = -1;
            Vector3 contactKickImpulse = Vector3.Zero;
            Vector3 contactKickPt = pos;

            var hits = _world.Facts.Hit;
            for (int i = 0; i < hits.Length; i++)
            {
                ref readonly var hit = ref hits[i];
                ulong otherId;
                if (hit.LaneA == lane) otherId = hit.StableIdB;
                else if (hit.LaneB == lane) otherId = hit.StableIdA;
                else continue;

                if (TargetStableIds.TryDecode(otherId, out var tk, out int cid) &&
                    tk == TargetKind.Contender &&
                    (uint)cid < (uint)State.Contenders.Count)
                {
                    touchedContenderId = cid;
                    var c = State.Contenders[cid];
                    Vector3 cVel = new(c.VelX, 0f, c.VelZ);
                    float cSpd = cVel.Length();
                    if (cSpd > 0.8f)
                    {
                        Vector3 away = new(pos.X - c.X, 0f, pos.Z - c.Z);
                        away = away.LengthSquared() > 1e-4f ? Vector3.Normalize(away) : cVel / cSpd;
                        Vector3 push = Vector3.Normalize(away * 0.65f + (cVel / cSpd) * 0.35f);
                        float kickMag = Math.Clamp(cSpd * 75f, 160f, 1100f);
                        contactKickImpulse += new Vector3(push.X * kickMag, kickMag * 0.22f, push.Z * kickMag);
                        contactKickPt = new Vector3(hit.PointX, hit.PointY, hit.PointZ);
                    }
                }
            }

            if (touchedContenderId < 0)
            {
                var touches = _world.Facts.Touching;
                for (int i = 0; i < touches.Length; i++)
                {
                    ref readonly var touch = ref touches[i];
                    ulong otherId;
                    if (touch.LaneA == lane) otherId = touch.StableIdB;
                    else if (touch.LaneB == lane) otherId = touch.StableIdA;
                    else continue;

                    if (TargetStableIds.TryDecode(otherId, out var tk, out int cid) &&
                        tk == TargetKind.Contender &&
                        (uint)cid < (uint)State.Contenders.Count)
                    {
                        touchedContenderId = cid;
                        break;
                    }
                }
            }

            // Proximity kick check for walkers / vehicles grazing the sphere
            if (touchedContenderId < 0 && SionStadiumFootball.IsInsidePitchFootprint(pos.X, pos.Z, marginM: 12f))
            {
                for (int i = 0; i < State.Contenders.Count; i++)
                {
                    var c = State.Contenders[i];
                    if (!c.IsGroundedActive) continue;
                    float dx = pos.X - c.X;
                    float dz = pos.Z - c.Z;
                    float dy = MathF.Abs(pos.Y - c.Y);
                    float reach = SionStadiumFootball.BallRadius + MathF.Max(c.Grid.Spec.HalfWidth, c.Grid.Spec.HalfLength) + 0.25f;
                    if (dy <= c.Grid.Spec.HalfHeight + SionStadiumFootball.BallRadius + 0.4f &&
                        dx * dx + dz * dz <= reach * reach)
                    {
                        touchedContenderId = c.Id;
                        Vector3 cVel = new(c.VelX, 0f, c.VelZ);
                        float cSpd = cVel.Length();
                        if (cSpd > 1.2f)
                        {
                            Vector3 away = new(dx, 0f, dz);
                            away = away.LengthSquared() > 1e-4f ? Vector3.Normalize(away) : cVel / cSpd;
                            float kickMag = Math.Clamp(cSpd * 60f, 120f, 750f);
                            contactKickImpulse += new Vector3(away.X * kickMag, kickMag * 0.20f, away.Z * kickMag);
                            contactKickPt = pos - away * (SionStadiumFootball.BallRadius * 0.65f);
                        }
                        break;
                    }
                }
            }

            if (touchedContenderId >= 0)
            {
                State.StadiumFootball.LastTouchedByEntityId = touchedContenderId;
                State.StadiumFootball.LastTouchTime = State.Time;
                if (contactKickImpulse.LengthSquared() > 1f)
                {
                    _world.ApplyImpulse(
                        lane,
                        (contactKickImpulse.X, contactKickImpulse.Y, contactKickImpulse.Z),
                        (contactKickPt.X, contactKickPt.Y, contactKickPt.Z));
                }
            }

            // 2. Apply gentle linear/angular damping and clamp max speed
            float linDamp = MathF.Exp(-SionStadiumFootball.LinearDampingPerSec * dt);
            float angDamp = MathF.Exp(-SionStadiumFootball.AngularDampingPerSec * dt);
            Vector3 newVel = vel * linDamp;
            Vector3 newAngVel = angVel * angDamp;
            float spdSq = newVel.LengthSquared();
            if (spdSq > SionStadiumFootball.MaxSpeedMps * SionStadiumFootball.MaxSpeedMps)
            {
                newVel *= SionStadiumFootball.MaxSpeedMps / MathF.Sqrt(spdSq);
            }
            if (spdSq > 1e-4f || newAngVel.LengthSquared() > 1e-4f)
            {
                _world.SetBodyMotion(
                    _stadiumFootballBody,
                    linearVelocity: (newVel.X, newVel.Y, newVel.Z),
                    angularVelocity: (newAngVel.X, newAngVel.Y, newAngVel.Z));
                vel = newVel;
            }

            // 3. Out-of-bounds / below-terrain safety recovery
            if (SionStadiumFootball.IsOutOfBounds(pos))
            {
                ResetStadiumFootballBodyToCenter(clearGoalFlag: false, emitEvent: true);
                return;
            }

            // 4. Goalmouth detection & one-shot Vuvuzela reward drop
            if (!State.StadiumFootball.GoalScoredThisMatch && SionStadiumFootball.TryGetGoalHit(pos, out int goalSign))
            {
                State.StadiumFootball.GoalScoredThisMatch = true;
                State.StadiumFootball.LastScoringGoalSign = goalSign;
                int scorerId = State.StadiumFootball.LastTouchedByEntityId;
                int? validScorer = (uint)scorerId < (uint)State.Contenders.Count ? scorerId : null;
                State.Broadcast.EmitStadiumGoal(State.Time, validScorer, goalSign);

                Vector3 dropPos = SionStadiumFootball.GetRewardDropPosition(goalSign);
                GroundDrop rewardDrop = State.SpawnModuleDrop(
                    dropPos.X,
                    dropPos.Z,
                    Catalog.TourbillonVuvuzela,
                    isContested: true);

                if (RecordStepEvents)
                {
                    Vector3 goalCenter = SionStadiumFootball.GetGoalMouthCenter(goalSign);
                    _stepEvents.Add(new StadiumGoalEvent
                    {
                        GoalSign = goalSign,
                        ScorerContenderId = validScorer ?? -1,
                        GoalX = goalCenter.X,
                        GoalY = goalCenter.Y,
                        GoalZ = goalCenter.Z,
                        RewardDropId = rewardDrop.Id
                    });
                }
            }

            // 5. Sync MatchState & emit replication event when moving or goal state changed
            State.StadiumFootball.ApplyPose(pos, rot, vel, snapPrev: false);

            _stadiumFootballSyncTick++;
            bool moved = Vector3.DistanceSquared(pos, _lastSentFootballPos) > 0.0004f ||
                         MathF.Abs(Quaternion.Dot(rot, _lastSentFootballRot)) < 0.9995f ||
                         _lastSentGoalScored != State.StadiumFootball.GoalScoredThisMatch;
            if (RecordStepEvents && (moved || (_stadiumFootballSyncTick % 30 == 0 && vel.LengthSquared() > 0.01f)))
            {
                _lastSentFootballPos = pos;
                _lastSentFootballRot = rot;
                _lastSentGoalScored = State.StadiumFootball.GoalScoredThisMatch;
                EmitStadiumFootballStateEvent(snapPrev: false);
            }
        }

        private void EmitStadiumFootballStateEvent(bool snapPrev)
        {
            if (!RecordStepEvents || !State.StadiumFootball.Enabled)
            {
                return;
            }
            var sf = State.StadiumFootball;
            _stepEvents.Add(new StadiumFootballStateEvent
            {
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
                SnapPrev = snapPrev
            });
        }

        private void EnsureSpectatorRuntimeCapacity(int specCount)
        {
            if (specCount <= _specBrains.Length)
            {
                return;
            }
            int oldLen = _specBrains.Length;
            Array.Resize(ref _specBrains, specCount);
            Array.Resize(ref _specWorldQueries, specCount);
            Array.Resize(ref _specObsScratch, specCount);
            Array.Resize(ref _specCachedDecisions, specCount);
            Array.Resize(ref _specHasCachedDecision, specCount);
            Array.Resize(ref _specEvalThisTick, specCount);
            Array.Resize(ref _specAllowHeavyReplan, specCount);
            Array.Resize(ref _specWantsHeavyReplan, specCount);
            Array.Resize(ref _specPendingRingReplan, specCount);
            Array.Resize(ref _specAiSleeping, specCount);
            Array.Resize(ref _specPrevStance, specCount);
            Array.Resize(ref _specSleepSafeRadius, specCount);
            Array.Resize(ref _specLastEvalTick, specCount);
            Array.Resize(ref _specDecisionCalls, specCount);
            Array.Resize(ref _activeSpecIndices, specCount);
            for (int i = oldLen; i < specCount; i++)
            {
                var spec = State.Spectators.Spectators[i];
                _specWorldQueries[i] = new BotWorldQueryAdapter(this, i, isSpectator: true);
                _specObsScratch[i] = new BotObservationScratch();
                var brain = _spectatorBrainFactory(spec);
                brain.Reset(_sessionSeed, spec.Id, 250, State.MapKind);
                _specBrains[i] = brain;
                _specPrevStance[i] = spec.Stance;
                _specSleepSafeRadius[i] = State.Spectators.SafeRadius;
            }
        }

        private void EnsureBotObsScratchCapacity(int dropsCount, int podsCount, int specsCount)
        {
            int minGhosts = MatchState.ContenderCount + specsCount + 16;
            int minSpecs = specsCount + 16;
            for (int i = 0; i < _botObsScratch.Length; i++)
            {
                var scratch = _botObsScratch[i];
                if (dropsCount > scratch.Drops.Length)
                {
                    Array.Resize(ref scratch.Drops, Math.Max(dropsCount, scratch.Drops.Length * 2));
                }
                if (dropsCount > _botDropLosCache[i].Length)
                {
                    Array.Resize(ref _botDropLosCache[i], Math.Max(dropsCount, _botDropLosCache[i].Length * 2));
                }
                if (podsCount > scratch.Pods.Length)
                {
                    Array.Resize(ref scratch.Pods, Math.Max(podsCount, scratch.Pods.Length * 2));
                }
                if (minSpecs > scratch.Spectators.Length)
                {
                    Array.Resize(ref scratch.Spectators, Math.Max(minSpecs, scratch.Spectators.Length * 2));
                }
                if (minGhosts > scratch.Ghosts.Length)
                {
                    Array.Resize(ref scratch.Ghosts, Math.Max(minGhosts, scratch.Ghosts.Length * 2));
                }
            }

            for (int i = 0; i < _specObsScratch.Length; i++)
            {
                var scratch = _specObsScratch[i];
                if (dropsCount > scratch.Drops.Length)
                {
                    Array.Resize(ref scratch.Drops, Math.Max(dropsCount, scratch.Drops.Length * 2));
                }
                if (podsCount > scratch.Pods.Length)
                {
                    Array.Resize(ref scratch.Pods, Math.Max(podsCount, scratch.Pods.Length * 2));
                }
            }
        }

        private const int MaxSpectatorHeavyReplansPerTick = 4;

        private void StepBotBrains()
        {
            long brainT0 = Stopwatch.GetTimestamp();

            if (_detectionMemoriesDirty ||
                MathF.Abs(_lastDetectionSensorRange - TargetLockState.GetEffectiveMaxTargetRangeM(State)) > 0.01f)
            {
                UpdateObserverDetectionMemories(advanceAge: false);
                _detectionMemoriesDirty = false;
            }

            int terrainVer = State.Terrain.StructuralVersion;
            var drops = State.GroundDrops;
            for (int d = 0; d < drops.Count; d++)
            {
                var drop = drops[d];
                if (!drop.PickedUp && drop.HasPayload && drop.CachedGroundTerrainVersion != terrainVer)
                {
                    drop.CachedGroundY = State.Terrain.SampleHeight(drop.X, drop.Z);
                    drop.CachedGroundTerrainVersion = terrainVer;
                }
            }

            ulong worldGeoVersion = ((ulong)(uint)(State.SionCity?.ColVersion ?? 0) << 32) | (uint)terrainVer;

            int contenderCount = State.Contenders.Count;
            int activeBotCount = 0;
            for (int i = 0; i < contenderCount; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsHuman && !_externalEinheriControlled[i] && (c.IsGroundedActive || c.IsInDropPod) && _botBrains[i] is not null)
                {
                    activeBotCount++;
                }
                else
                {
                    _botHasDecisionScratch[i] = false;
                }
            }

            // Phase 0 (Spectators): Sequential deterministic wake/cadence + bounded heavy-replan budgeting (0 thread races)
            var specs = State.Spectators.Spectators;
            int specCount = specs.Count;
            EnsureSpectatorRuntimeCapacity(specCount);
            EnsureBotObsScratchCapacity(drops.Count, State.OrbitalDrop.ActivePods.Count, specCount);

            _specDecisionTick++;
            float safeRadius = State.Spectators.SafeRadius;
            for (int i = 0; i < specCount; i++)
            {
                var s = specs[i];
                _specEvalThisTick[i] = false;
                _specAllowHeavyReplan[i] = false;
                _specWantsHeavyReplan[i] = false;

                if (!s.Alive)
                {
                    _specAiSleeping[i] = false;
                    _specHasCachedDecision[i] = false;
                    _specPendingRingReplan[i] = false;
                    _specLastEvalTick[i] = 0;
                    continue;
                }

                bool stanceChanged = _specPrevStance[i] != s.Stance;
                if (stanceChanged)
                {
                    _specPrevStance[i] = s.Stance;
                    _specHasCachedDecision[i] = false;
                    _specAiSleeping[i] = false;
                    _specPendingRingReplan[i] = false;
                    _specLastEvalTick[i] = 0;
                    _sleepingSpectatorWalkers.Remove(s.Id);
                }

                if (s.Stance != SpectatorStance.Neutral)
                {
                    _specAiSleeping[i] = false;
                    _specEvalThisTick[i] = true;

                    bool closeExemplar = false;
                    if (s.Tier == SpectatorTier.Exemplar && s.TargetContenderId is { } tid &&
                        (uint)tid < (uint)contenderCount)
                    {
                        var tgt = State.Contenders[tid];
                        float tdx = tgt.X - s.X;
                        float tdz = tgt.Z - s.Z;
                        closeExemplar = tdx * tdx + tdz * tdz < 120f * 120f;
                    }

                    bool cadenceHit = closeExemplar
                        ? (((_specDecisionTick + i) & 1) == 0)
                        : (((_specDecisionTick + i) & 3) == 0);
                    _specWantsHeavyReplan[i] = stanceChanged || !_specHasCachedDecision[i] || cadenceHit;
                    continue;
                }

                // Neutral spectators
                if (s.Tier == SpectatorTier.Tourist)
                {
                    _specAiSleeping[i] = false;
                    _specEvalThisTick[i] = !_specHasCachedDecision[i] || ((_specDecisionTick + i) % 12 == 0);
                }
                else if (s.Tier == SpectatorTier.Patron)
                {
                    bool ringShifted = _specPendingRingReplan[i] ||
                                       MathF.Abs(safeRadius - _specSleepSafeRadius[i]) >= 10f ||
                                       (s.HasNeutralAnchor && MathF.Abs(safeRadius - s.NeutralAnchorSafeRadius) >= 10f);
                    if (ringShifted)
                    {
                        _specPendingRingReplan[i] = true;
                    }
                    if (_specAiSleeping[i])
                    {
                        if (ringShifted)
                        {
                            _specAiSleeping[i] = false;
                            _specLastEvalTick[i] = 0;
                            _sleepingSpectatorWalkers.Remove(s.Id);
                        }
                        else
                        {
                            // Zero-cost AI sleep once perched while Neutral
                            continue;
                        }
                    }

                    if (!_specHasCachedDecision[i] || ringShifted)
                    {
                        _specEvalThisTick[i] = true;
                        _specWantsHeavyReplan[i] = true;
                    }
                    else if ((_specDecisionTick + i) % 6 == 0)
                    {
                        _specEvalThisTick[i] = true;
                    }
                }
                else // Neutral Exemplar (Ruling #17 Fork 1 Option A)
                {
                    bool ringShifted = _specPendingRingReplan[i] ||
                                       MathF.Abs(safeRadius - _specSleepSafeRadius[i]) >= 10f ||
                                       (s.HasNeutralAnchor && MathF.Abs(safeRadius - s.NeutralAnchorSafeRadius) >= 10f);
                    if (ringShifted)
                    {
                        _specPendingRingReplan[i] = true;
                    }
                    bool is1HzPlanTick = !_specHasCachedDecision[i] || ringShifted || ((_specDecisionTick + i * 5) % 60 == 0);
                    if (_specAiSleeping[i])
                    {
                        if (!is1HzPlanTick)
                        {
                            continue;
                        }
                        if (ringShifted)
                        {
                            _specAiSleeping[i] = false;
                            _sleepingSpectatorWalkers.Remove(s.Id);
                        }
                        _specLastEvalTick[i] = 0;
                        _specEvalThisTick[i] = true;
                        _specWantsHeavyReplan[i] = true;
                    }
                    else
                    {
                        bool moveSteerTick = ((_specDecisionTick + i) % 6) == 0;
                        _specEvalThisTick[i] = is1HzPlanTick || moveSteerTick;
                        _specWantsHeavyReplan[i] = is1HzPlanTick;
                    }
                }
            }

            // Deterministic round-robin grant of up to MaxSpectatorHeavyReplansPerTick.
            // Reserve at least 1 heavy token/tick for Neutral spectators whenever any Neutral wants a heavy replan
            // so >=4 awake spectators can never starve Neutral Patrons or Option A Exemplars.
            int neutralWantsHeavy = 0;
            for (int i = 0; i < specCount; i++)
            {
                if (_specWantsHeavyReplan[i] && specs[i].Stance == SpectatorStance.Neutral)
                {
                    neutralWantsHeavy++;
                }
            }

            int grantedHeavy = 0;
            if (specCount > 0)
            {
                int awakeCap = neutralWantsHeavy > 0
                    ? MaxSpectatorHeavyReplansPerTick - 1
                    : MaxSpectatorHeavyReplansPerTick;
                int start = _specReplanCursor % specCount;
                for (int pass = 0; pass < 2 && grantedHeavy < MaxSpectatorHeavyReplansPerTick; pass++)
                {
                    bool wantAwake = pass == 0;
                    int passLimit = wantAwake ? awakeCap : MaxSpectatorHeavyReplansPerTick;
                    for (int k = 0; k < specCount && grantedHeavy < passLimit; k++)
                    {
                        int idx = (start + k) % specCount;
                        if (!_specWantsHeavyReplan[idx])
                        {
                            continue;
                        }
                        bool isAwake = specs[idx].Stance != SpectatorStance.Neutral;
                        if (isAwake != wantAwake)
                        {
                            continue;
                        }
                        _specAllowHeavyReplan[idx] = true;
                        grantedHeavy++;
                    }
                }
                _specReplanCursor = (start + 1) % specCount;
            }
            _specLastTickHeavyReplans = grantedHeavy;

            // Defer initial one-shot or pending ring-shrink Neutral Patron/Exemplar eval until it receives a heavy replan token
            int activeSpecCount = 0;
            for (int i = 0; i < specCount; i++)
            {
                if (_specEvalThisTick[i] &&
                    (!_specHasCachedDecision[i] || _specPendingRingReplan[i]) &&
                    specs[i].Stance == SpectatorStance.Neutral &&
                    specs[i].Tier != SpectatorTier.Tourist &&
                    !_specAllowHeavyReplan[i])
                {
                    _specEvalThisTick[i] = false;
                }

                if (_specEvalThisTick[i])
                {
                    _activeSpecIndices[activeSpecCount++] = i;
                }
            }

            int totalWork = contenderCount + activeSpecCount;
            int totalActive = activeBotCount + activeSpecCount;

            // Phase A: Read-only observation & bot/spectator decision (disjoint per slot; parallelized when enabled)
            if (totalActive > 0)
            {
                if (_enableParallelAi && totalActive >= 2)
                {
                    Parallel.For(0, totalWork, workIdx =>
                    {
                        if (workIdx < contenderCount)
                        {
                            EvaluateBotSlot(workIdx, worldGeoVersion);
                        }
                        else
                        {
                            EvaluateSpectatorSlot(_activeSpecIndices[workIdx - contenderCount]);
                        }
                    });
                }
                else
                {
                    for (int i = 0; i < contenderCount; i++)
                    {
                        EvaluateBotSlot(i, worldGeoVersion);
                    }
                    for (int k = 0; k < activeSpecCount; k++)
                    {
                        EvaluateSpectatorSlot(_activeSpecIndices[k]);
                    }
                }
            }

            // Phase B: Sequential deterministic commit in strict ascending contender & spectator ID order
            double toMs = 1000.0 / Stopwatch.Frequency;
            for (int i = 0; i < contenderCount; i++)
            {
                if (!_botHasDecisionScratch[i])
                {
                    continue;
                }

                long dtTicks = _botDecisionTimingScratch[i];
                ref var tel = ref _botTelemetry[i];
                double ms = dtTicks * toMs;
                tel = new BotSlotTelemetry(
                    tel.TotalDecisionStopwatchTicks + dtTicks,
                    tel.DecisionCalls + 1,
                    ms > tel.MaxDecisionMs ? ms : tel.MaxDecisionMs);

                ref readonly var decision = ref _botDecisionsScratch[i];
                var c = State.Contenders[i];
                MatchRules.ApplyBotDecision(State, i, in decision);
                c.AiTargetContenderId = decision.DiagnosticTargetContenderId;
                c.AimTracker.HasTarget = decision.DiagnosticTargetContenderId.HasValue;
                c.AimTracker.TargetId = decision.DiagnosticTargetContenderId ?? -1;
                c.AiAimSpreadRad = MatchRules.SanitizeFiniteClamp(decision.ExtraSpreadRad, 0f, MathF.PI);
            }

            for (int i = 0; i < specCount; i++)
            {
                var s = specs[i];
                if (!s.Alive)
                {
                    s.ResetCommands();
                    continue;
                }
                if (_specEvalThisTick[i])
                {
                    _specDecisionCalls[i]++;
                    _specTotalDecisionCalls++;
                    if (_specAllowHeavyReplan[i] &&
                        s.Stance == SpectatorStance.Neutral &&
                        s.Tier != SpectatorTier.Tourist)
                    {
                        s.HasNeutralAnchor = false;
                    }
                }
                if (_specHasCachedDecision[i])
                {
                    MatchRules.ApplySpectatorDecision(State, s, in _specCachedDecisions[i]);
                }
                else
                {
                    s.ResetCommands();
                }
            }

            LastStepBotBrainsMs = (Stopwatch.GetTimestamp() - brainT0) * toMs;
        }

        private void EvaluateSpectatorSlot(int specIndex)
        {
            var spec = State.Spectators.Spectators[specIndex];
            if (!spec.Alive)
            {
                return;
            }
            int lastTick = _specLastEvalTick[specIndex];
            int ticksSinceLastEval = lastTick > 0 ? Math.Max(1, _specDecisionTick - lastTick) : 1;
            float elapsedDt = MathF.Max(FixedDt, ticksSinceLastEval * FixedDt);
            bool allowHeavy = _specAllowHeavyReplan[specIndex];

            var brain = _specBrains[specIndex];
            BotObservation obs = BuildSpectatorObservation(specIndex, spec, _specObsScratch[specIndex], allowHeavy, elapsedDt);
            BotDecision decision = brain.Decide(in obs);
            _specCachedDecisions[specIndex] = decision;
            _specHasCachedDecision[specIndex] = true;
            _specLastEvalTick[specIndex] = _specDecisionTick;
            if (allowHeavy)
            {
                _specPendingRingReplan[specIndex] = false;
                _specSleepSafeRadius[specIndex] = State.Spectators.SafeRadius;
            }
        }

        private BotObservation BuildSpectatorObservation(
            int specIndex,
            SpectatorState spec,
            BotObservationScratch scratch,
            bool allowHeavyReplan,
            float elapsedDt)
        {
            var specPos = new Vector3(spec.X, spec.Y, spec.Z);
            var specQuat = new Quaternion(spec.CurrRotX, spec.CurrRotY, spec.CurrRotZ, spec.CurrRotW);
            if (specQuat.LengthSquared() < 1e-6f) specQuat = Quaternion.Identity;
            else specQuat = Quaternion.Normalize(specQuat);
            float specSpeed = MathF.Sqrt(spec.VelX * spec.VelX + spec.VelZ * spec.VelZ);
            float specEyeY = MatchRules.GetObserverEyeY(spec.Y, spec.Grid.Spec);

            // Compute mounted slots + inline weapon arc counts
            int mountedCount = 0;
            int inArc = 0;
            int outArc = 0;
            int disabled = 0;
            float aimY = float.IsFinite(spec.AimY) ? spec.AimY : spec.Y;
            for (int m = 0; m < spec.Grid.Mounted.Count && mountedCount < scratch.Mounted.Length; m++)
            {
                var mod = spec.Grid.Mounted[m];
                var hp = spec.Grid.ResolveHardpoint(mod);
                bool operational = hp is not null && spec.Grid.IsHardpointOperational(hp);
                var (minPitch, maxPitch) = hp is not null ? MatchRules.GetEffectivePitchArc(hp, mod.Spec) : (-10f, 30f);
                scratch.Mounted[mountedCount++] = new BotMountedSlot(
                    mod.HardpointId,
                    mod.Spec,
                    mod.Cooldown,
                    mod.CurrentTemp,
                    mod.CurrentPerformance,
                    operational,
                    minPitch,
                    maxPitch,
                    mod.FireGroupMask,
                    mod.ThermalLocked);

                if (mod.Spec.Kind == HardpointKind.Weapon)
                {
                    if (!operational)
                    {
                        disabled++;
                    }
                    else
                    {
                        Vector3 muzzle = ComputeWeaponMuzzle(specPos, spec.Yaw, spec.Grid.Spec, spec.AimX, spec.AimZ);
                        Vector3 aimDelta = new(spec.AimX - muzzle.X, aimY - muzzle.Y, spec.AimZ - muzzle.Z);
                        float pitchDeg = MatchRules.ComputeLocalPitchDeg(aimDelta, specQuat);
                        if (pitchDeg >= minPitch && pitchDeg <= maxPitch) inArc++;
                        else outArc++;
                    }
                }
            }

            var selfState = new BotSelfState(
                SlotId: spec.Id,
                SquadId: (byte)(spec.Stance == SpectatorStance.Neutral ? 250 : 251),
                SquadSize: 8,
                SquadRank: spec.Id % 8,
                Lifecycle: ContenderLifecycle.Active,
                RespawnsRemaining: 0,
                Kills: 0,
                Position: specPos,
                Velocity: new Vector3(spec.VelX, spec.VelY, spec.VelZ),
                Rotation: specQuat,
                Yaw: spec.Yaw,
                Speed: specSpeed,
                Chassis: spec.Grid.Spec,
                CoreHp: spec.Grid.CoreHp,
                MaxCoreHp: spec.Grid.MaxCoreHp,
                TotalArmorRatio: spec.Grid.TotalArmorRatio(),
                MaxThermalRatio: spec.MaxThermalRatio,
                LegIntegrity: spec.Grid.LegIntegrity,
                LoadoutVersion: 1,
                DamageVersion: 1,
                AimX: spec.AimX,
                AimY: spec.AimY,
                AimZ: spec.AimZ,
                DetectedByCount: 0,
                AllWeaponsOutOfArc: outArc > 0 && inArc == 0,
                InArcWeaponCount: inArc,
                OutOfArcWeaponCount: outArc,
                DisabledWeaponCount: disabled,
                TargetHoverAltY: float.IsFinite(spec.TargetHoverAltY) ? spec.TargetHoverAltY : 0f,
                InDropPod: false,
                PodPhase: OrbitalPodPhase.Popped,
                PodWaveIndex: 0,
                PodPosition: Vector3.Zero,
                PodVelocity: Vector3.Zero,
                PodYaw: spec.Yaw,
                PodLookForward: new Vector2(MathF.Sin(spec.Yaw), MathF.Cos(spec.Yaw)),
                PodLastAgl: 0f,
                PodTargetX: spec.X,
                PodTargetZ: spec.Z,
                AllowFlatRoofLanding: false,
                ActiveHoTRemainingSec: 0f,
                IsScrambling: spec.IsScrambling);

            // Spectator allies: up to 8 nearest awake spectators within 160m for combat deconfliction,
            // or up to 4 nearest alive spectators within 28m for Neutral Tourists so orbiting parades steer clear of parked perches.
            int allyCount = 0;
            bool includeNeutralTouristNeighbors = spec.Stance == SpectatorStance.Neutral && spec.Tier == SpectatorTier.Tourist;
            if (spec.Stance != SpectatorStance.Neutral || includeNeutralTouristNeighbors)
            {
                float maxAllySq = includeNeutralTouristNeighbors ? 28f * 28f : 160f * 160f;
                int maxAllies = includeNeutralTouristNeighbors ? 4 : 8;
                Span<int> topIdx = stackalloc int[8];
                Span<float> topDistSq = stackalloc float[8];
                var allSpecs = State.Spectators.Spectators;
                for (int j = 0; j < allSpecs.Count; j++)
                {
                    var other = allSpecs[j];
                    if (other.Id == spec.Id || !other.Alive)
                    {
                        continue;
                    }
                    if (!includeNeutralTouristNeighbors && other.Stance == SpectatorStance.Neutral)
                    {
                        continue;
                    }
                    float dx = other.X - spec.X;
                    float dz = other.Z - spec.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 > maxAllySq)
                    {
                        continue;
                    }
                    if (allyCount < maxAllies)
                    {
                        topIdx[allyCount] = j;
                        topDistSq[allyCount] = d2;
                        allyCount++;
                    }
                    else
                    {
                        int worst = 0;
                        for (int k = 1; k < maxAllies; k++)
                        {
                            if (topDistSq[k] > topDistSq[worst]) worst = k;
                        }
                        if (d2 < topDistSq[worst])
                        {
                            topIdx[worst] = j;
                            topDistSq[worst] = d2;
                        }
                    }
                }
                for (int k = 0; k < allyCount; k++)
                {
                    var other = allSpecs[topIdx[k]];
                    float coreRatio = other.Grid.MaxCoreHp > 0f ? Math.Clamp(other.Grid.CoreHp / other.Grid.MaxCoreHp, 0f, 1f) : 0f;
                    scratch.Allies[k] = new BotAllyState(
                        SlotId: other.Id,
                        IsSquadLeader: false,
                        SquadRank: other.Id % 8,
                        Lifecycle: ContenderLifecycle.Active,
                        Position: new Vector3(other.X, other.Y, other.Z),
                        Velocity: new Vector3(other.VelX, other.VelY, other.VelZ),
                        Yaw: other.Yaw,
                        ChassisId: other.Grid.Spec.Id,
                        CoreHpRatio: coreRatio,
                        TotalArmorRatio: other.Grid.TotalArmorRatio(),
                        MaxThermalRatio: other.MaxThermalRatio,
                        TargetContenderId: other.TargetContenderId,
                        InDropPod: false,
                        PodPhase: OrbitalPodPhase.Popped,
                        PodPosition: Vector3.Zero,
                        PodVelocity: Vector3.Zero,
                        PodYaw: other.Yaw,
                        PodLookForward: new Vector2(MathF.Sin(other.Yaw), MathF.Cos(other.Yaw)),
                        PodLastAgl: 0f);
                }
            }

            // FoW-pure VisibleContenders & RadarGhosts
            int visContCount = 0;
            int ghostCount = 0;
            float effSensorLimit = BotWorldQueryAdapter.SensorLimitMeters * State.Weather.GetSensorRangeMultiplier();
            float effSensorSq = effSensorLimit * effSensorLimit;

            if (spec.Stance == SpectatorStance.Neutral)
            {
                // Neutral Exemplars scan up to effSensorLimit; Neutral Tourists/Patrons use a 210m XZ prefilter (0 raycasts when distant).
                float maxContSq = spec.Tier == SpectatorTier.Exemplar
                    ? effSensorSq
                    : MathF.Min(effSensorSq, 210f * 210f);
                for (int i = 0; i < State.Contenders.Count && visContCount < scratch.Contenders.Length; i++)
                {
                    var c = State.Contenders[i];
                    if (!c.IsGroundedActive)
                    {
                        continue;
                    }
                    float dx = c.X - spec.X;
                    float dz = c.Z - spec.Z;
                    if (dx * dx + dz * dz > maxContSq)
                    {
                        continue;
                    }
                    float cAimY = MatchRules.GetTargetAimY(c.Y, c.Grid.Spec);
                    if (!HasLineOfSight(spec.X, specEyeY, spec.Z, c.X, cAimY, c.Z))
                    {
                        continue;
                    }
                    float coreRatio = c.Grid.MaxCoreHp > 0f ? Math.Clamp(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0f, 1f) : 0f;
                    scratch.Contenders[visContCount++] = new BotVisibleContender(
                        SlotId: c.Id,
                        SquadId: c.SquadId,
                        Position: new Vector3(c.X, c.Y, c.Z),
                        AimPosition: new Vector3(c.X, cAimY, c.Z),
                        Velocity: new Vector3(c.VelX, c.VelY, c.VelZ),
                        Yaw: c.Yaw,
                        Chassis: c.Grid.Spec,
                        CoreHpRatio: coreRatio,
                        TotalArmorRatio: c.Grid.TotalArmorRatio(),
                        MaxThermalRatio: c.MaxThermalRatio,
                        AimPoint: new Vector3(c.AimX, float.IsFinite(c.AimY) ? c.AimY : c.Y, c.AimZ),
                        IsFiring: c.FireCmd);
                }
            }
            else
            {
                int? primaryId = spec.TargetContenderId;
                if (primaryId.HasValue && (uint)primaryId.Value < (uint)State.Contenders.Count)
                {
                    var pt = State.Contenders[primaryId.Value];
                    if (spec.HasTargetLos && pt.IsGroundedActive && visContCount < scratch.Contenders.Length)
                    {
                        float cAimY = MatchRules.GetTargetAimY(pt.Y, pt.Grid.Spec);
                        float coreRatio = pt.Grid.MaxCoreHp > 0f ? Math.Clamp(pt.Grid.CoreHp / pt.Grid.MaxCoreHp, 0f, 1f) : 0f;
                        scratch.Contenders[visContCount++] = new BotVisibleContender(
                            SlotId: pt.Id,
                            SquadId: pt.SquadId,
                            Position: new Vector3(pt.X, pt.Y, pt.Z),
                            AimPosition: new Vector3(pt.X, cAimY, pt.Z),
                            Velocity: new Vector3(pt.VelX, pt.VelY, pt.VelZ),
                            Yaw: pt.Yaw,
                            Chassis: pt.Grid.Spec,
                            CoreHpRatio: coreRatio,
                            TotalArmorRatio: pt.Grid.TotalArmorRatio(),
                            MaxThermalRatio: pt.MaxThermalRatio,
                            AimPoint: new Vector3(pt.AimX, float.IsFinite(pt.AimY) ? pt.AimY : pt.Y, pt.AimZ),
                            IsFiring: pt.FireCmd);
                    }
                    else if (!spec.HasTargetLos && spec.TimeSinceLastSeen < SpectatorRing.TargetMemoryDuration && ghostCount < scratch.Ghosts.Length)
                    {
                        scratch.Ghosts[ghostCount++] = new BotRadarGhost(
                            LastSeenX: spec.LastKnownTargetX,
                            LastSeenZ: spec.LastKnownTargetZ,
                            LastSeenAge: spec.TimeSinceLastSeen,
                            FaintHorizonPing: false,
                            EntityId: pt.Id,
                            IsSpectator: false);
                    }
                }

                // Secondary contenders only if strictly in live LOS within sensor limit
                for (int i = 0; i < State.Contenders.Count && visContCount < scratch.Contenders.Length; i++)
                {
                    var c = State.Contenders[i];
                    if (!c.IsGroundedActive || (primaryId.HasValue && c.Id == primaryId.Value))
                    {
                        continue;
                    }
                    float dx = c.X - spec.X;
                    float dz = c.Z - spec.Z;
                    if (dx * dx + dz * dz > effSensorSq)
                    {
                        continue;
                    }
                    float cAimY = MatchRules.GetTargetAimY(c.Y, c.Grid.Spec);
                    if (!HasLineOfSight(spec.X, specEyeY, spec.Z, c.X, cAimY, c.Z))
                    {
                        continue;
                    }
                    float coreRatio = c.Grid.MaxCoreHp > 0f ? Math.Clamp(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0f, 1f) : 0f;
                    scratch.Contenders[visContCount++] = new BotVisibleContender(
                        SlotId: c.Id,
                        SquadId: c.SquadId,
                        Position: new Vector3(c.X, c.Y, c.Z),
                        AimPosition: new Vector3(c.X, cAimY, c.Z),
                        Velocity: new Vector3(c.VelX, c.VelY, c.VelZ),
                        Yaw: c.Yaw,
                        Chassis: c.Grid.Spec,
                        CoreHpRatio: coreRatio,
                        TotalArmorRatio: c.Grid.TotalArmorRatio(),
                        MaxThermalRatio: c.MaxThermalRatio,
                        AimPoint: new Vector3(c.AimX, float.IsFinite(c.AimY) ? c.AimY : c.Y, c.AimZ),
                        IsFiring: c.FireCmd);
                }
            }

            // Hostile ordnance within 140m for awakened spectators, or 95m for Neutral spectators near visible contenders
            int visOrdCount = 0;
            if ((spec.Stance != SpectatorStance.Neutral || visContCount > 0) && Ordnance.ActiveCount > 0)
            {
                float maxSpecOrdRange = spec.Stance != SpectatorStance.Neutral ? 140f : 95f;
                float maxSpecOrdSq = maxSpecOrdRange * maxSpecOrdRange;
                ulong selfStableId = SpectatorStableIdBase + (ulong)spec.Id;
                var pool = Ordnance.PoolSpan;
                Ordnance.GetActiveMasks(out ulong om0, out ulong om1, out ulong om2, out ulong om3);
                for (int wordIdx = 0; wordIdx < 4 && visOrdCount < scratch.Ordnance.Length; wordIdx++)
                {
                    ulong word = wordIdx switch { 0 => om0, 1 => om1, 2 => om2, _ => om3 };
                    int baseIdx = wordIdx << 6;
                    while (word != 0UL && visOrdCount < scratch.Ordnance.Length)
                    {
                        int idx = baseIdx + BitOperations.TrailingZeroCount(word);
                        word &= word - 1UL;
                        ref readonly var inst = ref pool[idx];
                        if (!inst.Active || inst.IsSpectatorShooter)
                        {
                            continue;
                        }
                        float dx = inst.Pos.X - spec.X;
                        float dz = inst.Pos.Z - spec.Z;
                        if (dx * dx + dz * dz > maxSpecOrdSq)
                        {
                            continue;
                        }
                        scratch.Ordnance[visOrdCount++] = new BotVisibleOrdnance(
                            OrdnanceId: inst.OrdnanceId,
                            Motion: inst.Def.Motion,
                            VisualShape: inst.Def.VisualShape,
                            Position: inst.Pos,
                            Velocity: inst.Vel,
                            ThreatRadius: MathF.Max(inst.Def.SplashRadius, inst.Def.ProximityRadius),
                            IsHostile: true,
                            IsTargetingSelf: inst.TargetStableId == selfStableId);
                    }
                }
            }

            // Exemplar ambush magnets: contested drops/pods & recent gunfire within 380m
            int visDropCount = 0;
            int visPodCount = 0;
            int gunfireCount = 0;
            if (spec.Tier == SpectatorTier.Exemplar)
            {
                const float maxInterestSq = 380f * 380f;
                var drops = State.GroundDrops;
                for (int d = 0; d < drops.Count && visDropCount < scratch.Drops.Length; d++)
                {
                    var drop = drops[d];
                    if (drop.PickedUp || !drop.HasPayload || !drop.IsContested)
                    {
                        continue;
                    }
                    float dx = drop.X - spec.X;
                    float dz = drop.Z - spec.Z;
                    if (dx * dx + dz * dz > maxInterestSq)
                    {
                        continue;
                    }
                    scratch.Drops[visDropCount++] = new BotVisibleDrop(
                        DropId: drop.Id,
                        X: drop.X,
                        Y: drop.CachedGroundY,
                        Z: drop.Z,
                        Chassis: drop.Chassis,
                        Module: drop.Module,
                        ChassisUpgradeScore: 0,
                        RepairKind: drop.RepairKind,
                        IsContested: true);
                }

                var pods = State.OrbitalDrop.ActivePods;
                for (int p = 0; p < pods.Count && visPodCount < scratch.Pods.Length; p++)
                {
                    var pod = pods[p];
                    if (!pod.IsContested && pod.PodKind == OrbitalPodKind.Contender)
                    {
                        continue;
                    }
                    float dx = pod.X - spec.X;
                    float dz = pod.Z - spec.Z;
                    if (dx * dx + dz * dz > maxInterestSq)
                    {
                        continue;
                    }
                    if (!pod.IsContested &&
                        !HasLineOfSight(spec.X, specEyeY, spec.Z, pod.X, pod.Y + 1.5f, pod.Z))
                    {
                        continue;
                    }
                    scratch.Pods[visPodCount++] = new BotVisiblePod(
                        PodId: pod.PodId,
                        PodKind: pod.PodKind,
                        ContenderId: pod.ContenderId,
                        Phase: pod.Phase,
                        Position: new Vector3(pod.X, pod.Y, pod.Z),
                        Velocity: new Vector3(pod.VelX, pod.VelY, pod.VelZ),
                        Chassis: pod.Chassis,
                        Module: pod.Module,
                        RepairKind: pod.RepairKind,
                        IsContested: pod.IsContested);
                }

                gunfireCount = State.CopyRecentGunfireWithin(
                    spec.X,
                    spec.Z,
                    380f,
                    6.0f,
                    scratch.Gunfire);
            }

            var (slotX, slotZ) = State.Spectators.GetPerimeterSlot(spec);
            float graceRemaining = MathF.Max(0f, SpectatorRing.GraceDuration - State.Time);
            float shrinkRate = (State.Time > SpectatorRing.GraceDuration &&
                                State.Time < SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration)
                ? (State.Spectators.StartRadius - State.Spectators.EndRadius) / SpectatorRing.ShrinkDuration
                : 0f;

            var matchCtx = new BotMatchContext(
                MatchTime: State.Time,
                Dt: elapsedDt,
                MaxSimTime: 0f,
                MapKind: State.MapKind,
                ArenaHalfExtent: State.Terrain.MapHalfExtent,
                SquadSize: 8,
                SafeRingCenterX: State.Spectators.SafeCenterX,
                SafeRingCenterZ: State.Spectators.SafeCenterZ,
                SafeRingRadius: State.Spectators.SafeRadius,
                SafeRingStartRadius: State.Spectators.StartRadius,
                SafeRingEndRadius: State.Spectators.EndRadius,
                SafeRingShrinkRateMps: shrinkRate,
                GraceRemainingSec: graceRemaining,
                DropWave: State.OrbitalDrop.WaveState,
                SafeRingFinalCenterX: State.Spectators.FinalCenterX,
                SafeRingFinalCenterZ: State.Spectators.FinalCenterZ);

            var specCtx = new BotSpectatorContext(
                Tier: spec.Tier,
                Stance: spec.Stance,
                AssignedTargetContenderId: spec.TargetContenderId,
                HasTargetLos: spec.HasTargetLos,
                LastKnownTargetX: spec.LastKnownTargetX,
                LastKnownTargetY: spec.LastKnownTargetY,
                LastKnownTargetZ: spec.LastKnownTargetZ,
                TimeSinceLastSeen: spec.TimeSinceLastSeen,
                PerimeterSlotX: slotX,
                PerimeterSlotZ: slotZ,
                RingOffset: spec.RingOffset,
                AllowHeavyReplan: allowHeavyReplan);

            return new BotObservation
            {
                Self = selfState,
                Mounted = scratch.Mounted.AsSpan(0, mountedCount),
                Cargo = ReadOnlySpan<ModuleSpec>.Empty,
                Allies = scratch.Allies.AsSpan(0, allyCount),
                VisibleContenders = scratch.Contenders.AsSpan(0, visContCount),
                RadarGhosts = scratch.Ghosts.AsSpan(0, ghostCount),
                VisibleSpectators = ReadOnlySpan<BotVisibleSpectator>.Empty,
                VisibleDrops = scratch.Drops.AsSpan(0, visDropCount),
                VisibleOrdnance = scratch.Ordnance.AsSpan(0, visOrdCount),
                VisiblePods = scratch.Pods.AsSpan(0, visPodCount),
                GunfirePings = scratch.Gunfire.AsSpan(0, gunfireCount),
                Match = matchCtx,
                World = _specWorldQueries[specIndex],
                Spectator = specCtx
            };
        }

        private void EvaluateBotSlot(int i, ulong worldGeoVersion)
        {
            var c = State.Contenders[i];
            if (c.IsHuman || _externalEinheriControlled[i] || (!c.IsGroundedActive && !c.IsInDropPod))
            {
                _botHasDecisionScratch[i] = false;
                return;
            }

            var brain = _botBrains[i];
            if (brain is null)
            {
                _botHasDecisionScratch[i] = false;
                return;
            }

            BotObservation obs = BuildBotObservation(c, _botObsScratch[i], _botDropLosCache[i], worldGeoVersion);
            long t0 = Stopwatch.GetTimestamp();
            BotDecision decision = brain.Decide(in obs);
            long dtTicks = Stopwatch.GetTimestamp() - t0;

            _botDecisionTimingScratch[i] = dtTicks;
            _botDecisionsScratch[i] = decision;
            _botHasDecisionScratch[i] = true;
        }

        private BotObservation BuildBotObservation(
            ContenderState self,
            BotObservationScratch scratch,
            DropLosCacheEntry[] dropCache,
            ulong worldGeoVersion)
        {
            var memState = State.GetOrCreateObserverState(self.Id);

            OrbitalPod? selfPod = null;
            if (self.IsInDropPod && self.ActivePodId is { } activePodId)
            {
                var pods = State.OrbitalDrop.ActivePods;
                for (int p = 0; p < pods.Count; p++)
                {
                    if (pods[p].PodId == activePodId)
                    {
                        selfPod = pods[p];
                        break;
                    }
                }
            }

            var selfState = new BotSelfState(
                SlotId: self.Id,
                SquadId: self.SquadId,
                SquadSize: State.SquadSize,
                SquadRank: State.GetSquadMemberRank(self.Id),
                Lifecycle: self.Lifecycle,
                RespawnsRemaining: self.RespawnsRemaining,
                Kills: self.Kills,
                Position: new Vector3(self.X, self.Y, self.Z),
                Velocity: new Vector3(self.VelX, self.VelY, self.VelZ),
                Rotation: new Quaternion(self.CurrRotX, self.CurrRotY, self.CurrRotZ, self.CurrRotW),
                Yaw: self.Yaw,
                Speed: self.Speed,
                Chassis: self.Grid.Spec,
                CoreHp: self.Grid.CoreHp,
                MaxCoreHp: self.Grid.MaxCoreHp,
                TotalArmorRatio: self.Grid.TotalArmorRatio(),
                MaxThermalRatio: self.MaxThermalRatio,
                LegIntegrity: self.Grid.LegIntegrity,
                LoadoutVersion: self.LoadoutVersion,
                DamageVersion: self.DamageVersion,
                AimX: self.AimX,
                AimY: self.AimY,
                AimZ: self.AimZ,
                DetectedByCount: memState.DetectedByCount,
                AllWeaponsOutOfArc: self.AllWeaponsOutOfArc,
                InArcWeaponCount: self.InArcWeaponCount,
                OutOfArcWeaponCount: self.OutOfArcWeaponCount,
                DisabledWeaponCount: self.DisabledWeaponCount,
                TargetHoverAltY: float.IsFinite(self.TargetHoverAltY) ? self.TargetHoverAltY : 0f,
                InDropPod: self.IsInDropPod,
                PodPhase: selfPod?.Phase ?? OrbitalPodPhase.Popped,
                PodWaveIndex: selfPod?.WaveIndex ?? 0,
                PodPosition: selfPod is not null ? new Vector3(selfPod.X, selfPod.Y, selfPod.Z) : Vector3.Zero,
                PodVelocity: selfPod is not null ? new Vector3(selfPod.VelX, selfPod.VelY, selfPod.VelZ) : Vector3.Zero,
                PodYaw: selfPod?.Yaw ?? self.Yaw,
                PodLookForward: selfPod is not null
                    ? new Vector2(selfPod.LookForwardX, selfPod.LookForwardZ)
                    : new Vector2(MathF.Sin(self.Yaw), MathF.Cos(self.Yaw)),
                PodLastAgl: selfPod?.LastAgl ?? 0f,
                PodTargetX: selfPod?.TargetX ?? self.X,
                PodTargetZ: selfPod?.TargetZ ?? self.Z,
                AllowFlatRoofLanding: selfPod?.AllowFlatRoofLanding ?? false,
                ActiveHoTRemainingSec: self.ActiveHoTRemainingSec,
                RingClearanceAggro: State.Spectators.GetContenderClearanceAggro(self.Id),
                IsScrambling: self.IsScrambling,
                StoredNanokits: self.StoredNanokits,
                StoredRepairPatches: self.StoredRepairPatches,
                RepairChannelKind: self.RepairChannelKind,
                RepairChannelProgress: self.RepairChannelKind != FieldRepairKind.None && MatchState.GetRepairChannelDurationSec(self.RepairChannelKind) > 0f
                    ? Math.Clamp(self.RepairChannelElapsedSec / MatchState.GetRepairChannelDurationSec(self.RepairChannelKind), 0f, 1f)
                    : 0f,
                ChassisSwapChannelProgress: self.ChassisSwapChannelSec > 0f
                    ? Math.Clamp(self.ChassisSwapChannelSec / MatchState.ChassisSwapChannelDurationSec, 0f, 1f)
                    : 0f,
                ActiveHoTKind: self.ActiveHoTKind,
                ActiveHoTPauseSec: self.ActiveHoTPauseSec);

            int mountedCount = 0;
            for (int m = 0; m < self.Grid.Mounted.Count && mountedCount < scratch.Mounted.Length; m++)
            {
                var mod = self.Grid.Mounted[m];
                var hp = self.Grid.ResolveHardpoint(mod);
                bool operational = hp is not null && self.Grid.IsHardpointOperational(hp);
                var (minPitch, maxPitch) = hp is not null ? MatchRules.GetEffectivePitchArc(hp, mod.Spec) : (-10f, 30f);
                scratch.Mounted[mountedCount++] = new BotMountedSlot(
                    mod.HardpointId,
                    mod.Spec,
                    mod.Cooldown,
                    mod.CurrentTemp,
                    mod.CurrentPerformance,
                    operational,
                    minPitch,
                    maxPitch,
                    mod.FireGroupMask,
                    mod.ThermalLocked);
            }

            int cargoCount = 0;
            for (int c = 0; c < self.Grid.Cargo.Count && cargoCount < scratch.Cargo.Length; c++)
            {
                scratch.Cargo[cargoCount++] = self.Grid.Cargo[c];
            }

            int allyCount = 0;
            if (State.SquadSize > 1)
            {
                var leader = State.GetSquadLeader(self.SquadId);
                var pods = State.OrbitalDrop.ActivePods;
                for (int i = 0; i < State.Contenders.Count && allyCount < scratch.Allies.Length; i++)
                {
                    var other = State.Contenders[i];
                    if (other.Id == self.Id || !State.AreAllies(self.Id, other.Id))
                    {
                        continue;
                    }
                    if (!other.Alive && !other.IsInDropPod)
                    {
                        continue;
                    }

                    OrbitalPod? otherPod = null;
                    if (other.IsInDropPod && other.ActivePodId is { } otherPodId)
                    {
                        for (int p = 0; p < pods.Count; p++)
                        {
                            if (pods[p].PodId == otherPodId)
                            {
                                otherPod = pods[p];
                                break;
                            }
                        }
                    }

                    scratch.Allies[allyCount++] = new BotAllyState(
                        SlotId: other.Id,
                        IsSquadLeader: leader is not null && leader.Id == other.Id,
                        SquadRank: State.GetSquadMemberRank(other.Id),
                        Lifecycle: other.Lifecycle,
                        Position: new Vector3(other.X, other.Y, other.Z),
                        Velocity: new Vector3(other.VelX, other.VelY, other.VelZ),
                        Yaw: other.Yaw,
                        ChassisId: other.Grid.Spec.Id,
                        CoreHpRatio: other.Grid.MaxCoreHp > 0f ? Math.Clamp(other.Grid.CoreHp / other.Grid.MaxCoreHp, 0f, 1f) : 0f,
                        TotalArmorRatio: other.Grid.TotalArmorRatio(),
                        MaxThermalRatio: other.MaxThermalRatio,
                        TargetContenderId: other.AiTargetContenderId,
                        InDropPod: other.IsInDropPod,
                        PodPhase: otherPod?.Phase ?? OrbitalPodPhase.Popped,
                        PodPosition: otherPod is not null ? new Vector3(otherPod.X, otherPod.Y, otherPod.Z) : Vector3.Zero,
                        PodVelocity: otherPod is not null ? new Vector3(otherPod.VelX, otherPod.VelY, otherPod.VelZ) : Vector3.Zero,
                        PodYaw: otherPod?.Yaw ?? other.Yaw,
                        PodLookForward: otherPod is not null
                            ? new Vector2(otherPod.LookForwardX, otherPod.LookForwardZ)
                            : new Vector2(MathF.Sin(other.Yaw), MathF.Cos(other.Yaw)),
                        PodLastAgl: otherPod?.LastAgl ?? 0f);
                }
            }

            float effBotSensor = BotWorldQueryAdapter.SensorLimitMeters * State.Weather.GetSensorRangeMultiplier();
            float effBotSensorSq = effBotSensor * effBotSensor;

            int visContCount = 0;
            int ghostCount = 0;
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (c.Id == self.Id || State.AreAllies(self.Id, c.Id))
                {
                    continue;
                }
                if (!memState.TryGetContenderContact(c.Id, out var mem))
                {
                    continue;
                }

                float cdx = c.X - self.X;
                float cdy = c.Y - self.Y;
                float cdz = c.Z - self.Z;
                bool withinBotSensor = (cdx * cdx + cdy * cdy + cdz * cdz) <= effBotSensorSq;

                if (mem.VisibleToPlayer && withinBotSensor && c.IsGroundedActive && visContCount < scratch.Contenders.Length)
                {
                    float coreRatio = c.Grid.MaxCoreHp > 0f ? Math.Clamp(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0f, 1f) : 0f;
                    scratch.Contenders[visContCount++] = new BotVisibleContender(
                        SlotId: c.Id,
                        SquadId: c.SquadId,
                        Position: new Vector3(c.X, c.Y, c.Z),
                        AimPosition: new Vector3(c.X, MatchRules.GetTargetAimY(c.Y, c.Grid.Spec), c.Z),
                        Velocity: new Vector3(c.VelX, c.VelY, c.VelZ),
                        Yaw: c.Yaw,
                        Chassis: c.Grid.Spec,
                        CoreHpRatio: coreRatio,
                        TotalArmorRatio: c.Grid.TotalArmorRatio(),
                        MaxThermalRatio: c.MaxThermalRatio,
                        AimPoint: new Vector3(c.AimX, float.IsFinite(c.AimY) ? c.AimY : c.Y, c.AimZ),
                        IsFiring: c.FireCmd);
                }
                else if (c.Alive && (!mem.VisibleToPlayer || !withinBotSensor) && MatchState.IsContactOnRadar(in mem) && ghostCount < scratch.Ghosts.Length)
                {
                    scratch.Ghosts[ghostCount++] = new BotRadarGhost(
                        LastSeenX: mem.LastSeenX,
                        LastSeenZ: mem.LastSeenZ,
                        LastSeenAge: mem.LastSeenAge,
                        FaintHorizonPing: mem.FaintHorizonPing,
                        EntityId: c.Id,
                        IsSpectator: false);
                }
            }

            int visSpecCount = 0;
            var specs = State.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                if (!s.Alive)
                {
                    continue;
                }
                if (!memState.TryGetSpectatorContact(s.Id, out var smem))
                {
                    continue;
                }

                if (smem.VisibleToPlayer && visSpecCount < scratch.Spectators.Length)
                {
                    float sCoreRatio = s.Grid.MaxCoreHp > 0f ? Math.Clamp(s.Grid.CoreHp / s.Grid.MaxCoreHp, 0f, 1f) : 0f;
                    scratch.Spectators[visSpecCount++] = new BotVisibleSpectator(
                        SpectatorId: s.Id,
                        Tier: s.Tier,
                        Stance: s.Stance,
                        Position: new Vector3(s.X, s.Y, s.Z),
                        AimPosition: new Vector3(s.X, MatchRules.GetTargetAimY(s.Y, s.Grid.Spec), s.Z),
                        Velocity: new Vector3(s.VelX, s.VelY, s.VelZ),
                        CoreHpRatio: sCoreRatio,
                        TotalArmorRatio: s.Grid.TotalArmorRatio(),
                        IsTargetingSelf: s.Stance != SpectatorStance.Neutral && s.TargetContenderId == self.Id);
                }
                else if (!smem.VisibleToPlayer && MatchState.IsContactOnRadar(in smem) && ghostCount < scratch.Ghosts.Length)
                {
                    scratch.Ghosts[ghostCount++] = new BotRadarGhost(
                        LastSeenX: smem.LastSeenX,
                        LastSeenZ: smem.LastSeenZ,
                        LastSeenAge: smem.LastSeenAge,
                        FaintHorizonPing: smem.FaintHorizonPing,
                        EntityId: s.Id,
                        IsSpectator: true);
                }
            }

            int visDropCount = 0;
            float maxDropRange = self.IsInDropPod ? 260f : 345f;
            float maxDropRangeSq = maxDropRange * maxDropRange;
            const float contestedDropRangeSq = 1800f * 1800f;
            float selfEyeY = MatchRules.GetObserverEyeY(self.Y, self.Grid.Spec);
            float eyeX = self.X;
            float eyeY = selfEyeY + 0.5f;
            float eyeZ = self.Z;
            int poseEpoch = _botPoseEpochs[self.Id];
            var drops = State.GroundDrops;
            for (int d = 0; d < drops.Count; d++)
            {
                var drop = drops[d];
                if (drop.PickedUp || !drop.HasPayload)
                {
                    continue;
                }
                float dx = drop.X - self.X;
                float dz = drop.Z - self.Z;
                float d2 = dx * dx + dz * dz;
                float groundY = drop.CachedGroundY;
                if (drop.IsContested)
                {
                    if (d2 > contestedDropRangeSq)
                    {
                        continue;
                    }
                }
                else
                {
                    if (d2 > maxDropRangeSq)
                    {
                        continue;
                    }
                    ref var cached = ref dropCache[d];
                    float edx = eyeX - cached.EyeX;
                    float edy = eyeY - cached.EyeY;
                    float edz = eyeZ - cached.EyeZ;
                    float moveThresholdSq = d2 < 3600f ? 0.25f : 2.25f;
                    bool cacheValid = cached.DropId == drop.Id
                        && cached.WorldGeoVersion == worldGeoVersion
                        && cached.PoseEpoch == poseEpoch
                        && (edx * edx + edy * edy + edz * edz) <= moveThresholdSq;
                    bool visible;
                    if (cacheValid)
                    {
                        visible = cached.Visible;
                    }
                    else
                    {
                        visible = HasLineOfSight(eyeX, eyeY, eyeZ, drop.X, groundY + 1.25f, drop.Z);
                        cached = new DropLosCacheEntry
                        {
                            DropId = drop.Id,
                            WorldGeoVersion = worldGeoVersion,
                            PoseEpoch = poseEpoch,
                            EyeX = eyeX,
                            EyeY = eyeY,
                            EyeZ = eyeZ,
                            Visible = visible
                        };
                    }
                    if (!visible)
                    {
                        continue;
                    }
                }
                int upgradeScore = drop.Chassis is not null ? Catalog.GetChassisUpgradeScore(drop.Chassis) : 0;
                scratch.Drops[visDropCount++] = new BotVisibleDrop(
                    DropId: drop.Id,
                    X: drop.X,
                    Y: groundY,
                    Z: drop.Z,
                    Chassis: drop.Chassis,
                    Module: drop.Module,
                    ChassisUpgradeScore: upgradeScore,
                    RepairKind: drop.RepairKind,
                    IsContested: drop.IsContested);
            }

            int visOrdCount = 0;
            if (Ordnance.ActiveCount > 0)
            {
                const float maxOrdRangeSq = 300f * 300f;
                ulong selfStableId = ContenderStableIdBase + (ulong)self.Id;
                var pool = Ordnance.PoolSpan;
                Ordnance.GetActiveMasks(out ulong om0, out ulong om1, out ulong om2, out ulong om3);
                for (int wordIdx = 0; wordIdx < 4 && visOrdCount < scratch.Ordnance.Length; wordIdx++)
                {
                    ulong word = wordIdx switch
                    {
                        0 => om0,
                        1 => om1,
                        2 => om2,
                        _ => om3
                    };
                    int baseIdx = wordIdx << 6;
                    while (word != 0UL && visOrdCount < scratch.Ordnance.Length)
                    {
                        int i = baseIdx + BitOperations.TrailingZeroCount(word);
                        word &= word - 1UL;
                        ref readonly var inst = ref pool[i];
                        if (!inst.Active)
                        {
                            continue;
                        }
                        float dx = inst.Pos.X - self.X;
                        float dz = inst.Pos.Z - self.Z;
                        if (dx * dx + dz * dz > maxOrdRangeSq)
                        {
                            continue;
                        }
                        if (!IsPointInPeerPvs(self.Id, inst.Pos.X, inst.Pos.Y, inst.Pos.Z))
                        {
                            continue;
                        }

                        bool isHostile = inst.IsSpectatorShooter ||
                                         (inst.ShooterContenderId != self.Id && !State.AreAllies(self.Id, inst.ShooterContenderId));
                        scratch.Ordnance[visOrdCount++] = new BotVisibleOrdnance(
                            OrdnanceId: inst.OrdnanceId,
                            Motion: inst.Def.Motion,
                            VisualShape: inst.Def.VisualShape,
                            Position: inst.Pos,
                            Velocity: inst.Vel,
                            ThreatRadius: MathF.Max(inst.Def.SplashRadius, inst.Def.ProximityRadius),
                            IsHostile: isHostile,
                            IsTargetingSelf: inst.TargetStableId == selfStableId);
                    }
                }
            }

            int visPodCount = 0;
            float effPodSensor = TargetLockState.GetEffectiveMaxTargetRangeM(State);
            float maxPodSensorSq = effPodSensor * effPodSensor;
            var activePods = State.OrbitalDrop.ActivePods;
            for (int p = 0; p < activePods.Count; p++)
            {
                var pod = activePods[p];
                bool isOwnOrAlly = pod.PodKind == OrbitalPodKind.Contender &&
                                   (pod.ContenderId == self.Id || State.AreAllies(self.Id, pod.ContenderId));
                if (!isOwnOrAlly)
                {
                    float pdx = pod.X - self.X;
                    float pdy = pod.Y - self.Y;
                    float pdz = pod.Z - self.Z;
                    if (pod.IsContested)
                    {
                        if (pdx * pdx + pdz * pdz > contestedDropRangeSq)
                        {
                            continue;
                        }
                    }
                    else if (pdx * pdx + pdy * pdy + pdz * pdz > maxPodSensorSq ||
                        !IsPointInPeerPvs(self.Id, pod.X, pod.Y + 1.5f, pod.Z))
                    {
                        continue;
                    }
                }

                scratch.Pods[visPodCount++] = new BotVisiblePod(
                    PodId: pod.PodId,
                    PodKind: pod.PodKind,
                    ContenderId: pod.ContenderId,
                    Phase: pod.Phase,
                    Position: new Vector3(pod.X, pod.Y, pod.Z),
                    Velocity: new Vector3(pod.VelX, pod.VelY, pod.VelZ),
                    Chassis: pod.Chassis,
                    Module: pod.Module,
                    RepairKind: pod.RepairKind,
                    IsContested: pod.IsContested);
            }

            int gunfireCount = State.CopyRecentGunfireWithin(
                self.X,
                self.Z,
                340f,
                MatchState.GunfirePingTtlSeconds,
                scratch.Gunfire);

            float graceRemaining = MathF.Max(0f, SpectatorRing.GraceDuration - State.Time);
            float shrinkRate = (State.Time > SpectatorRing.GraceDuration &&
                                State.Time < SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration)
                ? (State.Spectators.StartRadius - State.Spectators.EndRadius) / SpectatorRing.ShrinkDuration
                : 0f;

            var matchCtx = new BotMatchContext(
                MatchTime: State.Time,
                Dt: FixedDt,
                MaxSimTime: 0f,
                MapKind: State.MapKind,
                ArenaHalfExtent: State.Terrain.MapHalfExtent,
                SquadSize: State.SquadSize,
                SafeRingCenterX: State.Spectators.SafeCenterX,
                SafeRingCenterZ: State.Spectators.SafeCenterZ,
                SafeRingRadius: State.Spectators.SafeRadius,
                SafeRingStartRadius: State.Spectators.StartRadius,
                SafeRingEndRadius: State.Spectators.EndRadius,
                SafeRingShrinkRateMps: shrinkRate,
                GraceRemainingSec: graceRemaining,
                DropWave: State.OrbitalDrop.WaveState,
                SafeRingFinalCenterX: State.Spectators.FinalCenterX,
                SafeRingFinalCenterZ: State.Spectators.FinalCenterZ);

            return new BotObservation
            {
                Self = selfState,
                Mounted = scratch.Mounted.AsSpan(0, mountedCount),
                Cargo = scratch.Cargo.AsSpan(0, cargoCount),
                Allies = scratch.Allies.AsSpan(0, allyCount),
                VisibleContenders = scratch.Contenders.AsSpan(0, visContCount),
                RadarGhosts = scratch.Ghosts.AsSpan(0, ghostCount),
                VisibleSpectators = scratch.Spectators.AsSpan(0, visSpecCount),
                VisibleDrops = scratch.Drops.AsSpan(0, visDropCount),
                VisibleOrdnance = scratch.Ordnance.AsSpan(0, visOrdCount),
                VisiblePods = scratch.Pods.AsSpan(0, visPodCount),
                GunfirePings = scratch.Gunfire.AsSpan(0, gunfireCount),
                Match = matchCtx,
                World = _worldQueries[self.Id]
            };
        }

        private void UpdateObserverDetectionMemories(bool advanceAge = true)
        {
            float sensorMult = State.Weather.GetSensorRangeMultiplier();
            bool hasWeatherSightLimit = sensorMult < 0.999f;
            float maxSensorRange = TargetLockState.GetEffectiveMaxTargetRangeM(State);
            _lastDetectionSensorRange = maxSensorRange;
            float maxSensorRangeSq = maxSensorRange * maxSensorRange;
            int contenderCount = State.Contenders.Count;
            int specCount = State.Spectators.Spectators.Count;

            // Sequential pre-size of every observer's spectator contact arrays and PVS table before parallel Pass 2
            if (specCount > _spectatorPvs.GetLength(1))
            {
                var resized = new bool[MatchState.ContenderCount, specCount];
                int oldRows = _spectatorPvs.GetLength(0);
                int oldCols = _spectatorPvs.GetLength(1);
                for (int r = 0; r < oldRows; r++)
                {
                    for (int c = 0; c < oldCols; c++)
                    {
                        resized[r, c] = _spectatorPvs[r, c];
                    }
                }
                _spectatorPvs = resized;
            }
            for (int h = 0; h < contenderCount; h++)
            {
                State.GetOrCreateObserverState(State.Contenders[h].Id).EnsureSpectatorCapacity(specCount);
            }

            // Pass 1: compute directed contender-to-contender LOS once per grounded alive non-ally pair (row-disjoint by h).
            if (_enableParallelAi && contenderCount >= 2)
            {
                Parallel.For(0, contenderCount, h => ComputeDirectContenderLosRow(h, hasWeatherSightLimit, maxSensorRangeSq));
            }
            else
            {
                for (int h = 0; h < contenderCount; h++)
                {
                    ComputeDirectContenderLosRow(h, hasWeatherSightLimit, maxSensorRangeSq);
                }
            }

            // Pass 2: update contact memories, PVS, and spectator detection for ALL contender slots (row-disjoint by h).
            if (_enableParallelAi && contenderCount >= 2)
            {
                Parallel.For(0, contenderCount, h => UpdateObserverDetectionRow(h, advanceAge, sensorMult, hasWeatherSightLimit, maxSensorRangeSq));
            }
            else
            {
                for (int h = 0; h < contenderCount; h++)
                {
                    UpdateObserverDetectionRow(h, advanceAge, sensorMult, hasWeatherSightLimit, maxSensorRangeSq);
                }
            }
        }

        private void ComputeDirectContenderLosRow(int h, bool hasWeatherSightLimit, float maxSensorRangeSq)
        {
            var obs = State.Contenders[h];
            int contenderCount = State.Contenders.Count;
            if (!obs.IsGroundedActive)
            {
                for (int i = 0; i < contenderCount; i++)
                {
                    _directContenderLos[obs.Id, i] = false;
                }
                return;
            }

            float pEyeY = MatchRules.GetObserverEyeY(obs.Y, obs.Grid.Spec);
            for (int i = 0; i < contenderCount; i++)
            {
                var c = State.Contenders[i];
                if (c.Id == obs.Id || !c.IsGroundedActive || State.AreAllies(obs.Id, c.Id))
                {
                    _directContenderLos[obs.Id, c.Id] = false;
                    continue;
                }

                if (hasWeatherSightLimit)
                {
                    float dx = c.X - obs.X;
                    float dy = c.Y - obs.Y;
                    float dz = c.Z - obs.Z;
                    if (dx * dx + dy * dy + dz * dz > maxSensorRangeSq)
                    {
                        _directContenderLos[obs.Id, c.Id] = false;
                        continue;
                    }
                }

                _directContenderLos[obs.Id, c.Id] = HasLineOfSight(
                    obs.X, pEyeY, obs.Z,
                    c.X, MatchRules.GetTargetAimY(c.Y, c.Grid.Spec), c.Z);
            }
        }

        private void UpdateObserverDetectionRow(
            int h,
            bool advanceAge,
            float sensorMult,
            bool hasWeatherSightLimit,
            float maxSensorRangeSq)
        {
            var obs = State.Contenders[h];
            var memState = State.GetOrCreateObserverState(obs.Id);
            if (!obs.Alive)
            {
                memState.DetectedByCount = 0;
                for (int i = 0; i < State.Contenders.Count; i++)
                {
                    _contenderPvs[obs.Id, i] = i == obs.Id;
                }
                for (int i = 0; i < State.Spectators.Spectators.Count; i++)
                {
                    _spectatorPvs[obs.Id, i] = false;
                }
                memState.ClearVisibilityFlags();
                return;
            }

            float pEyeY = MatchRules.GetObserverEyeY(obs.Y, obs.Grid.Spec);
            int detectedBy = 0;
            bool fullPvsObserver = obs.IsHuman;
            bool obsInDropPod = obs.IsInDropPod;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (c.Id == obs.Id)
                {
                    _contenderPvs[obs.Id, i] = true;
                    continue;
                }

                ref var mem = ref memState.GetOrCreateContenderContactRef(c.Id);
                if (State.AreAllies(obs.Id, c.Id))
                {
                    bool allyAlive = c.Alive || c.IsInDropPod;
                    _contenderPvs[obs.Id, i] = allyAlive;
                    if (allyAlive)
                    {
                        mem.VisibleToPlayer = true;
                        mem.FaintHorizonPing = false;
                        mem.LastSeenAge = 0f;
                        mem.LastSeenX = c.X;
                        mem.LastSeenZ = c.Z;
                        mem.HasEverBeenSeen = true;
                    }
                    else
                    {
                        mem.VisibleToPlayer = false;
                        mem.FaintHorizonPing = false;
                        mem.LastSeenAge = float.PositiveInfinity;
                    }
                    continue;
                }

                if (!c.Alive)
                {
                    mem.VisibleToPlayer = false;
                    mem.FaintHorizonPing = false;
                    mem.LastSeenAge = float.PositiveInfinity;
                    _contenderPvs[obs.Id, i] = false;
                    continue;
                }

                // Drop-pod freefall/landing never records ground radar ghosts across the map;
                // network PVS for human observers still runs via ComputeConservativePvs.
                if (obsInDropPod || c.IsInDropPod)
                {
                    mem.VisibleToPlayer = false;
                    mem.FaintHorizonPing = false;
                    if (advanceAge && mem.HasEverBeenSeen)
                    {
                        mem.LastSeenAge += FixedDt;
                    }
                    _contenderPvs[obs.Id, i] = !EnableNetworkPvs ||
                        (fullPvsObserver && ComputeConservativePvs(obs, pEyeY, c.X, c.Y, c.Z, c.Grid.Spec));
                    continue;
                }

                float dxC = c.X - obs.X;
                float dzC = c.Z - obs.Z;
                float distSqC = dxC * dxC + dzC * dzC;

                bool obsSees = _directContenderLos[obs.Id, c.Id];

                if (obsSees)
                {
                    mem.VisibleToPlayer = true;
                    mem.FaintHorizonPing = false;
                    mem.LastSeenAge = 0f;
                    mem.LastSeenX = c.X;
                    mem.LastSeenZ = c.Z;
                    mem.HasEverBeenSeen = true;
                }
                else
                {
                    mem.VisibleToPlayer = false;
                    mem.FaintHorizonPing = false;
                    if (advanceAge && mem.HasEverBeenSeen)
                    {
                        mem.LastSeenAge += FixedDt;
                    }
                }

                _contenderPvs[obs.Id, i] = !EnableNetworkPvs || obsSees ||
                    (fullPvsObserver && ComputeConservativePvs(obs, pEyeY, c.X, c.Y, c.Z, c.Grid.Spec));

                float detectedRange = 240f * sensorMult;
                if (distSqC <= detectedRange * detectedRange && _directContenderLos[c.Id, obs.Id])
                {
                    detectedBy++;
                }
            }

            float maxHorizonRange = MatchState.TouristHorizonMaxRange * sensorMult;
            float maxHorizonSq = maxHorizonRange * maxHorizonRange;
            float botNeutralSpecRange = 320f * sensorMult;
            float botNeutralSpecRangeSq = botNeutralSpecRange * botNeutralSpecRange;
            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                ref var mem = ref memState.GetOrCreateSpectatorContactRef(s.Id);
                if (!s.Alive)
                {
                    mem.VisibleToPlayer = false;
                    mem.FaintHorizonPing = false;
                    mem.LastSeenAge = float.PositiveInfinity;
                    _spectatorPvs[obs.Id, i] = false;
                    continue;
                }

                float sdx = s.X - obs.X;
                float sdy = s.Y - obs.Y;
                float sdz = s.Z - obs.Z;
                float sDistSq = sdx * sdx + sdz * sdz;
                float sDist3Sq = sDistSq + sdy * sdy;

                if (obsInDropPod)
                {
                    mem.VisibleToPlayer = false;
                    mem.FaintHorizonPing = false;
                    if (advanceAge && mem.HasEverBeenSeen)
                    {
                        mem.LastSeenAge += FixedDt;
                    }
                    _spectatorPvs[obs.Id, i] = !EnableNetworkPvs ||
                        (fullPvsObserver &&
                         (s.Stance != SpectatorStance.Neutral || sDistSq <= 260f * 260f) &&
                         ComputeConservativePvs(obs, pEyeY, s.X, s.Y, s.Z, s.Grid.Spec));
                    continue;
                }

                if (!fullPvsObserver && s.Stance == SpectatorStance.Neutral && sDistSq > botNeutralSpecRangeSq)
                {
                    mem.VisibleToPlayer = false;
                    mem.FaintHorizonPing = false;
                    if (advanceAge && mem.HasEverBeenSeen)
                    {
                        mem.LastSeenAge += FixedDt;
                    }
                    _spectatorPvs[obs.Id, i] = !EnableNetworkPvs;
                    continue;
                }

                bool obsSees = (!hasWeatherSightLimit || sDist3Sq <= maxSensorRangeSq) && HasLineOfSight(
                    obs.X, pEyeY, obs.Z,
                    s.X, MatchRules.GetTargetAimY(s.Y, s.Grid.Spec), s.Z);

                if (obsSees)
                {
                    mem.VisibleToPlayer = true;
                    mem.FaintHorizonPing = false;
                    mem.LastSeenAge = 0f;
                    mem.LastSeenX = s.X;
                    mem.LastSeenZ = s.Z;
                    mem.HasEverBeenSeen = true;
                }
                else
                {
                    mem.VisibleToPlayer = false;
                    if (advanceAge && mem.HasEverBeenSeen)
                    {
                        mem.LastSeenAge += FixedDt;
                    }

                    bool horizonPing = mem.FaintHorizonPing;
                    if (fullPvsObserver && s.RadarSignature >= 0.9f && sDistSq <= maxHorizonSq)
                    {
                        if (s.Stance != SpectatorStance.Neutral ||
                            State.Time <= 0.05f ||
                            (((int)(State.Time * 60f + 0.5f) + s.Id) % 3) == 0)
                        {
                            horizonPing = HasLineOfSight(
                                obs.X, pEyeY + 14f, obs.Z,
                                s.X, MatchRules.GetTargetAimY(s.Y, s.Grid.Spec) + 14f, s.Z);
                        }
                    }
                    else
                    {
                        horizonPing = false;
                    }
                    mem.FaintHorizonPing = horizonPing;
                }

                _spectatorPvs[obs.Id, i] = !EnableNetworkPvs ||
                    obsSees ||
                    (fullPvsObserver &&
                     (s.Stance != SpectatorStance.Neutral || sDistSq <= 260f * 260f) &&
                     ComputeConservativePvs(obs, pEyeY, s.X, s.Y, s.Z, s.Grid.Spec));

                if (s.Stance != SpectatorStance.Neutral &&
                    s.TargetContenderId == obs.Id &&
                    s.HasTargetLos)
                {
                    detectedBy++;
                }
            }

            memState.DetectedByCount = detectedBy;
        }

        private bool ComputeConservativePvs(
            ContenderState obs,
            float obsEyeY,
            float tx,
            float ty,
            float tz,
            ChassisSpec targetSpec)
        {
            float aimY = MatchRules.GetTargetAimY(ty, targetSpec);
            if (HasLineOfSight(obs.X, obsEyeY + 1.0f, obs.Z, tx, aimY, tz))
            {
                return true;
            }

            float dx = tx - obs.X;
            float dz = tz - obs.Z;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len > 1f)
            {
                float sideX = (-dz / len) * MathF.Max(1.0f, targetSpec.HalfWidth * 0.85f);
                float sideZ = (dx / len) * MathF.Max(1.0f, targetSpec.HalfWidth * 0.85f);
                if (HasLineOfSight(obs.X, obsEyeY, obs.Z, tx + sideX, aimY, tz + sideZ) ||
                    HasLineOfSight(obs.X, obsEyeY, obs.Z, tx - sideX, aimY, tz - sideZ))
                {
                    return true;
                }
            }

            return false;
        }

        private void StepThermalAndCooldowns()
        {
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive)
                {
                    continue;
                }

                c.Grid.StepHeat(
                    FixedDt,
                    State.IsContenderWadingInWater(c) ? MatchRules.WaterWadingCoolingMultiplier : 1f);
                bool anyOverheat = false;
                for (int m = 0; m < c.Grid.Mounted.Count; m++)
                {
                    var mod = c.Grid.Mounted[m];
                    if (mod.Cooldown > 0f)
                    {
                        mod.Cooldown = MathF.Max(0f, mod.Cooldown - FixedDt);
                    }
                    if (mod.ThermalLocked || mod.CurrentTemp > mod.Spec.OptimalTemp + mod.Spec.PlateauWidth * 0.6f)
                    {
                        anyOverheat = true;
                    }
                }
                for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
                {
                    if (c.ChainFireCooldowns[g] > 0f)
                    {
                        c.ChainFireCooldowns[g] = MathF.Max(0f, c.ChainFireCooldowns[g] - FixedDt);
                    }
                }

                c.MaxThermalRatio = c.Grid.ComputeMaxThermalRatio();

                if (anyOverheat && !c.OverheatWarned)
                {
                    c.OverheatWarned = true;
                    State.Broadcast.EmitOverheat(State.Time, c.Id);
                    EmitStepEvent(new OverheatAlertEvent { ContenderId = c.Id, IsOverheating = true });
                }
                else if (!anyOverheat && c.OverheatWarned)
                {
                    c.OverheatWarned = false;
                    EmitStepEvent(new OverheatAlertEvent { ContenderId = c.Id, IsOverheating = false });
                }
            }

            int specHeatSteps = 0;
            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive)
                {
                    continue;
                }

                if (s.Stance == SpectatorStance.Neutral)
                {
                    bool needsThermalStep = false;
                    var mounted = s.Grid.Mounted;
                    for (int m = 0; m < mounted.Count; m++)
                    {
                        var mod = mounted[m];
                        if (mod.Cooldown > 0f || mod.ThermalLocked || mod.CurrentTemp > ChassisGrid.AmbientTemp + 0.05f)
                        {
                            needsThermalStep = true;
                            break;
                        }
                    }
                    if (!needsThermalStep)
                    {
                        var temps = s.Grid.Temperature.AsSpan();
                        for (int t = 0; t < temps.Length; t++)
                        {
                            if (temps[t] > ChassisGrid.AmbientTemp + 0.05f)
                            {
                                needsThermalStep = true;
                                break;
                            }
                        }
                    }
                    if (!needsThermalStep)
                    {
                        s.MaxThermalRatio = 0f;
                        continue;
                    }
                }

                bool specWading = MatchState.IsPointWadingInWater(
                    State.SionMap, State.Terrain, s.Grid.Spec, s.X, s.Y, s.Z, isGroundedActive: true);
                s.Grid.StepHeat(
                    FixedDt,
                    specWading ? MatchRules.WaterWadingCoolingMultiplier : 1f);
                specHeatSteps++;
                for (int m = 0; m < s.Grid.Mounted.Count; m++)
                {
                    if (s.Grid.Mounted[m].Cooldown > 0f)
                    {
                        s.Grid.Mounted[m].Cooldown = MathF.Max(0f, s.Grid.Mounted[m].Cooldown - FixedDt);
                    }
                }
                s.MaxThermalRatio = s.Grid.ComputeMaxThermalRatio();
            }
            LastTickSpectatorHeatSteps = specHeatSteps;
        }

        private void ProcessWeapons()
        {
            var view = _world.View;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive || !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }

                int lane = handle.Lane;
                var shooterQuat = new Quaternion(
                    view.RotationX[lane],
                    view.RotationY[lane],
                    view.RotationZ[lane],
                    view.RotationW[lane]);
                ulong shooterStableId = ContenderStableIdBase + (ulong)c.Id;

                UpdateWeaponArcTelemetry(c, shooterQuat, shooterStableId);

                if (c.FireCmd)
                {
                    FireMountedWeapons(
                        shooterStableId,
                        shooterContender: c,
                        shooterLabel: c.Name,
                        isSpectatorShooter: false,
                        shooterGrid: c.Grid,
                        shooterPos: new Vector3(c.X, c.Y, c.Z),
                        shooterYaw: c.Yaw,
                        shooterQuat: shooterQuat,
                        aimX: c.AimX,
                        aimY: c.AimY,
                        aimZ: c.AimZ,
                        extraSpread: c.IsHuman ? 0f : c.AiAimSpreadRad,
                        view: view);
                }

                if (c.IsGroundedActive && !c.Grid.Spec.IsVtol)
                {
                    TryAutoPointDefenseFire(c, shooterSpectator: null, shooterStableId, shooterQuat, view);
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || s.Stance == SpectatorStance.Neutral || !_spectatorBodies.TryGetValue(s.Id, out var specHandle))
                {
                    continue;
                }

                int lane = specHandle.Lane;
                var specQuat = new Quaternion(
                    view.RotationX[lane],
                    view.RotationY[lane],
                    view.RotationZ[lane],
                    view.RotationW[lane]);
                ulong shooterStableId = SpectatorStableIdBase + (ulong)s.Id;

                if (s.FireCmd)
                {
                    FireMountedWeapons(
                        shooterStableId,
                        shooterContender: null,
                        shooterLabel: $"{s.Tier} Spectator",
                        isSpectatorShooter: true,
                        shooterGrid: s.Grid,
                        shooterPos: new Vector3(s.X, s.Y, s.Z),
                        shooterYaw: s.Yaw,
                        shooterQuat: specQuat,
                        aimX: s.AimX,
                        aimY: s.AimY,
                        aimZ: s.AimZ,
                        extraSpread: s.AimSpreadRad + s.DynamicAimSpreadRad,
                        view: view,
                        shooterSpectator: s);
                }

                if (s.Alive && !s.Grid.Spec.IsVtol)
                {
                    TryAutoPointDefenseFire(shooterContender: null, shooterSpectator: s, shooterStableId, specQuat, view);
                }
            }

            Ordnance.Step(FixedDt);
            if (State.SionCity is not null)
            {
                Span<(float X, float Z)> focusBuf = stackalloc (float, float)[32];
                int focusCount = CollectTileFlushFocusPoints(State, focusBuf);
                _tileSync.StepDirtyBuildingTiles(
                    _world,
                    State.SionCity,
                    _simStepTick,
                    focusBuf.Slice(0, focusCount),
                    maxSwapsPerTick: 1,
                    asyncWorkerEnabled: _enableBackgroundCollisionWarm);
            }
            _ordnanceNetScratch.Clear();
            Ordnance.DrainNetEvents(_ordnanceNetScratch);
            if (!RecordStepEvents)
            {
                return;
            }
            for (int i = 0; i < _ordnanceNetScratch.Count; i++)
            {
                var ev = _ordnanceNetScratch[i];
                _stepEvents.Add(new OrdnanceNodeEvent
                {
                    OrdnanceId = ev.OrdnanceId,
                    ParentOrdnanceId = ev.ParentOrdnanceId,
                    Kind = (byte)ev.Kind,
                    IsSpectatorShooter = ev.IsSpectatorShooter,
                    ShooterId = ev.ShooterEntityId,
                    WeaponKey = ev.WeaponKey,
                    NodeDefIndex = ev.NodeDefIndex,
                    PosX = ev.Pos.X,
                    PosY = ev.Pos.Y,
                    PosZ = ev.Pos.Z,
                    VelX = ev.Vel.X,
                    VelY = ev.Vel.Y,
                    VelZ = ev.Vel.Z,
                    TargetEntityId = ev.TargetEntityId,
                    TargetIsSpectator = ev.TargetIsSpectator,
                    SimTime = ev.SimTime,
                    VisualShape = ev.VisualShape,
                    ColorRgba = ev.ColorRgba
                });
            }
        }

        private void UpdateWeaponArcTelemetry(ContenderState c, Quaternion shooterQuat, ulong shooterStableId)
        {
            float targetY = !float.IsNaN(c.AimY) ? c.AimY : ResolveAimTargetY(c.AimX, c.AimZ, shooterStableId);
            var shooterPos = new Vector3(c.X, c.Y, c.Z);
            int inArc = 0;
            int outArc = 0;
            int disabled = 0;

            for (int m = 0; m < c.Grid.Mounted.Count; m++)
            {
                var mod = c.Grid.Mounted[m];
                if (mod.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }

                var hp = c.Grid.ResolveHardpoint(mod);
                if (hp is null)
                {
                    continue;
                }

                if (!c.Grid.IsHardpointOperational(hp))
                {
                    disabled++;
                    continue;
                }

                Vector3 muzzle = ComputeWeaponMuzzle(shooterPos, c.Yaw, c.Grid.Spec, c.AimX, c.AimZ);
                Vector3 aimDelta = new Vector3(c.AimX - muzzle.X, targetY - muzzle.Y, c.AimZ - muzzle.Z);
                float pitchDeg = MatchRules.ComputeLocalPitchDeg(aimDelta, shooterQuat);
                var (minPitch, maxPitch) = MatchRules.GetEffectivePitchArc(hp, mod.Spec);
                if (pitchDeg >= minPitch && pitchDeg <= maxPitch)
                {
                    inArc++;
                }
                else
                {
                    outArc++;
                }
            }

            c.InArcWeaponCount = inArc;
            c.OutOfArcWeaponCount = outArc;
            c.DisabledWeaponCount = disabled;
            c.AllWeaponsOutOfArc = outArc > 0 && inArc == 0;
        }

        private void TryAutoPointDefenseFire(
            ContenderState? shooterContender,
            SpectatorState? shooterSpectator,
            ulong shooterStableId,
            Quaternion shooterQuat,
            Box3DSoaView view)
        {
            // Strict safety invariant: Neutral spectators (and Cleared outward-hold spectators with no target)
            // may never fire point-defense weapons.
            if (shooterSpectator is not null &&
                (shooterSpectator.Stance == SpectatorStance.Neutral ||
                 (shooterSpectator.Stance == SpectatorStance.Cleared && !shooterSpectator.TargetContenderId.HasValue)))
            {
                return;
            }
            if (shooterContender is null && shooterSpectator is null)
            {
                return;
            }

            if (!IsShooterAlive(shooterContender, shooterSpectator))
            {
                return;
            }

            bool isSpectator = shooterSpectator is not null;
            ChassisGrid grid = isSpectator ? shooterSpectator!.Grid : shooterContender!.Grid;
            if (grid.Mounted.Count == 0)
            {
                return;
            }
            Vector3 shooterPos = isSpectator
                ? new Vector3(shooterSpectator!.X, shooterSpectator.Y, shooterSpectator.Z)
                : new Vector3(shooterContender!.X, shooterContender.Y, shooterContender.Z);
            float shooterYaw = isSpectator ? shooterSpectator!.Yaw : shooterContender!.Yaw;
            string shooterLabel = isSpectator ? $"{shooterSpectator!.Tier} Spectator" : shooterContender!.Name;
            const float maxPdTrackRange = 140f;

            _mountedFireScratch.Clear();
            for (int m = 0; m < grid.Mounted.Count; m++)
            {
                _mountedFireScratch.Add(grid.Mounted[m]);
            }
            int mountedSnapshotCount = _mountedFireScratch.Count;

            try
            {
                for (int m = 0; m < mountedSnapshotCount; m++)
                {
                    if (!IsShooterAlive(shooterContender, shooterSpectator))
                    {
                        break;
                    }
                    ChassisGrid liveGrid = isSpectator ? shooterSpectator!.Grid : shooterContender!.Grid;
                    if (!ReferenceEquals(liveGrid, grid) || grid.Mounted.Count == 0)
                    {
                        break;
                    }
                    var mod = _mountedFireScratch[m];
                    if (!ContainsMountedModule(grid.Mounted, mod))
                    {
                        continue;
                    }
                    if (mod.Spec.Kind != HardpointKind.Weapon ||
                        !mod.Spec.IsWideArc ||
                        mod.Cooldown > 0f ||
                        mod.ThermalLocked ||
                        mod.CurrentPerformance <= 0.05f)
                    {
                        continue;
                    }

                    // Avoid self-cooking on auto-PD if close to thermal ceiling
                    if (mod.CurrentTemp > mod.Spec.OptimalTemp + mod.Spec.PlateauWidth * 0.45f)
                    {
                        continue;
                    }

                    var hp = grid.ResolveHardpoint(mod);
                    if (hp is null || !grid.IsHardpointOperational(hp))
                    {
                        continue;
                    }

                    var (minPitch, maxPitch) = MatchRules.GetEffectivePitchArc(hp, mod.Spec);
                    float range = MathF.Min(maxPdTrackRange, MathF.Max(5f, mod.Spec.WeaponRange));
                    float rangeSq = range * range;

                    ContenderState? bestVtol = null;
                    float bestDistSq = rangeSq;

                    for (int j = 0; j < State.Contenders.Count; j++)
                    {
                        var other = State.Contenders[j];
                        if (!other.IsGroundedActive || !other.Grid.Spec.IsVtol)
                        {
                            continue;
                        }
                        if (!isSpectator && (other.Id == shooterContender!.Id || State.AreAllies(shooterContender.Id, other.Id)))
                        {
                            continue;
                        }

                        float groundH = State.Terrain.SampleHeight(other.X, other.Z);
                        float agl = (other.Y - other.Grid.Spec.HalfHeight) - groundH;
                        if (agl <= 2.0f)
                        {
                            continue;
                        }

                        float targetY = MatchRules.GetTargetAimY(other.Y, other.Grid.Spec);
                        Vector3 muzzle = ComputeWeaponMuzzle(shooterPos, shooterYaw, grid.Spec, other.X, other.Z);
                        Vector3 delta = new Vector3(other.X - muzzle.X, targetY - muzzle.Y, other.Z - muzzle.Z);
                        float d2 = delta.LengthSquared();
                        if (d2 > bestDistSq)
                        {
                            continue;
                        }

                        float pitchDeg = MatchRules.ComputeLocalPitchDeg(delta, shooterQuat);
                        if (pitchDeg < minPitch || pitchDeg > maxPitch)
                        {
                            continue;
                        }

                        if (!HasLineOfSight(muzzle.X, muzzle.Y, muzzle.Z, other.X, targetY, other.Z))
                        {
                            continue;
                        }

                        bestDistSq = d2;
                        bestVtol = other;
                    }

                    if (bestVtol is not null)
                    {
                        float aimY = MatchRules.GetTargetAimY(bestVtol.Y, bestVtol.Grid.Spec);
                        Vector3 vtolMuzzle = ComputeWeaponMuzzle(shooterPos, shooterYaw, grid.Spec, bestVtol.X, bestVtol.Z);
                        Vector3 toVtol = new Vector3(bestVtol.X - vtolMuzzle.X, aimY - vtolMuzzle.Y, bestVtol.Z - vtolMuzzle.Z);
                        float toVtolDist = toVtol.Length();
                        Vector3 vtolVel = new Vector3(bestVtol.VelX, bestVtol.VelY, bestVtol.VelZ);
                        float vtolLatSpeed;
                        if (toVtolDist > 1e-3f)
                        {
                            Vector3 losDir = toVtol / toVtolDist;
                            Vector3 latVel = vtolVel - losDir * Vector3.Dot(vtolVel, losDir);
                            vtolLatSpeed = latVel.Length();
                        }
                        else
                        {
                            vtolLatSpeed = MathF.Sqrt(bestVtol.VelX * bestVtol.VelX + bestVtol.VelZ * bestVtol.VelZ);
                        }
                        float vtolSpread = Math.Clamp(0.018f + vtolLatSpeed * 0.0012f, 0.018f, 0.075f);
                        FireSingleWeapon(
                            mod,
                            shooterStableId,
                            shooterContender,
                            shooterLabel,
                            isSpectatorShooter: isSpectator,
                            grid,
                            shooterPos,
                            shooterYaw,
                            shooterQuat,
                            bestVtol.X,
                            aimY,
                            bestVtol.Z,
                            extraSpread: vtolSpread,
                            view: view);
                    }
                    else
                    {
                        Vector3 pdMuzzle = ComputeWeaponMuzzle(shooterPos, shooterYaw, grid.Spec, shooterPos.X, shooterPos.Z + 10f);
                        if (Ordnance.TryFindBestHostileAirborneOrdnance(
                                pdMuzzle,
                                shooterStableId,
                                shooterQuat,
                                minPitch,
                                maxPitch,
                                range,
                                out _,
                                out Vector3 ordPos))
                        {
                            FireSingleWeapon(
                                mod,
                                shooterStableId,
                                shooterContender,
                                shooterLabel,
                                isSpectatorShooter: isSpectator,
                                grid,
                                shooterPos,
                                shooterYaw,
                                shooterQuat,
                                ordPos.X,
                                ordPos.Y,
                                ordPos.Z,
                                extraSpread: 0f,
                                view: view);
                        }
                    }
                }
            }
            finally
            {
                _mountedFireScratch.Clear();
            }
        }

        private static bool IsShooterAlive(ContenderState? shooterContender, SpectatorState? shooterSpectator)
        {
            if (shooterContender is not null && !shooterContender.Alive)
            {
                return false;
            }
            if (shooterSpectator is not null && !shooterSpectator.Alive)
            {
                return false;
            }
            return true;
        }

        private static bool ContainsMountedModule(List<MountedModule> mounted, MountedModule target)
        {
            for (int i = 0; i < mounted.Count; i++)
            {
                if (ReferenceEquals(mounted[i], target))
                {
                    return true;
                }
            }
            return false;
        }

        private void FireMountedWeapons(
            ulong shooterStableId,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            ChassisGrid shooterGrid,
            Vector3 shooterPos,
            float shooterYaw,
            Quaternion shooterQuat,
            float aimX,
            float aimY,
            float aimZ,
            float extraSpread,
            Box3DSoaView view,
            SpectatorState? shooterSpectator = null)
        {
            byte cmdMask;
            if (shooterContender is not null)
            {
                cmdMask = shooterContender.FireGroupMaskCmd != 0
                    ? WeaponGroupRules.SanitizeCommandMask(shooterContender.FireGroupMaskCmd)
                    : (shooterContender.FireCmd ? WeaponGroupRules.AlphaStrikeBit : (byte)0);
            }
            else if (shooterSpectator is not null)
            {
                cmdMask = shooterSpectator.FireGroupMaskCmd != 0
                    ? WeaponGroupRules.SanitizeCommandMask(shooterSpectator.FireGroupMaskCmd)
                    : (shooterSpectator.FireCmd ? WeaponGroupRules.AlphaStrikeBit : (byte)0);
            }
            else
            {
                cmdMask = WeaponGroupRules.AllGroupsMask;
            }

            if (!IsShooterAlive(shooterContender, shooterSpectator) || cmdMask == 0 || shooterGrid.Mounted.Count == 0)
            {
                return;
            }

            float targetY = !float.IsNaN(aimY) ? aimY : ResolveAimTargetY(aimX, aimZ, shooterStableId);
            bool isAlpha = (cmdMask & WeaponGroupRules.AlphaStrikeBit) != 0;
            ulong firedModuleMask = 0;

            _mountedFireScratch.Clear();
            for (int m = 0; m < shooterGrid.Mounted.Count; m++)
            {
                _mountedFireScratch.Add(shooterGrid.Mounted[m]);
            }
            int snapshotCount = _mountedFireScratch.Count;

            try
            {
                // 1. Chain-fire groups (staggered round-robin one weapon per active chain group)
                if (shooterContender is not null && !isAlpha && (cmdMask & shooterContender.ChainFireGroupMask) != 0)
                {
                    for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
                    {
                        if (!shooterContender.Alive ||
                            !ReferenceEquals(shooterContender.Grid, shooterGrid) ||
                            shooterGrid.Mounted.Count == 0)
                        {
                            break;
                        }

                        byte gBit = (byte)(1 << g);
                        if ((cmdMask & gBit) == 0 || (shooterContender.ChainFireGroupMask & gBit) == 0)
                        {
                            continue;
                        }
                        if (shooterContender.ChainFireCooldowns[g] > 0f)
                        {
                            continue;
                        }

                        int groupWeaponCount = 0;
                        for (int m = 0; m < shooterGrid.Mounted.Count; m++)
                        {
                            var mod = shooterGrid.Mounted[m];
                            if (mod.Spec.Kind == HardpointKind.Weapon &&
                                (mod.FireGroupMask & gBit) != 0 &&
                                shooterGrid.ResolveHardpoint(mod) is { } grpHp &&
                                shooterGrid.IsHardpointOperational(grpHp))
                            {
                                groupWeaponCount++;
                            }
                        }
                        if (groupWeaponCount == 0)
                        {
                            continue;
                        }

                        int startCursor = shooterContender.ChainFireCursors[g] % snapshotCount;
                        for (int step = 0; step < snapshotCount; step++)
                        {
                            if (!shooterContender.Alive ||
                                !ReferenceEquals(shooterContender.Grid, shooterGrid) ||
                                shooterGrid.Mounted.Count == 0)
                            {
                                break;
                            }

                            int idx = (startCursor + step) % snapshotCount;
                            if (idx < 64 && (firedModuleMask & (1UL << idx)) != 0)
                            {
                                continue;
                            }

                            var mod = _mountedFireScratch[idx];
                            if (!ContainsMountedModule(shooterGrid.Mounted, mod))
                            {
                                continue;
                            }
                            var hp = shooterGrid.ResolveHardpoint(mod);
                            if (mod.Spec.Kind != HardpointKind.Weapon ||
                                (mod.FireGroupMask & gBit) == 0 ||
                                mod.Cooldown > 0f ||
                                mod.ThermalLocked ||
                                mod.CurrentPerformance <= 0.05f ||
                                hp is null ||
                                !shooterGrid.IsHardpointOperational(hp))
                            {
                                continue;
                            }

                            if (FireSingleWeapon(
                                mod,
                                shooterStableId,
                                shooterContender,
                                shooterLabel,
                                isSpectatorShooter,
                                shooterGrid,
                                shooterPos,
                                shooterYaw,
                                shooterQuat,
                                aimX,
                                targetY,
                                aimZ,
                                extraSpread,
                                view))
                            {
                                if (idx < 64)
                                {
                                    firedModuleMask |= 1UL << idx;
                                }
                                int liveMountedCount = shooterGrid.Mounted.Count;
                                shooterContender.ChainFireCursors[g] = liveMountedCount > 0
                                    ? (byte)((idx + 1) % liveMountedCount)
                                    : (byte)0;
                                shooterContender.ChainFireCooldowns[g] = Math.Clamp(mod.Spec.FireCooldown / Math.Max(1, groupWeaponCount), 0.12f, 0.35f);
                                break;
                            }
                        }
                    }
                }

                // 2. Non-chain active groups + Alpha Strike
                if (!IsShooterAlive(shooterContender, shooterSpectator) || shooterGrid.Mounted.Count == 0)
                {
                    return;
                }
                ChassisGrid activeGridAfterChain = shooterContender?.Grid ?? shooterSpectator?.Grid ?? shooterGrid;
                if (!ReferenceEquals(activeGridAfterChain, shooterGrid))
                {
                    return;
                }

                byte nonChainMask = isAlpha
                    ? WeaponGroupRules.AlphaStrikeBit
                    : (byte)(cmdMask & ~(shooterContender?.ChainFireGroupMask ?? (byte)0));
                if (nonChainMask == 0)
                {
                    return;
                }

                for (int m = 0; m < snapshotCount; m++)
                {
                    if (!IsShooterAlive(shooterContender, shooterSpectator))
                    {
                        break;
                    }
                    ChassisGrid liveGrid = shooterContender?.Grid ?? shooterSpectator?.Grid ?? shooterGrid;
                    if (!ReferenceEquals(liveGrid, shooterGrid) || shooterGrid.Mounted.Count == 0)
                    {
                        break;
                    }
                    if (m < 64 && (firedModuleMask & (1UL << m)) != 0)
                    {
                        continue;
                    }

                    var mod = _mountedFireScratch[m];
                    if (!ContainsMountedModule(shooterGrid.Mounted, mod))
                    {
                        continue;
                    }
                    var hp = shooterGrid.ResolveHardpoint(mod);
                    if (mod.Spec.Kind != HardpointKind.Weapon ||
                        mod.Cooldown > 0f ||
                        mod.ThermalLocked ||
                        mod.CurrentPerformance <= 0.05f ||
                        hp is null ||
                        !shooterGrid.IsHardpointOperational(hp))
                    {
                        continue;
                    }

                    if (!isAlpha && (mod.FireGroupMask & nonChainMask) == 0)
                    {
                        continue;
                    }

                    FireSingleWeapon(
                        mod,
                        shooterStableId,
                        shooterContender,
                        shooterLabel,
                        isSpectatorShooter,
                        shooterGrid,
                        shooterPos,
                        shooterYaw,
                        shooterQuat,
                        aimX,
                        targetY,
                        aimZ,
                        extraSpread,
                        view);
                }
            }
            finally
            {
                _mountedFireScratch.Clear();
            }
        }

        private static Vector3 ComputeWeaponMuzzle(
            Vector3 shooterPos,
            float shooterYaw,
            ChassisSpec spec,
            float aimX,
            float aimZ)
        {
            double dx = (double)aimX - shooterPos.X;
            double dz = (double)aimZ - shooterPos.Z;
            double aimLenD = Math.Sqrt(dx * dx + dz * dz);
            float aimLen = double.IsFinite(aimLenD) ? (float)aimLenD : 0f;
            Vector3 horizDir = !double.IsFinite(aimLenD) || aimLenD < 1e-3
                ? new Vector3(MathF.Sin(shooterYaw), 0f, MathF.Cos(shooterYaw))
                : new Vector3((float)(dx / aimLenD), 0f, (float)(dz / aimLenD));

            float cosYaw = MathF.Cos(shooterYaw);
            float sinYaw = MathF.Sin(shooterYaw);
            float localDirX = horizDir.X * cosYaw - horizDir.Z * sinYaw;
            float localDirZ = horizDir.X * sinYaw + horizDir.Z * cosYaw;
            float clearance =
                MathF.Abs(localDirX) * spec.HalfWidth +
                MathF.Abs(localDirZ) * spec.HalfLength +
                0.35f;

            float muzzleClearance = aimLen < clearance + 0.45f
                ? MathF.Min(clearance, MathF.Max(0.25f, aimLen - 0.45f))
                : clearance;

            return new Vector3(
                shooterPos.X + horizDir.X * muzzleClearance,
                shooterPos.Y + spec.HalfHeight * 0.25f,
                shooterPos.Z + horizDir.Z * muzzleClearance);
        }

        private bool FireSingleWeapon(
            MountedModule mod,
            ulong shooterStableId,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            ChassisGrid shooterGrid,
            Vector3 shooterPos,
            float shooterYaw,
            Quaternion shooterQuat,
            float aimX,
            float targetY,
            float aimZ,
            float extraSpread,
            Box3DSoaView view)
        {
            var hp = shooterGrid.ResolveHardpoint(mod);
            Vector3 muzzle = ComputeWeaponMuzzle(shooterPos, shooterYaw, shooterGrid.Spec, aimX, aimZ);
            Vector3 aimDelta = new Vector3(aimX - muzzle.X, targetY - muzzle.Y, aimZ - muzzle.Z);
            if (hp is not null)
            {
                float pitchDeg = MatchRules.ComputeLocalPitchDeg(aimDelta, shooterQuat);
                var (minPitch, maxPitch) = MatchRules.GetEffectivePitchArc(hp, mod.Spec);
                if (pitchDeg < minPitch || pitchDeg > maxPitch)
                {
                    return false;
                }
            }

            float aimDistSq = aimDelta.LengthSquared();
            Vector3 baseAim = !float.IsFinite(aimDistSq) || aimDistSq < 1e-4f
                ? new Vector3(MathF.Sin(shooterYaw), 0f, MathF.Cos(shooterYaw))
                : aimDelta / MathF.Sqrt(aimDistSq);

            float baseSpread = MathF.Max(0f, mod.Spec.SpreadRad);
            float addSpread = MathF.Max(0f, extraSpread);
            float totalSpread = MatchRules.SanitizeFiniteClamp(
                MathF.Sqrt(baseSpread * baseSpread + addSpread * addSpread),
                0f,
                MathF.PI);
            float aimDist = float.IsFinite(aimDistSq) ? MathF.Sqrt(aimDistSq) : 100f;
            OrdnanceNodeDef rootDef = OrdnanceCatalogMapper.ResolveRoot(mod.Spec);
            bool requireLiveLosForLock = rootDef.Motion == OrdnanceMotion.HomingMissile;
            ulong targetStableId = ResolveTargetEntityStableId(
                aimX,
                targetY,
                aimZ,
                shooterStableId,
                shooterContender,
                muzzle,
                requireLiveLosForLock);
            int shooterEntityId = isSpectatorShooter
                ? (int)(shooterStableId - SpectatorStableIdBase)
                : (shooterContender?.Id ?? -1);

            Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: mod,
                ShooterStableId: shooterStableId,
                ShooterContender: shooterContender,
                ShooterLabel: shooterLabel,
                IsSpectatorShooter: isSpectatorShooter,
                ShooterEntityId: shooterEntityId,
                ShooterPos: shooterPos,
                MuzzlePos: muzzle,
                AimDir: baseAim,
                AimDist: aimDist,
                SpreadRad: totalSpread,
                TargetEntityStableId: targetStableId,
                RootDef: rootDef,
                WeaponKey: mod.Spec.Procedural?.Key));

            if (hp is not null)
            {
                shooterGrid.InjectHardpointHeat(hp, mod.Spec.HeatOutput);
            }
            else
            {
                shooterGrid.InjectHardpointHeat(mod.HardpointId, mod.Spec.HeatOutput);
            }
            mod.Cooldown = mod.Spec.FireCooldown;

            if (shooterGrid.Spec.IsWalker)
            {
                bool isContenderShooter = !isSpectatorShooter;
                int entityId = (int)(shooterStableId - (isContenderShooter ? ContenderStableIdBase : SpectatorStableIdBase));
                float recoilScale = mod.Spec.Procedural?.RecoilMultiplier ?? 1f;
                AddWalkerRecoilImpulse(isContenderShooter, entityId, baseAim, mod.Spec.WeaponDamage * recoilScale);
            }

            if (shooterContender is not null)
            {
                State.RecordGunfire(shooterPos.X, shooterPos.Z);
            }

            return true;
        }

        private void StepTargetLocks(float dt)
        {
            float lockConeCos = MathF.Cos(TargetLockState.LockBuildConeDeg * (MathF.PI / 180f));

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive)
                {
                    c.TargetLock.Clear();
                    c.PendingTargetOp = TargetSelectionOp.None;
                    c.PendingExplicitTargetStableId = 0;
                    continue;
                }

                var obsState = State.GetOrCreateObserverState(c.Id);
                Vector3 eyePos = new(c.X, MatchRules.GetObserverEyeY(c.Y, c.Grid.Spec), c.Z);
                float aimY = !float.IsNaN(c.AimY) ? c.AimY : ResolveAimTargetY(c.AimX, c.AimZ, TargetStableIds.ForContender(c.Id));
                Vector3 aimDelta = new(c.AimX - eyePos.X, aimY - eyePos.Y, c.AimZ - eyePos.Z);
                Vector3 aimDir = aimDelta.LengthSquared() > 1e-4f
                    ? Vector3.Normalize(aimDelta)
                    : new Vector3(MathF.Sin(c.Yaw), 0f, MathF.Cos(c.Yaw));

                TargetSelectionOp op = c.PendingTargetOp;
                ushort explicitId = c.PendingExplicitTargetStableId;
                c.PendingTargetOp = TargetSelectionOp.None;
                c.PendingExplicitTargetStableId = 0;

                switch (op)
                {
                    case TargetSelectionOp.Clear:
                        c.TargetLock.Clear();
                        break;
                    case TargetSelectionOp.SelectExplicit:
                        if (explicitId != 0 &&
                            TargetSelector.IsValidVisibleHostile(State, c.Id, obsState, explicitId, out _, out _))
                        {
                            SwitchOrKeepLockTarget(c.TargetLock, explicitId);
                        }
                        break;
                    case TargetSelectionOp.SelectUnderReticle:
                    {
                        ulong pick = explicitId != 0 &&
                                     TargetSelector.IsValidVisibleHostile(State, c.Id, obsState, explicitId, out _, out _)
                            ? explicitId
                            : TargetSelector.SelectUnderReticle(State, c.Id, obsState, eyePos, aimDir);
                        if (pick != 0)
                        {
                            SwitchOrKeepLockTarget(c.TargetLock, pick);
                        }
                        break;
                    }
                    case TargetSelectionOp.SelectNearest:
                    {
                        ulong pick = TargetSelector.SelectNearest(State, c.Id, obsState, new Vector3(c.X, c.Y, c.Z));
                        if (pick != 0)
                        {
                            SwitchOrKeepLockTarget(c.TargetLock, pick);
                        }
                        break;
                    }
                    case TargetSelectionOp.CycleNext:
                    {
                        ulong pick = TargetSelector.CycleTarget(State, c.Id, obsState, new Vector3(c.X, c.Y, c.Z), c.TargetLock.LockedStableId, +1);
                        if (pick != 0)
                        {
                            SwitchOrKeepLockTarget(c.TargetLock, pick);
                        }
                        break;
                    }
                    case TargetSelectionOp.CyclePrev:
                    {
                        ulong pick = TargetSelector.CycleTarget(State, c.Id, obsState, new Vector3(c.X, c.Y, c.Z), c.TargetLock.LockedStableId, -1);
                        if (pick != 0)
                        {
                            SwitchOrKeepLockTarget(c.TargetLock, pick);
                        }
                        break;
                    }
                }

                ulong lockedId = c.TargetLock.LockedStableId;
                if (lockedId == 0)
                {
                    continue;
                }

                if (!TryGetAliveHostileActor(c.Id, lockedId, out var kind, out int entId, out ContenderState? tgtC, out SpectatorState? tgtS))
                {
                    c.TargetLock.Clear();
                    continue;
                }

                c.TargetLock.Kind = kind;
                c.TargetLock.EntityId = entId;

                bool liveLos = kind == TargetKind.Contender
                    ? obsState.TryGetContenderContact(tgtC!.Id, out var cMem) && cMem.VisibleToPlayer
                    : obsState.TryGetSpectatorContact(tgtS!.Id, out var sMem) && sMem.VisibleToPlayer;
                if (liveLos)
                {
                    float maxTargetRange = TargetLockState.GetEffectiveMaxTargetRangeM(State);
                    float maxTargetRangeSq = maxTargetRange * maxTargetRange;
                    float dxT = (kind == TargetKind.Contender ? tgtC!.X : tgtS!.X) - c.X;
                    float dyT = (kind == TargetKind.Contender ? tgtC!.Y : tgtS!.Y) - c.Y;
                    float dzT = (kind == TargetKind.Contender ? tgtC!.Z : tgtS!.Z) - c.Z;
                    if (dxT * dxT + dyT * dyT + dzT * dzT > maxTargetRangeSq)
                    {
                        liveLos = false;
                    }
                }

                if (liveLos)
                {
                    c.TargetLock.HasLiveLos = true;
                    c.TargetLock.LosLostGraceRemaining = TargetLockState.DefaultLosLostGraceSeconds;

                    Vector3 tgtPos;
                    Vector3 tgtVel;
                    ChassisGrid tgtGrid;
                    string tgtName;
                    float maxThermalRatio;
                    if (kind == TargetKind.Contender)
                    {
                        tgtPos = new Vector3(tgtC!.X, tgtC.Y, tgtC.Z);
                        tgtVel = new Vector3(tgtC.VelX, tgtC.VelY, tgtC.VelZ);
                        tgtGrid = tgtC.Grid;
                        tgtName = tgtC.Name;
                        maxThermalRatio = tgtC.MaxThermalRatio;
                    }
                    else
                    {
                        tgtPos = new Vector3(tgtS!.X, tgtS.Y, tgtS.Z);
                        tgtVel = new Vector3(tgtS.VelX, tgtS.VelY, tgtS.VelZ);
                        tgtGrid = tgtS.Grid;
                        tgtName = $"{tgtS.Tier} Spectator";
                        maxThermalRatio = tgtS.Grid.ComputeMaxThermalRatio();
                    }

                    Vector3 tgtAimPos = new(tgtPos.X, MatchRules.GetTargetAimY(tgtPos.Y, tgtGrid.Spec), tgtPos.Z);
                    Vector3 toTgt = tgtAimPos - eyePos;
                    float d2 = toTgt.LengthSquared();
                    bool inLockCone = d2 < 1e-4f || Vector3.Dot(toTgt / MathF.Sqrt(d2), aimDir) >= lockConeCos;
                    if (inLockCone)
                    {
                        c.TargetLock.LockProgress = Math.Clamp(
                            c.TargetLock.LockProgress + TargetLockState.LockBuildRatePerSec * dt,
                            0f,
                            1f);
                    }
                    else
                    {
                        float decayed = c.TargetLock.LockProgress - TargetLockState.LockDecayRatePerSec * dt;
                        c.TargetLock.LockProgress = c.TargetLock.LockProgress >= TargetLockState.LockDecayFloor
                            ? MathF.Max(TargetLockState.LockDecayFloor, decayed)
                            : MathF.Max(0f, decayed);
                    }

                    // Update frozen display snapshot ONLY while HasLiveLos == true!
                    c.TargetLock.LastKnownName = tgtName;
                    c.TargetLock.LastKnownChassisId = tgtGrid.Spec.Id;
                    c.TargetLock.LastKnownX = tgtPos.X;
                    c.TargetLock.LastKnownY = tgtPos.Y;
                    c.TargetLock.LastKnownZ = tgtPos.Z;
                    c.TargetLock.LastKnownVelX = tgtVel.X;
                    c.TargetLock.LastKnownVelY = tgtVel.Y;
                    c.TargetLock.LastKnownVelZ = tgtVel.Z;
                    c.TargetLock.LastKnownCoreHp = tgtGrid.CoreHp;
                    c.TargetLock.LastKnownMaxCoreHp = tgtGrid.MaxCoreHp;
                    c.TargetLock.LastKnownMaxThermalRatio = maxThermalRatio;
                    c.TargetLock.LastKnownArmorLen = tgtGrid.QuantizeArmorBytes(c.TargetLock.LastKnownArmorBytes);
                }
                else
                {
                    // Zero wall-hack telemetry leakage: freeze LastKnown* and tick down 1.5s ghost grace.
                    c.TargetLock.HasLiveLos = false;
                    c.TargetLock.LosLostGraceRemaining -= dt;
                    if (c.TargetLock.LosLostGraceRemaining <= 0f)
                    {
                        c.TargetLock.Clear();
                    }
                }
            }
        }

        private static void SwitchOrKeepLockTarget(TargetLockState lockState, ulong stableId)
        {
            if (lockState.LockedStableId == stableId)
            {
                return;
            }
            lockState.Clear();
            lockState.LockedStableId = stableId;
            if (TargetStableIds.TryDecode(stableId, out var kind, out int entId))
            {
                lockState.Kind = kind;
                lockState.EntityId = entId;
            }
            lockState.HasLiveLos = true;
            lockState.LosLostGraceRemaining = TargetLockState.DefaultLosLostGraceSeconds;
        }

        private bool TryGetAliveHostileActor(
            int observerContenderId,
            ulong stableId,
            out TargetKind kind,
            out int entityId,
            out ContenderState? contender,
            out SpectatorState? spectator)
        {
            contender = null;
            spectator = null;
            if (!TargetStableIds.TryDecode(stableId, out kind, out entityId))
            {
                return false;
            }
            if (kind == TargetKind.Contender)
            {
                if (entityId < 0 || entityId >= State.Contenders.Count ||
                    entityId == observerContenderId ||
                    State.AreAllies(observerContenderId, entityId))
                {
                    return false;
                }
                var c = State.Contenders[entityId];
                if (!c.IsGroundedActive)
                {
                    return false;
                }
                contender = c;
                return true;
            }
            if (kind == TargetKind.Spectator)
            {
                var specs = State.Spectators.Spectators;
                for (int i = 0; i < specs.Count; i++)
                {
                    var s = specs[i];
                    if (s.Id == entityId)
                    {
                        if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                        {
                            return false;
                        }
                        spectator = s;
                        return true;
                    }
                }
            }
            return false;
        }

        private void UpdateIncomingMissileWarnings()
        {
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                State.Contenders[i].TargetLock.IncomingMissileLock = false;
            }

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive) continue;
                var tl = c.TargetLock;
                if (tl.IsHardLocked &&
                    tl.HasLiveLos &&
                    tl.Kind == TargetKind.Contender &&
                    tl.EntityId >= 0 &&
                    tl.EntityId < State.Contenders.Count &&
                    !State.AreAllies(c.Id, tl.EntityId))
                {
                    var victim = State.Contenders[tl.EntityId];
                    if (victim.IsGroundedActive)
                    {
                        victim.TargetLock.IncomingMissileLock = true;
                    }
                }
            }

            if (Ordnance.ActiveCount > 0)
            {
                var pool = Ordnance.PoolSpan;
                Ordnance.GetActiveMasks(out ulong im0, out ulong im1, out ulong im2, out ulong im3);
                for (int wordIdx = 0; wordIdx < 4; wordIdx++)
                {
                    ulong word = wordIdx switch
                    {
                        0 => im0,
                        1 => im1,
                        2 => im2,
                        _ => im3
                    };
                    int baseIdx = wordIdx << 6;
                    while (word != 0UL)
                    {
                        int i = baseIdx + BitOperations.TrailingZeroCount(word);
                        word &= word - 1UL;
                        ref readonly var inst = ref pool[i];
                        if (!inst.Active || inst.Def.Motion != OrdnanceMotion.HomingMissile || inst.TargetStableId == 0)
                        {
                            continue;
                        }
                        if (TargetStableIds.TryDecode(inst.TargetStableId, out var tKind, out int tId) &&
                            tKind == TargetKind.Contender &&
                            tId >= 0 &&
                            tId < State.Contenders.Count)
                        {
                            var victim = State.Contenders[tId];
                            if (victim.IsGroundedActive &&
                                (inst.IsSpectatorShooter || inst.ShooterContenderId < 0 || !State.AreAllies(inst.ShooterContenderId, tId)))
                            {
                                victim.TargetLock.IncomingMissileLock = true;
                            }
                        }
                    }
                }
            }
        }

        private ulong ResolveTargetEntityStableId(
            float aimX,
            float aimY,
            float aimZ,
            ulong shooterStableId,
            ContenderState? shooterContender,
            Vector3 muzzlePos,
            bool requireLiveLos)
        {
            if (shooterContender is not null)
            {
                var tl = shooterContender.TargetLock;
                if (tl.LockedStableId != 0 &&
                    (tl.HasLiveLos || (!requireLiveLos && tl.LosLostGraceRemaining > 0f)) &&
                    TryGetAliveHostileActor(shooterContender.Id, tl.LockedStableId, out _, out _, out _, out _))
                {
                    return tl.LockedStableId;
                }
            }

            ObserverDetectionState? obsState = shooterContender is not null
                ? (State.TryGetObserverState(shooterContender.Id, out var obs) ? obs : null)
                : null;

            const float maxLockRadiusSq = 10f * 10f;
            float bestDistSq = maxLockRadiusSq;
            ulong bestId = 0;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive)
                {
                    continue;
                }
                ulong stable = ContenderStableIdBase + (ulong)c.Id;
                if (stable == shooterStableId)
                {
                    continue;
                }
                if (shooterContender is not null)
                {
                    if (State.AreAllies(shooterContender.Id, c.Id))
                    {
                        continue;
                    }
                    if (obsState is null || !obsState.TryGetContenderContact(c.Id, out var mem) || !mem.VisibleToPlayer)
                    {
                        continue;
                    }
                }
                else if (!HasLineOfSight(muzzlePos.X, muzzlePos.Y, muzzlePos.Z, c.X, MatchRules.GetTargetAimY(c.Y, c.Grid.Spec), c.Z))
                {
                    continue;
                }

                float dx = c.X - aimX;
                float dy = c.Y - aimY;
                float dz = c.Z - aimZ;
                float d2 = dx * dx + dy * dy + dz * dz;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestId = stable;
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                {
                    continue;
                }
                ulong stable = SpectatorStableIdBase + (ulong)s.Id;
                if (stable == shooterStableId)
                {
                    continue;
                }
                if (shooterContender is not null)
                {
                    if (obsState is null || !obsState.TryGetSpectatorContact(s.Id, out var smem) || !smem.VisibleToPlayer)
                    {
                        continue;
                    }
                }
                else if (!HasLineOfSight(muzzlePos.X, muzzlePos.Y, muzzlePos.Z, s.X, MatchRules.GetTargetAimY(s.Y, s.Grid.Spec), s.Z))
                {
                    continue;
                }

                float dx = s.X - aimX;
                float dy = s.Y - aimY;
                float dz = s.Z - aimZ;
                float d2 = dx * dx + dy * dy + dz * dz;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestId = stable;
                }
            }

            return bestId;
        }

        private void ApplyHitToTarget(
            (bool IsContender, int Index) targetRef,
            (float X, float Y, float Z) hitPoint,
            Vector3 shotDir,
            Vector3 shooterPos,
            WeaponVisualClass weaponClass,
            string weaponId,
            bool isPdFlak,
            bool isSplash,
            float damage,
            float heatTransfer,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            int shooterEntityId,
            Box3DSoaView view)
        {
            if (targetRef.IsContender)
            {
                var target = State.Contenders[targetRef.Index];
                if (shooterContender is not null && shooterContender.Id != target.Id && State.AreAllies(shooterContender.Id, target.Id))
                {
                    return;
                }
                if (!target.IsGroundedActive || !_contenderBodies.TryGetValue(target.Id, out var body))
                {
                    return;
                }

                var (localRight, localForward, localHeightNorm) = ComputeLocalHitCoords(hitPoint, body.Lane, target.Grid.Spec, view);
                Vector3 hitNormal = ComputeBoxFaceNormal(hitPoint, body.Lane, target.Grid.Spec, view, -shotDir);
                var result = target.Grid.ApplyHit(localRight, localForward, localHeightNorm, damage, heatTransfer);
                target.NotifyRepairDamage(result.ArmorDamage, result.CoreDamage);
                target.DamageVersion++;
                if (result.ComponentsDestroyed > 0)
                {
                    target.LoadoutVersion++;
                    State.NotifyLoadoutChanged(target);
                }
                bool isSelfHit = !isSpectatorShooter && shooterContender is not null && shooterContender.Id == target.Id;
                if (!isSpectatorShooter &&
                    shooterContender is not null &&
                    !isSelfHit &&
                    !State.AreAllies(shooterContender.Id, target.Id))
                {
                    shooterContender.ArmorDamageDealt += result.ArmorDamage;
                    shooterContender.CoreDamageDealt += result.CoreDamage;
                    shooterContender.DamageDealt += result.ArmorDamage + result.CoreDamage;
                    shooterContender.ComponentsDestroyed += result.ComponentsDestroyed;
                    if (result.CoreDamage > 0f)
                    {
                        shooterContender.CoreHits++;
                    }
                    if (result.CoreDestroyed)
                    {
                        shooterContender.CoreBreaches++;
                    }
                    shooterContender.CombatStatsVersion++;
                }

                RecordContenderIncomingHit(
                    target,
                    result,
                    shooterPos,
                    weaponId,
                    shooterContender,
                    shooterLabel,
                    isSpectatorShooter,
                    shooterEntityId,
                    isSelfHit);
                long hitId = State.AllocateHitEventId();
                State.HitEvents.Add(new HitFeedbackEvent(
                    EventId: hitId,
                    HitX: hitPoint.X,
                    HitY: hitPoint.Y,
                    HitZ: hitPoint.Z,
                    NormalX: hitNormal.X,
                    NormalY: hitNormal.Y,
                    NormalZ: hitNormal.Z,
                    SourceX: shooterPos.X,
                    SourceY: shooterPos.Y,
                    SourceZ: shooterPos.Z,
                    TargetKind: HitTargetKind.Contender,
                    TargetId: target.Id,
                    CellX: result.CellX,
                    CellY: result.CellY,
                    WeaponClass: weaponClass,
                    WeaponId: weaponId,
                    IsAirburst: isPdFlak && target.Grid.Spec.IsVtol,
                    Ttl: 0.35f));

                if (RecordStepEvents)
                {
                    _stepEvents.Add(new HitImpactEvent
                    {
                        EventId = hitId,
                        HitX = hitPoint.X, HitY = hitPoint.Y, HitZ = hitPoint.Z,
                        NormalX = hitNormal.X, NormalY = hitNormal.Y, NormalZ = hitNormal.Z,
                        SourceX = shooterPos.X, SourceY = shooterPos.Y, SourceZ = shooterPos.Z,
                        TargetKind = (byte)HitTargetKind.Contender,
                        TargetId = target.Id,
                        CellX = result.CellX,
                        CellY = result.CellY,
                        WeaponClass = (byte)weaponClass,
                        WeaponId = weaponId,
                        IsAirburst = isPdFlak && target.Grid.Spec.IsVtol,
                        Ttl = 0.35f,
                        NewCellArmor = target.Grid.Armor[result.CellX, result.CellY],
                        NewCellTemp = target.Grid.Temperature[result.CellX, result.CellY],
                        NewCoreHp = target.Grid.CoreHp,
                        HitSequence = target.Grid.HitSequence,
                        ShooterId = shooterEntityId,
                        IsContenderShooter = !isSpectatorShooter,
                        ArmorDamage = result.ArmorDamage,
                        CoreDamage = result.CoreDamage,
                        Killed = result.CoreDestroyed
                    });
                }

                if (result.CoreDestroyed)
                {
                    HandleContenderEliminated(target, shooterContender, shooterEntityId, shooterLabel, isSpectatorShooter);
                }
            }
            else
            {
                var spec = State.Spectators.Spectators[targetRef.Index];
                if (!spec.Alive || !_spectatorBodies.TryGetValue(spec.Id, out var body))
                {
                    return;
                }

                if (shooterContender is not null)
                {
                    ulong specStableId = SpectatorStableIdBase + (ulong)spec.Id;
                    ulong lockedId = shooterContender.TargetLock.LockedStableId;
                    bool lockedOnThisSpec = lockedId == specStableId;

                    Vector3 shooterOrigin = new(
                        shooterContender.X,
                        MatchRules.GetObserverEyeY(shooterContender.Y, shooterContender.Grid.Spec),
                        shooterContender.Z);
                    Vector3 rayOrigin = (float.IsFinite(shooterPos.X) && float.IsFinite(shooterPos.Y) && float.IsFinite(shooterPos.Z))
                        ? shooterPos
                        : shooterOrigin;
                    Vector3 aimPt = new(
                        shooterContender.AimX,
                        float.IsFinite(shooterContender.AimY) ? shooterContender.AimY : shooterContender.Y,
                        shooterContender.AimZ);
                    Vector3 aimVec = aimPt - shooterOrigin;
                    float aimLenSq = aimVec.LengthSquared();
                    float shotLenSq = shotDir.LengthSquared();

                    const float EnemyRayAlignmentCos = 0.990f; // ~8.1 deg tight cone along actual projectile shotDir

                    bool IsAlignedWithEnemyContender(int candidateContenderId)
                    {
                        if (candidateContenderId == shooterContender.Id || shotLenSq <= 1e-4f)
                        {
                            return false;
                        }

                        ContenderState? other = null;
                        for (int ci = 0; ci < State.Contenders.Count; ci++)
                        {
                            if (State.Contenders[ci].Id == candidateContenderId)
                            {
                                other = State.Contenders[ci];
                                break;
                            }
                        }

                        if (other is not { Alive: true } || State.AreAllies(shooterContender.Id, other.Id))
                        {
                            return false;
                        }

                        Vector3 toTarget = new Vector3(
                            other.X,
                            MatchRules.GetTargetAimY(other.Y, other.Grid.Spec),
                            other.Z) - rayOrigin;
                        float toTargetLenSq = toTarget.LengthSquared();
                        if (toTargetLenSq <= 1e-4f)
                        {
                            return false;
                        }

                        float cosShot = Vector3.Dot(shotDir, toTarget) / MathF.Sqrt(shotLenSq * toTargetLenSq);
                        return cosShot >= EnemyRayAlignmentCos;
                    }

                    bool lockedOnOtherContender =
                        TargetStableIds.TryDecode(lockedId, out var lockKind, out int lockedContenderId) &&
                        lockKind == TargetKind.Contender &&
                        IsAlignedWithEnemyContender(lockedContenderId);

                    bool aiTargetingOtherAlongRay =
                        !lockedOnThisSpec &&
                        !lockedOnOtherContender &&
                        shooterContender.AiTargetContenderId is int aiTargetId &&
                        IsAlignedWithEnemyContender(aiTargetId);

                    bool targetingOtherContender = lockedOnOtherContender || aiTargetingOtherAlongRay;
                    bool isIntentionalAim = lockedOnThisSpec;
                    if (!isIntentionalAim && !isSplash && !targetingOtherContender)
                    {
                        Vector3 specTarget = new(
                            spec.X,
                            MatchRules.GetTargetAimY(spec.Y, spec.Grid.Spec),
                            spec.Z);
                        Vector3 toSpecAim = specTarget - shooterOrigin;
                        float toSpecAimLenSq = toSpecAim.LengthSquared();
                        if (aimLenSq > 1e-4f && toSpecAimLenSq > 1e-4f)
                        {
                            float cosAimSpec = Vector3.Dot(aimVec, toSpecAim) / MathF.Sqrt(aimLenSq * toSpecAimLenSq);
                            isIntentionalAim = cosAimSpec >= 0.992f;
                        }

                        if (!isIntentionalAim && shotLenSq > 1e-4f)
                        {
                            Vector3 toSpecShot = specTarget - rayOrigin;
                            float toSpecShotLenSq = toSpecShot.LengthSquared();
                            if (toSpecShotLenSq > 1e-4f)
                            {
                                float cosShotSpec = Vector3.Dot(shotDir, toSpecShot) / MathF.Sqrt(shotLenSq * toSpecShotLenSq);
                                isIntentionalAim = cosShotSpec >= 0.975f;
                            }
                        }
                    }

                    float inDx = shooterContender.X - hitPoint.X;
                    float inDz = shooterContender.Z - hitPoint.Z;
                    float inLen = MathF.Sqrt(inDx * inDx + inDz * inDz);
                    float? inDirX = inLen > 1e-3f ? inDx / inLen : null;
                    float? inDirZ = inLen > 1e-3f ? inDz / inLen : null;

                    bool newlyProvoked = State.Spectators.OnSpectatorDamaged(
                        spec,
                        shooterContender.Id,
                        inDirX,
                        inDirZ,
                        damage,
                        isSplash,
                        isIntentionalAim);
                    if (newlyProvoked)
                    {
                        spec.BroadcastWakeupEmitted = true;
                        if (spec.Tier == SpectatorTier.Tourist)
                        {
                            State.Broadcast.EmitTouristPull(State.Time, shooterContender.Id);
                        }
                        else if (spec.Tier == SpectatorTier.Exemplar)
                        {
                            State.Broadcast.EmitExemplarWakeup(State.Time, shooterContender.Id);
                        }
                    }
                }

                var (localRight, localForward, localHeightNorm) = ComputeLocalHitCoords(hitPoint, body.Lane, spec.Grid.Spec, view);
                Vector3 hitNormal = ComputeBoxFaceNormal(hitPoint, body.Lane, spec.Grid.Spec, view, -shotDir);
                var result = spec.Grid.ApplyHit(localRight, localForward, localHeightNorm, damage, heatTransfer);
                if (!isSpectatorShooter && shooterContender is not null)
                {
                    shooterContender.ComponentsDestroyed += result.ComponentsDestroyed;
                    if (result.CoreDamage > 0f)
                    {
                        shooterContender.CoreHits++;
                    }
                    if (result.CoreDestroyed)
                    {
                        shooterContender.CoreBreaches++;
                    }
                    shooterContender.CombatStatsVersion++;
                }
                long hitId = State.AllocateHitEventId();
                State.HitEvents.Add(new HitFeedbackEvent(
                    EventId: hitId,
                    HitX: hitPoint.X,
                    HitY: hitPoint.Y,
                    HitZ: hitPoint.Z,
                    NormalX: hitNormal.X,
                    NormalY: hitNormal.Y,
                    NormalZ: hitNormal.Z,
                    SourceX: shooterPos.X,
                    SourceY: shooterPos.Y,
                    SourceZ: shooterPos.Z,
                    TargetKind: HitTargetKind.Spectator,
                    TargetId: spec.Id,
                    CellX: result.CellX,
                    CellY: result.CellY,
                    WeaponClass: weaponClass,
                    WeaponId: weaponId,
                    IsAirburst: isPdFlak && spec.Grid.Spec.IsVtol,
                    Ttl: 0.35f));

                if (RecordStepEvents)
                {
                    _stepEvents.Add(new HitImpactEvent
                    {
                        EventId = hitId,
                        HitX = hitPoint.X, HitY = hitPoint.Y, HitZ = hitPoint.Z,
                        NormalX = hitNormal.X, NormalY = hitNormal.Y, NormalZ = hitNormal.Z,
                        SourceX = shooterPos.X, SourceY = shooterPos.Y, SourceZ = shooterPos.Z,
                        TargetKind = (byte)HitTargetKind.Spectator,
                        TargetId = spec.Id,
                        CellX = result.CellX,
                        CellY = result.CellY,
                        WeaponClass = (byte)weaponClass,
                        WeaponId = weaponId,
                        IsAirburst = isPdFlak && spec.Grid.Spec.IsVtol,
                        Ttl = 0.35f,
                        NewCellArmor = spec.Grid.Armor[result.CellX, result.CellY],
                        NewCellTemp = spec.Grid.Temperature[result.CellX, result.CellY],
                        NewCoreHp = spec.Grid.CoreHp,
                        HitSequence = spec.Grid.HitSequence,
                        ShooterId = shooterEntityId,
                        IsContenderShooter = !isSpectatorShooter,
                        ArmorDamage = result.ArmorDamage,
                        CoreDamage = result.CoreDamage,
                        Killed = result.CoreDestroyed
                    });
                }

                if (result.CoreDestroyed)
                {
                    HandleSpectatorDestroyed(spec, shooterContender, shooterLabel);
                }
            }
        }

        public void ForceEliminateContender(int contenderId, ContenderState? killer = null)
        {
            if (contenderId < 0 || contenderId >= State.Contenders.Count)
            {
                return;
            }
            var victim = State.Contenders[contenderId];
            if (!victim.IsGroundedActive && !victim.IsInDropPod)
            {
                return;
            }
            var killHit = victim.Grid.ApplyHit(0f, 0f, 0.5f, 50000f, 0f);
            float dist = killer is not null
                ? Vector3.Distance(new Vector3(killer.X, killer.Y, killer.Z), new Vector3(victim.X, victim.Y, victim.Z))
                : 0f;
            DamageSourceKind synthKind = killer is not null
                ? (killer.Id == victim.Id ? DamageSourceKind.SelfSplash : DamageSourceKind.Contender)
                : DamageSourceKind.System;
            victim.IncomingDamage.Record(
                State.Time,
                synthKind,
                killer?.Id ?? -1,
                killer?.Name ?? "System",
                killer?.Grid.Spec.Id ?? string.Empty,
                killer?.Grid.Spec.Name ?? string.Empty,
                killer is not null ? "system_kill" : "system",
                killer is not null ? "Direct Elimination" : "System Elimination",
                killHit.ArmorDamage,
                killHit.CoreDamage,
                dist,
                wasKillingBlow: true);
            HandleContenderEliminated(
                victim,
                killer,
                killer?.Id ?? -1,
                killer?.Name ?? "System",
                isSpectatorShooter: false);
        }

        private void RecordContenderIncomingHit(
            ContenderState target,
            HitResult result,
            Vector3 shooterPos,
            string weaponId,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            int shooterEntityId,
            bool isSelfHit)
        {
            string weaponName = Catalog.TryGetModule(weaponId, out var modSpec)
                ? modSpec.Name
                : (string.IsNullOrEmpty(weaponId) ? "Unknown" : weaponId);
            float distMeters = (float.IsFinite(shooterPos.X) && float.IsFinite(shooterPos.Y) && float.IsFinite(shooterPos.Z))
                ? Vector3.Distance(shooterPos, new Vector3(target.X, target.Y, target.Z))
                : 0f;

            DamageSourceKind sourceKind;
            string sourceName;
            string sourceChassisId;
            string sourceChassisName;

            if (isSpectatorShooter)
            {
                bool outsideSafeRing = State.Spectators.SignedOutsideDistance(target.X, target.Z) > 0f;
                sourceKind = outsideSafeRing ? DamageSourceKind.RingEnforcement : DamageSourceKind.PatronSpectator;
                SpectatorState? spec = null;
                var specs = State.Spectators.Spectators;
                for (int i = 0; i < specs.Count; i++)
                {
                    if (specs[i].Id == shooterEntityId)
                    {
                        spec = specs[i];
                        break;
                    }
                }
                sourceName = !string.IsNullOrEmpty(shooterLabel)
                    ? shooterLabel
                    : (spec is not null ? $"{spec.Tier} Spectator" : "Patron Spectator");
                sourceChassisId = spec?.Grid.Spec.Id ?? string.Empty;
                sourceChassisName = spec?.Grid.Spec.Name ?? "Patron Rig";
            }
            else if (isSelfHit)
            {
                sourceKind = DamageSourceKind.SelfSplash;
                sourceName = target.Name;
                sourceChassisId = target.Grid.Spec.Id;
                sourceChassisName = target.Grid.Spec.Name;
            }
            else if (shooterContender is not null)
            {
                sourceKind = DamageSourceKind.Contender;
                sourceName = shooterContender.Name;
                sourceChassisId = shooterContender.Grid.Spec.Id;
                sourceChassisName = shooterContender.Grid.Spec.Name;
            }
            else
            {
                sourceKind = DamageSourceKind.System;
                sourceName = !string.IsNullOrEmpty(shooterLabel) ? shooterLabel : "System";
                sourceChassisId = string.Empty;
                sourceChassisName = string.Empty;
            }

            target.IncomingDamage.Record(
                State.Time,
                sourceKind,
                shooterEntityId,
                sourceName,
                sourceChassisId,
                sourceChassisName,
                weaponId,
                weaponName,
                result.ArmorDamage,
                result.CoreDamage,
                distMeters,
                wasKillingBlow: result.CoreDestroyed);
        }

        private void HandleContenderEliminated(
            ContenderState victim,
            ContenderState? shooterContender,
            int shooterEntityId,
            string shooterLabel,
            bool isSpectatorShooter)
        {
            if (_contenderBodies.TryGetValue(victim.Id, out var handle))
            {
                _world.RemoveBody(handle);
                _contenderBodies.Remove(victim.Id);
            }
            _contenderWalkers.Remove(victim.Id);

            victim.ActiveHoTKind = FieldRepairKind.None;
            victim.ActiveHoTRemainingSec = 0f;
            victim.ActiveHoTPauseSec = 0f;
            victim.HoTSyncAccumulatorSec = 0f;
            victim.HoTPendingCoreDelta = 0f;
            victim.HoTPendingArmorDelta = 0f;
            victim.RepairChannelKind = FieldRepairKind.None;
            victim.RepairChannelElapsedSec = 0f;
            victim.ChassisSwapChannelDropId = 0;
            victim.ChassisSwapChannelSec = 0f;
            victim.HoldChassisSwapCmd = false;
            victim.PreferredChassisSwapDropId = null;

            if (shooterContender is not null)
            {
                shooterContender.Kills++;
                shooterContender.ContenderKills++;
                shooterContender.CombatStatsVersion++;
            }

            float wreckArmorRatio = MathF.Min(victim.Grid.TotalArmorRatio(), ChassisGrid.SalvagedWreckArmorRatio);
            State.SpawnChassisDrop(victim.X, victim.Z, victim.Grid.Spec, isContested: false, isSalvagedWreck: true, armorRatio: wreckArmorRatio);
            for (int i = 0; i < victim.Grid.Mounted.Count; i++)
            {
                State.SpawnModuleDrop(victim.X + (i - 1) * 0.9f, victim.Z + 1.2f, victim.Grid.Mounted[i].Spec, isContested: false, isSalvagedWreck: true);
            }
            if (shooterContender is not null && shooterContender.Id != victim.Id)
            {
                State.SpawnRepairDrop(victim.X + 1.8f, victim.Z - 1.4f, FieldRepairKind.InstantCoreKit, isContested: false);
                State.SpawnRepairDrop(victim.X - 1.8f, victim.Z - 1.4f, FieldRepairKind.SlowPatch, isContested: false);
            }
            else
            {
                State.SpawnRepairDrop(victim.X - 1.8f, victim.Z - 1.4f, FieldRepairKind.SlowPatch, isContested: false);
            }

            int storedNano = victim.StoredNanokits;
            int storedPatch = victim.StoredRepairPatches;
            victim.StoredNanokits = 0;
            victim.StoredRepairPatches = 0;
            int totalStored = storedNano + storedPatch;
            if (totalStored > 0)
            {
                for (int sIdx = 0; sIdx < totalStored; sIdx++)
                {
                    float angle = (MathF.Tau * sIdx) / totalStored;
                    float radius = 2.6f + ((sIdx & 1) == 0 ? 0.0f : 0.6f);
                    float dx = victim.X + MathF.Cos(angle) * radius;
                    float dz = victim.Z + MathF.Sin(angle) * radius;
                    var kind = sIdx < storedNano ? FieldRepairKind.InstantCoreKit : FieldRepairKind.SlowPatch;
                    State.SpawnRepairDrop(dx, dz, kind, isContested: false);
                }
            }

            var craterEv = new TerrainStampEvent { Kind = (byte)TerrainStampKind.Crater, X = victim.X, Z = victim.Z, Radius = 5.2f, Depth = 1.3f };
            var scorchEv = new TerrainStampEvent { Kind = (byte)TerrainStampKind.Scorch, X = victim.X, Z = victim.Z, Radius = 6.2f };
            State.ApplyTerrainStamp(craterEv, recordInLedger: true);
            State.ApplyTerrainStamp(scorchEv, recordInLedger: true);
            State.OrbitalDrop.OnContenderEliminated(victim);
            BuildAndAssignVictimDeathRecap(victim, shooterContender, shooterEntityId, shooterLabel, isSpectatorShooter);
            _detectionMemoriesDirty = true;
            if (RecordStepEvents)
            {
                _stepEvents.Add(craterEv);
                _stepEvents.Add(scorchEv);
                _stepEvents.Add(new ContenderEliminatedEvent
                {
                    VictimId = victim.Id,
                    KillerId = shooterEntityId,
                    IsSpectatorKiller = isSpectatorShooter,
                    KillerKills = shooterContender?.Kills ?? 0,
                    VictimLifecycleByte = (byte)victim.Lifecycle
                });
            }
            State.Broadcast.EmitElimination(State.Time, shooterLabel, victim.Name, isSpectatorShooter);
        }

        private void BuildAndAssignVictimDeathRecap(
            ContenderState victim,
            ContenderState? shooterContender,
            int shooterEntityId,
            string shooterLabel,
            bool isSpectatorShooter)
        {
            bool hasLethal = victim.IncomingDamage.TryGetLatestKillingBlow(out var lethal);
            DeathCauseKind cause;
            if (isSpectatorShooter)
            {
                cause = (hasLethal && lethal.SourceKind == DamageSourceKind.RingEnforcement) ||
                        State.Spectators.SignedOutsideDistance(victim.X, victim.Z) > 0f
                    ? DeathCauseKind.RingEnforcement
                    : DeathCauseKind.PatronExecution;
            }
            else if (hasLethal && lethal.SourceKind == DamageSourceKind.ThermalMeltdown)
            {
                cause = DeathCauseKind.ThermalMeltdown;
            }
            else if (hasLethal && lethal.SourceKind == DamageSourceKind.TerrainImpact)
            {
                cause = DeathCauseKind.TerrainImpact;
            }
            else if ((hasLethal && lethal.SourceKind == DamageSourceKind.SelfSplash) ||
                     (shooterContender is not null && shooterContender.Id == victim.Id))
            {
                cause = DeathCauseKind.SelfDestruct;
            }
            else if (shooterContender is null && (!hasLethal || lethal.SourceKind == DamageSourceKind.System))
            {
                cause = DeathCauseKind.SystemElimination;
            }
            else
            {
                cause = DeathCauseKind.CoreBreach;
            }

            string killerName = hasLethal && !string.IsNullOrEmpty(lethal.SourceName)
                ? lethal.SourceName
                : (shooterContender?.Name ?? (!string.IsNullOrEmpty(shooterLabel) ? shooterLabel : "System"));
            string killerChassis = hasLethal && !string.IsNullOrEmpty(lethal.SourceChassisName)
                ? lethal.SourceChassisName
                : (shooterContender?.Grid.Spec.Name ?? string.Empty);
            string killingWeapon = hasLethal && !string.IsNullOrEmpty(lethal.WeaponName)
                ? lethal.WeaponName
                : "Unknown";
            float killingDist = hasLethal ? lethal.DistanceMeters : 0f;

            victim.LastDeathRecap = victim.IncomingDamage.BuildReport(
                currentTime: State.Time,
                cause: cause,
                killerName: killerName,
                killerChassisName: killerChassis,
                killingWeaponName: killingWeapon,
                killingDistanceMeters: killingDist,
                killerEntityId: shooterEntityId,
                isSpectatorKiller: isSpectatorShooter,
                matchStats: victim.GetMatchStats(State),
                isFinalElimination: victim.Lifecycle == ContenderLifecycle.Eliminated);
            victim.DeathRecapVersion++;
        }

        private void HandleSpectatorDestroyed(SpectatorState spec, ContenderState? shooterContender, string shooterLabel)
        {
            if (_spectatorBodies.TryGetValue(spec.Id, out var handle))
            {
                _world.RemoveBody(handle);
                _spectatorBodies.Remove(spec.Id);
            }
            _spectatorWalkers.Remove(spec.Id);

            if (shooterContender is not null)
            {
                shooterContender.Kills++;
                shooterContender.SpectatorKills++;
                shooterContender.CombatStatsVersion++;
            }

            var drops = SpectatorRing.RollSalvageDrops(spec, State.Rng);
            for (int i = 0; i < drops.Count; i++)
            {
                State.SpawnModuleDrop(spec.X + (i - 0.5f) * 1.1f, spec.Z, drops[i]);
            }
            var repairSalvage = SpectatorRing.RollRepairSalvage(spec, State.Rng);
            if (repairSalvage != FieldRepairKind.None)
            {
                State.SpawnRepairDrop(spec.X, spec.Z + 1.4f, repairSalvage, isContested: false);
            }

            var specCraterEv = new TerrainStampEvent { Kind = (byte)TerrainStampKind.Crater, X = spec.X, Z = spec.Z, Radius = 4.5f, Depth = 1.1f };
            var specScorchEv = new TerrainStampEvent { Kind = (byte)TerrainStampKind.Scorch, X = spec.X, Z = spec.Z, Radius = 5.4f };
            State.ApplyTerrainStamp(specCraterEv, recordInLedger: true);
            State.ApplyTerrainStamp(specScorchEv, recordInLedger: true);
            _detectionMemoriesDirty = true;
            if (RecordStepEvents)
            {
                _stepEvents.Add(specCraterEv);
                _stepEvents.Add(specScorchEv);
                _stepEvents.Add(new SpectatorDestroyedEvent
                {
                    SpectatorId = spec.Id,
                    KillerContenderId = shooterContender?.Id ?? -1,
                    KillerKills = shooterContender?.Kills ?? 0
                });
            }
            State.Broadcast.EmitElimination(State.Time, shooterLabel, $"{spec.Tier} Spectator", false);
        }

        bool IOrdnanceTargetSink.TryResolveActor(ulong stableId, out bool isContender, out int index)
        {
            if (_entityByStableId.TryGetValue(stableId, out var entry))
            {
                isContender = entry.IsContender;
                index = entry.Index;
                return true;
            }
            isContender = false;
            index = -1;
            return false;
        }

        Vector3 IOrdnanceTargetSink.GetActorAimPosition(bool isContender, int index)
        {
            if (isContender)
            {
                var c = State.Contenders[index];
                return new Vector3(c.X, MatchRules.GetTargetAimY(c.Y, c.Grid.Spec), c.Z);
            }
            var s = State.Spectators.Spectators[index];
            return new Vector3(s.X, MatchRules.GetTargetAimY(s.Y, s.Grid.Spec), s.Z);
        }

        void IOrdnanceTargetSink.ApplyDirectHit(
            ulong targetStableId,
            (float X, float Y, float Z) hitPoint,
            Vector3 shotDir,
            Vector3 shooterPos,
            WeaponVisualClass weaponClass,
            string weaponId,
            bool isAirburst,
            float damage,
            float heatTransfer,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            int shooterEntityId)
        {
            if (targetStableId == StadiumFootballStableId)
            {
                ApplyFootballWeaponImpulse(
                    shotDir,
                    new Vector3(hitPoint.X, hitPoint.Y, hitPoint.Z),
                    damage,
                    weaponId,
                    shooterContender);
                return;
            }
            if (!_entityByStableId.TryGetValue(targetStableId, out var targetRef))
            {
                return;
            }
            ApplyHitToTarget(
                targetRef,
                hitPoint,
                shotDir,
                shooterPos,
                weaponClass,
                weaponId,
                isAirburst,
                isSplash: false,
                damage,
                heatTransfer,
                shooterContender,
                shooterLabel,
                isSpectatorShooter,
                shooterEntityId,
                _world.View);
        }

        void IOrdnanceTargetSink.ApplySplashDamage(
            Vector3 center,
            float radius,
            float splashDamage,
            float heatTransfer,
            WeaponVisualClass weaponClass,
            string weaponId,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            int shooterEntityId,
            ulong ignoreStableId)
        {
            if (radius <= 0.1f || (splashDamage <= 0f && heatTransfer <= 0f))
            {
                return;
            }

            if (State.SionCity is { } sionCity && splashDamage > 0f && !Box3DPhysicsTileSync.IsBuildingTileStableId(ignoreStableId))
            {
                _buildingFractureScratch.Clear();
                _buildingRubbleScratch.Clear();
                _wallBreachScratch.Clear();
                if (sionCity.ApplyBlastDamage(center, radius, splashDamage, _buildingFractureScratch, _buildingRubbleScratch, _wallBreachScratch, State.Terrain) > 0)
                {
                    EmitBuildingFractureAndRubbleEvents(_buildingFractureScratch, _buildingRubbleScratch, _wallBreachScratch);
                }
            }
            if (State.SionTrees is { } sionTrees && splashDamage > 0f && !Box3DPhysicsTileSync.IsTreeTileStableId(ignoreStableId))
            {
                _treeEventsScratch.Clear();
                if (sionTrees.ApplyBlast(center, radius, splashDamage, _treeEventsScratch) > 0)
                {
                    EmitTreeStateEvents(_treeEventsScratch);
                }
            }
            if (State.SionFloodlights is { } sionFloodlights && splashDamage > 0f)
            {
                _floodlightEventsScratch.Clear();
                if (sionFloodlights.ApplyImpact(center, radius, splashDamage, _floodlightEventsScratch) > 0)
                {
                    EmitFloodlightStateEvents(_floodlightEventsScratch);
                }
            }
            if (State.SionCuratedProps is { } sionCuratedProps && splashDamage > 0f)
            {
                var propScratch = _inSecondaryPropBlast ? _secondaryPropEventsScratch : _curatedPropEventsScratch;
                propScratch.Clear();
                if (sionCuratedProps.ApplyBlast(center, radius, splashDamage, propScratch) > 0)
                {
                    EmitCuratedPropStateEvents(propScratch);
                }
            }
            if (State.CameraDrones is { Count: > 0 } drones && splashDamage > 0f)
            {
                _droneDestroyedScratch.Clear();
                float droneSplashRadius = MathF.Max(radius * 1.35f, 3.2f);
                int killerId = !isSpectatorShooter && shooterContender is not null ? shooterContender.Id : -1;
                float reentryX = shooterContender is not null ? shooterContender.X : center.X;
                float reentryZ = shooterContender is not null ? shooterContender.Z : center.Z;
                if (drones.ApplyBlastSplash(
                        center,
                        droneSplashRadius,
                        splashDamage,
                        killerId,
                        reentryX,
                        reentryZ,
                        ignoreStableId,
                        _droneDestroyedScratch) > 0)
                {
                    HandleDestroyedCameraDrones(_droneDestroyedScratch);
                }
            }

            if (State.StadiumFootball.Enabled && _hasStadiumFootballBody && ignoreStableId != StadiumFootballStableId)
            {
                Vector3 ballPos = State.StadiumFootball.Position;
                float rawDist = Vector3.Distance(center, ballPos);
                float effDist = MathF.Max(0f, rawDist - SionStadiumFootball.BallRadius);
                if (effDist <= radius)
                {
                    float atten = 1f - 0.55f * Math.Clamp(effDist / MathF.Max(0.1f, radius), 0f, 1f);
                    Vector3 pushDir = rawDist > 1e-4f
                        ? Vector3.Normalize(ballPos - center)
                        : Vector3.UnitZ;
                    float blastDmg = MathF.Max(splashDamage, heatTransfer * 0.5f) * atten;
                    ApplyFootballWeaponImpulse(
                        pushDir,
                        ballPos - pushDir * MathF.Min(rawDist, SionStadiumFootball.BallRadius * 0.7f),
                        blastDmg,
                        weaponId,
                        shooterContender,
                        isSplash: true);
                }
            }

            Vector3 shooterPos = center;
            if (!isSpectatorShooter && shooterContender is not null)
            {
                shooterPos = new Vector3(shooterContender.X, shooterContender.Y, shooterContender.Z);
            }
            else if (isSpectatorShooter)
            {
                var specs = State.Spectators.Spectators;
                for (int i = 0; i < specs.Count; i++)
                {
                    if (specs[i].Id == shooterEntityId)
                    {
                        shooterPos = new Vector3(specs[i].X, specs[i].Y, specs[i].Z);
                        break;
                    }
                }
            }

            var view = _world.View;
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive)
                {
                    continue;
                }
                if (shooterContender is not null && shooterContender.Id != c.Id && State.AreAllies(shooterContender.Id, c.Id))
                {
                    continue;
                }
                ulong cStable = ContenderStableIdBase + (ulong)c.Id;
                if (cStable == ignoreStableId)
                {
                    continue;
                }

                Vector3 cPos = new(c.X, c.Y, c.Z);
                float bodyPad = MathF.Max(c.Grid.Spec.HalfWidth, c.Grid.Spec.HalfLength);
                float rawDist = Vector3.Distance(center, cPos);
                float effDist = MathF.Max(0f, rawDist - bodyPad);
                if (effDist > radius)
                {
                    continue;
                }

                float atten = 1f - 0.55f * Math.Clamp(effDist / radius, 0f, 1f);
                Vector3 shotDir = rawDist > 1e-4f ? Vector3.Normalize(cPos - center) : Vector3.UnitY;
                Vector3 hitPt = cPos - shotDir * MathF.Min(rawDist, bodyPad * 0.7f);
                ApplyHitToTarget(
                    (true, i),
                    (hitPt.X, hitPt.Y, hitPt.Z),
                    shotDir,
                    shooterPos,
                    weaponClass,
                    weaponId,
                    isPdFlak: false,
                    isSplash: true,
                    splashDamage * atten,
                    heatTransfer * atten,
                    shooterContender,
                    shooterLabel,
                    isSpectatorShooter,
                    shooterEntityId,
                    view);

                if (c.IsGroundedActive && _contenderBodies.TryGetValue(c.Id, out var cBody))
                {
                    _contenderWalkers.TryGetValue(c.Id, out var cWs);
                    ApplySplashKnockbackImpulse(cBody.Lane, view, c.Grid.Spec.MassKg, cPos, shotDir, splashDamage * atten, cWs);
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive)
                {
                    continue;
                }
                ulong sStable = SpectatorStableIdBase + (ulong)s.Id;
                if (sStable == ignoreStableId)
                {
                    continue;
                }

                Vector3 sPos = new(s.X, s.Y, s.Z);
                float bodyPad = MathF.Max(s.Grid.Spec.HalfWidth, s.Grid.Spec.HalfLength);
                float rawDist = Vector3.Distance(center, sPos);
                float effDist = MathF.Max(0f, rawDist - bodyPad);
                if (effDist > radius)
                {
                    continue;
                }

                float atten = 1f - 0.55f * Math.Clamp(effDist / radius, 0f, 1f);
                Vector3 shotDir = rawDist > 1e-4f ? Vector3.Normalize(sPos - center) : Vector3.UnitY;
                Vector3 hitPt = sPos - shotDir * MathF.Min(rawDist, bodyPad * 0.7f);
                ApplyHitToTarget(
                    (false, i),
                    (hitPt.X, hitPt.Y, hitPt.Z),
                    shotDir,
                    shooterPos,
                    weaponClass,
                    weaponId,
                    isPdFlak: false,
                    isSplash: true,
                    splashDamage * atten,
                    heatTransfer * atten,
                    shooterContender,
                    shooterLabel,
                    isSpectatorShooter,
                    shooterEntityId,
                    view);

                if (s.Alive && _spectatorBodies.TryGetValue(s.Id, out var sBody))
                {
                    _spectatorWalkers.TryGetValue(s.Id, out var sWs);
                    ApplySplashKnockbackImpulse(sBody.Lane, view, s.Grid.Spec.MassKg, sPos, shotDir, splashDamage * atten, sWs);
                }
            }
        }

        private void ApplySplashKnockbackImpulse(
            int lane,
            Box3DSoaView view,
            float specMassKg,
            Vector3 bodyPos,
            Vector3 shotDir,
            float effectiveSplashDamage,
            WalkerState? ws = null)
        {
            float mass = view.Mass[lane];
            if (mass <= 0f || effectiveSplashDamage <= 0f)
            {
                return;
            }
            const float maxImpulseV = 12.0f;
            float kbSpeed = MathF.Min(maxImpulseV, effectiveSplashDamage * 0.045f * (2500f / MathF.Max(500f, specMassKg)));
            if (kbSpeed <= 0.15f)
            {
                return;
            }
            Vector3 hDir = new(shotDir.X, 0f, shotDir.Z);
            hDir = hDir.LengthSquared() > 1e-4f ? Vector3.Normalize(hDir) : Vector3.UnitZ;
            Vector3 kbDir = Vector3.Normalize(hDir + new Vector3(0f, 0.22f, 0f));
            _world.ApplyImpulse(
                lane,
                (kbDir.X * kbSpeed * mass, kbDir.Y * kbSpeed * mass, kbDir.Z * kbSpeed * mass),
                (bodyPos.X, bodyPos.Y, bodyPos.Z));
            ws?.NotifyExternalUpwardImpulse(kbDir.Y * kbSpeed);
        }

        void IOrdnanceTargetSink.EmitTracer(
            Vector3 start,
            Vector3 end,
            uint colorRgba,
            float ttl,
            WeaponVisualClass weaponClass,
            string weaponId,
            bool isSpectatorShooter,
            int shooterEntityId)
        {
            int tracerId = State.AllocateTracerId();
            State.Tracers.Add(new TracerEvent(
                start.X, start.Y, start.Z,
                end.X, end.Y, end.Z,
                colorRgba,
                ttl,
                weaponClass,
                weaponId,
                tracerId));
            if (RecordStepEvents)
            {
                _stepEvents.Add(new ShotFiredEvent
                {
                    TracerId = tracerId,
                    IsSpectatorShooter = isSpectatorShooter,
                    ShooterId = shooterEntityId,
                    StartX = start.X, StartY = start.Y, StartZ = start.Z,
                    EndX = end.X, EndY = end.Y, EndZ = end.Z,
                    ColorRgba = colorRgba,
                    Ttl = ttl,
                    WeaponClass = (byte)weaponClass,
                    WeaponId = weaponId
                });
            }
        }

        void IOrdnanceTargetSink.EmitNonActorHit(
            HitTargetKind targetKind,
            int targetId,
            Vector3 hitPoint,
            Vector3 normal,
            Vector3 shooterPos,
            WeaponVisualClass weaponClass,
            string weaponId,
            bool isAirburst,
            bool isSpectatorShooter,
            int shooterEntityId)
        {
            long hitId = State.AllocateHitEventId();
            State.HitEvents.Add(new HitFeedbackEvent(
                EventId: hitId,
                HitX: hitPoint.X,
                HitY: hitPoint.Y,
                HitZ: hitPoint.Z,
                NormalX: normal.X,
                NormalY: normal.Y,
                NormalZ: normal.Z,
                SourceX: shooterPos.X,
                SourceY: shooterPos.Y,
                SourceZ: shooterPos.Z,
                TargetKind: targetKind,
                TargetId: targetId,
                CellX: 0,
                CellY: 0,
                WeaponClass: weaponClass,
                WeaponId: weaponId,
                IsAirburst: isAirburst,
                Ttl: 0.35f));
            if (RecordStepEvents)
            {
                _stepEvents.Add(new HitImpactEvent
                {
                    EventId = hitId,
                    HitX = hitPoint.X, HitY = hitPoint.Y, HitZ = hitPoint.Z,
                    NormalX = normal.X, NormalY = normal.Y, NormalZ = normal.Z,
                    SourceX = shooterPos.X, SourceY = shooterPos.Y, SourceZ = shooterPos.Z,
                    TargetKind = (byte)targetKind,
                    TargetId = targetId,
                    WeaponClass = (byte)weaponClass,
                    WeaponId = weaponId,
                    IsAirburst = isAirburst,
                    Ttl = 0.35f,
                    ShooterId = shooterEntityId,
                    IsContenderShooter = !isSpectatorShooter
                });
            }
        }

        void IOrdnanceTargetSink.StampTerrainImpact(float x, float z, float craterRadius, float craterDepth, float scorchRadius)
        {
            if (craterRadius > 0f && craterDepth > 0f)
            {
                var ev = new TerrainStampEvent
                {
                    Kind = (byte)TerrainStampKind.Crater,
                    X = x,
                    Z = z,
                    Radius = craterRadius,
                    Depth = craterDepth
                };
                State.ApplyTerrainStamp(ev, recordInLedger: true);
                EmitStepEvent(ev);
            }
            if (scorchRadius > 0f)
            {
                var ev = new TerrainStampEvent
                {
                    Kind = (byte)TerrainStampKind.Scorch,
                    X = x,
                    Z = z,
                    Radius = scorchRadius
                };
                State.ApplyTerrainStamp(ev, recordInLedger: true);
                EmitStepEvent(ev);
            }
        }

        void IOrdnanceTargetSink.PrewarmBuildingRayTiles(Vector3 origin, Vector3 dir, float distance)
        {
            if (State.SionCity is { } city)
            {
                _tileSync.EnsureBuildingTilesAlongRay(_world, city, origin.X, origin.Y, origin.Z, dir.X, dir.Y, dir.Z, distance);
            }
        }

        bool IOrdnanceTargetSink.TryRaycastNonResidentStatic(
            Vector3 origin,
            Vector3 dir,
            float maxDistance,
            out ulong stableId,
            out Vector3 point,
            out Vector3 normal,
            out float distance)
        {
            stableId = 0UL;
            point = default;
            normal = default;
            distance = maxDistance;
            if (maxDistance <= 0f)
            {
                return false;
            }

            bool anyHit = false;
            float bestDist = maxDistance;

            if (State.SionCity is { } city &&
                city.TryRaycastNonResidentBuildings(
                    origin.X, origin.Y, origin.Z,
                    dir.X, dir.Y, dir.Z,
                    bestDist,
                    _isBuildingTileActivated,
                    out int bTile,
                    out Vector3 bPt,
                    out Vector3 bN,
                    out float bDist) &&
                bDist < bestDist)
            {
                bestDist = bDist;
                stableId = Box3DPhysicsTileSync.BuildingTileStableIdBase + (ulong)bTile;
                point = bPt;
                normal = bN;
                distance = bDist;
                anyHit = true;
            }

            if (State.SionTrees is { } trees &&
                trees.TryRaycastNonResidentTrees(
                    origin.X, origin.Y, origin.Z,
                    dir.X, dir.Y, dir.Z,
                    bestDist,
                    _isTreeTileActivated,
                    out int tTile,
                    out Vector3 tPt,
                    out Vector3 tN,
                    out float tDist) &&
                tDist < bestDist)
            {
                bestDist = tDist;
                stableId = Box3DPhysicsTileSync.TreeTileStableIdBase + (ulong)tTile;
                point = tPt;
                normal = tN;
                distance = tDist;
                anyHit = true;
            }

            if (State.SionFloodlights is { } floodlights &&
                floodlights.TryRaycastNonResidentFloodlights(
                    origin.X, origin.Y, origin.Z,
                    dir.X, dir.Y, dir.Z,
                    bestDist,
                    _isFloodlightTileActivated,
                    out int fTile,
                    out Vector3 fPt,
                    out Vector3 fN,
                    out float fDist) &&
                fDist < bestDist)
            {
                bestDist = fDist;
                stableId = Box3DPhysicsTileSync.FloodlightTileStableIdBase + (ulong)fTile;
                point = fPt;
                normal = fN;
                distance = fDist;
                anyHit = true;
            }

            if (State.SionCuratedProps is { } curatedProps &&
                curatedProps.TryRaycastProps(
                    origin.X, origin.Y, origin.Z,
                    dir.X, dir.Y, dir.Z,
                    bestDist,
                    out int pTile,
                    out _,
                    out Vector3 pPt,
                    out Vector3 pN,
                    out float pDist) &&
                pDist < bestDist)
            {
                bestDist = pDist;
                stableId = Box3DPhysicsTileSync.CuratedPropTileStableIdBase + (ulong)pTile;
                point = pPt;
                normal = pN;
                distance = pDist;
                anyHit = true;
            }

            return anyHit;
        }

        void IOrdnanceTargetSink.ApplyBuildingImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage)
        {
            if (State.SionCity is { } city && Box3DPhysicsTileSync.IsBuildingTileStableId(targetStableId))
            {
                _buildingFractureScratch.Clear();
                _buildingRubbleScratch.Clear();
                _wallBreachScratch.Clear();
                if (city.ApplyBlastDamage(hitPoint, MathF.Max(1.8f, splashRadius), damage, _buildingFractureScratch, _buildingRubbleScratch, _wallBreachScratch, State.Terrain) > 0)
                {
                    EmitBuildingFractureAndRubbleEvents(_buildingFractureScratch, _buildingRubbleScratch, _wallBreachScratch);
                }
            }
        }

        private void EmitBuildingFractureAndRubbleEvents(
            List<BuildingFractureEvent> fractures,
            List<TerrainStampEvent> rubbleStamps,
            List<WallBreachEvent>? breaches = null)
        {
            for (int i = 0; i < fractures.Count; i++)
            {
                var ev = fractures[i];
                State.ScarLedger.RecordBuildingState(ev.BuildingId, ev.CollapsedMask, ev.DamagedMask);
                _stepEvents.Add(ev);
            }
            if (breaches is not null)
            {
                for (int i = 0; i < breaches.Count; i++)
                {
                    var br = breaches[i];
                    var (lo, hi) = WallCellState.UnpackMissing11Bytes(br.MissingMask11);
                    State.ScarLedger.RecordWallCellState(new WallCellKey(br.BuildingId, br.ZoneIndex, br.SegIndex, br.CellU, br.CellV, br.MemberKind), lo, hi);
                    _stepEvents.Add(br);
                }
            }
            for (int i = 0; i < rubbleStamps.Count; i++)
            {
                var ts = rubbleStamps[i];
                State.ApplyTerrainStamp(ts, recordInLedger: true);
                _stepEvents.Add(ts);
            }
        }

        void IOrdnanceTargetSink.PrewarmTreeRayTiles(Vector3 origin, Vector3 dir, float distance)
        {
            if (State.SionTrees is { } trees)
            {
                _tileSync.EnsureTreeTilesAlongRay(_world, trees, origin.X, origin.Z, dir.X, dir.Z, distance);
            }
        }

        void IOrdnanceTargetSink.ApplyTreeImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage)
        {
            if (State.SionTrees is { } trees && Box3DPhysicsTileSync.IsTreeTileStableId(targetStableId))
            {
                _treeEventsScratch.Clear();
                if (trees.ApplyBlast(hitPoint, MathF.Max(2.5f, splashRadius), damage, _treeEventsScratch) > 0)
                {
                    EmitTreeStateEvents(_treeEventsScratch);
                }
            }
        }

        private void EmitTreeStateEvents(List<TreeStateEvent> events)
        {
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (!ev.IsCrackOnly)
                {
                    State.ScarLedger.RecordTreeState(ev.TreeId, ev.State);
                }
                EmitStepEvent(ev);
            }
        }

        void IOrdnanceTargetSink.PrewarmFloodlightRayTiles(Vector3 origin, Vector3 dir, float distance)
        {
            if (State.SionFloodlights is { } floodlights)
            {
                _tileSync.EnsureFloodlightTilesAlongRay(_world, floodlights, origin.X, origin.Z, dir.X, dir.Z, distance);
            }
        }

        void IOrdnanceTargetSink.ApplyFloodlightImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage)
        {
            if (State.SionFloodlights is { } floodlights && Box3DPhysicsTileSync.IsFloodlightStableId(targetStableId))
            {
                int tileIdx = (int)(targetStableId - Box3DPhysicsTileSync.FloodlightTileStableIdBase);
                int tx = tileIdx % SionFloodlightCatalog.TileGrid;
                int tz = tileIdx / SionFloodlightCatalog.TileGrid;
                ushort? directId = floodlights.TryFindTowerAtHit(tx, tz, hitPoint, out ushort tid) ? tid : null;
                _floodlightEventsScratch.Clear();
                if (floodlights.ApplyImpact(hitPoint, MathF.Max(2.2f, splashRadius), damage, _floodlightEventsScratch, directId) > 0)
                {
                    EmitFloodlightStateEvents(_floodlightEventsScratch);
                }
            }
        }

        void IOrdnanceTargetSink.ApplyCuratedPropImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage)
        {
            if (State.SionCuratedProps is { } props && Box3DPhysicsTileSync.IsCuratedPropTileStableId(targetStableId))
            {
                int tileIdx = (int)(targetStableId - Box3DPhysicsTileSync.CuratedPropTileStableIdBase);
                int tx = tileIdx % SionCuratedPropCatalog.TileGrid;
                int tz = tileIdx / SionCuratedPropCatalog.TileGrid;
                var scratch = _inSecondaryPropBlast ? _secondaryPropEventsScratch : _curatedPropEventsScratch;
                scratch.Clear();
                if (props.ApplyDirectImpact(tx, tz, hitPoint, damage, scratch) > 0)
                {
                    EmitCuratedPropStateEvents(scratch);
                }
            }
        }

        private void EmitCuratedPropStateEvents(List<CuratedPropStateEvent> events)
        {
            if (!_inSecondaryPropBlast)
            {
                _explosivePropPopCentersScratch.Clear();
            }

            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (!ev.IsCrackOnly && ev.State == (byte)CuratedPropState.Destroyed)
                {
                    State.ScarLedger.RecordCuratedPropState(ev.PropId, ev.State);
                    if (!_inSecondaryPropBlast && ev.IsExplosive && _explosivePropPopCentersScratch.Count < 4)
                    {
                        _explosivePropPopCentersScratch.Add(new Vector3(ev.ImpactX, ev.ImpactY, ev.ImpactZ));
                    }
                }
                EmitStepEvent(ev);
            }

            if (!_inSecondaryPropBlast && _explosivePropPopCentersScratch.Count > 0)
            {
                _inSecondaryPropBlast = true;
                try
                {
                    for (int i = 0; i < _explosivePropPopCentersScratch.Count; i++)
                    {
                        Vector3 popCenter = _explosivePropPopCentersScratch[i];
                        ((IOrdnanceTargetSink)this).ApplySplashDamage(
                            popCenter,
                            radius: 5.0f,
                            splashDamage: 40f,
                            heatTransfer: 12f,
                            WeaponVisualClass.Explosive,
                            "prop_fuel_pop",
                            shooterContender: null,
                            shooterLabel: "EXPLOSIVE PROP",
                            isSpectatorShooter: false,
                            shooterEntityId: -1,
                            ignoreStableId: 0UL);
                    }
                }
                finally
                {
                    _explosivePropPopCentersScratch.Clear();
                    _inSecondaryPropBlast = false;
                }
            }
        }

        bool IOrdnanceTargetSink.TryHitAirborneTarget(
            Vector3 origin,
            Vector3 dir,
            float maxDist,
            ulong shooterStableId,
            out ulong targetStableId,
            out float hitDist,
            out Vector3 hitPoint,
            out Vector3 hitNormal)
        {
            if (State.CameraDrones is { Count: > 0 } drones &&
                drones.TryRaycastClosest(origin, dir, maxDist, out ushort droneId, out hitDist, out hitPoint, out hitNormal))
            {
                targetStableId = TargetStableIds.ForCameraDrone(droneId);
                return true;
            }

            targetStableId = 0UL;
            hitDist = maxDist;
            hitPoint = default;
            hitNormal = Vector3.UnitY;
            return false;
        }

        void IOrdnanceTargetSink.ApplyAirborneTargetImpact(
            ulong targetStableId,
            Vector3 hitPoint,
            Vector3 shotDir,
            float damage,
            ContenderState? shooterContender,
            bool isSpectatorShooter,
            int shooterEntityId)
        {
            if (State.CameraDrones is not { Count: > 0 } drones ||
                !TargetStableIds.TryDecodeCameraDroneId(targetStableId, out ushort droneId))
            {
                return;
            }

            _droneDestroyedScratch.Clear();
            int killerId = !isSpectatorShooter && shooterContender is not null ? shooterContender.Id : -1;
            float reentryX = shooterContender is not null ? shooterContender.X : hitPoint.X;
            float reentryZ = shooterContender is not null ? shooterContender.Z : hitPoint.Z;
            if (drones.ApplyDamage(
                    droneId,
                    damage,
                    shotDir,
                    killerId,
                    reentryX,
                    reentryZ,
                    CameraDroneKillKind.Direct,
                    _droneDestroyedScratch))
            {
                HandleDestroyedCameraDrones(_droneDestroyedScratch);
            }
        }

        private void HandleDestroyedCameraDrones(List<DroneDestroyedNotice> notices)
        {
            for (int i = 0; i < notices.Count; i++)
            {
                var n = notices[i];
                if (n.KillerContenderId >= 0 && n.KillerContenderId < State.Contenders.Count)
                {
                    var killer = State.Contenders[n.KillerContenderId];
                    killer.BroadcastAttention = MathF.Min(
                        CameraDroneSwarm.BroadcastAttentionMax,
                        killer.BroadcastAttention + CameraDroneSwarm.BroadcastAttentionSwatGain);
                    killer.DroneSwatsThisMatch++;

                    State.Spectators.OnCameraDroneDestroyed(
                        killer.Id,
                        n.X,
                        n.Y,
                        n.Z,
                        out _,
                        out bool crossedThreshold);

                    if (crossedThreshold ||
                        (State.Time - killer.LastDroneSwatBroadcastTime) >= 12.0f)
                    {
                        killer.LastDroneSwatBroadcastTime = State.Time;
                        State.Broadcast.EmitCameraDroneSwat(State.Time, killer.Id, killer.DroneSwatsThisMatch, crossedThreshold);
                    }
                }

                // Public skyward wreck telemetry ONLY — never expose occluded shooter coordinates on global events!
                EmitStepEvent(new DroneDestroyedEvent
                {
                    DroneId = n.DroneId,
                    KillerContenderId = n.KillerContenderId,
                    KillKind = (byte)n.KillKind,
                    X = n.X,
                    Y = n.Y,
                    Z = n.Z,
                    ImpulseX = n.ImpulseX,
                    ImpulseY = n.ImpulseY,
                    ImpulseZ = n.ImpulseZ
                });
            }
        }

        private void EmitFloodlightStateEvents(List<FloodlightStateEvent> events)
        {
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                State.ScarLedger.RecordFloodlightState(ev.TowerId, ev.State, ev.CollapseYaw);
                EmitStepEvent(ev);
            }
        }

        private static Vector3 ComputeBoxFaceNormal(
            (float X, float Y, float Z) hitPoint,
            int lane,
            ChassisSpec spec,
            Box3DSoaView view,
            Vector3 fallback)
        {
            var bodyPos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
            var bodyQuat = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
            var local = Vector3.Transform(new Vector3(hitPoint.X, hitPoint.Y, hitPoint.Z) - bodyPos, Quaternion.Conjugate(bodyQuat));

            float nx = MathF.Abs(local.X) / MathF.Max(0.1f, spec.HalfWidth);
            float ny = MathF.Abs(local.Y) / MathF.Max(0.1f, spec.HalfHeight);
            float nz = MathF.Abs(local.Z) / MathF.Max(0.1f, spec.HalfLength);

            Vector3 localNormal;
            if (nx >= ny && nx >= nz)
                localNormal = new Vector3(local.X >= 0f ? 1f : -1f, 0f, 0f);
            else if (ny >= nx && ny >= nz)
                localNormal = new Vector3(0f, local.Y >= 0f ? 1f : -1f, 0f);
            else
                localNormal = new Vector3(0f, 0f, local.Z >= 0f ? 1f : -1f);

            Vector3 worldNormal = Vector3.Transform(localNormal, bodyQuat);
            return worldNormal.LengthSquared() > 1e-6f ? Vector3.Normalize(worldNormal) : fallback;
        }

        private static (float LocalRight, float LocalForward, float LocalHeightNorm) ComputeLocalHitCoords(
            (float X, float Y, float Z) hitPoint,
            int lane,
            ChassisSpec spec,
            Box3DSoaView view)
        {
            var bodyPos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
            var bodyQuat = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
            var local = Vector3.Transform(new Vector3(hitPoint.X, hitPoint.Y, hitPoint.Z) - bodyPos, Quaternion.Conjugate(bodyQuat));

            float localRight = Math.Clamp(-local.X / MathF.Max(0.1f, spec.HalfWidth), -1f, 1f);
            float localForward = Math.Clamp(local.Z / MathF.Max(0.1f, spec.HalfLength), -1f, 1f);
            float localHeightNorm = Math.Clamp((local.Y / MathF.Max(0.1f, spec.HalfHeight)) * 0.5f + 0.5f, 0f, 1f);
            return (localRight, localForward, localHeightNorm);
        }

        private float ResolveAimTargetY(float aimX, float aimZ, ulong shooterStableId)
        {
            float bestDistSq = 9f * 9f;
            float bestY = State.Terrain.SampleHeight(aimX, aimZ) + 0.9f;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.IsGroundedActive || ContenderStableIdBase + (ulong)c.Id == shooterStableId)
                {
                    continue;
                }
                float dx = c.X - aimX;
                float dz = c.Z - aimZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestY = c.Y;
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || SpectatorStableIdBase + (ulong)s.Id == shooterStableId)
                {
                    continue;
                }
                float dx = s.X - aimX;
                float dz = s.Z - aimZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestY = s.Y;
                }
            }

            return bestY;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            State.ChassisSwapped -= OnContenderChassisSwapped;
            State.LoadoutChanged -= OnContenderLoadoutChanged;
            State.ContenderRespawned -= OnContenderLoadoutChanged;
            State.DropSpawned -= OnDropSpawned;
            State.DropPickedUp -= OnDropPickedUp;
            State.RepairApplied -= OnContenderRepairApplied;
            State.ContenderPodTouchedDown -= OnContenderPodTouchedDown;
            State.Broadcast.LineEmitted -= OnBroadcastLineEmitted;
            _tileSync.Dispose();
            _world.Dispose();
        }

        private sealed class BotWorldQueryAdapter : IBotWorldQuery, IBotRouteFeedback
        {
            public const float SensorLimitMeters = 450f;
            private const float RouteReplanIntervalSec = 2.0f;
            private const float MinReplanCooldownSec = 0.35f;
            private const float DirectClearRangeMeters = 32.0f;
            private const float WaypointLookaheadMeters = 12.0f;
            private const float OffPathReplanMeters = 2.0f * NavField.CellSizeMeters;
            private const float BlockedCellPenaltyMeters = 160.0f;
            private const int MaxActivePenalties = 16;

            private readonly ArenaSession _session;
            private readonly int _index;
            private readonly bool _isSpectator;

            private readonly NavAStarScratch _astarScratch = new();
            private readonly List<int> _cachedPath = new(64);
            private readonly List<float> _cachedRemCost = new(64);
            private readonly List<(int Cell, float ExpiresAt)> _penalties = new(8);

            private int _cachedGoalCell = -1;
            private float _cachedGoalX;
            private float _cachedGoalZ;
            private int _cachedFieldVersion = -1;
            private bool _cachedIsRing;
            private bool _cachedPlanFailed;
            private int _cachedFailedSelfCell = -1;
            private int _cachedFailedSelfComp = -1;
            private bool _cachedIsDirect;
            private MobilityKind _cachedMobility;
            private float _cachedPlanTime = float.NegativeInfinity;
            private int _cachedCursor;
            private bool _forceReplan;

            private float _lastWpX;
            private float _lastWpZ;
            private float _lastWpRemCost;
            private bool _hasLastWp;

            public BotWorldQueryAdapter(ArenaSession session, int index, bool isSpectator = false)
            {
                _session = session;
                _index = index;
                _isSpectator = isSpectator;
            }

            private (float X, float Y, float Z) GetObserverPos()
            {
                if (_isSpectator)
                {
                    var s = _session.State.Spectators.Spectators[_index];
                    return (s.X, s.Y, s.Z);
                }
                var c = _session.State.Contenders[_index];
                return (c.X, c.Y, c.Z);
            }

            private float EffectiveSensorLimit =>
                SensorLimitMeters * _session.State.Weather.GetSensorRangeMultiplier();

            public float MaxSensorRangeMeters => EffectiveSensorLimit;

            private (float X, float Z) ClampHorizontal(float x, float z)
            {
                var (sx, _, sz) = GetObserverPos();
                if (!float.IsFinite(x) || !float.IsFinite(z))
                {
                    return (sx, sz);
                }

                float limit = EffectiveSensorLimit;
                double dx = (double)x - sx;
                double dz = (double)z - sz;
                double maxAbs = Math.Max(Math.Abs(dx), Math.Abs(dz));
                if (maxAbs <= 0.0)
                {
                    return (sx, sz);
                }
                double nx = dx / maxAbs;
                double nz = dz / maxAbs;
                double dist = maxAbs * Math.Sqrt(nx * nx + nz * nz);
                if (dist > limit)
                {
                    double scale = limit / dist;
                    return ((float)(sx + dx * scale), (float)(sz + dz * scale));
                }
                return (x, z);
            }

            public float SampleTerrainHeight(float x, float z)
            {
                var (cx, cz) = ClampHorizontal(x, z);
                return _session.State.Terrain.SampleHeight(cx, cz);
            }

            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z)
            {
                var (cx, cz) = ClampHorizontal(x, z);
                return _session.State.Terrain.SampleNormal(cx, cz);
            }

            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz)
            {
                if (!float.IsFinite(ax) || !float.IsFinite(ay) || !float.IsFinite(az) ||
                    !float.IsFinite(bx) || !float.IsFinite(by) || !float.IsFinite(bz))
                {
                    return false;
                }

                var (sx, sy, sz) = GetObserverPos();
                var selfPos = new Vector3(sx, sy, sz);
                var pA = new Vector3(ax, ay, az);
                var pB = new Vector3(bx, by, bz);
                float limit = EffectiveSensorLimit;
                float maxSq = limit * limit;
                if (Vector3.DistanceSquared(selfPos, pA) > maxSq ||
                    Vector3.DistanceSquared(selfPos, pB) > maxSq ||
                    Vector3.DistanceSquared(pA, pB) > maxSq)
                {
                    return false;
                }
                return _session.HasLineOfSight(ax, ay, az, bx, by, bz);
            }

            public bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
            {
                hitDistance = 0f;
                if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z) ||
                    !float.IsFinite(direction.X) || !float.IsFinite(direction.Y) || !float.IsFinite(direction.Z) ||
                    !float.IsFinite(maxDistance) || maxDistance <= 0f)
                {
                    return false;
                }

                double ddx = direction.X;
                double ddy = direction.Y;
                double ddz = direction.Z;
                double dirLenSq = ddx * ddx + ddy * ddy + ddz * ddz;
                if (!double.IsFinite(dirLenSq) || dirLenSq < 1e-12)
                {
                    return false;
                }

                var (sx, sy, sz) = GetObserverPos();
                double rx = (double)origin.X - sx;
                double ry = (double)origin.Y - sy;
                double rz = (double)origin.Z - sz;
                double rSq = rx * rx + ry * ry + rz * rz;
                double maxR = EffectiveSensorLimit;
                if (!double.IsFinite(rSq) || rSq > maxR * maxR)
                {
                    return false;
                }

                double invLen = 1.0 / Math.Sqrt(dirLenSq);
                ddx *= invLen;
                ddy *= invLen;
                ddz *= invLen;

                // Analytically cap maxDistance to the exit intersection with the SensorLimitMeters sphere around self.
                double b = rx * ddx + ry * ddy + rz * ddz;
                double c = rSq - maxR * maxR;
                double disc = Math.Max(0.0, b * b - c);
                double tExit = Math.Max(0.0, -b + Math.Sqrt(disc));
                float clampedMax = (float)Math.Min((double)maxDistance, tExit);
                if (clampedMax <= 1e-4f)
                {
                    return false;
                }

                Vector3 dir = new((float)ddx, (float)ddy, (float)ddz);
                return _session.RaycastStaticWorld(origin, dir, clampedMax, out hitDistance);
            }

            public bool IsPointBlocked(float x, float z, float padding = 0f)
            {
                var (cx, cz) = ClampHorizontal(x, z);
                float safePad = float.IsFinite(padding) ? MathF.Max(0f, padding) : 0f;
                float limit = _session.State.Terrain.MapHalfExtent - safePad;
                if (MathF.Abs(cx) >= limit || MathF.Abs(cz) >= limit)
                {
                    return true;
                }
                return _session.State.Occupancy.IsBlocked(cx, cz, safePad);
            }

            private MobilityKind GetObserverMobility() =>
                _isSpectator
                    ? _session.State.Spectators.Spectators[_index].Grid.Spec.Mobility
                    : _session.State.Contenders[_index].Grid.Spec.Mobility;

            private void PruneExpiredPenalties(float now)
            {
                for (int i = _penalties.Count - 1; i >= 0; i--)
                {
                    if (_penalties[i].ExpiresAt <= now || now < _penalties[i].ExpiresAt - 60f)
                    {
                        _penalties.RemoveAt(i);
                    }
                }
            }

            private int FillPenaltySpan(Span<(int Cell, float Penalty)> buffer, float now)
            {
                PruneExpiredPenalties(now);
                int count = Math.Min(_penalties.Count, buffer.Length);
                for (int i = 0; i < count; i++)
                {
                    buffer[i] = (_penalties[i].Cell, BlockedCellPenaltyMeters);
                }
                return count;
            }

            private bool EnsureRouteAndSelectWaypoint(
                bool ringGoal,
                float goalX,
                float goalZ,
                out float wpX,
                out float wpZ,
                out float costToGo)
            {
                wpX = 0f;
                wpZ = 0f;
                costToGo = 0f;

                MobilityKind mobility = GetObserverMobility();
                if (mobility == MobilityKind.Vtol)
                {
                    return false;
                }

                if (!ringGoal && (!float.IsFinite(goalX) || !float.IsFinite(goalZ)))
                {
                    return false;
                }

                NavField nav = _session.State.Nav;
                var (selfX, _, selfZ) = GetObserverPos();
                float now = _session.State.Time;
                int selfCell = nav.WorldToCellIndex(selfX, selfZ);
                int selfComp = nav.GetComponentId(selfCell, mobility);
                int goalCell = ringGoal ? -2 : nav.WorldToCellIndex(goalX, goalZ);

                Span<(int Cell, float Penalty)> penBuf = stackalloc (int Cell, float Penalty)[MaxActivePenalties];
                int penCount = FillPenaltySpan(penBuf, now);
                ReadOnlySpan<(int Cell, float Penalty)> penSpan = penCount > 0 ? penBuf[..penCount] : ReadOnlySpan<(int, float)>.Empty;

                if (!ringGoal && penCount == 0 && !_forceReplan)
                {
                    float directDx = goalX - selfX;
                    float directDz = goalZ - selfZ;
                    float directDistSq = directDx * directDx + directDz * directDz;
                    if (directDistSq <= DirectClearRangeMeters * DirectClearRangeMeters &&
                        nav.IsWorldPassable(selfX, selfZ, mobility) &&
                        nav.IsWorldPassable(goalX, goalZ, mobility) &&
                        nav.HasClearLineOfTravel(selfX, selfZ, goalX, goalZ, mobility))
                    {
                        _cachedPath.Clear();
                        _cachedRemCost.Clear();
                        _cachedGoalCell = goalCell;
                        _cachedGoalX = goalX;
                        _cachedGoalZ = goalZ;
                        _cachedFieldVersion = nav.Version;
                        _cachedIsRing = false;
                        _cachedPlanFailed = false;
                        _cachedFailedSelfCell = -1;
                        _cachedFailedSelfComp = -1;
                        _cachedIsDirect = true;
                        _cachedMobility = mobility;
                        _cachedPlanTime = now;
                        _cachedCursor = 0;
                        _lastWpX = goalX;
                        _lastWpZ = goalZ;
                        _lastWpRemCost = 0f;
                        _hasLastWp = true;
                        wpX = goalX;
                        wpZ = goalZ;
                        costToGo = MathF.Sqrt(directDistSq);
                        return true;
                    }
                }

                bool samePlanContext =
                    !_forceReplan &&
                    !_cachedIsDirect &&
                    _cachedIsRing == ringGoal &&
                    _cachedFieldVersion == nav.Version &&
                    _cachedMobility == mobility &&
                    now >= _cachedPlanTime &&
                    (now - _cachedPlanTime < RouteReplanIntervalSec);

                bool goalMovedBeyondHysteresis = false;
                bool hugeGoalJump = false;
                if (samePlanContext && !ringGoal && _cachedGoalCell != goalCell)
                {
                    float gdx = goalX - _cachedGoalX;
                    float gdz = goalZ - _cachedGoalZ;
                    float gMoveSq = gdx * gdx + gdz * gdz;
                    float tdx = _cachedGoalX - selfX;
                    float tdz = _cachedGoalZ - selfZ;
                    float distToCachedGoal = MathF.Sqrt(tdx * tdx + tdz * tdz);
                    float hystM = distToCachedGoal < 40f ? 10f : MathF.Min(48f, distToCachedGoal * 0.22f);
                    goalMovedBeyondHysteresis = gMoveSq > hystM * hystM;
                    hugeGoalJump = gMoveSq > 64f * 64f;
                }

                if (samePlanContext && _cachedPlanFailed)
                {
                    if (selfCell != _cachedFailedSelfCell || selfComp != _cachedFailedSelfComp)
                    {
                        _cachedPlanFailed = false;
                        _cachedFailedSelfCell = -1;
                        _cachedFailedSelfComp = -1;
                        samePlanContext = false;
                    }
                    else if (!hugeGoalJump && (!goalMovedBeyondHysteresis || (now - _cachedPlanTime < MinReplanCooldownSec)))
                    {
                        return false;
                    }
                    else
                    {
                        samePlanContext = false;
                    }
                }

                bool needReplan = !samePlanContext || _cachedPath.Count == 0;
                if (!needReplan && goalMovedBeyondHysteresis && (hugeGoalJump || now - _cachedPlanTime >= MinReplanCooldownSec))
                {
                    needReplan = true;
                }

                if (!needReplan)
                {
                    int closestIdx = _cachedCursor;
                    float closestDistSq = float.PositiveInfinity;
                    int scanStart = Math.Max(0, _cachedCursor - 2);
                    int scanEnd = Math.Min(_cachedPath.Count, _cachedCursor + 12);
                    for (int i = scanStart; i < scanEnd; i++)
                    {
                        nav.CellToWorld(_cachedPath[i], out float cx, out float cz);
                        float dx = cx - selfX;
                        float dz = cz - selfZ;
                        float d2 = dx * dx + dz * dz;
                        if (d2 < closestDistSq)
                        {
                            closestDistSq = d2;
                            closestIdx = i;
                        }
                    }

                    if (closestDistSq > OffPathReplanMeters * OffPathReplanMeters)
                    {
                        needReplan = true;
                    }
                    else
                    {
                        _cachedCursor = closestIdx;
                    }
                }

                if (needReplan)
                {
                    bool ok = ringGoal
                        ? nav.TraceRingPath(selfX, selfZ, mobility, _astarScratch, _cachedPath, _cachedRemCost, penSpan)
                        : nav.FindPath(selfX, selfZ, goalX, goalZ, mobility, _astarScratch, _cachedPath, _cachedRemCost, penSpan);

                    _cachedGoalCell = goalCell;
                    _cachedGoalX = goalX;
                    _cachedGoalZ = goalZ;
                    _cachedFieldVersion = nav.Version;
                    _cachedIsRing = ringGoal;
                    _cachedIsDirect = false;
                    _cachedMobility = mobility;
                    _cachedPlanTime = now;
                    _cachedCursor = 0;
                    _forceReplan = false;

                    if (!ok || _cachedPath.Count == 0)
                    {
                        _cachedPath.Clear();
                        _cachedRemCost.Clear();
                        _cachedPlanFailed = true;
                        _cachedFailedSelfCell = selfCell;
                        _cachedFailedSelfComp = selfComp;
                        _hasLastWp = false;
                        return false;
                    }
                    _cachedPlanFailed = false;
                    _cachedFailedSelfCell = -1;
                    _cachedFailedSelfComp = -1;
                }

                if (ringGoal && _cachedPath.Count == 1 && _cachedRemCost[0] <= 0f)
                {
                    wpX = _session.State.Spectators.FinalCenterX;
                    wpZ = _session.State.Spectators.FinalCenterZ;
                    _lastWpX = wpX;
                    _lastWpZ = wpZ;
                    _lastWpRemCost = 0f;
                    _hasLastWp = true;
                    float dx = wpX - selfX;
                    float dz = wpZ - selfZ;
                    costToGo = MathF.Sqrt(dx * dx + dz * dz);
                    return true;
                }

                int penGen = penCount > 0 ? nav.PreparePenaltyOverlay(_astarScratch, penSpan) : 0;

                int chosenIdx = -1;
                float minLeadSq = WaypointLookaheadMeters * WaypointLookaheadMeters;
                int lookEnd = Math.Min(_cachedPath.Count, _cachedCursor + 14);
                for (int i = _cachedCursor; i < lookEnd; i++)
                {
                    nav.CellToWorld(_cachedPath[i], out float cx, out float cz);
                    float dx = cx - selfX;
                    float dz = cz - selfZ;
                    float d2 = dx * dx + dz * dz;
                    if (d2 <= minLeadSq && i < _cachedPath.Count - 1)
                    {
                        continue;
                    }
                    if (nav.HasClearLineOfTravel(selfX, selfZ, cx, cz, mobility, _astarScratch, penGen))
                    {
                        chosenIdx = i;
                        break;
                    }
                }

                if (chosenIdx < 0)
                {
                    for (int i = Math.Min(_cachedCursor + 1, _cachedPath.Count - 1); i < lookEnd; i++)
                    {
                        nav.CellToWorld(_cachedPath[i], out float cx, out float cz);
                        if (nav.HasClearLineOfTravel(selfX, selfZ, cx, cz, mobility, _astarScratch, penGen))
                        {
                            chosenIdx = i;
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                if (chosenIdx < 0)
                {
                    chosenIdx = Math.Min(_cachedCursor + 1, _cachedPath.Count - 1);
                }

                int chosenCell = _cachedPath[chosenIdx];
                if (!ringGoal &&
                    chosenIdx == _cachedPath.Count - 1 &&
                    chosenCell == _cachedGoalCell &&
                    nav.HasClearLineOfTravel(selfX, selfZ, goalX, goalZ, mobility, _astarScratch, penGen))
                {
                    wpX = goalX;
                    wpZ = goalZ;
                    _lastWpRemCost = 0f;
                }
                else
                {
                    nav.CellToWorld(chosenCell, out wpX, out wpZ);
                    _lastWpRemCost = _cachedRemCost[chosenIdx];
                }

                _lastWpX = wpX;
                _lastWpZ = wpZ;
                _hasLastWp = true;
                float wdx = wpX - selfX;
                float wdz = wpZ - selfZ;
                costToGo = MathF.Sqrt(wdx * wdx + wdz * wdz) + _lastWpRemCost;
                return true;
            }

            public bool TryGetRouteWaypoint(float goalX, float goalZ, out float wpX, out float wpZ) =>
                EnsureRouteAndSelectWaypoint(ringGoal: false, goalX, goalZ, out wpX, out wpZ, out _);

            public bool TryGetRingWaypoint(out float wpX, out float wpZ) =>
                EnsureRouteAndSelectWaypoint(ringGoal: true, 0f, 0f, out wpX, out wpZ, out _);

            public bool TryGetRouteCostToGo(float goalX, float goalZ, bool ringGoal, out float costToGo)
            {
                float now = _session.State.Time;
                NavField nav = _session.State.Nav;
                int navVersion = nav.Version;
                if (_cachedPlanFailed &&
                    !_forceReplan &&
                    _cachedFieldVersion == navVersion &&
                    _cachedIsRing == ringGoal &&
                    now >= _cachedPlanTime &&
                    now - _cachedPlanTime < MinReplanCooldownSec)
                {
                    var (selfX, _, selfZ) = GetObserverPos();
                    int selfCell = nav.WorldToCellIndex(selfX, selfZ);
                    int selfComp = nav.GetComponentId(selfCell, GetObserverMobility());
                    if (selfCell == _cachedFailedSelfCell && selfComp == _cachedFailedSelfComp)
                    {
                        costToGo = 0f;
                        return false;
                    }
                    _cachedPlanFailed = false;
                    _cachedFailedSelfCell = -1;
                    _cachedFailedSelfComp = -1;
                }

                if (_hasLastWp &&
                    !_forceReplan &&
                    _cachedIsRing == ringGoal &&
                    _cachedFieldVersion == navVersion &&
                    (_cachedIsDirect || _cachedPath.Count > 0))
                {
                    if (ringGoal || _cachedGoalCell == _session.State.Nav.WorldToCellIndex(goalX, goalZ) ||
                        (!_cachedIsDirect && now >= _cachedPlanTime && now - _cachedPlanTime < MinReplanCooldownSec))
                    {
                        var (selfX, _, selfZ) = GetObserverPos();
                        float dx = _lastWpX - selfX;
                        float dz = _lastWpZ - selfZ;
                        costToGo = MathF.Sqrt(dx * dx + dz * dz) + _lastWpRemCost;
                        return true;
                    }
                }
                return EnsureRouteAndSelectWaypoint(ringGoal, goalX, goalZ, out _, out _, out costToGo);
            }

            public void PenalizeBlockedRouteCell(float worldX, float worldZ, float durationSec = 10f)
            {
                if (!float.IsFinite(worldX) || !float.IsFinite(worldZ) || durationSec <= 0f)
                {
                    return;
                }

                NavField nav = _session.State.Nav;
                var (selfX, _, selfZ) = GetObserverPos();
                int selfCell = nav.WorldToCellIndex(selfX, selfZ);
                int targetCell = nav.WorldToCellIndex(worldX, worldZ);

                if (targetCell == selfCell)
                {
                    float dx = worldX - selfX;
                    float dz = worldZ - selfZ;
                    float lenSq = dx * dx + dz * dz;
                    if (lenSq > 0.01f)
                    {
                        float invLen = NavField.CellSizeMeters / MathF.Sqrt(lenSq);
                        targetCell = nav.WorldToCellIndex(selfX + dx * invLen, selfZ + dz * invLen);
                    }
                }

                if (targetCell == selfCell && _cachedPath.Count > 0)
                {
                    int startIdx = Math.Clamp(_cachedCursor, 0, _cachedPath.Count - 1);
                    for (int i = startIdx; i < _cachedPath.Count; i++)
                    {
                        if (_cachedPath[i] != selfCell)
                        {
                            targetCell = _cachedPath[i];
                            break;
                        }
                    }
                }

                if (targetCell == selfCell)
                {
                    return;
                }

                float now = _session.State.Time;
                float expiresAt = now + durationSec;
                PruneExpiredPenalties(now);

                _cachedPlanFailed = false;
                _cachedFailedSelfCell = -1;
                _cachedFailedSelfComp = -1;
                _cachedIsDirect = false;

                for (int i = 0; i < _penalties.Count; i++)
                {
                    if (_penalties[i].Cell == targetCell)
                    {
                        _penalties[i] = (targetCell, MathF.Max(_penalties[i].ExpiresAt, expiresAt));
                        _forceReplan = true;
                        return;
                    }
                }

                if (_penalties.Count >= MaxActivePenalties)
                {
                    _penalties.RemoveAt(0);
                }
                _penalties.Add((targetCell, expiresAt));
                _forceReplan = true;
            }
        }
    }
}
