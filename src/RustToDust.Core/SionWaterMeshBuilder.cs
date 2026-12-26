using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core
{
    public sealed class SionWaterChunkData
    {
        public int ChunkX { get; init; }
        public int ChunkZ { get; init; }
        public Vector3 BoundsMin { get; init; }
        public Vector3 BoundsMax { get; init; }
        public Vector3[] Positions { get; init; } = Array.Empty<Vector3>();
        public Vector3[] Normals { get; init; } = Array.Empty<Vector3>();
        public Vector2[] FlowUv { get; init; } = Array.Empty<Vector2>();
        public Vector4[] FlowColor { get; init; } = Array.Empty<Vector4>();
        public int[] Indices { get; init; } = Array.Empty<int>();
    }

    /// <summary>
    /// Pure-C# deterministic sparse water surface mesh and downstream flow-field builder
    /// for Sion (Rhone, La Sionne, and hillside bisses). Emits frustum-cullable 8x8 (384m)
    /// chunks on the 1.5m water mask grid; returns empty when no water mask is present (Desert).
    /// </summary>
    public static class SionWaterMeshBuilder
    {
        public const int ChunkGrid = 8;
        public const byte DefaultWaterAlphaThreshold = 96;
        public const float WaterSurfaceLiftMeters = 0.42f;
        public const float BridgeDeckClearanceMeters = 0.35f;
        public const float BridgeOverBedThresholdMeters = 0.25f;
        public const float MinChannelCenterLiftMeters = 0.16f;
        public const int ElevationJacobiPasses = 12;
        public const int CoarseBlockSize = 4; // 512x512 (6m/cell) reach-scale flow potential grid
        public const int CoarseFlowJacobiPasses = 768;
        public const int FlowVectorJacobiPasses = 48;

        public static IReadOnlyList<SionWaterChunkData> Build(
            SionMapData? sionMap,
            byte alphaThreshold = DefaultWaterAlphaThreshold)
        {
            if (sionMap is null)
            {
                return Array.Empty<SionWaterChunkData>();
            }

            byte[]? mask = sionMap.WaterAlphaMask;
            int res = sionMap.SurfaceMaskRes;
            float sizeM = sionMap.Metadata.SizeMeters;
            if (mask is null || mask.Length < res * res || res <= 1 || sizeM <= 1f || sionMap.BaseDem.Length == 0)
            {
                return Array.Empty<SionWaterChunkData>();
            }

            int totalCells = res * res;
            float halfExtent = sizeM * 0.5f;
            float step = sizeM / (res - 1);

            var coreWater = new bool[totalCells];
            var activeIndicesList = new List<int>(totalCells / 32);
            for (int iz = 0; iz < res; iz++)
            {
                int row = iz * res;
                for (int ix = 0; ix < res; ix++)
                {
                    int idx = row + ix;
                    if (mask[idx] >= alphaThreshold)
                    {
                        coreWater[idx] = true;
                        activeIndicesList.Add(idx);
                    }
                }
            }

            if (activeIndicesList.Count == 0)
            {
                return Array.Empty<SionWaterChunkData>();
            }

            int[] coreIndices = activeIndicesList.ToArray();

            // 1-cell horizontal bank apron dilation so water edge tucks cleanly into sloped banks
            var dilatedWater = new bool[totalCells];
            var dilatedList = new List<int>(coreIndices.Length + coreIndices.Length / 2);
            for (int i = 0; i < coreIndices.Length; i++)
            {
                int idx = coreIndices[i];
                int ix = idx % res;
                int iz = idx / res;
                int x0 = Math.Max(0, ix - 1);
                int x1 = Math.Min(res - 1, ix + 1);
                int z0 = Math.Max(0, iz - 1);
                int z1 = Math.Min(res - 1, iz + 1);
                for (int nz = z0; nz <= z1; nz++)
                {
                    int nRow = nz * res;
                    for (int nx = x0; nx <= x1; nx++)
                    {
                        int nIdx = nRow + nx;
                        if (!dilatedWater[nIdx])
                        {
                            dilatedWater[nIdx] = true;
                            dilatedList.Add(nIdx);
                        }
                    }
                }
            }

            // Sample raw bed elevation on all active + apron vertices
            bool hasGround = sionMap.Ground.PopulatedTileCount > 0;
            var bedY = new float[totalCells];
            var bufA = new float[totalCells];
            var bufB = new float[totalCells];
            for (int i = 0; i < dilatedList.Count; i++)
            {
                int idx = dilatedList[i];
                int ix = idx % res;
                int iz = idx / res;
                float wx = -halfExtent + ix * step;
                float wz = -halfExtent + iz * step;
                float y;
                if (hasGround)
                {
                    if (!sionMap.Ground.TrySampleGroundLowest(wx, wz, out y, out _, 0.25f))
                    {
                        float maxY = sionMap.Ground.SampleGroundMaxY(wx, wz, 0.25f);
                        y = float.IsFinite(maxY) ? maxY : sionMap.SampleBaseDemBilinear(wx, wz);
                    }
                }
                else
                {
                    y = sionMap.SampleBaseDemBilinear(wx, wz);
                }
                bedY[idx] = y;
                bufA[idx] = y;
            }

            // Reject/clamp steep retaining-wall / bank-edge ramp cells where WaterAlphaMask
            // climbs a vertical canal wall (>0.32m per 1.5m cell above lowest neighbor) so high
            // wall-edge terrain never seeds Jacobi smoothing or pulls water curtains up walls.
            var isWallOutlier = new bool[totalCells];
            for (int pass = 0; pass < 8; pass++)
            {
                for (int i = 0; i < coreIndices.Length; i++)
                {
                    int idx = coreIndices[i];
                    int ix = idx % res;
                    int iz = idx / res;
                    float myY = bufA[idx];
                    float minNbY = myY;
                    int x0 = Math.Max(0, ix - 1);
                    int x1 = Math.Min(res - 1, ix + 1);
                    int z0 = Math.Max(0, iz - 1);
                    int z1 = Math.Min(res - 1, iz + 1);
                    for (int nz = z0; nz <= z1; nz++)
                    {
                        int nRow = nz * res;
                        for (int nx = x0; nx <= x1; nx++)
                        {
                            int nIdx = nRow + nx;
                            if (coreWater[nIdx] && bufA[nIdx] < minNbY)
                            {
                                minNbY = bufA[nIdx];
                            }
                        }
                    }
                    if (myY - minNbY > 0.32f)
                    {
                        isWallOutlier[idx] = true;
                        bufB[idx] = minNbY;
                    }
                    else
                    {
                        bufB[idx] = myY;
                    }
                }
                for (int i = 0; i < coreIndices.Length; i++)
                {
                    int idx = coreIndices[i];
                    bufA[idx] = bufB[idx];
                }
            }

            // 12-pass masked Jacobi channel smoothing over non-outlier channel-floor core cells
            // (wall-outlier cells are excluded so high bank heights never pull channel water upward).
            for (int pass = 0; pass < ElevationJacobiPasses; pass++)
            {
                for (int i = 0; i < coreIndices.Length; i++)
                {
                    int idx = coreIndices[i];
                    if (isWallOutlier[idx])
                    {
                        bufB[idx] = bufA[idx];
                        continue;
                    }
                    int ix = idx % res;
                    int iz = idx / res;
                    float sum = bufA[idx] * 2f;
                    float w = 2f;
                    if (ix > 0 && coreWater[idx - 1] && !isWallOutlier[idx - 1]) { sum += bufA[idx - 1]; w += 1f; }
                    if (ix + 1 < res && coreWater[idx + 1] && !isWallOutlier[idx + 1]) { sum += bufA[idx + 1]; w += 1f; }
                    if (iz > 0 && coreWater[idx - res] && !isWallOutlier[idx - res]) { sum += bufA[idx - res]; w += 1f; }
                    if (iz + 1 < res && coreWater[idx + res] && !isWallOutlier[idx + res]) { sum += bufA[idx + res]; w += 1f; }
                    bufB[idx] = sum / w;
                }
                (bufA, bufB) = (bufB, bufA);
            }

            // Snap wall-outlier core cells horizontally to the minimum adjacent channel-floor elevation
            for (int pass = 0; pass < 6; pass++)
            {
                for (int i = 0; i < coreIndices.Length; i++)
                {
                    int idx = coreIndices[i];
                    if (!isWallOutlier[idx])
                    {
                        bufB[idx] = bufA[idx];
                        continue;
                    }
                    int ix = idx % res;
                    int iz = idx / res;
                    float minNonOutlier = float.PositiveInfinity;
                    float minAnyCore = bufA[idx];
                    int x0 = Math.Max(0, ix - 1);
                    int x1 = Math.Min(res - 1, ix + 1);
                    int z0 = Math.Max(0, iz - 1);
                    int z1 = Math.Min(res - 1, iz + 1);
                    for (int nz = z0; nz <= z1; nz++)
                    {
                        int nRow = nz * res;
                        for (int nx = x0; nx <= x1; nx++)
                        {
                            int nIdx = nRow + nx;
                            if (!coreWater[nIdx]) continue;
                            if (!isWallOutlier[nIdx] && bufA[nIdx] < minNonOutlier)
                            {
                                minNonOutlier = bufA[nIdx];
                            }
                            if (bufA[nIdx] < minAnyCore)
                            {
                                minAnyCore = bufA[nIdx];
                            }
                        }
                    }
                    bufB[idx] = float.IsFinite(minNonOutlier) ? minNonOutlier : minAnyCore;
                }
                (bufA, bufB) = (bufB, bufA);
            }

            // Compute final water surface Y on core cells (+0.42m lift, min channel-center clearance, bridge clamp)
            var surfaceY = new float[totalCells];
            for (int i = 0; i < coreIndices.Length; i++)
            {
                int idx = coreIndices[i];
                int ix = idx % res;
                int iz = idx / res;
                float y = bufA[idx] + WaterSurfaceLiftMeters;

                bool isInteriorCenter =
                    !isWallOutlier[idx] &&
                    ix > 0 && coreWater[idx - 1] &&
                    ix + 1 < res && coreWater[idx + 1] &&
                    iz > 0 && coreWater[idx - res] &&
                    iz + 1 < res && coreWater[idx + res];
                if (isInteriorCenter)
                {
                    y = MathF.Max(y, bedY[idx] + MinChannelCenterLiftMeters);
                }

                float wx = -halfExtent + ix * step;
                float wz = -halfExtent + iz * step;
                float streetY = hasGround
                    ? sionMap.Ground.SampleGroundMaxY(wx, wz, 0.25f)
                    : sionMap.Streets.SampleStreetMaxY(wx, wz);
                if (float.IsFinite(streetY) && streetY > bedY[idx] + BridgeOverBedThresholdMeters)
                {
                    y = MathF.Min(y, streetY - BridgeDeckClearanceMeters);
                }

                surfaceY[idx] = y;
            }

            // Horizontal 1-cell bank apron tuck: set every apron vertex to the minimum adjacent
            // core-channel water elevation (preferring non-outlier channel cells, never averaging
            // in high wall cells) so water slices cleanly into vertical retaining walls.
            for (int i = 0; i < dilatedList.Count; i++)
            {
                int idx = dilatedList[i];
                if (coreWater[idx])
                {
                    continue;
                }

                int ix = idx % res;
                int iz = idx / res;
                float minNonOutlier = float.PositiveInfinity;
                float minAnyCore = float.PositiveInfinity;
                int x0 = Math.Max(0, ix - 1);
                int x1 = Math.Min(res - 1, ix + 1);
                int z0 = Math.Max(0, iz - 1);
                int z1 = Math.Min(res - 1, iz + 1);
                for (int nz = z0; nz <= z1; nz++)
                {
                    int nRow = nz * res;
                    for (int nx = x0; nx <= x1; nx++)
                    {
                        int nIdx = nRow + nx;
                        if (coreWater[nIdx])
                        {
                            float sy = surfaceY[nIdx];
                            if (!isWallOutlier[nIdx] && sy < minNonOutlier)
                            {
                                minNonOutlier = sy;
                            }
                            if (sy < minAnyCore)
                            {
                                minAnyCore = sy;
                            }
                        }
                    }
                }

                float y = float.IsFinite(minNonOutlier)
                    ? minNonOutlier
                    : (float.IsFinite(minAnyCore) ? minAnyCore : bedY[idx] + WaterSurfaceLiftMeters);
                float wx = -halfExtent + ix * step;
                float wz = -halfExtent + iz * step;
                float streetY = hasGround
                    ? sionMap.Ground.SampleGroundMaxY(wx, wz, 0.25f)
                    : sionMap.Streets.SampleStreetMaxY(wx, wz);
                if (float.IsFinite(streetY) && streetY > bedY[idx] + BridgeOverBedThresholdMeters)
                {
                    y = MathF.Min(y, streetY - BridgeDeckClearanceMeters);
                }
                surfaceY[idx] = y;
            }

            // Reach-scale masked Jacobi flow potential on a 4x4 downsampled grid (512x512, 6m/cell)
            // over smoothedFloorY (before bridge clamps) so cross-channel bathymetry decays while
            // kilometer-scale downstream river/canal/bisse gradients remain intact.
            int cRes = (res + CoarseBlockSize - 1) / CoarseBlockSize;
            int cTotal = cRes * cRes;
            var cActive = new bool[cTotal];
            var cSumY = new float[cTotal];
            var cCount = new int[cTotal];
            for (int i = 0; i < coreIndices.Length; i++)
            {
                int idx = coreIndices[i];
                int cx = (idx % res) / CoarseBlockSize;
                int cz = (idx / res) / CoarseBlockSize;
                int cIdx = cz * cRes + cx;
                cActive[cIdx] = true;
                cSumY[cIdx] += bufA[idx];
                cCount[cIdx]++;
            }

            var cActiveList = new List<int>(cTotal / 16);
            var cA = new float[cTotal];
            var cB = new float[cTotal];
            for (int cIdx = 0; cIdx < cTotal; cIdx++)
            {
                if (cActive[cIdx])
                {
                    cA[cIdx] = cSumY[cIdx] / cCount[cIdx];
                    cActiveList.Add(cIdx);
                }
            }
            int[] cIndices = cActiveList.ToArray();

            for (int pass = 0; pass < CoarseFlowJacobiPasses; pass++)
            {
                for (int i = 0; i < cIndices.Length; i++)
                {
                    int cIdx = cIndices[i];
                    int cx = cIdx % cRes;
                    int cz = cIdx / cRes;
                    float sum = cA[cIdx];
                    float w = 1f;
                    if (cx > 0 && cActive[cIdx - 1]) { sum += cA[cIdx - 1]; w += 1f; }
                    if (cx + 1 < cRes && cActive[cIdx + 1]) { sum += cA[cIdx + 1]; w += 1f; }
                    if (cz > 0 && cActive[cIdx - cRes]) { sum += cA[cIdx - cRes]; w += 1f; }
                    if (cz + 1 < cRes && cActive[cIdx + cRes]) { sum += cA[cIdx + cRes]; w += 1f; }
                    cB[cIdx] = sum / w;
                }
                (cA, cB) = (cB, cA);
            }

            float cStep = step * CoarseBlockSize;
            var cFlowX = new float[cTotal];
            var cFlowZ = new float[cTotal];
            var cSpeed = new float[cTotal];
            const int CoarseGradRadius = 6;
            for (int i = 0; i < cIndices.Length; i++)
            {
                int cIdx = cIndices[i];
                int cx = cIdx % cRes;
                int cz = cIdx / cRes;
                float yc = cA[cIdx];

                float sumGx = 0f;
                int countGx = 0;
                float sumGz = 0f;
                int countGz = 0;
                for (int r = 1; r <= CoarseGradRadius; r++)
                {
                    bool hasL = cx - r >= 0 && cActive[cIdx - r];
                    bool hasR = cx + r < cRes && cActive[cIdx + r];
                    if (hasL && hasR)
                    {
                        sumGx += -(cA[cIdx + r] - cA[cIdx - r]) / (2f * r * cStep);
                        countGx++;
                    }
                    else if (hasR)
                    {
                        sumGx += -(cA[cIdx + r] - yc) / (r * cStep);
                        countGx++;
                    }
                    else if (hasL)
                    {
                        sumGx += -(yc - cA[cIdx - r]) / (r * cStep);
                        countGx++;
                    }

                    bool hasU = cz - r >= 0 && cActive[cIdx - r * cRes];
                    bool hasD = cz + r < cRes && cActive[cIdx + r * cRes];
                    if (hasU && hasD)
                    {
                        sumGz += -(cA[cIdx + r * cRes] - cA[cIdx - r * cRes]) / (2f * r * cStep);
                        countGz++;
                    }
                    else if (hasD)
                    {
                        sumGz += -(cA[cIdx + r * cRes] - yc) / (r * cStep);
                        countGz++;
                    }
                    else if (hasU)
                    {
                        sumGz += -(yc - cA[cIdx - r * cRes]) / (r * cStep);
                        countGz++;
                    }
                }

                float gx = countGx > 0 ? sumGx / countGx : 0f;
                float gz = countGz > 0 ? sumGz / countGz : 0f;
                float slope = MathF.Sqrt(gx * gx + gz * gz);
                cSpeed[cIdx] = slope;
                if (slope > 1e-6f)
                {
                    cFlowX[cIdx] = gx / slope;
                    cFlowZ[cIdx] = gz / slope;
                }
                else
                {
                    cFlowX[cIdx] = -0.59f;
                    cFlowZ[cIdx] = 0.8074f;
                }
            }

            // Sample reach-scale downstream flow onto fine core cells
            var flowX = new float[totalCells];
            var flowZ = new float[totalCells];
            var flowSpeed = new float[totalCells];
            for (int i = 0; i < coreIndices.Length; i++)
            {
                int idx = coreIndices[i];
                int cx = (idx % res) / CoarseBlockSize;
                int cz = (idx / res) / CoarseBlockSize;
                int cIdx = cz * cRes + cx;
                flowX[idx] = cFlowX[cIdx];
                flowZ[idx] = cFlowZ[cIdx];
                flowSpeed[idx] = cSpeed[cIdx];
            }

            // Smooth flow direction vectors along core water to eliminate eddies / bank normal artifacts
            var flowX2 = new float[totalCells];
            var flowZ2 = new float[totalCells];
            var speed2 = new float[totalCells];
            for (int pass = 0; pass < FlowVectorJacobiPasses; pass++)
            {
                for (int i = 0; i < coreIndices.Length; i++)
                {
                    int idx = coreIndices[i];
                    int ix = idx % res;
                    int iz = idx / res;
                    float sx = flowX[idx] * 2f;
                    float sz = flowZ[idx] * 2f;
                    float ss = flowSpeed[idx] * 2f;
                    float w = 2f;
                    if (ix > 0 && coreWater[idx - 1]) { sx += flowX[idx - 1]; sz += flowZ[idx - 1]; ss += flowSpeed[idx - 1]; w += 1f; }
                    if (ix + 1 < res && coreWater[idx + 1]) { sx += flowX[idx + 1]; sz += flowZ[idx + 1]; ss += flowSpeed[idx + 1]; w += 1f; }
                    if (iz > 0 && coreWater[idx - res]) { sx += flowX[idx - res]; sz += flowZ[idx - res]; ss += flowSpeed[idx - res]; w += 1f; }
                    if (iz + 1 < res && coreWater[idx + res]) { sx += flowX[idx + res]; sz += flowZ[idx + res]; ss += flowSpeed[idx + res]; w += 1f; }

                    float len = MathF.Sqrt(sx * sx + sz * sz);
                    if (len > 1e-6f)
                    {
                        flowX2[idx] = sx / len;
                        flowZ2[idx] = sz / len;
                    }
                    else
                    {
                        flowX2[idx] = -0.59f;
                        flowZ2[idx] = 0.8074f;
                    }
                    speed2[idx] = ss / w;
                }
                (flowX, flowX2) = (flowX2, flowX);
                (flowZ, flowZ2) = (flowZ2, flowZ);
                (flowSpeed, speed2) = (speed2, flowSpeed);
            }

            // Propagate smoothed flow vectors onto 1-cell bank apron vertices
            for (int i = 0; i < dilatedList.Count; i++)
            {
                int idx = dilatedList[i];
                if (coreWater[idx])
                {
                    continue;
                }
                int ix = idx % res;
                int iz = idx / res;
                float sx = 0f, sz = 0f, ss = 0f;
                int cnt = 0;
                int x0 = Math.Max(0, ix - 1);
                int x1 = Math.Min(res - 1, ix + 1);
                int z0 = Math.Max(0, iz - 1);
                int z1 = Math.Min(res - 1, iz + 1);
                for (int nz = z0; nz <= z1; nz++)
                {
                    int nRow = nz * res;
                    for (int nx = x0; nx <= x1; nx++)
                    {
                        int nIdx = nRow + nx;
                        if (coreWater[nIdx])
                        {
                            sx += flowX[nIdx];
                            sz += flowZ[nIdx];
                            ss += flowSpeed[nIdx];
                            cnt++;
                        }
                    }
                }
                float len = MathF.Sqrt(sx * sx + sz * sz);
                if (len > 1e-6f)
                {
                    flowX[idx] = sx / len;
                    flowZ[idx] = sz / len;
                }
                else
                {
                    flowX[idx] = -0.59f;
                    flowZ[idx] = 0.8074f;
                }
                flowSpeed[idx] = cnt > 0 ? ss / cnt : 0f;
            }

            // Emit sparse 8x8 (384m) frustum-cullable chunks
            int chunkCells = (res + ChunkGrid - 1) / ChunkGrid; // 256 for res=2048
            var chunks = new List<SionWaterChunkData>(64);
            var localVertIndex = new int[totalCells];
            Array.Fill(localVertIndex, -1);
            var touchedGlobalVerts = new List<int>(8192);

            for (int cz = 0; cz < ChunkGrid; cz++)
            {
                int qzStart = cz * chunkCells;
                int qzEnd = Math.Min(res - 2, (cz + 1) * chunkCells - 1);
                if (qzStart > qzEnd) continue;

                for (int cx = 0; cx < ChunkGrid; cx++)
                {
                    int qxStart = cx * chunkCells;
                    int qxEnd = Math.Min(res - 2, (cx + 1) * chunkCells - 1);
                    if (qxStart > qxEnd) continue;

                    var positions = new List<Vector3>(2048);
                    var normals = new List<Vector3>(2048);
                    var flowUvs = new List<Vector2>(2048);
                    var flowColors = new List<Vector4>(2048);
                    var indices = new List<int>(8192);
                    touchedGlobalVerts.Clear();

                    Vector3 bMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                    Vector3 bMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

                    int GetOrAddVertex(int ix, int iz)
                    {
                        int gIdx = iz * res + ix;
                        int existing = localVertIndex[gIdx];
                        if (existing >= 0)
                        {
                            return existing;
                        }

                        float wx = -halfExtent + ix * step;
                        float wz = -halfExtent + iz * step;
                        float wy = surfaceY[gIdx];
                        var pos = new Vector3(wx, wy, wz);

                        // Smooth water surface normal from reach-scale slope (avoids BaseDem ushort contour banding)
                        int cIdx = Math.Clamp((iz / CoarseBlockSize) * cRes + (ix / CoarseBlockSize), 0, cTotal - 1);
                        float slopeMag = Math.Clamp(cSpeed[cIdx], 0f, 0.45f);
                        var nrm = Vector3.Normalize(new Vector3(flowX[gIdx] * slopeMag, 1f, flowZ[gIdx] * slopeMag));

                        float fx = flowX[gIdx];
                        float fz = flowZ[gIdx];
                        float fLen = MathF.Sqrt(fx * fx + fz * fz);
                        if (fLen > 1e-6f && float.IsFinite(fLen))
                        {
                            fx /= fLen;
                            fz /= fLen;
                        }
                        else
                        {
                            fx = -0.59f;
                            fz = 0.8074f;
                        }

                        // Normalize slope into [0.35, 1.0] flow speed factor for shader UV advection
                        float speedNorm = Math.Clamp(0.38f + flowSpeed[gIdx] * 14.0f, 0.38f, 1.0f);
                        bool isCore = coreWater[gIdx];
                        bool isInterior = isCore && !isWallOutlier[gIdx] &&
                            ix > 0 && coreWater[gIdx - 1] &&
                            ix + 1 < res && coreWater[gIdx + 1] &&
                            iz > 0 && coreWater[gIdx - res] &&
                            iz + 1 < res && coreWater[gIdx + res];
                        float bankMask = !isCore ? 1.0f : (isInterior ? 0.0f : 0.45f);
                        float alphaNorm = mask[gIdx] / 255f;

                        int localIdx = positions.Count;
                        positions.Add(pos);
                        normals.Add(nrm);
                        flowUvs.Add(new Vector2(fx, fz));
                        flowColors.Add(new Vector4(speedNorm, bankMask, alphaNorm, 1.0f));

                        localVertIndex[gIdx] = localIdx;
                        touchedGlobalVerts.Add(gIdx);

                        bMin = Vector3.Min(bMin, pos);
                        bMax = Vector3.Max(bMax, pos);
                        return localIdx;
                    }

                    for (int iz = qzStart; iz <= qzEnd; iz++)
                    {
                        int row0 = iz * res;
                        int row1 = (iz + 1) * res;
                        for (int ix = qxStart; ix <= qxEnd; ix++)
                        {
                            int i00 = row0 + ix;
                            int i10 = row0 + ix + 1;
                            int i01 = row1 + ix;
                            int i11 = row1 + ix + 1;

                            // Emit quad if at least one corner is core water (1-cell apron surrounds core)
                            if (!coreWater[i00] && !coreWater[i10] && !coreWater[i01] && !coreWater[i11])
                            {
                                continue;
                            }

                            int v00 = GetOrAddVertex(ix, iz);
                            int v10 = GetOrAddVertex(ix + 1, iz);
                            int v01 = GetOrAddVertex(ix, iz + 1);
                            int v11 = GetOrAddVertex(ix + 1, iz + 1);

                            // Clockwise from above (+Y normal) for Godot Spatial cull_back
                            indices.Add(v00);
                            indices.Add(v10);
                            indices.Add(v11);

                            indices.Add(v00);
                            indices.Add(v11);
                            indices.Add(v01);
                        }
                    }

                    for (int t = 0; t < touchedGlobalVerts.Count; t++)
                    {
                        localVertIndex[touchedGlobalVerts[t]] = -1;
                    }

                    if (indices.Count > 0)
                    {
                        chunks.Add(new SionWaterChunkData
                        {
                            ChunkX = cx,
                            ChunkZ = cz,
                            BoundsMin = bMin,
                            BoundsMax = bMax,
                            Positions = positions.ToArray(),
                            Normals = normals.ToArray(),
                            FlowUv = flowUvs.ToArray(),
                            FlowColor = flowColors.ToArray(),
                            Indices = indices.ToArray()
                        });
                    }
                }
            }

            return chunks;
        }
    }
}
