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
    }
}
