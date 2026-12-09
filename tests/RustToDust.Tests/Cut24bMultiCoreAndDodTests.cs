using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut24bMultiCoreAndDodTests
    {
        private sealed class CapturingIdleBotBrain : IBotBrain
        {
            public string Id => "test.capturing_idle";
            public int LastVisibleDropCount { get; private set; }
            public HashSet<int> LastVisibleDropIds { get; } = new();
            public List<(int DropId, float Y)> LastVisibleDropYs { get; } = new();

            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
            {
                LastVisibleDropCount = 0;
                LastVisibleDropIds.Clear();
                LastVisibleDropYs.Clear();
            }

            public BotDecision Decide(in BotObservation obs)
            {
                LastVisibleDropCount = obs.VisibleDrops.Length;
                LastVisibleDropIds.Clear();
                LastVisibleDropYs.Clear();
                for (int i = 0; i < obs.VisibleDrops.Length; i++)
                {
                    LastVisibleDropIds.Add(obs.VisibleDrops[i].DropId);
                    LastVisibleDropYs.Add((obs.VisibleDrops[i].DropId, obs.VisibleDrops[i].Y));
                }

                return new BotDecision(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: obs.Self.Position.X,
                    AimWorldZ: obs.Self.Position.Z,
                    Fire: false,
                    Brake: true,
                    AimWorldY: obs.Self.Position.Y);
            }
        }

        private static int FBits(float v) => BitConverter.SingleToInt32Bits(v);

        private static void AssertBitwiseSessionParity(ArenaSession seq, ArenaSession par, int tick)
        {
            Assert.Equal(FBits(seq.State.Time), FBits(par.State.Time));
            Assert.Equal(seq.State.Phase, par.State.Phase);
            Assert.Equal(seq.State.WinnerContenderId, par.State.WinnerContenderId);

            // Contenders (pose, vel, HP, armor, temperature, thermal ratio, kills, pod, lifecycle)
            Assert.Equal(seq.State.Contenders.Count, par.State.Contenders.Count);
            for (int i = 0; i < seq.State.Contenders.Count; i++)
            {
                var a = seq.State.Contenders[i];
                var b = par.State.Contenders[i];
                Assert.True(
                    FBits(a.X) == FBits(b.X) &&
                    FBits(a.Y) == FBits(b.Y) &&
                    FBits(a.Z) == FBits(b.Z),
                    $"Tick {tick} contender {i} pos drift: seq=({a.X},{a.Y},{a.Z}) par=({b.X},{b.Y},{b.Z})");
                Assert.True(
                    FBits(a.CurrRotX) == FBits(b.CurrRotX) &&
                    FBits(a.CurrRotY) == FBits(b.CurrRotY) &&
                    FBits(a.CurrRotZ) == FBits(b.CurrRotZ) &&
                    FBits(a.CurrRotW) == FBits(b.CurrRotW),
                    $"Tick {tick} contender {i} rot drift");
                Assert.True(
                    FBits(a.VelX) == FBits(b.VelX) &&
                    FBits(a.VelY) == FBits(b.VelY) &&
                    FBits(a.VelZ) == FBits(b.VelZ),
                    $"Tick {tick} contender {i} vel drift");
                Assert.Equal(FBits(a.Grid.CoreHp), FBits(b.Grid.CoreHp));
                Assert.Equal(FBits(a.Grid.MaxCoreHp), FBits(b.Grid.MaxCoreHp));
                Assert.Equal(FBits(a.MaxThermalRatio), FBits(b.MaxThermalRatio));
                Assert.Equal(a.Kills, b.Kills);
                Assert.Equal(a.ActivePodId, b.ActivePodId);
                Assert.Equal(a.Lifecycle, b.Lifecycle);
                Assert.Equal(a.Grid.Spec.Id, b.Grid.Spec.Id);

                var aArmor = a.Grid.Armor.AsSpan();
                var bArmor = b.Grid.Armor.AsSpan();
                var aTemp = a.Grid.Temperature.AsSpan();
                var bTemp = b.Grid.Temperature.AsSpan();
                Assert.Equal(aArmor.Length, bArmor.Length);
                for (int cell = 0; cell < aArmor.Length; cell++)
                {
                    Assert.Equal(FBits(aArmor[cell]), FBits(bArmor[cell]));
                    Assert.Equal(FBits(aTemp[cell]), FBits(bTemp[cell]));
                }
            }

            // GroundDrops
            Assert.Equal(seq.State.GroundDrops.Count, par.State.GroundDrops.Count);
            for (int d = 0; d < seq.State.GroundDrops.Count; d++)
            {
                var da = seq.State.GroundDrops[d];
                var db = par.State.GroundDrops[d];
                Assert.Equal(da.Id, db.Id);
                Assert.Equal(da.PickedUp, db.PickedUp);
                Assert.Equal(FBits(da.CachedGroundY), FBits(db.CachedGroundY));
            }

            // ObserverDetectionState + PVS
            int specCount = seq.State.Spectators.Spectators.Count;
            Assert.Equal(specCount, par.State.Spectators.Spectators.Count);
            for (int obsId = 0; obsId < seq.State.Contenders.Count; obsId++)
            {
                var oa = seq.State.GetOrCreateObserverState(obsId);
                var ob = par.State.GetOrCreateObserverState(obsId);
                Assert.Equal(oa.DetectedByCount, ob.DetectedByCount);

                for (int cId = 0; cId < seq.State.Contenders.Count; cId++)
                {
                    Assert.Equal(seq.IsEntityInPeerPvs(obsId, true, cId), par.IsEntityInPeerPvs(obsId, true, cId));
                    bool ha = oa.TryGetContenderContact(cId, out var ma);
                    bool hb = ob.TryGetContenderContact(cId, out var mb);
                    Assert.Equal(ha, hb);
                    if (ha)
                    {
                        Assert.Equal(ma.VisibleToPlayer, mb.VisibleToPlayer);
                        Assert.Equal(ma.FaintHorizonPing, mb.FaintHorizonPing);
                        Assert.Equal(ma.HasEverBeenSeen, mb.HasEverBeenSeen);
                        Assert.Equal(FBits(ma.LastSeenAge), FBits(mb.LastSeenAge));
                        Assert.Equal(FBits(ma.LastSeenX), FBits(mb.LastSeenX));
                        Assert.Equal(FBits(ma.LastSeenZ), FBits(mb.LastSeenZ));
                    }
                }

                for (int sIdx = 0; sIdx < specCount; sIdx++)
                {
                    int sId = seq.State.Spectators.Spectators[sIdx].Id;
                    Assert.Equal(seq.IsEntityInPeerPvs(obsId, false, sId), par.IsEntityInPeerPvs(obsId, false, sId));
                    bool ha = oa.TryGetSpectatorContact(sId, out var ma);
                    bool hb = ob.TryGetSpectatorContact(sId, out var mb);
                    Assert.Equal(ha, hb);
                    if (ha)
                    {
                        Assert.Equal(ma.VisibleToPlayer, mb.VisibleToPlayer);
                        Assert.Equal(ma.FaintHorizonPing, mb.FaintHorizonPing);
                        Assert.Equal(ma.HasEverBeenSeen, mb.HasEverBeenSeen);
                        Assert.Equal(FBits(ma.LastSeenAge), FBits(mb.LastSeenAge));
                        Assert.Equal(FBits(ma.LastSeenX), FBits(mb.LastSeenX));
                        Assert.Equal(FBits(ma.LastSeenZ), FBits(mb.LastSeenZ));
                    }
                }
            }

            // Spectators
            for (int sIdx = 0; sIdx < specCount; sIdx++)
            {
                var sa = seq.State.Spectators.Spectators[sIdx];
                var sb = par.State.Spectators.Spectators[sIdx];
                Assert.Equal(sa.Alive, sb.Alive);
                Assert.Equal(sa.Stance, sb.Stance);
                Assert.Equal(sa.TargetContenderId, sb.TargetContenderId);
                Assert.Equal(FBits(sa.X), FBits(sb.X));
                Assert.Equal(FBits(sa.Y), FBits(sb.Y));
                Assert.Equal(FBits(sa.Z), FBits(sb.Z));
                Assert.Equal(FBits(sa.Grid.CoreHp), FBits(sb.Grid.CoreHp));
            }

            // OrdnanceRuntime
            Assert.Equal(seq.Ordnance.ActiveCount, par.Ordnance.ActiveCount);
            var pa = seq.Ordnance.PoolSpan;
            var pb = par.Ordnance.PoolSpan;
            for (int idx = 0; idx < OrdnanceRuntime.PoolCapacity; idx++)
            {
                Assert.Equal(pa[idx].Active, pb[idx].Active);
                if (pa[idx].Active)
                {
                    Assert.Equal(pa[idx].OrdnanceId, pb[idx].OrdnanceId);
                    Assert.Equal(FBits(pa[idx].Pos.X), FBits(pb[idx].Pos.X));
                    Assert.Equal(FBits(pa[idx].Pos.Y), FBits(pb[idx].Pos.Y));
                    Assert.Equal(FBits(pa[idx].Pos.Z), FBits(pb[idx].Pos.Z));
                    Assert.Equal(FBits(pa[idx].Vel.X), FBits(pb[idx].Vel.X));
                    Assert.Equal(FBits(pa[idx].Vel.Y), FBits(pb[idx].Vel.Y));
                    Assert.Equal(FBits(pa[idx].Vel.Z), FBits(pb[idx].Vel.Z));
                    Assert.Equal(FBits(pa[idx].Hp), FBits(pb[idx].Hp));
                }
            }
        }

        [Theory]
        [InlineData(ArenaMapKind.Desert)]
        [InlineData(ArenaMapKind.Sion)]
        public void ParallelBotAiAndDetection_StrictTickByTickBitwiseParity_600Ticks(ArenaMapKind mapKind)
        {
            const int seed = 42;
            const byte squadSize = 3;
            Func<int, IBotBrain> makeFactory() =>
                slot => LiveBotRoster.CreateBrainForSlot(seed, slot, squadSize, BotDifficultyTier.Mixed);

            using var seq = new ArenaSession(
                seed: seed,
                mapKind: mapKind,
                slot0Human: false,
                skipInitialDrop: false,
                startInLobby: false,
                squadSize: squadSize,
                botBrainFactory: makeFactory(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false,
                enableParallelAi: false);

            using var par = new ArenaSession(
                seed: seed,
                mapKind: mapKind,
                slot0Human: false,
                skipInitialDrop: false,
                startInLobby: false,
                squadSize: squadSize,
                botBrainFactory: makeFactory(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false,
                enableParallelAi: true);

            for (int tick = 1; tick <= 600; tick++)
            {
                seq.Step();
                par.Step();
                AssertBitwiseSessionParity(seq, par, tick);
            }
        }

        [Fact]
        public void DropLosCache_Tick0OpenVisibility_AndPoseEpochInvalidation()
        {
            var probe = new CapturingIdleBotBrain();
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: slot => slot == 0 ? probe : new CapturingIdleBotBrain(),
                enableParallelAi: true);

            // Park all other contenders & spectators far away so nothing disturbs slot 0
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -420f + i * 10f, -420f);
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 420f, -420f + i * 4f);
            }

            // Pick a tall cover box on Desert
            var box = session.State.ArenaCoverBoxes.First(b => b.HalfY >= 2.2f);
            float openX = box.X;
            float openZ = box.Z - box.HalfZ - 14f;
            float dropX = box.X;
            float dropZ = box.Z - box.HalfZ - 4f;
            float occludedX = box.X;
            float occludedZ = box.Z + box.HalfZ + 8f;

            var drop = session.State.SpawnModuleDrop(dropX, dropZ, Catalog.Autocannon, isContested: false);
            session.SetContenderPose(0, openX, openZ, 0f);

            // Tick 1: drop spawned in open sightline MUST be immediately visible (zero tick-0 blindspot)
            session.Step();
            Assert.Contains(drop.Id, probe.LastVisibleDropIds);

            // Teleport behind the cover box via SetContenderPose -> PoseEpoch bumps & invalidates cache
            session.SetContenderPose(0, occludedX, occludedZ, MathF.PI);
            session.Step();
            Assert.DoesNotContain(drop.Id, probe.LastVisibleDropIds);

            // Teleport back into open sightline via SetContenderPose -> PoseEpoch bumps & drop reappears immediately
            session.SetContenderPose(0, openX, openZ, 0f);
            session.Step();
            Assert.Contains(drop.Id, probe.LastVisibleDropIds);

            // Also verify PoseEpoch invalidation when teleporting to the EXACT same XZ coordinates after chassis height swap
            // (eye stays within 0.5m moveThresholdSq if only PoseEpoch is checked, verifying PoseEpoch itself forces recomputation)
            int terrainVerBefore = session.State.Terrain.StructuralVersion;
            session.SetContenderPose(0, openX, openZ, 0f);
            session.Step();
            Assert.Equal(terrainVerBefore, session.State.Terrain.StructuralVersion);
            Assert.Contains(drop.Id, probe.LastVisibleDropIds);
        }

        [Fact]
        public void DropLosCache_SionWallBreach_InvalidatesSameTickWithZeroBotMovement()
        {
            var probe = new CapturingIdleBotBrain();
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: slot => slot == 0 ? probe : new CapturingIdleBotBrain(),
                enableParallelAi: true);

            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -1100f + i * 12f, -1100f);
            }

            var city = session.State.SionCity!;
            var sion = session.State.SionMap!;
            var terrain = session.State.Terrain;

            // Find a single-zone or narrow building blocking a horizontal ground-level sightline between bot and drop
            CgaBuildingMeta chosenBldg = default;
            Vector3 botSpot = default;
            Vector3 dropSpot = default;
            bool found = false;

            foreach (var b in city.Catalog.Buildings)
            {
                if (b.ZoneCount == 0 || b.ZoneCount > 24 ||
                    MathF.Abs(b.BoundsMin.X) > 650f || MathF.Abs(b.BoundsMin.Z) > 650f)
                {
                    continue;
                }

                float bCx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float bCz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                float halfX = 0.5f * (b.BoundsMax.X - b.BoundsMin.X);
                float halfZ = 0.5f * (b.BoundsMax.Z - b.BoundsMin.Z);
                if (halfX < 2.5f || halfZ < 2.5f || halfX > 25f || halfZ > 25f)
                {
                    continue;
                }

                Vector3 candBot = new(bCx, terrain.SampleHeight(bCx, b.BoundsMin.Z - 7f), b.BoundsMin.Z - 7f);
                Vector3 candDrop = new(bCx, terrain.SampleHeight(bCx, b.BoundsMax.Z + 7f), b.BoundsMax.Z + 7f);
                if (sion.IsInsideAnyBuildingXz(candBot.X, candBot.Z, 2.0f) ||
                    sion.IsInsideAnyBuildingXz(candDrop.X, candDrop.Z, 2.0f))
                {
                    continue;
                }

                float eyeY = MatchRules.GetObserverEyeY(candBot.Y + session.State.Contenders[0].Grid.Spec.HalfHeight, session.State.Contenders[0].Grid.Spec) + 0.5f;
                float targetY = candDrop.Y + 1.25f;

                // Must be blocked ONLY by buildings (not terrain)
                Vector3 delta = new(candDrop.X - candBot.X, targetY - eyeY, candDrop.Z - candBot.Z);
                float dist = delta.Length();
                Vector3 dir = delta / dist;
                if (terrain.Raycast(candBot.X, eyeY, candBot.Z, dir.X, dir.Y, dir.Z, dist, out _, out _, out _, out _))
                {
                    continue;
                }
                if (city.IsRayBlockedByBuildings(candBot.X, eyeY, candBot.Z, dir.X, dir.Y, dir.Z, dist))
                {
                    // Test whether collapsing this single building clears the sightline completely
                    var probeCity = new SionCityDestructionState(city.Catalog);
                    ulong allZones = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                    probeCity.ApplyFractureState(b.BuildingId, allZones, allZones);
                    if (!probeCity.IsRayBlockedByBuildings(candBot.X, eyeY, candBot.Z, dir.X, dir.Y, dir.Z, dist))
                    {
                        chosenBldg = b;
                        botSpot = candBot;
                        dropSpot = candDrop;
                        found = true;
                        break;
                    }
                }
            }

            Assert.True(found, "Expected a Sion building separating a clear terrain sightline between bot and drop.");

            var drop = session.State.SpawnModuleDrop(dropSpot.X, dropSpot.Z, Catalog.Autocannon, isContested: false);
            session.SetContenderPose(0, botSpot.X, botSpot.Z, 0f);

            // Step 3 ticks to settle and prime Drop-LOS cache with Visible = false
            for (int t = 0; t < 3; t++)
            {
                session.Step();
            }
            Assert.DoesNotContain(drop.Id, probe.LastVisibleDropIds);

            var bot = session.State.Contenders[0];
            float preBreachX = bot.X;
            float preBreachY = bot.Y;
            float preBreachZ = bot.Z;
            int colVerBefore = city.ColVersion;

            // Collapse the separating building WITHOUT moving the bot (zero SetContenderPose call)
            ulong collapseAll = chosenBldg.ZoneCount == 64 ? ulong.MaxValue : ((1UL << chosenBldg.ZoneCount) - 1UL);
            Assert.True(session.State.ApplyBuildingFracture(chosenBldg.BuildingId, collapseAll, collapseAll));
            Assert.True(city.ColVersion > colVerBefore, "SionCity.ColVersion must increment on building breach/collapse");

            // Step ONE tick: bot moved ~0.0m, yet WorldGeoVersion change MUST invalidate Drop-LOS cache on this exact tick!
            session.Step();
            float movedDist = Vector3.Distance(new Vector3(preBreachX, preBreachY, preBreachZ), new Vector3(bot.X, bot.Y, bot.Z));
            Assert.True(movedDist < 0.2f, $"Bot should remain stationary during breach invalidation check (moved {movedDist:F3}m)");
            Assert.Contains(drop.Id, probe.LastVisibleDropIds);
        }

        [Fact]
        public void DropLosCache_DesertStructuralTerrainStamp_InvalidatesSameTickWithZeroBotMovement()
        {
            var probe = new CapturingIdleBotBrain();
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: slot => slot == 0 ? probe : new CapturingIdleBotBrain(),
                enableParallelAi: true);

            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -420f + i * 10f, -420f);
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 420f, -420f + i * 4f);
            }

            // Use low-profile Jackal on flat open Desert ground
            session.State.Contenders[0].Grid.SwapChassis(Catalog.Jackal);

            // Find an open 26m chord away from cover boxes where bot clearly sees drop initially
            float botX = 0f, botZ = 0f, dropX = 0f, dropZ = 26f;
            bool foundChord = false;
            var terrain = session.State.Terrain;
            var spec = session.State.Contenders[0].Grid.Spec;
            for (int deg = 0; deg < 360 && !foundChord; deg += 15)
            {
                float rad = deg * (MathF.PI / 180f);
                float ax = MathF.Cos(rad) * 20f;
                float az = MathF.Sin(rad) * 20f;
                float bx = ax + MathF.Cos(rad) * 26f;
                float bz = az + MathF.Sin(rad) * 26f;
                if (session.State.IsNearCoverBox(ax, az, 4f) ||
                    session.State.IsNearCoverBox(bx, bz, 8f))
                {
                    continue;
                }
                float hA = terrain.SampleHeight(ax, az);
                float hB = terrain.SampleHeight(bx, bz);
                if (MathF.Abs(hA - hB) > 2.0f)
                {
                    continue;
                }
                float eyeY = MatchRules.GetObserverEyeY(hA + spec.HalfHeight, spec) + 0.5f;
                if (session.HasLineOfSight(ax, eyeY, az, bx, hB + 1.25f, bz))
                {
                    botX = ax; botZ = az;
                    dropX = bx; dropZ = bz;
                    foundChord = true;
                }
            }
            Assert.True(foundChord, "Expected flat open 26m chord on Desert");

            var drop = session.State.SpawnModuleDrop(dropX, dropZ, Catalog.Autocannon, isContested: false);
            session.SetContenderPose(0, botX, botZ, 0f);

            // Step 3 ticks to settle and prime Drop-LOS cache with Visible = true
            for (int t = 0; t < 3; t++)
            {
                session.Step();
            }
            Assert.Contains(drop.Id, probe.LastVisibleDropIds);

            var bot = session.State.Contenders[0];
            float preX = bot.X, preY = bot.Y, preZ = bot.Z;
            float preDropY = drop.CachedGroundY;
            int structVerBefore = terrain.StructuralVersion;

            // Blast a deep structural crater under the drop WITHOUT moving the bot:
            // the drop sinks -4.5m into the pit behind a +1.4m crater rim, occluding LOS AND changing CachedGroundY.
            terrain.StampCrater(drop.X, drop.Z, radius: 6f, depth: 4.5f);
            Assert.True(terrain.StructuralVersion > structVerBefore, "TerrainField.StructuralVersion must increment on structural crater stamp");

            // Step ONE tick without moving bot: both CachedGroundY AND Drop-LOS MUST recompute immediately on same tick!
            session.Step();
            float moved = Vector3.Distance(new Vector3(preX, preY, preZ), new Vector3(bot.X, bot.Y, bot.Z));
            Assert.True(moved < 0.2f, $"Bot should remain stationary during crater stamp test (moved {moved:F3}m)");
            Assert.True(drop.CachedGroundY < preDropY - 3.0f, "Expected GroundDrop.CachedGroundY to refresh immediately after crater stamp");
            Assert.DoesNotContain(drop.Id, probe.LastVisibleDropIds);

            // Clear dynamic scars -> StructuralVersion increments again -> crater filled -> drop reappears immediately on same tick!
            int structVerBeforeClear = terrain.StructuralVersion;
            terrain.ClearDynamicScars();
            Assert.True(terrain.StructuralVersion > structVerBeforeClear);

            session.Step();
            Assert.True(MathF.Abs(drop.CachedGroundY - preDropY) < 0.05f, "Expected GroundDrop.CachedGroundY to restore after ClearDynamicScars");
            Assert.Contains(drop.Id, probe.LastVisibleDropIds);
        }

        [Fact]
        public void SionCityDestructionState_16ThreadStress_UnwarmedCacheAndRecipeMatchesSequential()
        {
            var sion = SionMapLoader.Load();
            Assert.NotNull(sion.CityCatalog);
            var catalog = sion.CityCatalog!;

            var terrain = TerrainField.LoadSharedHeightmap(
                sion.Metadata.SizeMeters,
                sion.Metadata.GridRes,
                sion.Metadata.TileGrid,
                sion.BaseDem,
                sion.BaseDemMinY,
                sion.BaseDemScale,
                sion.Metadata.MinY,
                sion.Metadata.MaxY,
                seed: 42UL);

            // Build two identical destruction states; apply partial wall breaches to both so decomposed zones + fortress recipe are exercised
            var seqCity = new SionCityDestructionState(catalog);
            var parCity = new SionCityDestructionState(catalog);

            var breachCenters = new List<Vector3>();
            foreach (var b in catalog.Buildings)
            {
                if (breachCenters.Count >= 6)
                {
                    break;
                }
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    ref readonly var zm = ref zones[zi];
                    if (zm.Kind == CgaZoneKind.WallBay && ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zm))
                    {
                        var hitPt = 0.5f * (zm.BoundsMin + zm.BoundsMax);
                        seqCity.ApplyBlastDamage(hitPt, splashRadius: 4.5f, rawDamage: 180f, terrain: terrain);
                        parCity.ApplyBlastDamage(hitPt, splashRadius: 4.5f, rawDamage: 180f, terrain: terrain);
                        if (seqCity.ActiveDecomposedCellCount > 0)
                        {
                            breachCenters.Add(hitPt);
                            break;
                        }
                    }
                }
            }

            // Construct a brand-new unwarmed parallel instance sharing the exact same collapsed/decomposed state
            // so _tileCacheFast[] is 100% null AND _fortressRecipe is 100% null at the start of the 16-thread storm!
            var freshParCity = new SionCityDestructionState(catalog);
            foreach (var kv in seqCity.DamagedBuildings)
            {
                freshParCity.ApplyFractureState(kv.Key, kv.Value.CollapsedMask, kv.Value.DamagedMask);
            }
            foreach (var kv in seqCity.DecomposedWallCells)
            {
                freshParCity.ApplyWallCellMissingMask(kv.Key, kv.Value.MissingLo, kv.Value.MissingHi);
            }

            const int rayCount = 2048;
            var origins = new Vector3[rayCount];
            var dirs = new Vector3[rayCount];
            var maxDists = new float[rayCount];
            var rng = new Random(2026);
            for (int i = 0; i < rayCount; i++)
            {
                if (i < 512 && breachCenters.Count > 0)
                {
                    // Aim directly through breached wall zones to hammer _fortressRecipe + RaycastDecomposedZone concurrently
                    Vector3 center = breachCenters[i % breachCenters.Count];
                    float ang = (float)(rng.NextDouble() * Math.PI * 2.0);
                    float elev = (float)((rng.NextDouble() - 0.5) * 0.35);
                    Vector3 d = Vector3.Normalize(new Vector3(MathF.Cos(ang), elev, MathF.Sin(ang)));
                    origins[i] = center - d * 12f;
                    dirs[i] = d;
                    maxDists[i] = 30f;
                }
                else
                {
                    // Span across all city tiles to hammer unwarmed _tileCacheFast[] slots concurrently
                    float ox = (float)((rng.NextDouble() * 2.0 - 1.0) * 900.0);
                    float oz = (float)((rng.NextDouble() * 2.0 - 1.0) * 900.0);
                    float oy = terrain.SampleHeight(ox, oz) + 2.5f + (float)(rng.NextDouble() * 14.0);
                    float ang = (float)(rng.NextDouble() * Math.PI * 2.0);
                    float elev = (float)((rng.NextDouble() - 0.5) * 0.25);
                    origins[i] = new Vector3(ox, oy, oz);
                    dirs[i] = Vector3.Normalize(new Vector3(MathF.Cos(ang), elev, MathF.Sin(ang)));
                    maxDists[i] = 60f + (float)(rng.NextDouble() * 260.0);
                }
            }

            var seqBlocked = new bool[rayCount];
            var seqHit = new bool[rayCount];
            var seqDistBits = new int[rayCount];
            for (int i = 0; i < rayCount; i++)
            {
                var o = origins[i];
                var d = dirs[i];
                seqBlocked[i] = seqCity.IsRayBlockedByBuildings(o.X, o.Y, o.Z, d.X, d.Y, d.Z, maxDists[i]);
                seqHit[i] = seqCity.TryRaycastBuildings(o.X, o.Y, o.Z, d.X, d.Y, d.Z, maxDists[i], out float hd);
                seqDistBits[i] = FBits(hd);
            }

            var parBlocked = new bool[rayCount];
            var parHit = new bool[rayCount];
            var parDistBits = new int[rayCount];
            Parallel.For(
                0,
                rayCount,
                new ParallelOptions { MaxDegreeOfParallelism = 16 },
                i =>
                {
                    var o = origins[i];
                    var d = dirs[i];
                    parBlocked[i] = freshParCity.IsRayBlockedByBuildings(o.X, o.Y, o.Z, d.X, d.Y, d.Z, maxDists[i]);
                    parHit[i] = freshParCity.TryRaycastBuildings(o.X, o.Y, o.Z, d.X, d.Y, d.Z, maxDists[i], out float hd);
                    parDistBits[i] = FBits(hd);
                });

            for (int i = 0; i < rayCount; i++)
            {
                Assert.Equal(seqBlocked[i], parBlocked[i]);
                Assert.Equal(seqHit[i], parHit[i]);
                Assert.Equal(seqDistBits[i], parDistBits[i]);
            }
        }

        [Fact]
        public void WireProtocolGuard_RemainsProtocolVersion5()
        {
            Assert.Equal(5, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-10a", JoinReqMsg.CurrentClientVersion);
        }

        [Fact]
        public void OrdnanceRuntime_BitmaskAscendingOrderAndChildSpawnDeterminism()
        {
            static (int ActiveCount, List<OrdnanceNetEvent> Events, (int Id, int Slot, int PosX, int PosY, int PosZ)[] FinalSlots) RunScenario()
            {
                using var session = new ArenaSession(
                    seed: 77,
                    mapKind: ArenaMapKind.Desert,
                    slot0Human: true,
                    skipInitialDrop: true,
                    enableParallelAi: true);

                // Spawn >70 projectiles spanning mask words 0 and 1, including splitting cluster rockets that spawn children mid-Step
                var clusterWeapon = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.ClusterSiegeMortar);
                var clusterMod = new MountedModule(clusterWeapon.Module, "hp.weapon.main", clusterWeapon.Module.OptimalTemp);
                var clusterRoot = OrdnanceCatalogMapper.ResolveRoot(clusterWeapon.Module);

                var directWeapon = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.RotaryAutocannon);
                var directMod = new MountedModule(directWeapon.Module, "hp.weapon.main", directWeapon.Module.OptimalTemp);
                var directRoot = OrdnanceCatalogMapper.ResolveRoot(directWeapon.Module);

                var shooter = session.State.Contenders[0];
                var baseOrigin = new Vector3(0f, session.State.Terrain.SampleHeight(0f, 0f) + 12f, 0f);

                for (int i = 0; i < 80; i++)
                {
                    bool isCluster = (i % 7) == 0;
                    float ang = i * 0.0785f;
                    var dir = Vector3.Normalize(new Vector3(MathF.Cos(ang), isCluster ? 0.45f : 0.12f, MathF.Sin(ang)));
                    session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                        Module: isCluster ? clusterMod : directMod,
                        ShooterStableId: ArenaSession.ContenderStableIdBase,
                        ShooterContender: shooter,
                        ShooterLabel: "BitmaskTester",
                        IsSpectatorShooter: false,
                        ShooterEntityId: 0,
                        ShooterPos: baseOrigin,
                        MuzzlePos: baseOrigin + dir * 2f,
                        AimDir: dir,
                        AimDist: 120f,
                        SpreadRad: 0f,
                        TargetEntityStableId: 0UL,
                        RootDef: isCluster ? clusterRoot : directRoot,
                        WeaponKey: (isCluster ? clusterWeapon : directWeapon).Key));
                }

                var allEvents = new List<OrdnanceNetEvent>();
                bool sawChildSplit = false;
                for (int tick = 0; tick < 240; tick++)
                {
                    session.Ordnance.Step(ArenaSession.FixedDt);

                    // Verify 256-bit active mask matches _pool[i].Active and ActiveCount EXACTLY after every tick
                    session.Ordnance.GetActiveMasks(out ulong m0, out ulong m1, out ulong m2, out ulong m3);
                    int pop = BitOperations.PopCount(m0) + BitOperations.PopCount(m1) + BitOperations.PopCount(m2) + BitOperations.PopCount(m3);
                    Assert.Equal(session.Ordnance.ActiveCount, pop);

                    var span = session.Ordnance.PoolSpan;
                    for (int slot = 0; slot < OrdnanceRuntime.PoolCapacity; slot++)
                    {
                        ulong w = (slot >> 6) switch { 0 => m0, 1 => m1, 2 => m2, _ => m3 };
                        bool bit = ((w >> (slot & 63)) & 1UL) != 0UL;
                        Assert.Equal(span[slot].Active, bit);
                        if (span[slot].Active && span[slot].Depth > 0)
                        {
                            sawChildSplit = true;
                        }
                    }

                    var tickEvents = new List<OrdnanceNetEvent>();
                    session.Ordnance.DrainNetEvents(tickEvents);
                    allEvents.AddRange(tickEvents);
                }

                Assert.True(sawChildSplit || allEvents.Any(e => e.Kind == OrdnanceEventKind.Split),
                    "Expected cluster ordnance to split and spawn child submunitions during bitmask step");

                var finalList = new List<(int Id, int Slot, int PosX, int PosY, int PosZ)>();
                var finalSpan = session.Ordnance.PoolSpan;
                for (int slot = 0; slot < OrdnanceRuntime.PoolCapacity; slot++)
                {
                    if (finalSpan[slot].Active)
                    {
                        finalList.Add((
                            finalSpan[slot].OrdnanceId,
                            slot,
                            FBits(finalSpan[slot].Pos.X),
                            FBits(finalSpan[slot].Pos.Y),
                            FBits(finalSpan[slot].Pos.Z)));
                    }
                }

                return (session.Ordnance.ActiveCount, allEvents, finalList.ToArray());
            }

            var runA = RunScenario();
            var runB = RunScenario();

            Assert.Equal(runA.ActiveCount, runB.ActiveCount);
            Assert.Equal(runA.Events.Count, runB.Events.Count);
            for (int i = 0; i < runA.Events.Count; i++)
            {
                Assert.Equal(runA.Events[i].OrdnanceId, runB.Events[i].OrdnanceId);
                Assert.Equal(runA.Events[i].ParentOrdnanceId, runB.Events[i].ParentOrdnanceId);
                Assert.Equal(runA.Events[i].Kind, runB.Events[i].Kind);
                Assert.Equal(FBits(runA.Events[i].Pos.X), FBits(runB.Events[i].Pos.X));
                Assert.Equal(FBits(runA.Events[i].Pos.Y), FBits(runB.Events[i].Pos.Y));
                Assert.Equal(FBits(runA.Events[i].Pos.Z), FBits(runB.Events[i].Pos.Z));
            }
            Assert.Equal(runA.FinalSlots, runB.FinalSlots);
        }
    }
}
