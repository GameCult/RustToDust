using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Numerics;
using System.Text.Json;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Ymir.Box3D;

namespace RustToDust.Tests
{
    public sealed class SionTreeTests
    {
        [Fact]
        public void SionTreeCatalog_LoadsWithoutBeechExcludesBuildingsAndMatchesArbresRemarquables()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.Trees;

            Assert.InRange(catalog.Count, 500, SionTreeCatalog.MaxTrees);
            Assert.False(string.IsNullOrWhiteSpace(catalog.AssetHash));
            Assert.Contains($":trees:{catalog.AssetHash}", sion.AssetFingerprint, StringComparison.Ordinal);

            // Check binary disk budget + tree assets directory <= 36.0 MiB (parity with FoliageCalibrationVerify)
            string treesBin = Path.Combine(sion.DirectoryPath, "trees_sion.bin");
            string treesDir = Path.Combine(sion.DirectoryPath, "trees");
            long totalBytes = new FileInfo(treesBin).Length;
            foreach (var f in Directory.EnumerateFiles(treesDir, "*", SearchOption.AllDirectories))
            {
                totalBytes += new FileInfo(f).Length;
            }
            Assert.True(totalBytes <= 37_748_736L, $"Expected Sion tree assets + bin <= 36.0 MiB, got {totalBytes:N0} B");

            long totalSionBytes = 0;
            foreach (var f in Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories))
            {
                totalSionBytes += new FileInfo(f).Length;
            }
            Assert.True(totalSionBytes <= 300L * 1024L * 1024L,
                $"Expected assets/maps/sion total <= 300 MiB, got {totalSionBytes:N0} B");

            string catJson = File.ReadAllText(Path.Combine(treesDir, "trees_catalog.json"));
            using var catDoc = JsonDocument.Parse(catJson);
            var copseSlugs = new HashSet<string>(StringComparer.Ordinal);
            int archCount = 0;
            foreach (var arch in catDoc.RootElement.GetProperty("archetypes").EnumerateArray())
            {
                archCount++;
                string glbRel = arch.GetProperty("glb").GetString() ?? "";
                string impAlbRel = arch.GetProperty("impostorAlbedo").GetString() ?? "";
                string impNrmRel = arch.GetProperty("impostorNormal").GetString() ?? "";
                string glbPath = Path.Combine(treesDir, glbRel);
                string impAlbPath = Path.Combine(treesDir, impAlbRel);
                string impNrmPath = Path.Combine(treesDir, impNrmRel);
                Assert.True(File.Exists(glbPath) && new FileInfo(glbPath).Length > 1024, $"Missing/empty archetype GLB: {glbRel}");
                Assert.True(File.Exists(impAlbPath) && new FileInfo(impAlbPath).Length > 1024, $"Missing/empty impostor albedo: {impAlbRel}");
                Assert.True(File.Exists(impNrmPath) && new FileInfo(impNrmPath).Length > 1024, $"Missing/empty impostor normal: {impNrmRel}");
                if (arch.GetProperty("variant").GetInt32() == 2)
                {
                    copseSlugs.Add(arch.GetProperty("slug").GetString() ?? "");
                    Assert.InRange(arch.GetProperty("canonicalHeightM").GetSingle(), 10.0f, 16.5f);
                }
            }
            Assert.Equal(21, archCount);
            Assert.Contains("pinus_copse_v2", copseSlugs);
            Assert.Contains("picea_copse_v2", copseSlugs);
            Assert.Contains("quercus_copse_v2", copseSlugs);
            Assert.Contains("populus_copse_v2", copseSlugs);

            int copseVariantCount = 0;

            bool hasSequoia = false;
            bool hasCedrus = false;
            bool hasMonumentalPlane = false;

            // Planta d'en Haut Giant Sequoia: LV95 (2593636.1374, 1120075.402) -> (-513.8626, -25.402)
            float seqWx = 2593636.1374f - 2594150.0f;
            float seqWz = 1120050.0f - 1120075.402f;

            // Pratifori / Cimetiere Lebanon Cedar: LV95 (2593522.9419, 1119968.4164) -> (-627.0581, 81.5836)
            float cedWx = 2593522.9419f - 2594150.0f;
            float cedWz = 1120050.0f - 1119968.4164f;

            // Planta d'en Haut Monumental Avenue (Aesculus/PlatanusMonumental archetype #9): LV95 (2593619.7614, 1120373.0299)
            float plaWx = 2593619.7614f - 2594150.0f;
            float plaWz = 1120050.0f - 1120373.0299f;

            for (int i = 0; i < catalog.Count; i++)
            {
                var t = catalog.Trees[i];
                Assert.True((byte)t.Species <= (byte)SionTreeSpecies.PlatanusMonumental);
                string spName = t.Species.ToString();
                Assert.DoesNotContain("Fagus", spName, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Beech", spName, StringComparison.OrdinalIgnoreCase);

                Assert.False(sion.IsInsideAnyBuildingXz(t.X, t.Z, 0f),
                    $"Tree {t.TreeId} ({t.Species}) placed inside building at ({t.X:F2}, {t.Z:F2})");

                Assert.InRange(t.HeightM, 4.0f, 38.0f);
                Assert.InRange(t.TrunkRadiusM, 0.10f, 1.20f);
                Assert.InRange(t.Variant, (byte)0, (byte)2);
                if (t.Variant == 2)
                {
                    copseVariantCount++;
                    Assert.True(t.Species is SionTreeSpecies.PinusSylvestris or SionTreeSpecies.QuercusPubescens
                        or SionTreeSpecies.PopulusNigra or SionTreeSpecies.PiceaAbies,
                        $"Unexpected Variant=2 species {t.Species} on tree {t.TreeId}");
                    Assert.True(t.HeightM >= 8.5f, $"Expected Variant=2 copse HeightM >= 8.5m, got {t.HeightM:F2}m on tree {t.TreeId}");
                }

                if (t.Species == SionTreeSpecies.Sequoiadendron &&
                    MathF.Sqrt((t.X - seqWx) * (t.X - seqWx) + (t.Z - seqWz) * (t.Z - seqWz)) < 0.25f)
                {
                    hasSequoia = true;
                }
                if (t.Species == SionTreeSpecies.Cedrus &&
                    MathF.Sqrt((t.X - cedWx) * (t.X - cedWx) + (t.Z - cedWz) * (t.Z - cedWz)) < 0.25f)
                {
                    hasCedrus = true;
                }
                if (t.Species == SionTreeSpecies.PlatanusMonumental &&
                    MathF.Sqrt((t.X - plaWx) * (t.X - plaWx) + (t.Z - plaWz) * (t.Z - plaWz)) < 0.25f)
                {
                    hasMonumentalPlane = true;
                }
            }

            Assert.True(copseVariantCount >= 1000, $"Expected >= 1000 Variant=2 MW5 copse slots, got {copseVariantCount}");

            Assert.True(hasSequoia, "Expected Planta d'en Haut Sequoiadendron at exact Sion coordinates");
            Assert.True(hasCedrus, "Expected Lebanon Cedrus at exact Sion coordinates");
            Assert.True(hasMonumentalPlane, "Expected En Ville PlatanusMonumental at exact Sion coordinates");
        }

