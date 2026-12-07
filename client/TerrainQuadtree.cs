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
        int maxDepth)
    {
        _rootSizeMeters = rootSizeMeters;
        _arenaHalfExtent = arenaHalfExtent;
        _tileSize = tileSize;
        _maxDepth = maxDepth;

        _nodePoolCursor = 0;
        float halfRoot = rootSizeMeters * 0.5f;
        _quadRoot = AllocNode(-halfRoot, -halfRoot, rootSizeMeters, 0);
        SubdivideRecursive(_quadRoot, camX, camZ);

        _leaves.Clear();
        CollectLeaves(_quadRoot);
        BalanceQuadtree2To1();

        // 1. Assign per-leaf mesh quad resolution & geomorph parameters
        for (int i = 0; i < _leaves.Count; i++)
        {
            var leaf = _leaves[i];
            float d = DistanceToBoxXz(camX, camZ, leaf.OriginX, leaf.OriginZ, leaf.Size);
            if (leaf.IsInPlayableArena)
            {
                if (leaf.Size <= _tileSize * 0.5f + 0.1f)
                {
                    if (d <= 96f)
                    {
                        leaf.TileQuads = 192f;
                        leaf.MorphStart = 68f;
                        leaf.MorphInvRange = 1f / 28f;
                    }
                    else
                    {
                        leaf.TileQuads = 96f;
                        leaf.MorphStart = 0f;
                        leaf.MorphInvRange = 0f;
                    }
                }
                else if (d <= 195f)
                {
                    leaf.TileQuads = 192f;
                    leaf.MorphStart = 140f;
                    leaf.MorphInvRange = 1f / 55f;
                }
                else if (d <= 400f)
                {
                    leaf.TileQuads = 96f;
                    leaf.MorphStart = 290f;
                    leaf.MorphInvRange = 1f / 110f;
                }
                else if (d <= 720f)
                {
                    leaf.TileQuads = 48f;
                    leaf.MorphStart = 540f;
                    leaf.MorphInvRange = 1f / 180f;
                }
                else if (d <= 1150f)
                {
                    leaf.TileQuads = 24f;
                    leaf.MorphStart = 880f;
                    leaf.MorphInvRange = 1f / 270f;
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
                else if (d <= 750f)
                {
                    leaf.TileQuads = 24f;
                    leaf.MorphStart = 550f;
                    leaf.MorphInvRange = 1f / 200f;
                }
                else
                {
                    leaf.TileQuads = 12f;
                    leaf.MorphStart = 0f;
                    leaf.MorphInvRange = 0f;
                }
            }
            else
            {
                float splitEnd = leaf.Size * 1.35f;
                if (d <= splitEnd)
                {
                    leaf.TileQuads = 24f;
                    leaf.MorphStart = splitEnd * 0.78f;
                    leaf.MorphInvRange = 1f / MathF.Max(1f, splitEnd * 0.22f);
                }
                else
                {
                    leaf.TileQuads = 12f;
                    leaf.MorphStart = 0f;
                    leaf.MorphInvRange = 0f;
                }
            }
        }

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

    private bool ShouldSubdivide(QuadNode node, float camX, float camZ)
    {
        float size = node.Size;
        if (node.Depth >= _maxDepth || size <= _tileSize * 0.5f + 0.1f)
        {
            return false;
        }

        // Any node overlapping the playable arena splits down to 192m tiles, and close 192m tiles split to 96m sub-leaves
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
            return DistanceToBoxXz(camX, camZ, node.OriginX, node.OriginZ, size) <= 96f;
        }

        // Strictly outer node: NEVER subdivide down to LOD0 (192m) outside playable arena!
        float borderDist = DistanceOutsideArena(node.OriginX, node.OriginZ, size, _arenaHalfExtent);
        float minOuterSize;
        if (borderDist < 512f)
        {
            minOuterSize = 384f;
        }
        else if (borderDist < 1920f)
        {
            minOuterSize = 768f;
        }
        else if (borderDist < 5376f)
        {
            minOuterSize = 1536f;
        }
        else if (borderDist < 10752f)
        {
            minOuterSize = 3072f;
        }
        else
        {
            minOuterSize = 6144f;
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

        float dist = DistanceToBoxXz(camX, camZ, node.OriginX, node.OriginZ, size);
        return dist < size * 1.25f;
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

    private void SubdivideRecursive(QuadNode node, float camX, float camZ)
    {
        if (ShouldSubdivide(node, camX, camZ))
        {
            SplitNode(node);
            SubdivideRecursive(node.C00!, camX, camZ);
            SubdivideRecursive(node.C10!, camX, camZ);
            SubdivideRecursive(node.C01!, camX, camZ);
            SubdivideRecursive(node.C11!, camX, camZ);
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
}
