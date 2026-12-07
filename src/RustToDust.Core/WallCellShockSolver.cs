using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core;

public readonly record struct WallCellKey(
    ushort BuildingId,
    byte ZoneIndex,
    byte SegIndex,
    short CellU,
    short CellV);

public sealed class WallCellState
{
    public const ulong HighMaskBits = 0xFFFFFUL; // bits 64..83 (20 bits)

    public WallCellState(WallCellKey key, ulong missingLo = 0UL, ulong missingHi = 0UL)
    {
        Key = key;
        MissingLo = missingLo;
        MissingHi = missingHi & HighMaskBits;
    }

    public WallCellKey Key { get; }
    public ulong MissingLo { get; set; }
    public ulong MissingHi { get; set; }

    public bool AnyMissing => MissingLo != 0UL || (MissingHi & HighMaskBits) != 0UL;

    public int MissingCount =>
        BitOperations.PopCount(MissingLo) + BitOperations.PopCount(MissingHi & HighMaskBits);

    public bool IsMissing(int primIndex)
    {
        if ((uint)primIndex >= WallAssemblyRecipe.ExpectedPrimitiveCount)
        {
            return true;
        }
        return primIndex < 64
            ? ((MissingLo >> primIndex) & 1UL) != 0UL
            : ((MissingHi >> (primIndex - 64)) & 1UL) != 0UL;
    }

    public void SetMissing(int primIndex)
    {
        if ((uint)primIndex >= WallAssemblyRecipe.ExpectedPrimitiveCount)
        {
            return;
        }
        if (primIndex < 64)
        {
            MissingLo |= 1UL << primIndex;
        }
        else
        {
            MissingHi = (MissingHi | (1UL << (primIndex - 64))) & HighMaskBits;
        }
    }

    public byte[] PackMissing11Bytes()
    {
        var buf = new byte[11];
        WriteMissing11Bytes(buf);
        return buf;
    }

    public void WriteMissing11Bytes(Span<byte> dst)
    {
        if (dst.Length < 11)
        {
            throw new ArgumentException("Need at least 11 bytes to pack 84-bit MissingMask.", nameof(dst));
        }
        ulong lo = MissingLo;
        ulong hi = MissingHi & HighMaskBits;
        for (int i = 0; i < 8; i++)
        {
            dst[i] = (byte)(lo >> (i * 8));
        }
        dst[8] = (byte)hi;
        dst[9] = (byte)(hi >> 8);
        dst[10] = (byte)((hi >> 16) & 0x0FUL);
    }

    public static (ulong Lo, ulong Hi) UnpackMissing11Bytes(ReadOnlySpan<byte> src)
    {
        if (src.Length < 11)
        {
            return (0UL, 0UL);
        }
        ulong lo = 0UL;
        for (int i = 0; i < 8; i++)
        {
            lo |= ((ulong)src[i]) << (i * 8);
        }
        ulong hi = ((ulong)src[8]) | (((ulong)src[9]) << 8) | (((ulong)(src[10] & 0x0F)) << 16);
        return (lo, hi & HighMaskBits);
    }

    public static void ComputeOutOfBoundsMask(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        short cellU,
        short cellV,
        out ulong outLo,
        out ulong outHi)
    {
        outLo = 0UL;
        outHi = 0UL;
        int count = Math.Min(recipe.Primitives.Length, WallAssemblyRecipe.ExpectedPrimitiveCount);
        for (int i = 0; i < count; i++)
        {
            if (!seg.TryClipPrimitive(recipe, i, cellU, cellV, out _, out _, out _, out _, out _, out _))
            {
                if (i < 64)
                {
                    outLo |= 1UL << i;
                }
                else
                {
                    outHi |= 1UL << (i - 64);
                }
            }
        }
        outHi &= HighMaskBits;
    }
}

public readonly record struct WallCellUpdate(
    WallCellKey Key,
    ulong MissingLo,
    ulong MissingHi,
    ulong NewlyDetachedLo,
    ulong NewlyDetachedHi);

/// <summary>
/// Ephemeral stack-local mortar bond-graph shock solver for lazy 2.0 m x 2.0 m FortressStone wall cells.
/// Never invoked on load, reload, or late-join (<see cref="ShockSolverInvocationCount"/> stays 0).
/// </summary>
public static class WallCellShockSolver
{
    public const float MinBreachRawDamage = 60f;
    public const int MaxNewCellsPerImpact = 6;
    private const int MaxBatchCells = 40;
    private const int PrimCount = WallAssemblyRecipe.ExpectedPrimitiveCount; // 84
    private const int BondWordsPerCell = 6; // 384 bits >= ~300 bonds
    private const int LinkWordsPerCell = 2; // 128 bits >= ~64 boundary links

    private static int _invocationCount;
    public static int ShockSolverInvocationCount => System.Threading.Volatile.Read(ref _invocationCount);