        [Fact]
        public void SionTreeDestruction_OrdnanceSnapsAndChars_UpdatesBox3DColliderPersistsAndHeals()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut13d-tree-scar-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string scarPath = Path.Combine(tempDir, "sion_tree_scars.cultcache");

            try
            {
                ushort targetId = 0;
                SionTreePlacement targetTree = default;
                bool foundTarget = false;

                using (var host = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var trees = host.Session.State.SionTrees!;
                    var catalog = trees.Catalog;

                    // Pick an isolated solid tree (TrunkRadiusM >= 0.28m) with no nearby buildings/neighbors on the ray
                    for (int i = 0; i < catalog.Count; i++)
                    {
                        var t = catalog.Trees[i];
                        if (t.TrunkRadiusM < 0.28f || t.IsMonumental) continue;
                        if (host.Session.State.SionMap!.IsInsideAnyBuildingXz(t.X, t.Z, 12f)) continue;
                        targetTree = t;
                        targetId = t.TreeId;
                        foundTarget = true;
                        break;
                    }
                    Assert.True(foundTarget, "Expected a solid non-monumental tree outside buildings");

                    host.Session.TileSync.EnsureTreeTileResident(host.Session.World, trees, targetTree.Tx, targetTree.Tz);
                    ulong expectedStableId = Box3DPhysicsTileSync.TreeTileStableIdBase + (ulong)targetTree.TileIndex;

                    // Horizontal ray through the trunk must hit the Box3D tree tile mesh
                    var rayOrigin = new Vector3(targetTree.X - 4.0f, targetTree.Y + 1.4f, targetTree.Z);
                    var raySpan = new Vector3(8.0f, 0f, 0f);
                    var preHit = host.Session.CastWorldRayClosest(rayOrigin, raySpan);
                    Assert.True(preHit.Hit, "Expected horizontal ray to strike solid tree trunk collider");
                    Assert.Equal(expectedStableId, preHit.StableId);

                    // Artillery blast at trunk base snaps target tree; verify outer char radius on a second tree
                    var hitEvents = new List<TreeStateEvent>();
                    int changed = trees.ApplyBlast(new Vector3(targetTree.X, targetTree.Y + 0.5f, targetTree.Z), splashRadius: 10f, blastDamage: 240f, hitEvents);
                    Assert.True(changed >= 1);
                    Assert.Equal(SionTreeState.Snapped, trees.GetState(targetId));
                    foreach (var ev in hitEvents)
                    {
                        host.Session.State.ScarLedger.RecordTreeState(ev.TreeId, ev.State);
                    }

                    // Flush dirty tree tiles -> Box3D collider for snapped trunk must be gone
                    host.Session.TileSync.FlushDirtyTreeTiles(host.Session.World, trees, maxTilesPerTick: 4);
                    var postHit = host.Session.CastWorldRayClosest(rayOrigin, raySpan);
                    Assert.False(postHit.Hit && postHit.StableId == expectedStableId &&
                        MathF.Abs(postHit.Point.X - targetTree.X) <= targetTree.TrunkRadiusM * 1.5f,
                        "Expected snapped tree trunk collider to be removed from Box3D tile mesh");

                    // Also test outer thermal char state on a distant intact tree
                    ushort charId = 0;
                    for (int i = 0; i < catalog.Count; i++)
                    {
                        var t = catalog.Trees[i];
                        if (t.TreeId == targetId || trees.GetState(t.TreeId) != SionTreeState.Intact) continue;
                        if (t.TrunkRadiusM < 0.30f) continue;
                        var evs = new List<TreeStateEvent>();
                        // Blast 8.5m away (outside snapCore, inside charRadius = 1.35 * 9.0) with moderate heat/blast
                        trees.ApplyBlast(new Vector3(t.X + 8.5f, t.Y + 1.0f, t.Z), splashRadius: 9.0f, blastDamage: 60f, evs);
                        if (trees.GetState(t.TreeId) == SionTreeState.Charred)
                        {
                            charId = t.TreeId;
                            host.Session.State.ScarLedger.RecordTreeState(charId, (byte)SionTreeState.Charred);
                            break;
                        }
                    }
                    Assert.NotEqual(0, charId);

                    // ResetMatch must preserve both Snapped and Charred tree scars
                    host.ResetMatch(43, ArenaMapKind.Sion);
                    Assert.Equal(SionTreeState.Snapped, host.Session.State.SionTrees!.GetState(targetId));
                    Assert.Equal(SionTreeState.Charred, host.Session.State.SionTrees!.GetState(charId));

                    // RepairArenaScars restores all trees to Intact and restores Box3D trunk collider
                    host.RepairArenaScars();
                    Assert.Equal(SionTreeState.Intact, host.Session.State.SionTrees!.GetState(targetId));
                    Assert.Equal(SionTreeState.Intact, host.Session.State.SionTrees!.GetState(charId));

                    host.Session.TileSync.EnsureTreeTileResident(host.Session.World, host.Session.State.SionTrees, targetTree.Tx, targetTree.Tz);
                    var healedHit = host.Session.CastWorldRayClosest(rayOrigin, raySpan);
                    Assert.True(healedHit.Hit && healedHit.StableId == expectedStableId,
                        "Expected repaired tree trunk collider to be restored in Box3D");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void SionTreeDestruction_SlowBrushHoldsAndDeflectsWhileChargingBastionSnapsAndClearsCollider()
        {
            var sion = SionMapLoader.Load();
            SionTreePlacement mature035 = default;
            bool found035 = false;
            foreach (var t in sion.Trees.Trees)
            {
                if (!t.IsMonumental && t.TrunkRadiusM >= 0.34f && t.TrunkRadiusM <= 0.36f)
                {
                    mature035 = t;
                    found035 = true;
                    break;
                }
            }
            Assert.True(found035, "Expected a mature ~0.35m non-monumental tree in Sion catalog");

            // 1. Slow brush (Bastion at 2.0-3.5 m/s against r = 0.35m mature tree) MUST hold across repeated ticks
            // with 0 cracks, 0 snaps, 0 events, and 0 accumulated _treeDamage
            var brushTrees = new SionTreeDestructionState(sion.Trees);
            var brushEvents = new List<TreeStateEvent>();
            float[] slowSpeeds = { 2.0f, 2.5f, 3.0f, 3.0f, 3.5f };
            for (int tick = 0; tick < slowSpeeds.Length; tick++)
            {
                var slowRes = brushTrees.ApplyWalkerTrample(
                    mature035.X - 2.0f, mature035.Z,
                    walkerRadius: 2.4f, massKg: Catalog.Bastion.MassKg,
                    velX: slowSpeeds[tick], velZ: 0f, dt: 1f / 60f,
                    outEvents: brushEvents, simTimeSeconds: 1.0 + tick * 0.5);
                Assert.Equal(0, slowRes.SnappedCount);
                Assert.Equal(0, slowRes.CrackedCount);
                Assert.Equal(1.0f, slowRes.SpeedRetention);
                Assert.Equal(SionTreeState.Intact, brushTrees.GetState(mature035.TreeId));
                Assert.Equal(0f, brushTrees.GetTreeDamage(mature035.TreeId));
            }
            Assert.Empty(brushEvents);

            // 2. Charging Bastion (>= 3,500 kg at 9 m/s) against r = 0.35m & r = 0.50m trees snaps in 1 charge
            // with speed retention in [0.75, 0.90] and clears Snapped tree from BuildTileTrunkCollisionMesh
            var synthTrees = new SionTreeCatalog(new[]
            {
                new SionTreePlacement(0, 8, 8, 10f, 0f, 10f, 0f, 15f, 0.35f, SionTreeSpecies.QuercusPubescens, 0),
                new SionTreePlacement(1, 8, 8, 60f, 0f, 10f, 0f, 18f, 0.50f, SionTreeSpecies.QuercusPubescens, 0),
            });
            var chargeState = new SionTreeDestructionState(synthTrees);
            var verts = new List<Vector3>();
            var indices = new List<int>();
            Assert.True(chargeState.BuildTileTrunkCollisionMesh(8, 8, verts, indices));
            int preTris = indices.Count;

            var ev035 = new List<TreeStateEvent>();
            var res035 = chargeState.ApplyWalkerTrample(
                worldX: 8.5f, worldZ: 10f, walkerRadius: 2.4f, massKg: 3_500f,
                velX: 9.0f, velZ: 0f, dt: 1f / 60f, outEvents: ev035);
            Assert.Equal(1, res035.SnappedCount);
            Assert.InRange(res035.SpeedRetention, 0.75f, 0.90f);
            Assert.Equal(SionTreeState.Snapped, chargeState.GetState(0));
            Assert.Single(ev035);
            Assert.False(ev035[0].IsCrackOnly);
            Assert.True(ev035[0].ImpactX < 10f, "Expected away-from-mech impact origin on -X side for +X charge");

            var ev050 = new List<TreeStateEvent>();
            var res050 = chargeState.ApplyWalkerTrample(
                worldX: 58.5f, worldZ: 10f, walkerRadius: 2.4f, massKg: 3_500f,
                velX: 9.0f, velZ: 0f, dt: 1f / 60f, outEvents: ev050);
            Assert.Equal(1, res050.SnappedCount);
            Assert.InRange(res050.SpeedRetention, 0.75f, 0.90f);
            Assert.Equal(SionTreeState.Snapped, chargeState.GetState(1));

            // Both trunks snapped -> BuildTileTrunkCollisionMesh clears them completely
            Assert.False(chargeState.BuildTileTrunkCollisionMesh(8, 8, verts, indices));
            Assert.Empty(indices);
            Assert.True(preTris > 0);
        }

        [Fact]
        public void SionTreeDestruction_ArenaSessionPreCollisionSweep_ChargingBastionPlowsCleanlyThroughMatureTree()
        {
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var trees = session.State.SionTrees!;

            // Find an isolated mature tree (r = 0.32..0.42m) on gentle terrain clear of buildings and other solid trees
            SionTreePlacement target = default;
            bool found = false;
            foreach (var t in sion.Trees.Trees)
            {
                if (t.IsMonumental || t.Variant == 2 || t.TrunkRadiusM < 0.32f || t.TrunkRadiusM > 0.42f) continue;
                if (MathF.Abs(t.X) > 1300f || MathF.Abs(t.Z) > 1300f) continue;
                if (sion.IsInsideAnyBuildingXz(t.X, t.Z, 16f)) continue;
                bool runwayFlatAndClear = true;
                for (float dz = 0f; dz <= 24f; dz += 6f)
                {
                    var (_, nyCheck, _) = session.State.Terrain.SampleNormal(t.X, t.Z - dz);
                    if (nyCheck < 0.96f || sion.IsInsideAnyBuildingXz(t.X, t.Z - dz, 10f))
                    {
                        runwayFlatAndClear = false;
                        break;
                    }
                }
                if (!runwayFlatAndClear) continue;

                // Ensure no other solid tree (including Variant=2 copse stems) blocks the 24m runway along -Z -> +Z
                bool pathClear = true;
                foreach (var other in sion.Trees.Trees)
                {
                    if (other.TreeId == t.TreeId || other.TrunkRadiusM < SionTreeDestructionState.MinColliderTrunkRadiusM) continue;
                    if (MathF.Abs(other.X - t.X) < 8.5f && other.Z >= t.Z - 28f && other.Z <= t.Z + 8f)
                    {
                        pathClear = false;
                        break;
                    }
                }
                if (!pathClear) continue;
                target = t;
                found = true;
                break;
            }
            Assert.True(found, "Expected an isolated mature tree with clear flat runway");

            session.SetContenderPose(0, target.X, target.Z - 24f, 0f);
            session.State.SpawnChassisDrop(target.X, target.Z - 24f, Catalog.Bastion);
            Assert.True(session.TrySwapNearbyChassis(0), "Expected swap to Bastion");
            session.SetContenderPose(0, target.X, target.Z - 24f, 0f);
            session.TileSync.EnsureTreeTileResident(session.World, trees, target.Tx, target.Tz);

            var player = session.State.Contenders[0];
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 1f, Steer: 0f,
                AimWorldX: target.X, AimWorldZ: target.Z + 40f,
                Fire: false, InteractPickup: false, Brake: false));

            float speedAtSnap = 0f;
            float speedAfterSnap = 0f;
            for (int step = 0; step < 300; step++)
            {
                bool wasSnapped = trees.GetState(target.TreeId) == SionTreeState.Snapped;
                float prevSpeed = player.Speed;
                session.Step();
                if (!wasSnapped && trees.GetState(target.TreeId) == SionTreeState.Snapped)
                {
                    speedAtSnap = prevSpeed;
                    speedAfterSnap = player.Speed;
                }
                if (player.Z > target.Z + 3.5f && trees.GetState(target.TreeId) == SionTreeState.Snapped)
                {
                    break;
                }
            }

            Assert.Equal(SionTreeState.Snapped, trees.GetState(target.TreeId));
            Assert.True(speedAtSnap >= 6.0f, $"Expected Bastion charging speed >= 6.0 m/s at snap, got {speedAtSnap:F2}");
            Assert.True(speedAfterSnap >= speedAtSnap * 0.70f,
                $"Expected Bastion to retain momentum through snap without dead-stopping (before={speedAtSnap:F2}, after={speedAfterSnap:F2})");
            Assert.True(player.Z > target.Z + 1.0f,
                $"Expected Bastion to plow cleanly past snapped tree Z={target.Z:F1}, ended at Z={player.Z:F1}");
        }

