using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RustToDust.Client;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionTileStreamingTests
    {
        [Fact]
        public void Lod2GlbDecoder_DecodesAllSionTilesWithGodotCwWindingAndValidPalettes()
        {
            string sionDir = SionMapLoader.LocateSionDirectory();
            string tilesDir = Path.Combine(sionDir, "tiles");
            string[] glbFiles = Directory.GetFiles(tilesDir, "city_lod2_*.glb", SearchOption.TopDirectoryOnly);
            Array.Sort(glbFiles, StringComparer.OrdinalIgnoreCase);

            Assert.True(glbFiles.Length >= 245, $"Expected >= 245 Sion LOD2 GLB tiles, found {glbFiles.Length}");

            int totalTrisChecked = 0;
            int totalDegenerate = 0;

            foreach (string path in glbFiles)
            {
                StagedLod2Mesh mesh = SionLod2GlbDecoder.DecodeFile(path);
                Assert.False(mesh.IsEmpty, $"Expected non-empty LOD2 mesh for '{Path.GetFileName(path)}'");
                Assert.Equal(mesh.Positions.Length, mesh.Normals.Length);
                Assert.Equal(mesh.Positions.Length, mesh.Uvs.Length);
                Assert.Equal(mesh.Positions.Length, mesh.ColorsRgba.Length);
                Assert.True((mesh.CwIndices.Length % 3) == 0, $"Index count not multiple of 3 in {Path.GetFileName(path)}");

                Assert.True(
                    float.IsFinite(mesh.BoundsMin.X) && float.IsFinite(mesh.BoundsMax.X) &&
                    mesh.BoundsMin.X <= mesh.BoundsMax.X &&
                    mesh.BoundsMin.Y <= mesh.BoundsMax.Y &&
                    mesh.BoundsMin.Z <= mesh.BoundsMax.Z,
                    $"Invalid bounds in {Path.GetFileName(path)}");

                for (int v = 0; v < mesh.Positions.Length; v++)
                {
                    float nLen = mesh.Normals[v].Length();
                    Assert.InRange(nLen, 0.99f, 1.01f);

                    ConstructiveKitCatalog.UnpackPaletteColorG(
                        mesh.ColorsRgba[v].Y,
                        out int palId,
                        out bool hasWin,
                        out _);
                    Assert.InRange(palId, 0, 28);
                    Assert.False(hasWin);
                    Assert.Equal(0.86f, mesh.ColorsRgba[v].Z, precision: 4);
                }

                for (int k = 0; k < mesh.CwIndices.Length; k += 3)
                {
                    int i0 = mesh.CwIndices[k];
                    int i1 = mesh.CwIndices[k + 1];
                    int i2 = mesh.CwIndices[k + 2];
                    Assert.InRange(i0, 0, mesh.Positions.Length - 1);
                    Assert.InRange(i1, 0, mesh.Positions.Length - 1);
                    Assert.InRange(i2, 0, mesh.Positions.Length - 1);

                    // Godot CW outward winding: (p2 - p0) x (p1 - p0) points along outward normal (+n0).
                    Vector3 p0 = mesh.Positions[i0];
                    Vector3 p1 = mesh.Positions[i1];
                    Vector3 p2 = mesh.Positions[i2];
                    Vector3 cwCross = Vector3.Cross(p2 - p0, p1 - p0);
                    float area2 = cwCross.Length();
                    if (area2 < 1e-5f)
                    {
                        totalDegenerate++;
                        continue;
                    }
                    float dot = Vector3.Dot(cwCross, mesh.Normals[i0]);
                    Assert.True(
                        dot > 0f,
                        $"Inverted triangle winding in {Path.GetFileName(path)} tri {k / 3}: dot={dot:F6} (expected > 0 for Godot CW)");
                    totalTrisChecked++;
                }
            }

            Assert.True(totalTrisChecked > 50_000, $"Expected > 50k verified LOD2 triangles across 245 tiles, got {totalTrisChecked} (degen={totalDegenerate})");
        }

        [Fact]
        public void Lod2GlbDecoder_HandlesNodeTransformUint32IndicesByteStrideAndRejectsCorruptInputs()
        {
            // Build synthetic valid GLB with:
            // - node translation (10, 20, 30) and 90-deg Y rotation
            // - strided POSITION bufferView (byteStride=16)
            // - UNSIGNED_INT (5125) indices
            // - material name "fortress_stone" -> palette 1
            byte[] bin = BuildSyntheticBinBuffer(out int posBvLen, out int nrmOff, out int nrmBvLen, out int idxOff, out int idxBvLen);
            string json = $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [ { "nodes": [ 0 ] } ],
              "nodes": [
                {
                  "mesh": 0,
                  "translation": [10.0, 20.0, 30.0],
                  "rotation": [0.0, 0.70710678, 0.0, 0.70710678],
                  "scale": [1.0, 1.0, 1.0]
                }
              ],
              "materials": [ { "name": "fortress_stone" } ],
              "meshes": [
                {
                  "primitives": [
                    {
                      "attributes": { "POSITION": 0, "NORMAL": 1 },
                      "indices": 2,
                      "material": 0,
                      "mode": 4
                    }
                  ]
                }
              ],
              "buffers": [ { "byteLength": {{bin.Length}} } ],
              "bufferViews": [
                { "buffer": 0, "byteOffset": 0, "byteLength": {{posBvLen}}, "byteStride": 16 },
                { "buffer": 0, "byteOffset": {{nrmOff}}, "byteLength": {{nrmBvLen}} },
                { "buffer": 0, "byteOffset": {{idxOff}}, "byteLength": {{idxBvLen}} }
              ],
              "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
                { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" },
                { "bufferView": 2, "componentType": 5125, "count": 3, "type": "SCALAR" }
              ]
            }
            """;

            byte[] glb = PackGlb(json, bin);
            StagedLod2Mesh decoded = SionLod2GlbDecoder.DecodeBytes(glb, "synthetic.glb");
            Assert.Equal(3, decoded.Positions.Length);
            Assert.Equal(new[] { 0, 2, 1 }, decoded.CwIndices); // CCW (0,1,2) -> Godot CW (0,2,1)

            // Vertex 0 was (0,0,0) -> translated to (10,20,30); Vertex 1 was (2,0,0) rotated +90 deg around Y -> (0,0,-2) + (10,20,30) = (10,20,28)
            Assert.InRange(Vector3.Distance(decoded.Positions[0], new Vector3(10f, 20f, 30f)), 0f, 1e-4f);
            Assert.InRange(Vector3.Distance(decoded.Positions[1], new Vector3(10f, 20f, 28f)), 0f, 1e-4f);
            Assert.InRange(Vector3.Distance(decoded.Normals[0], Vector3.UnitY), 0f, 1e-4f);

            ConstructiveKitCatalog.UnpackPaletteColorG(decoded.ColorsRgba[0].Y, out int palId, out bool hasWin, out var style);
            Assert.Equal(1, palId);
            Assert.False(hasWin);
            Assert.Equal(ConstructiveFacadeStyle.HeritageOldTown, style);

            // Negative checks: bad magic, truncated buffer, out-of-bounds index
            byte[] badMagic = (byte[])glb.Clone();
            badMagic[0] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => SionLod2GlbDecoder.DecodeBytes(badMagic, "bad_magic"));

            Assert.Throws<InvalidDataException>(() => SionLod2GlbDecoder.DecodeBytes(glb.AsSpan(0, 10), "too_short"));
            Assert.Throws<InvalidDataException>(() => SionLod2GlbDecoder.DecodeBytes(glb.AsSpan(0, glb.Length - 8), "truncated"));

            byte[] badIdxBin = (byte[])bin.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badIdxBin.AsSpan(idxOff + 8, 4), 99u);
            byte[] badIdxGlb = PackGlb(json, badIdxBin);
            Assert.Throws<InvalidDataException>(() => SionLod2GlbDecoder.DecodeBytes(badIdxGlb, "oob_index"));
        }

        [Fact]
        public async Task RcgaAndStreetAndArticulationStaging_BitIdenticalAndThreadSafeUnderConcurrency()
        {
            SionMapData sion = SionMapLoader.Load();
            SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
            SionStreetCatalog streets = sion.Streets;

            var populatedCityTiles = new List<(int Tx, int Tz)>();
            for (int tz = 5; tz <= 10; tz++)
            {
                for (int tx = 5; tx <= 10; tx++)
                {
                    if (catalog.GetBuildingIdsForTile(tx, tz).Count > 0)
                    {
                        populatedCityTiles.Add((tx, tz));
                        if (populatedCityTiles.Count >= 16) break;
                    }
                }
                if (populatedCityTiles.Count >= 16) break;
            }
            Assert.True(populatedCityTiles.Count >= 16, $"Expected >= 16 populated central Sion tiles, got {populatedCityTiles.Count}");

            // Stress concurrent BuildRcgaTile + BuildStreetTile + BuildArticulationTile from 8 worker tasks simultaneously
            var stagedRcgaMap = new ConcurrentDictionary<(int, int), StagedRcgaTile>();
            var stagedStreetMap = new ConcurrentDictionary<(int, int), StagedStreetTile>();
            var stagedArtMap = new ConcurrentDictionary<(int, int), StagedArticulationTile>();
            var startGate = new ManualResetEventSlim(false);

            Task[] workers = Enumerable.Range(0, 8).Select(workerIdx => Task.Run(() =>
            {
                startGate.Wait();
                for (int i = 0; i < populatedCityTiles.Count; i++)
                {
                    var (tx, tz) = populatedCityTiles[(i + workerIdx * 3) % populatedCityTiles.Count];
                    StagedRcgaTile rcga = SionTileMeshStaging.BuildRcgaTile(catalog, tx, tz);
                    stagedRcgaMap[(tx, tz)] = rcga;

                    if (streets.HasTile(tx, tz))
                    {
                        StagedStreetTile st = SionTileMeshStaging.BuildStreetTile(streets, tx, tz);
                        stagedStreetMap[(tx, tz)] = st;
                    }

                    StagedArticulationTile art = SionTileMeshStaging.BuildArticulationTile(
                        catalog, tx, tz, destruction: null, terrain: null, includeMullions: false, renderVer: 0, qualityTier: 1);
                    stagedArtMap[(tx, tz)] = art;
                }
            })).ToArray();

            startGate.Set();
            await Task.WhenAll(workers);

            // Bit-identical verification against sequential reference unpack
            foreach (var (tx, tz) in populatedCityTiles)
            {
                StagedRcgaTile staged = stagedRcgaMap[(tx, tz)];
                Assert.False(staged.IsEmpty);

                Assert.True(catalog.TryGetTileGeometry(tx, tz, out var tile) && tile is not null);
                UnpackedRcgaRenderTile unpacked = tile!.GetOrBuildUnpackedRenderTile();
                var refIdx = new int[unpacked.CwBldgRelativeIndices.Length];
                tile.CopyFilteredRenderIndices(static _ => 0UL, refIdx);
                var refUvs = (Vector2[])unpacked.Uvs.Clone();
                var refCols = (Vector4[])unpacked.ColorsRgba.Clone();
                ConstructiveGeometryKernel.PackTileProceduralWindowChannels(catalog, tile, unpacked, refIdx, refUvs, refCols);

                Assert.Equal(unpacked.Positions, staged.Positions);
                Assert.Equal(unpacked.Normals, staged.Normals);
                Assert.Equal(refUvs, staged.Uvs);
                Assert.Equal(refCols, staged.ColorsRgba);
                Assert.Equal(refIdx, staged.BaseIndices);

                if (streets.HasTile(tx, tz))
                {
                    StagedStreetTile st = stagedStreetMap[(tx, tz)];
                    Assert.True(streets.TryGetTile(tx, tz, out var refSt) && refSt is not null);
                    Assert.Equal(refSt!.Positions, st.Positions);
                    Assert.Equal(refSt.Normals, st.Normals);
                    Assert.Equal(refSt.Uvs, st.Uvs);
                    Assert.Equal(refSt.ColorsRgba, st.ColorsRgba);
                    Assert.Equal(refSt.CwRenderIndices, st.CwIndices);
                }

                StagedArticulationTile refArt = SionTileMeshStaging.BuildArticulationTile(
                    catalog, tx, tz, destruction: null, terrain: null, includeMullions: false, renderVer: 0, qualityTier: 1);
                StagedArticulationTile concArt = stagedArtMap[(tx, tz)];
                Assert.Equal(refArt.Positions, concArt.Positions);
                Assert.Equal(refArt.Normals, concArt.Normals);
                Assert.Equal(refArt.ColorsRgba, concArt.ColorsRgba);
                Assert.Equal(refArt.Indices, concArt.Indices);
            }
        }

        [Fact]
        public void AsyncStageQueue_RespectsCancellationGenerationPriorityAndFrameBudget()
        {
            using var queue = new SionAsyncTileStageQueue(maxWorkers: 2);
            using var gen1Gate = new ManualResetEventSlim(false);
            using var gen1Started = new CountdownEvent(2);

            // Enqueue 8 stale-generation items blocked behind gen1Gate
            for (int i = 0; i < 8; i++)
            {
                int id = i;
                queue.EnqueueCustom(id, 0, id, distanceSq: (8 - id) * 100f, () =>
                {
                    if (gen1Started.CurrentCount > 0)
                    {
                        try { gen1Started.Signal(); } catch (InvalidOperationException) { }
                    }
                    gen1Gate.Wait(TimeSpan.FromSeconds(20));
                    return $"stale-{id}";
                });
            }

            Assert.True(gen1Started.Wait(TimeSpan.FromSeconds(20)), "Expected 2 workers to start gen1 tasks");
            long gen2 = queue.CancelAndBumpGeneration();
            Assert.Equal(2L, gen2);
            gen1Gate.Set();

            // Enqueue 32 gen2 items with shuffled distances
            var distByTile = new Dictionary<int, float>(32);
            for (int i = 0; i < 32; i++)
            {
                int tileIdx = (i * 11 + 7) % 32;
                float distSq = (tileIdx + 1) * 50f;
                distByTile[tileIdx] = distSq;
                int captured = tileIdx;
                queue.EnqueueCustom(captured, 1, captured, distSq, () => captured);
            }

            // Wait for all 32 gen2 workers to finish staging (bounded spin)
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (queue.PendingCount > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.Equal(0, queue.PendingCount);
            Assert.Equal(32, queue.ReadyCount);

            // Drain across budgeted slices of max 2 per frame, verifying strictly non-decreasing distance order and zero stale items
            var committedOrder = new List<int>(32);
            int slices = 0;
            while (queue.HasWork && slices < 32)
            {
                int sliceCount = queue.DrainBudgetedClosest(
                    maxUploads: 2,
                    maxBudgetMs: 100.0,
                    res => distByTile[res.TileIdx],
                    res =>
                    {
                        Assert.Equal(gen2, res.Generation);
                        Assert.Null(res.Error);
                        int val = Assert.IsType<int>(res.Payload);
                        committedOrder.Add(val);
                    },
                    out _,
                    out _);
                Assert.InRange(sliceCount, 1, 2);
                slices++;
            }

            Assert.Equal(16, slices);
            Assert.Equal(32, committedOrder.Count);
            Assert.False(queue.HasWork);
            for (int i = 0; i < 32; i++)
            {
                Assert.Equal(i, committedOrder[i]);
            }
        }

        [Fact]
        public void Wave1Respawn_AsyncStageQueue_CameraJumpOver100m_ReprioritizesNewTilesAheadOfStaleQueuedTiles()
        {
            using var queue = new SionAsyncTileStageQueue(maxWorkers: 1);
            using var blockerStarted = new ManualResetEventSlim(false);
            using var releaseBlocker = new ManualResetEventSlim(false);
            var executionOrder = new List<int>(4);
            var orderGate = new object();

            // Establish pre-jump camera at (0, 0)
            Assert.False(queue.NotifyCameraPosition(0f, 0f));

            // Occupy the single worker so subsequent items remain in _pendingByKey
            queue.EnqueueCustom(tx: 0, tz: 0, tileIdx: 0, distanceSq: 1f, () =>
            {
                blockerStarted.Set();
                releaseBlocker.Wait(TimeSpan.FromSeconds(10));
                lock (orderGate) executionOrder.Add(0);
                return 0;
            });
            Assert.True(blockerStarted.Wait(TimeSpan.FromSeconds(10)), "Expected worker to start blocker item");

            // Enqueue stale pre-jump tile near (0, 0) with tiny DistanceSq=50
            queue.EnqueueCustom(tx: 0, tz: 0, tileIdx: 10, distanceSq: 50f, () =>
            {
                lock (orderGate) executionOrder.Add(10);
                return 10;
            });

            // Small <100m move must NOT trigger jump invalidation
            Assert.False(queue.NotifyCameraPosition(40f, 0f));

            // Simulate >100m respawn camera jump to (1200, 1200) with live distance re-evaluation
            bool jumped = queue.NotifyCameraPosition(
                1200f,
                1200f,
                (tx, tz, tileIdx) => tileIdx == 10 ? (1200f * 1200f + 1200f * 1200f) : 400f);
            Assert.True(jumped, "Expected >100m camera jump to invalidate/recompute pending tile distances");

            // Enqueue new respawn destination tile near (1200, 1200) with DistanceSq=400 (larger than stale 50, smaller than recomputed 2.88M)
            queue.EnqueueCustom(tx: 12, tz: 12, tileIdx: 240, distanceSq: 400f, () =>
            {
                lock (orderGate) executionOrder.Add(240);
                return 240;
            });

            releaseBlocker.Set();

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (queue.PendingCount > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.Equal(0, queue.PendingCount);
            Assert.Equal(new[] { 0, 240, 10 }, executionOrder);

            // Also verify null selector (infinity invalidation) deprioritizes stale pre-jump tiles below any newly enqueued tile
            using var blocker2Started = new ManualResetEventSlim(false);
            using var releaseBlocker2 = new ManualResetEventSlim(false);
            var order2 = new List<int>(4);
            queue.EnqueueCustom(tx: 12, tz: 12, tileIdx: 1, distanceSq: 1f, () =>
            {
                blocker2Started.Set();
                releaseBlocker2.Wait(TimeSpan.FromSeconds(10));
                lock (orderGate) order2.Add(1);
                return 1;
            });
            Assert.True(blocker2Started.Wait(TimeSpan.FromSeconds(10)));
            queue.EnqueueCustom(tx: 12, tz: 12, tileIdx: 11, distanceSq: 25f, () =>
            {
                lock (orderGate) order2.Add(11);
                return 11;
            });
            Assert.True(queue.NotifyCameraPosition(0f, 0f, distanceSqSelector: null));
            queue.EnqueueCustom(tx: 0, tz: 0, tileIdx: 241, distanceSq: 900f, () =>
            {
                lock (orderGate) order2.Add(241);
                return 241;
            });
            releaseBlocker2.Set();

            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (queue.PendingCount > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.Equal(0, queue.PendingCount);
            Assert.Equal(new[] { 1, 241, 11 }, order2);
        }

        [Fact]
        public void MainCs_CallsPrecipUpdateWeatherStrictlyOncePerProcessBranch_AndWorldCityRemovesGltfDocument()
        {
            string repoRoot = LocateRepoRoot();
            string mainPath = Path.Combine(repoRoot, "client", "Main.cs");
            string mainSrc = File.ReadAllText(mainPath);

            // Verify strictly 4 total calls across the 4 mutually exclusive _Process branches (menu, lobby, perf, normal).
            MatchCollection allCalls = Regex.Matches(mainSrc, @"_precip\.UpdateWeather\(");
            Assert.Equal(4, allCalls.Count);

            int processStart = mainSrc.IndexOf("public override void _Process(", StringComparison.Ordinal);
            Assert.True(processStart > 0, "Could not locate _Process in Main.cs");
            int perfBranchStart = mainSrc.IndexOf("if (_perfTargetFrames > 0)", processStart, StringComparison.Ordinal);
            Assert.True(perfBranchStart > 0, "Could not locate perf branch in Main.cs");
            int perfBranchEnd = mainSrc.IndexOf("PrintPerfSummaryAndQuit();", perfBranchStart, StringComparison.Ordinal);
            Assert.True(perfBranchEnd > perfBranchStart, "Could not locate end of perf branch in Main.cs");
            string perfBranch = mainSrc.Substring(perfBranchStart, perfBranchEnd - perfBranchStart);
            Assert.Single(Regex.Matches(perfBranch, @"_precip\.UpdateWeather\("));

            int normalBranchStart = mainSrc.IndexOf("else\n        {", perfBranchEnd, StringComparison.Ordinal);
            if (normalBranchStart < 0)
            {
                normalBranchStart = mainSrc.IndexOf("else\r\n        {", perfBranchEnd, StringComparison.Ordinal);
            }
            Assert.True(normalBranchStart > perfBranchEnd, "Could not locate normal _Process branch in Main.cs");
            int normalBranchEnd = mainSrc.IndexOf("_fortressBreach.ClearVisuals();", normalBranchStart, StringComparison.Ordinal);
            Assert.True(normalBranchEnd > normalBranchStart, "Could not locate end of normal _Process branch in Main.cs");
            string normalBranch = mainSrc.Substring(normalBranchStart, normalBranchEnd - normalBranchStart);
            Assert.Single(Regex.Matches(normalBranch, @"_precip\.UpdateWeather\("));

            // Verify WorldCityRenderer deleted GltfDocument LOD2 parsing path
            string worldCitySrc = File.ReadAllText(Path.Combine(repoRoot, "client", "WorldCityRenderer.cs"));
            Assert.DoesNotContain("LoadMergedLod2Glb", worldCitySrc, StringComparison.Ordinal);
            Assert.DoesNotContain("CollectLod2Meshes", worldCitySrc, StringComparison.Ordinal);
            Assert.DoesNotContain("GltfDocument", worldCitySrc, StringComparison.Ordinal);
        }

        [Fact]
        public void DamagedArticulationSnapshot_MatchesSyncBuildAndStagesOffThread()
        {
            using var session = new RustToDust.Ymir.ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var city = state.SionCity!;
            var catalog = city.Catalog;

            CgaBuildingMeta target = default;
            bool found = false;
            foreach (var b in catalog.Buildings)
            {
                if (b.MicroZone == CgaMicroZone.OldTown && b.ZoneCount >= 4 &&
                    MathF.Abs(b.BoundsMin.X) < 300f && MathF.Abs(b.BoundsMin.Z) < 300f)
                {
                    target = b;
                    found = true;
                    break;
                }
            }
            Assert.True(found);

            var hitPt = new Vector3(
                0.5f * (target.BoundsMin.X + target.BoundsMax.X),
                target.GroundY + 2.5f,
                0.5f * (target.BoundsMin.Z + target.BoundsMax.Z));
            city.ApplyBlastDamage(hitPt, 14f, 650f);
            int tileIdx = target.Tz * SionCityCatalog.TileGrid + target.Tx;
            int renderVer = city.TileRenderVersions[tileIdx];
            if (renderVer == 0)
            {
                city.ApplyFractureState(target.BuildingId, 1UL, 1UL);
                renderVer = city.TileRenderVersions[tileIdx];
            }
            Assert.True(renderVer > 0);

            var syncArt = SionTileMeshStaging.BuildArticulationTile(
                catalog, target.Tx, target.Tz, city, terrain: null,
                includeMullions: false, renderVer: renderVer, qualityTier: 1);

            var snapshot = SionTileArticulationSnapshot.Capture(catalog, target.Tx, target.Tz, city);
            var snapArt = SionTileMeshStaging.BuildArticulationTile(
                catalog, snapshot, terrain: null,
                includeMullions: false, renderVer: renderVer, qualityTier: 1);

            Assert.Equal(syncArt.Positions, snapArt.Positions);
            Assert.Equal(syncArt.Normals, snapArt.Normals);
            Assert.Equal(syncArt.Uvs, snapArt.Uvs);
            Assert.Equal(syncArt.ColorsRgba, snapArt.ColorsRgba);
            Assert.Equal(syncArt.Indices, snapArt.Indices);

            var expectedWithTerrain = SionTileMeshStaging.BuildArticulationTile(
                catalog, target.Tx, target.Tz, city, state.Terrain,
                includeMullions: false, renderVer: renderVer, qualityTier: 1);

            using var queue = new SionAsyncTileStageQueue(maxWorkers: 1);
            Assert.True(queue.EnqueueDamagedArticulation(
                catalog, state.Terrain, snapshot, target.Tx, target.Tz, tileIdx,
                distanceSq: 100f, qualityTier: 1, renderVer: renderVer));
            Assert.True(queue.IsDamagedArticulationStagedOrPending(tileIdx, renderVer, qualityTier: 1));
            Assert.False(queue.CanEnqueueDamagedArticulation(tileIdx, renderVer, qualityTier: 1));

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (queue.PendingCount > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.Equal(0, queue.PendingCount);
            Assert.True(queue.TryDequeueCompleted(out var res));
            Assert.Null(res.Error);
            Assert.Equal(SionTileStageKind.DamagedArticulation, res.Kind);
            Assert.Equal(renderVer, res.RenderVer);
            var staged = Assert.IsType<StagedArticulationTile>(res.Payload);
            Assert.Equal(expectedWithTerrain.Positions, staged.Positions);
            Assert.Equal(expectedWithTerrain.Normals, staged.Normals);
            Assert.Equal(expectedWithTerrain.Uvs, staged.Uvs);
            Assert.Equal(expectedWithTerrain.ColorsRgba, staged.ColorsRgba);
            Assert.Equal(expectedWithTerrain.Indices, staged.Indices);
        }

        [Fact]
        public void DamagedArticulationQueue_SkipsInFlightReadySnapshotAndDoesNotCountStaleRejectAgainstMaxUploads()
        {
            using var gate = new ManualResetEventSlim(false);
            using var entered = new ManualResetEventSlim(false);
            using var queue = new SionAsyncTileStageQueue(maxWorkers: 1);

            // 1. While a tile is in-flight or ready, CanEnqueueDamagedArticulation must return false even for a higher RenderVer,
            //    so WorldCityRenderer skips capturing redundant snapshots until the stale result drains.
            Assert.True(queue.EnqueueCustom(0, 0, tileIdx: 10, distanceSq: 1f, () =>
            {
                entered.Set();
                gate.Wait(TimeSpan.FromSeconds(5));
                return 1;
            }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            // Same kind (DamagedArticulation) in-flight/ready gating
            using var session = new RustToDust.Ymir.ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var city = session.State.SionCity!;
            var catalog = city.Catalog;
            var snap1 = SionTileArticulationSnapshot.Capture(catalog, 7, 7, city);
            int artTileIdx = 7 * SionCityCatalog.TileGrid + 7;

            // Release custom job first so our single worker is ready to hold a DamagedArticulation item in _readyKeys
            gate.Set();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (queue.PendingCount > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.True(queue.TryDequeueCompleted(out _));

            Assert.True(queue.EnqueueDamagedArticulation(
                catalog, session.State.Terrain, snap1, 7, 7, artTileIdx, distanceSq: 4f, qualityTier: 1, renderVer: 1));
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (queue.PendingCount > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.Equal(0, queue.PendingCount);
            Assert.False(queue.CanEnqueueDamagedArticulation(artTileIdx, renderVer: 2, qualityTier: 1));

            // 2. DrainBudgetedClosest with maxUploads = 1: reject stale renderVer == 1 without consuming the 1 upload slot,
            //    and commit the valid item on the same DrainBudgetedClosest call.
            Assert.True(queue.EnqueueCustom(1, 0, tileIdx: 1, distanceSq: 100f, () => 42, qualityTier: 0, renderVer: 0));
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (queue.PendingCount > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }

            var committedIds = new List<int>();
            int uploads = queue.DrainBudgetedClosest(
                maxUploads: 1,
                maxBudgetMs: 100.0,
                res => res.DistanceSq,
                res =>
                {
                    if (res.Kind == SionTileStageKind.DamagedArticulation && res.RenderVer == 1)
                    {
                        return false;
                    }
                    committedIds.Add(res.TileIdx);
                    return true;
                },
                out _,
                out _);

            Assert.Equal(1, uploads);
            Assert.Equal(new[] { 1 }, committedIds);
            Assert.True(queue.CanEnqueueDamagedArticulation(artTileIdx, renderVer: 2, qualityTier: 1));
        }

        private static string LocateRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "RustToDust.slnx")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate RustToDust.slnx ancestor directory.");
        }

        private static byte[] BuildSyntheticBinBuffer(
            out int posBvLen,
            out int nrmOff,
            out int nrmBvLen,
            out int idxOff,
            out int idxBvLen)
        {
            // 3 vertices at stride 16 (48 bytes): CCW triangle in XZ facing +Y: (0,0,0), (2,0,0), (0,0,-2)
            // wait: (p1-p0)=(2,0,0), (p2-p0)=(0,0,-2), cross = (0, 4, 0) = +Y (CCW!)
            posBvLen = 3 * 16;
            nrmOff = posBvLen;
            nrmBvLen = 3 * 12;
            idxOff = nrmOff + nrmBvLen;
            idxBvLen = 3 * 4;

            var bin = new byte[idxOff + idxBvLen];
            Vector3[] positions = { new(0f, 0f, 0f), new(2f, 0f, 0f), new(0f, 0f, -2f) };
            for (int i = 0; i < 3; i++)
            {
                int o = i * 16;
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(o, 4), positions[i].X);
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(o + 4, 4), positions[i].Y);
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(o + 8, 4), positions[i].Z);
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(o + 12, 4), 999f); // stride padding ignored
            }
            for (int i = 0; i < 3; i++)
            {
                int o = nrmOff + i * 12;
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(o, 4), 0f);
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(o + 4, 4), 1f);
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(o + 8, 4), 0f);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(idxOff, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(idxOff + 4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(idxOff + 8, 4), 2u);
            return bin;
        }

        private static byte[] PackGlb(string json, byte[] bin)
        {
            byte[] jsonRaw = Encoding.UTF8.GetBytes(json);
            int jsonPad = (4 - (jsonRaw.Length % 4)) % 4;
            int jsonLen = jsonRaw.Length + jsonPad;
            int binPad = (4 - (bin.Length % 4)) % 4;
            int binLen = bin.Length + binPad;
            int totalLen = 12 + 8 + jsonLen + 8 + binLen;

            var glb = new byte[totalLen];
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), 0x46546C67u);
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2u);
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLen);

            int cur = 12;
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(cur, 4), (uint)jsonLen);
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(cur + 4, 4), 0x4E4F534Au);
            cur += 8;
            Buffer.BlockCopy(jsonRaw, 0, glb, cur, jsonRaw.Length);
            for (int i = 0; i < jsonPad; i++) glb[cur + jsonRaw.Length + i] = 0x20;
            cur += jsonLen;

            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(cur, 4), (uint)binLen);
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(cur + 4, 4), 0x004E4942u);
            cur += 8;
            Buffer.BlockCopy(bin, 0, glb, cur, bin.Length);
            return glb;
        }
    }
}
