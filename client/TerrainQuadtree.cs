using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Client;

/// <summary>
/// Pure-C# unified CDLOD quadtree builder, 2:1 edge balancer, LOD assignment, and
/// power-of-2 T-junction edge-snap solver shared by <see cref="TerrainRenderer"/> and tests.
/// </summary>
public sealed class TerrainQuadtree
{
    public sealed class QuadNode
    {
        public float OriginX;
        public float OriginZ;
        public float Size;
        public int Depth;
        public bool IsInPlayableArena;
        public bool IsLeaf;
        public float TileQuads;
        public float MorphStart;
        public float MorphInvRange;
        public int EdgeSnapCode;
        public float NqLeft;
        public float NqRight;
        public float NqTop;
        public float NqBottom;
        public bool Visible;
        public QuadNode? C00;
        public QuadNode? C10;
        public QuadNode? C01;
        public QuadNode? C11;
    }

    private readonly List<QuadNode> _nodePool = new(1024);
    private int _nodePoolCursor;
    private QuadNode? _quadRoot;
    private readonly List<QuadNode> _leaves = new(512);
    private readonly List<QuadNode> _balanceScratch = new(256);

    private float _rootSizeMeters;
    private float _arenaHalfExtent;
    private float _tileSize;
    private int _maxDepth;

    public IReadOnlyList<QuadNode> Leaves => _leaves;