        [Fact]
        public void SionTreeDestruction_LightScoutSnapsSaplingsAndCracksThickOakToFinishWithSecondRamOrFire()
        {
            var synth = new SionTreeCatalog(new[]
            {
                new SionTreePlacement(0, 8, 8, 10f, 0f, 10f, 0f, 9f, 0.24f, SionTreeSpecies.BetulaPendula, 0),
                new SionTreePlacement(1, 8, 8, 40f, 0f, 10f, 0f, 16f, 0.45f, SionTreeSpecies.QuercusPubescens, 0),
                new SionTreePlacement(2, 8, 8, 70f, 0f, 10f, 0f, 16f, 0.45f, SionTreeSpecies.QuercusPubescens, 0),
            });
            var trees = new SionTreeDestructionState(synth);

            // Light scout (1,400 kg at 12 m/s): snaps slender r = 0.24m sapling cleanly
            var sapRes = trees.ApplyWalkerTrample(8.5f, 10f, walkerRadius: 1.5f, massKg: 1_400f, velX: 12f, velZ: 0f);
            Assert.Equal(1, sapRes.SnappedCount);
            Assert.InRange(sapRes.SpeedRetention, 0.75f, 0.90f);
            Assert.Equal(SionTreeState.Snapped, trees.GetState(0));

            // Light scout (1,400 kg at 12 m/s) against thick r = 0.45m oak: does NOT one-shot, DOES crack _treeDamage
            var oakEvents = new List<TreeStateEvent>();
            var oakRes1 = trees.ApplyWalkerTrample(
                38.5f, 10f, walkerRadius: 1.5f, massKg: 1_400f, velX: 12f, velZ: 0f,
                outEvents: oakEvents, simTimeSeconds: 1.0);
            Assert.Equal(0, oakRes1.SnappedCount);
            Assert.Equal(1, oakRes1.CrackedCount);
            Assert.Equal(1.0f, oakRes1.SpeedRetention);
            Assert.Equal(SionTreeState.Intact, trees.GetState(1));
            Assert.True(trees.GetTreeDamage(1) > 0f, "Expected meaningful momentum to accumulate into _treeDamage");
            Assert.Single(oakEvents);
            Assert.True(oakEvents[0].IsCrackOnly);

            // Next frame (16.7ms later) during the same continuous pass MUST NOT double-tap or snap the oak
            var oakResNextFrame = trees.ApplyWalkerTrample(
                38.5f, 10f, walkerRadius: 1.5f, massKg: 1_400f, velX: 12f, velZ: 0f,
                simTimeSeconds: 1.0 + 1.0 / 60.0);
            Assert.Equal(0, oakResNextFrame.SnappedCount);
            Assert.Equal(0, oakResNextFrame.CrackedCount);
            Assert.Equal(SionTreeState.Intact, trees.GetState(1));

            // Second deliberate ram after cooldown finishes snapping the cracked oak
            var oakRes2 = trees.ApplyWalkerTrample(
                38.5f, 10f, walkerRadius: 1.5f, massKg: 1_400f, velX: 12f, velZ: 0f,
                simTimeSeconds: 2.0);
            Assert.Equal(1, oakRes2.SnappedCount);
            Assert.Equal(SionTreeState.Snapped, trees.GetState(1));

            // Also verify stray shell / blast finishes a ram-cracked oak
            var crackRes = trees.ApplyWalkerTrample(
                68.5f, 10f, walkerRadius: 1.5f, massKg: 1_400f, velX: 12f, velZ: 0f,
                simTimeSeconds: 1.0);
            Assert.Equal(0, crackRes.SnappedCount);
            Assert.Equal(1, crackRes.CrackedCount);
            Assert.True(trees.GetTreeDamage(2) > 0f);

            // Single moderate shell (45 damage < 116 snap threshold on its own) finishes the already-cracked oak!
            trees.ApplyBlast(new Vector3(70f, 1.0f, 10f), splashRadius: 2.5f, blastDamage: 45f);
            Assert.Equal(SionTreeState.Snapped, trees.GetState(2));
        }

