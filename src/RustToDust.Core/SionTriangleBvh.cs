using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace RustToDust.Core
{
    /// <summary>
    /// Immutable iterative static triangle-BVH (binned SAH split) over <see cref="Vector3"/> positions
    /// and CCW triangle indices. Zero Godot dependencies; shared by <see cref="SionStreetCatalog"/>
    /// and <see cref="SionGroundCatalog"/> for exact vertical and arbitrary ray queries.
    /// </summary>
    public sealed class SionTriangleBvh
    {
        private const int LeafMaxTris = 4;
        private const int MaxDepth = 56;
        private const int SahBins = 8;
        private const float BarycentricSlack = 1e-5f;
        private const float AabbSlack = 1e-5f;

        private readonly struct BvhNode
        {
            public readonly Vector3 Min;
            public readonly Vector3 Max;
            public readonly int LeftOrFirstTri;
            public readonly int RightChild; // > 0 when internal node; <= 0 when leaf (TriCount = -RightChild)

            public bool IsLeaf => RightChild <= 0;
            public int TriCount => -RightChild;

            public BvhNode(Vector3 min, Vector3 max, int leftOrFirstTri, int rightChild)
            {
                Min = min;
                Max = max;
                LeftOrFirstTri = leftOrFirstTri;
                RightChild = rightChild;
            }
        }

        private readonly Vector3[] _positions;
        private readonly int[] _indices;
        private readonly int[] _triOrder;
        private readonly BvhNode[] _nodes;

        public static readonly SionTriangleBvh Empty = new();

        private SionTriangleBvh()
        {
            _positions = Array.Empty<Vector3>();
            _indices = Array.Empty<int>();
            _triOrder = Array.Empty<int>();
            _nodes = Array.Empty<BvhNode>();
        }

        public SionTriangleBvh(Vector3[] positions, int[] indices)
        {
            ArgumentNullException.ThrowIfNull(positions);
            ArgumentNullException.ThrowIfNull(indices);
            _positions = positions.AsSpan().ToArray();
            _indices = indices.AsSpan().ToArray();

            int triCount = _indices.Length / 3;
            if (triCount == 0 || _positions.Length == 0)
            {
                _triOrder = Array.Empty<int>();
                _nodes = Array.Empty<BvhNode>();
                return;
            }

            var triMin = new Vector3[triCount];
            var triMax = new Vector3[triCount];
            var triCent = new Vector3[triCount];
            var triOrder = new int[triCount];
            int validCount = 0;

            for (int t = 0; t < triCount; t++)
            {
                int baseIdx = t * 3;
                int i0 = _indices[baseIdx];
                int i1 = _indices[baseIdx + 1];
                int i2 = _indices[baseIdx + 2];
                if ((uint)i0 >= (uint)_positions.Length ||
                    (uint)i1 >= (uint)_positions.Length ||
                    (uint)i2 >= (uint)_positions.Length)
                {
                    continue;
                }
                Vector3 p0 = _positions[i0];
                Vector3 p1 = _positions[i1];
                Vector3 p2 = _positions[i2];
                if (!IsFinite(p0) || !IsFinite(p1) || !IsFinite(p2))
                {
                    continue;
                }
                Vector3 bmin = Vector3.Min(p0, Vector3.Min(p1, p2));
                Vector3 bmax = Vector3.Max(p0, Vector3.Max(p1, p2));
                triMin[t] = bmin;
                triMax[t] = bmax;
                triCent[t] = bmin * 0.5f + bmax * 0.5f;
                triOrder[validCount++] = t;
            }

            if (validCount == 0)
            {
                _triOrder = Array.Empty<int>();
                _nodes = Array.Empty<BvhNode>();
                return;
            }

            if (validCount != triCount)
            {
                Array.Resize(ref triOrder, validCount);
            }

            _triOrder = triOrder;
            var nodes = new BvhNode[validCount * 2];
            int nodeCount = 0;
            BuildRecursive(nodes, ref nodeCount, triOrder, triMin, triMax, triCent, 0, validCount, 0);
            Array.Resize(ref nodes, nodeCount);
            _nodes = nodes;
        }

        public int TriangleCount => _triOrder.Length;

        public Vector3 BoundsMin => _nodes.Length > 0 ? _nodes[0].Min : Vector3.Zero;
        public Vector3 BoundsMax => _nodes.Length > 0 ? _nodes[0].Max : Vector3.Zero;

        private static int BuildRecursive(
            BvhNode[] nodes,
            ref int nodeCount,
            int[] triOrder,
            Vector3[] triMin,
            Vector3[] triMax,
            Vector3[] triCent,
            int start,
            int count,
            int depth)
        {
            int nodeIdx = nodeCount++;
            Vector3 bmin = new(float.PositiveInfinity);
            Vector3 bmax = new(float.NegativeInfinity);
            Vector3 cmin = new(float.PositiveInfinity);
            Vector3 cmax = new(float.NegativeInfinity);

            for (int i = start; i < start + count; i++)
            {
                int t = triOrder[i];
                bmin = Vector3.Min(bmin, triMin[t]);
                bmax = Vector3.Max(bmax, triMax[t]);
                Vector3 c = triCent[t];
                cmin = Vector3.Min(cmin, c);
                cmax = Vector3.Max(cmax, c);
            }

            if (count <= LeafMaxTris || depth >= MaxDepth)
            {
                nodes[nodeIdx] = new BvhNode(bmin, bmax, start, -count);
                return nodeIdx;
            }

            Vector3 cExtent = cmax - cmin;
            int bestAxis = -1;
            float bestSplit = 0f;
            float bestCost = float.PositiveInfinity;

            Span<int> binCounts = stackalloc int[SahBins];
            Span<Vector3> binMin = stackalloc Vector3[SahBins];
            Span<Vector3> binMax = stackalloc Vector3[SahBins];
            Span<Vector3> rightMin = stackalloc Vector3[SahBins - 1];
            Span<Vector3> rightMax = stackalloc Vector3[SahBins - 1];
            Span<int> rightCount = stackalloc int[SahBins - 1];

            for (int axis = 0; axis < 3; axis++)
            {
                float c0 = GetComponent(cmin, axis);
                float c1 = GetComponent(cmax, axis);
                float span = c1 - c0;
                if (span <= 1e-5f)
                {
                    continue;
                }

                binCounts.Clear();
                for (int b = 0; b < SahBins; b++)
                {
                    binMin[b] = new Vector3(float.PositiveInfinity);
                    binMax[b] = new Vector3(float.NegativeInfinity);
                }

                float scale = SahBins / span;
                for (int i = start; i < start + count; i++)
                {
                    int t = triOrder[i];
                    float val = GetComponent(triCent[t], axis);
                    int b = Math.Clamp((int)((val - c0) * scale), 0, SahBins - 1);
                    binCounts[b]++;
                    binMin[b] = Vector3.Min(binMin[b], triMin[t]);
                    binMax[b] = Vector3.Max(binMax[b], triMax[t]);
                }

                Vector3 rMin = new(float.PositiveInfinity);
                Vector3 rMax = new(float.NegativeInfinity);
                int rSum = 0;
                for (int b = SahBins - 1; b >= 1; b--)
                {
                    rSum += binCounts[b];
                    if (binCounts[b] > 0)
                    {
                        rMin = Vector3.Min(rMin, binMin[b]);
                        rMax = Vector3.Max(rMax, binMax[b]);
                    }
                    rightCount[b - 1] = rSum;
                    rightMin[b - 1] = rMin;
                    rightMax[b - 1] = rMax;
                }

                Vector3 lMin = new(float.PositiveInfinity);
                Vector3 lMax = new(float.NegativeInfinity);
                int lSum = 0;
                for (int b = 0; b < SahBins - 1; b++)
                {
                    lSum += binCounts[b];
                    if (binCounts[b] > 0)
                    {
                        lMin = Vector3.Min(lMin, binMin[b]);
                        lMax = Vector3.Max(lMax, binMax[b]);
                    }
                    int rCnt = rightCount[b];
                    if (lSum == 0 || rCnt == 0)
                    {
                        continue;
                    }
                    float cost = lSum * HalfArea(lMin, lMax) + rCnt * HalfArea(rightMin[b], rightMax[b]);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestAxis = axis;
                        bestSplit = c0 + (b + 1) * (span / SahBins);
                    }
                }
            }

            int mid;
            if (bestAxis >= 0)
            {
                mid = Partition(triOrder, triCent, start, count, bestAxis, bestSplit);
                if (mid == start || mid == start + count)
                {
                    mid = start + (count >> 1);
                }
            }
            else
            {
                int fallbackAxis = cExtent.X >= cExtent.Y && cExtent.X >= cExtent.Z ? 0
                    : (cExtent.Y >= cExtent.Z ? 1 : 2);
                float c0 = GetComponent(cmin, fallbackAxis);
                float c1 = GetComponent(cmax, fallbackAxis);
                if (c1 - c0 <= 1e-6f)
                {
                    nodes[nodeIdx] = new BvhNode(bmin, bmax, start, -count);
                    return nodeIdx;
                }
                mid = Partition(triOrder, triCent, start, count, fallbackAxis, 0.5f * (c0 + c1));
                if (mid == start || mid == start + count)
                {
                    mid = start + (count >> 1);
                }
            }

            int leftChild = BuildRecursive(nodes, ref nodeCount, triOrder, triMin, triMax, triCent, start, mid - start, depth + 1);
            int rightChild = BuildRecursive(nodes, ref nodeCount, triOrder, triMin, triMax, triCent, mid, start + count - mid, depth + 1);
            nodes[nodeIdx] = new BvhNode(bmin, bmax, leftChild, rightChild);
            return nodeIdx;
        }

        private static int Partition(int[] triOrder, Vector3[] triCent, int start, int count, int axis, float splitVal)
        {
            int left = start;
            int right = start + count - 1;
            while (left <= right)
            {
                while (left <= right && GetComponent(triCent[triOrder[left]], axis) < splitVal)
                {
                    left++;
                }
                while (left <= right && GetComponent(triCent[triOrder[right]], axis) >= splitVal)
                {
                    right--;
                }
                if (left < right)
                {
                    (triOrder[left], triOrder[right]) = (triOrder[right], triOrder[left]);
                    left++;
                    right--;
                }
            }
            return left;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float GetComponent(Vector3 v, int axis) => axis switch
        {
            0 => v.X,
            1 => v.Y,
            _ => v.Z
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float HalfArea(Vector3 bmin, Vector3 bmax)
        {
            Vector3 d = Vector3.Max(Vector3.Zero, bmax - bmin);
            return d.X * d.Y + d.Y * d.Z + d.Z * d.X;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFinite(Vector3 v) =>
            float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        /// <summary>
        /// Iterative vertical raycast from +Y downward at <c>(x, z)</c>, returning the highest
        /// triangle intersection whose normalized face normal satisfies <c>normal.Y >= minNormalY</c>.
        /// </summary>
        public bool RaycastVerticalHighest(
            float x,
            float z,
            out float y,
            out Vector3 normal,
            float minNormalY = -1f) =>
            RaycastVerticalHighestCore(x, z, float.PositiveInfinity, out y, out normal, minNormalY);

        /// <summary>
        /// Iterative vertical raycast from <c>maxY</c> downward at <c>(x, z)</c>, returning the highest
        /// triangle intersection with <c>hitY &lt;= maxY</c> and <c>normal.Y >= minNormalY</c> (for underpass/bridge queries).
        /// </summary>
        public bool RaycastVerticalHighestBelow(
            float x,
            float z,
            float maxY,
            out float y,
            out Vector3 normal,
            float minNormalY = 0.45f) =>
            RaycastVerticalCore(x, z, maxY, minNormalY, pickHighest: true, out y, out normal);

        /// <summary>
        /// Iterative vertical raycast at <c>(x, z)</c>, returning the lowest upward-facing
        /// triangle intersection whose normalized face normal satisfies <c>normal.Y >= minNormalY</c>
        /// (for riverbed/canal bed lookup underneath overhead bridges).
        /// </summary>
        public bool RaycastVerticalLowest(
            float x,
            float z,
            out float y,
            out Vector3 normal,
            float minNormalY = 0.25f) =>
            RaycastVerticalCore(x, z, float.PositiveInfinity, minNormalY, pickHighest: false, out y, out normal);

        private bool RaycastVerticalHighestCore(
            float x,
            float z,
            float maxY,
            out float y,
            out Vector3 normal,
            float minNormalY) =>
            RaycastVerticalCore(x, z, maxY, minNormalY, pickHighest: true, out y, out normal);

        private bool RaycastVerticalCore(
            float x,
            float z,
            float maxY,
            float minNormalY,
            bool pickHighest,
            out float y,
            out Vector3 normal)
        {
            if (_nodes.Length == 0 || !float.IsFinite(x) || !float.IsFinite(z) || float.IsNaN(maxY))
            {
                y = float.NegativeInfinity;
                normal = Vector3.UnitY;
                return false;
            }

            ref readonly BvhNode root = ref _nodes[0];
            if (x < root.Min.X - AabbSlack || x > root.Max.X + AabbSlack ||
                z < root.Min.Z - AabbSlack || z > root.Max.Z + AabbSlack ||
                root.Min.Y > maxY)
            {
                y = float.NegativeInfinity;
                normal = Vector3.UnitY;
                return false;
            }

            float bestY = pickHighest ? float.NegativeInfinity : float.PositiveInfinity;
            Vector3 bestNormal = Vector3.UnitY;
            bool hit = false;

            Span<int> stack = stackalloc int[64];
            int sp = 0;
            stack[sp++] = 0;

            while (sp > 0)
            {
                ref readonly BvhNode node = ref _nodes[stack[--sp]];
                if (node.Min.Y > maxY || (pickHighest ? node.Max.Y <= bestY : node.Min.Y >= bestY))
                {
                    continue;
                }

                if (node.IsLeaf)
                {
                    int start = node.LeftOrFirstTri;
                    int end = start + node.TriCount;
                    for (int i = start; i < end; i++)
                    {
                        int tri = _triOrder[i];
                        int b = tri * 3;
                        Vector3 p0 = _positions[_indices[b]];
                        Vector3 p1 = _positions[_indices[b + 1]];
                        Vector3 p2 = _positions[_indices[b + 2]];

                        if (x < MathF.Min(p0.X, MathF.Min(p1.X, p2.X)) - AabbSlack ||
                            x > MathF.Max(p0.X, MathF.Max(p1.X, p2.X)) + AabbSlack ||
                            z < MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z)) - AabbSlack ||
                            z > MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z)) + AabbSlack)
                        {
                            continue;
                        }

                        Vector3 e1 = p1 - p0;
                        Vector3 e2 = p2 - p0;
                        Vector3 cross = Vector3.Cross(e1, e2);
                        float len = cross.Length();
                        if (len <= 1e-8f)
                        {
                            continue;
                        }
                        Vector3 n = cross / len;
                        if (n.Y < minNormalY)
                        {
                            continue;
                        }

                        // Vertical ray (0, -1, 0): Moller-Trumbore in XZ simplifies to 2D barycentric
                        float det = e1.X * e2.Z - e1.Z * e2.X;
                        if (MathF.Abs(det) <= 1e-9f)
                        {
                            continue;
                        }
                        float invDet = 1f / det;
                        float dx = x - p0.X;
                        float dz = z - p0.Z;
                        float u = (dx * e2.Z - dz * e2.X) * invDet;
                        if (u < -BarycentricSlack || u > 1f + BarycentricSlack)
                        {
                            continue;
                        }
                        float v = (e1.X * dz - e1.Z * dx) * invDet;
                        if (v < -BarycentricSlack || u + v > 1f + BarycentricSlack)
                        {
                            continue;
                        }

                        float hitY = p0.Y + u * e1.Y + v * e2.Y;
                        if (hitY <= maxY && (pickHighest ? hitY > bestY : hitY < bestY))
                        {
                            bestY = hitY;
                            bestNormal = n;
                            hit = true;
                        }
                    }
                    continue;
                }

                int leftIdx = node.LeftOrFirstTri;
                int rightIdx = node.RightChild;
                ref readonly BvhNode left = ref _nodes[leftIdx];
                ref readonly BvhNode right = ref _nodes[rightIdx];

                bool hitLeft = x >= left.Min.X - AabbSlack && x <= left.Max.X + AabbSlack &&
                               z >= left.Min.Z - AabbSlack && z <= left.Max.Z + AabbSlack &&
                               left.Min.Y <= maxY && (pickHighest ? left.Max.Y > bestY : left.Min.Y < bestY);
                bool hitRight = x >= right.Min.X - AabbSlack && x <= right.Max.X + AabbSlack &&
                                z >= right.Min.Z - AabbSlack && z <= right.Max.Z + AabbSlack &&
                                right.Min.Y <= maxY && (pickHighest ? right.Max.Y > bestY : right.Min.Y < bestY);

                if (hitLeft && hitRight)
                {
                    bool pushRightFirst = pickHighest ? (left.Max.Y >= right.Max.Y) : (left.Min.Y <= right.Min.Y);
                    if (pushRightFirst)
                    {
                        stack[sp++] = rightIdx;
                        stack[sp++] = leftIdx;
                    }
                    else
                    {
                        stack[sp++] = leftIdx;
                        stack[sp++] = rightIdx;
                    }
                }
                else if (hitLeft)
                {
                    stack[sp++] = leftIdx;
                }
                else if (hitRight)
                {
                    stack[sp++] = rightIdx;
                }
            }

            y = hit ? bestY : float.NegativeInfinity;
            normal = bestNormal;
            return hit;
        }

        /// <summary>
        /// Iterative closest-hit raycast along <c>origin + t * dir</c> for <c>0 &lt;= t &lt;= maxDist</c>,
        /// optionally filtering triangles with <c>normal.Y >= minNormalY</c>.
        /// </summary>
        public bool RaycastClosest(
            Vector3 origin,
            Vector3 dir,
            float maxDist,
            out float t,
            out Vector3 normal,
            out int triIdx,
            float minNormalY = -1f)
        {
            if (_nodes.Length == 0 || maxDist < 0f || dir.LengthSquared() <= 1e-18f)
            {
                t = 0f;
                normal = Vector3.UnitY;
                triIdx = -1;
                return false;
            }

            float bestT = maxDist;
            Vector3 bestNormal = Vector3.UnitY;
            int bestTri = -1;

            if (!IntersectRayAabb(origin, dir, _nodes[0].Min, _nodes[0].Max, bestT, out _))
            {
                t = 0f;
                normal = Vector3.UnitY;
                triIdx = -1;
                return false;
            }

            Span<int> stack = stackalloc int[64];
            int sp = 0;
            stack[sp++] = 0;

            while (sp > 0)
            {
                ref readonly BvhNode node = ref _nodes[stack[--sp]];
                if (!IntersectRayAabb(origin, dir, node.Min, node.Max, bestT, out _))
                {
                    continue;
                }

                if (node.IsLeaf)
                {
                    int start = node.LeftOrFirstTri;
                    int end = start + node.TriCount;
                    for (int i = start; i < end; i++)
                    {
                        int tri = _triOrder[i];
                        int b = tri * 3;
                        Vector3 p0 = _positions[_indices[b]];
                        Vector3 p1 = _positions[_indices[b + 1]];
                        Vector3 p2 = _positions[_indices[b + 2]];

                        Vector3 e1 = p1 - p0;
                        Vector3 e2 = p2 - p0;
                        Vector3 cross = Vector3.Cross(e1, e2);
                        float len = cross.Length();
                        if (len <= 1e-8f)
                        {
                            continue;
                        }
                        Vector3 n = cross / len;
                        if (n.Y < minNormalY)
                        {
                            continue;
                        }

                        if (TryIntersectTriangleMollerTrumbore(origin, dir, p0, e1, e2, bestT, out float hitT) &&
                            (hitT < bestT || bestTri < 0))
                        {
                            bestT = hitT;
                            bestNormal = n;
                            bestTri = tri;
                        }
                    }
                    continue;
                }

                int leftIdx = node.LeftOrFirstTri;
                int rightIdx = node.RightChild;
                bool hitLeft = IntersectRayAabb(origin, dir, _nodes[leftIdx].Min, _nodes[leftIdx].Max, bestT, out float tLeft);
                bool hitRight = IntersectRayAabb(origin, dir, _nodes[rightIdx].Min, _nodes[rightIdx].Max, bestT, out float tRight);

                if (hitLeft && hitRight)
                {
                    if (tLeft <= tRight)
                    {
                        stack[sp++] = rightIdx;
                        stack[sp++] = leftIdx;
                    }
                    else
                    {
                        stack[sp++] = leftIdx;
                        stack[sp++] = rightIdx;
                    }
                }
                else if (hitLeft)
                {
                    stack[sp++] = leftIdx;
                }
                else if (hitRight)
                {
                    stack[sp++] = rightIdx;
                }
            }

            if (bestTri >= 0)
            {
                t = bestT;
                normal = bestNormal;
                triIdx = bestTri;
                return true;
            }

            t = 0f;
            normal = Vector3.UnitY;
            triIdx = -1;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryIntersectTriangleMollerTrumbore(
            Vector3 origin,
            Vector3 dir,
            Vector3 p0,
            Vector3 e1,
            Vector3 e2,
            float maxT,
            out float t)
        {
            Vector3 h = Vector3.Cross(dir, e2);
            float a = Vector3.Dot(e1, h);
            if (MathF.Abs(a) <= 1e-8f)
            {
                t = 0f;
                return false;
            }

            float f = 1f / a;
            Vector3 s = origin - p0;
            float u = f * Vector3.Dot(s, h);
            if (u < -BarycentricSlack || u > 1f + BarycentricSlack)
            {
                t = 0f;
                return false;
            }

            Vector3 q = Vector3.Cross(s, e1);
            float v = f * Vector3.Dot(dir, q);
            if (v < -BarycentricSlack || u + v > 1f + BarycentricSlack)
            {
                t = 0f;
                return false;
            }

            float hitT = f * Vector3.Dot(e2, q);
            if (hitT < 0f || hitT > maxT)
            {
                t = 0f;
                return false;
            }

            t = hitT;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IntersectRayAabb(
            Vector3 origin,
            Vector3 dir,
            Vector3 bmin,
            Vector3 bmax,
            float maxT,
            out float tEnter)
        {
            float tmin = 0f;
            float tmax = maxT;

            if (!ClipAxis(origin.X, dir.X, bmin.X - AabbSlack, bmax.X + AabbSlack, ref tmin, ref tmax)) { tEnter = 0f; return false; }
            if (!ClipAxis(origin.Y, dir.Y, bmin.Y - AabbSlack, bmax.Y + AabbSlack, ref tmin, ref tmax)) { tEnter = 0f; return false; }
            if (!ClipAxis(origin.Z, dir.Z, bmin.Z - AabbSlack, bmax.Z + AabbSlack, ref tmin, ref tmax)) { tEnter = 0f; return false; }

            tEnter = tmin;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ClipAxis(float o, float d, float minB, float maxB, ref float tmin, ref float tmax)
        {
            if (MathF.Abs(d) < 1e-12f)
            {
                return o >= minB && o <= maxB;
            }
            float invD = 1f / d;
            float t0 = (minB - o) * invD;
            float t1 = (maxB - o) * invD;
            if (t0 > t1)
            {
                (t0, t1) = (t1, t0);
            }
            if (t0 > tmin) tmin = t0;
            if (t1 < tmax) tmax = t1;
            return tmin <= tmax;
        }
    }
}
