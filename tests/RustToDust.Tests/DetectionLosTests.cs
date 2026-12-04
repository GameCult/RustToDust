using System;
using System.Collections.Generic;
using System.Linq;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class DetectionLosTests
    {
        private static TerrainBrush FindTallMesa(TerrainField terrain)
        {
            for (int i = 0; i < terrain.Brushes.Count; i++)
            {
                var b = terrain.Brushes[i];
                if (b.Kind == TerrainBrushKind.Mesa && b.HeightDelta >= 22f)
                {
                    return b;
                }
            }
            throw new InvalidOperationException("Expected at least one tall Mesa in generated terrain.");
        }

        [Fact]
        public void MesaBetweenSpectatorAndContender_BlocksLosAndPreventsFiringThroughTerrain()
        {
            using var session = new ArenaSession(seed: 42);
            var mesa = FindTallMesa(session.State.Terrain);
            var player = session.State.Player;
            var spec = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Patron);

            // Place player and spectator on opposite sides of the tall mesa
            float playerX = mesa.X - mesa.RadiusX - 18f;
            float specX = mesa.X + mesa.RadiusX + 18f;
            session.SetContenderPose(player.Id, playerX, mesa.Z);
            session.SetSpectatorPose(spec.Id, specX, mesa.Z);

            // Provoke this spectator onto the player so it actively hunts, while terrain blocks sightline
            session.State.Spectators.OnSpectatorDamaged(spec, player.Id);
            float initialCoreHp = player.Grid.CoreHp;

            for (int tick = 0; tick < 10; tick++)
            {
                session.Step(new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));

                Assert.False(session.HasLineOfSight(
                    spec.X, MatchRules.GetObserverEyeY(spec.Y, spec.Grid.Spec.HalfHeight), spec.Z,
                    player.X, MatchRules.GetTargetAimY(player.Y, player.Grid.Spec.HalfHeight), player.Z));
                Assert.False(spec.HasTargetLos);

                MatchRules.ComputeSpectatorBehavior(spec, session.State, out _, out _, out _, out _, out bool shouldFire);
                Assert.False(shouldFire, "Occluded spectator must NOT fire through a mesa");
            }

            Assert.Equal(initialCoreHp, player.Grid.CoreHp);
        }

        [Fact]
        public void CrestingRidge_RestoresLosAndAllowsSpectatorEngagement()
        {
            using var session = new ArenaSession(seed: 42);
            var mesa = FindTallMesa(session.State.Terrain);
            var player = session.State.Player;
            var spec = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Patron);

            // Start occluded across the mesa
            session.SetContenderPose(player.Id, mesa.X - mesa.RadiusX - 18f, mesa.Z);
            session.SetSpectatorPose(spec.Id, mesa.X + mesa.RadiusX + 18f, mesa.Z);
            session.State.Spectators.OnSpectatorDamaged(spec, player.Id);

            session.Step(new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            Assert.False(spec.HasTargetLos);

            // Now player crests onto the high mesa plateau overlooking the spectator
            session.SetContenderPose(player.Id, mesa.X + mesa.RadiusX * 0.25f, mesa.Z);
            session.SetSpectatorPose(spec.Id, mesa.X + mesa.RadiusX + 18f, mesa.Z);

            bool sawTracer = false;
            for (int tick = 0; tick < 30; tick++)
            {
                session.Step(new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                if (session.State.Tracers.Count > 0)
                {
                    sawTracer = true;
                }
            }

            Assert.True(spec.HasTargetLos, "Cresting the mesa must restore spectator LOS");
            MatchRules.ComputeSpectatorBehavior(spec, session.State, out _, out _, out _, out _, out bool shouldFire);
            Assert.True(shouldFire, "Spectator with restored LOS within range should be cleared to fire");
            Assert.True(sawTracer, "Expected spectator to fire weapons once LOS was restored");
        }

        [Fact]
        public void LowSignatureExemplar_HiddenBehindRidge_IsInvisibleOnRadar_WhileInLosContactIsVisible()
        {
            using var session = new ArenaSession(seed: 42);
            var mesa = FindTallMesa(session.State.Terrain);
            var player = session.State.Player;
            var exemplar = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Exemplar);
            var visibleRival = session.State.Contenders[1];

            Assert.True(exemplar.RadarSignature <= 0.25f);

            // Reset memory so exemplar has never been seen yet, then hide it on the far side of the mesa
            session.State.SpectatorContacts[exemplar.Id] = new PlayerContactMemory();
            session.SetContenderPose(player.Id, mesa.X - mesa.RadiusX - 18f, mesa.Z);
            session.SetSpectatorPose(exemplar.Id, mesa.X + mesa.RadiusX + 18f, mesa.Z);

            // Place rival contender nearby in clear open LOS on the player's side of the mesa
            session.SetContenderPose(visibleRival.Id, mesa.X - mesa.RadiusX - 50f, mesa.Z + 12f);

            session.Step(new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));

            var exMem = session.State.SpectatorContacts[exemplar.Id];
            Assert.False(exMem.VisibleToPlayer);
            Assert.False(exMem.FaintHorizonPing);
            Assert.False(MatchState.IsContactOnRadar(exMem), "Hidden low-signature Exemplar must vanish off player radar");

            var rivalMem = session.State.ContenderContacts[visibleRival.Id];
            Assert.True(rivalMem.VisibleToPlayer, "In-LOS contact must be live-visible to player");
            Assert.True(MatchState.IsContactOnRadar(rivalMem));
        }

        [Fact]
        public void StaticCoverWall_BlocksLineOfSight()
        {
            using var session = new ArenaSession(seed: 12);
            var box = session.State.ArenaCoverBoxes[0];
            var player = session.State.Player;
            var rival = session.State.Contenders[1];

            session.SetContenderPose(player.Id, box.X, box.Z - box.HalfZ - 4f);
            session.SetContenderPose(rival.Id, box.X, box.Z + box.HalfZ + 4f);

            bool los = session.HasLineOfSight(
                player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec.HalfHeight), player.Z,
                rival.X, MatchRules.GetTargetAimY(rival.Y, rival.Grid.Spec.HalfHeight), rival.Z);

            Assert.False(los, "Static cover ruin wall between two vehicles must block HasLineOfSight");
        }

        [Fact]
        public void NeutralTierPositioning_PatronsClaimHigherGroundThanTouristsAndExemplars_AndHoldSpots()
        {
            var state = new MatchState(seed: 42);
            var ring = state.Spectators;

            var touristHeights = new List<float>();
            var patronHeights = new List<float>();
            var exemplarHeights = new List<float>();
            var initialGoals = new Dictionary<int, (float X, float Z)>();

            for (int i = 0; i < ring.Spectators.Count; i++)
            {
                var s = ring.Spectators[i];
                var (gx, gz) = ring.GetNeutralGoal(s, state.Terrain, state.ArenaCoverBoxes);
                initialGoals[s.Id] = (gx, gz);
                float h = state.Terrain.SampleHeight(gx, gz);

                switch (s.Tier)
                {
                    case SpectatorTier.Tourist: touristHeights.Add(h); break;
                    case SpectatorTier.Patron: patronHeights.Add(h); break;
                    case SpectatorTier.Exemplar: exemplarHeights.Add(h); break;
                }
            }

            float avgPatronH = patronHeights.Average();
            float avgTouristH = touristHeights.Average();
            float avgExemplarH = exemplarHeights.Average();

            Assert.True(avgPatronH > avgTouristH + 1.0f,
                $"Expected Patrons ({avgPatronH:F2}m) to claim higher ground than Tourists ({avgTouristH:F2}m)");
            Assert.True(avgPatronH > avgExemplarH + 1.0f,
                $"Expected Patrons ({avgPatronH:F2}m) to claim higher ground than Exemplars ({avgExemplarH:F2}m)");

            // Advance perimeter orbits while SafeRadius is within grace period: Tourists orbit, Patrons & Exemplars hold!
            ring.AdvancePerimeterOrbits(15f);

            for (int i = 0; i < ring.Spectators.Count; i++)
            {
                var s = ring.Spectators[i];
                var (gx, gz) = ring.GetNeutralGoal(s, state.Terrain, state.ArenaCoverBoxes);
                var prev = initialGoals[s.Id];
                float moved = MathF.Sqrt((gx - prev.X) * (gx - prev.X) + (gz - prev.Z) * (gz - prev.Z));

                if (s.Tier == SpectatorTier.Tourist)
                {
                    Assert.True(moved > 10f, "Expected Neutral Tourists to continue orbiting perimeter");
                }
                else
                {
                    Assert.True(moved < 0.01f, $"Expected Neutral {s.Tier} to hold chosen vantage/ambush spot, moved {moved:F2}m");
                }
            }
        }
    }
}