        [Fact]
        public void SionTreeDestruction_MonumentalAndHugeTrunksResistChargingBastion()
        {
            var sion = SionMapLoader.Load();
            var catalogTrees = new List<SionTreePlacement>();
            SionTreePlacement? realSequoia = null;
            foreach (var t in sion.Trees.Trees)
            {
                if (t.IsMonumental)
                {
                    realSequoia = t;
                    break;
                }
            }
            Assert.NotNull(realSequoia);

            // Test real Sion monumental tree + synthetic r = 0.75m heritage oak
            var synth = new SionTreeCatalog(new[]
            {
                realSequoia!.Value with { TreeId = 0, Tx = 8, Tz = 8, X = 10f, Y = 0f, Z = 10f },
                new SionTreePlacement(1, 8, 8, 40f, 0f, 10f, 0f, 24f, 0.75f, SionTreeSpecies.QuercusPubescens, 0),
            });
            var trees = new SionTreeDestructionState(synth);
            var evs = new List<TreeStateEvent>();

            var resSeq = trees.ApplyWalkerTrample(8.5f, 10f, walkerRadius: 2.6f, massKg: Catalog.Bastion.MassKg, velX: 18f, velZ: 0f, outEvents: evs);
            var resHuge = trees.ApplyWalkerTrample(38.5f, 10f, walkerRadius: 2.6f, massKg: Catalog.Bastion.MassKg, velX: 18f, velZ: 0f, outEvents: evs);

            Assert.Equal(0, resSeq.SnappedCount);
            Assert.Equal(0, resSeq.CrackedCount);
            Assert.Equal(1.0f, resSeq.SpeedRetention);
            Assert.Equal(0, resHuge.SnappedCount);
            Assert.Equal(0, resHuge.CrackedCount);
            Assert.Equal(1.0f, resHuge.SpeedRetention);
            Assert.Empty(evs);
            Assert.Equal(SionTreeState.Intact, trees.GetState(0));
            Assert.Equal(SionTreeState.Intact, trees.GetState(1));

            // Heavy ordnance still destroys them
            trees.ApplyBlast(new Vector3(10f, 1.0f, 10f), splashRadius: 8f, blastDamage: 400f);
            trees.ApplyBlast(new Vector3(40f, 1.0f, 10f), splashRadius: 8f, blastDamage: 400f);
            Assert.Equal(SionTreeState.Snapped, trees.GetState(0));
            Assert.Equal(SionTreeState.Snapped, trees.GetState(1));
        }

