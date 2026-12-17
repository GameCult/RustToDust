using System;
using System.Linq;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SpectatorRingTests
    {
        [Fact]
        public void Clearance_ZeroInsideSafeCircle_MonotonicOutside()
        {
            var ring = new SpectatorRing(seed: 101);
            float r = ring.SafeRadius; // 560f
            Assert.Equal(56, ring.Spectators.Count);

            // Inside safe circle -> 0 cleared
            ring.UpdateClearance(new[] { new RingContact(0, ring.SafeCenterX + r - 20f, ring.SafeCenterZ, true) });
            Assert.Equal(0, ring.CountClearedFor(0));

            // Just outside safe circle (+5m) -> 1 cleared immediately
            var nearContacts = new[] { new RingContact(0, ring.SafeCenterX + r + 5f, ring.SafeCenterZ, true) };
            ring.UpdateClearance(nearContacts);
            int clearedNear = ring.CountClearedFor(0);
            Assert.Equal(1, clearedNear);

            // Sustained stay outside (+100m) grows aggro monotonically past 8 hunters (no fixed 8-hunter cap)
            var farContacts = new[] { new RingContact(0, ring.SafeCenterX + r + 100f, ring.SafeCenterZ, true) };
            for (int t = 0; t < 60 * 12; t++)
            {
                ring.UpdateClearance(farContacts, 1f / 60f, static (_, _) => true);
            }
            int clearedFar = ring.CountClearedFor(0);
            Assert.True(clearedFar > 8, $"Expected > 8 cleared hunters without fixed cap, got {clearedFar}.");

            // Stepping back inside safe circle revokes non-provoked clearance once aggro decays below threshold
            var insideContacts = new[] { new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, true) };
            for (int t = 0; t < 60 * 240 && ring.GetContenderClearanceAggro(0) >= SpectatorRing.ClearanceAggroThreshold; t++)
            {
                ring.UpdateClearance(insideContacts, 1f / 60f, static (_, _) => true);
            }
            ring.UpdateClearance(insideContacts, 1f / 60f, static (_, _) => true);
            Assert.Equal(0, ring.CountClearedFor(0));
        }

        [Fact]
        public void Provocation_AttackingNeutralSpectatorLocksOntoAttackerEvenInsideSafeCircle()
        {
            var ring = new SpectatorRing(seed: 202);
            var targetSpec = ring.Spectators[0];
            Assert.Equal(SpectatorStance.Neutral, targetSpec.Stance);

            // Contender 0 is at SafeCenter (well inside SafeRadius)
            var contenders = new[] { new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, true) };
            ring.UpdateClearance(contenders);
            Assert.Equal(0, ring.CountClearedFor(0));

            bool provoked = ring.OnSpectatorDamaged(targetSpec, attackerContenderId: 0);
            Assert.True(provoked);
            Assert.Equal(SpectatorStance.Provoked, targetSpec.Stance);
            Assert.Equal(0, targetSpec.TargetContenderId);

            // Subsequent clearance updates inside the safe circle must NOT clear Provoked lock
            ring.UpdateClearance(contenders);
            Assert.Equal(SpectatorStance.Provoked, targetSpec.Stance);
            Assert.Equal(1, ring.CountProvokedFor(0));

            // Once attacker dies, provocation reverts to Neutral
            ring.UpdateClearance(new[] { new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, false) });
            Assert.Equal(SpectatorStance.Neutral, targetSpec.Stance);
            Assert.Null(targetSpec.TargetContenderId);
        }

        [Fact]
        public void SalvageDrops_TouristDropsImperialGearWhileExemplarDoesNot()
        {
            var ring = new SpectatorRing(seed: 303);
            var rng = new Random(99);

            var tourists = ring.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).ToList();
            var exemplars = ring.Spectators.Where(s => s.Tier == SpectatorTier.Exemplar).ToList();

            Assert.NotEmpty(tourists);
            Assert.NotEmpty(exemplars);

            foreach (var tourist in tourists)
            {
                var drops = SpectatorRing.RollSalvageDrops(tourist, rng);
                Assert.InRange(drops.Count, 1, 2);
                Assert.All(drops, d => Assert.True(d.IsImperial));
            }

            foreach (var exemplar in exemplars)
            {
                var drops = SpectatorRing.RollSalvageDrops(exemplar, rng);
                Assert.DoesNotContain(drops, d => d.IsImperial);
            }
        }

        [Fact]
        public void SpawnedSpectators_EveryTierMountsEngineAndWeapon()
        {
            var ring = new SpectatorRing(seed: 42);

            Assert.Contains(ring.Spectators, s => s.Tier == SpectatorTier.Tourist);
            Assert.Contains(ring.Spectators, s => s.Tier == SpectatorTier.Patron);
            Assert.Contains(ring.Spectators, s => s.Tier == SpectatorTier.Exemplar);

            foreach (var spec in ring.Spectators)
            {
                Assert.Contains(spec.Grid.Mounted, m => m.Spec.Kind == HardpointKind.Engine);
                Assert.Contains(spec.Grid.Mounted, m => m.Spec.Kind == HardpointKind.Weapon);
            }
        }

        [Fact]
        public void Provocation_AttackingClearedSpectatorSwitchesToProvokedAndPersistsInsideSafeCircle()
        {
            var ring = new SpectatorRing(seed: 505);
            float outsideR = ring.SafeRadius + 15f;

            // Contender 0 steps outside safe circle -> clears at least 1 spectator
            ring.UpdateClearance(new[] { new RingContact(0, ring.SafeCenterX + outsideR, ring.SafeCenterZ, true) });
            var clearedSpec = ring.Spectators.FirstOrDefault(s => s.Stance == SpectatorStance.Cleared);
            Assert.NotNull(clearedSpec);

            // Contender 0 fights back against the Cleared spectator
            bool provoked = ring.OnSpectatorDamaged(clearedSpec!, attackerContenderId: 0);
            Assert.True(provoked);
            Assert.Equal(SpectatorStance.Provoked, clearedSpec!.Stance);
            Assert.Equal(0, clearedSpec.TargetContenderId);

            // Returning inside the safe circle must NOT clear the Provoked lock
            ring.UpdateClearance(new[] { new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, true) });
            Assert.Equal(SpectatorStance.Provoked, clearedSpec.Stance);
            Assert.Equal(1, ring.CountProvokedFor(0));
        }

        [Fact]
        public void BroadcastFeed_VersionAdvancesPastRingBufferCap()
        {
            var feed = new BroadcastFeed();
            for (int i = 0; i < 40; i++)
            {
                long prev = feed.Version;
                feed.Emit(i, BroadcastKind.TouristPull, $"line-{i}");
                Assert.Equal(prev + 1, feed.Version);
            }

            Assert.Equal(32, feed.Lines.Count);
            Assert.Equal(40, feed.Version);
            Assert.Equal("line-39", feed.Latest?.Text);
        }

        [Fact]
        public void Exemplar_LoadoutIsPlayerReplicableAndUnderEquipped()
        {
            var ring = new SpectatorRing(seed: 42);
            var tourists = ring.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).ToList();
            var patrons = ring.Spectators.Where(s => s.Tier == SpectatorTier.Patron).ToList();
            var exemplars = ring.Spectators.Where(s => s.Tier == SpectatorTier.Exemplar).ToList();

            Assert.NotEmpty(tourists);
            Assert.NotEmpty(patrons);
            Assert.NotEmpty(exemplars);

            int minTouristModules = tourists.Min(t => t.Grid.Mounted.Count);
            int minPatronModules = patrons.Min(p => p.Grid.Mounted.Count);
            int minTouristWeapons = tourists.Min(t => t.Grid.Mounted.Count(m => m.Spec.Kind == HardpointKind.Weapon));
            int minPatronWeapons = patrons.Min(p => p.Grid.Mounted.Count(m => m.Spec.Kind == HardpointKind.Weapon));

            foreach (var ex in exemplars)
            {
                Assert.Contains(Catalog.AllChassis, c => ReferenceEquals(c, ex.Grid.Spec) && c == ex.Grid.Spec);
                Assert.True(WalkerGeometrySpec.GetForChassis(ex.Grid.Spec.Id).IsDigitigrade,
                    $"Exemplar chassis '{ex.Grid.Spec.Id}' must be digitigrade.");
                Assert.True(ex.MaxSpeed <= ex.Grid.Spec.MaxSpeed,
                    $"Exemplar MaxSpeed {ex.MaxSpeed} must be <= chassis MaxSpeed {ex.Grid.Spec.MaxSpeed}.");

                Assert.NotEmpty(ex.Grid.Mounted);
                Assert.All(ex.Grid.Mounted, m => Assert.False(m.Spec.IsImperial));

                int weaponCount = ex.Grid.Mounted.Count(m => m.Spec.Kind == HardpointKind.Weapon);
                Assert.True(ex.Grid.Mounted.Count < minPatronModules && ex.Grid.Mounted.Count < minTouristModules,
                    $"Exemplar module count {ex.Grid.Mounted.Count} must be leaner than Patron ({minPatronModules}) and Tourist ({minTouristModules}).");
                Assert.True(weaponCount >= 1 && weaponCount < minPatronWeapons && weaponCount < minTouristWeapons,
                    $"Exemplar weapon count {weaponCount} must be >= 1 and leaner than Patron ({minPatronWeapons}) and Tourist ({minTouristWeapons}).");
            }
        }

        [Fact]
        public void Catalog_TryGetChassisSpecOrExemplar_RejectsDeletedExemplarFrame()
        {
            Assert.False(Catalog.TryGetChassisSpecOrExemplar("exemplar_frame", out _));
        }

        [Fact]
        public void Provocation_StrayHitsAndSplashGrace_DoNotProvokeWhileDeliberateAndRepeatedFireDo()
        {
            var ring = new SpectatorRing(seed: 707);
            var specA = ring.Spectators[0];
            var specB = ring.Spectators[1];
            var specC = ring.Spectators[2];
            var specD = ring.Spectators[3];

            // 1. Stray MG hits (12 dmg each, locked onto another target) tolerate 3 hits and provoke on 4th
            Assert.False(ring.OnSpectatorDamaged(specA, 0, damage: 12f, isSplash: false, isIntentionalAim: false));
            Assert.False(ring.OnSpectatorDamaged(specA, 0, damage: 12f, isSplash: false, isIntentionalAim: false));
            Assert.False(ring.OnSpectatorDamaged(specA, 0, damage: 12f, isSplash: false, isIntentionalAim: false));
            Assert.Equal(SpectatorStance.Neutral, specA.Stance);
            Assert.True(ring.OnSpectatorDamaged(specA, 0, damage: 12f, isSplash: false, isIntentionalAim: false));
            Assert.Equal(SpectatorStance.Provoked, specA.Stance);
            Assert.Equal(0, specA.TargetContenderId);

            // 2. Repeated splash grazes alone (0 direct hits) never solo-provoke
            for (int i = 0; i < 5; i++)
            {
                Assert.False(ring.OnSpectatorDamaged(specB, 0, damage: 85f, isSplash: true, isIntentionalAim: false));
                Assert.Equal(SpectatorStance.Neutral, specB.Stance);
            }

            // 3. Deliberate MG hits (12 dmg each) provoke on 3rd direct hit
            Assert.False(ring.OnSpectatorDamaged(specC, 0, damage: 12f, isSplash: false, isIntentionalAim: true));
            Assert.False(ring.OnSpectatorDamaged(specC, 0, damage: 12f, isSplash: false, isIntentionalAim: true));
            Assert.True(ring.OnSpectatorDamaged(specC, 0, damage: 12f, isSplash: false, isIntentionalAim: true));
            Assert.Equal(SpectatorStance.Provoked, specC.Stance);

            // 4. High single-shot damage provokes immediately (>=55 intentional, >=75 stray)
            Assert.True(ring.OnSpectatorDamaged(specD, 1, damage: 55f, isSplash: false, isIntentionalAim: true));
            Assert.Equal(SpectatorStance.Provoked, specD.Stance);
            Assert.Equal(1, specD.TargetContenderId);

            var specE = ring.Spectators[4];
            Assert.True(ring.OnSpectatorDamaged(specE, 2, damage: 75f, isSplash: false, isIntentionalAim: false));
            Assert.Equal(SpectatorStance.Provoked, specE.Stance);
        }

        [Fact]
        public void Provocation_LedgerDecaysCleanlyOverWindow_AndGrandstandFloorHoldsInEndgame()
        {
            var ring = new SpectatorRing(seed: 808);
            var spec = ring.Spectators[0];
            var contenders = new[]
            {
                new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, true),
                new RingContact(1, ring.SafeCenterX + 10f, ring.SafeCenterZ, true)
            };

            // Per-(spectator, contender) isolation: 2 stray hits from contender 0 + 2 from contender 1 stay Neutral
            Assert.False(ring.OnSpectatorDamaged(spec, 0, damage: 20f, isSplash: false, isIntentionalAim: false));
            Assert.False(ring.OnSpectatorDamaged(spec, 0, damage: 20f, isSplash: false, isIntentionalAim: false));
            Assert.False(ring.OnSpectatorDamaged(spec, 1, damage: 20f, isSplash: false, isIntentionalAim: false));
            Assert.False(ring.OnSpectatorDamaged(spec, 1, damage: 20f, isSplash: false, isIntentionalAim: false));
            Assert.Equal(SpectatorStance.Neutral, spec.Stance);

            // Advance 1.5s hold + 2.5s decay (40 dmg / 18 = 2.22s -> decays to 0)
            for (int t = 0; t < 240; t++)
            {
                ring.UpdateClearance(contenders, 1f / 60f, static (_, _) => true);
            }

            // Two more stray hits from contender 0 start from a fresh zeroed ledger and still do not provoke
            Assert.False(ring.OnSpectatorDamaged(spec, 0, damage: 20f, isSplash: false, isIntentionalAim: false));
            Assert.False(ring.OnSpectatorDamaged(spec, 0, damage: 20f, isSplash: false, isIntentionalAim: false));
            Assert.Equal(SpectatorStance.Neutral, spec.Stance);

            // Endgame grandstand floors: Desert >= 195m at SafeRadius=85m, Sion >= 230m at SafeRadius=120m
            ring.UpdateSafeRadius(SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration);
            Assert.Equal(SpectatorRing.MinRadius, ring.SafeRadius, 1);
            foreach (var t in ring.Spectators.Where(s => s.Tier == SpectatorTier.Tourist))
            {
                var (sx, sz) = ring.GetPerimeterSlot(t);
                float r = MathF.Sqrt((sx - ring.SafeCenterX) * (sx - ring.SafeCenterX) + (sz - ring.SafeCenterZ) * (sz - ring.SafeCenterZ));
                Assert.True(r >= SpectatorRing.DesertLateGrandstandFloorM - 0.1f, $"Desert endgame Tourist slot radius {r:F1}m < 195m");
            }

            var sionRing = new SpectatorRing(
                seed: 808,
                initialRadius: MatchState.SionInitialSafeRadius,
                minRadius: MatchState.SionMinSafeRadius,
                arenaHalfExtent: 1500f);
            sionRing.UpdateSafeRadius(SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration);
            foreach (var t in sionRing.Spectators.Where(s => s.Tier == SpectatorTier.Tourist))
            {
                var (sx, sz) = sionRing.GetPerimeterSlot(t);
                float r = MathF.Sqrt((sx - sionRing.SafeCenterX) * (sx - sionRing.SafeCenterX) + (sz - sionRing.SafeCenterZ) * (sz - sionRing.SafeCenterZ));
                Assert.True(r >= SpectatorRing.SionLateGrandstandFloorM - 0.1f, $"Sion endgame Tourist slot radius {r:F1}m < 230m");
            }
        }

        [Fact]
        public void Provocation_DirectHitCountDecaysAlongsideDamageAfterHold()
        {
            var ring = new SpectatorRing(seed: 909);
            var specA = ring.Spectators[0];
            var specB = ring.Spectators[1];
            var specC = ring.Spectators[2];
            var contenders = new[]
            {
                new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, true)
            };

            // 1. 3 stray 12 dmg MG hits (36 dmg) followed by 3.45s (1.5s hold + 1.95s decay -> ~0.9 dmg left)
            //    + 1 isolated stray 12 dmg hit (12.9 dmg total) must NOT provoke.
            for (int i = 0; i < 3; i++)
            {
                Assert.False(ring.OnSpectatorDamaged(specA, 0, damage: 12f, isSplash: false, isIntentionalAim: false));
            }
            Assert.Equal(SpectatorStance.Neutral, specA.Stance);

            for (int t = 0; t < 207; t++)
            {
                ring.UpdateClearance(contenders, 1f / 60f, static (_, _) => true);
            }

            Assert.False(ring.OnSpectatorDamaged(specA, 0, damage: 12f, isSplash: false, isIntentionalAim: false));
            Assert.Equal(SpectatorStance.Neutral, specA.Stance);

            // 2. Low-damage stray hits (3x5 = 15 dmg) + 2.30s (1.5s hold + 0.8s decay -> ~0.6 dmg left)
            //    + 1 stray 5 dmg hit must also remain Neutral.
            for (int i = 0; i < 3; i++)
            {
                Assert.False(ring.OnSpectatorDamaged(specB, 0, damage: 5f, isSplash: false, isIntentionalAim: false));
            }
            for (int t = 0; t < 138; t++)
            {
                ring.UpdateClearance(contenders, 1f / 60f, static (_, _) => true);
            }
            Assert.False(ring.OnSpectatorDamaged(specB, 0, damage: 5f, isSplash: false, isIntentionalAim: false));
            Assert.Equal(SpectatorStance.Neutral, specB.Stance);

            // 3. 4 stray 12 dmg hits within the 1.5s hold window (no decay yet) still provoke on the 4th hit.
            for (int i = 0; i < 3; i++)
            {
                Assert.False(ring.OnSpectatorDamaged(specC, 0, damage: 12f, isSplash: false, isIntentionalAim: false));
            }
            ring.UpdateClearance(contenders, 1f / 60f, static (_, _) => true);
            Assert.True(ring.OnSpectatorDamaged(specC, 0, damage: 12f, isSplash: false, isIntentionalAim: false));
            Assert.Equal(SpectatorStance.Provoked, specC.Stance);
        }

        [Fact]
        public void MultiSeed_EndgameShrinkAndFinalSlots_HoldOuterMarginsForAllTiers_AndNonStrayProvokesOnThreeHits()
        {
            foreach (int seed in new[] { 42, 77, 101 })
            {
                foreach (var (isSion, initR, minR, halfExt, floorM) in new[]
                {
                    (false, SpectatorRing.InitialRadius, SpectatorRing.MinRadius, TerrainField.HalfExtent, SpectatorRing.DesertLateGrandstandFloorM),
                    (true, MatchState.SionInitialSafeRadius, MatchState.SionMinSafeRadius, 1500f, SpectatorRing.SionLateGrandstandFloorM)
                })
                {
                    foreach (float beforeEndSec in new[] { 25f, 0f })
                    {
                        var ring = new SpectatorRing(
                            seed: seed,
                            initialRadius: initR,
                            minRadius: minR,
                            arenaHalfExtent: halfExt);
                        ring.UpdateSafeRadius(SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration - beforeEndSec);
                        float safeR = ring.SafeRadius;
                        float expectedTouristFloor = MathF.Max(safeR + 24f, floorM);

                        foreach (var s in ring.Spectators)
                        {
                            var (sx, sz) = ring.GetPerimeterSlot(s);
                            float r = MathF.Sqrt((sx - ring.SafeCenterX) * (sx - ring.SafeCenterX) + (sz - ring.SafeCenterZ) * (sz - ring.SafeCenterZ));
                            if (s.Tier == SpectatorTier.Tourist)
                            {
                                Assert.True(r >= expectedTouristFloor - 0.01f,
                                    $"Seed={seed} sion={isSion} beforeEnd={beforeEndSec}s Tourist {s.Id} slot r={r:F2}m < {expectedTouristFloor:F2}m");
                            }
                            else
                            {
                                Assert.True(r >= safeR + 24f - 0.01f,
                                    $"Seed={seed} sion={isSion} beforeEnd={beforeEndSec}s {s.Tier} {s.Id} slot r={r:F2}m < {safeR + 24f:F2}m");
                            }
                        }
                    }
                }
            }

            // Non-stray (intentional) 3x12 MG hits provoke immediately on 3rd hit regardless of tier
            var pRing = new SpectatorRing(seed: 313);
            var patron = pRing.Spectators.First(s => s.Tier == SpectatorTier.Patron);
            Assert.False(pRing.OnSpectatorDamaged(patron, 0, damage: 12f, isSplash: false, isIntentionalAim: true));
            Assert.False(pRing.OnSpectatorDamaged(patron, 0, damage: 12f, isSplash: false, isIntentionalAim: true));
            Assert.True(pRing.OnSpectatorDamaged(patron, 0, damage: 12f, isSplash: false, isIntentionalAim: true));
            Assert.Equal(SpectatorStance.Provoked, patron.Stance);
        }
    }
}