    public void Rebuild(
        float camX,
        float camZ,
        float rootSizeMeters,
        float arenaHalfExtent,
        float tileSize,
        int maxDepth,
        ReadOnlySpan<float> playableTileRelief = default,
        int playableGridCount = 0)
    {
        _rootSizeMeters = rootSizeMeters;
        _arenaHalfExtent = arenaHalfExtent;
        _tileSize = tileSize;
        _maxDepth = maxDepth;

        _nodePoolCursor = 0;
        float halfRoot = rootSizeMeters * 0.5f;
        _quadRoot = AllocNode(-halfRoot, -halfRoot, rootSizeMeters, 0);
        SubdivideRecursive(_quadRoot, camX, camZ, playableTileRelief, playableGridCount);

        _leaves.Clear();
        CollectLeaves(_quadRoot);
        SplitPlayableBuffersAroundHalfMeter(camX, camZ, playableTileRelief, playableGridCount);
        BalanceQuadtree2To1();

        // 1. Assign per-leaf mesh quad resolution & geomorph parameters
        for (int i = 0; i < _leaves.Count; i++)
        {
            var leaf = _leaves[i];
            float d = DistanceToBoxXz(camX, camZ, leaf.OriginX, leaf.OriginZ, leaf.Size);
            if (leaf.IsInPlayableArena)
            {
                bool highRelief = IsHighReliefPlayable(leaf.OriginX, leaf.OriginZ, leaf.Size, playableTileRelief, playableGridCount);
                if (leaf.Size <= _tileSize * 0.5f + 0.1f)
                {
                    if (highRelief)
                    {
                        if (d <= 90f)
                        {
                            leaf.TileQuads = 192f;
                            leaf.MorphStart = 64f;
                            leaf.MorphInvRange = 1f / 26f;
                        }
                        else if (d <= 240f)
                        {
                            leaf.TileQuads = 96f;
                            leaf.MorphStart = 180f;
                            leaf.MorphInvRange = 1f / 60f;
                        }
                        else
                        {
                            leaf.TileQuads = 48f;
                            leaf.MorphStart = 0f;
                            leaf.MorphInvRange = 0f;
                        }
                    }
                    else if (d <= 52f)
                    {
                        leaf.TileQuads = 192f;
                        leaf.MorphStart = 34f;
                        leaf.MorphInvRange = 1f / 18f;
                    }
                    else
                    {
                        leaf.TileQuads = 48f;
                        leaf.MorphStart = 0f;
                        leaf.MorphInvRange = 0f;
                    }
                }
                else if (highRelief)
                {
                    if (d <= 420f)
                    {
                        leaf.TileQuads = 96f;
                        leaf.MorphStart = 320f;
                        leaf.MorphInvRange = 1f / 100f;
                    }
                    else if (d <= 820f)
                    {
                        leaf.TileQuads = 48f;
                        leaf.MorphStart = 660f;
                        leaf.MorphInvRange = 1f / 160f;
                    }
                    else
                    {
                        leaf.TileQuads = 24f;
                        leaf.MorphStart = 0f;
                        leaf.MorphInvRange = 0f;
                    }
                }
                else if (d <= 150f)
                {
                    leaf.TileQuads = 48f;
                    leaf.MorphStart = 100f;
                    leaf.MorphInvRange = 1f / 50f;
                }
                else if (d <= 620f)
                {
                    leaf.TileQuads = 24f;
                    leaf.MorphStart = 480f;
                    leaf.MorphInvRange = 1f / 140f;
                }
                else
                {
                    leaf.TileQuads = 12f;
                    leaf.MorphStart = 0f;
                    leaf.MorphInvRange = 0f;
                }
            }
            else if (leaf.Size <= 384.1f)
            {
                if (d <= 180f)
                {
                    leaf.TileQuads = 48f;
                    leaf.MorphStart = 120f;
                    leaf.MorphInvRange = 1f / 60f;
                }
                else if (d <= 3600f)
                {
                    leaf.TileQuads = 24f;
                    leaf.MorphStart = 2800f;
                    leaf.MorphInvRange = 1f / 800f;
                }
                else
                {
                    leaf.TileQuads = 12f;
                    leaf.MorphStart = 0f;
                    leaf.MorphInvRange = 0f;
                }
            }
            else if (leaf.Size <= 768.1f)
            {
                if (d <= 2800f)
                {
                    leaf.TileQuads = 48f;
                    leaf.MorphStart = 2100f;
                    leaf.MorphInvRange = 1f / 700f;
                }
                else
                {
                    leaf.TileQuads = 24f;
                    leaf.MorphStart = 0f;
                    leaf.MorphInvRange = 0f;
                }
            }
            else if (leaf.Size <= 1536.1f)
            {
                // Exact 32 m/vertex matching SwissTopo outer_dem_tex (1537x1537 over 49.152 km)
                leaf.TileQuads = 48f;
                leaf.MorphStart = 0f;
                leaf.MorphInvRange = 0f;
            }
            else if (leaf.Size <= 3072.1f)
            {
                if (d <= 18500f)
                {
                    // Exact 32 m/vertex on Haut de Cry & Pennine/Bernese Alps skyline peaks
                    leaf.TileQuads = 96f;
                    leaf.MorphStart = 15500f;
                    leaf.MorphInvRange = 1f / 3000f;
                }
                else
                {
                    leaf.TileQuads = 48f;
                    leaf.MorphStart = 0f;
                    leaf.MorphInvRange = 0f;
                }
            }
            else
            {
                leaf.TileQuads = 96f;
                leaf.MorphStart = 0f;
                leaf.MorphInvRange = 0f;
            }
        }

        // 1b. Demand-driven 2:1 playable interior step balancer (promotes ONLY leaves directly bordering a >2x finer playable neighbor)
        BalancePlayableSteps2To1(camX, camZ);

        // 2. Compute 2:1 edge-snap codes across all leaves (both same-size and 2x size transitions)
        for (int i = 0; i < _leaves.Count; i++)
        {
            var leaf = _leaves[i];
            float midX = leaf.OriginX + leaf.Size * 0.5f;
            float midZ = leaf.OriginZ + leaf.Size * 0.5f;
            float selfStep = leaf.Size / leaf.TileQuads;

            int kLeft = ComputeEdgeSnapShift(leaf.TileQuads, selfStep, FindLeafAt(leaf.OriginX - 1f, midZ), out float nqLeft);
            int kRight = ComputeEdgeSnapShift(leaf.TileQuads, selfStep, FindLeafAt(leaf.OriginX + leaf.Size + 1f, midZ), out float nqRight);
            int kTop = ComputeEdgeSnapShift(leaf.TileQuads, selfStep, FindLeafAt(midX, leaf.OriginZ - 1f), out float nqTop);
            int kBottom = ComputeEdgeSnapShift(leaf.TileQuads, selfStep, FindLeafAt(midX, leaf.OriginZ + leaf.Size + 1f), out float nqBottom);

            leaf.EdgeSnapCode = kLeft | (kRight << 4) | (kTop << 8) | (kBottom << 12);
            leaf.NqLeft = nqLeft;
            leaf.NqRight = nqRight;
            leaf.NqTop = nqTop;
            leaf.NqBottom = nqBottom;
        }
    }