        [Fact]
        public void SionTreeDestruction_FlushDirtyTreeTiles_RestoresColliderImmediatelyAfterAllTileTreesSnappedAndRepaired()
        {
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var trees = session.State.SionTrees!;

            // Find an active-near tile or any tile containing solid (>= 0.20m) trees clear of buildings
            SionTreePlacement targetTree = default;
            bool found = false;
            for (int i = 0; i < sion.Trees.Count; i++)
            {
                var t = sion.Trees.Trees[i];
                if (t.TrunkRadiusM >= SionTreeDestructionState.MinColliderTrunkRadiusM &&
                    !sion.IsInsideAnyBuildingXz(t.X, t.Z, 4.5f))
                {
                    targetTree = t;
                    found = true;
                    break;
                }
            }
            Assert.True(found);

            // Place contender 0 in the target tile so SyncNeededTreeTiles keeps it needed across Step(),
            // and do NOT manually call EnsureTreeTileResident after repair.
            session.SetContenderPose(0, targetTree.X + 8.0f, targetTree.Z + 8.0f, 0f);
            session.TileSync.EnsureTreeTileResident(session.World, trees, targetTree.Tx, targetTree.Tz);
            ulong expectedStableId = Box3DPhysicsTileSync.TreeTileStableIdBase + (ulong)targetTree.TileIndex;
            var rayOrigin = new Vector3(targetTree.X - 4.0f, targetTree.Y + 1.4f, targetTree.Z);
            var raySpan = new Vector3(8.0f, 0f, 0f);
            Assert.Equal(expectedStableId, session.CastWorldRayClosest(rayOrigin, raySpan).StableId);

            // Snap EVERY solid tree in that tile -> removes the Box3D body completely (ResidentTreeTileCount drops)
            foreach (int idx in sion.Trees.GetTileTreeIndices(targetTree.Tx, targetTree.Tz))
            {
                var tileTree = sion.Trees.Trees[idx];
                if (tileTree.TrunkRadiusM >= SionTreeDestructionState.MinColliderTrunkRadiusM)
                {
                    trees.ApplyBlast(new Vector3(tileTree.X, tileTree.Y + 0.5f, tileTree.Z), splashRadius: 4f, blastDamage: 300f);
                }
            }
            session.TileSync.FlushDirtyTreeTiles(session.World, trees, maxTilesPerTick: 8);
            var afterSnapHit = session.CastWorldRayClosest(rayOrigin, raySpan);
            Assert.False(afterSnapHit.Hit && afterSnapHit.StableId == expectedStableId,
                "Expected Box3D tree tile body to be removed when all collider trees in tile are snapped");

            // RepairArenaScars() + Step() (NO manual EnsureTreeTileResident!) must immediately restore Box3D collider
            session.RepairArenaScars();
            var immediateHit = session.CastWorldRayClosest(rayOrigin, raySpan);
            Assert.True(immediateHit.Hit && immediateHit.StableId == expectedStableId,
                $"Expected RepairArenaScars FlushDirtyTreeTiles to restore tree collider {expectedStableId}, got Hit={immediateHit.Hit} StableId={immediateHit.StableId}");
            session.Step();
            var stepHit = session.CastWorldRayClosest(rayOrigin, raySpan);
            Assert.True(stepHit.Hit && stepHit.StableId == expectedStableId,
                $"Expected tick-0 Step() to keep restored tree collider {expectedStableId}, got Hit={stepHit.Hit} StableId={stepHit.StableId}");
        }

