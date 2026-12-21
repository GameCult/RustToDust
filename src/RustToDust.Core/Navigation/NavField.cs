using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace RustToDust.Core.Navigation
{
    internal sealed class NavMinHeap
    {
        private float[] _keys;
        private int[] _cells;
        private int _count;

        public NavMinHeap(int initialCapacity = 256)
        {
            _keys = new float[initialCapacity];
            _cells = new int[initialCapacity];
        }

        public int Count => _count;

        public void Clear() => _count = 0;

        public void Push(float key, int cell)
        {
            if (_count == _keys.Length)
            {
                int nextCap = _keys.Length * 2;
                Array.Resize(ref _keys, nextCap);
                Array.Resize(ref _cells, nextCap);
            }

            int i = _count++;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                float pKey = _keys[parent];
                int pCell = _cells[parent];
                if (key > pKey || (key == pKey && cell >= pCell))
                {
                    break;
                }
                _keys[i] = pKey;
                _cells[i] = pCell;
                i = parent;
            }
            _keys[i] = key;
            _cells[i] = cell;
        }

        public (float Key, int Cell) Pop()
        {
            float rootKey = _keys[0];
            int rootCell = _cells[0];
            int last = --_count;
            if (last > 0)
            {
                float key = _keys[last];
                int cell = _cells[last];
                int i = 0;
                int half = last >> 1;
                while (i < half)
                {
                    int left = (i << 1) + 1;
                    int right = left + 1;
                    int best = left;
                    float bestKey = _keys[left];
                    int bestCell = _cells[left];
                    if (right < last)
                    {
                        float rKey = _keys[right];
                        int rCell = _cells[right];
                        if (rKey < bestKey || (rKey == bestKey && rCell < bestCell))
                        {
                            best = right;
                            bestKey = rKey;
                            bestCell = rCell;
                        }
                    }

                    if (key < bestKey || (key == bestKey && cell <= bestCell))
                    {
                        break;
                    }

                    _keys[i] = bestKey;
                    _cells[i] = bestCell;
                    i = best;
                }
                _keys[i] = key;
                _cells[i] = cell;
            }
            return (rootKey, rootCell);
        }
    }

    /// <summary>
    /// Per-adapter reusable scratch buffers for thread-safe parallel A* queries.
    /// Never shared across threads.
    /// </summary>
    public sealed class NavAStarScratch
    {
        internal uint[] NodeState = Array.Empty<uint>();
        internal float[] GScore = Array.Empty<float>();
        internal int[] Parent = Array.Empty<int>();
        internal uint Gen = 1;

        internal int[] PenaltyStamp = Array.Empty<int>();
        internal float[] PenaltyCost = Array.Empty<float>();
        internal int PenaltyGen = 1;

        internal readonly NavMinHeap Heap = new(1024);
        internal readonly List<int> ReversePath = new(128);
        internal readonly List<float> ReverseG = new(128);
        internal readonly List<int> DetourCells = new(64);
        internal readonly List<float> DetourCosts = new(64);

        internal void EnsureCapacity(int cellCount)
        {
            if (NodeState.Length < cellCount)
            {
                NodeState = new uint[cellCount];
                GScore = new float[cellCount];
                Parent = new int[cellCount];
                PenaltyStamp = new int[cellCount];
                PenaltyCost = new float[cellCount];
                Gen = 1;
                PenaltyGen = 1;
            }
        }

        internal uint NextGeneration()
        {
            if (Gen >= (uint.MaxValue >> 1) - 2)
            {
                Array.Clear(NodeState);
                Gen = 1;
            }
            return ++Gen;
        }

        internal int NextPenaltyGeneration()
        {
            if (PenaltyGen >= int.MaxValue - 2)
            {
                Array.Clear(PenaltyStamp);
                PenaltyGen = 1;
            }
            return ++PenaltyGen;
        }
    }

    public sealed class NavField
    {
        public const float CellSizeMeters = 8f;
        public const int GroundMobilityCount = 3; // Wheeled=0, Tracked=1, Walker=2
        public const int DefaultAStarExpansionCap = 6000;
        public const int DefaultRebuildPopsPerTick = 5000;

        private const float Sqrt2 = 1.41421356f;
        private const float DiagMeters = CellSizeMeters * Sqrt2;
        private const float HeuristicDiagDelta = Sqrt2 - 1f;

        // 0: E (+1,0), 1: W (-1,0), 2: N (0,+1), 3: S (0,-1),
        // 4: NE (+1,+1), 5: NW (-1,+1), 6: SE (+1,-1), 7: SW (-1,-1)
        private static readonly int[] Dx = { 1, -1, 0, 0, 1, -1, 1, -1 };
        private static readonly int[] Dz = { 0, 0, 1, -1, 1, 1, -1, -1 };
        private static readonly sbyte[] OppositeDir = { 1, 0, 3, 2, 7, 6, 5, 4 };
        private static readonly int[] ForwardDirs = { 0, 2, 4, 5 };

        private readonly MatchState _state;
        private readonly float _halfExtent;
        private float _finalCenterX;
        private float _finalCenterZ;
        private float _finalRadius;

        private byte[] _openMask;
        private byte[][] _edgeMask;
        private byte[] _giantComponentMask;
        private int[][] _componentId;
        private int[] _nextComponentId;
        private int[] _giantComponentId;
        private List<int>[] _componentSizes;
        private readonly List<int>[] _mergeEdgeCellsScratch;
        private readonly int[] _bfsQueue;
        private float[] _cellHeight;

        private byte[]? _backOpenMask;
        private byte[][]? _backEdgeMask;
        private float[]? _backCellHeight;
        private int[][]? _backComponentId;
        private byte[]? _backGiantComponentMask;
        private int[]? _backBfsQueue;
        private Task<AsyncNavRefreshResult?>? _navRefreshTask;
        private CancellationTokenSource? _navRefreshCts;

        private sealed class AsyncNavRefreshResult
        {
            public AsyncOccupancyRefreshPayload? OccupancyPayload;
            public byte[] OpenMask = Array.Empty<byte>();
            public byte[][] EdgeMask = Array.Empty<byte[]>();
            public float[] CellHeight = Array.Empty<float>();
            public int[][]? ComponentId;
            public byte[]? GiantComponentMask;
            public int[]? NextComponentId;
            public int[]? GiantComponentId;
            public List<int>[]? ComponentSizes;
            public int ResampledCells;
            public bool AnyTopologyChanged;
            public bool RanComponentBfs;
        }

        public bool IsAsyncRefreshInFlight => _navRefreshTask is not null && !_navRefreshTask.IsCompleted;

        private float[][] _ringCost;
        private sbyte[][] _ringDir;

        private float[][]? _backRingCost;
        private sbyte[][]? _backRingDir;
        private NavMinHeap? _rebuildHeap;
        private bool _rebuildActive;
        private bool _rebuildQueued;
        private int _rebuildClass;
        private bool _rebuildClassSeeded;

        private int _lastOccupancyVersion;
        private int _lastAppliedDirtySeq;
        private int _lastOccupancyResetEpoch;
        private int _pendingComponentRecomputeMask;
        private readonly bool[] _isCellDirty;
        private readonly List<int> _dirtyCells = new(256);
        private readonly List<int> _openedCellsScratch = new(64);
        private readonly List<int> _closedCellsScratch = new(64);
        private readonly List<int> _openedPatchScratch = new(64);
        private readonly HashSet<int> _openedPatchVisited = new();
        private readonly List<int> _closureNeighborScratch = new(64);
        private readonly HashSet<int> _closureBfsVisited = new();
        private readonly HashSet<int> _closureTargetSet = new();
        private readonly List<int> _closureBfsQueue = new(256);
        private int[] _compParentScratch = Array.Empty<int>();
        private readonly int[] _dirCellOffsets;

        public NavField(MatchState state, bool buildRingField = true)
        {
            ArgumentNullException.ThrowIfNull(state);

            long t0 = Stopwatch.GetTimestamp();

            _state = state;
            _halfExtent = state.Terrain.MapHalfExtent;
            GridRes = (int)MathF.Ceiling((_halfExtent * 2f) / CellSizeMeters);
            CellCount = GridRes * GridRes;

            _openMask = new byte[CellCount];
            _edgeMask = new byte[GroundMobilityCount][];
            _giantComponentMask = new byte[CellCount];
            _componentId = new int[GroundMobilityCount][];
            _nextComponentId = new int[GroundMobilityCount];
            _giantComponentId = new int[GroundMobilityCount];
            _componentSizes = new List<int>[GroundMobilityCount];
            _mergeEdgeCellsScratch = new List<int>[GroundMobilityCount];
            _bfsQueue = new int[CellCount];
            for (int m = 0; m < GroundMobilityCount; m++)
            {
                _edgeMask[m] = new byte[CellCount];
                _componentId[m] = new int[CellCount];
                _componentSizes[m] = new List<int>(64);
                _mergeEdgeCellsScratch[m] = new List<int>(32);
            }
            _cellHeight = new float[CellCount];
            _isCellDirty = new bool[CellCount];
            _dirCellOffsets = new int[]
            {
                1, -1, GridRes, -GridRes,
                GridRes + 1, GridRes - 1, -GridRes + 1, -GridRes - 1
            };

            for (int i = 0; i < CellCount; i++)
            {
                SampleCellOpenAndHeight(state, i);
            }

            PopulateAllOpenEdges(state.Terrain);

            ComputeAllComponents();

            _ringCost = new float[GroundMobilityCount][];
            _ringDir = new sbyte[GroundMobilityCount][];
            for (int m = 0; m < GroundMobilityCount; m++)
            {
                _ringCost[m] = new float[CellCount];
                _ringDir[m] = new sbyte[CellCount];
            }

            _lastOccupancyVersion = state.Occupancy.Version;
            _lastAppliedDirtySeq = state.Occupancy.AppliedDirtySeq;
            _lastOccupancyResetEpoch = state.Occupancy.ResetEpoch;

            Version = 1;

            if (buildRingField)
            {
                _backRingCost = new float[GroundMobilityCount][];
                _backRingDir = new sbyte[GroundMobilityCount][];
                _backOpenMask = new byte[CellCount];
                _backEdgeMask = new byte[GroundMobilityCount][];
                _backCellHeight = new float[CellCount];
                _backComponentId = new int[GroundMobilityCount][];
                _backGiantComponentMask = new byte[CellCount];
                _backBfsQueue = new int[CellCount];
                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    _backRingCost[m] = new float[CellCount];
                    _backRingDir[m] = new sbyte[CellCount];
                    _backEdgeMask[m] = new byte[CellCount];
                    _backComponentId[m] = new int[CellCount];
                }
                _rebuildHeap = new NavMinHeap(2048);
                InitializeRingFieldInternal(state);
            }

            ConstructionMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
        }

        public double ConstructionMs { get; private set; }

        public void InitializeRingField(MatchState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            long t0 = Stopwatch.GetTimestamp();

            // Resample any cells dirtied by persistent scars applied after pristine grid construction
            ResampleDirtyAndTileColChanges(state, out int recomputeMask, out _);
            if (recomputeMask != 0)
            {
                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    if ((recomputeMask & (1 << m)) != 0)
                    {
                        ComputeComponentsForMobility(m);
                    }
                }
            }
            InitializeRingFieldInternal(state);

            ConstructionMs += (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
        }

        private void InitializeRingFieldInternal(MatchState state)
        {
            _finalCenterX = state.Spectators.FinalCenterX;
            _finalCenterZ = state.Spectators.FinalCenterZ;
            _finalRadius = state.Spectators.EndRadius;

            var buildHeap = new NavMinHeap(2048);
            for (int m = 0; m < GroundMobilityCount; m++)
            {
                SeedRingDijkstra(m, _ringCost[m], _ringDir[m], buildHeap);
                StepRingDijkstra(m, _ringCost[m], _ringDir[m], buildHeap, int.MaxValue);
            }
        }

        private void ComputeAllComponents()
        {
            for (int m = 0; m < GroundMobilityCount; m++)
            {
                ComputeComponentsForMobility(m);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void ComputeComponentsForMobility(int m)
        {
            var compIds = _componentId[m];
            Array.Clear(compIds);
            var queue = _bfsQueue;
            var edges = _edgeMask[m];
            var openMask = _openMask;
            var dirOffsets = _dirCellOffsets;
            var sizes = _componentSizes[m];
            sizes.Clear();
            sizes.Add(0);

            byte bit = (byte)(1 << m);
            byte invBit = (byte)~bit;

            int nextCompId = 1;
            int bestCompId = 0;
            int bestSize = 0;

            for (int start = 0; start < CellCount; start++)
            {
                if (openMask[start] == 0 || compIds[start] != 0)
                {
                    continue;
                }

                int compId = nextCompId++;
                int head = 0;
                int tail = 0;
                compIds[start] = compId;
                queue[tail++] = start;

                while (head < tail)
                {
                    int cur = queue[head++];
                    uint edgeBits = edges[cur];
                    while (edgeBits != 0)
                    {
                        int d = BitOperations.TrailingZeroCount(edgeBits);
                        edgeBits &= edgeBits - 1;
                        int nb = cur + dirOffsets[d];
                        if (compIds[nb] != 0)
                        {
                            continue;
                        }
                        if (d >= 4 &&
                            (openMask[cur + Dx[d]] == 0 || openMask[cur + Dz[d] * GridRes] == 0))
                        {
                            continue;
                        }
                        compIds[nb] = compId;
                        queue[tail++] = nb;
                    }
                }

                sizes.Add(tail);
                if (tail > bestSize)
                {
                    bestSize = tail;
                    bestCompId = compId;
                }
            }

            _nextComponentId[m] = nextCompId;
            _giantComponentId[m] = bestCompId;

            if (bestCompId > 0)
            {
                for (int i = 0; i < CellCount; i++)
                {
                    if (compIds[i] == bestCompId)
                    {
                        _giantComponentMask[i] |= bit;
                    }
                    else
                    {
                        _giantComponentMask[i] &= invBit;
                    }
                }
            }
            else
            {
                for (int i = 0; i < CellCount; i++)
                {
                    _giantComponentMask[i] &= invBit;
                }
            }
        }

        public bool IsInGiantComponent(int cellIdx, MobilityKind mobility)
        {
            int m = MobilityToIndex(mobility);
            if (m < 0 || m >= GroundMobilityCount || (uint)cellIdx >= (uint)CellCount)
            {
                return false;
            }
            return (_giantComponentMask[cellIdx] & (1 << m)) != 0;
        }

        public int GetComponentId(int cellIdx, MobilityKind mobility)
        {
            int m = MobilityToIndex(mobility);
            if (m < 0 || (uint)cellIdx >= (uint)CellCount)
            {
                return 0;
            }
            return _componentId[m][cellIdx];
        }

        public bool IntersectsGiantComponent(float centerX, float centerZ, float radiusMeters, MobilityKind mobility)
        {
            int m = MobilityToIndex(mobility);
            if (m < 0 || m >= GroundMobilityCount || !float.IsFinite(centerX) || !float.IsFinite(centerZ) || radiusMeters <= 0f)
            {
                return false;
            }

            byte bit = (byte)(1 << m);
            float rSq = radiusMeters * radiusMeters;
            WorldToCell(centerX - radiusMeters, centerZ - radiusMeters, out int minGx, out int minGz);
            WorldToCell(centerX + radiusMeters, centerZ + radiusMeters, out int maxGx, out int maxGz);

            for (int gz = minGz; gz <= maxGz; gz++)
            {
                float wz = -_halfExtent + (gz + 0.5f) * CellSizeMeters;
                float dz = wz - centerZ;
                int row = gz * GridRes;
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    float wx = -_halfExtent + (gx + 0.5f) * CellSizeMeters;
                    float dx = wx - centerX;
                    if (dx * dx + dz * dz > rSq)
                    {
                        continue;
                    }
                    if ((_giantComponentMask[row + gx] & bit) != 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public float HalfExtent => _halfExtent;
        public int GridRes { get; }
        public int CellCount { get; }
        public int Version { get; private set; }
        public double LastRefreshMs { get; private set; }
        public int LastRefreshResampledCells { get; private set; }
        public int CompletedRingRebuilds { get; private set; }
        public bool IsRingRebuildInProgress => _rebuildActive;

        public static int MobilityToIndex(MobilityKind mobility) => mobility switch
        {
            MobilityKind.Wheeled => 0,
            MobilityKind.Tracked => 1,
            MobilityKind.Walker => 2,
            _ => -1
        };

        private static MobilityKind IndexToMobility(int mobilityIndex) => mobilityIndex switch
        {
            0 => MobilityKind.Wheeled,
            1 => MobilityKind.Tracked,
            2 => MobilityKind.Walker,
            _ => MobilityKind.Wheeled
        };

        public int WorldToCellIndex(float x, float z)
        {
            WorldToCell(x, z, out int gx, out int gz);
            return gz * GridRes + gx;
        }

        public void WorldToCell(float x, float z, out int gx, out int gz)
        {
            if (!float.IsFinite(x)) x = 0f;
            if (!float.IsFinite(z)) z = 0f;
            gx = Math.Clamp((int)MathF.Floor((x + _halfExtent) / CellSizeMeters), 0, GridRes - 1);
            gz = Math.Clamp((int)MathF.Floor((z + _halfExtent) / CellSizeMeters), 0, GridRes - 1);
        }

        public void CellToWorld(int cellIdx, out float x, out float z)
        {
            int gx = cellIdx % GridRes;
            int gz = cellIdx / GridRes;
            x = -_halfExtent + (gx + 0.5f) * CellSizeMeters;
            z = -_halfExtent + (gz + 0.5f) * CellSizeMeters;
        }

        public bool IsCellPassable(int cellIdx, MobilityKind mobility)
        {
            int m = MobilityToIndex(mobility);
            if (m < 0 || (uint)cellIdx >= (uint)CellCount)
            {
                return false;
            }
            return _openMask[cellIdx] != 0;
        }

        public bool IsEdgePassable(int cellIdx, int dir, MobilityKind mobility)
        {
            int m = MobilityToIndex(mobility);
            if (m < 0 || (uint)cellIdx >= (uint)CellCount || (uint)dir >= 8u)
            {
                return false;
            }
            return IsEdgePassableInternal(cellIdx, dir, m);
        }

        private bool IsEdgePassableInternal(int cellIdx, int dir, int m)
        {
            if ((_edgeMask[m][cellIdx] & (1 << dir)) == 0)
            {
                return false;
            }
            if (dir >= 4)
            {
                int cx = cellIdx % GridRes;
                int cz = cellIdx / GridRes;
                if (_openMask[cz * GridRes + cx + Dx[dir]] == 0 ||
                    _openMask[(cz + Dz[dir]) * GridRes + cx] == 0)
                {
                    return false;
                }
            }
            return true;
        }

        private static int OffsetToDir(int dx, int dz) => (dx, dz) switch
        {
            (1, 0) => 0,
            (-1, 0) => 1,
            (0, 1) => 2,
            (0, -1) => 3,
            (1, 1) => 4,
            (-1, 1) => 5,
            (1, -1) => 6,
            (-1, -1) => 7,
            _ => -1
        };

        public bool IsWorldPassable(float x, float z, MobilityKind mobility) =>
            IsCellPassable(WorldToCellIndex(x, z), mobility);

        public float GetRingCost(int cellIdx, MobilityKind mobility)
        {
            int m = MobilityToIndex(mobility);
            if (m < 0 || (uint)cellIdx >= (uint)CellCount)
            {
                return float.PositiveInfinity;
            }
            return _ringCost[m][cellIdx];
        }

        public float GetRingCostAtWorld(float x, float z, MobilityKind mobility) =>
            GetRingCost(WorldToCellIndex(x, z), mobility);

        public void MarkDirty(float worldX, float worldZ, float radiusMeters)
        {
            if (!float.IsFinite(worldX) || !float.IsFinite(worldZ) || !float.IsFinite(radiusMeters))
            {
                return;
            }
            float r = MathF.Max(0f, radiusMeters);
            WorldToCell(worldX - r, worldZ - r, out int minGx, out int minGz);
            WorldToCell(worldX + r, worldZ + r, out int maxGx, out int maxGz);
            float maxDist = r + CellSizeMeters * 0.75f;
            float maxDistSq = maxDist * maxDist;

            for (int gz = minGz; gz <= maxGz; gz++)
            {
                float wz = -_halfExtent + (gz + 0.5f) * CellSizeMeters;
                float dz = wz - worldZ;
                int row = gz * GridRes;
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    float wx = -_halfExtent + (gx + 0.5f) * CellSizeMeters;
                    float dx = wx - worldX;
                    if (dx * dx + dz * dz > maxDistSq)
                    {
                        continue;
                    }
                    int idx = row + gx;
                    if (!_isCellDirty[idx])
                    {
                        _isCellDirty[idx] = true;
                        _dirtyCells.Add(idx);
                    }
                }
            }
        }

        public void MarkAllDirty()
        {
            for (int i = 0; i < CellCount; i++)
            {
                if (!_isCellDirty[i])
                {
                    _isCellDirty[i] = true;
                    _dirtyCells.Add(i);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Refresh(MatchState state, int maxRebuildPopsPerTick = DefaultRebuildPopsPerTick)
        {
            ArgumentNullException.ThrowIfNull(state);
            if (_navRefreshTask is { } inFlight)
            {
                try
                {
                    _navRefreshCts?.Cancel();
                }
                catch
                {
                }
                try
                {
                    if (!inFlight.IsCompleted)
                    {
                        inFlight.Wait();
                    }
                }
                catch
                {
                }
                _navRefreshTask = null;
                _navRefreshCts?.Dispose();
                _navRefreshCts = null;
            }
            long t0 = Stopwatch.GetTimestamp();
            LastRefreshResampledCells = 0;

            int resampled = ResampleDirtyAndTileColChanges(state, out int recomputeMask, out bool anyTopologyChanged);
            _pendingComponentRecomputeMask |= recomputeMask;
            bool ranComponentBfsThisTick = false;
            if (_pendingComponentRecomputeMask != 0)
            {
                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    if ((_pendingComponentRecomputeMask & (1 << m)) != 0)
                    {
                        ComputeComponentsForMobility(m);
                        ranComponentBfsThisTick = true;
                    }
                }
                _pendingComponentRecomputeMask = 0;
            }

            if (resampled > 0)
            {
                LastRefreshResampledCells = resampled;
            }
            if (anyTopologyChanged)
            {
                Version++;
                if (!_rebuildActive)
                {
                    StartRingRebuild();
                }
                else
                {
                    // Do not starve an active rebuild by resetting to class 0; queue a follow-up rebuild once it finishes.
                    _rebuildQueued = true;
                }
            }

            if (_rebuildActive &&
                !ranComponentBfsThisTick &&
                (resampled == 0 || maxRebuildPopsPerTick == int.MaxValue))
            {
                StepRingRebuild(maxRebuildPopsPerTick);
            }

            LastRefreshMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
        }

        /// <summary>
        /// Zero-hitch coalesced single-flight async refresh for live simulation ticks.
        /// When <paramref name="asyncEnabled"/> is false, falls back to deterministic synchronous <see cref="Refresh"/>.
        /// Never blocks on in-flight background work: swaps completed arrays atomically on the next tick when ready.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void StepAsyncRefresh(
            MatchState state,
            bool asyncEnabled,
            int maxRebuildPopsPerTick = DefaultRebuildPopsPerTick)
        {
            ArgumentNullException.ThrowIfNull(state);
            if (!asyncEnabled || !state.Occupancy.IsTiledSion)
            {
                Refresh(state, maxRebuildPopsPerTick);
                return;
            }

            long t0 = Stopwatch.GetTimestamp();
            LastRefreshResampledCells = 0;

            if (_navRefreshTask is { } inFlight)
            {
                if (!inFlight.IsCompleted)
                {
                    LastRefreshMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
                    return;
                }

                _navRefreshTask = null;
                _navRefreshCts?.Dispose();
                _navRefreshCts = null;
                if (inFlight.IsCompletedSuccessfully && inFlight.Result is { } res)
                {
                    bool committed = res.OccupancyPayload is null ||
                                     state.Occupancy.CommitAsyncRefresh(state, res.OccupancyPayload);
                    if (committed)
                    {
                        (_openMask, _backOpenMask) = (res.OpenMask, _openMask);
                        (_edgeMask, _backEdgeMask) = (res.EdgeMask, _edgeMask);
                        (_cellHeight, _backCellHeight) = (res.CellHeight, _cellHeight);
                        if (res.RanComponentBfs &&
                            res.ComponentId is not null &&
                            res.GiantComponentMask is not null &&
                            res.NextComponentId is not null &&
                            res.GiantComponentId is not null &&
                            res.ComponentSizes is not null)
                        {
                            (_componentId, _backComponentId) = (res.ComponentId, _componentId);
                            (_giantComponentMask, _backGiantComponentMask) = (res.GiantComponentMask, _giantComponentMask);
                            _nextComponentId = res.NextComponentId;
                            _giantComponentId = res.GiantComponentId;
                            _componentSizes = res.ComponentSizes;
                            _pendingComponentRecomputeMask = 0;
                        }

                        _lastOccupancyVersion = state.Occupancy.Version;
                        _lastAppliedDirtySeq = state.Occupancy.AppliedDirtySeq;
                        _lastOccupancyResetEpoch = state.Occupancy.ResetEpoch;

                        if (res.ResampledCells > 0)
                        {
                            LastRefreshResampledCells = res.ResampledCells;
                        }

                        if (res.AnyTopologyChanged)
                        {
                            Version++;
                            if (!_rebuildActive)
                            {
                                StartRingRebuild();
                            }
                            else
                            {
                                _rebuildQueued = true;
                            }
                        }

                        if (_rebuildActive &&
                            !res.RanComponentBfs &&
                            (res.ResampledCells == 0 || maxRebuildPopsPerTick == int.MaxValue))
                        {
                            StepRingRebuild(maxRebuildPopsPerTick);
                        }
                    }
                }

                LastRefreshMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
                return;
            }

            bool occHasPending = state.Occupancy.HasPendingDirtyWork(state);
            bool occVersionAdvanced = state.Occupancy.Version != _lastOccupancyVersion;
            if (!occHasPending && !occVersionAdvanced && _dirtyCells.Count == 0 && _pendingComponentRecomputeMask == 0)
            {
                if (_rebuildActive)
                {
                    StepRingRebuild(maxRebuildPopsPerTick);
                }
                LastRefreshMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
                return;
            }

            var terrainSnap = new TerrainTileHeightSnapshot(state.Terrain);
            var occPayload = occHasPending
                ? state.Occupancy.CaptureAsyncRefreshPayload(state, terrainSnap)
                : null;

            bool fullReset = occPayload is { AnyReset: true } ||
                             (occVersionAdvanced && state.Occupancy.ResetEpoch != _lastOccupancyResetEpoch);

            const float pad = GroundTraversal.ObstaclePadMeters + CellSizeMeters;
            if (!fullReset && occVersionAdvanced)
            {
                var rects = state.Occupancy.AppliedDirtyRects;
                int targetSeq = state.Occupancy.AppliedDirtySeq;
                for (int i = _lastAppliedDirtySeq; i < targetSeq; i++)
                {
                    var r = rects[i];
                    MarkRectDirty(r.MinX - pad, r.MinZ - pad, r.MaxX + pad, r.MaxZ + pad);
                    terrainSnap.CaptureTilesForRect(r.MinX - pad - 4f, r.MinZ - pad - 4f, r.MaxX + pad + 4f, r.MaxZ + pad + 4f);
                }
            }

            int[] extraDirtyCells;
            if (_dirtyCells.Count > 0)
            {
                extraDirtyCells = _dirtyCells.ToArray();
                for (int i = 0; i < extraDirtyCells.Length; i++)
                {
                    _isCellDirty[extraDirtyCells[i]] = false;
                }
                _dirtyCells.Clear();
            }
            else
            {
                extraDirtyCells = Array.Empty<int>();
            }

            if (fullReset)
            {
                terrainSnap.CaptureTilesForRect(-_halfExtent, -_halfExtent, _halfExtent, _halfExtent);
            }
            else if (extraDirtyCells.Length > 0)
            {
                float minX = float.PositiveInfinity;
                float minZ = float.PositiveInfinity;
                float maxX = float.NegativeInfinity;
                float maxZ = float.NegativeInfinity;
                for (int i = 0; i < extraDirtyCells.Length; i++)
                {
                    CellToWorld(extraDirtyCells[i], out float wx, out float wz);
                    if (wx < minX) minX = wx;
                    if (wx > maxX) maxX = wx;
                    if (wz < minZ) minZ = wz;
                    if (wz > maxZ) maxZ = wz;
                }
                float cellPad = CellSizeMeters + 4f;
                terrainSnap.CaptureTilesForRect(minX - cellPad, minZ - cellPad, maxX + cellPad, maxZ + cellPad);
            }

            _backOpenMask ??= new byte[CellCount];
            var workOpenMask = _backOpenMask;
            Buffer.BlockCopy(_openMask, 0, workOpenMask, 0, CellCount);

            if (_backEdgeMask is null)
            {
                _backEdgeMask = new byte[GroundMobilityCount][];
                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    _backEdgeMask[m] = new byte[CellCount];
                }
            }
            var workEdgeMask = _backEdgeMask;
            for (int m = 0; m < GroundMobilityCount; m++)
            {
                Buffer.BlockCopy(_edgeMask[m], 0, workEdgeMask[m], 0, CellCount);
            }

            _backCellHeight ??= new float[CellCount];
            var workCellHeight = _backCellHeight;
            Buffer.BlockCopy(_cellHeight, 0, workCellHeight, 0, CellCount * sizeof(float));

            if (_backComponentId is null)
            {
                _backComponentId = new int[GroundMobilityCount][];
                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    _backComponentId[m] = new int[CellCount];
                }
            }
            var workComponentId = _backComponentId;
            _backGiantComponentMask ??= new byte[CellCount];
            var workGiantMask = _backGiantComponentMask;
            _backBfsQueue ??= new int[CellCount];
            var workBfsQueue = _backBfsQueue;

            int pendingCompMask = _pendingComponentRecomputeMask;
            var occupancy = state.Occupancy;
            int gridRes = GridRes;
            int cellCount = CellCount;
            float halfExtent = _halfExtent;
            int[] dirCellOffsets = _dirCellOffsets;

            var cts = new CancellationTokenSource();
            var ct = cts.Token;
            _navRefreshCts = cts;
            _navRefreshTask = Task.Run(() => RunAsyncNavRefreshOffThread(
                occupancy,
                occPayload,
                terrainSnap,
                fullReset,
                extraDirtyCells,
                pendingCompMask,
                workOpenMask,
                workEdgeMask,
                workCellHeight,
                workComponentId,
                workGiantMask,
                workBfsQueue,
                gridRes,
                cellCount,
                halfExtent,
                dirCellOffsets,
                ct));

            LastRefreshMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
        }

        private static AsyncNavRefreshResult? RunAsyncNavRefreshOffThread(
            StaticOccupancy occupancy,
            AsyncOccupancyRefreshPayload? occPayload,
            TerrainTileHeightSnapshot terrainSnap,
            bool fullReset,
            int[] extraDirtyCells,
            int pendingCompMask,
            byte[] workOpenMask,
            byte[][] workEdgeMask,
            float[] workCellHeight,
            int[][] workCompIds,
            byte[] workGiantMask,
            int[] workBfsQueue,
            int gridRes,
            int cellCount,
            float halfExtent,
            int[] dirCellOffsets,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                return null;
            }
            if (occPayload is not null)
            {
                occupancy.ExecuteAsyncRefreshOffThread(occPayload);
            }
            if (ct.IsCancellationRequested)
            {
                return null;
            }

            var isDirty = new bool[cellCount];
            var dirtyList = new List<int>(Math.Max(256, extraDirtyCells.Length));

            if (fullReset)
            {
                for (int i = 0; i < cellCount; i++)
                {
                    isDirty[i] = true;
                    dirtyList.Add(i);
                }
            }
            else
            {
                for (int i = 0; i < extraDirtyCells.Length; i++)
                {
                    int idx = extraDirtyCells[i];
                    if ((uint)idx < (uint)cellCount && !isDirty[idx])
                    {
                        isDirty[idx] = true;
                        dirtyList.Add(idx);
                    }
                }

                if (occPayload is not null)
                {
                    const float pad = GroundTraversal.ObstaclePadMeters + CellSizeMeters;
                    for (int rIdx = 0; rIdx < occPayload.RectSnapshots.Length; rIdx++)
                    {
                        var r = occPayload.RectSnapshots[rIdx].Rect;
                        float minX = r.MinX - pad;
                        float minZ = r.MinZ - pad;
                        float maxX = r.MaxX + pad;
                        float maxZ = r.MaxZ + pad;
                        int cx0 = Math.Clamp((int)MathF.Floor((minX + halfExtent) / CellSizeMeters), 0, gridRes - 1);
                        int cx1 = Math.Clamp((int)MathF.Floor((maxX + halfExtent) / CellSizeMeters), 0, gridRes - 1);
                        int cz0 = Math.Clamp((int)MathF.Floor((minZ + halfExtent) / CellSizeMeters), 0, gridRes - 1);
                        int cz1 = Math.Clamp((int)MathF.Floor((maxZ + halfExtent) / CellSizeMeters), 0, gridRes - 1);
                        for (int cz = cz0; cz <= cz1; cz++)
                        {
                            int row = cz * gridRes;
                            for (int cx = cx0; cx <= cx1; cx++)
                            {
                                int idx = row + cx;
                                if (!isDirty[idx])
                                {
                                    isDirty[idx] = true;
                                    dirtyList.Add(idx);
                                }
                            }
                        }
                    }
                }
            }

            float openBound = halfExtent - GroundTraversal.ObstaclePadMeters;
            ulong[]?[]? detachedBlocked = occPayload?.DetachedBlocked;
            bool anyTopologyChanged = false;
            int n = dirtyList.Count;

            for (int i = 0; i < n; i++)
            {
                int idx = dirtyList[i];
                int cx = idx % gridRes;
                int cz = idx / gridRes;
                float wx = -halfExtent + (cx + 0.5f) * CellSizeMeters;
                float wz = -halfExtent + (cz + 0.5f) * CellSizeMeters;

                byte oldOpen = workOpenMask[idx];
                bool isOpen = MathF.Abs(wx) <= openBound &&
                              MathF.Abs(wz) <= openBound &&
                              (detachedBlocked is not null
                                  ? !occupancy.IsBlockedDetached(wx, wz, GroundTraversal.ObstaclePadMeters, detachedBlocked)
                                  : !occupancy.IsBlocked(wx, wz, GroundTraversal.ObstaclePadMeters));
                byte newOpen = isOpen ? (byte)1 : (byte)0;
                workOpenMask[idx] = newOpen;
                workCellHeight[idx] = terrainSnap.SampleHeight(wx, wz);
                if (oldOpen != newOpen)
                {
                    anyTopologyChanged = true;
                }
            }

            for (int i = 0; i < n; i++)
            {
                int idx = dirtyList[i];
                int cx = idx % gridRes;
                int cz = idx / gridRes;
                float curX = -halfExtent + (cx + 0.5f) * CellSizeMeters;
                float curZ = -halfExtent + (cz + 0.5f) * CellSizeMeters;
                bool curOpen = workOpenMask[idx] != 0;

                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    byte dirBit = (byte)(1 << d);

                    if ((uint)nx >= (uint)gridRes || (uint)nz >= (uint)gridRes)
                    {
                        for (int m = 0; m < GroundMobilityCount; m++)
                        {
                            if ((workEdgeMask[m][idx] & dirBit) != 0)
                            {
                                workEdgeMask[m][idx] &= (byte)~dirBit;
                                anyTopologyChanged = true;
                            }
                        }
                        continue;
                    }

                    int nb = nz * gridRes + nx;
                    bool nbOpen = workOpenMask[nb] != 0;
                    if (curOpen && nbOpen && isDirty[nb] && nb < idx)
                    {
                        continue;
                    }

                    byte newMobMask = 0;
                    if (curOpen && nbOpen)
                    {
                        float nbX = -halfExtent + (nx + 0.5f) * CellSizeMeters;
                        float nbZ = -halfExtent + (nz + 0.5f) * CellSizeMeters;
                        newMobMask = EvaluateOpenStepMobilityMaskFromSnapshot(terrainSnap, curX, curZ, nbX, nbZ);
                    }

                    byte oppBit = (byte)(1 << OppositeDir[d]);
                    for (int m = 0; m < GroundMobilityCount; m++)
                    {
                        byte[] edges = workEdgeMask[m];
                        bool oldEdge = (edges[idx] & dirBit) != 0;
                        bool newEdge = (newMobMask & (1 << m)) != 0;
                        if (newEdge)
                        {
                            edges[idx] |= dirBit;
                            edges[nb] |= oppBit;
                        }
                        else
                        {
                            edges[idx] &= (byte)~dirBit;
                            edges[nb] &= (byte)~oppBit;
                        }
                        if (oldEdge != newEdge)
                        {
                            anyTopologyChanged = true;
                        }
                    }
                }
            }

            var result = new AsyncNavRefreshResult
            {
                OccupancyPayload = occPayload,
                OpenMask = workOpenMask,
                EdgeMask = workEdgeMask,
                CellHeight = workCellHeight,
                ResampledCells = n,
                AnyTopologyChanged = anyTopologyChanged,
                RanComponentBfs = false,
            };

            if (anyTopologyChanged || pendingCompMask != 0)
            {
                Array.Clear(workGiantMask);
                var nextCompIds = new int[GroundMobilityCount];
                var giantCompIds = new int[GroundMobilityCount];
                var compSizes = new List<int>[GroundMobilityCount];

                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    Array.Clear(workCompIds[m]);
                    compSizes[m] = new List<int>(64);
                    ComputeComponentsForMobilityStatic(
                        m,
                        gridRes,
                        cellCount,
                        workOpenMask,
                        workEdgeMask[m],
                        dirCellOffsets,
                        workBfsQueue,
                        workCompIds[m],
                        workGiantMask,
                        compSizes[m],
                        out nextCompIds[m],
                        out giantCompIds[m]);
                }

                result.ComponentId = workCompIds;
                result.GiantComponentMask = workGiantMask;
                result.NextComponentId = nextCompIds;
                result.GiantComponentId = giantCompIds;
                result.ComponentSizes = compSizes;
                result.RanComponentBfs = true;
            }

            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ComputeComponentsForMobilityStatic(
            int m,
            int gridRes,
            int cellCount,
            byte[] openMask,
            byte[] edges,
            int[] dirOffsets,
            int[] queue,
            int[] compIds,
            byte[] giantMask,
            List<int> sizes,
            out int nextCompIdOut,
            out int giantCompIdOut)
        {
            sizes.Clear();
            sizes.Add(0);
            byte bit = (byte)(1 << m);
            int nextCompId = 1;
            int bestCompId = 0;
            int bestSize = 0;

            for (int start = 0; start < cellCount; start++)
            {
                if (openMask[start] == 0 || compIds[start] != 0)
                {
                    continue;
                }

                int compId = nextCompId++;
                int head = 0;
                int tail = 0;
                compIds[start] = compId;
                queue[tail++] = start;

                while (head < tail)
                {
                    int cur = queue[head++];
                    uint edgeBits = edges[cur];
                    while (edgeBits != 0)
                    {
                        int d = BitOperations.TrailingZeroCount(edgeBits);
                        edgeBits &= edgeBits - 1;
                        int nb = cur + dirOffsets[d];
                        if (compIds[nb] != 0)
                        {
                            continue;
                        }
                        if (d >= 4 &&
                            (openMask[cur + Dx[d]] == 0 || openMask[cur + Dz[d] * gridRes] == 0))
                        {
                            continue;
                        }
                        compIds[nb] = compId;
                        queue[tail++] = nb;
                    }
                }

                sizes.Add(tail);
                if (tail > bestSize)
                {
                    bestSize = tail;
                    bestCompId = compId;
                }
            }

            nextCompIdOut = nextCompId;
            giantCompIdOut = bestCompId;

            if (bestCompId > 0)
            {
                for (int i = 0; i < cellCount; i++)
                {
                    if (compIds[i] == bestCompId)
                    {
                        giantMask[i] |= bit;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static byte EvaluateOpenStepMobilityMaskFromSnapshot(
            TerrainTileHeightSnapshot terrain,
            float x0,
            float z0,
            float x1,
            float z1)
        {
            if (x0 > x1 || (x0 == x1 && z0 > z1))
            {
                (x0, x1) = (x1, x0);
                (z0, z1) = (z1, z0);
            }

            float dx = x1 - x0;
            float dz = z1 - z0;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            float maxRise2m;
            float overallGrade;
            if (dist <= 1e-4f)
            {
                maxRise2m = 0f;
                overallGrade = 0f;
            }
            else
            {
                int steps = Math.Max(1, (int)MathF.Ceiling(dist * (1f / GroundTraversal.StepSampleIntervalMeters)));
                float step = dist / steps;
                int windowSteps = Math.Min(steps, Math.Max(1, (int)MathF.Round(GroundTraversal.StepWindowMeters / step)));
                int bufSize = windowSteps + 1;
                Span<float> ring = stackalloc float[bufSize];

                float h0 = terrain.SampleHeight(x0, z0);
                float hLast = terrain.SampleHeight(x1, z1);
                ring[0] = h0;

                float invSteps = 1f / steps;
                float maxRise = 0f;
                for (int s = 1; s <= steps; s++)
                {
                    float hs = s == steps
                        ? hLast
                        : terrain.SampleHeight(x0 + dx * (s * invSteps), z0 + dz * (s * invSteps));
                    ring[s % bufSize] = hs;
                    if (s >= windowSteps)
                    {
                        float rise = MathF.Abs(hs - ring[(s - windowSteps) % bufSize]);
                        if (rise > maxRise)
                        {
                            maxRise = rise;
                        }
                    }
                }

                maxRise2m = maxRise;
                overallGrade = MathF.Abs(hLast - h0) / dist;
            }

            byte mask = 0;
            if (maxRise2m <= GroundTraversal.ClimbRise2m(MobilityKind.Wheeled) && overallGrade <= GroundTraversal.MaxGrade(MobilityKind.Wheeled))
            {
                mask |= 1 << 0;
            }
            if (maxRise2m <= GroundTraversal.ClimbRise2m(MobilityKind.Tracked) && overallGrade <= GroundTraversal.MaxGrade(MobilityKind.Tracked))
            {
                mask |= 1 << 1;
            }
            if (maxRise2m <= GroundTraversal.ClimbRise2m(MobilityKind.Walker) && overallGrade <= GroundTraversal.MaxGrade(MobilityKind.Walker))
            {
                mask |= 1 << 2;
            }
            return mask;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private int ResampleDirtyAndTileColChanges(MatchState state, out int recomputeComponentMask, out bool anyTopologyChanged)
        {
            recomputeComponentMask = 0;
            anyTopologyChanged = false;
            state.Occupancy.Refresh(state);
            int curOccVer = state.Occupancy.Version;
            if (curOccVer != _lastOccupancyVersion)
            {
                if (state.Occupancy.IsTiledSion)
                {
                    if (state.Occupancy.ResetEpoch != _lastOccupancyResetEpoch)
                    {
                        MarkAllDirty();
                        _lastOccupancyResetEpoch = state.Occupancy.ResetEpoch;
                        _lastAppliedDirtySeq = state.Occupancy.AppliedDirtySeq;
                    }
                    else
                    {
                        const float pad = GroundTraversal.ObstaclePadMeters + CellSizeMeters;
                        var rects = state.Occupancy.AppliedDirtyRects;
                        int targetSeq = state.Occupancy.AppliedDirtySeq;
                        for (int i = _lastAppliedDirtySeq; i < targetSeq; i++)
                        {
                            var r = rects[i];
                            MarkRectDirty(r.MinX - pad, r.MinZ - pad, r.MaxX + pad, r.MaxZ + pad);
                        }
                        _lastAppliedDirtySeq = targetSeq;
                    }
                }
                else
                {
                    MarkAllDirty();
                }
                _lastOccupancyVersion = curOccVer;
            }

            int n = _dirtyCells.Count;
            if (n > 0)
            {
                _openedCellsScratch.Clear();
                _closedCellsScratch.Clear();
                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    _mergeEdgeCellsScratch[m].Clear();
                }
                bool anyClosed = false;
                for (int i = 0; i < n; i++)
                {
                    int idx = _dirtyCells[i];
                    byte oldOpen = _openMask[idx];
                    SampleCellOpenAndHeight(state, idx);
                    if (oldOpen != _openMask[idx])
                    {
                        anyTopologyChanged = true;
                        if (_openMask[idx] == 0)
                        {
                            anyClosed = true;
                            _closedCellsScratch.Add(idx);
                        }
                        else
                        {
                            _openedCellsScratch.Add(idx);
                        }
                    }
                }

                for (int i = 0; i < n; i++)
                {
                    int idx = _dirtyCells[i];
                    recomputeComponentMask |= RecomputeCellEdges(state.Terrain, idx, out bool edgeChanged);
                    if (edgeChanged)
                    {
                        anyTopologyChanged = true;
                    }
                }

                for (int i = 0; i < n; i++)
                {
                    _isCellDirty[_dirtyCells[i]] = false;
                }

                // Opening a cell can unblock diagonal traversal between two adjacent cardinal neighbors
                // whose pre-existing diagonal edge bit was previously blocked by this shoulder cell.
                if (!anyClosed && _openedCellsScratch.Count > 0)
                {
                    for (int oi = 0; oi < _openedCellsScratch.Count; oi++)
                    {
                        EnqueueDiagonalShoulderMerges(_openedCellsScratch[oi]);
                    }
                }

                if (_openedCellsScratch.Count > 0 || anyClosed || anyTopologyChanged)
                {
                    if (!anyClosed)
                    {
                        for (int m = 0; m < GroundMobilityCount; m++)
                        {
                            int bit = 1 << m;
                            if (((recomputeComponentMask | _pendingComponentRecomputeMask) & bit) == 0 &&
                                (_openedCellsScratch.Count > 0 || _mergeEdgeCellsScratch[m].Count > 0) &&
                                !TryPropagateOpenedComponentsForMobility(m))
                            {
                                recomputeComponentMask |= bit;
                            }
                        }
                    }
                    else if (_closedCellsScratch.Count > 64 || _openedCellsScratch.Count > 0)
                    {
                        recomputeComponentMask = 0b111;
                    }
                    else
                    {
                        for (int m = 0; m < GroundMobilityCount; m++)
                        {
                            int bit = 1 << m;
                            if (((recomputeComponentMask | _pendingComponentRecomputeMask) & bit) != 0 ||
                                _mergeEdgeCellsScratch[m].Count > 0 ||
                                !TryVerifyLocalClosureNoSplit(m))
                            {
                                recomputeComponentMask |= bit;
                            }
                        }
                    }
                    _openedCellsScratch.Clear();
                    _closedCellsScratch.Clear();
                }

                _dirtyCells.Clear();
            }
            return n;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private bool TryVerifyLocalClosureNoSplit(int m)
        {
            const int MaxLocalClosureBfsNodes = 1024;
            int[] compIds = _componentId[m];
            var sizes = _componentSizes[m];
            byte[] openMask = _openMask;
            byte[] edges = _edgeMask[m];
            int[] dirOffsets = _dirCellOffsets;
            int giantCompId = _giantComponentId[m];
            if (giantCompId == 0)
            {
                return false;
            }

            _closureNeighborScratch.Clear();
            _closureBfsVisited.Clear();
            int closedInGiant = 0;
            for (int ci = 0; ci < _closedCellsScratch.Count; ci++)
            {
                int c = _closedCellsScratch[ci];
                if (compIds[c] == giantCompId)
                {
                    closedInGiant++;
                }
                int cx = c % GridRes;
                int cz = c / GridRes;
                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                    {
                        continue;
                    }
                    int nb = nz * GridRes + nx;
                    if (openMask[nb] != 0 && compIds[nb] != 0 && _closureBfsVisited.Add(nb))
                    {
                        _closureNeighborScratch.Add(nb);
                    }
                }
            }

            int giantNewSize = sizes[giantCompId] - closedInGiant;
            if (giantNewSize <= 0)
            {
                return false;
            }
            for (int i = 1; i < sizes.Count; i++)
            {
                if (i != giantCompId && sizes[i] >= giantNewSize)
                {
                    return false;
                }
            }

            for (int ni = 0; ni < _closureNeighborScratch.Count; ni++)
            {
                int startCell = _closureNeighborScratch[ni];
                int targetComp = compIds[startCell];
                if (targetComp == 0)
                {
                    continue;
                }

                bool alreadyChecked = false;
                for (int prev = 0; prev < ni; prev++)
                {
                    if (compIds[_closureNeighborScratch[prev]] == targetComp)
                    {
                        alreadyChecked = true;
                        break;
                    }
                }
                if (alreadyChecked)
                {
                    continue;
                }

                _closureTargetSet.Clear();
                for (int k = ni + 1; k < _closureNeighborScratch.Count; k++)
                {
                    int other = _closureNeighborScratch[k];
                    if (compIds[other] == targetComp)
                    {
                        _closureTargetSet.Add(other);
                    }
                }
                if (_closureTargetSet.Count == 0)
                {
                    continue;
                }

                _closureBfsVisited.Clear();
                _closureBfsQueue.Clear();
                _closureBfsVisited.Add(startCell);
                _closureBfsQueue.Add(startCell);

                int head = 0;
                while (head < _closureBfsQueue.Count && _closureTargetSet.Count > 0)
                {
                    int cur = _closureBfsQueue[head++];
                    uint edgeBits = edges[cur];
                    while (edgeBits != 0)
                    {
                        int d = BitOperations.TrailingZeroCount(edgeBits);
                        edgeBits &= edgeBits - 1;
                        if (d >= 4 &&
                            (openMask[cur + Dx[d]] == 0 || openMask[cur + Dz[d] * GridRes] == 0))
                        {
                            continue;
                        }
                        int nb = cur + dirOffsets[d];
                        if (openMask[nb] == 0 || compIds[nb] != targetComp || !_closureBfsVisited.Add(nb))
                        {
                            continue;
                        }
                        _closureTargetSet.Remove(nb);
                        if (_closureTargetSet.Count == 0)
                        {
                            break;
                        }
                        _closureBfsQueue.Add(nb);
                        if (_closureBfsQueue.Count >= MaxLocalClosureBfsNodes)
                        {
                            return false;
                        }
                    }
                }

                if (_closureTargetSet.Count > 0)
                {
                    return false;
                }
            }

            byte bit = (byte)(1 << m);
            byte invBit = (byte)~bit;
            for (int ci = 0; ci < _closedCellsScratch.Count; ci++)
            {
                int c = _closedCellsScratch[ci];
                int oldComp = compIds[c];
                if (oldComp != 0)
                {
                    sizes[oldComp]--;
                    compIds[c] = 0;
                }
                _giantComponentMask[c] &= invBit;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private bool TryPropagateOpenedComponentsForMobility(int m)
        {
            const int MaxIncrementalPatchCells = 4096;
            int[] compIds = _componentId[m];
            byte bit = (byte)(1 << m);
            byte invBit = (byte)~bit;
            byte[] edges = _edgeMask[m];
            byte[] openMask = _openMask;
            int[] dirOffsets = _dirCellOffsets;
            var sizes = _componentSizes[m];
            int giantCompId = _giantComponentId[m];
            var mergeSeeds = _mergeEdgeCellsScratch[m];

            int maxCompCap = sizes.Count + _openedCellsScratch.Count + 16;
            if (_compParentScratch.Length < maxCompCap)
            {
                _compParentScratch = new int[Math.Max(maxCompCap, _compParentScratch.Length == 0 ? 128 : _compParentScratch.Length * 2)];
            }
            for (int i = 0; i < sizes.Count; i++)
            {
                _compParentScratch[i] = i;
            }
            bool anyMultiCompMerge = false;

            int FindRoot(int c)
            {
                int r = c;
                while (_compParentScratch[r] != r)
                {
                    r = _compParentScratch[r];
                }
                while (_compParentScratch[c] != r)
                {
                    int next = _compParentScratch[c];
                    _compParentScratch[c] = r;
                    c = next;
                }
                return r;
            }

            int UnionComps(int a, int b)
            {
                a = FindRoot(a);
                b = FindRoot(b);
                if (a == b)
                {
                    return a;
                }
                if (sizes[b] > sizes[a] || (sizes[b] == sizes[a] && b == giantCompId))
                {
                    (a, b) = (b, a);
                }
                _compParentScratch[b] = a;
                sizes[a] += sizes[b];
                sizes[b] = 0;
                anyMultiCompMerge = true;
                return a;
            }

            int totalSeeds = _openedCellsScratch.Count + mergeSeeds.Count;
            for (int si = 0; si < totalSeeds; si++)
            {
                int seed = si < _openedCellsScratch.Count
                    ? _openedCellsScratch[si]
                    : mergeSeeds[si - _openedCellsScratch.Count];
                if (openMask[seed] == 0)
                {
                    continue;
                }
                int rawSeedComp = compIds[seed];
                if (si < _openedCellsScratch.Count && rawSeedComp != 0)
                {
                    continue;
                }
                int seedComp = rawSeedComp == 0 ? 0 : FindRoot(rawSeedComp);

                int largeCompId = 0;
                int bestSmallCompId = 0;
                int bestSmallSize = 0;
                if (seedComp != 0)
                {
                    if (sizes[seedComp] > MaxIncrementalPatchCells)
                    {
                        largeCompId = seedComp;
                    }
                    else
                    {
                        bestSmallCompId = seedComp;
                        bestSmallSize = sizes[seedComp];
                    }
                }

                _openedPatchScratch.Clear();
                _openedPatchVisited.Clear();
                if (seedComp == 0 || sizes[seedComp] <= MaxIncrementalPatchCells)
                {
                    _openedPatchVisited.Add(seed);
                    _openedPatchScratch.Add(seed);
                }
                else
                {
                    // Expand 1 hop from giant/large seed to reach the neighboring opened/small/large component(s)
                    uint sEdges = edges[seed];
                    while (sEdges != 0)
                    {
                        int d = BitOperations.TrailingZeroCount(sEdges);
                        sEdges &= sEdges - 1;
                        if (d >= 4 &&
                            (openMask[seed + Dx[d]] == 0 || openMask[seed + Dz[d] * GridRes] == 0))
                        {
                            continue;
                        }
                        int nb = seed + dirOffsets[d];
                        int rawNbComp = compIds[nb];
                        int nbComp = rawNbComp == 0 ? 0 : FindRoot(rawNbComp);
                        if (nbComp == largeCompId)
                        {
                            continue;
                        }
                        if (nbComp == 0 || sizes[nbComp] <= MaxIncrementalPatchCells)
                        {
                            if (_openedPatchVisited.Add(nb))
                            {
                                _openedPatchScratch.Add(nb);
                                if (nbComp != 0 && sizes[nbComp] > bestSmallSize)
                                {
                                    bestSmallSize = sizes[nbComp];
                                    bestSmallCompId = nbComp;
                                }
                            }
                        }
                        else
                        {
                            largeCompId = UnionComps(largeCompId, nbComp);
                        }
                    }
                    if (_openedPatchScratch.Count == 0)
                    {
                        continue;
                    }
                }

                int head = 0;
                while (head < _openedPatchScratch.Count)
                {
                    int cur = _openedPatchScratch[head++];
                    uint edgeBits = edges[cur];
                    while (edgeBits != 0)
                    {
                        int d = BitOperations.TrailingZeroCount(edgeBits);
                        edgeBits &= edgeBits - 1;
                        if (d >= 4 &&
                            (openMask[cur + Dx[d]] == 0 || openMask[cur + Dz[d] * GridRes] == 0))
                        {
                            continue;
                        }
                        int nb = cur + dirOffsets[d];
                        int rawNbComp = compIds[nb];
                        int nbComp = rawNbComp == 0 ? 0 : FindRoot(rawNbComp);
                        if (nbComp == 0)
                        {
                            if (openMask[nb] != 0 && _openedPatchVisited.Add(nb))
                            {
                                _openedPatchScratch.Add(nb);
                                if (_openedPatchScratch.Count > MaxIncrementalPatchCells)
                                {
                                    return false;
                                }
                            }
                        }
                        else if (sizes[nbComp] <= MaxIncrementalPatchCells)
                        {
                            if (sizes[nbComp] > bestSmallSize)
                            {
                                bestSmallSize = sizes[nbComp];
                                bestSmallCompId = nbComp;
                            }
                            if (_openedPatchVisited.Add(nb))
                            {
                                _openedPatchScratch.Add(nb);
                                if (_openedPatchScratch.Count > MaxIncrementalPatchCells)
                                {
                                    return false;
                                }
                            }
                        }
                        else
                        {
                            if (largeCompId == 0)
                            {
                                largeCompId = nbComp;
                            }
                            else if (largeCompId != nbComp)
                            {
                                largeCompId = UnionComps(largeCompId, nbComp);
                            }
                        }
                    }
                }

                int targetCompId = largeCompId != 0 ? largeCompId : bestSmallCompId;
                if (targetCompId == 0)
                {
                    targetCompId = _nextComponentId[m]++;
                    sizes.Add(0);
                    if (targetCompId >= _compParentScratch.Length)
                    {
                        Array.Resize(ref _compParentScratch, _compParentScratch.Length * 2);
                    }
                    _compParentScratch[targetCompId] = targetCompId;
                }

                bool targetIsGiant = targetCompId == giantCompId;
                for (int pi = 0; pi < _openedPatchScratch.Count; pi++)
                {
                    int c = _openedPatchScratch[pi];
                    int prevComp = compIds[c];
                    if (prevComp == targetCompId)
                    {
                        continue;
                    }
                    if (prevComp != 0)
                    {
                        sizes[prevComp]--;
                    }
                    compIds[c] = targetCompId;
                    sizes[targetCompId]++;
                    if (targetIsGiant)
                    {
                        _giantComponentMask[c] |= bit;
                    }
                    else
                    {
                        _giantComponentMask[c] &= invBit;
                    }
                }
            }

            int bestCompId = 0;
            int bestSize = 0;
            bool tied = false;
            for (int i = 1; i < sizes.Count; i++)
            {
                int s = sizes[i];
                if (s > bestSize)
                {
                    bestSize = s;
                    bestCompId = i;
                    tied = false;
                }
                else if (s == bestSize && s > 0)
                {
                    tied = true;
                }
            }
            if (bestCompId == 0 || tied)
            {
                return false;
            }

            if (anyMultiCompMerge || bestCompId != giantCompId)
            {
                for (int c = 0; c < CellCount; c++)
                {
                    int cid = compIds[c];
                    if (cid == 0)
                    {
                        _giantComponentMask[c] &= invBit;
                        continue;
                    }
                    int root = FindRoot(cid);
                    if (root != cid)
                    {
                        compIds[c] = root;
                    }
                    if (root == bestCompId)
                    {
                        _giantComponentMask[c] |= bit;
                    }
                    else
                    {
                        _giantComponentMask[c] &= invBit;
                    }
                }
                _giantComponentId[m] = bestCompId;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private int RecomputeCellEdges(TerrainField terrain, int idx, out bool anyEdgeChanged)
        {
            anyEdgeChanged = false;
            int cx = idx % GridRes;
            int cz = idx / GridRes;
            CellToWorld(idx, out float curX, out float curZ);
            bool curOpen = _openMask[idx] != 0;
            int recomputeMask = 0;

            for (int d = 0; d < 8; d++)
            {
                int nx = cx + Dx[d];
                int nz = cz + Dz[d];
                byte dirBit = (byte)(1 << d);

                if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                {
                    for (int m = 0; m < GroundMobilityCount; m++)
                    {
                        if ((_edgeMask[m][idx] & dirBit) != 0)
                        {
                            _edgeMask[m][idx] &= (byte)~dirBit;
                            anyEdgeChanged = true;
                        }
                    }
                    continue;
                }

                int nb = nz * GridRes + nx;
                bool nbOpen = _openMask[nb] != 0;
                if (curOpen && nbOpen && _isCellDirty[nb] && nb < idx)
                {
                    continue;
                }

                byte newMobMask = 0;
                if (curOpen && nbOpen)
                {
                    CellToWorld(nb, out float nbX, out float nbZ);
                    newMobMask = GroundTraversal.EvaluateOpenStepMobilityMask(terrain, curX, curZ, nbX, nbZ);
                }

                byte oppBit = (byte)(1 << OppositeDir[d]);
                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    byte[] edges = _edgeMask[m];
                    bool oldEdge = (edges[idx] & dirBit) != 0;
                    bool newEdge = (newMobMask & (1 << m)) != 0;

                    if (newEdge)
                    {
                        edges[idx] |= dirBit;
                        edges[nb] |= oppBit;
                    }
                    else
                    {
                        edges[idx] &= (byte)~dirBit;
                        edges[nb] &= (byte)~oppBit;
                    }

                    if (oldEdge != newEdge)
                    {
                        anyEdgeChanged = true;
                        if (!oldEdge)
                        {
                            int[] compIds = _componentId[m];
                            if (compIds[idx] != 0 && compIds[nb] != 0 && compIds[idx] != compIds[nb])
                            {
                                _mergeEdgeCellsScratch[m].Add(idx);
                            }
                        }
                        else if (curOpen && _openMask[nb] != 0)
                        {
                            recomputeMask |= 1 << m;
                        }
                    }
                }
            }

            return recomputeMask;
        }

        private void EnqueueDiagonalShoulderMerges(int shoulderIdx)
        {
            int gx = shoulderIdx % GridRes;
            int gz = shoulderIdx / GridRes;
            bool hasE = gx + 1 < GridRes;
            bool hasW = gx > 0;
            bool hasN = gz + 1 < GridRes;
            bool hasS = gz > 0;

            int eIdx = shoulderIdx + 1;
            int wIdx = shoulderIdx - 1;
            int nIdx = shoulderIdx + GridRes;
            int sIdx = shoulderIdx - GridRes;

            // 4 diagonal pairs whose shoulder is shoulderIdx:
            // (S, E) via NE (dir 4), other shoulder SE
            if (hasS && hasE && _openMask[sIdx] != 0 && _openMask[eIdx] != 0 && _openMask[sIdx + 1] != 0)
            {
                EnqueueDiagonalPairIfUnmerged(sIdx, eIdx, 1 << 4);
            }
            // (S, W) via NW (dir 5), other shoulder SW
            if (hasS && hasW && _openMask[sIdx] != 0 && _openMask[wIdx] != 0 && _openMask[sIdx - 1] != 0)
            {
                EnqueueDiagonalPairIfUnmerged(sIdx, wIdx, 1 << 5);
            }
            // (N, E) via SE (dir 6), other shoulder NE
            if (hasN && hasE && _openMask[nIdx] != 0 && _openMask[eIdx] != 0 && _openMask[nIdx + 1] != 0)
            {
                EnqueueDiagonalPairIfUnmerged(nIdx, eIdx, 1 << 6);
            }
            // (N, W) via SW (dir 7), other shoulder NW
            if (hasN && hasW && _openMask[nIdx] != 0 && _openMask[wIdx] != 0 && _openMask[nIdx - 1] != 0)
            {
                EnqueueDiagonalPairIfUnmerged(nIdx, wIdx, 1 << 7);
            }
        }

        private void EnqueueDiagonalPairIfUnmerged(int cellA, int cellB, int diagBitFromA)
        {
            for (int m = 0; m < GroundMobilityCount; m++)
            {
                if ((_edgeMask[m][cellA] & diagBitFromA) == 0)
                {
                    continue;
                }
                int[] compIds = _componentId[m];
                if (compIds[cellA] != 0 && compIds[cellB] != 0 && compIds[cellA] != compIds[cellB])
                {
                    _mergeEdgeCellsScratch[m].Add(cellA);
                }
            }
        }

        private void MarkRectDirty(float minX, float minZ, float maxX, float maxZ)
        {
            WorldToCell(minX, minZ, out int minGx, out int minGz);
            WorldToCell(maxX, maxZ, out int maxGx, out int maxGz);
            for (int gz = minGz; gz <= maxGz; gz++)
            {
                int row = gz * GridRes;
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    int idx = row + gx;
                    if (!_isCellDirty[idx])
                    {
                        _isCellDirty[idx] = true;
                        _dirtyCells.Add(idx);
                    }
                }
            }
        }

        private void StartRingRebuild()
        {
            if (_backRingCost is null)
            {
                _backRingCost = new float[GroundMobilityCount][];
                _backRingDir = new sbyte[GroundMobilityCount][];
                for (int m = 0; m < GroundMobilityCount; m++)
                {
                    _backRingCost[m] = new float[CellCount];
                    _backRingDir[m] = new sbyte[CellCount];
                }
                _rebuildHeap = new NavMinHeap(2048);
            }
            _rebuildActive = true;
            _rebuildClass = 0;
            _rebuildClassSeeded = false;
        }

        private void StepRingRebuild(int maxPops)
        {
            if (_backRingCost is null || _backRingDir is null || _rebuildHeap is null)
            {
                _rebuildActive = false;
                return;
            }

            int remaining = Math.Max(1, maxPops);
            while (_rebuildClass < GroundMobilityCount && remaining > 0)
            {
                if (!_rebuildClassSeeded)
                {
                    SeedRingDijkstra(_rebuildClass, _backRingCost[_rebuildClass], _backRingDir[_rebuildClass], _rebuildHeap);
                    _rebuildClassSeeded = true;
                }

                int pops = StepRingDijkstra(
                    _rebuildClass,
                    _backRingCost[_rebuildClass],
                    _backRingDir[_rebuildClass],
                    _rebuildHeap,
                    remaining);
                remaining -= pops;

                if (_rebuildHeap.Count == 0)
                {
                    _rebuildClass++;
                    _rebuildClassSeeded = false;
                }
            }

            if (_rebuildClass >= GroundMobilityCount)
            {
                (_ringCost, _backRingCost) = (_backRingCost, _ringCost);
                (_ringDir, _backRingDir) = (_backRingDir, _ringDir);
                _rebuildActive = false;
                CompletedRingRebuilds++;
                Version++;
                if (_rebuildQueued)
                {
                    _rebuildQueued = false;
                    StartRingRebuild();
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void SampleCellOpenAndHeight(MatchState state, int cellIdx)
        {
            CellToWorld(cellIdx, out float wx, out float wz);
            _openMask[cellIdx] = GroundTraversal.IsOpen(state, wx, wz) ? (byte)1 : (byte)0;
            _cellHeight[cellIdx] = state.Terrain.SampleHeight(wx, wz);
        }

        private void PopulateAllOpenEdges(TerrainField terrain)
        {
            for (int cur = 0; cur < CellCount; cur++)
            {
                if (_openMask[cur] == 0)
                {
                    continue;
                }

                int cx = cur % GridRes;
                int cz = cur / GridRes;
                CellToWorld(cur, out float curX, out float curZ);

                for (int i = 0; i < ForwardDirs.Length; i++)
                {
                    int d = ForwardDirs[i];
                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                    {
                        continue;
                    }

                    int nb = nz * GridRes + nx;
                    if (_openMask[nb] == 0)
                    {
                        continue;
                    }

                    CellToWorld(nb, out float nbX, out float nbZ);
                    byte mobMask = GroundTraversal.EvaluateOpenStepMobilityMask(terrain, curX, curZ, nbX, nbZ);
                    if (mobMask == 0)
                    {
                        continue;
                    }

                    byte dirBit = (byte)(1 << d);
                    byte oppBit = (byte)(1 << OppositeDir[d]);
                    for (int m = 0; m < GroundMobilityCount; m++)
                    {
                        if ((mobMask & (1 << m)) != 0)
                        {
                            _edgeMask[m][cur] |= dirBit;
                            _edgeMask[m][nb] |= oppBit;
                        }
                    }
                }
            }
        }

        private void SeedRingDijkstra(int mobilityIndex, float[] cost, sbyte[] dir, NavMinHeap heap)
        {
            Array.Fill(cost, float.PositiveInfinity);
            Array.Fill(dir, (sbyte)-1);
            heap.Clear();

            float rSq = _finalRadius * _finalRadius;
            WorldToCell(_finalCenterX - _finalRadius, _finalCenterZ - _finalRadius, out int minGx, out int minGz);
            WorldToCell(_finalCenterX + _finalRadius, _finalCenterZ + _finalRadius, out int maxGx, out int maxGz);

            for (int gz = minGz; gz <= maxGz; gz++)
            {
                float wz = -_halfExtent + (gz + 0.5f) * CellSizeMeters;
                float dz = wz - _finalCenterZ;
                int row = gz * GridRes;
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    float wx = -_halfExtent + (gx + 0.5f) * CellSizeMeters;
                    float dx = wx - _finalCenterX;
                    if (dx * dx + dz * dz > rSq)
                    {
                        continue;
                    }
                    int idx = row + gx;
                    if (_openMask[idx] != 0)
                    {
                        cost[idx] = 0f;
                        heap.Push(0f, idx);
                    }
                }
            }

            if (heap.Count == 0)
            {
                int centerCell = WorldToCellIndex(_finalCenterX, _finalCenterZ);
                if (TryFindNearestCellInComponent(centerCell, mobilityIndex, requiredCompId: 0, 16, out int fallback))
                {
                    cost[fallback] = 0f;
                    heap.Push(0f, fallback);
                }
            }
        }

        private int StepRingDijkstra(int mobilityIndex, float[] cost, sbyte[] dir, NavMinHeap heap, int maxPops)
        {
            int pops = 0;

            while (heap.Count > 0 && pops < maxPops)
            {
                var (curCost, cur) = heap.Pop();
                if (curCost > cost[cur])
                {
                    continue;
                }
                pops++;

                int cx = cur % GridRes;
                int cz = cur / GridRes;
                float hCur = _cellHeight[cur];

                for (int d = 0; d < 8; d++)
                {
                    if (!IsEdgePassableInternal(cur, d, mobilityIndex))
                    {
                        continue;
                    }

                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    int nb = nz * GridRes + nx;

                    float baseDist = d < 4 ? CellSizeMeters : DiagMeters;
                    float edgeCost = baseDist + MathF.Abs(_cellHeight[nb] - hCur);
                    float nextCost = curCost + edgeCost;
                    if (nextCost < cost[nb])
                    {
                        cost[nb] = nextCost;
                        dir[nb] = OppositeDir[d];
                        heap.Push(nextCost, nb);
                    }
                }
            }

            return pops;
        }

        private bool HasClearWallSegment(float x0, float z0, float x1, float z1)
        {
            const float wallPad = 0.25f;
            float dx = x1 - x0;
            float dz = z1 - z0;
            for (int i = 1; i <= 4; i++)
            {
                float t = i * 0.25f;
                float px = x0 + dx * t;
                float pz = z0 + dz * t;
                if (_state.Occupancy.IsBlocked(px, pz, wallPad))
                {
                    return false;
                }
            }
            return true;
        }

        private bool TrySnapStartPassable(
            float startX,
            float startZ,
            int originCell,
            int mobilityIndex,
            int maxRadiusCells,
            bool requireFiniteRingCost,
            int preferredCompId,
            out int foundCell)
        {
            float[]? ringCosts = requireFiniteRingCost ? _ringCost[mobilityIndex] : null;
            int[] compIds = _componentId[mobilityIndex];
            MobilityKind mobility = IndexToMobility(mobilityIndex);
            bool startIsOpen = GroundTraversal.IsOpen(_state, startX, startZ);

            if (_openMask[originCell] != 0 &&
                (ringCosts is null || !float.IsInfinity(ringCosts[originCell])))
            {
                CellToWorld(originCell, out float originWx, out float originWz);
                bool canReachOrigin = startIsOpen
                    ? GroundTraversal.IsStepPassable(_state, startX, startZ, originWx, originWz, mobility)
                    : (HasClearWallSegment(startX, startZ, originWx, originWz) &&
                       GroundTraversal.IsTerrainStepPassable(_state.Terrain, startX, startZ, originWx, originWz, mobility));
                if (canReachOrigin)
                {
                    foundCell = originCell;
                    return true;
                }
            }

            int ox = originCell % GridRes;
            int oz = originCell / GridRes;
            int side = maxRadiusCells * 2 + 1; // maxRadiusCells <= 4 -> side <= 9 -> <= 81 cells
            int patchCount = side * side;
            Span<bool> visited = stackalloc bool[patchCount];
            Span<int> bfsQueue = stackalloc int[patchCount];
            int head = 0;
            int tail = 0;

            int centerLocal = maxRadiusCells * side + maxRadiusCells;
            visited[centerLocal] = true;
            bfsQueue[tail++] = originCell;

            int bestPreferredCell = -1;
            float bestPreferredDistSq = float.PositiveInfinity;
            int bestAnyCell = -1;
            float bestAnyDistSq = float.PositiveInfinity;

            while (head < tail)
            {
                int cur = bfsQueue[head++];
                int cx = cur % GridRes;
                int cz = cur / GridRes;
                int maxD = cur == originCell ? 8 : 4;

                for (int d = 0; d < maxD; d++)
                {
                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                    {
                        continue;
                    }
                    int lx = nx - ox + maxRadiusCells;
                    int lz = nz - oz + maxRadiusCells;
                    if ((uint)lx >= (uint)side || (uint)lz >= (uint)side)
                    {
                        continue;
                    }
                    int localIdx = lz * side + lx;
                    if (visited[localIdx])
                    {
                        continue;
                    }
                    visited[localIdx] = true;

                    int nb = nz * GridRes + nx;
                    if (_openMask[nb] != 0)
                    {
                        if (ringCosts is not null && float.IsInfinity(ringCosts[nb]))
                        {
                            continue;
                        }

                        CellToWorld(nb, out float wx, out float wz);
                        bool canReachNb = startIsOpen
                            ? GroundTraversal.IsStepPassable(_state, startX, startZ, wx, wz, mobility)
                            : (HasClearWallSegment(startX, startZ, wx, wz) &&
                               GroundTraversal.IsTerrainStepPassable(_state.Terrain, startX, startZ, wx, wz, mobility));
                        if (!canReachNb)
                        {
                            continue;
                        }

                        float d2 = (wx - startX) * (wx - startX) + (wz - startZ) * (wz - startZ);
                        if (preferredCompId > 0 && compIds[nb] == preferredCompId)
                        {
                            if (d2 < bestPreferredDistSq || (d2 == bestPreferredDistSq && nb < bestPreferredCell))
                            {
                                bestPreferredDistSq = d2;
                                bestPreferredCell = nb;
                            }
                        }
                        if (d2 < bestAnyDistSq || (d2 == bestAnyDistSq && nb < bestAnyCell))
                        {
                            bestAnyDistSq = d2;
                            bestAnyCell = nb;
                        }
                    }
                    else if (d < 4)
                    {
                        bfsQueue[tail++] = nb;
                    }
                }
            }

            foundCell = bestPreferredCell >= 0 ? bestPreferredCell : bestAnyCell;
            return foundCell >= 0;
        }

        private bool TrySnapGoalInComponent(
            float goalX,
            float goalZ,
            int originCell,
            int mobilityIndex,
            int requiredCompId,
            int maxRadiusCells,
            bool requireInsideSafeRing,
            out int foundCell)
        {
            int[] compIds = _componentId[mobilityIndex];

            // Passable goals in another disconnected component must fail cleanly rather than snapping across walls.
            if (_openMask[originCell] != 0)
            {
                if (compIds[originCell] == requiredCompId)
                {
                    foundCell = originCell;
                    return true;
                }
                foundCell = -1;
                return false;
            }

            int ox = originCell % GridRes;
            int oz = originCell / GridRes;
            int side = maxRadiusCells * 2 + 1;
            int patchCount = side * side;
            Span<bool> visited = stackalloc bool[patchCount];
            Span<int> bfsQueue = stackalloc int[patchCount];
            int head = 0;
            int tail = 0;

            visited[maxRadiusCells * side + maxRadiusCells] = true;
            bfsQueue[tail++] = originCell;

            int bestCell = -1;
            float bestDistSq = float.PositiveInfinity;

            while (head < tail)
            {
                int cur = bfsQueue[head++];
                int cx = cur % GridRes;
                int cz = cur / GridRes;
                int maxD = cur == originCell ? 8 : 4;

                for (int d = 0; d < maxD; d++)
                {
                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                    {
                        continue;
                    }
                    int lx = nx - ox + maxRadiusCells;
                    int lz = nz - oz + maxRadiusCells;
                    if ((uint)lx >= (uint)side || (uint)lz >= (uint)side)
                    {
                        continue;
                    }
                    int localIdx = lz * side + lx;
                    if (visited[localIdx])
                    {
                        continue;
                    }
                    visited[localIdx] = true;

                    int nb = nz * GridRes + nx;
                    if (_openMask[nb] != 0)
                    {
                        if (compIds[nb] != requiredCompId)
                        {
                            continue;
                        }

                        CellToWorld(nb, out float wx, out float wz);
                        if (requireInsideSafeRing && _state.Spectators.OutsideDistance(wx, wz) > 0f)
                        {
                            continue;
                        }

                        float d2 = (wx - goalX) * (wx - goalX) + (wz - goalZ) * (wz - goalZ);
                        if (d2 < bestDistSq || (d2 == bestDistSq && nb < bestCell))
                        {
                            bestDistSq = d2;
                            bestCell = nb;
                        }
                    }
                    else if (d < 4)
                    {
                        bfsQueue[tail++] = nb;
                    }
                }
            }

            foundCell = bestCell;
            return foundCell >= 0;
        }

        private bool TryFindNearestCellInComponent(
            int originCell,
            int mobilityIndex,
            int requiredCompId,
            int maxRadiusCells,
            out int foundCell)
        {
            int[] compIds = _componentId[mobilityIndex];
            int ox = originCell % GridRes;
            int oz = originCell / GridRes;

            if (_openMask[originCell] != 0 &&
                (requiredCompId == 0 || compIds[originCell] == requiredCompId))
            {
                foundCell = originCell;
                return true;
            }

            int bestCell = -1;
            int bestDistSq = int.MaxValue;

            for (int r = 1; r <= maxRadiusCells; r++)
            {
                int minX = Math.Max(0, ox - r);
                int maxX = Math.Min(GridRes - 1, ox + r);
                int minZ = Math.Max(0, oz - r);
                int maxZ = Math.Min(GridRes - 1, oz + r);

                for (int gz = minZ; gz <= maxZ; gz++)
                {
                    int dz = gz - oz;
                    int row = gz * GridRes;
                    for (int gx = minX; gx <= maxX; gx++)
                    {
                        if (Math.Abs(gx - ox) != r && Math.Abs(dz) != r)
                        {
                            continue;
                        }
                        int idx = row + gx;
                        if (_openMask[idx] == 0)
                        {
                            continue;
                        }
                        if (requiredCompId != 0 && compIds[idx] != requiredCompId)
                        {
                            continue;
                        }

                        int d2 = (gx - ox) * (gx - ox) + dz * dz;
                        if (d2 < bestDistSq || (d2 == bestDistSq && idx < bestCell))
                        {
                            bestDistSq = d2;
                            bestCell = idx;
                        }
                    }
                }

                if (bestCell >= 0)
                {
                    foundCell = bestCell;
                    return true;
                }
            }

            foundCell = -1;
            return false;
        }

        private float OctileHeuristicGrid(int ax, int az, int bx, int bz)
        {
            int dx = Math.Abs(ax - bx);
            int dz = Math.Abs(az - bz);
            int minD = dx < dz ? dx : dz;
            int maxD = dx > dz ? dx : dz;
            return CellSizeMeters * (maxD + HeuristicDiagDelta * minD);
        }

        public float OctileHeuristicMeters(int cellA, int cellB)
        {
            int ax = cellA % GridRes;
            int az = cellA / GridRes;
            int bx = cellB % GridRes;
            int bz = cellB / GridRes;
            int dx = Math.Abs(ax - bx);
            int dz = Math.Abs(az - bz);
            int minD = dx < dz ? dx : dz;
            int maxD = dx > dz ? dx : dz;
            return CellSizeMeters * (maxD + HeuristicDiagDelta * minD);
        }

        public int PreparePenaltyOverlay(NavAStarScratch scratch, ReadOnlySpan<(int Cell, float Penalty)> penalties)
        {
            if (penalties.IsEmpty)
            {
                return 0;
            }
            scratch.EnsureCapacity(CellCount);
            int penaltyGen = scratch.NextPenaltyGeneration();
            for (int i = 0; i < penalties.Length; i++)
            {
                int pCell = penalties[i].Cell;
                if ((uint)pCell >= (uint)CellCount) continue;
                if (scratch.PenaltyStamp[pCell] == penaltyGen)
                {
                    scratch.PenaltyCost[pCell] = MathF.Max(scratch.PenaltyCost[pCell], penalties[i].Penalty);
                }
                else
                {
                    scratch.PenaltyStamp[pCell] = penaltyGen;
                    scratch.PenaltyCost[pCell] = penalties[i].Penalty;
                }
            }
            return penaltyGen;
        }

        public bool HasClearLineOfTravel(
            float x0,
            float z0,
            float x1,
            float z1,
            MobilityKind mobility,
            NavAStarScratch? scratch = null,
            int penaltyGen = 0)
        {
            int m = MobilityToIndex(mobility);
            if (m < 0)
            {
                return false;
            }

            float dx = x1 - x0;
            float dz = z1 - z0;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist <= 1e-3f)
            {
                int c = WorldToCellIndex(x0, z0);
                return _openMask[c] != 0 && GroundTraversal.IsOpen(_state, x0, z0);
            }

            int startCell = WorldToCellIndex(x0, z0);
            if (_openMask[startCell] == 0)
            {
                return false;
            }
            int targetCell = WorldToCellIndex(x1, z1);
            if (startCell == targetCell)
            {
                return GroundTraversal.IsStepPassable(_state, x0, z0, x1, z1, mobility);
            }

            int steps = Math.Max(1, (int)MathF.Ceiling(dist / (CellSizeMeters * 0.45f)));
            int prevCell = startCell;
            int prevGx = prevCell % GridRes;
            int prevGz = prevCell / GridRes;
            bool checkedInitialSubCell = false;
            for (int i = 1; i <= steps; i++)
            {
                float t = i / (float)steps;
                int cell = WorldToCellIndex(x0 + dx * t, z0 + dz * t);
                if (cell == prevCell || (cell == startCell && cell != targetCell))
                {
                    continue;
                }

                int gx = cell % GridRes;
                int gz = cell / GridRes;
                int stepDx = gx - prevGx;
                int stepDz = gz - prevGz;
                int dir = OffsetToDir(stepDx, stepDz);
                if (dir >= 0)
                {
                    if (!IsEdgePassableInternal(prevCell, dir, m))
                    {
                        return false;
                    }
                    if (dir >= 4 && scratch is not null && penaltyGen > 0)
                    {
                        int ortho1 = prevGz * GridRes + gx;
                        int ortho2 = gz * GridRes + prevGx;
                        if (scratch.PenaltyStamp[ortho1] == penaltyGen || scratch.PenaltyStamp[ortho2] == penaltyGen)
                        {
                            return false;
                        }
                    }
                }
                else
                {
                    if (_openMask[cell] == 0)
                    {
                        return false;
                    }
                    CellToWorld(prevCell, out float pwx, out float pwz);
                    CellToWorld(cell, out float cwx, out float cwz);
                    if (!GroundTraversal.IsStepPassable(_state, pwx, pwz, cwx, cwz, mobility))
                    {
                        return false;
                    }
                }

                if (!checkedInitialSubCell)
                {
                    checkedInitialSubCell = true;
                    CellToWorld(cell, out float firstWx, out float firstWz);
                    if (!GroundTraversal.IsStepPassable(_state, x0, z0, firstWx, firstWz, mobility))
                    {
                        return false;
                    }
                }

                prevCell = cell;
                prevGx = gx;
                prevGz = gz;
                if (scratch is not null && penaltyGen > 0 && scratch.PenaltyStamp[cell] == penaltyGen)
                {
                    return false;
                }
            }

            CellToWorld(prevCell, out float lastWx, out float lastWz);
            if ((x1 - lastWx) * (x1 - lastWx) + (z1 - lastWz) * (z1 - lastWz) > 1e-4f &&
                !GroundTraversal.IsStepPassable(_state, lastWx, lastWz, x1, z1, mobility))
            {
                return false;
            }
            return true;
        }

        public bool FindPath(
            float startX,
            float startZ,
            float goalX,
            float goalZ,
            MobilityKind mobility,
            NavAStarScratch scratch,
            List<int> outPathCells,
            List<float>? outRemainingCostMeters = null,
            ReadOnlySpan<(int Cell, float Penalty)> penalties = default,
            int maxExpansions = DefaultAStarExpansionCap)
        {
            outPathCells.Clear();
            outRemainingCostMeters?.Clear();

            int m = MobilityToIndex(mobility);
            if (m < 0)
            {
                return false;
            }

            scratch.EnsureCapacity(CellCount);

            int rawStart = WorldToCellIndex(startX, startZ);
            int rawGoal = WorldToCellIndex(goalX, goalZ);
            int[] compIds = _componentId[m];
            int preferredGoalComp = _openMask[rawGoal] != 0 ? compIds[rawGoal] : 0;

            if (!TrySnapStartPassable(startX, startZ, rawStart, m, 3, requireFiniteRingCost: false, preferredGoalComp, out int startCell))
            {
                return false;
            }

            int startComp = compIds[startCell];
            if (startComp == 0)
            {
                return false;
            }

            int goalCell = rawGoal;
            if (_openMask[goalCell] == 0 || compIds[goalCell] != startComp)
            {
                bool goalInsideSafeRing = _state.Spectators.OutsideDistance(goalX, goalZ) <= 0f;
                if (!TrySnapGoalInComponent(goalX, goalZ, rawGoal, m, startComp, 4, goalInsideSafeRing, out int resolvedGoal))
                {
                    return false;
                }
                goalCell = resolvedGoal;
            }

            if (startCell == goalCell)
            {
                outPathCells.Add(startCell);
                outRemainingCostMeters?.Add(0f);
                return true;
            }

            int penaltyGen = 0;
            if (!penalties.IsEmpty)
            {
                penaltyGen = scratch.NextPenaltyGeneration();
                for (int i = 0; i < penalties.Length; i++)
                {
                    int pCell = penalties[i].Cell;
                    if ((uint)pCell >= (uint)CellCount) continue;
                    if (scratch.PenaltyStamp[pCell] == penaltyGen)
                    {
                        scratch.PenaltyCost[pCell] = MathF.Max(scratch.PenaltyCost[pCell], penalties[i].Penalty);
                    }
                    else
                    {
                        scratch.PenaltyStamp[pCell] = penaltyGen;
                        scratch.PenaltyCost[pCell] = penalties[i].Penalty;
                    }
                }
            }

            uint gen = scratch.NextGeneration();
            uint openState = gen << 1;
            uint closedState = openState | 1u;

            var nodeState = scratch.NodeState;
            var gScore = scratch.GScore;
            var parent = scratch.Parent;
            var heap = scratch.Heap;
            heap.Clear();

            int goalGx = goalCell % GridRes;
            int goalGz = goalCell / GridRes;

            nodeState[startCell] = openState;
            gScore[startCell] = 0f;
            parent[startCell] = -1;
            float startH = OctileHeuristicGrid(startCell % GridRes, startCell / GridRes, goalGx, goalGz);
            heap.Push(startH, startCell);

            int bestFallbackCell = startCell;
            float bestFallbackH = startH;
            float bestFallbackG = 0f;
            bool reachedGoal = false;
            int expansions = 0;

            while (heap.Count > 0 && expansions < maxExpansions)
            {
                var (_, cur) = heap.Pop();
                if (nodeState[cur] == closedState)
                {
                    continue;
                }
                nodeState[cur] = closedState;
                expansions++;

                if (cur == goalCell)
                {
                    reachedGoal = true;
                    break;
                }

                int cx = cur % GridRes;
                int cz = cur / GridRes;
                float curH = OctileHeuristicGrid(cx, cz, goalGx, goalGz);
                float curG = gScore[cur];
                if (cur != startCell &&
                    (curH < bestFallbackH ||
                     (curH == bestFallbackH && (curG < bestFallbackG || (curG == bestFallbackG && cur < bestFallbackCell)))))
                {
                    bestFallbackH = curH;
                    bestFallbackG = curG;
                    bestFallbackCell = cur;
                }

                float hCur = _cellHeight[cur];

                for (int d = 0; d < 8; d++)
                {
                    if (!IsEdgePassableInternal(cur, d, m))
                    {
                        continue;
                    }

                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    int nb = nz * GridRes + nx;
                    if (nodeState[nb] == closedState)
                    {
                        continue;
                    }

                    float baseDist = d < 4 ? CellSizeMeters : DiagMeters;
                    float penalty = penaltyGen > 0 && scratch.PenaltyStamp[nb] == penaltyGen
                        ? scratch.PenaltyCost[nb]
                        : 0f;
                    float edgeCost = baseDist + MathF.Abs(_cellHeight[nb] - hCur) + penalty;
                    float tentativeG = curG + edgeCost;

                    if (nodeState[nb] != openState || tentativeG < gScore[nb])
                    {
                        nodeState[nb] = openState;
                        gScore[nb] = tentativeG;
                        parent[nb] = cur;
                        float f = tentativeG + OctileHeuristicGrid(nx, nz, goalGx, goalGz);
                        heap.Push(f, nb);
                    }
                }
            }

            int endCell = reachedGoal ? goalCell : bestFallbackCell;
            if (endCell < 0 || (!reachedGoal && endCell == startCell))
            {
                return false;
            }

            float tailHeuristic = reachedGoal ? 0f : OctileHeuristicMeters(endCell, goalCell);
            float endG = gScore[endCell];

            var revPath = scratch.ReversePath;
            var revG = scratch.ReverseG;
            revPath.Clear();
            revG.Clear();

            int trace = endCell;
            while (trace >= 0)
            {
                revPath.Add(trace);
                revG.Add(gScore[trace]);
                if (trace == startCell)
                {
                    break;
                }
                trace = parent[trace];
            }

            for (int i = revPath.Count - 1; i >= 0; i--)
            {
                outPathCells.Add(revPath[i]);
                if (outRemainingCostMeters is not null)
                {
                    outRemainingCostMeters.Add((endG - revG[i]) + tailHeuristic);
                }
            }

            return outPathCells.Count > 0;
        }

        public bool TraceRingPath(
            float startX,
            float startZ,
            MobilityKind mobility,
            NavAStarScratch scratch,
            List<int> outPathCells,
            List<float>? outRemainingCostMeters = null,
            ReadOnlySpan<(int Cell, float Penalty)> penalties = default,
            int maxTraceCells = 36)
        {
            outPathCells.Clear();
            outRemainingCostMeters?.Clear();

            int m = MobilityToIndex(mobility);
            if (m < 0)
            {
                return false;
            }

            int rawStart = WorldToCellIndex(startX, startZ);
            if (!TrySnapStartPassable(startX, startZ, rawStart, m, 4, requireFiniteRingCost: true, preferredCompId: 0, out int startCell))
            {
                return false;
            }

            int[] compIds = _componentId[m];
            int startComp = compIds[startCell];
            var ringCost = _ringCost[m];
            var ringDir = _ringDir[m];

            if (ringCost[startCell] <= 0f)
            {
                outPathCells.Add(startCell);
                outRemainingCostMeters?.Add(0f);
                return true;
            }

            scratch.EnsureCapacity(CellCount);
            int penaltyGen = 0;
            if (!penalties.IsEmpty)
            {
                penaltyGen = scratch.NextPenaltyGeneration();
                for (int i = 0; i < penalties.Length; i++)
                {
                    int pCell = penalties[i].Cell;
                    if ((uint)pCell >= (uint)CellCount) continue;
                    if (scratch.PenaltyStamp[pCell] == penaltyGen)
                    {
                        scratch.PenaltyCost[pCell] = MathF.Max(scratch.PenaltyCost[pCell], penalties[i].Penalty);
                    }
                    else
                    {
                        scratch.PenaltyStamp[pCell] = penaltyGen;
                        scratch.PenaltyCost[pCell] = penalties[i].Penalty;
                    }
                }
            }

            int cur = startCell;
            bool hitPenalty = false;
            int firstPenalizedIndex = -1;
            bool hitImpassableDuringRebuild = false;
            int blockedCur = -1;

            for (int step = 0; step < maxTraceCells; step++)
            {
                outPathCells.Add(cur);
                outRemainingCostMeters?.Add(ringCost[cur]);

                if (penaltyGen > 0 && scratch.PenaltyStamp[cur] == penaltyGen && step > 0)
                {
                    if (!hitPenalty)
                    {
                        hitPenalty = true;
                        firstPenalizedIndex = step;
                    }
                }

                sbyte dir = ringDir[cur];
                if (dir < 0)
                {
                    break;
                }

                int cx = cur % GridRes;
                int cz = cur / GridRes;
                int nx = cx + Dx[dir];
                int nz = cz + Dz[dir];
                if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                {
                    break;
                }
                int next = nz * GridRes + nx;
                if (ringCost[next] >= ringCost[cur])
                {
                    break;
                }

                bool nextPassable = IsEdgePassableInternal(cur, dir, m);
                if (!nextPassable)
                {
                    hitImpassableDuringRebuild = true;
                    blockedCur = next;
                    break;
                }

                cur = next;
            }

            // If an obstacle along the ring gradient was penalized or newly became impassable during a rebuild,
            // route locally via A* to a downstream passable, unpenalized cell on the ring path.
            if (hitImpassableDuringRebuild || (hitPenalty && firstPenalizedIndex >= 0 && firstPenalizedIndex < 12))
            {
                int targetCell = -1;
                if (hitImpassableDuringRebuild)
                {
                    int scan = blockedCur;
                    for (int s = 0; s < 24 && scan >= 0; s++)
                    {
                        if (_openMask[scan] != 0 &&
                            compIds[scan] == startComp &&
                            (penaltyGen == 0 || scratch.PenaltyStamp[scan] != penaltyGen))
                        {
                            targetCell = scan;
                            if (s >= 2)
                            {
                                break;
                            }
                        }

                        sbyte sDir = ringDir[scan];
                        if (sDir < 0)
                        {
                            break;
                        }
                        int sx = scan % GridRes + Dx[sDir];
                        int sz = scan / GridRes + Dz[sDir];
                        if ((uint)sx >= (uint)GridRes || (uint)sz >= (uint)GridRes)
                        {
                            break;
                        }
                        int sNext = sz * GridRes + sx;
                        if (ringCost[sNext] >= ringCost[scan])
                        {
                            break;
                        }
                        scan = sNext;
                    }
                }
                else
                {
                    for (int i = firstPenalizedIndex + 1; i < outPathCells.Count; i++)
                    {
                        int cand = outPathCells[i];
                        if (compIds[cand] == startComp && scratch.PenaltyStamp[cand] != penaltyGen)
                        {
                            targetCell = cand;
                            if (i >= firstPenalizedIndex + 4)
                            {
                                break;
                            }
                        }
                    }
                }

                if (targetCell < 0)
                {
                    int centerCell = WorldToCellIndex(_finalCenterX, _finalCenterZ);
                    if (TryFindNearestCellInComponent(centerCell, m, startComp, 24, out int resolvedCenter))
                    {
                        targetCell = resolvedCenter;
                    }
                }

                if (targetCell >= 0)
                {
                    CellToWorld(targetCell, out float tx, out float tz);
                    float targetRingRem = ringCost[targetCell];
                    var detourCells = scratch.DetourCells;
                    var detourCosts = outRemainingCostMeters is not null ? scratch.DetourCosts : null;
                    if (FindPath(startX, startZ, tx, tz, mobility, scratch, detourCells, detourCosts, penalties, maxExpansions: 2500))
                    {
                        outPathCells.Clear();
                        outPathCells.AddRange(detourCells);
                        if (outRemainingCostMeters is not null && detourCosts is not null)
                        {
                            outRemainingCostMeters.Clear();
                            float addCost = float.IsInfinity(targetRingRem) ? 0f : targetRingRem;
                            for (int i = 0; i < detourCosts.Count; i++)
                            {
                                outRemainingCostMeters.Add(detourCosts[i] + addCost);
                            }
                        }
                        return true;
                    }
                }
            }

            return outPathCells.Count > 0;
        }
    }
}
