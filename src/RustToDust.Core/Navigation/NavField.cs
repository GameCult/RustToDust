using System;
using System.Collections.Generic;
using System.Diagnostics;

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
        public const float CellSizeMeters = GroundTraversal.StencilSpanMeters; // 8m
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

        private readonly MatchState _state;
        private readonly float _halfExtent;
        private float _finalCenterX;
        private float _finalCenterZ;
        private float _finalRadius;

        private readonly byte[] _passableMask;
        private readonly byte[] _giantComponentMask;
        private readonly int[][] _componentId;
        private readonly int[] _nextComponentId;
        private readonly int[] _bfsQueue;
        private readonly float[] _slope;

        private float[][] _ringCost;
        private sbyte[][] _ringDir;

        private float[][]? _backRingCost;
        private sbyte[][]? _backRingDir;
        private NavMinHeap? _rebuildHeap;
        private bool _rebuildActive;
        private bool _rebuildQueued;
        private int _rebuildClass;
        private bool _rebuildClassSeeded;

        private readonly int[] _lastTileColVersions;
        private readonly bool[] _isCellDirty;
        private readonly List<int> _dirtyCells = new(256);

        public NavField(MatchState state, bool buildRingField = true)
        {
            ArgumentNullException.ThrowIfNull(state);

            long t0 = Stopwatch.GetTimestamp();

            _state = state;
            _halfExtent = state.Terrain.MapHalfExtent;
            GridRes = (int)MathF.Ceiling((_halfExtent * 2f) / CellSizeMeters);
            CellCount = GridRes * GridRes;

            _passableMask = new byte[CellCount];
            _giantComponentMask = new byte[CellCount];
            _componentId = new int[GroundMobilityCount][];
            _nextComponentId = new int[GroundMobilityCount];
            _bfsQueue = new int[CellCount];
            for (int m = 0; m < GroundMobilityCount; m++)
            {
                _componentId[m] = new int[CellCount];
            }
            _slope = new float[CellCount];
            _isCellDirty = new bool[CellCount];

            for (int i = 0; i < CellCount; i++)
            {
                SampleCell(state, i);
            }

            ComputeAllComponents();

            _ringCost = new float[GroundMobilityCount][];
            _ringDir = new sbyte[GroundMobilityCount][];
            for (int m = 0; m < GroundMobilityCount; m++)
            {
                _ringCost[m] = new float[CellCount];
                _ringDir[m] = new sbyte[CellCount];
            }

            if (state.SionCity is { } city)
            {
                var vers = city.TileColVersions;
                _lastTileColVersions = new int[vers.Length];
                Array.Copy(vers, _lastTileColVersions, vers.Length);
            }
            else
            {
                _lastTileColVersions = Array.Empty<int>();
            }

            Version = 1;

            if (buildRingField)
            {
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
            ResampleDirtyAndTileColChanges(state, out int recomputeMask);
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

        private void ComputeComponentsForMobility(int m)
        {
            var compIds = _componentId[m];
            Array.Clear(compIds);
            var queue = _bfsQueue;

            byte bit = (byte)(1 << m);
            byte invBit = (byte)~bit;
            if (m <= 1)
            {
                for (int i = 0; i < CellCount; i++)
                {
                    _giantComponentMask[i] &= invBit;
                }
            }

            int nextCompId = 1;
            int bestCompId = 0;
            int bestSize = 0;

            for (int start = 0; start < CellCount; start++)
            {
                if ((_passableMask[start] & bit) == 0 || compIds[start] != 0)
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
                    int cx = cur % GridRes;
                    int cz = cur / GridRes;
                    for (int d = 0; d < 4; d++)
                    {
                        int nx = cx + Dx[d];
                        int nz = cz + Dz[d];
                        if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                        {
                            continue;
                        }
                        int nb = nz * GridRes + nx;
                        if ((_passableMask[nb] & bit) != 0 && compIds[nb] == 0)
                        {
                            compIds[nb] = compId;
                            queue[tail++] = nb;
                        }
                    }
                }

                if (tail > bestSize)
                {
                    bestSize = tail;
                    bestCompId = compId;
                }
            }

            _nextComponentId[m] = nextCompId;

            if (m <= 1 && bestCompId > 0)
            {
                for (int i = 0; i < CellCount; i++)
                {
                    if (compIds[i] == bestCompId)
                    {
                        _giantComponentMask[i] |= bit;
                    }
                }
            }
        }

        public bool IsInGiantComponent(int cellIdx, MobilityKind mobility)
        {
            int m = MobilityToIndex(mobility);
            if (m < 0 || m > 1 || (uint)cellIdx >= (uint)CellCount)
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
            if (m < 0 || m > 1 || !float.IsFinite(centerX) || !float.IsFinite(centerZ) || radiusMeters <= 0f)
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
            return (_passableMask[cellIdx] & (1 << m)) != 0;
        }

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

        public void Refresh(MatchState state, int maxRebuildPopsPerTick = DefaultRebuildPopsPerTick)
        {
            ArgumentNullException.ThrowIfNull(state);
            long t0 = Stopwatch.GetTimestamp();
            LastRefreshResampledCells = 0;

            int resampled = ResampleDirtyAndTileColChanges(state, out int recomputeMask);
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

            if (resampled > 0)
            {
                LastRefreshResampledCells = resampled;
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

            if (_rebuildActive)
            {
                StepRingRebuild(maxRebuildPopsPerTick);
            }

            LastRefreshMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
        }

        private int ResampleDirtyAndTileColChanges(MatchState state, out int recomputeComponentMask)
        {
            recomputeComponentMask = 0;
            if (state.SionCity is { } city && _lastTileColVersions.Length > 0)
            {
                var curVers = city.TileColVersions;
                int count = Math.Min(curVers.Length, _lastTileColVersions.Length);
                const float tileSize = SionCityCatalog.TileSizeMeters;
                const int tileGrid = SionCityCatalog.TileGrid;
                const float pad = GroundTraversal.ObstaclePadMeters + CellSizeMeters;
                for (int t = 0; t < count; t++)
                {
                    int cur = curVers[t];
                    if (cur != _lastTileColVersions[t])
                    {
                        _lastTileColVersions[t] = cur;
                        int tx = t % tileGrid;
                        int tz = t / tileGrid;
                        float minX = -_halfExtent + tx * tileSize - pad;
                        float maxX = -_halfExtent + (tx + 1) * tileSize + pad;
                        float minZ = -_halfExtent + tz * tileSize - pad;
                        float maxZ = -_halfExtent + (tz + 1) * tileSize + pad;
                        MarkRectDirty(minX, minZ, maxX, maxZ);
                    }
                }
            }

            int n = _dirtyCells.Count;
            if (n > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    int idx = _dirtyCells[i];
                    _isCellDirty[idx] = false;
                    byte oldMask = _passableMask[idx];
                    SampleCell(state, idx);
                    byte newMask = _passableMask[idx];
                    if (oldMask != newMask)
                    {
                        recomputeComponentMask |= UpdateComponentOnCellFlip(idx, oldMask, newMask);
                    }
                }
                _dirtyCells.Clear();
            }
            return n;
        }

        private int UpdateComponentOnCellFlip(int idx, byte oldMask, byte newMask)
        {
            int recomputeMask = 0;
            int cx = idx % GridRes;
            int cz = idx / GridRes;

            for (int m = 0; m < GroundMobilityCount; m++)
            {
                byte bit = (byte)(1 << m);
                bool wasPass = (oldMask & bit) != 0;
                bool isPass = (newMask & bit) != 0;
                if (wasPass == isPass)
                {
                    continue;
                }

                var compIds = _componentId[m];
                if (!wasPass && isPass)
                {
                    int commonComp = 0;
                    bool multipleComps = false;
                    for (int d = 0; d < 4; d++)
                    {
                        int nx = cx + Dx[d];
                        int nz = cz + Dz[d];
                        if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                        {
                            continue;
                        }
                        int nb = nz * GridRes + nx;
                        if ((_passableMask[nb] & bit) != 0)
                        {
                            int c = compIds[nb];
                            if (c == 0)
                            {
                                multipleComps = true;
                                break;
                            }
                            if (commonComp == 0)
                            {
                                commonComp = c;
                            }
                            else if (commonComp != c)
                            {
                                multipleComps = true;
                                break;
                            }
                        }
                    }

                    if (multipleComps)
                    {
                        recomputeMask |= bit;
                    }
                    else if (commonComp != 0)
                    {
                        compIds[idx] = commonComp;
                    }
                    else
                    {
                        compIds[idx] = _nextComponentId[m]++;
                    }
                }
                else
                {
                    compIds[idx] = 0;
                    if (!ArePassableNeighborsConnectedIn3x3(cx, cz, bit))
                    {
                        recomputeMask |= bit;
                    }
                }
            }

            return recomputeMask;
        }

        private bool ArePassableNeighborsConnectedIn3x3(int cx, int cz, byte bit)
        {
            // Collect 4-neighbors of (cx, cz) inside the 3x3 local patch (indexed 0..8, center=4 excluded)
            int neighborMask = 0;
            int startLocal = -1;
            for (int d = 0; d < 4; d++)
            {
                int nx = cx + Dx[d];
                int nz = cz + Dz[d];
                if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                {
                    continue;
                }
                int nb = nz * GridRes + nx;
                if ((_passableMask[nb] & bit) != 0)
                {
                    int localIdx = (1 + Dz[d]) * 3 + (1 + Dx[d]);
                    neighborMask |= 1 << localIdx;
                    if (startLocal < 0)
                    {
                        startLocal = localIdx;
                    }
                }
            }

            // 0 or 1 passable 4-neighbors cannot split a component
            if (startLocal < 0 || (neighborMask & (neighborMask - 1)) == 0)
            {
                return true;
            }

            int visited = (1 << 4) | (1 << startLocal);
            Span<int> stack = stackalloc int[9];
            int sp = 0;
            stack[sp++] = startLocal;

            while (sp > 0)
            {
                int cur = stack[--sp];
                int lx = cur % 3;
                int lz = cur / 3;
                for (int d = 0; d < 4; d++)
                {
                    int nlx = lx + Dx[d];
                    int nlz = lz + Dz[d];
                    if ((uint)nlx >= 3u || (uint)nlz >= 3u)
                    {
                        continue;
                    }
                    int nLocal = nlz * 3 + nlx;
                    if ((visited & (1 << nLocal)) != 0)
                    {
                        continue;
                    }
                    int gx = cx + (nlx - 1);
                    int gz = cz + (nlz - 1);
                    if ((uint)gx >= (uint)GridRes || (uint)gz >= (uint)GridRes)
                    {
                        continue;
                    }
                    if ((_passableMask[gz * GridRes + gx] & bit) != 0)
                    {
                        visited |= 1 << nLocal;
                        stack[sp++] = nLocal;
                    }
                }
            }

            return (visited & neighborMask) == neighborMask;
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

        private void SampleCell(MatchState state, int cellIdx)
        {
            CellToWorld(cellIdx, out float wx, out float wz);
            if (!GroundTraversal.TrySampleTraversableSlope(state, wx, wz, out float slope))
            {
                _passableMask[cellIdx] = 0;
                _slope[cellIdx] = float.PositiveInfinity;
                return;
            }

            byte mask = 0;
            if (slope <= GroundTraversal.MaxSlopeFor(MobilityKind.Wheeled)) mask |= 1 << 0;
            if (slope <= GroundTraversal.MaxSlopeFor(MobilityKind.Tracked)) mask |= 1 << 1;
            if (slope <= GroundTraversal.MaxSlopeFor(MobilityKind.Walker)) mask |= 1 << 2;
            _passableMask[cellIdx] = mask;
            _slope[cellIdx] = slope;
        }

        private void SeedRingDijkstra(int mobilityIndex, float[] cost, sbyte[] dir, NavMinHeap heap)
        {
            Array.Fill(cost, float.PositiveInfinity);
            Array.Fill(dir, (sbyte)-1);
            heap.Clear();

            byte bit = (byte)(1 << mobilityIndex);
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
                    if ((_passableMask[idx] & bit) != 0)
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
            byte bit = (byte)(1 << mobilityIndex);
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
                float slopeCur = _slope[cur];

                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                    {
                        continue;
                    }

                    int nb = nz * GridRes + nx;
                    if ((_passableMask[nb] & bit) == 0)
                    {
                        continue;
                    }

                    if (d >= 4)
                    {
                        if ((_passableMask[cz * GridRes + nx] & bit) == 0 ||
                            (_passableMask[nz * GridRes + cx] & bit) == 0)
                        {
                            continue;
                        }
                    }

                    float baseDist = d < 4 ? CellSizeMeters : DiagMeters;
                    float edgeCost = baseDist * (1f + 0.5f * (slopeCur + _slope[nb]));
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
                if (_state.IsSolidBuildingAtXz(px, pz, wallPad) ||
                    _state.IsNearCoverBox(px, pz, wallPad))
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
            byte bit = (byte)(1 << mobilityIndex);
            float[]? ringCosts = requireFiniteRingCost ? _ringCost[mobilityIndex] : null;
            int[] compIds = _componentId[mobilityIndex];

            if ((_passableMask[originCell] & bit) != 0 &&
                (ringCosts is null || !float.IsInfinity(ringCosts[originCell])))
            {
                foundCell = originCell;
                return true;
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
                    if ((_passableMask[nb] & bit) != 0)
                    {
                        if (ringCosts is not null && float.IsInfinity(ringCosts[nb]))
                        {
                            continue;
                        }

                        CellToWorld(nb, out float wx, out float wz);
                        if (!HasClearWallSegment(startX, startZ, wx, wz))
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
            byte bit = (byte)(1 << mobilityIndex);
            int[] compIds = _componentId[mobilityIndex];

            // Passable goals in another disconnected component must fail cleanly rather than snapping across walls.
            if ((_passableMask[originCell] & bit) != 0)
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
                    if ((_passableMask[nb] & bit) != 0)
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
            byte bit = (byte)(1 << mobilityIndex);
            int[] compIds = _componentId[mobilityIndex];
            int ox = originCell % GridRes;
            int oz = originCell / GridRes;

            if ((_passableMask[originCell] & bit) != 0 &&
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
                        if ((_passableMask[idx] & bit) == 0)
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
            byte bit = (byte)(1 << m);

            float dx = x1 - x0;
            float dz = z1 - z0;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist <= 1e-3f)
            {
                int c = WorldToCellIndex(x0, z0);
                return (_passableMask[c] & bit) != 0;
            }

            int startCell = WorldToCellIndex(x0, z0);
            int targetCell = WorldToCellIndex(x1, z1);
            int steps = Math.Max(1, (int)MathF.Ceiling(dist / (CellSizeMeters * 0.45f)));
            int prevCell = startCell;
            int prevGx = prevCell % GridRes;
            int prevGz = prevCell / GridRes;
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
                if (gx != prevGx && gz != prevGz)
                {
                    int ortho1 = prevGz * GridRes + gx;
                    int ortho2 = gz * GridRes + prevGx;
                    if ((_passableMask[ortho1] & bit) == 0 ||
                        (_passableMask[ortho2] & bit) == 0)
                    {
                        return false;
                    }
                    if (scratch is not null && penaltyGen > 0 &&
                        (scratch.PenaltyStamp[ortho1] == penaltyGen || scratch.PenaltyStamp[ortho2] == penaltyGen))
                    {
                        return false;
                    }
                }

                prevCell = cell;
                prevGx = gx;
                prevGz = gz;
                if ((_passableMask[cell] & bit) == 0)
                {
                    return false;
                }
                if (scratch is not null && penaltyGen > 0 && scratch.PenaltyStamp[cell] == penaltyGen)
                {
                    return false;
                }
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
            byte bit = (byte)(1 << m);

            int rawStart = WorldToCellIndex(startX, startZ);
            int rawGoal = WorldToCellIndex(goalX, goalZ);
            int[] compIds = _componentId[m];
            int preferredGoalComp = (_passableMask[rawGoal] & bit) != 0 ? compIds[rawGoal] : 0;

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
            if ((_passableMask[goalCell] & bit) == 0 || compIds[goalCell] != startComp)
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

                float slopeCur = _slope[cur];

                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + Dx[d];
                    int nz = cz + Dz[d];
                    if ((uint)nx >= (uint)GridRes || (uint)nz >= (uint)GridRes)
                    {
                        continue;
                    }

                    int nb = nz * GridRes + nx;
                    if ((_passableMask[nb] & bit) == 0)
                    {
                        continue;
                    }
                    if (nodeState[nb] == closedState)
                    {
                        continue;
                    }

                    if (d >= 4)
                    {
                        if ((_passableMask[cz * GridRes + nx] & bit) == 0 ||
                            (_passableMask[nz * GridRes + cx] & bit) == 0)
                        {
                            continue;
                        }
                    }

                    float baseDist = d < 4 ? CellSizeMeters : DiagMeters;
                    float penalty = penaltyGen > 0 && scratch.PenaltyStamp[nb] == penaltyGen
                        ? scratch.PenaltyCost[nb]
                        : 0f;
                    float edgeCost = baseDist * (1f + 0.5f * (slopeCur + _slope[nb])) + penalty;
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

            byte bit = (byte)(1 << m);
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

                bool nextPassable = (_passableMask[next] & bit) != 0 &&
                    (dir < 4 || ((_passableMask[cz * GridRes + nx] & bit) != 0 && (_passableMask[nz * GridRes + cx] & bit) != 0));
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
                        if ((_passableMask[scan] & bit) != 0 &&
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