        [Fact]
        public void SionTreeDestruction_CumulativeBlastDamage_TwoColdStartRecoillessHitsSnapMediumTrunk()
        {
            var sion = SionMapLoader.Load();
            var trees = new SionTreeDestructionState(sion.Trees);

            SionTreePlacement med = default;
            bool found = false;
            foreach (var t in sion.Trees.Trees)
            {
                if (t.TrunkRadiusM >= 0.32f && t.TrunkRadiusM <= 0.39f)
                {
                    med = t;
                    found = true;
                    break;
                }
            }
            Assert.True(found, "Expected a medium ~0.35m trunk tree in Sion catalog");

            // Cold-start Recoilless shell: WeaponDamage=85 * ~0.65 cold thermal scale = ~55.25 damage (< 65f one-shot core threshold)
            float coldRecoillessDmg = Catalog.Recoilless.WeaponDamage * 0.65f;
            var hitPoint = new Vector3(med.X + med.TrunkRadiusM, med.Y + 1.0f, med.Z);

            // Hit #1: chars the tree without snapping it immediately
            trees.ApplyBlast(hitPoint, splashRadius: 2.5f, blastDamage: coldRecoillessDmg);
            Assert.Equal(SionTreeState.Charred, trees.GetState(med.TreeId));

            // Hit #2: cumulative damage reaches snapThreshold (~98..105) -> cleanly snaps the trunk
            trees.ApplyBlast(hitPoint, splashRadius: 2.5f, blastDamage: coldRecoillessDmg);
            Assert.Equal(SionTreeState.Snapped, trees.GetState(med.TreeId));

            // Repair clears accumulated damage so another single cold-start hit only chars again
            trees.RepairAll();
            Assert.Equal(SionTreeState.Intact, trees.GetState(med.TreeId));
            trees.ApplyBlast(hitPoint, splashRadius: 2.5f, blastDamage: coldRecoillessDmg);
            Assert.Equal(SionTreeState.Charred, trees.GetState(med.TreeId));
        }

        [Fact]
        public void SionTreeDestruction_SmallArmsCannotFellOrCharMediumOakOrMonumentalSequoia()
        {
            var sion = SionMapLoader.Load();
            var trees = new SionTreeDestructionState(sion.Trees);

            SionTreePlacement oak = default;
            SionTreePlacement sequoia = default;
            bool foundOak = false, foundSequoia = false;
            foreach (var t in sion.Trees.Trees)
            {
                if (!foundOak && t.Species == SionTreeSpecies.QuercusPubescens && t.TrunkRadiusM >= 0.32f)
                {
                    oak = t;
                    foundOak = true;
                }
                if (!foundSequoia && t.Species == SionTreeSpecies.Sequoiadendron)
                {
                    sequoia = t;
                    foundSequoia = true;
                }
                if (foundOak && foundSequoia) break;
            }
            Assert.True(foundOak && foundSequoia);

            float mgDmg = Catalog.Mg762.WeaponDamage; // 12f (< 25f)
            var oakHit = new Vector3(oak.X + oak.TrunkRadiusM, oak.Y + 1.0f, oak.Z);
            var seqHit = new Vector3(sequoia.X + sequoia.TrunkRadiusM, sequoia.Y + 1.0f, sequoia.Z);

            for (int i = 0; i < 30; i++)
            {
                trees.ApplyBlast(oakHit, splashRadius: 2.5f, blastDamage: mgDmg);
                trees.ApplyBlast(seqHit, splashRadius: 2.5f, blastDamage: mgDmg);
            }

            Assert.Equal(SionTreeState.Intact, trees.GetState(oak.TreeId));
            Assert.Equal(SionTreeState.Intact, trees.GetState(sequoia.TreeId));
        }

