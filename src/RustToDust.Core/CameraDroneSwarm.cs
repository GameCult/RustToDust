using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core
{
    public enum CameraDroneLifecycle : byte
    {
        Patrol = 0,
        Tracking = 1,
        Reentry = 2,
        DestroyedPause = 3
    }

    public enum CameraDroneIntensity : byte
    {
        Ambient = 0,
        Skirmish = 1,
        Promising = 2,
        SwatAlert = 3
    }

    public enum CameraDroneKillKind : byte
    {
        Direct = 0,
        Blast = 1
    }

    public enum CameraDroneTargetKind : byte
    {
        PatrolRing = 0,
        Contender = 1,
        Gunfire = 2,
        DropZone = 3,
        SwatSector = 4
    }

    public enum CameraDroneShotKind : byte
    {
        OverShoulder = 0,
        CrossfireTwoShot = 1,
        SlowHeroOrbit = 2,
        HighEstablishing = 3,
        LowTracking = 4
    }

    public readonly record struct CameraDroneRenderSample(
        ushort DroneId,
        Vector3 Pos,
        Vector3 Vel,
        float Yaw,
        float Pitch,
        CameraDroneLifecycle Lifecycle,
        CameraDroneIntensity Intensity,
        byte HealthQuarter,
        bool SpotlightOn,
        Vector3 LookTarget = default,
        float FovDeg = CameraDroneSwarm.DefaultCameraFovDeg,
        CameraDroneShotKind ShotKind = CameraDroneShotKind.SlowHeroOrbit,
        float ShotScore = 0f);

    public readonly record struct DroneDestroyedNotice(
        ushort DroneId,
        int KillerContenderId,
        CameraDroneKillKind KillKind,
        float X,
        float Y,
        float Z,
        float ImpulseX,
        float ImpulseY,
        float ImpulseZ,
        float ReentryTargetX,
        float ReentryTargetZ);

    public readonly record struct BroadcastSighting(
        int ContenderId,
        float X,
        float Y,
        float Z);

    /// <summary>
    /// Server-authoritative Structure-of-Arrays (SoA) Imperial Broadcast camera drone swarm.
    /// Zero Box3D dynamic bodies; 64x64 zero-alloc 2D spatial hash for neighbor separation,
    /// weapon ray-sphere hits, and airburst blast queries.
    /// </summary>
    public sealed class CameraDroneSwarm
    {
        public const int MaxCapacity = 320;
        public const int DefaultDroneCount = 60;
        public const int DesertDroneCount = 20;
        public const float DefaultCameraFovDeg = 58.0f;

        public static int DefaultCountForMap(ArenaMapKind mapKind) =>
            mapKind == ArenaMapKind.Desert ? DesertDroneCount : DefaultDroneCount;

        public static float GetBaseFovForShotKind(CameraDroneShotKind kind) => kind switch
        {
            CameraDroneShotKind.OverShoulder => 50.0f,
            CameraDroneShotKind.CrossfireTwoShot => 70.0f,
            CameraDroneShotKind.SlowHeroOrbit => 58.0f,
            CameraDroneShotKind.HighEstablishing => 78.0f,
            CameraDroneShotKind.LowTracking => 64.0f,
            _ => DefaultCameraFovDeg
        };
        public const float MaxHp = 18f;
        public const float HitRadius = 0.85f;
        public const float DestroyedPauseSeconds = 0.45f;
        public const float ReentrySpawnAltitudeAgl = 410f;
        public const float ReentryMaxWorldY = 940f;
        public const float ReentryDescentSpeed = 126f;
        public const float MinOrbitAgl = 12f;
        public const float MaxOrbitAgl = 28f;
        public const float MinOrbitRadius = 24f;
        public const float MaxOrbitRadius = 55f;
        public const float BroadcastAttentionDecayPerSec = 0.45f;
        public const float BroadcastAttentionSwatGain = 35f;
        public const float BroadcastAttentionMax = 120f;
        public const float PreFightProximityMeters = 140f;

        private const int GridSize = 64;
        private const int GridCellCount = GridSize * GridSize;
        private const float CellSize = 48f;
        private const float InvCellSize = 1f / CellSize;
        private const float GridOrigin = -GridSize * CellSize * 0.5f; // -1536 m
        private const int ReassignIntervalTicks = 12; // 5 Hz at 60 Hz sim
        private const int MaxHotspots = 32;

        private struct Hotspot
        {
            public float X;
            public float Z;
            public float Weight;
            public CameraDroneTargetKind Kind;
            public short TargetIndex;
            public short NearestEnemyIndex;
            public CameraDroneIntensity Intensity;
        }

        // SoA kinematics
        public readonly float[] PosX;
        public readonly float[] PosY;
        public readonly float[] PosZ;
        public readonly float[] PrevPosX;
        public readonly float[] PrevPosY;
        public readonly float[] PrevPosZ;
        public readonly float[] VelX;
        public readonly float[] VelY;
        public readonly float[] VelZ;
        public readonly float[] Yaw;
        public readonly float[] PrevYaw;
        public readonly float[] Pitch;
        public readonly float[] PrevPitch;

        // SoA lifecycle & targeting
        public readonly byte[] Lifecycle;
        public readonly byte[] Intensity;
        public readonly byte[] TargetKind;
        public readonly short[] TargetIndex;
        public readonly float[] AnchorX;
        public readonly float[] AnchorZ;
        public readonly float[] OrbitPhase;
        public readonly float[] OrbitRadius;
        public readonly float[] OrbitAltAgl;
        public readonly float[] OrbitDirSign;

        // SoA combat & replenishment
        public readonly float[] Hp;
        public readonly float[] StateTimer;
        public readonly float[] SectorPullAlert;
        public readonly byte[] SpotlightOn;

        // SoA directed camera framing
        public readonly byte[] ShotKind;
        public readonly float[] ShotScore;
        public readonly float[] FovDeg;
        public readonly float[] LookTargetX;
        public readonly float[] LookTargetY;
        public readonly float[] LookTargetZ;
        private readonly float[] _prevLookTargetX;
        private readonly float[] _prevLookTargetY;
        private readonly float[] _prevLookTargetZ;
        private readonly short[] _pairTargetIndex;
        private readonly byte[] _shotLosCache;

        // Fixed zero-alloc 64x64 spatial hash
        private readonly short[] _cellHead = new short[GridCellCount];
        private readonly short[] _cellNext;
        private bool _spatialDirty = true;

        // Per-drone surface/roof clearance caches (triangle-inequality safe)
        private readonly float[] _roofClearX;
        private readonly float[] _roofClearZ;
        private readonly byte[] _roofClearSafe;
        private readonly int[] _roofClearColVer;
        private readonly float[] _aheadCacheX;
        private readonly float[] _aheadCacheZ;
        private readonly float[] _aheadCacheVal;
        private readonly int[] _aheadCacheColVer;
        private readonly int[] _aheadCacheStructVer;
        private readonly float[] _anchorCacheX;
        private readonly float[] _anchorCacheZ;
        private readonly float[] _anchorCacheVal;
        private readonly int[] _anchorCacheColVer;
        private readonly int[] _anchorCacheStructVer;

        // Fixed zero-alloc interest-scoring scratch
        private readonly Hotspot[] _hotspots = new Hotspot[MaxHotspots];
        private readonly int[] _hotspotQuotas = new int[MaxHotspots];
        private readonly int[] _hotspotAssigned = new int[MaxHotspots];
        private readonly byte[] _droneAssignedFlag;
        private readonly Bots.BotGunfirePing[] _gunfireScratch = new Bots.BotGunfirePing[MatchState.MaxGunfireHistory];

        private uint _rngState;
        private int _tickCounter;
        private bool _lastStepWasReassignTick;

        public int Count { get; }
        public bool LastStepWasReassignTick => _lastStepWasReassignTick;

        public CameraDroneSwarm(int seed, MatchState state, int count = DefaultDroneCount)
        {
            ArgumentNullException.ThrowIfNull(state);
            Count = Math.Clamp(count, 0, MaxCapacity);
            _rngState = (uint)(seed ^ 0x5A3C9E17);
            if (_rngState == 0u) _rngState = 0xA5A5A5A5u;

            PosX = new float[Count];
            PosY = new float[Count];
            PosZ = new float[Count];
            PrevPosX = new float[Count];
            PrevPosY = new float[Count];
            PrevPosZ = new float[Count];
            VelX = new float[Count];
            VelY = new float[Count];
            VelZ = new float[Count];
            Yaw = new float[Count];
            PrevYaw = new float[Count];
            Pitch = new float[Count];
            PrevPitch = new float[Count];

            Lifecycle = new byte[Count];
            Intensity = new byte[Count];
            TargetKind = new byte[Count];
            TargetIndex = new short[Count];
            AnchorX = new float[Count];
            AnchorZ = new float[Count];
            OrbitPhase = new float[Count];
            OrbitRadius = new float[Count];
            OrbitAltAgl = new float[Count];
            OrbitDirSign = new float[Count];

            Hp = new float[Count];
            StateTimer = new float[Count];
            SectorPullAlert = new float[Count];
            SpotlightOn = new byte[Count];

            ShotKind = new byte[Count];
            ShotScore = new float[Count];
            FovDeg = new float[Count];
            LookTargetX = new float[Count];
            LookTargetY = new float[Count];
            LookTargetZ = new float[Count];
            _prevLookTargetX = new float[Count];
            _prevLookTargetY = new float[Count];
            _prevLookTargetZ = new float[Count];
            _pairTargetIndex = new short[Count];
            _shotLosCache = new byte[Count];
            Array.Fill(_pairTargetIndex, (short)-1);

            _cellNext = new short[Count];
            _droneAssignedFlag = new byte[Count];

            _roofClearX = new float[Count];
            _roofClearZ = new float[Count];
            _roofClearSafe = new byte[Count];
            _roofClearColVer = new int[Count];
            _aheadCacheX = new float[Count];
            _aheadCacheZ = new float[Count];
            _aheadCacheVal = new float[Count];
            _aheadCacheColVer = new int[Count];
            _aheadCacheStructVer = new int[Count];
            _anchorCacheX = new float[Count];
            _anchorCacheZ = new float[Count];
            _anchorCacheVal = new float[Count];
            _anchorCacheColVer = new int[Count];
            _anchorCacheStructVer = new int[Count];
            Array.Fill(_roofClearColVer, -1);
            Array.Fill(_aheadCacheColVer, -1);
            Array.Fill(_anchorCacheColVer, -1);

            InitializeSwarm(state);
            RebuildSpatialHash();
            _spatialDirty = false;
        }

        private float NextFloat01()
        {
            uint x = _rngState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _rngState = x;
            return (x & 0x00FFFFFFu) * (1f / 16777216f);
        }

        private void InitializeSwarm(MatchState state)
        {
            float safeCenterX = state.Spectators.SafeCenterX;
            float safeCenterZ = state.Spectators.SafeCenterZ;
            float safeR = MathF.Max(120f, state.Spectators.SafeRadius * 0.88f);
            float mapLimit = MathF.Max(160f, state.Terrain.MapHalfExtent - 35f);
            float spawnMaxR = MathF.Min(safeR, mapLimit);
            const float goldenAngle = 2.39996323f;

            for (int i = 0; i < Count; i++)
            {
                float frac = (i + 0.5f) / MathF.Max(1, Count);
                float r = MathF.Pow(frac, 0.68f) * spawnMaxR;
                float theta = i * goldenAngle + NextFloat01() * 0.25f;
                float ax = safeCenterX + MathF.Cos(theta) * r;
                float az = safeCenterZ + MathF.Sin(theta) * r;

                float orbR = MinOrbitRadius + NextFloat01() * (MaxOrbitRadius - MinOrbitRadius);
                float patrolLoopR = 165f + (i % 7) * 22f;
                float phase = NextFloat01() * MathF.Tau;
                float x = Math.Clamp(ax + MathF.Cos(phase) * patrolLoopR, -mapLimit, mapLimit);
                float z = Math.Clamp(az + MathF.Sin(phase) * patrolLoopR, -mapLimit, mapLimit);

                float agl = MinOrbitAgl + 1.5f + NextFloat01() * (MaxOrbitAgl - MinOrbitAgl - 3.0f);
                float surfY = SampleClearanceSurfaceY(state, x, z);
                float y = surfY + agl;

                float dirSign = (i & 1) == 0 ? 1f : -1f;
                float tangX = -MathF.Sin(phase) * dirSign;
                float tangZ = MathF.Cos(phase) * dirSign;
                float speed = 16f;
                float vx = tangX * speed;
                float vz = tangZ * speed;
                float tangentYaw = MathF.Atan2(vx, vz);

                PosX[i] = x;
                PosY[i] = y;
                PosZ[i] = z;
                PrevPosX[i] = x;
                PrevPosY[i] = y;
                PrevPosZ[i] = z;
                VelX[i] = vx;
                VelY[i] = 0f;
                VelZ[i] = vz;
                Yaw[i] = tangentYaw;
                PrevYaw[i] = tangentYaw;
                Pitch[i] = -0.35f;
                PrevPitch[i] = -0.35f;

                Lifecycle[i] = (byte)CameraDroneLifecycle.Patrol;
                Intensity[i] = (byte)CameraDroneIntensity.Ambient;
                TargetKind[i] = (byte)CameraDroneTargetKind.PatrolRing;
                TargetIndex[i] = -1;
                AnchorX[i] = ax;
                AnchorZ[i] = az;
                OrbitPhase[i] = phase;
                OrbitRadius[i] = orbR;
                OrbitAltAgl[i] = agl;
                OrbitDirSign[i] = dirSign;

                Hp[i] = MaxHp;
                StateTimer[i] = 0f;
                SectorPullAlert[i] = 0f;
                SpotlightOn[i] = 1;

                ShotKind[i] = (byte)CameraDroneShotKind.HighEstablishing;
                ShotScore[i] = 0.15f;
                FovDeg[i] = GetBaseFovForShotKind(CameraDroneShotKind.HighEstablishing);
                LookTargetX[i] = ax;
                LookTargetY[i] = surfY + 2.0f;
                LookTargetZ[i] = az;
                _prevLookTargetX[i] = ax;
                _prevLookTargetY[i] = surfY + 2.0f;
                _prevLookTargetZ[i] = az;
            }
        }

        public void SnapshotPreviousPoses()
        {
            for (int i = 0; i < Count; i++)
            {
                PrevPosX[i] = PosX[i];
                PrevPosY[i] = PosY[i];
                PrevPosZ[i] = PosZ[i];
                PrevYaw[i] = Yaw[i];
                PrevPitch[i] = Pitch[i];
                _prevLookTargetX[i] = LookTargetX[i];
                _prevLookTargetY[i] = LookTargetY[i];
                _prevLookTargetZ[i] = LookTargetZ[i];
            }
        }

        public void Step(
            float dt,
            MatchState state,
            float mapHalfExtent,
            Func<float, float, float, float, float, float, bool>? hasLineOfSight = null)
        {
            if (Count == 0 || dt <= 0f)
            {
                _lastStepWasReassignTick = false;
                return;
            }

            // Decay contender BroadcastAttention (camera-drone magnetism only; never spectator hostility)
            var contenders = state.Contenders;
            for (int c = 0; c < contenders.Count; c++)
            {
                float attn = contenders[c].BroadcastAttention;
                if (attn > 0f)
                {
                    contenders[c].BroadcastAttention = MathF.Max(0f, attn - BroadcastAttentionDecayPerSec * dt);
                }
            }

            // Staggered true-state interest scoring (5 Hz, plus immediate tick 0)
            _lastStepWasReassignTick = (_tickCounter % ReassignIntervalTicks) == 0;
            if (_lastStepWasReassignTick)
            {
                ReassignTargets(state, mapHalfExtent);
            }
            _tickCounter++;

            float safeR = MathF.Max(80f, state.Spectators.SafeRadius);
            float clampLim = MathF.Max(120f, mapHalfExtent - 24f);

            for (int i = 0; i < Count; i++)
            {
                var lc = (CameraDroneLifecycle)Lifecycle[i];
                if (SectorPullAlert[i] > 0f)
                {
                    SectorPullAlert[i] = MathF.Max(0f, SectorPullAlert[i] - dt);
                }

                if (lc == CameraDroneLifecycle.DestroyedPause)
                {
                    StateTimer[i] -= dt;
                    VelX[i] = 0f;
                    VelY[i] = 0f;
                    VelZ[i] = 0f;
                    SpotlightOn[i] = 0;
                    if (StateTimer[i] <= 0f)
                    {
                        LaunchReentry(i, state, clampLim);
                    }
                    continue;
                }

                if (lc == CameraDroneLifecycle.Reentry)
                {
                    StepReentryDrone(i, dt, state, clampLim);
                    continue;
                }

                StepOrbitDrone(i, dt, state, safeR, clampLim, hasLineOfSight);
            }

            if (_spatialDirty || (_tickCounter & 1) == 0)
            {
                RebuildSpatialHash();
                _spatialDirty = false;
            }
        }

        public int CollectSightings(
            MatchState state,
            Func<float, float, float, float, float, float, bool> hasLos,
            Span<BroadcastSighting> dest)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(hasLos);

            if (!_lastStepWasReassignTick || Count == 0 || dest.IsEmpty)
            {
                return 0;
            }

            var contenders = state.Contenders;
            int cCount = contenders.Count;
            if (cCount == 0)
            {
                return 0;
            }

            Span<bool> seen = cCount <= 32 ? stackalloc bool[cCount] : new bool[cCount];
            seen.Clear();
            int written = 0;

            for (int i = 0; i < Count && written < dest.Length; i++)
            {
                if ((CameraDroneLifecycle)Lifecycle[i] != CameraDroneLifecycle.Tracking ||
                    (CameraDroneTargetKind)TargetKind[i] != CameraDroneTargetKind.Contender)
                {
                    continue;
                }

                int cid = TargetIndex[i];
                if ((uint)cid >= (uint)cCount || seen[cid])
                {
                    continue;
                }

                var contender = contenders[cid];
                if (!contender.IsGroundedActive)
                {
                    continue;
                }

                float dx = PosX[i] - contender.X;
                float dz = PosZ[i] - contender.Z;
                float maxDist = OrbitRadius[i] + 25f;
                if (dx * dx + dz * dz > maxDist * maxDist)
                {
                    continue;
                }

                float aimY = MatchRules.GetTargetAimY(contender.Y, contender.Grid.Spec);
                if (hasLos(PosX[i], PosY[i], PosZ[i], contender.X, aimY, contender.Z))
                {
                    seen[cid] = true;
                    dest[written++] = new BroadcastSighting(contender.Id, contender.X, contender.Y, contender.Z);
                    if (written >= cCount)
                    {
                        break;
                    }
                }
            }

            return written;
        }

        private void LaunchReentry(int i, MatchState state, float clampLim)
        {
            _spatialDirty = true;
            float ax = Math.Clamp(AnchorX[i], -clampLim, clampLim);
            float az = Math.Clamp(AnchorZ[i], -clampLim, clampLim);
            AnchorX[i] = ax;
            AnchorZ[i] = az;

            // Angled orbital entry streak offset slightly from target sector so players see the bright plunge
            float entryAngle = OrbitPhase[i];
            float lateralOffset = 92f;
            float sx = Math.Clamp(ax + MathF.Cos(entryAngle) * lateralOffset, -clampLim, clampLim);
            float sz = Math.Clamp(az + MathF.Sin(entryAngle) * lateralOffset, -clampLim, clampLim);
            float groundY = SampleClearanceSurfaceY(state, ax, az);
            float sy = MathF.Min(ReentryMaxWorldY, groundY + ReentrySpawnAltitudeAgl);

            float targetY = groundY + OrbitAltAgl[i];
            float dx = ax - sx;
            float dy = targetY - sy;
            float dz = az - sz;
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            float invDist = dist > 1e-3f ? 1f / dist : 1f;

            PosX[i] = sx;
            PosY[i] = sy;
            PosZ[i] = sz;
            // Reset previous pose on orbital spawn so interpolation does not smear from wreck site
            PrevPosX[i] = sx;
            PrevPosY[i] = sy;
            PrevPosZ[i] = sz;

            VelX[i] = dx * invDist * ReentryDescentSpeed;
            VelY[i] = dy * invDist * ReentryDescentSpeed;
            VelZ[i] = dz * invDist * ReentryDescentSpeed;

            float yaw = MathF.Atan2(dx, dz);
            float hDist = MathF.Sqrt(dx * dx + dz * dz);
            float pitch = MathF.Atan2(dy, MathF.Max(1f, hDist));
            Yaw[i] = yaw;
            PrevYaw[i] = yaw;
            Pitch[i] = pitch;
            PrevPitch[i] = pitch;

            Lifecycle[i] = (byte)CameraDroneLifecycle.Reentry;
            Intensity[i] = (byte)CameraDroneIntensity.SwatAlert;
            TargetKind[i] = (byte)CameraDroneTargetKind.SwatSector;
            TargetIndex[i] = -1;
            Hp[i] = MaxHp;
            StateTimer[i] = 0f;
            SectorPullAlert[i] = 16f;
            SpotlightOn[i] = 1;

            ShotKind[i] = (byte)CameraDroneShotKind.HighEstablishing;
            ShotScore[i] = 0f;
            FovDeg[i] = GetBaseFovForShotKind(CameraDroneShotKind.HighEstablishing);
            LookTargetX[i] = ax;
            LookTargetY[i] = groundY + 2.0f;
            LookTargetZ[i] = az;
            _prevLookTargetX[i] = ax;
            _prevLookTargetY[i] = groundY + 2.0f;
            _prevLookTargetZ[i] = az;
            _pairTargetIndex[i] = -1;
            _shotLosCache[i] = 0;
        }

        private void StepReentryDrone(int i, float dt, MatchState state, float clampLim)
        {
            float ax = AnchorX[i];
            float az = AnchorZ[i];
            float orbR = OrbitRadius[i];
            float phase = OrbitPhase[i];
            float goalX = Math.Clamp(ax + MathF.Cos(phase) * orbR, -clampLim, clampLim);
            float goalZ = Math.Clamp(az + MathF.Sin(phase) * orbR, -clampLim, clampLim);
            float surfGoal = SampleClearanceSurfaceY(state, goalX, goalZ);
            float surfAnchor = SampleClearanceSurfaceY(state, ax, az);
            float goalY = MathF.Max(surfGoal, surfAnchor) + OrbitAltAgl[i];

            ShotKind[i] = (byte)CameraDroneShotKind.HighEstablishing;
            FovDeg[i] = GetBaseFovForShotKind(CameraDroneShotKind.HighEstablishing);
            ShotScore[i] = 0f;
            LookTargetX[i] = ax;
            LookTargetY[i] = surfAnchor + 2.0f;
            LookTargetZ[i] = az;

            float dx = goalX - PosX[i];
            float dy = goalY - PosY[i];
            float dz = goalZ - PosZ[i];
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

            float altAboveGoal = PosY[i] - goalY;
            if (dist < 18f || altAboveGoal <= 8f)
            {
                Lifecycle[i] = (byte)CameraDroneLifecycle.Tracking;
                Intensity[i] = (byte)CameraDroneIntensity.SwatAlert;
                SpotlightOn[i] = 1;
                Hp[i] = MaxHp;
                if (PosY[i] < surfGoal + MinOrbitAgl)
                {
                    PosY[i] = surfGoal + MinOrbitAgl;
                }
                VelY[i] = Math.Clamp(VelY[i], -12f, 12f);
                return;
            }

            // Smooth retro-braking in the final 85 m above orbit altitude
            float brakeT = Math.Clamp(altAboveGoal / 85f, 0f, 1f);
            float desiredSpeed = 28f + (ReentryDescentSpeed - 28f) * brakeT;
            float invDist = dist > 1e-3f ? 1f / dist : 1f;
            float desVx = dx * invDist * desiredSpeed;
            float desVy = dy * invDist * desiredSpeed;
            float desVz = dz * invDist * desiredSpeed;

            float blend = Math.Clamp(6.5f * dt, 0f, 1f);
            VelX[i] += (desVx - VelX[i]) * blend;
            VelY[i] += (desVy - VelY[i]) * blend;
            VelZ[i] += (desVz - VelZ[i]) * blend;

            PosX[i] = Math.Clamp(PosX[i] + VelX[i] * dt, -clampLim, clampLim);
            PosY[i] += VelY[i] * dt;
            PosZ[i] = Math.Clamp(PosZ[i] + VelZ[i] * dt, -clampLim, clampLim);

            float localSurf = SampleClearanceSurfaceY(state, PosX[i], PosZ[i]);
            if (PosY[i] < localSurf + MinOrbitAgl)
            {
                PosY[i] = localSurf + MinOrbitAgl;
                VelY[i] = MathF.Max(0f, VelY[i]);
            }

            float hSpd = MathF.Sqrt(VelX[i] * VelX[i] + VelZ[i] * VelZ[i]);
            Yaw[i] = MathF.Atan2(VelX[i], VelZ[i]);
            Pitch[i] = MathF.Atan2(VelY[i], MathF.Max(1f, hSpd));
            SpotlightOn[i] = 1;
        }

        private void StepOrbitDrone(
            int i,
            float dt,
            MatchState state,
            float safeR,
            float clampLim,
            Func<float, float, float, float, float, float, bool>? hasLineOfSight)
        {
            var tk = (CameraDroneTargetKind)TargetKind[i];
            float lookTargetY = 0f;
            bool hasLookTargetY = false;
            bool hasPrimaryContender = false;
            float primaryYaw = OrbitPhase[i];

            if (tk == CameraDroneTargetKind.Contender)
            {
                int cid = TargetIndex[i];
                if ((uint)cid < (uint)state.Contenders.Count && state.Contenders[cid].IsGroundedActive)
                {
                    var c = state.Contenders[cid];
                    AnchorX[i] = c.X;
                    AnchorZ[i] = c.Z;
                    lookTargetY = c.Y + 1.5f;
                    hasLookTargetY = true;
                    hasPrimaryContender = true;
                    primaryYaw = c.Yaw;
                }
                else
                {
                    TargetKind[i] = (byte)CameraDroneTargetKind.PatrolRing;
                    TargetIndex[i] = -1;
                    Lifecycle[i] = (byte)CameraDroneLifecycle.Patrol;
                    Intensity[i] = (byte)CameraDroneIntensity.Ambient;
                    ShotKind[i] = (byte)CameraDroneShotKind.HighEstablishing;
                    _pairTargetIndex[i] = -1;
                    _shotLosCache[i] = 0;
                    tk = CameraDroneTargetKind.PatrolRing;
                }
            }
            else if (tk == CameraDroneTargetKind.PatrolRing)
            {
                // Keep patrol anchors lazily drifting inside the active safe ring
                float safeCenterX = state.Spectators.SafeCenterX;
                float safeCenterZ = state.Spectators.SafeCenterZ;
                float dxCenter = AnchorX[i] - safeCenterX;
                float dzCenter = AnchorZ[i] - safeCenterZ;
                float ar = MathF.Sqrt(dxCenter * dxCenter + dzCenter * dzCenter);
                float maxPatrolR = MathF.Min(safeR * 0.85f, clampLim - 40f);
                if (ar > maxPatrolR && ar > 1e-3f)
                {
                    float scale = maxPatrolR / ar;
                    AnchorX[i] = safeCenterX + dxCenter * scale;
                    AnchorZ[i] = safeCenterZ + dzCenter * scale;
                }
            }

            bool isTracking = (CameraDroneLifecycle)Lifecycle[i] == CameraDroneLifecycle.Tracking;
            var shotKind = isTracking ? (CameraDroneShotKind)ShotKind[i] : CameraDroneShotKind.HighEstablishing;
            if (!isTracking)
            {
                ShotKind[i] = (byte)CameraDroneShotKind.HighEstablishing;
            }

            int colVer = state.SionCity?.ColVersion ?? 0;
            int structVer = state.Terrain.StructuralVersion;
            float surfAnchor = isTracking
                ? SampleAnchorClearanceY(i, state, AnchorX[i], AnchorZ[i], colVer, structVer)
                : state.Terrain.SampleHeight(AnchorX[i], AnchorZ[i]);
            if (!hasLookTargetY)
            {
                lookTargetY = surfAnchor + 2.0f;
            }

            float orbR;
            float tangentSpeed;
            float targetAgl;
            float fovDeg;
            float lookX = AnchorX[i];
            float lookY = lookTargetY;
            float lookZ = AnchorZ[i];
            float desX;
            float desZ;

            if (!isTracking)
            {
                orbR = 185f + (i % 7) * 24f;
                tangentSpeed = 16.0f;
                targetAgl = OrbitAltAgl[i];
                fovDeg = GetBaseFovForShotKind(CameraDroneShotKind.HighEstablishing);
                float angSpeed = tangentSpeed / MathF.Max(20f, orbR);
                OrbitPhase[i] += OrbitDirSign[i] * angSpeed * dt;
                if (OrbitPhase[i] > MathF.Tau) OrbitPhase[i] -= MathF.Tau;
                else if (OrbitPhase[i] < 0f) OrbitPhase[i] += MathF.Tau;

                desX = Math.Clamp(AnchorX[i] + MathF.Cos(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                desZ = Math.Clamp(AnchorZ[i] + MathF.Sin(OrbitPhase[i]) * orbR, -clampLim, clampLim);
            }
            else
            {
                switch (shotKind)
                {
                    case CameraDroneShotKind.OverShoulder:
                        orbR = Math.Clamp(OrbitRadius[i] * 0.85f, 24f, 28f);
                        tangentSpeed = 5.0f;
                        targetAgl = MinOrbitAgl + 3.0f;
                        fovDeg = GetBaseFovForShotKind(CameraDroneShotKind.OverShoulder);
                        {
                            float angSpeed = tangentSpeed / orbR;
                            OrbitPhase[i] += OrbitDirSign[i] * angSpeed * dt;
                            if (OrbitPhase[i] > MathF.Tau) OrbitPhase[i] -= MathF.Tau;
                            else if (OrbitPhase[i] < 0f) OrbitPhase[i] += MathF.Tau;

                            desX = Math.Clamp(AnchorX[i] + MathF.Cos(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                            desZ = Math.Clamp(AnchorZ[i] + MathF.Sin(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                            if (hasPrimaryContender)
                            {
                                lookX = AnchorX[i] + MathF.Sin(primaryYaw) * 4.5f;
                                lookZ = AnchorZ[i] + MathF.Cos(primaryYaw) * 4.5f;
                            }
                        }
                        break;

                    case CameraDroneShotKind.CrossfireTwoShot:
                        orbR = Math.Clamp(OrbitRadius[i], 30f, 44f);
                        tangentSpeed = 5.8f;
                        targetAgl = MinOrbitAgl + 8.0f;
                        fovDeg = GetBaseFovForShotKind(CameraDroneShotKind.CrossfireTwoShot);
                        {
                            float angSpeed = tangentSpeed / orbR;
                            OrbitPhase[i] += OrbitDirSign[i] * angSpeed * dt;
                            if (OrbitPhase[i] > MathF.Tau) OrbitPhase[i] -= MathF.Tau;
                            else if (OrbitPhase[i] < 0f) OrbitPhase[i] += MathF.Tau;

                            int pairId = _pairTargetIndex[i];
                            if (hasPrimaryContender &&
                                (uint)pairId < (uint)state.Contenders.Count &&
                                state.Contenders[pairId].IsGroundedActive)
                            {
                                var c2 = state.Contenders[pairId];
                                float ax = c2.X - AnchorX[i];
                                float az = c2.Z - AnchorZ[i];
                                float sep = MathF.Sqrt(ax * ax + az * az);
                                float midShift = sep > 1e-3f ? MathF.Min(sep * 0.5f, 22f) / sep : 0f;
                                float midX = AnchorX[i] + ax * midShift;
                                float midZ = AnchorZ[i] + az * midShift;
                                float midY = 0.5f * (lookTargetY + c2.Y + 1.5f);
                                float twoShotR = Math.Clamp(MathF.Max(orbR, sep * 0.40f), 28f, 46f);
                                desX = Math.Clamp(midX + MathF.Cos(OrbitPhase[i]) * twoShotR, -clampLim, clampLim);
                                desZ = Math.Clamp(midZ + MathF.Sin(OrbitPhase[i]) * twoShotR, -clampLim, clampLim);
                                lookX = midX;
                                lookY = midY;
                                lookZ = midZ;
                            }
                            else
                            {
                                desX = Math.Clamp(AnchorX[i] + MathF.Cos(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                                desZ = Math.Clamp(AnchorZ[i] + MathF.Sin(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                            }
                        }
                        break;

                    case CameraDroneShotKind.HighEstablishing:
                        orbR = Math.Clamp(OrbitRadius[i] * 1.15f, 40f, 55f);
                        tangentSpeed = 8.0f;
                        targetAgl = MaxOrbitAgl - 2.0f + (i % 3);
                        fovDeg = GetBaseFovForShotKind(CameraDroneShotKind.HighEstablishing);
                        {
                            float angSpeed = tangentSpeed / orbR;
                            OrbitPhase[i] += OrbitDirSign[i] * angSpeed * dt;
                            if (OrbitPhase[i] > MathF.Tau) OrbitPhase[i] -= MathF.Tau;
                            else if (OrbitPhase[i] < 0f) OrbitPhase[i] += MathF.Tau;
                            desX = Math.Clamp(AnchorX[i] + MathF.Cos(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                            desZ = Math.Clamp(AnchorZ[i] + MathF.Sin(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                        }
                        break;

                    case CameraDroneShotKind.LowTracking:
                        orbR = Math.Clamp(OrbitRadius[i] * 0.85f, 24f, 30f);
                        tangentSpeed = 6.5f;
                        targetAgl = MinOrbitAgl + 1.0f;
                        fovDeg = GetBaseFovForShotKind(CameraDroneShotKind.LowTracking);
                        {
                            float angSpeed = tangentSpeed / orbR;
                            OrbitPhase[i] += OrbitDirSign[i] * angSpeed * dt;
                            if (OrbitPhase[i] > MathF.Tau) OrbitPhase[i] -= MathF.Tau;
                            else if (OrbitPhase[i] < 0f) OrbitPhase[i] += MathF.Tau;
                            desX = Math.Clamp(AnchorX[i] + MathF.Cos(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                            desZ = Math.Clamp(AnchorZ[i] + MathF.Sin(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                        }
                        break;

                    case CameraDroneShotKind.SlowHeroOrbit:
                    default:
                        orbR = Math.Clamp(OrbitRadius[i], 28f, 38f);
                        tangentSpeed = 5.5f;
                        targetAgl = MinOrbitAgl + 7.0f + (i % 4) * 1.0f;
                        fovDeg = GetBaseFovForShotKind(CameraDroneShotKind.SlowHeroOrbit);
                        {
                            float angSpeed = tangentSpeed / orbR;
                            OrbitPhase[i] += OrbitDirSign[i] * angSpeed * dt;
                            if (OrbitPhase[i] > MathF.Tau) OrbitPhase[i] -= MathF.Tau;
                            else if (OrbitPhase[i] < 0f) OrbitPhase[i] += MathF.Tau;
                            desX = Math.Clamp(AnchorX[i] + MathF.Cos(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                            desZ = Math.Clamp(AnchorZ[i] + MathF.Sin(OrbitPhase[i]) * orbR, -clampLim, clampLim);
                        }
                        break;
                }
            }

            float toX = desX - PosX[i];
            float toZ = desZ - PosZ[i];
            float toDist = MathF.Sqrt(toX * toX + toZ * toZ);

            // Smooth inertia-damped horizontal velocity: brisk transit to fresh hotspots, calm low-accel orbit on-station
            float maxCruiseSpeed = isTracking ? 44f : 30f;
            float desVx;
            float desVz;
            if (toDist > 24f)
            {
                float spd = MathF.Min(maxCruiseSpeed, tangentSpeed + toDist * 0.85f);
                float inv = 1f / toDist;
                desVx = toX * inv * spd;
                desVz = toZ * inv * spd;
            }
            else
            {
                float tangX = -MathF.Sin(OrbitPhase[i]) * OrbitDirSign[i];
                float tangZ = MathF.Cos(OrbitPhase[i]) * OrbitDirSign[i];
                desVx = tangX * tangentSpeed + toX * 0.95f;
                desVz = tangZ * tangentSpeed + toZ * 0.95f;
            }

            // 3x3 spatial hash neighbor separation (soft, zero-alloc, capped to avoid jitter)
            ComputeNeighborSeparation(i, out float sepX, out float sepZ);
            desVx += sepX;
            desVz += sepZ;

            float desHorizSpd = MathF.Sqrt(desVx * desVx + desVz * desVz);
            if (desHorizSpd > maxCruiseSpeed)
            {
                float s = maxCruiseSpeed / desHorizSpd;
                desVx *= s;
                desVz *= s;
            }

            // Smooth bounded acceleration keeps dead-reckoning drift tiny (<= 8 cm over 200 ms on orbit)
            float transitT = Math.Clamp((toDist - 24f) / 34f, 0f, 1f);
            float accelRate = 2.2f + transitT * 22f;
            float dvx = desVx - VelX[i];
            float dvz = desVz - VelZ[i];
            float dvMag = MathF.Sqrt(dvx * dvx + dvz * dvz);
            float maxDv = accelRate * dt;
            if (dvMag > maxDv && dvMag > 1e-5f)
            {
                float s = maxDv / dvMag;
                dvx *= s;
                dvz *= s;
            }
            VelX[i] += dvx;
            VelZ[i] += dvz;

            float nextX = Math.Clamp(PosX[i] + VelX[i] * dt, -clampLim, clampLim);
            float nextZ = Math.Clamp(PosZ[i] + VelZ[i] * dt, -clampLim, clampLim);

            // Altitude & building-roof clearance: Terrain + active Sion roof at current XZ and 0.45 s lookahead
            float surfNow = SampleNowClearanceY(i, state, nextX, nextZ, colVer);
            float aheadX = Math.Clamp(nextX + VelX[i] * 0.45f, -clampLim, clampLim);
            float aheadZ = Math.Clamp(nextZ + VelZ[i] * 0.45f, -clampLim, clampLim);
            float surfAhead = SampleAheadClearanceY(i, state, aheadX, aheadZ, colVer, structVer);
            float floorY = MathF.Max(surfNow, surfAhead);
            if (isTracking && surfAnchor > floorY)
            {
                // Stay cleanly above the roof of the building sheltering a tracked contender
                floorY = MathF.Min(surfAnchor, surfNow + 20f);
            }

            float desiredY = floorY + targetAgl;
            float yErr = desiredY - PosY[i];
            float desVy = Math.Clamp(yErr * 1.6f, -8f, 12f);
            float dvy = Math.Clamp(desVy - VelY[i], -3.0f * dt, 4.5f * dt);
            VelY[i] += dvy;
            float nextY = PosY[i] + VelY[i] * dt;

            float hardFloor = surfNow + MinOrbitAgl;
            if (nextY < hardFloor)
            {
                nextY = hardFloor;
                if (VelY[i] < 0f) VelY[i] = 0f;
            }

            PosX[i] = nextX;
            PosY[i] = nextY;
            PosZ[i] = nextZ;

            // Gimbal orientation & SoA camera pose fields
            float targetYaw;
            float targetPitch;
            if (isTracking)
            {
                float lx = lookX - nextX;
                float ly = lookY - nextY;
                float lz = lookZ - nextZ;
                float lh = MathF.Sqrt(lx * lx + lz * lz);
                targetYaw = MathF.Atan2(lx, lz);
                targetPitch = Math.Clamp(MathF.Atan2(ly, MathF.Max(4f, lh)), -1.25f, -0.15f);
            }
            else
            {
                float vh = MathF.Sqrt(VelX[i] * VelX[i] + VelZ[i] * VelZ[i]);
                targetYaw = vh > 1f ? MathF.Atan2(VelX[i], VelZ[i]) : Yaw[i];
                targetPitch = -0.38f;
                float fwdX = MathF.Sin(targetYaw);
                float fwdZ = MathF.Cos(targetYaw);
                lookX = nextX + fwdX * 26f;
                lookY = MathF.Max(surfNow, nextY - 11f);
                lookZ = nextZ + fwdZ * 26f;
            }

            float yawDiff = MatchRules.NormalizeAngle(targetYaw - Yaw[i]);
            Yaw[i] = MatchRules.NormalizeAngle(Yaw[i] + yawDiff * Math.Clamp(6f * dt, 0f, 1f));
            Pitch[i] += (targetPitch - Pitch[i]) * Math.Clamp(6f * dt, 0f, 1f);
            SpotlightOn[i] = 1;

            LookTargetX[i] = lookX;
            LookTargetY[i] = lookY;
            LookTargetZ[i] = lookZ;
            FovDeg[i] = fovDeg;

            if (!isTracking)
            {
                ShotScore[i] = 0.15f;
            }
            else
            {
                int losMask = Count > 120 ? 31 : 15;
                if (hasLineOfSight is not null && toDist <= 65f && (_shotLosCache[i] == 0 || ((_tickCounter + i) & losMask) == 0))
                {
                    bool clear = hasLineOfSight(nextX, nextY, nextZ, lookX, lookY, lookZ);
                    _shotLosCache[i] = clear ? (byte)1 : (byte)2;
                }

                float baseScore = (CameraDroneIntensity)Intensity[i] switch
                {
                    CameraDroneIntensity.Promising => 0.78f,
                    CameraDroneIntensity.SwatAlert => 0.72f,
                    CameraDroneIntensity.Skirmish => 0.62f,
                    _ => 0.42f
                };
                float kindBonus = shotKind switch
                {
                    CameraDroneShotKind.CrossfireTwoShot => 0.14f,
                    CameraDroneShotKind.OverShoulder => 0.12f,
                    CameraDroneShotKind.SlowHeroOrbit => 0.10f,
                    CameraDroneShotKind.LowTracking => 0.08f,
                    _ => 0.04f
                };
                float distPenalty = Math.Clamp(toDist / 120f, 0f, 0.25f);
                float rawScore = Math.Clamp(baseScore + kindBonus - distPenalty, 0.05f, 1.0f);
                if (hasLineOfSight is not null && _shotLosCache[i] == 2)
                {
                    rawScore *= 0.20f;
                }
                ShotScore[i] = rawScore;
            }
        }

        private void ComputeNeighborSeparation(int i, out float sepX, out float sepZ)
        {
            sepX = 0f;
            sepZ = 0f;
            float px = PosX[i];
            float pz = PosZ[i];
            int cx = WorldToCell(px);
            int cz = WorldToCell(pz);
            int minCx = Math.Max(0, cx - 1);
            int maxCx = Math.Min(GridSize - 1, cx + 1);
            int minCz = Math.Max(0, cz - 1);
            int maxCz = Math.Min(GridSize - 1, cz + 1);

            const float desiredSep = 11.5f;
            const float desiredSepSq = desiredSep * desiredSep;

            for (int gz = minCz; gz <= maxCz; gz++)
            {
                int row = gz * GridSize;
                for (int gx = minCx; gx <= maxCx; gx++)
                {
                    short n = _cellHead[row + gx];
                    while (n >= 0)
                    {
                        if (n != i && Lifecycle[n] != (byte)CameraDroneLifecycle.DestroyedPause)
                        {
                            float dx = px - PosX[n];
                            float dz = pz - PosZ[n];
                            float d2 = dx * dx + dz * dz;
                            if (d2 < desiredSepSq && d2 > 1e-4f)
                            {
                                float d = MathF.Sqrt(d2);
                                float push = (desiredSep - d) * 0.9f / d;
                                sepX += dx * push;
                                sepZ += dz * push;
                            }
                        }
                        n = _cellNext[n];
                    }
                }
            }

            float magSq = sepX * sepX + sepZ * sepZ;
            const float maxSep = 10f;
            if (magSq > maxSep * maxSep)
            {
                float s = maxSep / MathF.Sqrt(magSq);
                sepX *= s;
                sepZ *= s;
            }
        }

        private void ReassignTargets(MatchState state, float mapHalfExtent)
        {
            int hotspotCount = 0;
            var contenders = state.Contenders;
            int cCount = contenders.Count;
            const float preFightSq = PreFightProximityMeters * PreFightProximityMeters;

            // 1. Score all active contenders directly from TRUE server MatchState (ignoring building/terrain LOS!)
            for (int c = 0; c < cCount && hotspotCount < MaxHotspots; c++)
            {
                var contender = contenders[c];
                if (!contender.IsGroundedActive)
                {
                    continue;
                }

                bool preFightNear = false;
                short nearestEnemyIdx = -1;
                float nearestEnemyDistSq = preFightSq;
                for (int o = 0; o < cCount; o++)
                {
                    if (o == c) continue;
                    var other = contenders[o];
                    if (!other.IsGroundedActive || state.AreAllies(contender.Id, other.Id)) continue;
                    float dx = other.X - contender.X;
                    float dz = other.Z - contender.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < nearestEnemyDistSq)
                    {
                        preFightNear = true;
                        nearestEnemyDistSq = d2;
                        nearestEnemyIdx = (short)other.Id;
                    }
                }

                float weight = 8f
                    + contender.Kills * 18f
                    + MathF.Min(contender.DamageDealt / 120f, 30f)
                    + contender.BroadcastAttention
                    + (contender.MaxThermalRatio >= 0.72f ? 14f : 0f)
                    + (preFightNear ? 22f : 0f);

                CameraDroneIntensity intensity;
                if (contender.BroadcastAttention >= 20f)
                {
                    intensity = CameraDroneIntensity.SwatAlert;
                }
                else if (weight >= 42f || preFightNear)
                {
                    intensity = CameraDroneIntensity.Promising;
                }
                else if (weight >= 22f)
                {
                    intensity = CameraDroneIntensity.Skirmish;
                }
                else
                {
                    intensity = CameraDroneIntensity.Ambient;
                }

                _hotspots[hotspotCount++] = new Hotspot
                {
                    X = contender.X,
                    Z = contender.Z,
                    Weight = weight,
                    Kind = CameraDroneTargetKind.Contender,
                    TargetIndex = (short)contender.Id,
                    NearestEnemyIndex = nearestEnemyIdx,
                    Intensity = intensity
                };
            }

            // 2. Active gunfire pings (< 10 s age)
            int gfCount = state.CopyRecentGunfireWithin(0f, 0f, mapHalfExtent * 2.5f, 10f, _gunfireScratch);
            for (int g = 0; g < gfCount; g++)
            {
                var ping = _gunfireScratch[g];
                float w = 35f * MathF.Exp(-ping.AgeSeconds / 5f);
                if (w < 4f) continue;

                // Merge gunfire pings within 32 m of an existing hotspot so clusters reinforce rather than fragment
                bool merged = false;
                for (int h = 0; h < hotspotCount; h++)
                {
                    float dx = _hotspots[h].X - ping.X;
                    float dz = _hotspots[h].Z - ping.Z;
                    if (dx * dx + dz * dz <= 32f * 32f)
                    {
                        _hotspots[h].Weight = MathF.Min(160f, _hotspots[h].Weight + w * 0.65f);
                        if (_hotspots[h].Intensity < CameraDroneIntensity.Skirmish)
                        {
                            _hotspots[h].Intensity = CameraDroneIntensity.Skirmish;
                        }
                        merged = true;
                        break;
                    }
                }

                if (!merged && hotspotCount < MaxHotspots)
                {
                    _hotspots[hotspotCount++] = new Hotspot
                    {
                        X = ping.X,
                        Z = ping.Z,
                        Weight = w,
                        Kind = CameraDroneTargetKind.Gunfire,
                        TargetIndex = -1,
                        NearestEnemyIndex = -1,
                        Intensity = CameraDroneIntensity.Skirmish
                    };
                }
            }

            // 3. Active Contested / Contender Orbital Pods
            var pods = state.OrbitalDrop.ActivePods;
            for (int p = 0; p < pods.Count && hotspotCount < MaxHotspots; p++)
            {
                var pod = pods[p];
                if (!pod.IsContested && pod.PodKind != OrbitalPodKind.Contender)
                {
                    continue;
                }
                _hotspots[hotspotCount++] = new Hotspot
                {
                    X = pod.TargetX,
                    Z = pod.TargetZ,
                    Weight = pod.IsContested ? 36f : 28f,
                    Kind = CameraDroneTargetKind.DropZone,
                    TargetIndex = (short)Math.Clamp(pod.PodId, 0, short.MaxValue),
                    NearestEnemyIndex = -1,
                    Intensity = pod.IsContested ? CameraDroneIntensity.Promising : CameraDroneIntensity.Skirmish
                };
            }

            // Count eligible assignable drones (leave Reentry, DestroyedPause, and active SwatSector drones alone)
            int assignableCount = 0;
            for (int i = 0; i < Count; i++)
            {
                var lc = (CameraDroneLifecycle)Lifecycle[i];
                bool lockedSwat = (CameraDroneTargetKind)TargetKind[i] == CameraDroneTargetKind.SwatSector && SectorPullAlert[i] > 0f;
                if ((lc == CameraDroneLifecycle.Patrol || lc == CameraDroneLifecycle.Tracking) && !lockedSwat)
                {
                    _droneAssignedFlag[i] = 0;
                    assignableCount++;
                }
                else
                {
                    _droneAssignedFlag[i] = 2; // locked
                }
            }

            if (hotspotCount == 0 || assignableCount == 0)
            {
                for (int i = 0; i < Count; i++)
                {
                    if (_droneAssignedFlag[i] == 0)
                    {
                        Lifecycle[i] = (byte)CameraDroneLifecycle.Patrol;
                        Intensity[i] = (byte)CameraDroneIntensity.Ambient;
                        TargetKind[i] = (byte)CameraDroneTargetKind.PatrolRing;
                        TargetIndex[i] = -1;
                        ShotKind[i] = (byte)CameraDroneShotKind.HighEstablishing;
                        FovDeg[i] = GetBaseFovForShotKind(CameraDroneShotKind.HighEstablishing);
                        _pairTargetIndex[i] = -1;
                        _shotLosCache[i] = 0;
                    }
                }
                return;
            }

            // Compute proportional tracking quotas (~70% of assignable drones track hotspots; ~30% patrol)
            int trackingBudget = (int)MathF.Round(assignableCount * 0.70f);
            float totalWeight = 0f;
            for (int h = 0; h < hotspotCount; h++)
            {
                totalWeight += _hotspots[h].Weight;
                _hotspotQuotas[h] = 0;
                _hotspotAssigned[h] = 0;
            }

            int allocated = 0;
            int maxPerHotspot = Math.Max(28, trackingBudget / Math.Max(1, hotspotCount) + 6);
            if (totalWeight > 1e-3f)
            {
                for (int h = 0; h < hotspotCount; h++)
                {
                    int q = (int)MathF.Round(trackingBudget * (_hotspots[h].Weight / totalWeight));
                    q = Math.Clamp(q, 1, maxPerHotspot);
                    _hotspotQuotas[h] = q;
                    allocated += q;
                }
            }

            // Trim or top-up quotas to match trackingBudget cleanly
            while (allocated > trackingBudget)
            {
                int worstH = -1;
                float worstW = float.PositiveInfinity;
                for (int h = 0; h < hotspotCount; h++)
                {
                    if (_hotspotQuotas[h] > 0 && _hotspots[h].Weight < worstW)
                    {
                        worstW = _hotspots[h].Weight;
                        worstH = h;
                    }
                }
                if (worstH < 0) break;
                _hotspotQuotas[worstH]--;
                allocated--;
            }

            // Pass A: Retain drones already tracking the same hotspot to prevent jittery swaps
            for (int i = 0; i < Count; i++)
            {
                if (_droneAssignedFlag[i] != 0) continue;
                var curKind = (CameraDroneTargetKind)TargetKind[i];
                short curIdx = TargetIndex[i];
                for (int h = 0; h < hotspotCount; h++)
                {
                    if (_hotspotAssigned[h] >= _hotspotQuotas[h]) continue;
                    ref readonly var hs = ref _hotspots[h];
                    bool match = curKind == hs.Kind &&
                        ((hs.TargetIndex >= 0 && curIdx == hs.TargetIndex) ||
                         (hs.TargetIndex < 0 &&
                          (AnchorX[i] - hs.X) * (AnchorX[i] - hs.X) + (AnchorZ[i] - hs.Z) * (AnchorZ[i] - hs.Z) <= 50f * 50f));
                    if (match)
                    {
                        AssignDroneToHotspot(i, in hs, _hotspotAssigned[h]);
                        _droneAssignedFlag[i] = 1;
                        _hotspotAssigned[h]++;
                        break;
                    }
                }
            }

            // Pass B: Fill remaining hotspot quotas with nearest available drones (sorted highest-weight hotspot first)
            for (int pass = 0; pass < hotspotCount; pass++)
            {
                int bestH = -1;
                float bestW = -1f;
                for (int h = 0; h < hotspotCount; h++)
                {
                    if (_hotspotAssigned[h] < _hotspotQuotas[h] && _hotspots[h].Weight > bestW)
                    {
                        bestW = _hotspots[h].Weight;
                        bestH = h;
                    }
                }
                if (bestH < 0) break;

                ref readonly var hs = ref _hotspots[bestH];
                int needed = _hotspotQuotas[bestH] - _hotspotAssigned[bestH];
                for (int k = 0; k < needed; k++)
                {
                    int nearestIdx = -1;
                    float nearestDistSq = float.PositiveInfinity;
                    for (int i = 0; i < Count; i++)
                    {
                        if (_droneAssignedFlag[i] != 0) continue;
                        float dx = PosX[i] - hs.X;
                        float dz = PosZ[i] - hs.Z;
                        float d2 = dx * dx + dz * dz;
                        if (d2 < nearestDistSq)
                        {
                            nearestDistSq = d2;
                            nearestIdx = i;
                        }
                    }
                    if (nearestIdx < 0) break;
                    AssignDroneToHotspot(nearestIdx, in hs, _hotspotAssigned[bestH]);
                    _droneAssignedFlag[nearestIdx] = 1;
                    _hotspotAssigned[bestH]++;
                }
            }

            // Pass C: Remaining ~30% drones cruise on PatrolRing
            float patrolR = MathF.Min(state.Spectators.SafeRadius * 0.78f, MathF.Max(140f, mapHalfExtent - 60f));
            float patrolCenterX = state.Spectators.SafeCenterX;
            float patrolCenterZ = state.Spectators.SafeCenterZ;
            for (int i = 0; i < Count; i++)
            {
                if (_droneAssignedFlag[i] != 0) continue;
                Lifecycle[i] = (byte)CameraDroneLifecycle.Patrol;
                Intensity[i] = (byte)CameraDroneIntensity.Ambient;
                ShotKind[i] = (byte)CameraDroneShotKind.HighEstablishing;
                FovDeg[i] = GetBaseFovForShotKind(CameraDroneShotKind.HighEstablishing);
                _pairTargetIndex[i] = -1;
                _shotLosCache[i] = 0;
                if ((CameraDroneTargetKind)TargetKind[i] != CameraDroneTargetKind.PatrolRing)
                {
                    TargetKind[i] = (byte)CameraDroneTargetKind.PatrolRing;
                    TargetIndex[i] = -1;
                    float ang = (i * 2.39996323f) % MathF.Tau;
                    float rad = patrolR * (0.35f + 0.55f * ((i * 37 % 100) * 0.01f));
                    AnchorX[i] = patrolCenterX + MathF.Cos(ang) * rad;
                    AnchorZ[i] = patrolCenterZ + MathF.Sin(ang) * rad;
                }
            }
        }

        private void AssignDroneToHotspot(int i, in Hotspot hs, int slotRank)
        {
            bool targetChanged = TargetKind[i] != (byte)hs.Kind || TargetIndex[i] != hs.TargetIndex;
            Lifecycle[i] = (byte)CameraDroneLifecycle.Tracking;
            Intensity[i] = (byte)hs.Intensity;
            TargetKind[i] = (byte)hs.Kind;
            TargetIndex[i] = hs.TargetIndex;
            AnchorX[i] = hs.X;
            AnchorZ[i] = hs.Z;
            _pairTargetIndex[i] = hs.NearestEnemyIndex;
            if (!targetChanged)
            {
                return;
            }
            _shotLosCache[i] = 0;

            CameraDroneShotKind shotKind;
            if (hs.Kind == CameraDroneTargetKind.DropZone || hs.Kind == CameraDroneTargetKind.Gunfire)
            {
                shotKind = (slotRank % 3) switch
                {
                    0 => CameraDroneShotKind.HighEstablishing,
                    1 => CameraDroneShotKind.SlowHeroOrbit,
                    _ => CameraDroneShotKind.LowTracking
                };
            }
            else if (hs.NearestEnemyIndex >= 0)
            {
                shotKind = (slotRank % 5) switch
                {
                    0 => CameraDroneShotKind.CrossfireTwoShot,
                    1 => CameraDroneShotKind.OverShoulder,
                    2 => CameraDroneShotKind.SlowHeroOrbit,
                    3 => CameraDroneShotKind.LowTracking,
                    _ => CameraDroneShotKind.HighEstablishing
                };
            }
            else
            {
                shotKind = (slotRank % 4) switch
                {
                    0 => CameraDroneShotKind.SlowHeroOrbit,
                    1 => CameraDroneShotKind.OverShoulder,
                    2 => CameraDroneShotKind.LowTracking,
                    _ => CameraDroneShotKind.HighEstablishing
                };
            }

            ShotKind[i] = (byte)shotKind;
            FovDeg[i] = GetBaseFovForShotKind(shotKind);
        }

        private float SampleNowClearanceY(int i, MatchState state, float x, float z, int colVer)
        {
            float y = state.Terrain.SampleHeight(x, z);
            var city = state.SionCity;
            if (city is null)
            {
                return y;
            }

            byte cacheState = _roofClearSafe[i];
            if (cacheState == 1 && _roofClearColVer[i] == colVer)
            {
                float dx = x - _roofClearX[i];
                float dz = z - _roofClearZ[i];
                if (dx * dx + dz * dz < 4.0f)
                {
                    return y;
                }
            }
            else if (cacheState == 2)
            {
                if (city.TryGetActiveRoofAt(x, z, 2.0f, out _, out float roofY))
                {
                    return roofY > y ? roofY : y;
                }
                _roofClearSafe[i] = 3;
                return y;
            }
            else if (cacheState >= 3)
            {
                if (city.TryGetActiveRoofAt(x, z, 2.0f, out _, out float roofY))
                {
                    _roofClearSafe[i] = 2;
                    return roofY > y ? roofY : y;
                }
                // After 4 ticks of 2m misses, fall through next tick to 4m check to try establishing a safe bubble
                _roofClearSafe[i] = cacheState >= 6 ? (byte)0 : (byte)(cacheState + 1);
                return y;
            }

            if (!city.TryGetActiveRoofAt(x, z, 4.0f, out _, out float roofY4m))
            {
                _roofClearX[i] = x;
                _roofClearZ[i] = z;
                _roofClearSafe[i] = 1;
                _roofClearColVer[i] = colVer;
                return y;
            }

            if (roofY4m <= y)
            {
                _roofClearSafe[i] = 0;
                return y;
            }

            if (city.TryGetActiveRoofAt(x, z, 2.0f, out _, out float exactRoofY))
            {
                _roofClearSafe[i] = 2;
                return exactRoofY > y ? exactRoofY : y;
            }

            _roofClearSafe[i] = 3;
            return y;
        }

        private float SampleAheadClearanceY(int i, MatchState state, float x, float z, int colVer, int structVer)
        {
            if (_aheadCacheColVer[i] == colVer && _aheadCacheStructVer[i] == structVer && ((_tickCounter + i) & 3) != 0)
            {
                float dx = x - _aheadCacheX[i];
                float dz = z - _aheadCacheZ[i];
                if (dx * dx + dz * dz < 9.0f)
                {
                    return _aheadCacheVal[i];
                }
            }
            float val = SampleClearanceSurfaceY(state, x, z);
            _aheadCacheX[i] = x;
            _aheadCacheZ[i] = z;
            _aheadCacheVal[i] = val;
            _aheadCacheColVer[i] = colVer;
            _aheadCacheStructVer[i] = structVer;
            return val;
        }

        private float SampleAnchorClearanceY(int i, MatchState state, float x, float z, int colVer, int structVer)
        {
            if (_anchorCacheColVer[i] == colVer && _anchorCacheStructVer[i] == structVer)
            {
                float dx = x - _anchorCacheX[i];
                float dz = z - _anchorCacheZ[i];
                if (dx * dx + dz * dz < 4.0f)
                {
                    return _anchorCacheVal[i];
                }
            }
            float val = SampleClearanceSurfaceY(state, x, z);
            _anchorCacheX[i] = x;
            _anchorCacheZ[i] = z;
            _anchorCacheVal[i] = val;
            _anchorCacheColVer[i] = colVer;
            _anchorCacheStructVer[i] = structVer;
            return val;
        }

        public static float SampleClearanceSurfaceY(MatchState state, float x, float z)
        {
            float y = state.Terrain.SampleHeight(x, z);
            if (state.SionCity is { } city && city.TryGetActiveRoofAt(x, z, 2.0f, out _, out float roofY))
            {
                if (roofY > y)
                {
                    y = roofY;
                }
            }
            return y;
        }

        public void RebuildSpatialHash()
        {
            Array.Fill(_cellHead, (short)-1);
            for (int i = 0; i < Count; i++)
            {
                if (Lifecycle[i] == (byte)CameraDroneLifecycle.DestroyedPause)
                {
                    _cellNext[i] = -1;
                    continue;
                }
                int cell = WorldToCell(PosZ[i]) * GridSize + WorldToCell(PosX[i]);
                _cellNext[i] = _cellHead[cell];
                _cellHead[cell] = (short)i;
            }
        }

        private static int WorldToCell(float coord)
        {
            int c = (int)MathF.Floor((coord - GridOrigin) * InvCellSize);
            return Math.Clamp(c, 0, GridSize - 1);
        }

        public bool TryRaycastClosest(
            Vector3 origin,
            Vector3 dir,
            float maxDist,
            out ushort droneId,
            out float hitDist,
            out Vector3 hitPoint,
            out Vector3 hitNormal)
        {
            droneId = 0;
            hitDist = maxDist;
            hitPoint = default;
            hitNormal = Vector3.UnitY;

            if (Count == 0 || maxDist <= 1e-4f)
            {
                return false;
            }

            float dirLenSq = dir.LengthSquared();
            if (dirLenSq < 1e-8f)
            {
                return false;
            }
            if (MathF.Abs(dirLenSq - 1f) > 1e-3f)
            {
                dir /= MathF.Sqrt(dirLenSq);
            }

            float bestT = maxDist;
            int bestIdx = -1;

            float endX = origin.X + dir.X * maxDist;
            float endZ = origin.Z + dir.Z * maxDist;
            int startCx = WorldToCell(origin.X);
            int startCz = WorldToCell(origin.Z);
            int endCx = WorldToCell(endX);
            int endCz = WorldToCell(endZ);

            // Walk 2D DDA cells along XZ projection, expanding +-1 cell orthogonally on short/steep rays or cell crossings
            // so drones sitting within HitRadius of a 48m cell boundary can never be missed.
            float dx = dir.X;
            float dz = dir.Z;
            float horizLenSq = dx * dx + dz * dz;

            if (horizLenSq < 1e-5f || (Math.Abs(endCx - startCx) <= 1 && Math.Abs(endCz - startCz) <= 1))
            {
                int minCx = Math.Max(0, Math.Min(startCx, endCx) - 1);
                int maxCx = Math.Min(GridSize - 1, Math.Max(startCx, endCx) + 1);
                int minCz = Math.Max(0, Math.Min(startCz, endCz) - 1);
                int maxCz = Math.Min(GridSize - 1, Math.Max(startCz, endCz) + 1);
                for (int gz = minCz; gz <= maxCz; gz++)
                {
                    int row = gz * GridSize;
                    for (int gx = minCx; gx <= maxCx; gx++)
                    {
                        TestCellRay(row + gx, origin, dir, ref bestT, ref bestIdx);
                    }
                }
            }
            else
            {
                int cx = startCx;
                int cz = startCz;
                int stepX = dx > 0f ? 1 : (dx < 0f ? -1 : 0);
                int stepZ = dz > 0f ? 1 : (dz < 0f ? -1 : 0);

                float nextBoundaryX = GridOrigin + (stepX > 0 ? (cx + 1) : cx) * CellSize;
                float nextBoundaryZ = GridOrigin + (stepZ > 0 ? (cz + 1) : cz) * CellSize;
                float tMaxX = stepX != 0 ? (nextBoundaryX - origin.X) / dx : float.PositiveInfinity;
                float tMaxZ = stepZ != 0 ? (nextBoundaryZ - origin.Z) / dz : float.PositiveInfinity;
                float tDeltaX = stepX != 0 ? MathF.Abs(CellSize / dx) : float.PositiveInfinity;
                float tDeltaZ = stepZ != 0 ? MathF.Abs(CellSize / dz) : float.PositiveInfinity;

                int maxSteps = GridSize * 2 + 4;
                for (int step = 0; step < maxSteps; step++)
                {
                    // Check cell and immediate +/-1 cross neighbors only when ray passes close to cell edges
                    TestCellWithBorderMargin(cx, cz, origin, dir, ref bestT, ref bestIdx);

                    if (cx == endCx && cz == endCz)
                    {
                        break;
                    }

                    float tNext = MathF.Min(tMaxX, tMaxZ);
                    if (tNext > bestT + HitRadius)
                    {
                        break;
                    }

                    if (tMaxX < tMaxZ)
                    {
                        cx += stepX;
                        tMaxX += tDeltaX;
                        if ((uint)cx >= GridSize) break;
                    }
                    else
                    {
                        cz += stepZ;
                        tMaxZ += tDeltaZ;
                        if ((uint)cz >= GridSize) break;
                    }
                }
            }

            if (bestIdx < 0)
            {
                return false;
            }

            droneId = (ushort)bestIdx;
            hitDist = bestT;
            hitPoint = origin + dir * bestT;
            Vector3 center = new(PosX[bestIdx], PosY[bestIdx], PosZ[bestIdx]);
            Vector3 n = hitPoint - center;
            hitNormal = n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : -dir;
            return true;
        }

        private void TestCellWithBorderMargin(int cx, int cz, Vector3 origin, Vector3 dir, ref float bestT, ref int bestIdx)
        {
            int minX = Math.Max(0, cx - 1);
            int maxX = Math.Min(GridSize - 1, cx + 1);
            int minZ = Math.Max(0, cz - 1);
            int maxZ = Math.Min(GridSize - 1, cz + 1);

            // Fast center cell always tested; adjacent cells are empty 95%+ of the time (_cellHead == -1)
            for (int gz = minZ; gz <= maxZ; gz++)
            {
                int row = gz * GridSize;
                for (int gx = minX; gx <= maxX; gx++)
                {
                    int cell = row + gx;
                    if (_cellHead[cell] >= 0)
                    {
                        TestCellRay(cell, origin, dir, ref bestT, ref bestIdx);
                    }
                }
            }
        }

        private void TestCellRay(int cell, Vector3 origin, Vector3 dir, ref float bestT, ref int bestIdx)
        {
            const float rSq = HitRadius * HitRadius;
            short idx = _cellHead[cell];
            while (idx >= 0)
            {
                if (Lifecycle[idx] != (byte)CameraDroneLifecycle.DestroyedPause)
                {
                    float ocX = PosX[idx] - origin.X;
                    float ocY = PosY[idx] - origin.Y;
                    float ocZ = PosZ[idx] - origin.Z;
                    float proj = ocX * dir.X + ocY * dir.Y + ocZ * dir.Z;
                    if (proj >= -HitRadius && proj < bestT + HitRadius)
                    {
                        float dSq = (ocX * ocX + ocY * ocY + ocZ * ocZ) - proj * proj;
                        if (dSq <= rSq)
                        {
                            float halfChord = MathF.Sqrt(MathF.Max(0f, rSq - dSq));
                            float tHit = proj - halfChord;
                            if (tHit < 0f) tHit = 0f;
                            if (tHit < bestT)
                            {
                                bestT = tHit;
                                bestIdx = idx;
                            }
                        }
                    }
                }
                idx = _cellNext[idx];
            }
        }

        public bool ApplyDamage(
            ushort droneId,
            float damage,
            Vector3 impulseDir,
            int killerContenderId,
            float reentryTargetX,
            float reentryTargetZ,
            CameraDroneKillKind killKind,
            List<DroneDestroyedNotice> destroyedOut)
        {
            if (droneId >= Count || damage <= 0f)
            {
                return false;
            }
            if (Lifecycle[droneId] == (byte)CameraDroneLifecycle.DestroyedPause)
            {
                return false;
            }

            Hp[droneId] -= damage;
            if (Hp[droneId] > 0f)
            {
                return false;
            }

            float dx = PosX[droneId];
            float dy = PosY[droneId];
            float dz = PosZ[droneId];

            Hp[droneId] = 0f;
            Lifecycle[droneId] = (byte)CameraDroneLifecycle.DestroyedPause;
            Intensity[droneId] = (byte)CameraDroneIntensity.SwatAlert;
            TargetKind[droneId] = (byte)CameraDroneTargetKind.SwatSector;
            TargetIndex[droneId] = -1;
            AnchorX[droneId] = reentryTargetX;
            AnchorZ[droneId] = reentryTargetZ;
            StateTimer[droneId] = DestroyedPauseSeconds;
            SectorPullAlert[droneId] = 16f;
            SpotlightOn[droneId] = 0;

            Vector3 imp = impulseDir.LengthSquared() > 1e-4f
                ? Vector3.Normalize(impulseDir) * 14f
                : new Vector3(0f, 6f, 0f);

            destroyedOut.Add(new DroneDestroyedNotice(
                DroneId: droneId,
                KillerContenderId: killerContenderId,
                KillKind: killKind,
                X: dx,
                Y: dy,
                Z: dz,
                ImpulseX: imp.X,
                ImpulseY: imp.Y,
                ImpulseZ: imp.Z,
                ReentryTargetX: reentryTargetX,
                ReentryTargetZ: reentryTargetZ));
            return true;
        }

        public int ApplyBlastSplash(
            Vector3 center,
            float radius,
            float splashDamage,
            int killerContenderId,
            float reentryTargetX,
            float reentryTargetZ,
            ulong ignoreStableId,
            List<DroneDestroyedNotice> destroyedOut)
        {
            if (Count == 0 || radius <= 0.1f || splashDamage <= 0f)
            {
                return 0;
            }

            float searchR = radius + HitRadius;
            int minCx = WorldToCell(center.X - searchR);
            int maxCx = WorldToCell(center.X + searchR);
            int minCz = WorldToCell(center.Z - searchR);
            int maxCz = WorldToCell(center.Z + searchR);

            int kills = 0;
            for (int gz = minCz; gz <= maxCz; gz++)
            {
                int row = gz * GridSize;
                for (int gx = minCx; gx <= maxCx; gx++)
                {
                    short idx = _cellHead[row + gx];
                    while (idx >= 0)
                    {
                        if (Lifecycle[idx] != (byte)CameraDroneLifecycle.DestroyedPause &&
                            TargetStableIds.ForCameraDrone(idx) != ignoreStableId)
                        {
                            float dx = PosX[idx] - center.X;
                            float dy = PosY[idx] - center.Y;
                            float dz = PosZ[idx] - center.Z;
                            float rawDist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                            float effDist = MathF.Max(0f, rawDist - HitRadius);
                            if (effDist <= radius)
                            {
                                float atten = 1f - 0.55f * Math.Clamp(effDist / radius, 0f, 1f);
                                Vector3 impDir = rawDist > 1e-4f
                                    ? new Vector3(dx / rawDist, dy / rawDist, dz / rawDist)
                                    : Vector3.UnitY;
                                if (ApplyDamage(
                                        (ushort)idx,
                                        splashDamage * atten,
                                        impDir,
                                        killerContenderId,
                                        reentryTargetX,
                                        reentryTargetZ,
                                        CameraDroneKillKind.Blast,
                                        destroyedOut))
                                {
                                    kills++;
                                }
                            }
                        }
                        idx = _cellNext[idx];
                    }
                }
            }
            return kills;
        }

        public byte GetHealthQuarter(int index)
        {
            if ((uint)index >= (uint)Count) return 0;
            float hp = Hp[index];
            if (hp <= 0f) return 0;
            return (byte)Math.Clamp((int)MathF.Ceiling(hp / MaxHp * 3f), 1, 3);
        }

        public int SampleRenderStates(float alpha, Span<CameraDroneRenderSample> dest)
        {
            float t = Math.Clamp(alpha, 0f, 1f);
            int written = 0;
            int limit = Math.Min(Count, dest.Length);
            for (int i = 0; i < Count && written < limit; i++)
            {
                var lc = (CameraDroneLifecycle)Lifecycle[i];
                if (lc == CameraDroneLifecycle.DestroyedPause)
                {
                    continue;
                }

                float px = PrevPosX[i] + (PosX[i] - PrevPosX[i]) * t;
                float py = PrevPosY[i] + (PosY[i] - PrevPosY[i]) * t;
                float pz = PrevPosZ[i] + (PosZ[i] - PrevPosZ[i]) * t;
                float lx = _prevLookTargetX[i] + (LookTargetX[i] - _prevLookTargetX[i]) * t;
                float ly = _prevLookTargetY[i] + (LookTargetY[i] - _prevLookTargetY[i]) * t;
                float lz = _prevLookTargetZ[i] + (LookTargetZ[i] - _prevLookTargetZ[i]) * t;
                float yaw = MatchRules.NormalizeAngle(PrevYaw[i] + MatchRules.NormalizeAngle(Yaw[i] - PrevYaw[i]) * t);
                float pitch = PrevPitch[i] + (Pitch[i] - PrevPitch[i]) * t;

                dest[written++] = new CameraDroneRenderSample(
                    DroneId: (ushort)i,
                    Pos: new Vector3(px, py, pz),
                    Vel: new Vector3(VelX[i], VelY[i], VelZ[i]),
                    Yaw: yaw,
                    Pitch: pitch,
                    Lifecycle: lc,
                    Intensity: (CameraDroneIntensity)Intensity[i],
                    HealthQuarter: GetHealthQuarter(i),
                    SpotlightOn: SpotlightOn[i] != 0,
                    LookTarget: new Vector3(lx, ly, lz),
                    FovDeg: FovDeg[i],
                    ShotKind: (CameraDroneShotKind)ShotKind[i],
                    ShotScore: ShotScore[i]);
            }
            return written;
        }

        public static bool TrySelectBestKillCamDrone(
            ReadOnlySpan<CameraDroneRenderSample> samples,
            Vector3 targetPos,
            out CameraDroneRenderSample bestSample,
            float maxRangeMeters = 120f,
            Func<Vector3, Vector3, float, float>? rayClearance = null)
        {
            bestSample = default;
            if (samples.IsEmpty || maxRangeMeters <= 4f)
            {
                return false;
            }

            float minDistSq = 4.0f * 4.0f;
            float maxDistSq = maxRangeMeters * maxRangeMeters;
            float bestComposite = float.NegativeInfinity;
            bool found = false;

            for (int i = 0; i < samples.Length; i++)
            {
                ref readonly var s = ref samples[i];
                if (s.Lifecycle == CameraDroneLifecycle.DestroyedPause ||
                    s.Lifecycle == CameraDroneLifecycle.Reentry)
                {
                    continue;
                }

                if (s.ShotScore <= 0.05f)
                {
                    continue;
                }

                Vector3 toDrone = s.Pos - targetPos;
                float distSq = toDrone.LengthSquared();
                if (distSq < minDistSq || distSq > maxDistSq)
                {
                    continue;
                }

                float dist = MathF.Sqrt(distSq);
                if (rayClearance is not null)
                {
                    Vector3 dir = toDrone / dist;
                    float clearDist = rayClearance(targetPos, dir, dist);
                    if (clearDist < dist - 0.75f)
                    {
                        continue;
                    }
                }

                float targetBonus = (s.LookTarget != Vector3.Zero &&
                    Vector3.DistanceSquared(s.LookTarget, targetPos) <= 22f * 22f)
                    ? 0.20f
                    : 0f;
                float composite = s.ShotScore + targetBonus - dist * 0.0015f;
                if (!found || composite > bestComposite)
                {
                    bestComposite = composite;
                    bestSample = s;
                    found = true;
                }
            }

            return found;
        }

        /// <summary>
        /// Test/diagnostic helper to force a drone to a known world position and refresh the spatial hash.
        /// </summary>
        public void SetDronePoseForTest(
            ushort droneId,
            Vector3 pos,
            Vector3 vel,
            CameraDroneLifecycle lifecycle = CameraDroneLifecycle.Tracking,
            CameraDroneIntensity intensity = CameraDroneIntensity.Skirmish)
        {
            if (droneId >= Count) return;
            PosX[droneId] = pos.X;
            PosY[droneId] = pos.Y;
            PosZ[droneId] = pos.Z;
            PrevPosX[droneId] = pos.X;
            PrevPosY[droneId] = pos.Y;
            PrevPosZ[droneId] = pos.Z;
            VelX[droneId] = vel.X;
            VelY[droneId] = vel.Y;
            VelZ[droneId] = vel.Z;
            Lifecycle[droneId] = (byte)lifecycle;
            Intensity[droneId] = (byte)intensity;
            Hp[droneId] = MaxHp;
            SpotlightOn[droneId] = lifecycle == CameraDroneLifecycle.DestroyedPause ? (byte)0 : (byte)1;
            _shotLosCache[droneId] = 0;
            _roofClearSafe[droneId] = 0;
            _aheadCacheColVer[droneId] = -1;
            _anchorCacheColVer[droneId] = -1;
            RebuildSpatialHash();
            _spatialDirty = false;
        }
    }
}