    public static int SolveImpact(
        WallAssemblyRecipe recipe,
        ushort buildingId,
        byte zoneIndex,
        in WallBaySegment seg,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        TerrainField? terrain,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        out float talusWorldX,
        out float talusWorldZ,
        out float talusRadius,
        out float talusPeakHeight)
    {
        newlyDetachedCount = 0;
        talusWorldX = hitPt.X;
        talusWorldZ = hitPt.Z;
        talusRadius = 0f;
        talusPeakHeight = 0f;
        outUpdatedCells.Clear();

        if (rawDamage < MinBreachRawDamage || recipe.Primitives.Length != PrimCount)
        {
            return 0;
        }

        System.Threading.Interlocked.Increment(ref _invocationCount);

        seg.WorldToLocal(hitPt, out float hitU, out float hitY, out float hitD);
        float clampedHitU = Math.Clamp(hitU, seg.UMin, seg.UMax);
        float clampedHitY = Math.Clamp(hitY, seg.YBot, seg.YTop);
        short centerCu = (short)MathF.Floor(clampedHitU / recipe.CellWidthM);
        short centerCv = (short)MathF.Floor(clampedHitY / recipe.CellHeightM);

        Span<WallCellKey> batchKeys = stackalloc WallCellKey[MaxBatchCells];
        var batchStates = new WallCellState[MaxBatchCells];
        Span<ulong> prevMissingLo = stackalloc ulong[MaxBatchCells];
        Span<ulong> prevMissingHi = stackalloc ulong[MaxBatchCells];
        Span<bool> isNewlyAllocated = stackalloc bool[MaxBatchCells];
        int batchCount = 0;
        int newCellsAllocated = 0;

        int centerSlot = TryAddCellToBatch(
            recipe,
            in seg,
            buildingId,
            zoneIndex,
            cellDict,
            centerCu,
            centerCv,
            allowNew: true,
            bypassNewCellCap: false,
            batchKeys,
            batchStates,
            prevMissingLo,
            prevMissingHi,
            isNewlyAllocated,
            ref batchCount,
            ref newCellsAllocated);
        if (centerSlot < 0)
        {
            return 0;
        }

        // Pre-include any already-decomposed 4-connected neighbors + existing decomposed cells in the segment
        // so connectivity flood and upward gravity cascade couple across all breached cells cleanly.
        TryAddCellToBatch(recipe, in seg, buildingId, zoneIndex, cellDict, (short)(centerCu - 1), centerCv, allowNew: false, bypassNewCellCap: false, batchKeys, batchStates, prevMissingLo, prevMissingHi, isNewlyAllocated, ref batchCount, ref newCellsAllocated);
        TryAddCellToBatch(recipe, in seg, buildingId, zoneIndex, cellDict, (short)(centerCu + 1), centerCv, allowNew: false, bypassNewCellCap: false, batchKeys, batchStates, prevMissingLo, prevMissingHi, isNewlyAllocated, ref batchCount, ref newCellsAllocated);
        TryAddCellToBatch(recipe, in seg, buildingId, zoneIndex, cellDict, centerCu, (short)(centerCv - 1), allowNew: false, bypassNewCellCap: false, batchKeys, batchStates, prevMissingLo, prevMissingHi, isNewlyAllocated, ref batchCount, ref newCellsAllocated);
        TryAddCellToBatch(recipe, in seg, buildingId, zoneIndex, cellDict, centerCu, (short)(centerCv + 1), allowNew: false, bypassNewCellCap: false, batchKeys, batchStates, prevMissingLo, prevMissingHi, isNewlyAllocated, ref batchCount, ref newCellsAllocated);
        foreach (var existingKey in cellDict.Keys)
        {
            if (existingKey.BuildingId == buildingId &&
                existingKey.ZoneIndex == zoneIndex &&
                existingKey.SegIndex == seg.SegIndex)
            {
                TryAddCellToBatch(recipe, in seg, buildingId, zoneIndex, cellDict, existingKey.CellU, existingKey.CellV, allowNew: false, bypassNewCellCap: false, batchKeys, batchStates, prevMissingLo, prevMissingHi, isNewlyAllocated, ref batchCount, ref newCellsAllocated);
            }
        }

        Span<float> stress = stackalloc float[MaxBatchCells * PrimCount];
        Span<ulong> brokenBonds = stackalloc ulong[MaxBatchCells * BondWordsPerCell];
        Span<ulong> brokenLinks = stackalloc ulong[MaxBatchCells * LinkWordsPerCell];
        Span<int> pqNodes = stackalloc int[MaxBatchCells * PrimCount * 2];
        Span<bool> inQueue = stackalloc bool[MaxBatchCells * PrimCount];
        stress.Clear();
        brokenBonds.Clear();
        brokenLinks.Clear();
        inQueue.Clear();

        float blastScale = (rawDamage / 85f) * 0.095f;
        float effRadius = MathF.Max(1.6f, splashRadius);
        float wallHeightSpan = MathF.Max(0.5f, seg.YTop - seg.YBot);
        float wallThick = MathF.Max(0.24f, seg.WallThicknessM);
        float crossCellThreshold = recipe.MortarBondStrength * 0.032f;

        int pqCount = 0;

        for (int slot = 0; slot < batchCount; slot++)
        {
            SeedCellStress(
                recipe,
                in seg,
                slot,
                batchKeys[slot],
                batchStates[slot],
                clampedHitU,
                clampedHitY,
                hitD,
                wallThick,
                effRadius,
                blastScale,
                stress,
                inQueue,
                pqNodes,
                ref pqCount);
        }

        // Priority-wave BFS across mortar bonds and cross-cell boundary links
        while (pqCount > 0)
        {
            // Pop highest-stress node
            int bestIdx = 0;
            float bestStress = stress[pqNodes[0]];
            for (int i = 1; i < pqCount; i++)
            {
                float s = stress[pqNodes[i]];
                if (s > bestStress)
                {
                    bestStress = s;
                    bestIdx = i;
                }
            }
            int gNode = pqNodes[bestIdx];
            pqNodes[bestIdx] = pqNodes[--pqCount];
            inQueue[gNode] = false;

            int slot = gNode / PrimCount;
            int pid = gNode - slot * PrimCount;
            var key = batchKeys[slot];
            var st = batchStates[slot];
            if (st.IsMissing(pid))
            {
                continue;
            }

            float su = stress[gNode];
            float nodeYMid = key.CellV * recipe.CellHeightM + recipe.Primitives[pid].CenterY;
            float normH = Math.Clamp((nodeYMid - seg.YBot) / wallHeightSpan, 0f, 1f);

            int[] bondIds = recipe.BondIndicesByNode[pid];
            for (int bi = 0; bi < bondIds.Length; bi++)
            {
                int bId = bondIds[bi];
                ref readonly var bond = ref recipe.Bonds[bId];
                int other = bond.NodeA == pid ? bond.NodeB : bond.NodeA;
                if (st.IsMissing(other))
                {
                    continue;
                }

                float res = recipe.ComputeBondResistance(in bond, normH);
                if (su > res)
                {
                    int word = bId >> 6;
                    if (word < BondWordsPerCell)
                    {
                        brokenBonds[slot * BondWordsPerCell + word] |= 1UL << (bId & 63);
                    }

                    float nextS = (su - res * 0.30f) * 0.72f;
                    int otherG = slot * PrimCount + other;
                    if (nextS > stress[otherG] && nextS > 0.004f)
                    {
                        stress[otherG] = nextS;
                        if (!inQueue[otherG] && pqCount < pqNodes.Length)
                        {
                            inQueue[otherG] = true;
                            pqNodes[pqCount++] = otherG;
                        }
                    }
                }
            }

            int[] linkIds = recipe.BoundaryLinkIndicesByNode[pid];
            for (int li = 0; li < linkIds.Length; li++)
            {
                int lId = linkIds[li];
                ref readonly var link = ref recipe.BoundaryLinks[lId];
                short nCu = (short)(key.CellU + link.NeighborDx);
                short nCv = (short)(key.CellV + link.NeighborDy);
                if (!seg.OverlapsCell(nCu, nCv, recipe.CellWidthM, recipe.CellHeightM))
                {
                    continue;
                }

                float res = recipe.ComputeBoundaryBondResistance(in link, normH);
                if (su > res)
                {
                    int word = lId >> 6;
                    if (word < LinkWordsPerCell)
                    {
                        brokenLinks[slot * LinkWordsPerCell + word] |= 1UL << (lId & 63);
                    }

                    float nextS = (su - res * 0.30f) * 0.68f;
                    int nSlot = TryAddCellToBatch(
                        recipe,
                        in seg,
                        buildingId,
                        zoneIndex,
                        cellDict,
                        nCu,
                        nCv,
                        allowNew: nextS > crossCellThreshold,
                        bypassNewCellCap: false,
                        batchKeys,
                        batchStates,
                        prevMissingLo,
                        prevMissingHi,
                        isNewlyAllocated,
                        ref batchCount,
                        ref newCellsAllocated);
                    if (nSlot >= 0)
                    {
                        // Also mark reverse boundary link on neighbor slot as broken so flood is symmetric
                        int[] revLinks = recipe.BoundaryLinkIndicesByNode[link.NodeNeighbor];
                        for (int ri = 0; ri < revLinks.Length; ri++)
                        {
                            int rlId = revLinks[ri];
                            ref readonly var rLink = ref recipe.BoundaryLinks[rlId];
                            if (rLink.NeighborDx == -link.NeighborDx &&
                                rLink.NeighborDy == -link.NeighborDy &&
                                rLink.NodeNeighbor == link.NodeLocal)
                            {
                                int rWord = rlId >> 6;
                                if (rWord < LinkWordsPerCell)
                                {
                                    brokenLinks[nSlot * LinkWordsPerCell + rWord] |= 1UL << (rlId & 63);
                                }
                                break;
                            }
                        }

                        if (!batchStates[nSlot].IsMissing(link.NodeNeighbor))
                        {
                            int nG = nSlot * PrimCount + link.NodeNeighbor;
                            if (nextS > stress[nG] && nextS > 0.004f)
                            {
                                stress[nG] = nextS;
                                if (!inQueue[nG] && pqCount < pqNodes.Length)
                                {
                                    inQueue[nG] = true;
                                    pqNodes[pqCount++] = nG;
                                }
                            }
                        }
                    }
                }
            }
        }

        // Fixed-point connectivity flood + upward cross-cell gravity cascade + bearing pruning.
        // Whenever any cell loses top-course (c7) stones directly beneath an undecomposed upper cell (cu, cv+1),
        // lazily decompose (cu, cv+1) without horizontal blast-cap truncation so no intact cell ever hovers over void.
        Span<bool> anchored = stackalloc bool[MaxBatchCells * PrimCount];
        Span<bool> prunedByGravity = stackalloc bool[MaxBatchCells * PrimCount];
        Span<int> floodQueue = stackalloc int[MaxBatchCells * PrimCount];
        Span<bool> directSupport = stackalloc bool[MaxBatchCells * PrimCount];
        prunedByGravity.Clear();

        for (int cascadePass = 0; cascadePass < 16; cascadePass++)
        {
            RunConnectivityFlood(
                recipe,
                in seg,
                buildingId,
                zoneIndex,
                terrain,
                cellDict,
                batchKeys,
                batchStates,
                batchCount,
                stress,
                brokenBonds,
                brokenLinks,
                prunedByGravity,
                anchored,
                floodQueue);

            PruneUnsupportedPrimitives(
                recipe,
                in seg,
                buildingId,
                zoneIndex,
                terrain,
                cellDict,
                batchKeys,
                batchStates,
                batchCount,
                anchored,
                prunedByGravity,
                directSupport);

            bool expandedUpward = false;
            int snapCount = batchCount;
            for (int slot = 0; slot < snapCount; slot++)
            {
                var key = batchKeys[slot];
                var st = batchStates[slot];
                short upCv = (short)(key.CellV + 1);
                if (!seg.OverlapsCell(key.CellU, upCv, recipe.CellWidthM, recipe.CellHeightM))
                {
                    continue;
                }
                if (FindBatchSlot(batchKeys, batchCount, key.CellU, upCv) >= 0)
                {
                    continue;
                }
                if (!HasMissingTopCourseSupport(recipe, in seg, key.CellU, key.CellV, st, anchored, slot))
                {
                    continue;
                }

                int upSlot = TryAddCellToBatch(
                    recipe,
                    in seg,
                    buildingId,
                    zoneIndex,
                    cellDict,
                    key.CellU,
                    upCv,
                    allowNew: true,
                    bypassNewCellCap: true,
                    batchKeys,
                    batchStates,
                    prevMissingLo,
                    prevMissingHi,
                    isNewlyAllocated,
                    ref batchCount,
                    ref newCellsAllocated);
                if (upSlot >= 0)
                {
                    expandedUpward = true;
                }
            }

            if (!expandedUpward)
            {
                break;
            }
        }

        float detachedMassKg = 0f;
        float sumDetU = 0f;
        int cellsChanged = 0;

        for (int slot = 0; slot < batchCount; slot++)
        {
            var key = batchKeys[slot];
            var st = batchStates[slot];
            ulong newDetLo = 0UL;
            ulong newDetHi = 0UL;

            for (int pid = 0; pid < PrimCount; pid++)
            {
                if (st.IsMissing(pid))
                {
                    continue;
                }
                int gIdx = slot * PrimCount + pid;
                if (!anchored[gIdx])
                {
                    st.SetMissing(pid);
                    if (pid < 64)
                    {
                        newDetLo |= 1UL << pid;
                    }
                    else
                    {
                        newDetHi |= 1UL << (pid - 64);
                    }
                    newlyDetachedCount++;
                    detachedMassKg += recipe.Primitives[pid].MassKg;
                    sumDetU += key.CellU * recipe.CellWidthM + recipe.Primitives[pid].CenterU;
                }
            }

            bool anyDetachedHere = newDetLo != 0UL || newDetHi != 0UL;
            if (isNewlyAllocated[slot])
            {
                // Commit newly decomposed cell if any stones detached OR if it's the direct impact cell
                if (anyDetachedHere || slot == centerSlot)
                {
                    cellDict[key] = st;
                    cellsChanged++;
                    outUpdatedCells.Add(new WallCellUpdate(key, st.MissingLo, st.MissingHi, newDetLo, newDetHi));
                }
            }
            else if (anyDetachedHere)
            {
                cellsChanged++;
                outUpdatedCells.Add(new WallCellUpdate(key, st.MissingLo, st.MissingHi, newDetLo, newDetHi));
            }
        }

        if (newlyDetachedCount > 0)
        {
            float meanU = sumDetU / newlyDetachedCount;
            Vector3 toePos = seg.LocalToWorld(Math.Clamp(meanU, seg.UMin, seg.UMax), seg.YBot, 1.05f);
            talusWorldX = toePos.X;
            talusWorldZ = toePos.Z;
            talusRadius = Math.Clamp(2.2f + MathF.Sqrt(newlyDetachedCount) * 0.35f, 2.5f, 6.2f);
            talusPeakHeight = Math.Clamp(0.28f + (detachedMassKg / 2600f) * 0.34f, 0.28f, 0.85f);
        }

        return cellsChanged;
    }