        [Fact]
        public void CultNet_RemoteClientSyncsTreeScarsInPersistentSnapshotBubbleAndRepair()
        {
            using var host = new ServerMatchHost(
                IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                autoRestartSec: 0, persistScars: false);

            var hostTrees = host.Session.State.SionTrees!;
            // Snap a historical tree before client joins
            var histTree = hostTrees.Catalog.Trees[0];
            host.Session.State.ApplyTreeState(histTree.TreeId, SionTreeState.Snapped, recordInLedger: true);

            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "TreeTester");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < 120 && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                System.Threading.Thread.Sleep(5);
            }
            Assert.True(client.IsJoined, "Remote client failed to join Sion ServerMatchHost");
            Assert.Equal(SionTreeState.Snapped, client.ViewState.SionTrees!.GetState(histTree.TreeId));

            // Find a tree near the remote client's local contender (within 576m local geometry bubble)
            var local = client.LocalContender;
            SionTreePlacement liveTree = default;
            bool foundLive = false;
            foreach (var t in hostTrees.Catalog.Trees)
            {
                if (t.TreeId == histTree.TreeId || t.TrunkRadiusM < 0.25f) continue;
                float dx = t.X - local.X;
                float dz = t.Z - local.Z;
                float dist = MathF.Sqrt(dx * dx + dz * dz);
                if (dist <= 500f)
                {
                    liveTree = t;
                    foundLive = true;
                    break;
                }
            }
            Assert.True(foundLive, "Expected a solid tree within 500m of local contender");

            // Snap it via Ordnance sink on host so TreeStateEvent flows through the 576m bubble
            ((IOrdnanceTargetSink)host.Session).ApplyTreeImpact(
                Box3DPhysicsTileSync.TreeTileStableIdBase + (ulong)liveTree.TileIndex,
                new Vector3(liveTree.X, liveTree.Y + 0.5f, liveTree.Z),
                splashRadius: 6.0f,
                damage: 250f);

            for (int i = 0; i < 60 && client.ViewState.SionTrees!.GetState(liveTree.TreeId) != SionTreeState.Snapped; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                System.Threading.Thread.Sleep(5);
            }
            Assert.Equal(SionTreeState.Snapped, client.ViewState.SionTrees!.GetState(liveTree.TreeId));

            // RepairArenaScars propagates to remote client
            host.RepairArenaScars();
            for (int i = 0; i < 60 && client.ViewState.SionTrees!.GetState(liveTree.TreeId) != SionTreeState.Intact; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                System.Threading.Thread.Sleep(5);
            }
            Assert.Equal(SionTreeState.Intact, client.ViewState.SionTrees!.GetState(histTree.TreeId));
            Assert.Equal(SionTreeState.Intact, client.ViewState.SionTrees!.GetState(liveTree.TreeId));
        }

        [Fact]
        public void SionTreeDestruction_RamCooldownDoesNotBlockFullSpeedBastionOnFreshlyCrackedTree()
        {
            var synth = new SionTreeCatalog(new[]
            {
                new SionTreePlacement(0, 8, 8, 20f, 0f, 20f, 0f, 16f, 0.45f, SionTreeSpecies.QuercusPubescens, 0),
            });
            var trees = new SionTreeDestructionState(synth);

            // Light scout cracks the r = 0.45m tree at t = 1.0s (sets 0.45s sub-snap cooldown)
            var crackEvs = new List<TreeStateEvent>();
            var crackRes = trees.ApplyWalkerTrample(
                18.5f, 20f, walkerRadius: 1.5f, massKg: 1_400f,
                velX: 12.0f, velZ: 0f, dt: 1f / 60f,
                outEvents: crackEvs, simTimeSeconds: 1.0);
            Assert.Equal(0, crackRes.SnappedCount);
            Assert.Equal(1, crackRes.CrackedCount);
            Assert.True(trees.GetTreeDamage(0) > 0f);

            // Full-speed charging Bastion hits the freshly cracked tree just 0.05s later (t = 1.05s):
            // cooldown must NOT block a lethal snap!
            var snapEvs = new List<TreeStateEvent>();
            var snapRes = trees.ApplyWalkerTrample(
                18.5f, 20f, walkerRadius: 2.4f, massKg: Catalog.Bastion.MassKg,
                velX: 9.0f, velZ: 0f, dt: 1f / 60f,
                outEvents: snapEvs, simTimeSeconds: 1.05);
            Assert.Equal(1, snapRes.SnappedCount);
            Assert.Equal(SionTreeState.Snapped, trees.GetState(0));
            Assert.Single(snapEvs);
            Assert.False(snapEvs[0].IsCrackOnly);
        }

        [Fact]
        public void CultNet_RemoteClientReceivesCrackOnlyEventWithoutMutatingTreeStateOrLedger()
        {
            using var host = new ServerMatchHost(
                IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                autoRestartSec: 0, persistScars: false);

            var sion = host.Session.State.SionMap!;
            var hostTrees = host.Session.State.SionTrees!;

            // Find an isolated thick tree (r >= 0.37m) with clear flat approach for a Jackal (950 kg) to crack without snapping
            SionTreePlacement target = default;
            bool found = false;
            foreach (var t in sion.Trees.Trees)
            {
                if (t.IsMonumental || t.TrunkRadiusM < 0.37f) continue;
                if (sion.IsInsideAnyBuildingXz(t.X, t.Z, 16f)) continue;
                var (_, ny, _) = host.Session.State.Terrain.SampleNormal(t.X, t.Z);
                var (_, nyStart, _) = host.Session.State.Terrain.SampleNormal(t.X, t.Z - 12f);
                if (ny < 0.96f || nyStart < 0.96f) continue;
                if (sion.IsInsideAnyBuildingXz(t.X, t.Z - 12f, 10f)) continue;

                bool pathClear = true;
                foreach (var other in sion.Trees.Trees)
                {
                    if (other.TreeId == t.TreeId || other.TrunkRadiusM < SionTreeDestructionState.MinColliderTrunkRadiusM) continue;
                    if (MathF.Abs(other.X - t.X) < 4.5f && other.Z >= t.Z - 15f && other.Z <= t.Z + 4f)
                    {
                        pathClear = false;
                        break;
                    }
                }
                if (!pathClear) continue;
                target = t;
                found = true;
                break;
            }
            Assert.True(found, "Expected an isolated thick Sion tree with flat approach");

            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "CrackTester");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < 120 && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                System.Threading.Thread.Sleep(5);
            }
            Assert.True(client.IsJoined, "Remote client failed to join Sion ServerMatchHost");

            // Place remote client's local Jackal 12m South-facing (+Z) in clear PVS line-of-sight of target tree,
            // and pre-char a sibling tree? No, verify target starts Intact and stays Intact after IsCrackOnly event.
            host.Session.SetContenderPose(client.LocalContenderId, target.X, target.Z - 12f, 0f);
            for (int i = 0; i < 10; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                System.Threading.Thread.Sleep(3);
            }
            Assert.True(host.Session.IsPointInPeerPvs(client.LocalContenderId, target.X, target.Y + 1.5f, target.Z),
                "Expected target tree to be inside peer PVS");

            // Drive local Jackal (950 kg) straight into the thick trunk so PreStepVehicleTreeTrampleSweep emits IsCrackOnly
            var drained = new List<ISimEvent>();
            client.DrainSimEvents(drained);
            drained.Clear();

            bool sawCrackOnClient = false;
            for (int i = 0; i < 90; i++)
            {
                host.Session.SetHumanInput(client.LocalContenderId, new PlayerInput(
                    Throttle: 1f, Steer: 0f,
                    AimWorldX: target.X, AimWorldZ: target.Z + 20f,
                    Fire: false, InteractPickup: false, Brake: false));
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                client.DrainSimEvents(drained);
                for (int ei = 0; ei < drained.Count; ei++)
                {
                    if (drained[ei] is TreeStateEvent te && te.TreeId == target.TreeId && te.IsCrackOnly)
                    {
                        sawCrackOnClient = true;
                    }
                }
                drained.Clear();
                if (sawCrackOnClient)
                {
                    break;
                }
                System.Threading.Thread.Sleep(3);
            }

            Assert.True(sawCrackOnClient, "Expected remote client to receive live IsCrackOnly TreeStateEvent in PVS");

            // Continue stepping 12 consecutive ticks (~0.20s < 0.45s cooldown) past crack: must NOT double-tap snap!
            for (int i = 0; i < 12; i++)
            {
                host.Session.SetHumanInput(client.LocalContenderId, new PlayerInput(
                    Throttle: 1f, Steer: 0f,
                    AimWorldX: target.X, AimWorldZ: target.Z + 20f,
                    Fire: false, InteractPickup: false, Brake: false));
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                client.DrainSimEvents(drained);
                drained.Clear();
                System.Threading.Thread.Sleep(3);
            }

            Assert.Equal(SionTreeState.Intact, hostTrees.GetState(target.TreeId));
            Assert.Equal(SionTreeState.Intact, client.ViewState.SionTrees!.GetState(target.TreeId));
            Assert.False(host.Session.State.ScarLedger.Trees.ContainsKey(target.TreeId),
                "Expected IsCrackOnly event not to pollute host ScarLedger");
            Assert.False(client.ViewState.ScarLedger.Trees.ContainsKey(target.TreeId),
                "Expected IsCrackOnly event not to mutate remote client ScarLedger");
        }

        [Fact]
        public void SionTreeCalibration_ValaisOliveEmeraldPaletteFurrowedBarkAndHighResImpostors()
        {
            var sion = SionMapLoader.Load();
            string treesDir = Path.Combine(sion.DirectoryPath, "trees");
            string texDir = Path.Combine(treesDir, "textures");

            // 1. Furrowed 512x512 bark albedo + normal map exist with valid PNG dimensions
            string barkPath = Path.Combine(texDir, "bark.png");
            string barkNrmPath = Path.Combine(texDir, "bark_furrow_normal.png");
            Assert.True(File.Exists(barkPath), $"Missing {barkPath}");
            Assert.True(File.Exists(barkNrmPath), $"Missing {barkNrmPath}");
            var (barkW, barkH) = ReadPngDimensions(barkPath);
            var (nrmW, nrmH) = ReadPngDimensions(barkNrmPath);
            Assert.True(barkW >= 512 && barkH >= 512, $"Expected furrowed bark.png >= 512x512, got {barkW}x{barkH}");
            Assert.True(nrmW >= 512 && nrmH >= 512, $"Expected bark_furrow_normal.png >= 512x512, got {nrmW}x{nrmH}");

            // 2. Catalog specifies high-res impostors (>= 576x576) and Late-Summer Valais olive-emerald leafTint bounds
            using var catDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(treesDir, "trees_catalog.json")));
            int impRes = catDoc.RootElement.GetProperty("impostorResolution").GetInt32();
            Assert.True(impRes >= 576, $"Expected impostorResolution >= 576, got {impRes}");
            Assert.False(catDoc.RootElement.GetProperty("beechPresent").GetBoolean());

            foreach (var arch in catDoc.RootElement.GetProperty("archetypes").EnumerateArray())
            {
                string slug = arch.GetProperty("slug").GetString() ?? "";
                int variant = arch.GetProperty("variant").GetInt32();
                var leafTint = arch.GetProperty("leafTint");
                float r = leafTint[0].GetSingle();
                float g = leafTint[1].GetSingle();
                float b = leafTint[2].GetSingle();

                // Pin Late-Summer Valais olive-emerald chroma bounds so neon #4cff4c can never regress
                Assert.InRange(r, 0.16f, 0.45f);
                Assert.InRange(g, 0.28f, 0.52f);
                Assert.InRange(b, 0.14f, 0.34f);
                Assert.True((g - r) <= 0.16f, $"Archetype '{slug}' leafTint=({r:F2},{g:F2},{b:F2}) has neon green excess G-R={g - r:F2}");

                string impAlbPath = Path.Combine(treesDir, arch.GetProperty("impostorAlbedo").GetString() ?? "");
                string impNrmPath = Path.Combine(treesDir, arch.GetProperty("impostorNormal").GetString() ?? "");
                if (variant is 0 or 2)
                {
                    var (iw, ih) = ReadPngDimensions(impAlbPath);
                    var (nw, nh) = ReadPngDimensions(impNrmPath);
                    Assert.True(iw >= 576 && ih >= 576, $"Expected canonical impostor albedo '{slug}' >= 576x576, got {iw}x{ih}");
                    Assert.True(nw >= 576 && nh >= 576, $"Expected canonical impostor normal '{slug}' >= 576x576, got {nw}x{nh}");
                }
            }

            // 3. Guard runtime shaders & FoliageRenderer against gain inflation or unmodulated HDR BACKLIGHT regression
            string repoRoot = Path.GetFullPath(Path.Combine(sion.DirectoryPath, "..", "..", ".."));
            string leavesShader = File.ReadAllText(Path.Combine(repoRoot, "client", "tree_leaves.gdshader"));
            string impShader = File.ReadAllText(Path.Combine(repoRoot, "client", "tree_impostor.gdshader"));
            string foliageCs = File.ReadAllText(Path.Combine(repoRoot, "client", "FoliageRenderer.cs"));
            Assert.Contains("BACKLIGHT = ALBEDO * backlight", leavesShader, StringComparison.Ordinal);
            Assert.Contains("ALBEDO * backlight", impShader, StringComparison.Ordinal);
            Assert.Contains("\"leaf_albedo_gain\", 1.0f", foliageCs, StringComparison.Ordinal);
            Assert.Contains("\"albedo_gain\", 1.0f", foliageCs, StringComparison.Ordinal);
            Assert.DoesNotContain("\"leaf_albedo_gain\", 2.6f", foliageCs, StringComparison.Ordinal);
            Assert.DoesNotContain("\"albedo_gain\", 2.35f", foliageCs, StringComparison.Ordinal);

            // 4. Verify bark_furrow_normal.png uses Godot OpenGL +Y tangent convention (n.y = +dy, never DirectX -dy)
            string bakeGd = File.ReadAllText(Path.Combine(repoRoot, "tools", "trees", "bake_sion_trees.gd"));
            Assert.Contains("Vector3(-dx * bump_strength, dy * bump_strength, 1.0)", bakeGd, StringComparison.Ordinal);
            Assert.DoesNotContain("Vector3(-dx * bump_strength, -dy * bump_strength, 1.0)", bakeGd, StringComparison.Ordinal);
        }

        private static (int Width, int Height) ReadPngDimensions(string pngPath)
        {
            using var fs = File.OpenRead(pngPath);
            Span<byte> hdr = stackalloc byte[24];
            int read = fs.Read(hdr);
            Assert.Equal(24, read);
            Assert.Equal((byte)0x89, hdr[0]);
            Assert.Equal((byte)'P', hdr[1]);
            Assert.Equal((byte)'N', hdr[2]);
            Assert.Equal((byte)'G', hdr[3]);
            int w = (hdr[16] << 24) | (hdr[17] << 16) | (hdr[18] << 8) | hdr[19];
            int h = (hdr[20] << 24) | (hdr[21] << 16) | (hdr[22] << 8) | hdr[23];
            return (w, h);
        }
    }
}