    public QuadNode? FindLeafAt(float x, float z)
    {
        float halfRoot = _rootSizeMeters * 0.5f;
        if (x < -halfRoot || x >= halfRoot || z < -halfRoot || z >= halfRoot)
        {
            return null;
        }
        QuadNode? cur = _quadRoot;
        while (cur is not null && !cur.IsLeaf)
        {
            float midX = cur.OriginX + cur.Size * 0.5f;
            float midZ = cur.OriginZ + cur.Size * 0.5f;
            bool east = x >= midX;
            bool south = z >= midZ;
            cur = (east, south) switch
            {
                (false, false) => cur.C00,
                (true, false) => cur.C10,
                (false, true) => cur.C01,
                (true, true) => cur.C11
            };
        }
        return cur;
    }

    public static float DistanceToBoxXz(float px, float pz, float ox, float oz, float size)
    {
        float cx = Math.Clamp(px, ox, ox + size);
        float cz = Math.Clamp(pz, oz, oz + size);
        float dx = px - cx;
        float dz = pz - cz;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    public static float DistanceOutsideArena(float ox, float oz, float size, float arenaHalf)
    {
        float gx = ox + size <= -arenaHalf ? -arenaHalf - (ox + size) : (ox >= arenaHalf ? ox - arenaHalf : 0f);
        float gz = oz + size <= -arenaHalf ? -arenaHalf - (oz + size) : (oz >= arenaHalf ? oz - arenaHalf : 0f);
        return MathF.Max(gx, gz);
    }

    private QuadNode AllocNode(float ox, float oz, float size, int depth)
    {
        QuadNode n;
        if (_nodePoolCursor < _nodePool.Count)
        {
            n = _nodePool[_nodePoolCursor];
        }
        else
        {
            n = new QuadNode();
            _nodePool.Add(n);
        }
        _nodePoolCursor++;
        n.OriginX = ox;
        n.OriginZ = oz;
        n.Size = size;
        n.Depth = depth;
        n.IsInPlayableArena =
            ox >= -_arenaHalfExtent - 0.1f &&
            ox + size <= _arenaHalfExtent + 0.1f &&
            oz >= -_arenaHalfExtent - 0.1f &&
            oz + size <= _arenaHalfExtent + 0.1f;
        n.IsLeaf = true;
        n.TileQuads = 24f;
        n.MorphStart = 0f;
        n.MorphInvRange = 0f;
        n.EdgeSnapCode = 0;
        n.NqLeft = n.NqRight = n.NqTop = n.NqBottom = 24f;
        n.Visible = true;
        n.C00 = n.C10 = n.C01 = n.C11 = null;
        return n;
    }

    private bool IsHighReliefPlayable(float ox, float oz, float size, ReadOnlySpan<float> tileRelief, int gridCount)
    {
        if (tileRelief.IsEmpty || gridCount <= 0 || tileRelief.Length < gridCount * gridCount)
        {
            return false;
        }
        float invTile = 1f / MathF.Max(1f, _tileSize);
        int tx0 = Math.Clamp((int)MathF.Floor((ox + _arenaHalfExtent + 0.5f) * invTile), 0, gridCount - 1);
        int tx1 = Math.Clamp((int)MathF.Floor((ox + size + _arenaHalfExtent - 0.5f) * invTile), 0, gridCount - 1);
        int tz0 = Math.Clamp((int)MathF.Floor((oz + _arenaHalfExtent + 0.5f) * invTile), 0, gridCount - 1);
        int tz1 = Math.Clamp((int)MathF.Floor((oz + size + _arenaHalfExtent - 0.5f) * invTile), 0, gridCount - 1);
        for (int tz = tz0; tz <= tz1; tz++)
        {
            int row = tz * gridCount;
            for (int tx = tx0; tx <= tx1; tx++)
            {
                if (tileRelief[row + tx] >= 22f)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private bool ShouldSubdivide(QuadNode node, float camX, float camZ, ReadOnlySpan<float> tileRelief, int gridCount)
    {
        float size = node.Size;
        if (node.Depth >= _maxDepth || size <= _tileSize * 0.5f + 0.1f)
        {
            return false;
        }

        // Any node overlapping the playable arena splits down to 192m tiles, and close/high-relief 192m tiles split to 96m sub-leaves
        bool overlapsPlayable =
            node.OriginX < _arenaHalfExtent - 0.1f &&
            node.OriginX + size > -_arenaHalfExtent + 0.1f &&
            node.OriginZ < _arenaHalfExtent - 0.1f &&
            node.OriginZ + size > -_arenaHalfExtent + 0.1f;

        if (overlapsPlayable)
        {
            if (size > _tileSize + 0.1f)
            {
                return true;
            }
            float splitDist = IsHighReliefPlayable(node.OriginX, node.OriginZ, size, tileRelief, gridCount) ? 220f : 52f;
            return DistanceToBoxXz(camX, camZ, node.OriginX, node.OriginZ, size) <= splitDist;
        }

        // Strictly outer node: NEVER subdivide down to LOD0 (192m) outside playable arena!
        float borderDist = DistanceOutsideArena(node.OriginX, node.OriginZ, size, _arenaHalfExtent);
        float minOuterSize;
        if (borderDist < 768f)
        {
            minOuterSize = 384f;
        }
        else if (borderDist < 3072f)
        {
            minOuterSize = 768f;
        }
        else if (borderDist < 8192f)
        {
            minOuterSize = 1536f;
        }
        else
        {
            minOuterSize = 3072f;
        }

        if (size <= minOuterSize + 0.1f)
        {
            return false;
        }

        // Ensure outer nodes touching the +-1536m / +-768m playable boundary are <= 384m (2:1 balance with 192m inner tiles)
        if (borderDist < 0.5f && size > 384.1f)
        {
            return true;
        }

        // Always refine >= 6144m outer nodes down to 3072m so distant Alpine ridges never collapse to 512m edges
        if (size > 3072.1f)
        {
            return true;
        }

        float dist = DistanceToBoxXz(camX, camZ, node.OriginX, node.OriginZ, size);
        return dist < size * 2.6f;
    }

    private void SplitNode(QuadNode node)
    {
        float half = node.Size * 0.5f;
        int nextDepth = node.Depth + 1;
        node.IsLeaf = false;
        node.C00 = AllocNode(node.OriginX, node.OriginZ, half, nextDepth);
        node.C10 = AllocNode(node.OriginX + half, node.OriginZ, half, nextDepth);
        node.C01 = AllocNode(node.OriginX, node.OriginZ + half, half, nextDepth);
        node.C11 = AllocNode(node.OriginX + half, node.OriginZ + half, half, nextDepth);
    }

    private void SubdivideRecursive(QuadNode node, float camX, float camZ, ReadOnlySpan<float> tileRelief, int gridCount)
    {
        if (ShouldSubdivide(node, camX, camZ, tileRelief, gridCount))
        {
            SplitNode(node);
            SubdivideRecursive(node.C00!, camX, camZ, tileRelief, gridCount);
            SubdivideRecursive(node.C10!, camX, camZ, tileRelief, gridCount);
            SubdivideRecursive(node.C01!, camX, camZ, tileRelief, gridCount);
            SubdivideRecursive(node.C11!, camX, camZ, tileRelief, gridCount);
        }
    }

    private void CollectLeaves(QuadNode? node)
    {
        if (node is null) return;
        if (node.IsLeaf)
        {
            _leaves.Add(node);
            return;
        }
        CollectLeaves(node.C00);
        CollectLeaves(node.C10);
        CollectLeaves(node.C01);
        CollectLeaves(node.C11);
    }

    private void BalanceQuadtree2To1()
    {
        for (int pass = 0; pass < 6; pass++)
        {
            _balanceScratch.Clear();
            for (int i = 0; i < _leaves.Count; i++)
            {
                var n = _leaves[i];
                if (n.Size <= _tileSize + 0.1f)
                {
                    continue;
                }

                float q1 = n.Size * 0.25f;
                float q3 = n.Size * 0.75f;
                float minAllow = n.Size * 0.45f;
                bool needsSplit = false;

                // Probe 2 quarter-points per edge so any smaller neighbor at 2:1+ triggers split
                if ((FindLeafAt(n.OriginX - 1f, n.OriginZ + q1)?.Size ?? n.Size) < minAllow ||
                    (FindLeafAt(n.OriginX - 1f, n.OriginZ + q3)?.Size ?? n.Size) < minAllow ||
                    (FindLeafAt(n.OriginX + n.Size + 1f, n.OriginZ + q1)?.Size ?? n.Size) < minAllow ||
                    (FindLeafAt(n.OriginX + n.Size + 1f, n.OriginZ + q3)?.Size ?? n.Size) < minAllow ||
                    (FindLeafAt(n.OriginX + q1, n.OriginZ - 1f)?.Size ?? n.Size) < minAllow ||
                    (FindLeafAt(n.OriginX + q3, n.OriginZ - 1f)?.Size ?? n.Size) < minAllow ||
                    (FindLeafAt(n.OriginX + q1, n.OriginZ + n.Size + 1f)?.Size ?? n.Size) < minAllow ||
                    (FindLeafAt(n.OriginX + q3, n.OriginZ + n.Size + 1f)?.Size ?? n.Size) < minAllow)
                {
                    needsSplit = true;
                }

                if (needsSplit)
                {
                    _balanceScratch.Add(n);
                }
            }

            if (_balanceScratch.Count == 0)
            {
                break;
            }

            for (int i = 0; i < _balanceScratch.Count; i++)
            {
                SplitNode(_balanceScratch[i]);
            }

            _leaves.Clear();
            CollectLeaves(_quadRoot);
        }
    }

    private void SplitPlayableBuffersAroundHalfMeter(float camX, float camZ, ReadOnlySpan<float> tileRelief, int gridCount)
    {
        // Any 192m playable tile directly bordering a close (0.50m-step) 96m sub-leaf splits
        // into 96m sub-leaves so only the touching 96m quarter needs 1.0m (Q96 = 18k tris) instead of
        // promoting the entire 192m tile to Q192 (73k tris) and cascading Q96 onto its neighbors.
        _balanceScratch.Clear();
        for (int i = 0; i < _leaves.Count; i++)
        {
            var n = _leaves[i];
            if (!n.IsInPlayableArena || n.Size <= _tileSize * 0.5f + 0.1f || n.Size > _tileSize + 0.1f)
            {
                continue;
            }
            if (DistanceToBoxXz(camX, camZ, n.OriginX, n.OriginZ, n.Size) > 300f)
            {
                continue;
            }

            float q1 = n.Size * 0.25f;
            float q3 = n.Size * 0.75f;
            if (IsHalfMeterSubLeaf(FindLeafAt(n.OriginX - 1f, n.OriginZ + q1), camX, camZ, tileRelief, gridCount) ||
                IsHalfMeterSubLeaf(FindLeafAt(n.OriginX - 1f, n.OriginZ + q3), camX, camZ, tileRelief, gridCount) ||
                IsHalfMeterSubLeaf(FindLeafAt(n.OriginX + n.Size + 1f, n.OriginZ + q1), camX, camZ, tileRelief, gridCount) ||
                IsHalfMeterSubLeaf(FindLeafAt(n.OriginX + n.Size + 1f, n.OriginZ + q3), camX, camZ, tileRelief, gridCount) ||
                IsHalfMeterSubLeaf(FindLeafAt(n.OriginX + q1, n.OriginZ - 1f), camX, camZ, tileRelief, gridCount) ||
                IsHalfMeterSubLeaf(FindLeafAt(n.OriginX + q3, n.OriginZ - 1f), camX, camZ, tileRelief, gridCount) ||
                IsHalfMeterSubLeaf(FindLeafAt(n.OriginX + q1, n.OriginZ + n.Size + 1f), camX, camZ, tileRelief, gridCount) ||
                IsHalfMeterSubLeaf(FindLeafAt(n.OriginX + q3, n.OriginZ + n.Size + 1f), camX, camZ, tileRelief, gridCount))
            {
                _balanceScratch.Add(n);
            }
        }

        if (_balanceScratch.Count > 0)
        {
            for (int i = 0; i < _balanceScratch.Count; i++)
            {
                SplitNode(_balanceScratch[i]);
            }
            _leaves.Clear();
            CollectLeaves(_quadRoot);
        }
    }

    private bool IsHalfMeterSubLeaf(QuadNode? nb, float camX, float camZ, ReadOnlySpan<float> tileRelief, int gridCount) =>
        nb is not null &&
        nb.IsInPlayableArena &&
        nb.Size <= _tileSize * 0.5f + 0.1f &&
        DistanceToBoxXz(camX, camZ, nb.OriginX, nb.OriginZ, nb.Size) <= (IsHighReliefPlayable(nb.OriginX, nb.OriginZ, nb.Size, tileRelief, gridCount) ? 90f : 52f);

    private void BalancePlayableSteps2To1(float camX, float camZ)
    {
        for (int pass = 0; pass < 5; pass++)
        {
            bool promotedAny = false;
            for (int i = 0; i < _leaves.Count; i++)
            {
                var leaf = _leaves[i];
                if (!leaf.IsInPlayableArena || leaf.TileQuads >= 191.5f)
                {
                    continue;
                }
                if (DistanceToBoxXz(camX, camZ, leaf.OriginX, leaf.OriginZ, leaf.Size) > 1200f)
                {
                    continue;
                }

                float q1 = leaf.Size * 0.25f;
                float q3 = leaf.Size * 0.75f;
                float selfStep = leaf.Size / leaf.TileQuads;
                float minNbStep = selfStep;

                UpdateMinPlayableStep(FindLeafAt(leaf.OriginX - 1f, leaf.OriginZ + q1), ref minNbStep);
                UpdateMinPlayableStep(FindLeafAt(leaf.OriginX - 1f, leaf.OriginZ + q3), ref minNbStep);
                UpdateMinPlayableStep(FindLeafAt(leaf.OriginX + leaf.Size + 1f, leaf.OriginZ + q1), ref minNbStep);
                UpdateMinPlayableStep(FindLeafAt(leaf.OriginX + leaf.Size + 1f, leaf.OriginZ + q3), ref minNbStep);
                UpdateMinPlayableStep(FindLeafAt(leaf.OriginX + q1, leaf.OriginZ - 1f), ref minNbStep);
                UpdateMinPlayableStep(FindLeafAt(leaf.OriginX + q3, leaf.OriginZ - 1f), ref minNbStep);
                UpdateMinPlayableStep(FindLeafAt(leaf.OriginX + q1, leaf.OriginZ + leaf.Size + 1f), ref minNbStep);
                UpdateMinPlayableStep(FindLeafAt(leaf.OriginX + q3, leaf.OriginZ + leaf.Size + 1f), ref minNbStep);

                while (leaf.Size / leaf.TileQuads > minNbStep * 2.001f && leaf.TileQuads < 191.5f)
                {
                    leaf.TileQuads = MathF.Min(192f, leaf.TileQuads * 2f);
                    leaf.MorphStart = 0f;
                    leaf.MorphInvRange = 0f;
                    promotedAny = true;
                }
            }

            if (!promotedAny)
            {
                break;
            }
        }
    }

    private static void UpdateMinPlayableStep(QuadNode? nb, ref float minStep)
    {
        if (nb is null || !nb.IsInPlayableArena)
        {
            return;
        }
        float step = nb.Size / nb.TileQuads;
        if (step < minStep)
        {
            minStep = step;
        }
    }

    public static int ComputeEdgeSnapShift(float selfQuads, float selfStep, QuadNode? nb, out float effNq)
    {
        if (nb is null)
        {
            effNq = selfQuads;
            return 0;
        }
        float nbStep = nb.Size / nb.TileQuads;
        if (nbStep <= selfStep + 0.01f)
        {
            effNq = selfQuads;
            return 0;
        }
        int ratio = Math.Clamp((int)MathF.Round(nbStep / selfStep), 1, 16);
        int k = Math.Clamp(BitOperations.TrailingZeroCount((uint)ratio), 0, 7);
        effNq = MathF.Max(1f, selfQuads / (1 << k));
        return k;
    }

    /// <summary>
    /// Builds 6 inward-pointing unit-normal frustum planes (Near, Far, Left, Right, Bottom, Top)
    /// analytically from the current camera pose and perspective projection so terrain LOD culling
    /// never lags behind programmatic camera teleports or rapid turns (unlike Godot's 1-frame-stale
    /// <c>Camera3D.GetFrustum()</c>). A point P is inside iff <c>Dot(N, P) - D &gt;= 0</c>.
    /// </summary>
    public static bool BuildAnalyticFrustumPlanes(
        Vector3 camPos,
        Vector3 right,
        Vector3 up,
        Vector3 forward,
        float fovDeg,
        bool keepWidth,
        float aspectWidthOverHeight,
        float nearDist,
        float farDist,
        Span<(Vector3 N, float D)> outPlanes,
        float marginScale = 1.03f)
    {
        if (outPlanes.Length < 6 ||
            !float.IsFinite(fovDeg) || fovDeg <= 1f || fovDeg >= 179f ||
            !float.IsFinite(aspectWidthOverHeight) || aspectWidthOverHeight <= 0.05f ||
            !float.IsFinite(nearDist) || !float.IsFinite(farDist))
        {
            return false;
        }

        float fwdLen = forward.Length();
        float rightLen = right.Length();
        float upLen = up.Length();
        if (fwdLen < 1e-5f || rightLen < 1e-5f || upLen < 1e-5f)
        {
            return false;
        }

        Vector3 f = forward / fwdLen;
        Vector3 r = right / rightLen;
        Vector3 u = up / upLen;

        float near = MathF.Max(0.01f, nearDist);
        float far = MathF.Max(near + 1f, farDist);
        float margin = MathF.Max(1.0f, marginScale);
        float halfRad = fovDeg * (MathF.PI / 360f);
        float tanHalf = MathF.Tan(halfRad);
        float tanHalfX;
        float tanHalfY;
        if (keepWidth)
        {
            tanHalfX = tanHalf * margin;
            tanHalfY = (tanHalf / aspectWidthOverHeight) * margin;
        }
        else
        {
            tanHalfY = tanHalf * margin;
            tanHalfX = (tanHalf * aspectWidthOverHeight) * margin;
        }

        // Near: Dot(f, P) >= Dot(f, camPos) + near
        outPlanes[0] = (f, Vector3.Dot(f, camPos) + near);
        // Far: Dot(-f, P) >= Dot(-f, camPos) - far
        Vector3 negF = -f;
        outPlanes[1] = (negF, Vector3.Dot(negF, camPos) - far);

        // Left: x + z * tanHalfX >= 0 -> N = normalize(r + f * tanHalfX)
        Vector3 nLeft = Vector3.Normalize(r + f * tanHalfX);
        outPlanes[2] = (nLeft, Vector3.Dot(nLeft, camPos));

        // Right: -x + z * tanHalfX >= 0 -> N = normalize(-r + f * tanHalfX)
        Vector3 nRight = Vector3.Normalize(-r + f * tanHalfX);
        outPlanes[3] = (nRight, Vector3.Dot(nRight, camPos));

        // Bottom: y + z * tanHalfY >= 0 -> N = normalize(u + f * tanHalfY)
        Vector3 nBottom = Vector3.Normalize(u + f * tanHalfY);
        outPlanes[4] = (nBottom, Vector3.Dot(nBottom, camPos));

        // Top: -y + z * tanHalfY >= 0 -> N = normalize(-u + f * tanHalfY)
        Vector3 nTop = Vector3.Normalize(-u + f * tanHalfY);
        outPlanes[5] = (nTop, Vector3.Dot(nTop, camPos));

        return true;
    }

    public static bool IsAabbInFrustum(
        ReadOnlySpan<(Vector3 N, float D)> planes,
        float minX,
        float minY,
        float minZ,
        float maxX,
        float maxY,
        float maxZ)
    {
        for (int p = 0; p < 6; p++)
        {
            var (n, d) = planes[p];
            float px = n.X >= 0f ? maxX : minX;
            float py = n.Y >= 0f ? maxY : minY;
            float pz = n.Z >= 0f ? maxZ : minZ;
            if (n.X * px + n.Y * py + n.Z * pz - d < 0f)
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsSphereInFrustum(
        ReadOnlySpan<(Vector3 N, float D)> planes,
        float cx,
        float cy,
        float cz,
        float radius)
    {
        float negR = -radius;
        for (int p = 0; p < 6; p++)
        {
            var (n, d) = planes[p];
            if (n.X * cx + n.Y * cy + n.Z * cz - d < negR)
            {
                return false;
            }
        }
        return true;
    }
}