    private static int TryAddCellToBatch(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        Dictionary<WallCellKey, WallCellState> cellDict,
        short cu,
        short cv,
        bool allowNew,
        bool bypassNewCellCap,
        Span<WallCellKey> batchKeys,
        WallCellState[] batchStates,
        Span<ulong> prevMissingLo,
        Span<ulong> prevMissingHi,
        Span<bool> isNewlyAllocated,
        ref int batchCount,
        ref int newCellsAllocated)
    {
        if (!seg.OverlapsCell(cu, cv, recipe.CellWidthM, recipe.CellHeightM))
        {
            return -1;
        }
        var key = new WallCellKey(buildingId, zoneIndex, seg.SegIndex, cu, cv);
        for (int i = 0; i < batchCount; i++)
        {
            if (batchKeys[i] == key)
            {
                return i;
            }
        }
        if (batchCount >= MaxBatchCells)
        {
            return -1;
        }
        bool existed = cellDict.TryGetValue(key, out var existing);
        if (!existed)
        {
            if (!allowNew || (!bypassNewCellCap && newCellsAllocated >= MaxNewCellsPerImpact))
            {
                return -1;
            }
            WallCellState.ComputeOutOfBoundsMask(recipe, in seg, cu, cv, out ulong oobLo, out ulong oobHi);
            existing = new WallCellState(key, oobLo, oobHi);
            if (!bypassNewCellCap)
            {
                newCellsAllocated++;
            }
        }

        int idx = batchCount++;
        batchKeys[idx] = key;
        batchStates[idx] = existing!;
        prevMissingLo[idx] = existing!.MissingLo;
        prevMissingHi[idx] = existing.MissingHi;
        isNewlyAllocated[idx] = !existed;
        return idx;
    }

