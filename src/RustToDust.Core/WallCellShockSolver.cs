using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core;

public readonly record struct WallCellKey(
    ushort BuildingId,
    byte ZoneIndex,
    byte SegIndex,
    short CellU,
    short CellV,
    byte MemberKind = 0)
{
    public ConstructiveMemberKind Kind => (ConstructiveMemberKind)MemberKind;

    public ushort CornerQuoinIndex => (ushort)(SegIndex | (((ushort)CellU) << 8));

    public static WallCellKey CreateCornerQuoin(ushort buildingId, byte zoneA, ushort quoinIndex, short cellV) =>
        new(buildingId, zoneA, (byte)(quoinIndex & 0xFF), (short)(quoinIndex >> 8), cellV, (byte)ConstructiveMemberKind.CornerQuoinColumn);
}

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
    public const float GlassSmallArmsMinDamage = 14f;
    public const int MaxNewCellsPerImpact = 6;
    private const int InitialBatchCapacity = 16;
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
        out float talusPeakHeight,
        Func<short, short, bool>? isWindowSlot = null,
        bool countInvocation = true)
    {
        var defaultProfile = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.FortressStone);
        return SolveImpact(
            recipe,
            buildingId,
            zoneIndex,
            in seg,
            hitPt,
            splashRadius,
            rawDamage,
            in defaultProfile,
            terrain,
            cellDict,
            outUpdatedCells,
            out newlyDetachedCount,
            out talusWorldX,
            out talusWorldZ,
            out talusRadius,
            out talusPeakHeight,
            isWindowSlot,
            countInvocation);
    }

    public static int SolveImpact(
        WallAssemblyRecipe recipe,
        ushort buildingId,
        byte zoneIndex,
        in WallBaySegment seg,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        in ConstructiveMaterialProfile materialProfile,
        TerrainField? terrain,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        out float talusWorldX,
        out float talusWorldZ,
        out float talusRadius,
        out float talusPeakHeight,
        Func<short, short, bool>? isWindowSlot = null,
        bool countInvocation = true)
    {
        newlyDetachedCount = 0;
        talusWorldX = hitPt.X;
        talusWorldZ = hitPt.Z;
        talusRadius = 0f;
        talusPeakHeight = 0f;
        outUpdatedCells.Clear();

        if (rawDamage < materialProfile.DamageThreshold || recipe.Primitives.Length != PrimCount)
        {
            return 0;
        }

        seg.WorldToLocal(hitPt, out float hitU, out float hitY, out float hitD);
        float clampedHitU = Math.Clamp(hitU, seg.UMin, seg.UMax);
        float clampedHitY = Math.Clamp(hitY, seg.YBot, seg.YTop);
        short centerCu = (short)MathF.Floor(clampedHitU / recipe.CellWidthM);
        short centerCv = (short)MathF.Floor(clampedHitY / recipe.CellHeightM);

        var ws = ShockBatchWorkspace.Rent(InitialBatchCapacity);
        try
        {
            int newCellsAllocated = 0;

            int centerSlot = TryAddCellToBatch(
                recipe,
                in seg,
                buildingId,
                zoneIndex,
                terrain,
                cellDict,
                centerCu,
                centerCv,
                allowNew: true,
                bypassNewCellCap: false,
                ref ws,
                ref newCellsAllocated,
                isWindowSlot);
            if (centerSlot < 0 && isWindowSlot is not null)
            {
                // Impact landed inside a FramedWindowUnit cell: seed adjacent solid WallCells within blast radius
                float effR = MathF.Max(1.5f, splashRadius);
                for (int dcv = -1; dcv <= 1; dcv++)
                {
                    for (int dcu = -1; dcu <= 1; dcu++)
                    {
                        if (dcu == 0 && dcv == 0) continue;
                        short ncu = (short)(centerCu + dcu);
                        short ncv = (short)(centerCv + dcv);
                        float cellMidU = Math.Clamp((ncu + 0.5f) * recipe.CellWidthM, seg.UMin, seg.UMax);
                        float cellMidY = Math.Clamp((ncv + 0.5f) * recipe.CellHeightM, seg.YBot, seg.YTop);
                        Vector3 cellW = seg.LocalToWorld(cellMidU, cellMidY, -0.5f * seg.WallThicknessM);
                        if (Vector3.DistanceSquared(cellW, hitPt) > (effR + 1.15f) * (effR + 1.15f))
                        {
                            continue;
                        }
                        int added = TryAddCellToBatch(
                            recipe, in seg, buildingId, zoneIndex, terrain, cellDict, ncu, ncv,
                            allowNew: true, bypassNewCellCap: false, ref ws, ref newCellsAllocated, isWindowSlot);
                        if (added >= 0 && centerSlot < 0)
                        {
                            centerSlot = added;
                        }
                    }
                }
            }
            if (centerSlot < 0)
            {
                return 0;
            }

            if (countInvocation)
            {
                System.Threading.Interlocked.Increment(ref _invocationCount);
            }

            // Pre-include any already-decomposed cells in the local neighborhood and its connected
            // component so blast propagation and upward gravity cascade couple without pulling unrelated distant craters.
            for (int dcv = -2; dcv <= 2; dcv++)
            {
                for (int dcu = -2; dcu <= 2; dcu++)
                {
                    if (dcu == 0 && dcv == 0) continue;
                    TryAddCellToBatch(
                        recipe, in seg, buildingId, zoneIndex, terrain, cellDict,
                        (short)(centerCu + dcu), (short)(centerCv + dcv),
                        allowNew: false, bypassNewCellCap: false, ref ws, ref newCellsAllocated, isWindowSlot);
                }
            }
            for (int scanIdx = 0; scanIdx < ws.Count; scanIdx++)
            {
                var k = ws.Keys[scanIdx];
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        TryAddCellToBatch(
                            recipe, in seg, buildingId, zoneIndex, terrain, cellDict,
                            (short)(k.CellU + dx), (short)(k.CellV + dy),
                            allowNew: false, bypassNewCellCap: false, ref ws, ref newCellsAllocated, isWindowSlot);
                    }
                }
            }

            float blastScale = (rawDamage / 85f) * 0.095f;
            float effRadius = MathF.Max(1.6f, splashRadius);
            float wallHeightSpan = MathF.Max(0.5f, seg.YTop - seg.YBot);
            float wallThick = MathF.Max(0.24f, seg.WallThicknessM);
            float bondMul = Math.Clamp(materialProfile.BondMul, 0.35f, 1.65f);
            float pulverizeThreshold = 0.048f * bondMul;
            float crossCellThreshold = recipe.MortarBondStrength * bondMul * 0.032f;

            int pqCount = 0;

            for (int slot = 0; slot < ws.Count; slot++)
            {
                SeedCellStress(
                    slot,
                    ws.States[slot],
                    clampedHitU,
                    clampedHitY,
                    hitD,
                    wallThick,
                    effRadius,
                    blastScale,
                    ref ws,
                    ref pqCount);
            }

            // Priority-wave BFS across mortar bonds and cross-cell boundary links
            while (pqCount > 0)
            {
                // Pop highest-stress node
                int bestIdx = 0;
                float bestStress = ws.Stress[ws.PqNodes[0]];
                for (int i = 1; i < pqCount; i++)
                {
                    float s = ws.Stress[ws.PqNodes[i]];
                    if (s > bestStress)
                    {
                        bestStress = s;
                        bestIdx = i;
                    }
                }
                int gNode = ws.PqNodes[bestIdx];
                ws.PqNodes[bestIdx] = ws.PqNodes[--pqCount];
                ws.InQueue[gNode] = false;

                int slot = gNode / PrimCount;
                int pid = gNode - slot * PrimCount;
                var key = ws.Keys[slot];
                var st = ws.States[slot];
                if (st.IsMissing(pid))
                {
                    continue;
                }

                float su = ws.Stress[gNode];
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

                    float res = recipe.ComputeBondResistance(in bond, normH) * bondMul;
                    if (su > res)
                    {
                        int word = bId >> 6;
                        if (word < BondWordsPerCell)
                        {
                            ws.BrokenBonds[slot * BondWordsPerCell + word] |= 1UL << (bId & 63);
                        }

                        float nextS = (su - res * 0.30f) * 0.72f;
                        int otherG = slot * PrimCount + other;
                        if (nextS > ws.Stress[otherG] && nextS > 0.004f)
                        {
                            ws.Stress[otherG] = nextS;
                            if (!ws.InQueue[otherG] && pqCount < ws.PqNodes.Length)
                            {
                                ws.InQueue[otherG] = true;
                                ws.PqNodes[pqCount++] = otherG;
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

                    float res = recipe.ComputeBoundaryBondResistance(in link, normH) * bondMul;
                    if (su > res)
                    {
                        int word = lId >> 6;
                        if (word < LinkWordsPerCell)
                        {
                            ws.BrokenLinks[slot * LinkWordsPerCell + word] |= 1UL << (lId & 63);
                        }

                        float nextS = (su - res * 0.30f) * 0.68f;
                        int nSlot = TryAddCellToBatch(
                            recipe,
                            in seg,
                            buildingId,
                            zoneIndex,
                            terrain,
                            cellDict,
                            nCu,
                            nCv,
                            allowNew: nextS > crossCellThreshold,
                            bypassNewCellCap: false,
                            ref ws,
                            ref newCellsAllocated,
                            isWindowSlot);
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
                                        ws.BrokenLinks[nSlot * LinkWordsPerCell + rWord] |= 1UL << (rlId & 63);
                                    }
                                    break;
                                }
                            }

                            if (!ws.States[nSlot].IsMissing(link.NodeNeighbor))
                            {
                                int nG = nSlot * PrimCount + link.NodeNeighbor;
                                if (nextS > ws.Stress[nG] && nextS > 0.004f)
                                {
                                    ws.Stress[nG] = nextS;
                                    if (!ws.InQueue[nG] && pqCount < ws.PqNodes.Length)
                                    {
                                        ws.InQueue[nG] = true;
                                        ws.PqNodes[pqCount++] = nG;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Fixed-point connectivity flood + upward cross-cell gravity cascade + bearing pruning.
            // Whenever any cell loses top-course (c7) stones directly beneath an undecomposed upper cell (cu, cv+1),
            // lazily decompose (cu, cv+1) without blast-cap or batch-size truncation so no intact cell ever hovers over void.
            seg.GetCellRange(recipe.CellWidthM, recipe.CellHeightM, out _, out _, out short segMinCv, out short segMaxCv);
            int maxCascadePasses = Math.Max(24, (segMaxCv - segMinCv) + 4);

            for (int cascadePass = 0; cascadePass < maxCascadePasses; cascadePass++)
            {
                RunConnectivityFlood(
                    recipe,
                    in seg,
                    buildingId,
                    zoneIndex,
                    cellDict,
                    ref ws,
                    pulverizeThreshold);

                PruneUnsupportedPrimitives(
                    recipe,
                    in seg,
                    buildingId,
                    zoneIndex,
                    terrain,
                    cellDict,
                    ref ws);

                bool expandedUpward = false;
                int snapCount = ws.Count;
                for (int slot = 0; slot < snapCount; slot++)
                {
                    var key = ws.Keys[slot];
                    var st = ws.States[slot];
                    short upCv = (short)(key.CellV + 1);
                    if (!seg.OverlapsCell(key.CellU, upCv, recipe.CellWidthM, recipe.CellHeightM))
                    {
                        continue;
                    }
                    if (ws.FindSlotFast(key.CellU, upCv) >= 0)
                    {
                        continue;
                    }
                    if (!HasMissingTopCourseSupport(recipe, st, ref ws, slot))
                    {
                        continue;
                    }

                    int upSlot = TryAddCellToBatch(
                        recipe,
                        in seg,
                        buildingId,
                        zoneIndex,
                        terrain,
                        cellDict,
                        key.CellU,
                        upCv,
                        allowNew: true,
                        bypassNewCellCap: true,
                        ref ws,
                        ref newCellsAllocated,
                        isWindowSlot);
                    if (upSlot >= 0)
                    {
                        expandedUpward = true;
                        // Couple any already-decomposed horizontal neighbors at the new row
                        TryAddCellToBatch(recipe, in seg, buildingId, zoneIndex, terrain, cellDict, (short)(key.CellU - 1), upCv, allowNew: false, bypassNewCellCap: false, ref ws, ref newCellsAllocated, isWindowSlot);
                        TryAddCellToBatch(recipe, in seg, buildingId, zoneIndex, terrain, cellDict, (short)(key.CellU + 1), upCv, allowNew: false, bypassNewCellCap: false, ref ws, ref newCellsAllocated, isWindowSlot);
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

            for (int slot = 0; slot < ws.Count; slot++)
            {
                var key = ws.Keys[slot];
                var st = ws.States[slot];
                ulong newDetLo = 0UL;
                ulong newDetHi = 0UL;

                for (int pid = 0; pid < PrimCount; pid++)
                {
                    if (st.IsMissing(pid))
                    {
                        continue;
                    }
                    int gIdx = slot * PrimCount + pid;
                    if (!ws.Anchored[gIdx])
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
                if (ws.IsNewlyAllocated[slot])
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
                Vector3 toePos = seg.LocalToWorld(Math.Clamp(meanU, seg.UMin, seg.UMax), seg.YBot, 1.65f);
                talusWorldX = toePos.X;
                talusWorldZ = toePos.Z;
                talusRadius = Math.Clamp(2.6f + MathF.Sqrt(newlyDetachedCount) * 0.42f, 2.8f, 6.4f);
                talusPeakHeight = Math.Clamp(0.32f + (detachedMassKg / 2400f) * 0.36f, 0.32f, 0.90f);
            }

            return cellsChanged;
        }
        finally
        {
            ws.Dispose();
        }
    }

    private const int MaskWordsPerCell = 2; // 128 bits >= PrimCount (84)
    private const int NeighborPassCount = 6;

    private ref struct ShockBatchWorkspace
    {
        public WallCellKey[] Keys;
        public WallCellState[] States;
        public bool[] IsNewlyAllocated;
        public float[] Stress;
        public ulong[] BrokenBonds;
        public ulong[] BrokenLinks;
        public int[] PqNodes;
        public bool[] InQueue;
        public bool[] Anchored;
        public bool[] PrunedByGravity;
        public int[] FloodQueue;
        public bool[] DirectSupport;
        public ulong[] ValidMask;
        public ulong[] GroundedMask;
        public ulong[] EdgePinMask;
        public float[] PrimU0;
        public float[] PrimU1;
        public float[] PrimY0;
        public float[] PrimY1;
        public float[] PrimD0;
        public float[] PrimD1;
        public ulong[] OffValidMask;
        public float[] OffU0;
        public float[] OffU1;
        public float[] OffY0;
        public float[] OffY1;
        public float[] OffD0;
        public float[] OffD1;
        public WallCellState?[] NeighborCells;
        public int[] SlotHashKeys;
        public int[] SlotHashVals;
        public int SlotHashMask;
        public int Capacity;
        public int Count;

        public readonly bool IsPrimValid(int slot, int pid) =>
            (ValidMask[slot * MaskWordsPerCell + (pid >> 6)] & (1UL << (pid & 63))) != 0UL;

        public readonly bool IsPrimGrounded(int slot, int pid) =>
            (GroundedMask[slot * MaskWordsPerCell + (pid >> 6)] & (1UL << (pid & 63))) != 0UL;

        public readonly bool IsPrimEdgePinned(int slot, int pid) =>
            (EdgePinMask[slot * MaskWordsPerCell + (pid >> 6)] & (1UL << (pid & 63))) != 0UL;

        public readonly bool IsOffPrimValid(int pass, int pid) =>
            (OffValidMask[pass * MaskWordsPerCell + (pid >> 6)] & (1UL << (pid & 63))) != 0UL;

        public static ShockBatchWorkspace Rent(int initialCapacity)
        {
            var ws = new ShockBatchWorkspace
            {
                Keys = ArrayPool<WallCellKey>.Shared.Rent(initialCapacity),
                States = ArrayPool<WallCellState>.Shared.Rent(initialCapacity),
                IsNewlyAllocated = ArrayPool<bool>.Shared.Rent(initialCapacity),
                Stress = ArrayPool<float>.Shared.Rent(initialCapacity * PrimCount),
                BrokenBonds = ArrayPool<ulong>.Shared.Rent(initialCapacity * BondWordsPerCell),
                BrokenLinks = ArrayPool<ulong>.Shared.Rent(initialCapacity * LinkWordsPerCell),
                PqNodes = ArrayPool<int>.Shared.Rent(initialCapacity * PrimCount * 2),
                InQueue = ArrayPool<bool>.Shared.Rent(initialCapacity * PrimCount),
                Anchored = ArrayPool<bool>.Shared.Rent(initialCapacity * PrimCount),
                PrunedByGravity = ArrayPool<bool>.Shared.Rent(initialCapacity * PrimCount),
                FloodQueue = ArrayPool<int>.Shared.Rent(initialCapacity * PrimCount),
                DirectSupport = ArrayPool<bool>.Shared.Rent(initialCapacity * PrimCount),
                ValidMask = ArrayPool<ulong>.Shared.Rent(initialCapacity * MaskWordsPerCell),
                GroundedMask = ArrayPool<ulong>.Shared.Rent(initialCapacity * MaskWordsPerCell),
                EdgePinMask = ArrayPool<ulong>.Shared.Rent(initialCapacity * MaskWordsPerCell),
                PrimU0 = ArrayPool<float>.Shared.Rent(initialCapacity * PrimCount),
                PrimU1 = ArrayPool<float>.Shared.Rent(initialCapacity * PrimCount),
                PrimY0 = ArrayPool<float>.Shared.Rent(initialCapacity * PrimCount),
                PrimY1 = ArrayPool<float>.Shared.Rent(initialCapacity * PrimCount),
                PrimD0 = ArrayPool<float>.Shared.Rent(initialCapacity * PrimCount),
                PrimD1 = ArrayPool<float>.Shared.Rent(initialCapacity * PrimCount),
                OffValidMask = ArrayPool<ulong>.Shared.Rent(NeighborPassCount * MaskWordsPerCell),
                OffU0 = ArrayPool<float>.Shared.Rent(NeighborPassCount * PrimCount),
                OffU1 = ArrayPool<float>.Shared.Rent(NeighborPassCount * PrimCount),
                OffY0 = ArrayPool<float>.Shared.Rent(NeighborPassCount * PrimCount),
                OffY1 = ArrayPool<float>.Shared.Rent(NeighborPassCount * PrimCount),
                OffD0 = ArrayPool<float>.Shared.Rent(NeighborPassCount * PrimCount),
                OffD1 = ArrayPool<float>.Shared.Rent(NeighborPassCount * PrimCount),
                NeighborCells = ArrayPool<WallCellState?>.Shared.Rent(NeighborPassCount),
                SlotHashKeys = ArrayPool<int>.Shared.Rent(64),
                SlotHashVals = ArrayPool<int>.Shared.Rent(64),
                SlotHashMask = 63,
                Capacity = initialCapacity,
                Count = 0,
            };
            Array.Clear(ws.SlotHashVals, 0, 64);
            Array.Clear(ws.Stress, 0, initialCapacity * PrimCount);
            Array.Clear(ws.BrokenBonds, 0, initialCapacity * BondWordsPerCell);
            Array.Clear(ws.BrokenLinks, 0, initialCapacity * LinkWordsPerCell);
            Array.Clear(ws.InQueue, 0, initialCapacity * PrimCount);
            Array.Clear(ws.Anchored, 0, initialCapacity * PrimCount);
            Array.Clear(ws.PrunedByGravity, 0, initialCapacity * PrimCount);
            Array.Clear(ws.DirectSupport, 0, initialCapacity * PrimCount);
            Array.Clear(ws.ValidMask, 0, initialCapacity * MaskWordsPerCell);
            Array.Clear(ws.GroundedMask, 0, initialCapacity * MaskWordsPerCell);
            Array.Clear(ws.EdgePinMask, 0, initialCapacity * MaskWordsPerCell);
            return ws;
        }

        public void EnsureCapacity(int minCapacity)
        {
            if (minCapacity <= Capacity)
            {
                return;
            }
            int newCap = Math.Max(minCapacity, Capacity * 2);
            Keys = GrowArray(Keys, Count, newCap, clearTail: false);
            States = GrowArray(States, Count, newCap, clearTail: true);
            IsNewlyAllocated = GrowArray(IsNewlyAllocated, Count, newCap, clearTail: true);
            Stress = GrowArray(Stress, Count * PrimCount, newCap * PrimCount, clearTail: true);
            BrokenBonds = GrowArray(BrokenBonds, Count * BondWordsPerCell, newCap * BondWordsPerCell, clearTail: true);
            BrokenLinks = GrowArray(BrokenLinks, Count * LinkWordsPerCell, newCap * LinkWordsPerCell, clearTail: true);
            PqNodes = GrowArray(PqNodes, Capacity * PrimCount * 2, newCap * PrimCount * 2, clearTail: false);
            InQueue = GrowArray(InQueue, Count * PrimCount, newCap * PrimCount, clearTail: true);
            Anchored = GrowArray(Anchored, Count * PrimCount, newCap * PrimCount, clearTail: true);
            PrunedByGravity = GrowArray(PrunedByGravity, Count * PrimCount, newCap * PrimCount, clearTail: true);
            FloodQueue = GrowArray(FloodQueue, Count * PrimCount, newCap * PrimCount, clearTail: false);
            DirectSupport = GrowArray(DirectSupport, Count * PrimCount, newCap * PrimCount, clearTail: true);
            ValidMask = GrowArray(ValidMask, Count * MaskWordsPerCell, newCap * MaskWordsPerCell, clearTail: true);
            GroundedMask = GrowArray(GroundedMask, Count * MaskWordsPerCell, newCap * MaskWordsPerCell, clearTail: true);
            EdgePinMask = GrowArray(EdgePinMask, Count * MaskWordsPerCell, newCap * MaskWordsPerCell, clearTail: true);
            PrimU0 = GrowArray(PrimU0, Count * PrimCount, newCap * PrimCount, clearTail: false);
            PrimU1 = GrowArray(PrimU1, Count * PrimCount, newCap * PrimCount, clearTail: false);
            PrimY0 = GrowArray(PrimY0, Count * PrimCount, newCap * PrimCount, clearTail: false);
            PrimY1 = GrowArray(PrimY1, Count * PrimCount, newCap * PrimCount, clearTail: false);
            PrimD0 = GrowArray(PrimD0, Count * PrimCount, newCap * PrimCount, clearTail: false);
            PrimD1 = GrowArray(PrimD1, Count * PrimCount, newCap * PrimCount, clearTail: false);
            Capacity = newCap;
            if (newCap * 2 > SlotHashMask + 1)
            {
                int newSize = Math.Max(64, (SlotHashMask + 1) * 2);
                while (newSize < newCap * 2) newSize *= 2;
                ArrayPool<int>.Shared.Return(SlotHashKeys);
                ArrayPool<int>.Shared.Return(SlotHashVals);
                SlotHashKeys = ArrayPool<int>.Shared.Rent(newSize);
                SlotHashVals = ArrayPool<int>.Shared.Rent(newSize);
                SlotHashMask = newSize - 1;
                Array.Clear(SlotHashVals, 0, newSize);
                for (int i = 0; i < Count; i++)
                {
                    InsertSlotHash(Keys[i].CellU, Keys[i].CellV, i);
                }
            }
        }

        public readonly int FindSlotFast(short cu, short cv)
        {
            int packed = ((ushort)cu << 16) | (ushort)cv;
            int mask = SlotHashMask;
            int idx = (packed * unchecked((int)0x9E3779B9)) & mask;
            while (true)
            {
                int val = SlotHashVals[idx];
                if (val == 0) return -1;
                if (SlotHashKeys[idx] == packed) return val - 1;
                idx = (idx + 1) & mask;
            }
        }

        public void InsertSlotHash(short cu, short cv, int slot)
        {
            int packed = ((ushort)cu << 16) | (ushort)cv;
            int mask = SlotHashMask;
            int idx = (packed * unchecked((int)0x9E3779B9)) & mask;
            while (SlotHashVals[idx] != 0)
            {
                if (SlotHashKeys[idx] == packed)
                {
                    SlotHashVals[idx] = slot + 1;
                    return;
                }
                idx = (idx + 1) & mask;
            }
            SlotHashKeys[idx] = packed;
            SlotHashVals[idx] = slot + 1;
        }

        private static T[] GrowArray<T>(T[] oldArr, int copyLen, int newLen, bool clearTail)
        {
            var next = ArrayPool<T>.Shared.Rent(newLen);
            int actualCopy = Math.Min(copyLen, oldArr.Length);
            if (actualCopy > 0)
            {
                Array.Copy(oldArr, next, actualCopy);
            }
            if (clearTail)
            {
                Array.Clear(next, actualCopy, newLen - actualCopy);
            }
            ArrayPool<T>.Shared.Return(oldArr, clearArray: typeof(T) == typeof(WallCellState));
            return next;
        }

        public void Dispose()
        {
            if (Keys is not null) ArrayPool<WallCellKey>.Shared.Return(Keys);
            if (States is not null) ArrayPool<WallCellState>.Shared.Return(States, clearArray: true);
            if (IsNewlyAllocated is not null) ArrayPool<bool>.Shared.Return(IsNewlyAllocated);
            if (Stress is not null) ArrayPool<float>.Shared.Return(Stress);
            if (BrokenBonds is not null) ArrayPool<ulong>.Shared.Return(BrokenBonds);
            if (BrokenLinks is not null) ArrayPool<ulong>.Shared.Return(BrokenLinks);
            if (PqNodes is not null) ArrayPool<int>.Shared.Return(PqNodes);
            if (InQueue is not null) ArrayPool<bool>.Shared.Return(InQueue);
            if (Anchored is not null) ArrayPool<bool>.Shared.Return(Anchored);
            if (PrunedByGravity is not null) ArrayPool<bool>.Shared.Return(PrunedByGravity);
            if (FloodQueue is not null) ArrayPool<int>.Shared.Return(FloodQueue);
            if (DirectSupport is not null) ArrayPool<bool>.Shared.Return(DirectSupport);
            if (ValidMask is not null) ArrayPool<ulong>.Shared.Return(ValidMask);
            if (GroundedMask is not null) ArrayPool<ulong>.Shared.Return(GroundedMask);
            if (EdgePinMask is not null) ArrayPool<ulong>.Shared.Return(EdgePinMask);
            if (PrimU0 is not null) ArrayPool<float>.Shared.Return(PrimU0);
            if (PrimU1 is not null) ArrayPool<float>.Shared.Return(PrimU1);
            if (PrimY0 is not null) ArrayPool<float>.Shared.Return(PrimY0);
            if (PrimY1 is not null) ArrayPool<float>.Shared.Return(PrimY1);
            if (PrimD0 is not null) ArrayPool<float>.Shared.Return(PrimD0);
            if (PrimD1 is not null) ArrayPool<float>.Shared.Return(PrimD1);
            if (OffValidMask is not null) ArrayPool<ulong>.Shared.Return(OffValidMask);
            if (OffU0 is not null) ArrayPool<float>.Shared.Return(OffU0);
            if (OffU1 is not null) ArrayPool<float>.Shared.Return(OffU1);
            if (OffY0 is not null) ArrayPool<float>.Shared.Return(OffY0);
            if (OffY1 is not null) ArrayPool<float>.Shared.Return(OffY1);
            if (OffD0 is not null) ArrayPool<float>.Shared.Return(OffD0);
            if (OffD1 is not null) ArrayPool<float>.Shared.Return(OffD1);
            if (NeighborCells is not null) ArrayPool<WallCellState?>.Shared.Return(NeighborCells, clearArray: true);
            if (SlotHashKeys is not null) ArrayPool<int>.Shared.Return(SlotHashKeys);
            if (SlotHashVals is not null) ArrayPool<int>.Shared.Return(SlotHashVals);
        }
    }

    private static int TryAddCellToBatch(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        TerrainField? terrain,
        Dictionary<WallCellKey, WallCellState> cellDict,
        short cu,
        short cv,
        bool allowNew,
        bool bypassNewCellCap,
        ref ShockBatchWorkspace ws,
        ref int newCellsAllocated,
        Func<short, short, bool>? isWindowSlot)
    {
        if (!seg.OverlapsCell(cu, cv, recipe.CellWidthM, recipe.CellHeightM))
        {
            return -1;
        }
        // Single canonical ConstructiveMemberKind per (bid, zi, segIdx, cu, cv): never allocate a duplicate WallCell at a FramedWindowUnit slot
        if ((isWindowSlot is not null && isWindowSlot(cu, cv)) ||
            cellDict.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit)))
        {
            return -1;
        }
        var key = new WallCellKey(buildingId, zoneIndex, seg.SegIndex, cu, cv);
        int existingSlot = ws.FindSlotFast(cu, cv);
        if (existingSlot >= 0)
        {
            return existingSlot;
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

        ws.EnsureCapacity(ws.Count + 1);
        int idx = ws.Count++;
        ws.Keys[idx] = key;
        ws.States[idx] = existing!;
        ws.IsNewlyAllocated[idx] = !existed;
        ws.InsertSlotHash(cu, cv, idx);

        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);
        int baseOff = idx * PrimCount;
        int maskOff = idx * MaskWordsPerCell;
        ws.ValidMask[maskOff] = 0UL;
        ws.ValidMask[maskOff + 1] = 0UL;
        ws.GroundedMask[maskOff] = 0UL;
        ws.GroundedMask[maskOff + 1] = 0UL;
        ws.EdgePinMask[maskOff] = 0UL;
        ws.EdgePinMask[maskOff + 1] = 0UL;

        for (int pid = 0; pid < primCount; pid++)
        {
            if (seg.TryClipPrimitive(recipe, pid, cu, cv, out float u0, out float u1, out float y0, out float y1, out float d0, out float d1))
            {
                int word = pid >> 6;
                ulong bit = 1UL << (pid & 63);
                ws.ValidMask[maskOff + word] |= bit;

                int g = baseOff + pid;
                ws.PrimU0[g] = u0;
                ws.PrimU1[g] = u1;
                ws.PrimY0[g] = y0;
                ws.PrimY1[g] = y1;
                ws.PrimD0[g] = d0;
                ws.PrimD1[g] = d1;

                bool isGrounded = false;
                if (y0 <= seg.YBot + 0.35f)
                {
                    isGrounded = true;
                }
                else if (terrain is not null)
                {
                    Vector3 wp = seg.LocalToWorld(0.5f * (u0 + u1), y0, 0.5f * (d0 + d1));
                    if (y0 <= terrain.SampleHeight(wp.X, wp.Z) + 0.25f)
                    {
                        isGrounded = true;
                    }
                }

                if (isGrounded)
                {
                    ws.GroundedMask[maskOff + word] |= bit;
                    if (y0 <= seg.YBot + 0.35f && (u0 <= seg.UMin + 0.28f || u1 >= seg.UMax - 0.28f))
                    {
                        ws.EdgePinMask[maskOff + word] |= bit;
                    }
                }
            }
        }

        return idx;
    }

    private static void RunConnectivityFlood(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        IReadOnlyDictionary<WallCellKey, WallCellState> cellDict,
        ref ShockBatchWorkspace ws,
        float pulverizeThreshold = 0.048f)
    {
        int batchCount = ws.Count;
        var batchKeys = ws.Keys;
        var batchStates = ws.States;
        var stress = ws.Stress;
        var brokenBonds = ws.BrokenBonds;
        var brokenLinks = ws.BrokenLinks;
        var prunedByGravity = ws.PrunedByGravity;
        var anchored = ws.Anchored;
        var floodQueue = ws.FloodQueue;

        Array.Clear(anchored, 0, batchCount * PrimCount);
        int floodHead = 0;
        int floodTail = 0;
        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);

        for (int slot = 0; slot < batchCount; slot++)
        {
            var key = batchKeys[slot];
            var st = batchStates[slot];
            short leftCu = (short)(key.CellU - 1);
            short belowLeftCv = (short)(key.CellV - 1);
            bool leftNeighborIntact = seg.OverlapsCell(leftCu, key.CellV, recipe.CellWidthM, recipe.CellHeightM) &&
                ws.FindSlotFast(leftCu, key.CellV) < 0 &&
                !cellDict.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, leftCu, key.CellV)) &&
                (!seg.OverlapsCell(leftCu, belowLeftCv, recipe.CellWidthM, recipe.CellHeightM) ||
                 (ws.FindSlotFast(leftCu, belowLeftCv) < 0 &&
                  !cellDict.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, leftCu, belowLeftCv))));

            for (int pid = 0; pid < primCount; pid++)
            {
                if (st.IsMissing(pid) || !ws.IsPrimValid(slot, pid))
                {
                    continue;
                }

                // Direct crater pulverization threshold: core hit blocks lose anchor privilege
                int gIdx = slot * PrimCount + pid;
                if (stress[gIdx] >= pulverizeThreshold || prunedByGravity[gIdx])
                {
                    continue;
                }

                bool isAnchor = ws.IsPrimGrounded(slot, pid) ||
                    (ws.IsPrimEdgePinned(slot, pid) && ws.PrimY0[gIdx] <= seg.YBot + 0.35f);

                if (!isAnchor && recipe.Primitives[pid].AnchoredToIntactNeighbor && leftNeighborIntact)
                {
                    isAnchor = true;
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
                        if (link.NeighborDy > 0)
                        {
                            continue;
                        }
                        short nCu = (short)(key.CellU + link.NeighborDx);
                        short nCv = (short)(key.CellV + link.NeighborDy);
                        if (!seg.OverlapsCell(nCu, nCv, recipe.CellWidthM, recipe.CellHeightM))
                        {
                            continue;
                        }
                        if (ws.FindSlotFast(nCu, nCv) >= 0)
                        {
                            continue;
                        }
                        if (!seg.TryClipPrimitive(recipe, link.NodeNeighbor, nCu, nCv, out _, out _, out float ny0, out _, out _, out _))
                        {
                            continue;
                        }
                        if (link.NeighborDy == 0 && ny0 > seg.YBot + 1.0f)
                        {
                            short belowCv = (short)(nCv - 1);
                            bool belowIntact = !seg.OverlapsCell(nCu, belowCv, recipe.CellWidthM, recipe.CellHeightM) ||
                                (ws.FindSlotFast(nCu, belowCv) < 0 &&
                                 !cellDict.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, nCu, belowCv)));
                            if (!belowIntact)
                            {
                                continue;
                            }
                        }
                        if (!cellDict.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, nCu, nCv)))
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
                if (!anchored[otherG] && stress[otherG] < pulverizeThreshold && !prunedByGravity[otherG])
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
                int nSlot = ws.FindSlotFast((short)(key.CellU + link.NeighborDx), (short)(key.CellV + link.NeighborDy));
                if (nSlot < 0 || batchStates[nSlot].IsMissing(link.NodeNeighbor))
                {
                    continue;
                }
                int otherG = nSlot * PrimCount + link.NodeNeighbor;
                if (!anchored[otherG] && stress[otherG] < pulverizeThreshold && !prunedByGravity[otherG])
                {
                    anchored[otherG] = true;
                    floodQueue[floodTail++] = otherG;
                }
            }
        }
    }

    private static bool HasMissingTopCourseSupport(
        WallAssemblyRecipe recipe,
        WallCellState state,
        ref ShockBatchWorkspace ws,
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
            if (!ws.IsPrimValid(slot, pid))
            {
                continue;
            }
            if (state.IsMissing(pid) || !ws.Anchored[slot * PrimCount + pid])
            {
                return true;
            }
        }
        return false;
    }

    private static void SeedCellStress(
        int slot,
        WallCellState state,
        float clampedHitU,
        float clampedHitY,
        float hitD,
        float wallThick,
        float effRadius,
        float blastScale,
        ref ShockBatchWorkspace ws,
        ref int pqCount)
    {
        int baseOff = slot * PrimCount;
        float maxDistSq = effRadius * effRadius * 1.44f;
        float clampedHitD = Math.Clamp(hitD, -wallThick, 0f);
        for (int pid = 0; pid < PrimCount; pid++)
        {
            if (state.IsMissing(pid) || !ws.IsPrimValid(slot, pid))
            {
                continue;
            }
            int gIdx = baseOff + pid;
            float du = 0.5f * (ws.PrimU0[gIdx] + ws.PrimU1[gIdx]) - clampedHitU;
            float dy = 0.5f * (ws.PrimY0[gIdx] + ws.PrimY1[gIdx]) - clampedHitY;
            float dMid = 0.5f * (ws.PrimD0[gIdx] + ws.PrimD1[gIdx]);
            float dd = (dMid - clampedHitD) * 0.30f;
            float distSq = du * du + dy * dy + dd * dd;
            if (distSq > maxDistSq)
            {
                continue;
            }
            float falloff = 1f / (1f + distSq / (0.72f * 0.72f));
            float dirExp = 0.84f + 0.16f * Math.Clamp(1f + dMid / wallThick, 0f, 1f);
            float s = blastScale * falloff * dirExp;
            if (s > ws.Stress[gIdx])
            {
                ws.Stress[gIdx] = s;
                if (!ws.InQueue[gIdx] && pqCount < ws.PqNodes.Length)
                {
                    ws.InQueue[gIdx] = true;
                    ws.PqNodes[pqCount++] = gIdx;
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
        if (key.Kind != ConstructiveMemberKind.WallCell)
        {
            if (key.Kind == ConstructiveMemberKind.FramedWindowUnit)
            {
                bool leftJambTopIntact = !cell.IsMissing(14) || !cell.IsMissing(15) || !cell.IsMissing(16) || !cell.IsMissing(17);
                bool rightJambTopIntact = !cell.IsMissing(22) || !cell.IsMissing(23) || !cell.IsMissing(24) || !cell.IsMissing(25);
                bool anyLintel = !cell.IsMissing(26) || !cell.IsMissing(27) || !cell.IsMissing(28) || !cell.IsMissing(29);
                if (!leftJambTopIntact && !rightJambTopIntact && anyLintel)
                {
                    failureReason = $"Floating lintel without jamb bearing in FramedWindowUnit {key}";
                    return false;
                }
            }
            else if (key.Kind == ConstructiveMemberKind.CornerQuoinColumn)
            {
                // Audit internal vertical bearing across all 8 courses (outer + inner stones)
                for (int c = 1; c < 8; c++)
                {
                    ulong belowCourse = (cell.MissingLo >> ((c - 1) * 4)) & 0xFUL;
                    ulong curCourse = (cell.MissingLo >> (c * 4)) & 0xFUL;
                    if (belowCourse == 0xFUL && curCourse != 0xFUL)
                    {
                        failureReason = $"Floating CornerQuoinColumn course {c} (surviving inner/outer stones over missing course {c - 1}) in {key}";
                        return false;
                    }
                }
                // Audit cross-cell vertical bearing from cell cv - 1
                var belowKey = WallCellKey.CreateCornerQuoin(key.BuildingId, key.ZoneIndex, key.CornerQuoinIndex, (short)(key.CellV - 1));
                if (allCells.TryGetValue(belowKey, out var belowCell))
                {
                    ulong belowTopCourse = (belowCell.MissingLo >> 28) & 0xFUL;
                    ulong curBotCourse = cell.MissingLo & 0xFUL;
                    if (belowTopCourse == 0xFUL && curBotCourse != 0xFUL)
                    {
                        failureReason = $"Floating CornerQuoinColumn course 0 over missing top course of {belowKey} in {key}";
                        return false;
                    }
                }
            }
            failureReason = string.Empty;
            return true;
        }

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
            if (topMissing > 0)
            {
                WallCellState.ComputeOutOfBoundsMask(recipe, in seg, key.CellU, upCv, out ulong oobLo, out ulong oobHi);
                var probeCell = new WallCellState(upKey, oobLo, oobHi);
                bool allCourse0OnTerrain = true;
                for (int pid = 0; pid < primCount; pid++)
                {
                    if (probeCell.IsMissing(pid) || recipe.Primitives[pid].Course != 0)
                    {
                        continue;
                    }
                    if (!seg.TryClipPrimitive(recipe, pid, key.CellU, upCv, out float pu0, out float pu1, out float py0, out _, out float pd0, out float pd1))
                    {
                        continue;
                    }
                    bool onTerrain = terrain is not null &&
                        py0 <= terrain.SampleHeight(
                            seg.LocalToWorld(0.5f * (pu0 + pu1), py0, 0.5f * (pd0 + pd1)).X,
                            seg.LocalToWorld(0.5f * (pu0 + pu1), py0, 0.5f * (pd0 + pd1)).Z) + 0.25f;
                    if (!onTerrain)
                    {
                        allCourse0OnTerrain = false;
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
                if (topTotal > 0 && topMissing * 2 >= topTotal && !allCourse0OnTerrain)
                {
                    failureReason = $"Intact cell ({key.CellU},{upCv}) floats over decomposed cell ({key.CellU},{key.CellV}) missing {topMissing}/{topTotal} top-course primitives.";
                    return false;
                }
            }
        }
        failureReason = string.Empty;
        return true;
    }

    private static int ResolveBatchNeighbors(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        int slot,
        in WallCellKey key,
        WallCellState currentState,
        IReadOnlyDictionary<WallCellKey, WallCellState> cellDict,
        ref ShockBatchWorkspace ws,
        scoped Span<bool> nOverlaps,
        scoped Span<short> nCuArr,
        scoped Span<short> nCvArr,
        scoped Span<int> nSlotArr,
        scoped Span<bool> nIntactArr,
        WallCellState?[] nCellArr)
    {
        var batchStates = ws.States;
        for (int pass = 0; pass < NeighborPassCount; pass++)
        {
            short nCu = pass == 2 ? (short)(key.CellU - 1) : (pass == 3 || pass == 4) ? (short)(key.CellU + 1) : key.CellU;
            short nCv = (pass == 1 || pass == 4) ? (short)(key.CellV - 1) : pass == 5 ? (short)(key.CellV + 1) : key.CellV;
            nCuArr[pass] = nCu;
            nCvArr[pass] = nCv;
            bool ov = pass == 0 || seg.OverlapsCell(nCu, nCv, recipe.CellWidthM, recipe.CellHeightM);
            nOverlaps[pass] = ov;
            if (!ov)
            {
                nSlotArr[pass] = -1;
                nCellArr[pass] = null;
                nIntactArr[pass] = false;
                continue;
            }

            if (pass == 0)
            {
                nSlotArr[0] = slot;
                nCellArr[0] = currentState;
                nIntactArr[0] = false;
                continue;
            }

            int nSlot = ws.FindSlotFast(nCu, nCv);
            nSlotArr[pass] = nSlot;
            if (nSlot >= 0)
            {
                nCellArr[pass] = batchStates[nSlot];
                nIntactArr[pass] = false;
            }
            else if (cellDict.TryGetValue(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, nCu, nCv), out var dictCell))
            {
                nCellArr[pass] = dictCell;
                nIntactArr[pass] = false;
            }
            else
            {
                nCellArr[pass] = null;
                nIntactArr[pass] = true;
            }
        }
        return 0;
    }

    private static void MarkReverseDirtyNeighbors(
        in WallCellKey key,
        ref ShockBatchWorkspace ws,
        scoped Span<bool> dirtyNext)
    {
        // Reverse offsets of passes 1..5: (0,+1), (+1,0), (-1,0), (-1,+1), (0,-1)
        int s;
        if ((s = ws.FindSlotFast(key.CellU, (short)(key.CellV + 1))) >= 0) dirtyNext[s] = true;
        if ((s = ws.FindSlotFast((short)(key.CellU + 1), key.CellV)) >= 0) dirtyNext[s] = true;
        if ((s = ws.FindSlotFast((short)(key.CellU - 1), key.CellV)) >= 0) dirtyNext[s] = true;
        if ((s = ws.FindSlotFast((short)(key.CellU - 1), (short)(key.CellV + 1))) >= 0) dirtyNext[s] = true;
        if ((s = ws.FindSlotFast(key.CellU, (short)(key.CellV - 1))) >= 0) dirtyNext[s] = true;
    }

    private static void PruneUnsupportedPrimitives(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        TerrainField? terrain,
        IReadOnlyDictionary<WallCellKey, WallCellState> cellDict,
        ref ShockBatchWorkspace ws)
    {
        int primCount = Math.Min(recipe.Primitives.Length, PrimCount);
        int batchCount = ws.Count;
        var batchKeys = ws.Keys;
        var batchStates = ws.States;
        var anchored = ws.Anchored;
        var prunedByGravity = ws.PrunedByGravity;
        var directSupport = ws.DirectSupport;

        Span<bool> nOverlaps = stackalloc bool[NeighborPassCount];
        Span<short> nCuArr = stackalloc short[NeighborPassCount];
        Span<short> nCvArr = stackalloc short[NeighborPassCount];
        Span<int> nSlotArr = stackalloc int[NeighborPassCount];
        Span<bool> nIntactArr = stackalloc bool[NeighborPassCount];
        var nCellArr = ws.NeighborCells;

        bool[]? rentedDirtyA = batchCount > 256 ? ArrayPool<bool>.Shared.Rent(batchCount) : null;
        bool[]? rentedDirtyB = batchCount > 256 ? ArrayPool<bool>.Shared.Rent(batchCount) : null;
        Span<bool> dirtyCur = rentedDirtyA is not null ? rentedDirtyA.AsSpan(0, batchCount) : stackalloc bool[batchCount];
        Span<bool> dirtyNext = rentedDirtyB is not null ? rentedDirtyB.AsSpan(0, batchCount) : stackalloc bool[batchCount];
        dirtyCur.Fill(true);
        dirtyNext.Clear();

        try
        {
            bool prunedAny;
            bool anyDirectChanged;
            int iter = 0;
            do
            {
                prunedAny = false;
                anyDirectChanged = false;
                dirtyNext.Clear();

                // Pass 1: Precompute direct vertical/bearing support across ALL dirty slots first
                // (overwriting both true and false on every slot) so horizontal neighbor reads in
                // Pass 2 never observe uncomputed or stale cascadePass-1 DirectSupport entries.
                for (int slot = 0; slot < batchCount; slot++)
                {
                    if (!dirtyCur[slot])
                    {
                        continue;
                    }
                    var key = batchKeys[slot];
                    var st = batchStates[slot];

                    bool anyActive = false;
                    int baseOff = slot * PrimCount;
                    for (int pid = 0; pid < primCount; pid++)
                    {
                        int gIdx = baseOff + pid;
                        if (anchored[gIdx] && !st.IsMissing(pid))
                        {
                            anyActive = true;
                        }
                        else
                        {
                            if (iter > 0 && directSupport[gIdx])
                            {
                                anyDirectChanged = true;
                                dirtyNext[slot] = true;
                                MarkReverseDirtyNeighbors(in key, ref ws, dirtyNext);
                            }
                            directSupport[gIdx] = false;
                        }
                    }
                    if (!anyActive)
                    {
                        continue;
                    }

                    int offClippedMask = ResolveBatchNeighbors(
                        recipe, in seg, buildingId, zoneIndex, slot, in key, st,
                        cellDict, ref ws, nOverlaps, nCuArr, nCvArr, nSlotArr, nIntactArr, nCellArr);
                    short belowLeftCv = (short)(key.CellV - 1);
                    bool leftBelowIntact = !seg.OverlapsCell(nCuArr[2], belowLeftCv, recipe.CellWidthM, recipe.CellHeightM) ||
                        (ws.FindSlotFast(nCuArr[2], belowLeftCv) < 0 &&
                         !cellDict.ContainsKey(new WallCellKey(buildingId, zoneIndex, seg.SegIndex, nCuArr[2], belowLeftCv)));
                    bool leftNeighborIntact = nOverlaps[2] && nSlotArr[2] < 0 && nIntactArr[2] && leftBelowIntact;
                    bool directSlotChanged = false;

                    for (int pid = 0; pid < primCount; pid++)
                    {
                        int gIdx = baseOff + pid;
                        if (!anchored[gIdx] || st.IsMissing(pid) || (iter > 0 && !directSupport[gIdx]))
                        {
                            continue;
                        }
                        bool nextDirect = HasDirectBearingSupportBatch(
                            recipe,
                            in seg,
                            slot,
                            pid,
                            primCount,
                            leftNeighborIntact,
                            nOverlaps,
                            nCuArr,
                            nCvArr,
                            nSlotArr,
                            nIntactArr,
                            nCellArr,
                            ref offClippedMask,
                            ref ws);
                        if (iter > 0 && directSupport[gIdx] != nextDirect)
                        {
                            directSlotChanged = true;
                        }
                        directSupport[gIdx] = nextDirect;
                    }

                    if (directSlotChanged)
                    {
                        anyDirectChanged = true;
                        dirtyNext[slot] = true;
                        MarkReverseDirtyNeighbors(in key, ref ws, dirtyNext);
                    }
                }

                // Pass 2: Prune primitives lacking either direct support or a horizontally connected supported neighbor.
                for (int slot = 0; slot < batchCount; slot++)
                {
                    if (!dirtyCur[slot])
                    {
                        continue;
                    }
                    var key = batchKeys[slot];
                    var st = batchStates[slot];

                    bool anyActive = false;
                    int baseOff = slot * PrimCount;
                    for (int pid = 0; pid < primCount; pid++)
                    {
                        int gIdx = baseOff + pid;
                        if (anchored[gIdx] && !st.IsMissing(pid))
                        {
                            anyActive = true;
                            break;
                        }
                    }
                    if (!anyActive)
                    {
                        continue;
                    }

                    int offClippedMask = ResolveBatchNeighbors(
                        recipe, in seg, buildingId, zoneIndex, slot, in key, st,
                        cellDict, ref ws, nOverlaps, nCuArr, nCvArr, nSlotArr, nIntactArr, nCellArr);
                    bool slotPruned = false;

                    for (int pid = 0; pid < primCount; pid++)
                    {
                        int gIdx = baseOff + pid;
                        if (!anchored[gIdx] || st.IsMissing(pid))
                        {
                            continue;
                        }
                        if (!IsPrimitiveSupportedBatch(
                            recipe,
                            in seg,
                            buildingId,
                            zoneIndex,
                            slot,
                            pid,
                            primCount,
                            terrain,
                            cellDict,
                            nOverlaps,
                            nCuArr,
                            nCvArr,
                            nSlotArr,
                            nIntactArr,
                            nCellArr,
                            ref offClippedMask,
                            ref ws))
                        {
                            anchored[gIdx] = false;
                            prunedByGravity[gIdx] = true;
                            prunedAny = true;
                            slotPruned = true;
                        }
                    }

                    if (slotPruned)
                    {
                        dirtyNext[slot] = true;
                        MarkReverseDirtyNeighbors(in key, ref ws, dirtyNext);
                    }
                }

                dirtyNext.CopyTo(dirtyCur);
            }
            while ((prunedAny || anyDirectChanged) && ++iter < 64);
        }
        finally
        {
            if (rentedDirtyA is not null) ArrayPool<bool>.Shared.Return(rentedDirtyA);
            if (rentedDirtyB is not null) ArrayPool<bool>.Shared.Return(rentedDirtyB);
        }
    }

    private static void EnsureOffBatchNeighborClipped(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        int pass,
        short nCu,
        short nCv,
        int primCount,
        ref int offClippedMask,
        ref ShockBatchWorkspace ws)
    {
        int pBit = 1 << pass;
        if ((offClippedMask & pBit) != 0)
        {
            return;
        }
        offClippedMask |= pBit;
        int maskOff = pass * MaskWordsPerCell;
        ws.OffValidMask[maskOff] = 0UL;
        ws.OffValidMask[maskOff + 1] = 0UL;
        int baseOff = pass * PrimCount;
        for (int otherPid = 0; otherPid < primCount; otherPid++)
        {
            if (seg.TryClipPrimitive(recipe, otherPid, nCu, nCv, out float ou0, out float ou1, out float oy0, out float oy1, out float od0, out float od1))
            {
                ws.OffValidMask[maskOff + (otherPid >> 6)] |= 1UL << (otherPid & 63);
                int og = baseOff + otherPid;
                ws.OffU0[og] = ou0;
                ws.OffU1[og] = ou1;
                ws.OffY0[og] = oy0;
                ws.OffY1[og] = oy1;
                ws.OffD0[og] = od0;
                ws.OffD1[og] = od1;
            }
        }
    }

    private static bool HasDirectBearingSupportBatch(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        int slot,
        int pid,
        int primCount,
        bool leftNeighborIntact,
        scoped ReadOnlySpan<bool> nOverlaps,
        scoped ReadOnlySpan<short> nCuArr,
        scoped ReadOnlySpan<short> nCvArr,
        scoped ReadOnlySpan<int> nSlotArr,
        scoped ReadOnlySpan<bool> nIntactArr,
        WallCellState?[] nCellArr,
        ref int offClippedMask,
        ref ShockBatchWorkspace ws)
    {
        if (!ws.IsPrimValid(slot, pid))
        {
            return true;
        }
        if (ws.IsPrimGrounded(slot, pid))
        {
            return true;
        }
        int selfG = slot * PrimCount + pid;
        float u0 = ws.PrimU0[selfG];
        float u1 = ws.PrimU1[selfG];
        float y0 = ws.PrimY0[selfG];
        float y1 = ws.PrimY1[selfG];
        float d0 = ws.PrimD0[selfG];
        float d1 = ws.PrimD1[selfG];
        ref readonly var prim = ref recipe.Primitives[pid];
        if (prim.AnchoredToIntactNeighbor && leftNeighborIntact)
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

        bool isBlocage = prim.Role == WallPrimitiveRole.Blocage;
        bool isBoutisse = prim.Role == WallPrimitiveRole.Boutisse;
        float reqDepthOverlap = isBlocage ? 0.01f : 0.04f;

        // Pass 0:(0,0), 1:(0,-1), 2:(-1,0), 3:(+1,0), 4:(+1,-1), 5:(0,+1)
        for (int pass = 0; pass < NeighborPassCount; pass++)
        {
            if (!nOverlaps[pass])
            {
                continue;
            }
            if (pass == 2 && !isBlocage)
            {
                continue;
            }
            if (pass == 5 && !isBoutisse)
            {
                continue;
            }

            int nSlot = nSlotArr[pass];
            WallCellState? nCell = nCellArr[pass];
            bool nIntact = nIntactArr[pass];
            if (nSlot < 0)
            {
                EnsureOffBatchNeighborClipped(recipe, in seg, pass, nCuArr[pass], nCvArr[pass], primCount, ref offClippedMask, ref ws);
            }

            bool checkBedPass = pass == 0 || pass == 1 || pass == 3 || pass == 4;
            bool checkFrontPass = isBlocage && (pass == 0 || pass == 2 || pass == 3);
            bool checkClampPass = isBoutisse && (pass == 0 || pass == 5);

            int otherBase = (nSlot >= 0 ? nSlot : pass) * PrimCount;
            for (int otherPid = 0; otherPid < primCount; otherPid++)
            {
                if (pass == 0 && otherPid == pid)
                {
                    continue;
                }
                if (nSlot >= 0)
                {
                    if (!ws.Anchored[otherBase + otherPid] || nCell!.IsMissing(otherPid) || !ws.IsPrimValid(nSlot, otherPid))
                    {
                        continue;
                    }
                }
                else
                {
                    if ((!nIntact && nCell!.IsMissing(otherPid)) || !ws.IsOffPrimValid(pass, otherPid))
                    {
                        continue;
                    }
                }

                int og = otherBase + otherPid;
                float oy0 = nSlot >= 0 ? ws.PrimY0[og] : ws.OffY0[og];
                float oy1 = nSlot >= 0 ? ws.PrimY1[og] : ws.OffY1[og];
                float oMidY = 0.5f * (oy0 + oy1);
                if (!checkFrontPass && !checkClampPass && (oMidY >= selfMidY - 0.04f || oy1 < y0 - 0.06f))
                {
                    continue;
                }

                float ou0 = nSlot >= 0 ? ws.PrimU0[og] : ws.OffU0[og];
                float ou1 = nSlot >= 0 ? ws.PrimU1[og] : ws.OffU1[og];
                float od0 = nSlot >= 0 ? ws.PrimD0[og] : ws.OffD0[og];
                float od1 = nSlot >= 0 ? ws.PrimD1[og] : ws.OffD1[og];

                float oMidU = 0.5f * (ou0 + ou1);
                float oMidD = 0.5f * (od0 + od1);
                float overlapU = MathF.Min(u1, ou1) - MathF.Max(u0, ou0);
                float overlapY = MathF.Min(y1, oy1) - MathF.Max(y0, oy0);
                float overlapD = MathF.Min(d1, od1) - MathF.Max(d0, od0);
                var otherRole = recipe.Primitives[otherPid].Role;

                if (checkBedPass &&
                    oMidY < selfMidY - 0.04f &&
                    oy1 >= y0 - 0.06f &&
                    overlapU >= 0.04f &&
                    overlapD >= reqDepthOverlap)
                {
                    bedMinU = MathF.Min(bedMinU, MathF.Max(u0, ou0));
                    bedMaxU = MathF.Max(bedMaxU, MathF.Min(u1, ou1));

                    if (isBoutisse)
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

                if (checkFrontPass &&
                    otherRole == WallPrimitiveRole.OuterMoellon &&
                    oMidD > selfMidD &&
                    overlapU >= 0.02f &&
                    overlapY >= 0.02f)
                {
                    hasFrontParement = true;
                }

                if (checkClampPass &&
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
        if (isBoutisse)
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

    private static bool IsPrimitiveSupportedBatch(
        WallAssemblyRecipe recipe,
        in WallBaySegment seg,
        ushort buildingId,
        byte zoneIndex,
        int slot,
        int pid,
        int primCount,
        TerrainField? terrain,
        IReadOnlyDictionary<WallCellKey, WallCellState> allCells,
        scoped ReadOnlySpan<bool> nOverlaps,
        scoped ReadOnlySpan<short> nCuArr,
        scoped ReadOnlySpan<short> nCvArr,
        scoped ReadOnlySpan<int> nSlotArr,
        scoped ReadOnlySpan<bool> nIntactArr,
        WallCellState?[] nCellArr,
        ref int offClippedMask,
        ref ShockBatchWorkspace ws)
    {
        int selfG = slot * PrimCount + pid;
        if (ws.DirectSupport[selfG] || !ws.IsPrimValid(slot, pid))
        {
            return true;
        }

        ref readonly var prim = ref recipe.Primitives[pid];
        if (prim.Role == WallPrimitiveRole.Blocage)
        {
            return false;
        }

        float u0 = ws.PrimU0[selfG];
        float u1 = ws.PrimU1[selfG];
        float y0 = ws.PrimY0[selfG];
        float y1 = ws.PrimY1[selfG];
        float d0 = ws.PrimD0[selfG];
        float d1 = ws.PrimD1[selfG];
        float selfMidU = 0.5f * (u0 + u1);
        bool hasGroundedLeftPin = u0 <= seg.UMin + 0.28f && y0 <= seg.YBot + 0.35f;
        bool hasGroundedRightPin = u1 >= seg.UMax - 0.28f && y0 <= seg.YBot + 0.35f;

        // Lateral passes map to NeighborPass indices: lateral 0 -> pass 0 (0,0), lateral 1 -> pass 2 (-1,0), lateral 2 -> pass 3 (+1,0)
        for (int latPass = 0; latPass < 3; latPass++)
        {
            int pass = latPass == 0 ? 0 : latPass == 1 ? 2 : 3;
            if (!nOverlaps[pass])
            {
                continue;
            }

            int nSlot = nSlotArr[pass];
            WallCellState? nCell = nCellArr[pass];
            bool nIntact = nIntactArr[pass];
            if (nSlot < 0)
            {
                EnsureOffBatchNeighborClipped(recipe, in seg, pass, nCuArr[pass], nCvArr[pass], primCount, ref offClippedMask, ref ws);
            }

            int otherBase = (nSlot >= 0 ? nSlot : pass) * PrimCount;
            for (int otherPid = 0; otherPid < primCount; otherPid++)
            {
                if (pass == 0 && otherPid == pid)
                {
                    continue;
                }
                if (nSlot >= 0)
                {
                    int otherG = otherBase + otherPid;
                    if (!ws.Anchored[otherG] || nCell!.IsMissing(otherPid) || !ws.DirectSupport[otherG] || !ws.IsPrimValid(nSlot, otherPid))
                    {
                        continue;
                    }
                }
                else
                {
                    if (!ws.IsOffPrimValid(pass, otherPid))
                    {
                        continue;
                    }
                    if (!nIntact)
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
                            nCuArr[pass],
                            nCvArr[pass],
                            otherPid,
                            terrain,
                            ws.Keys,
                            ws.States,
                            ws.Count,
                            ws.Anchored,
                            nCell,
                            allCells))
                        {
                            continue;
                        }
                    }
                }

                int og = otherBase + otherPid;
                float ou0 = nSlot >= 0 ? ws.PrimU0[og] : ws.OffU0[og];
                float ou1 = nSlot >= 0 ? ws.PrimU1[og] : ws.OffU1[og];
                float oy0 = nSlot >= 0 ? ws.PrimY0[og] : ws.OffY0[og];
                float oy1 = nSlot >= 0 ? ws.PrimY1[og] : ws.OffY1[og];
                float od0 = nSlot >= 0 ? ws.PrimD0[og] : ws.OffD0[og];
                float od1 = nSlot >= 0 ? ws.PrimD1[og] : ws.OffD1[og];

                float oMidU = 0.5f * (ou0 + ou1);
                float overlapY = MathF.Min(y1, oy1) - MathF.Max(y0, oy0);
                float overlapD = MathF.Min(d1, od1) - MathF.Max(d0, od0);
                if (overlapY < 0.03f || overlapD < 0.04f)
                {
                    continue;
                }

                if ((latPass == 0 || latPass == 1) && oMidU < selfMidU - 0.04f && ou1 >= u0 - 0.06f)
                {
                    hasGroundedLeftPin = true;
                }
                if ((latPass == 0 || latPass == 2) && oMidU > selfMidU + 0.04f && ou0 <= u1 + 0.06f)
                {
                    hasGroundedRightPin = true;
                }
            }
        }

        return hasGroundedLeftPin && hasGroundedRightPin;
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
            IsCellIntact(seg, buildingId, zoneIndex, (short)(cu - 1), cv, recipe, batchKeys, batchCount, allCells) &&
            (y0 <= seg.YBot + 1.0f ||
             !seg.OverlapsCell((short)(cu - 1), (short)(cv - 1), recipe.CellWidthM, recipe.CellHeightM) ||
             IsCellIntact(seg, buildingId, zoneIndex, (short)(cu - 1), (short)(cv - 1), recipe, batchKeys, batchCount, allCells)))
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
        bool hasGroundedLeftPin = u0 <= seg.UMin + 0.28f && y0 <= seg.YBot + 0.35f;
        bool hasGroundedRightPin = u1 >= seg.UMax - 0.28f && y0 <= seg.YBot + 0.35f;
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

    /// <summary>
    /// Solves shock across an interlocked 32-primitive CornerQuoinColumn spanning Wing A &lt;-&gt; Wing B.
    /// Returns true if &gt;= 50% of courses detached (signaling shear transfer to bordering wing cells).
    /// </summary>
    public static bool SolveCornerQuoinImpact(
        in CornerQuoinNode node,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        bool countInvocation = true)
    {
        var defaultProfile = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.FortressStone);
        return SolveCornerQuoinImpact(
            in node,
            hitPt,
            splashRadius,
            rawDamage,
            in defaultProfile,
            cellDict,
            outUpdatedCells,
            out newlyDetachedCount,
            countInvocation);
    }

    public static bool SolveCornerQuoinImpact(
        in CornerQuoinNode node,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        in ConstructiveMaterialProfile materialProfile,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        bool countInvocation = true)
    {
        newlyDetachedCount = 0;
        if (rawDamage < materialProfile.DamageThreshold)
        {
            return false;
        }

        if (countInvocation)
        {
            System.Threading.Interlocked.Increment(ref _invocationCount);
        }

        float cellH = ConstructiveGeometryKernel.CellHeightM;
        short minCv = (short)MathF.Floor(node.YBot / cellH);
        short maxCv = (short)MathF.Floor((node.YTop - 1e-4f) / cellH);
        float effRad = MathF.Max(1.0f, splashRadius * 1.15f);
        float effRadSq = effRad * effRad;
        float impulseScale = Math.Clamp(rawDamage / 85f, 0.7f, 2.5f);

        Span<ConstructiveObb> boxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.CornerQuoinPrimitiveCount];
        bool majorCornerShear = false;
        bool belowTopCourseDetached = false;

        for (short cv = minCv; cv <= maxCv; cv++)
        {
            float cy0 = MathF.Max(cv * cellH, node.YBot);
            float cy1 = MathF.Min((cv + 1) * cellH, node.YTop);
            if (cy1 - cy0 < 0.08f)
            {
                belowTopCourseDetached = false;
                continue;
            }
            float cyMid = 0.5f * (cy0 + cy1);
            float dx = hitPt.X - node.CornerOuterXz.X;
            float dy = hitPt.Y - cyMid;
            float dz = hitPt.Z - node.CornerOuterXz.Z;
            bool inBlastRange = dx * dx + dy * dy + dz * dz <= (effRad + 1.2f) * (effRad + 1.2f);
            if (!inBlastRange && !belowTopCourseDetached)
            {
                var checkKey = WallCellKey.CreateCornerQuoin(node.BuildingId, node.ZoneA, node.QuoinIndex, cv);
                belowTopCourseDetached = cellDict.TryGetValue(checkKey, out var exBelow) && (((exBelow.MissingLo >> 28) & 0xFUL) == 0xFUL);
                continue;
            }

            var key = WallCellKey.CreateCornerQuoin(node.BuildingId, node.ZoneA, node.QuoinIndex, cv);

            ConstructiveGeometryKernel.BuildCornerQuoinWorldBoxes(in node, cv, cellH, boxes);
            cellDict.TryGetValue(key, out var existing);
            ulong prevLo = existing?.MissingLo ?? 0UL;
            ulong nextLo = prevLo;

            if (inBlastRange)
            {
                for (int pid = 0; pid < ConstructiveKitCatalog.CornerQuoinPrimitiveCount; pid++)
                {
                    if (((nextLo >> pid) & 1UL) != 0UL)
                    {
                        continue;
                    }
                    if (!boxes[pid].IsValid)
                    {
                        nextLo |= 1UL << pid;
                        continue;
                    }
                    float distSq = Vector3.DistanceSquared(boxes[pid].Center, hitPt);
                    if (distSq <= effRadSq)
                    {
                        float normDist = MathF.Sqrt(distSq) / effRad;
                        float stress = (1.15f - normDist) * impulseScale;
                        float quoinThresh = 0.42f * Math.Clamp(materialProfile.BondMul, 0.55f, 1.45f);
                        if (stress >= quoinThresh)
                        {
                            nextLo |= 1UL << pid;
                        }
                    }
                }
            }

            // Cross-cell upward cascade: if cell cv - 1 lost its entire top course (c=7), detach course 0 (and cascade up)
            if (belowTopCourseDetached)
            {
                nextLo |= 0xFUL;
            }

            // Gravity cascade across all 8 vertical courses: if an entire course (all 4 outer+inner stones) detaches,
            // detach BOTH outer AND inner stones (0xF) of the course above it so zero floating inner quoin blocks remain.
            for (int c = 1; c < 8; c++)
            {
                ulong belowCourseMask = 0xFUL << ((c - 1) * 4);
                if ((nextLo & belowCourseMask) == belowCourseMask)
                {
                    nextLo |= 0xFUL << (c * 4);
                }
            }

            belowTopCourseDetached = ((nextLo >> 28) & 0xFUL) == 0xFUL;

            ulong newlyLo = nextLo & ~prevLo;
            if (newlyLo != 0UL)
            {
                if (existing is null)
                {
                    existing = new WallCellState(key, nextLo, 0UL);
                    cellDict[key] = existing;
                }
                else
                {
                    existing.MissingLo = nextLo;
                }
                int detCount = BitOperations.PopCount(newlyLo);
                newlyDetachedCount += detCount;
                outUpdatedCells.Add(new WallCellUpdate(key, nextLo, 0UL, newlyLo, 0UL));

                if (BitOperations.PopCount(nextLo) >= 16)
                {
                    majorCornerShear = true;
                }
            }
        }

        return majorCornerShear;
    }

    /// <summary>
    /// Solves FramedWindowUnit (48 primitives &lt;= 84 -&gt; 11 B MissingMask11):
    ///   - Small arms [14f..60f): shatters ONLY glass (38..43) &amp; shutters (44..47), preserving masonry intact.
    ///   - Ordnance &gt;= 60f: breaches masonry sill/jambs/lintel/spandrel + mandatory jamb-&gt;lintel-&gt;spandrel collapse.
    /// </summary>
    public static int SolveFramedWindowImpact(
        in WallBaySegment seg,
        in WindowApertureSpec win,
        in SegmentCellGrid grid,
        ushort buildingId,
        byte zoneIndex,
        short cellU,
        short cellV,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        bool countInvocation = true)
    {
        var defaultProfile = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.FortressStone);
        return SolveFramedWindowImpact(
            in seg,
            in win,
            in grid,
            buildingId,
            zoneIndex,
            cellU,
            cellV,
            hitPt,
            splashRadius,
            rawDamage,
            in defaultProfile,
            cellDict,
            outUpdatedCells,
            out newlyDetachedCount,
            countInvocation);
    }

    public static int SolveFramedWindowImpact(
        in WallBaySegment seg,
        in WindowApertureSpec win,
        in SegmentCellGrid grid,
        ushort buildingId,
        byte zoneIndex,
        short cellU,
        short cellV,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        in ConstructiveMaterialProfile materialProfile,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        bool countInvocation = true)
    {
        newlyDetachedCount = 0;
        if (rawDamage < GlassSmallArmsMinDamage)
        {
            return 0;
        }

        Span<ConstructiveLocalBox> boxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
        int primCount = ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(
            in seg, in win, in grid, cellU, cellV, boxes);

        var key = new WallCellKey(
            buildingId,
            zoneIndex,
            seg.SegIndex,
            cellU,
            cellV,
            (byte)ConstructiveMemberKind.FramedWindowUnit);

        cellDict.TryGetValue(key, out var existing);
        ulong prevLo = existing?.MissingLo ?? 0UL;
        ulong nextLo = prevLo;
        ulong oobMask = 0UL;
        for (int i = 0; i < primCount; i++)
        {
            if (!boxes[i].IsValid)
            {
                oobMask |= 1UL << i;
            }
        }
        nextLo |= oobMask;

        bool masonryShock = rawDamage >= materialProfile.DamageThreshold;
        float effRad = MathF.Max(masonryShock ? 1.25f : 0.95f, splashRadius * (masonryShock ? 1.15f : 1.0f));
        float effRadSq = effRad * effRad;
        float impulseScale = Math.Clamp(rawDamage / 85f, 0.25f, 2.6f);

        bool anyHit = false;
        for (int i = 0; i < primCount; i++)
        {
            if (((nextLo >> i) & 1UL) != 0UL)
            {
                continue;
            }
            ref readonly var bx = ref boxes[i];
            bool isGlassOrShutter = bx.Role == ConstructivePrimRole.WindowGlass || bx.Role == ConstructivePrimRole.WindowShutter;
            if (!masonryShock && !isGlassOrShutter)
            {
                continue;
            }

            Vector3 wc = seg.LocalToWorld(0.5f * (bx.U0 + bx.U1), 0.5f * (bx.Y0 + bx.Y1), 0.5f * (bx.D0 + bx.D1));
            float distSq = Vector3.DistanceSquared(wc, hitPt);
            if (distSq > effRadSq)
            {
                continue;
            }

            if (isGlassOrShutter)
            {
                // Small arms >= 14f reliably shatters glass panes & splinters shutters within impact radius
                nextLo |= 1UL << i;
                anyHit = true;
            }
            else
            {
                float normDist = MathF.Sqrt(distSq) / effRad;
                float stress = (1.18f - normDist) * impulseScale;
                float thresh = (bx.Role == ConstructivePrimRole.WindowLintel ? 0.52f : 0.40f)
                    * Math.Clamp(materialProfile.BondMul, 0.55f, 1.45f);
                if (stress >= thresh)
                {
                    nextLo |= 1UL << i;
                    anyHit = true;
                }
            }
        }

        if (!anyHit)
        {
            return 0;
        }

        if (countInvocation)
        {
            System.Threading.Interlocked.Increment(ref _invocationCount);
        }

        if (masonryShock)
        {
            // Mandatory architectural lintel load-path rule:
            // If both left and right upper jamb bearings fail (or >= 75% of all jamb stones fail),
            // detach the entire load-bearing lintel (26..29), upper spandrel (30..37), and glass (38..43).
            bool leftJambTopIntact =
                ((nextLo >> 14) & 1UL) == 0UL || ((nextLo >> 15) & 1UL) == 0UL ||
                ((nextLo >> 16) & 1UL) == 0UL || ((nextLo >> 17) & 1UL) == 0UL;
            bool rightJambTopIntact =
                ((nextLo >> 22) & 1UL) == 0UL || ((nextLo >> 23) & 1UL) == 0UL ||
                ((nextLo >> 24) & 1UL) == 0UL || ((nextLo >> 25) & 1UL) == 0UL;
            int missingJambCount = BitOperations.PopCount((nextLo >> 10) & 0xFFFFUL);

            if ((!leftJambTopIntact && !rightJambTopIntact) || missingJambCount >= 12)
            {
                // Detach lintel (26..29), spandrel (30..37), glass (38..43)
                nextLo |= (0xFUL << 26) | (0xFFUL << 30) | (0x3FUL << 38);
            }

            // If all lintel blocks (26..29) are gone, unsupported spandrel above it collapses too
            if (((nextLo >> 26) & 0xFUL) == 0xFUL)
            {
                nextLo |= (0xFFUL << 30);
            }
        }

        ulong newlyLo = (nextLo & ~prevLo) & ~oobMask;
        if (newlyLo == 0UL && existing is not null)
        {
            return 0;
        }

        if (existing is null)
        {
            existing = new WallCellState(key, nextLo, 0UL);
            cellDict[key] = existing;
        }
        else
        {
            existing.MissingLo = nextLo;
        }

        newlyDetachedCount = BitOperations.PopCount(newlyLo);
        outUpdatedCells.Add(new WallCellUpdate(key, nextLo, 0UL, newlyLo, 0UL));
        return 1;
    }

    /// <summary>
    /// Solves FloorSlabQuadrant (36 primitives &lt;= 84 -&gt; 11 B MissingMask11):
    /// supports direct ordnance punch-through AND perimeter WallBay SupportDAG quadrant collapse.
    /// </summary>
    public static int SolveFloorSlabQuadImpact(
        in CgaZoneMeta slabZone,
        ushort buildingId,
        byte zoneIndex,
        byte quadIndex,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        bool forcePerimeterCollapse,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        bool countInvocation = true,
        FloorSlabZoneGeometry? slabGeom = null,
        ConstructiveObb[]? cachedBoxes = null)
    {
        var defaultProfile = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.FortressStone);
        return SolveFloorSlabQuadImpact(
            in slabZone,
            buildingId,
            zoneIndex,
            quadIndex,
            hitPt,
            splashRadius,
            rawDamage,
            in defaultProfile,
            forcePerimeterCollapse,
            cellDict,
            outUpdatedCells,
            out newlyDetachedCount,
            countInvocation,
            slabGeom,
            cachedBoxes);
    }

    public static int SolveFloorSlabQuadImpact(
        in CgaZoneMeta slabZone,
        ushort buildingId,
        byte zoneIndex,
        byte quadIndex,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        in ConstructiveMaterialProfile materialProfile,
        bool forcePerimeterCollapse,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        bool countInvocation = true,
        FloorSlabZoneGeometry? slabGeom = null,
        ConstructiveObb[]? cachedBoxes = null)
    {
        newlyDetachedCount = 0;
        if (!forcePerimeterCollapse && rawDamage < materialProfile.DamageThreshold)
        {
            return 0;
        }

        if (cachedBoxes is not null && cachedBoxes.Length >= ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount)
        {
            return SolveFloorSlabQuadImpactBoxes(
                cachedBoxes,
                ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount,
                buildingId, zoneIndex, quadIndex, hitPt, splashRadius, rawDamage,
                in materialProfile, forcePerimeterCollapse, cellDict, outUpdatedCells,
                out newlyDetachedCount, countInvocation);
        }

        Span<ConstructiveObb> stackBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount];
        int builtCount = ConstructiveGeometryKernel.BuildFloorSlabQuadWorldBoxes(in slabZone, slabGeom, quadIndex, stackBoxes);
        return SolveFloorSlabQuadImpactBoxes(
            stackBoxes,
            builtCount,
            buildingId, zoneIndex, quadIndex, hitPt, splashRadius, rawDamage,
            in materialProfile, forcePerimeterCollapse, cellDict, outUpdatedCells,
            out newlyDetachedCount, countInvocation);
    }

    private static int SolveFloorSlabQuadImpactBoxes(
        ReadOnlySpan<ConstructiveObb> boxes,
        int primCount,
        ushort buildingId,
        byte zoneIndex,
        byte quadIndex,
        Vector3 hitPt,
        float splashRadius,
        float rawDamage,
        in ConstructiveMaterialProfile materialProfile,
        bool forcePerimeterCollapse,
        Dictionary<WallCellKey, WallCellState> cellDict,
        List<WallCellUpdate> outUpdatedCells,
        out int newlyDetachedCount,
        bool countInvocation)
    {
        newlyDetachedCount = 0;
        const ulong FullSlabMask = (1UL << ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount) - 1UL;

        var key = new WallCellKey(
            buildingId,
            zoneIndex,
            quadIndex,
            0,
            0,
            (byte)ConstructiveMemberKind.FloorSlabQuadrant);

        cellDict.TryGetValue(key, out var existing);
        ulong prevLo = existing?.MissingLo ?? 0UL;
        ulong nextLo = prevLo;

        if (forcePerimeterCollapse)
        {
            nextLo = FullSlabMask;
        }
        else
        {
            float effRad = MathF.Max(1.4f, splashRadius * 1.15f);
            float effRadSq = effRad * effRad;
            float impulseScale = Math.Clamp(rawDamage / 85f, 0.7f, 2.6f);

            for (int i = 0; i < primCount; i++)
            {
                if (((nextLo >> i) & 1UL) != 0UL || !boxes[i].IsValid)
                {
                    continue;
                }
                float distSq = Vector3.DistanceSquared(boxes[i].Center, hitPt);
                if (distSq <= effRadSq)
                {
                    float normDist = MathF.Sqrt(distSq) / effRad;
                    float stress = (1.20f - normDist) * impulseScale;
                    float thresh = (boxes[i].Role == ConstructivePrimRole.SlabJoistRib ? 0.50f : 0.38f)
                        * Math.Clamp(materialProfile.BondMul, 0.55f, 1.45f);
                    if (stress >= thresh)
                    {
                        nextLo |= 1UL << i;
                    }
                }
            }

            // Overhang pruning: if both X-rib and Z-rib + lower ceiling plate are gone on a sub-panel, punch upper plate too
            for (int cellIdx = 0; cellIdx < 9; cellIdx++)
            {
                if (!boxes[cellIdx].IsValid)
                {
                    continue;
                }
                bool lowerGone = ((nextLo >> (9 + cellIdx)) & 1UL) != 0UL;
                bool ribXGone = ((nextLo >> (18 + cellIdx)) & 1UL) != 0UL;
                bool ribZGone = ((nextLo >> (27 + cellIdx)) & 1UL) != 0UL;
                if (lowerGone && ribXGone && ribZGone)
                {
                    nextLo |= 1UL << cellIdx;
                }
            }
        }

        ulong newlyLo = nextLo & ~prevLo;
        if (newlyLo == 0UL)
        {
            return 0;
        }

        if (countInvocation)
        {
            System.Threading.Interlocked.Increment(ref _invocationCount);
        }

        if (existing is null)
        {
            existing = new WallCellState(key, nextLo, 0UL);
            cellDict[key] = existing;
        }
        else
        {
            existing.MissingLo = nextLo;
        }

        newlyDetachedCount = BitOperations.PopCount(newlyLo);
        outUpdatedCells.Add(new WallCellUpdate(key, nextLo, 0UL, newlyLo, 0UL));
        return 1;
    }
}