    private static void RunConnectivityFlood(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        TerrainField? terrain,
        IReadOnlyDictionary<WallCellKey, WallCellState> cellDict,
        ReadOnlySpan<WallCellKey> batchKeys,
        WallCellState[] batchStates,
        int batchCount,
        ReadOnlySpan<float> stress,
        ReadOnlySpan<ulong> brokenBonds,
        ReadOnlySpan<ulong> brokenLinks,
        ReadOnlySpan<bool> prunedByGravity,
        Span<bool> anchored,
        Span<int> floodQueue)
    {
        anchored.Slice(0, batchCount * PrimCount).Clear();
        int floodHead = 0;
        int floodTail = 0;

        for (int slot = 0; slot < batchCount; slot++)
        {
            var key = batchKeys[slot];
            var st = batchStates[slot];
            for (int pid = 0; pid < PrimCount; pid++)
            {
                if (st.IsMissing(pid))
                {
                    continue;
                }
                if (!seg.TryClipPrimitive(recipe, pid, key.CellU, key.CellV, out float u0, out float u1, out float y0, out float y1, out float d0, out float d1))
                {
                    continue;
                }

                // Direct crater pulverization threshold: core hit blocks lose anchor privilege
                int gIdx = slot * PrimCount + pid;
                if (stress[gIdx] >= 0.048f || prunedByGravity[gIdx])
                {
                    continue;
                }

                bool isAnchor = false;
                if (y0 <= seg.YBot + 0.35f)
                {
                    isAnchor = true;
                }
                else if (terrain is not null)
                {
                    Vector3 wp = seg.LocalToWorld(0.5f * (u0 + u1), y0, 0.5f * (d0 + d1));
                    if (y0 <= terrain.SampleHeight(wp.X, wp.Z) + 0.25f)
                    {
                        isAnchor = true;
                    }
                }

                if (!isAnchor && (u0 <= seg.UMin + 0.28f || u1 >= seg.UMax - 0.28f))
                {
                    isAnchor = true;
                }

                if (!isAnchor && recipe.Primitives[pid].AnchoredToIntactNeighbor)
                {
                    short leftCu = (short)(key.CellU - 1);
                    if (seg.OverlapsCell(leftCu, key.CellV, recipe.CellWidthM, recipe.CellHeightM) &&
                        FindBatchSlot(batchKeys, batchCount, leftCu, key.CellV) < 0 &&
                        !cellDict.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, leftCu, key.CellV)))
                    {
                        isAnchor = true;
                    }
                }

                if (!isAnchor)
                {
                    int[] lIds = recipe.BoundaryLinkIndicesByNode[pid];
                    for (int li = 0; li < lIds.Length; li++)
                    {
                        int lId = lIds[li];
                        int word = lId >> 6;
                        if (word < LinkWordsPerCell && (brokenLinks[slot * LinkWordsPerCell + word] & (1UL << (lId & 63))) != 0UL)
                        {
                            continue;
                        }
                        ref readonly var link = ref recipe.BoundaryLinks[lId];
                        short nCu = (short)(key.CellU + link.NeighborDx);
                        short nCv = (short)(key.CellV + link.NeighborDy);
                        if (!seg.OverlapsCell(nCu, nCv, recipe.CellWidthM, recipe.CellHeightM))
                        {
                            continue;
                        }
                        if (!seg.TryClipPrimitive(recipe, link.NodeNeighbor, nCu, nCv, out _, out _, out _, out _, out _, out _))
                        {
                            continue;
                        }
                        if (FindBatchSlot(batchKeys, batchCount, nCu, nCv) < 0 &&
                            !cellDict.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, nCu, nCv)))
                        {
                            isAnchor = true;
                            break;
                        }
                    }
                }

                if (isAnchor)
                {
                    anchored[gIdx] = true;
                    floodQueue[floodTail++] = gIdx;
                }
            }
        }

        while (floodHead < floodTail)
        {
            int gIdx = floodQueue[floodHead++];
            int slot = gIdx / PrimCount;
            int pid = gIdx - slot * PrimCount;
            var key = batchKeys[slot];
            var st = batchStates[slot];

            int[] bIds = recipe.BondIndicesByNode[pid];
            for (int bi = 0; bi < bIds.Length; bi++)
            {
                int bId = bIds[bi];
                int word = bId >> 6;
                if (word < BondWordsPerCell && (brokenBonds[slot * BondWordsPerCell + word] & (1UL << (bId & 63))) != 0UL)
                {
                    continue;
                }
                ref readonly var bond = ref recipe.Bonds[bId];
                int other = bond.NodeA == pid ? bond.NodeB : bond.NodeA;
                if (st.IsMissing(other))
                {
                    continue;
                }
                int otherG = slot * PrimCount + other;
                if (!anchored[otherG] && stress[otherG] < 0.048f && !prunedByGravity[otherG])
                {
                    anchored[otherG] = true;
                    floodQueue[floodTail++] = otherG;
                }
            }

            int[] lIds = recipe.BoundaryLinkIndicesByNode[pid];
            for (int li = 0; li < lIds.Length; li++)
            {
                int lId = lIds[li];
                int word = lId >> 6;
                if (word < LinkWordsPerCell && (brokenLinks[slot * LinkWordsPerCell + word] & (1UL << (lId & 63))) != 0UL)
                {
                    continue;
                }
                ref readonly var link = ref recipe.BoundaryLinks[lId];
                int nSlot = FindBatchSlot(batchKeys, batchCount, (short)(key.CellU + link.NeighborDx), (short)(key.CellV + link.NeighborDy));
                if (nSlot < 0 || batchStates[nSlot].IsMissing(link.NodeNeighbor))
                {
                    continue;
                }
                int otherG = nSlot * PrimCount + link.NodeNeighbor;
                if (!anchored[otherG] && stress[otherG] < 0.048f && !prunedByGravity[otherG])
                {
                    anchored[otherG] = true;
                    floodQueue[floodTail++] = otherG;
                }
            }
        }
    }

    private static bool HasMissingTopCourseSupport(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        short cu,
        short cv,
        WallCellState state,
        ReadOnlySpan<bool> anchored,
        int slot)
    {
        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);
        for (int pid = 0; pid < primCount; pid++)
        {
            ref readonly var prim = ref recipe.Primitives[pid];
            if (prim.Course != 7 && prim.YMaxM < recipe.CellHeightM - 0.05f)
            {
                continue;
            }
            if (!seg.TryClipPrimitive(recipe, pid, cu, cv, out _, out _, out _, out _, out _, out _))
            {
                continue;
            }
            if (state.IsMissing(pid) || !anchored[slot * PrimCount + pid])
            {
                return true;
            }
        }
        return false;
    }

    private static void SeedCellStress(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        int slot,
        in WallCellKey key,
        WallCellState state,
        float clampedHitU,
        float clampedHitY,
        float hitD,
        float wallThick,
        float effRadius,
        float blastScale,
        Span<float> stress,
        Span<bool> inQueue,
        Span<int> pqNodes,
        ref int pqCount)
    {
        for (int pid = 0; pid < PrimCount; pid++)
        {
            if (state.IsMissing(pid))
            {
                continue;
            }
            if (!seg.TryClipPrimitive(recipe, pid, key.CellU, key.CellV, out float u0, out float u1, out float y0, out float y1, out float d0, out float d1))
            {
                continue;
            }
            float du = 0.5f * (u0 + u1) - clampedHitU;
            float dy = 0.5f * (y0 + y1) - clampedHitY;
            float dMid = 0.5f * (d0 + d1);
            float dd = (dMid - Math.Clamp(hitD, -wallThick, 0f)) * 0.30f;
            float distSq = du * du + dy * dy + dd * dd;
            if (distSq > effRadius * effRadius * 1.44f)
            {
                continue;
            }
            float falloff = 1f / (1f + distSq / (0.72f * 0.72f));
            float dirExp = 0.84f + 0.16f * Math.Clamp(1f + dMid / wallThick, 0f, 1f);
            float s = blastScale * falloff * dirExp;
            int gIdx = slot * PrimCount + pid;
            if (s > stress[gIdx])
            {
                stress[gIdx] = s;
                if (!inQueue[gIdx] && pqCount < pqNodes.Length)
                {
                    inQueue[gIdx] = true;
                    pqNodes[pqCount++] = gIdx;
                }
            }
        }
    }

    private static int FindBatchSlot(ReadOnlySpan<WallCellKey> batchKeys, int batchCount, short cu, short cv)
    {
        for (int i = 0; i < batchCount; i++)
        {
            if (batchKeys[i].CellU == cu && batchKeys[i].CellV == cv)
            {
                return i;
            }
        }
        return -1;
    }

    public static bool AuditCellHasNoFloatingPrimitives(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        in WallCellKey key,
        WallCellState cell,
        IReadOnlyDictionary<WallCellKey, WallCellState> allCells,
        TerrainField? terrain,
        out string failureReason)
    {
        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);
        for (int pid = 0; pid < primCount; pid++)
        {
            if (cell.IsMissing(pid))
            {
                continue;
            }
            if (!IsPrimitiveSupported(
                recipe,
                in seg,
                key.BuildingId,
                key.ZoneIndex,
                key.CellU,
                key.CellV,
                pid,
                terrain,
                batchKeys: ReadOnlySpan<WallCellKey>.Empty,
                batchStates: Array.Empty<WallCellState>(),
                batchCount: 0,
                anchored: ReadOnlySpan<bool>.Empty,
                directSupport: ReadOnlySpan<bool>.Empty,
                overrideCell: cell,
                allCells))
            {
                failureReason = $"Primitive pid={pid} ({recipe.Primitives[pid].Role}) in cell ({key.CellU},{key.CellV}) has no vertical/structural bearing support.";
                return false;
            }
        }
        failureReason = string.Empty;
        return true;
    }

    public static bool AuditSegmentHasNoFloatingIntactCellsOverVoid(
        WallAssemblyRecipe recipe,
        ushort buildingId,
        byte zoneIndex,
        in WallBaySegment seg,
        IReadOnlyDictionary<WallCellKey, WallCellState> allCells,
        TerrainField? terrain,
        out string failureReason)
    {
        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);
        foreach (var kv in allCells)
        {
            var key = kv.Key;
            if (key.BuildingId != buildingId || key.ZoneIndex != zoneIndex || key.SegIndex != seg.SegIndex)
            {
                continue;
            }
            var cell = kv.Value;
            short upCv = (short)(key.CellV + 1);
            if (!seg.OverlapsCell(key.CellU, upCv, recipe.CellWidthM, recipe.CellHeightM))
            {
                continue;
            }
            var upKey = new WallCellKey(buildingId, zoneIndex, seg.SegIndex, key.CellU, upCv);
            if (allCells.ContainsKey(upKey))
            {
                continue;
            }

            int topTotal = 0;
            int topMissing = 0;
            for (int pid = 0; pid < primCount; pid++)
            {
                ref readonly var prim = ref recipe.Primitives[pid];
                if (prim.Course != 7 && prim.YMaxM < recipe.CellHeightM - 0.05f)
                {
                    continue;
                }
                if (!seg.TryClipPrimitive(recipe, pid, key.CellU, key.CellV, out _, out _, out _, out _, out _, out _))
                {
                    continue;
                }
                topTotal++;
                if (cell.IsMissing(pid))
                {
                    topMissing++;
                }
            }
            if (topTotal > 0 && topMissing * 2 >= topTotal)
            {
                failureReason = $"Intact cell ({key.CellU},{upCv}) floats over decomposed cell ({key.CellU},{key.CellV}) missing {topMissing}/{topTotal} top-course primitives.";
                return false;
            }
            if (topMissing > 0)
            {
                WallCellState.ComputeOutOfBoundsMask(recipe, in seg, key.CellU, upCv, out ulong oobLo, out ulong oobHi);
                var probeCell = new WallCellState(upKey, oobLo, oobHi);
                for (int pid = 0; pid < primCount; pid++)
                {
                    if (probeCell.IsMissing(pid) || recipe.Primitives[pid].Course != 0)
                    {
                        continue;
                    }
                    if (!IsPrimitiveSupported(
                        recipe,
                        in seg,
                        buildingId,
                        zoneIndex,
                        key.CellU,
                        upCv,
                        pid,
                        terrain,
                        batchKeys: ReadOnlySpan<WallCellKey>.Empty,
                        batchStates: Array.Empty<WallCellState>(),
                        batchCount: 0,
                        anchored: ReadOnlySpan<bool>.Empty,
                        directSupport: ReadOnlySpan<bool>.Empty,
                        overrideCell: probeCell,
                        allCells))
                    {
                        failureReason = $"Intact cell ({key.CellU},{upCv}) Course-0 primitive pid={pid} ({recipe.Primitives[pid].Role}) lacks support above ({key.CellU},{key.CellV}) (missing {topMissing}/{topTotal} top-course stones).";
                        return false;
                    }
                }
            }
        }
        failureReason = string.Empty;
        return true;
    }

    private static void PruneUnsupportedPrimitives(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        TerrainField? terrain,
        IReadOnlyDictionary<WallCellKey, WallCellState> cellDict,
        ReadOnlySpan<WallCellKey> batchKeys,
        WallCellState[] batchStates,
        int batchCount,
        Span<bool> anchored,
        Span<bool> prunedByGravity,
        Span<bool> directSupport)
    {
        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);
        bool prunedAny;
        int iter = 0;
        do
        {
            prunedAny = false;
            // Precompute direct vertical/bearing support (without horizontal arch pins) so horizontal
            // lateral pinning cannot self-sustain in a floating cycle across 2m-4m empty spans.
            for (int slot = 0; slot < batchCount; slot++)
            {
                var key = batchKeys[slot];
                var st = batchStates[slot];
                for (int pid = 0; pid < primCount; pid++)
                {
                    int gIdx = slot * PrimCount + pid;
                    if (!anchored[gIdx] || st.IsMissing(pid))
                    {
                        directSupport[gIdx] = false;
                        continue;
                    }
                    directSupport[gIdx] = HasDirectBearingSupport(
                        recipe,
                        in seg,
                        buildingId,
                        zoneIndex,
                        key.CellU,
                        key.CellV,
                        pid,
                        terrain,
                        batchKeys,
                        batchStates,
                        batchCount,
                        anchored,
                        overrideCell: null,
                        cellDict);
                }
            }

            for (int slot = 0; slot < batchCount; slot++)
            {
                var key = batchKeys[slot];
                var st = batchStates[slot];
                for (int pid = 0; pid < primCount; pid++)
                {
                    int gIdx = slot * PrimCount + pid;
                    if (!anchored[gIdx] || st.IsMissing(pid))
                    {
                        continue;
                    }
                    if (!IsPrimitiveSupported(
                        recipe,
                        in seg,
                        buildingId,
                        zoneIndex,
                        key.CellU,
                        key.CellV,
                        pid,
                        terrain,
                        batchKeys,
                        batchStates,
                        batchCount,
                        anchored,
                        directSupport,
                        overrideCell: null,
                        cellDict))
                    {
                        anchored[gIdx] = false;
                        prunedByGravity[gIdx] = true;
                        prunedAny = true;
                    }
                }
            }
        }
        while (prunedAny && ++iter < 64);
    }

    private static bool HasDirectBearingSupport(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        short cu,
        short cv,
        int pid,
        TerrainField? terrain,
        ReadOnlySpan<WallCellKey> batchKeys,
        WallCellState[] batchStates,
        int batchCount,
        ReadOnlySpan<bool> anchored,
        WallCellState? overrideCell,
        IReadOnlyDictionary<WallCellKey, WallCellState> allCells)
    {
        if (!seg.TryClipPrimitive(recipe, pid, cu, cv, out float u0, out float u1, out float y0, out float y1, out float d0, out float d1))
        {
            return true;
        }

        ref readonly var prim = ref recipe.Primitives[pid];
        if (y0 <= seg.YBot + 0.35f)
        {
            return true;
        }
        if (terrain is not null)
        {
            Vector3 wp = seg.LocalToWorld(0.5f * (u0 + u1), y0, 0.5f * (d0 + d1));
            if (y0 <= terrain.SampleHeight(wp.X, wp.Z) + 0.25f)
            {
                return true;
            }
        }
        if (prim.AnchoredToIntactNeighbor &&
            IsCellIntact(seg, buildingId, zoneIndex, (short)(cu - 1), cv, recipe, batchKeys, batchCount, allCells))
        {
            return true;
        }

        float selfMidU = 0.5f * (u0 + u1);
        float selfMidY = 0.5f * (y0 + y1);
        float selfMidD = 0.5f * (d0 + d1);

        float outerSplitD = -0.18f * MathF.Min(1f, seg.WallThicknessM / recipe.DefaultWallThicknessM);
        float bedMinU = float.PositiveInfinity;
        float bedMaxU = float.NegativeInfinity;
        float outerBedMinU = float.PositiveInfinity;
        float outerBedMaxU = float.NegativeInfinity;
        float innerBedMinU = float.PositiveInfinity;
        float innerBedMaxU = float.NegativeInfinity;
        bool hasInnerTailClampAbove = false;
        bool hasFrontParement = false;

        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);

        // Pass 0:(0,0), 1:(0,-1), 2:(-1,0), 3:(+1,0), 4:(+1,-1), 5:(0,+1)
        for (int pass = 0; pass < 6; pass++)
        {
            short nCu = pass == 2 ? (short)(cu - 1) : (pass == 3 || pass == 4) ? (short)(cu + 1) : cu;
            short nCv = (pass == 1 || pass == 4) ? (short)(cv - 1) : pass == 5 ? (short)(cv + 1) : cv;
            if (!seg.OverlapsCell(nCu, nCv, recipe.CellWidthM, recipe.CellHeightM))
            {
                continue;
            }

            int nSlot = pass == 0 && overrideCell is not null
                ? -1
                : FindBatchSlot(batchKeys, batchCount, nCu, nCv);
            WallCellState? nCell = null;
            bool nIntact = false;
            if (pass == 0 && overrideCell is not null)
            {
                nCell = overrideCell;
            }
            else if (nSlot >= 0)
            {
                nCell = batchStates[nSlot];
            }
            else if (allCells.TryGetValue(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, nCu, nCv), out var dictCell))
            {
                nCell = dictCell;
            }
            else
            {
                nIntact = true;
            }

            for (int otherPid = 0; otherPid < primCount; otherPid++)
            {
                if (pass == 0 && otherPid == pid)
                {
                    continue;
                }
                if (nSlot >= 0)
                {
                    if (!anchored[nSlot * PrimCount + otherPid] || nCell!.IsMissing(otherPid))
                    {
                        continue;
                    }
                }
                else if (!nIntact && nCell!.IsMissing(otherPid))
                {
                    continue;
                }

                if (!seg.TryClipPrimitive(recipe, otherPid, nCu, nCv, out float ou0, out float ou1, out float oy0, out float oy1, out float od0, out float od1))
                {
                    continue;
                }

                float oMidU = 0.5f * (ou0 + ou1);
                float oMidY = 0.5f * (oy0 + oy1);
                float oMidD = 0.5f * (od0 + od1);
                float overlapU = MathF.Min(u1, ou1) - MathF.Max(u0, ou0);
                float overlapY = MathF.Min(y1, oy1) - MathF.Max(y0, oy0);
                float overlapD = MathF.Min(d1, od1) - MathF.Max(d0, od0);
                var otherRole = recipe.Primitives[otherPid].Role;

                float reqDepthOverlap = prim.Role == WallPrimitiveRole.Blocage ? 0.01f : 0.04f;
                if ((pass == 0 || pass == 1 || pass == 3 || pass == 4) &&
                    oMidY < selfMidY - 0.04f &&
                    oy1 >= y0 - 0.06f &&
                    overlapU >= 0.04f &&
                    overlapD >= reqDepthOverlap)
                {
                    bedMinU = MathF.Min(bedMinU, MathF.Max(u0, ou0));
                    bedMaxU = MathF.Max(bedMaxU, MathF.Min(u1, ou1));

                    if (prim.Role == WallPrimitiveRole.Boutisse)
                    {
                        float outerOvD = MathF.Min(d1, od1) - MathF.Max(outerSplitD, od0);
                        if (outerOvD >= 0.04f)
                        {
                            outerBedMinU = MathF.Min(outerBedMinU, MathF.Max(u0, ou0));
                            outerBedMaxU = MathF.Max(outerBedMaxU, MathF.Min(u1, ou1));
                        }
                        float innerOvD = MathF.Min(outerSplitD, od1) - MathF.Max(d0, od0);
                        if (innerOvD >= 0.04f)
                        {
                            innerBedMinU = MathF.Min(innerBedMinU, MathF.Max(u0, ou0));
                            innerBedMaxU = MathF.Max(innerBedMaxU, MathF.Min(u1, ou1));
                        }
                    }
                }

                if ((pass == 0 || pass == 2 || pass == 3) &&
                    prim.Role == WallPrimitiveRole.Blocage &&
                    otherRole == WallPrimitiveRole.OuterMoellon &&
                    oMidD > selfMidD &&
                    overlapU >= 0.02f &&
                    overlapY >= 0.02f)
                {
                    hasFrontParement = true;
                }

                // Boutisse counterweight: inner tail clamped from above by intact cell or independently-straddling masonry
                if ((pass == 0 || pass == 5) &&
                    prim.Role == WallPrimitiveRole.Boutisse &&
                    oMidY > selfMidY + 0.04f &&
                    oy0 <= y1 + 0.06f &&
                    overlapU >= 0.04f)
                {
                    float innerAboveOvD = MathF.Min(outerSplitD, od1) - MathF.Max(d0, od0);
                    if (innerAboveOvD >= 0.04f && (nIntact || oMidU < u0 || oMidU > u1))
                    {
                        hasInnerTailClampAbove = true;
                    }
                }
            }
        }

        const float bedOverhangTol = 0.055f;
        bool hasBedBelow = bedMaxU > bedMinU && selfMidU >= bedMinU - bedOverhangTol && selfMidU <= bedMaxU + bedOverhangTol;
        if (prim.Role == WallPrimitiveRole.Boutisse)
        {
            bool hasOuterBed = outerBedMaxU > outerBedMinU && selfMidU >= outerBedMinU - bedOverhangTol && selfMidU <= outerBedMaxU + bedOverhangTol;
            bool hasInnerTailBed = innerBedMaxU > innerBedMinU && selfMidU >= innerBedMinU - bedOverhangTol && selfMidU <= innerBedMaxU + bedOverhangTol;
            return hasOuterBed || (hasInnerTailBed && hasInnerTailClampAbove);
        }

        return prim.Role switch
        {
            WallPrimitiveRole.Blocage => hasBedBelow || hasFrontParement,
            WallPrimitiveRole.OuterMoellon or WallPrimitiveRole.InnerMoellon => hasBedBelow,
            _ => hasBedBelow
        };
    }

    private static bool IsPrimitiveSupported(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        short cu,
        short cv,
        int pid,
        TerrainField? terrain,
        ReadOnlySpan<WallCellKey> batchKeys,
        WallCellState[] batchStates,
        int batchCount,
        ReadOnlySpan<bool> anchored,
        ReadOnlySpan<bool> directSupport,
        WallCellState? overrideCell,
        IReadOnlyDictionary<WallCellKey, WallCellState> allCells)
    {
        if (!seg.TryClipPrimitive(recipe, pid, cu, cv, out float u0, out float u1, out float y0, out float y1, out float d0, out float d1))
        {
            return true; // out-of-bounds already stripped
        }

        if (HasDirectBearingSupport(
            recipe,
            in seg,
            buildingId,
            zoneIndex,
            cu,
            cv,
            pid,
            terrain,
            batchKeys,
            batchStates,
            batchCount,
            anchored,
            overrideCell,
            allCells))
        {
            return true;
        }

        ref readonly var prim = ref recipe.Primitives[pid];
        if (prim.Role == WallPrimitiveRole.Blocage)
        {
            return false;
        }

        float selfMidU = 0.5f * (u0 + u1);
        bool hasGroundedLeftPin = u0 <= seg.UMin + 0.28f;
        bool hasGroundedRightPin = u1 >= seg.UMax - 0.28f;
        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);

        // Grounded lateral pins (1-stone keystone / lintel only: pinning neighbor must have direct bearing or be intact)
        for (int pass = 0; pass < 3; pass++)
        {
            short nCu = pass == 1 ? (short)(cu - 1) : pass == 2 ? (short)(cu + 1) : cu;
            if (!seg.OverlapsCell(nCu, cv, recipe.CellWidthM, recipe.CellHeightM))
            {
                continue;
            }

            int nSlot = pass == 0 && overrideCell is not null
                ? -1
                : FindBatchSlot(batchKeys, batchCount, nCu, cv);
            WallCellState? nCell = null;
            bool nIntact = false;
            if (pass == 0 && overrideCell is not null)
            {
                nCell = overrideCell;
            }
            else if (nSlot >= 0)
            {
                nCell = batchStates[nSlot];
            }
            else if (allCells.TryGetValue(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, nCu, cv), out var dictCell))
            {
                nCell = dictCell;
            }
            else
            {
                nIntact = true;
            }

            for (int otherPid = 0; otherPid < primCount; otherPid++)
            {
                if (pass == 0 && otherPid == pid)
                {
                    continue;
                }
                if (nSlot >= 0)
                {
                    int otherG = nSlot * PrimCount + otherPid;
                    if (!anchored[otherG] || nCell!.IsMissing(otherPid))
                    {
                        continue;
                    }
                    if (!directSupport.IsEmpty && !directSupport[otherG])
                    {
                        continue;
                    }
                }
                else if (!nIntact)
                {
                    if (nCell!.IsMissing(otherPid))
                    {
                        continue;
                    }
                    if (!HasDirectBearingSupport(
                        recipe,
                        in seg,
                        buildingId,
                        zoneIndex,
                        nCu,
                        cv,
                        otherPid,
                        terrain,
                        batchKeys,
                        batchStates,
                        batchCount,
                        anchored,
                        pass == 0 ? overrideCell : nCell,
                        allCells))
                    {
                        continue;
                    }
                }

                if (!seg.TryClipPrimitive(recipe, otherPid, nCu, cv, out float ou0, out float ou1, out float oy0, out float oy1, out float od0, out float od1))
                {
                    continue;
                }

                float oMidU = 0.5f * (ou0 + ou1);
                float overlapY = MathF.Min(y1, oy1) - MathF.Max(y0, oy0);
                float overlapD = MathF.Min(d1, od1) - MathF.Max(d0, od0);
                if (overlapY < 0.03f || overlapD < 0.04f)
                {
                    continue;
                }

                if ((pass == 0 || pass == 1) && oMidU < selfMidU - 0.04f && ou1 >= u0 - 0.06f)
                {
                    hasGroundedLeftPin = true;
                }
                if ((pass == 0 || pass == 2) && oMidU > selfMidU + 0.04f && ou0 <= u1 + 0.06f)
                {
                    hasGroundedRightPin = true;
                }
            }
        }

        return hasGroundedLeftPin && hasGroundedRightPin;
    }

    private static bool IsCellIntact(
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        short cu,
        short cv,
        WallAssemblyRecipe recipe,
        ReadOnlySpan<WallCellKey> batchKeys,
        int batchCount,
        IReadOnlyDictionary<WallCellKey, WallCellState> allCells)
    {
        if (!seg.OverlapsCell(cu, cv, recipe.CellWidthM, recipe.CellHeightM))
        {
            return false;
        }
        if (FindBatchSlot(batchKeys, batchCount, cu, cv) >= 0)
        {
            return false;
        }
        return !allCells.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, cu, cv));
    }
}
