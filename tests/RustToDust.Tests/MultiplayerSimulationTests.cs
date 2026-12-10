using System;
using System.Collections.Generic;
using System.Linq;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class MultiplayerSimulationTests
    {
        [Fact]
        public void TwoHumanSlots_DriveFireSwapAndMatchPhaseStaysActiveUntilSoleSurvivor()
        {
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: false);
            session.SetHumanSlot(0, true, "Alpha");
            session.SetHumanSlot(5, true, "Bravo");

            Assert.True(session.State.Contenders[0].IsHuman);
            Assert.True(session.State.Contenders[5].IsHuman);
            Assert.False(session.State.Contenders[1].IsHuman);

            var h0 = session.State.Contenders[0];
            var h5 = session.State.Contenders[5];
            session.SetContenderPose(0, -30f, 0f, 0f);
            session.SetContenderPose(5, 30f, 0f, 0f);

            // Place Rival 2 in open LOS for h0, and behind tall mesa or far away from h5
            session.SetContenderPose(2, -30f, 55f, MathF.PI);

            float h0StartZ = h0.Z;
            float h5StartZ = h5.Z;

            var events = new List<ISimEvent>();
            for (int t = 0; t < 45; t++)
            {
                session.SetHumanInput(0, new PlayerInput(1f, 0f, -30f, 55f, Fire: true, InteractPickup: false, Brake: false));
                session.SetHumanInput(5, new PlayerInput(-1f, 0.3f, 30f, -50f, Fire: false, InteractPickup: false, Brake: false));
                session.Step();
                session.DrainStepEvents(events);
            }

            Assert.True(h0.Z > h0StartZ + 3f, $"Human 0 should drive forward independently, deltaZ={h0.Z - h0StartZ:F2}");
            Assert.True(h5.Z < h5StartZ - 2f, $"Human 5 should reverse independently, deltaZ={h5.Z - h5StartZ:F2}");
            Assert.Contains(events, e => e is ShotFiredEvent sf && !sf.IsSpectatorShooter && sf.ShooterId == 0);
            Assert.Contains(events, e => e is HitImpactEvent hi && hi.IsContenderShooter && hi.ShooterId == 0 && hi.ArmorDamage > 0f);

            // Kill slot 0 -> match MUST stay Active while multiple contenders remain!
            h0.Grid.ApplyHit(0f, 0f, 0.5f, 50000f, 0f);
            Assert.False(h0.Alive);
            MatchRules.UpdateMatchOutcome(session.State);
            Assert.Equal(MatchPhase.Active, session.State.Phase);

            // Kill all contenders except slot 5 -> MatchPhase becomes Completed and WinnerContenderId == 5!
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                if (i != 5 && session.State.Contenders[i].Alive)
                {
                    session.State.Contenders[i].Grid.ApplyHit(0f, 0f, 0.5f, 50000f, 0f);
                }
            }
            MatchRules.UpdateMatchOutcome(session.State);
            Assert.Equal(MatchPhase.Completed, session.State.Phase);
            Assert.Equal(5, session.State.WinnerContenderId);
        }

        [Fact]
        public void PerObserverDetectionIsolation_Human0SeesRivalWhileOccludedHuman5DoesNot()
        {
            using var session = new ArenaSession(seed: 12, mapKind: ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true);
            session.SetHumanSlot(0, true, "Alpha");
            session.SetHumanSlot(5, true, "Bravo");

            var box = session.State.ArenaCoverBoxes[0];
            var h0 = session.State.Contenders[0];
            var h5 = session.State.Contenders[5];
            var rival = session.State.Contenders[2];

            // Move others far away
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                if (i != 0 && i != 5 && i != 2)
                {
                    session.SetContenderPose(i, -650f + i * 12f, -650f);
                }
            }

            // Place h0 and rival on same open side of cover wall; place h5 behind cover wall
            session.SetContenderPose(h0.Id, box.X - 10f, box.Z - box.HalfZ - 12f, 0f);
            session.SetContenderPose(rival.Id, box.X + 4f, box.Z - box.HalfZ - 12f, 0f);
            session.SetContenderPose(h5.Id, box.X + 4f, box.Z + box.HalfZ + 8f, 0f);
            session.State.GetOrCreateObserverState(0).ResetAllContactsToUnseen();
            session.State.GetOrCreateObserverState(5).ResetAllContactsToUnseen();

            session.SetHumanInput(0, new PlayerInput(0f, 0f, rival.X, rival.Z, false, false, true));
            session.SetHumanInput(5, new PlayerInput(0f, 0f, h5.X, h5.Z, false, false, true));
            session.Step();

            var obs0 = session.State.GetOrCreateObserverState(0);
            var obs5 = session.State.GetOrCreateObserverState(5);

            Assert.True(obs0.TryGetContenderContact(rival.Id, out var obs0Mem) && obs0Mem.VisibleToPlayer);
            Assert.True(obs5.TryGetContenderContact(rival.Id, out var obs5Mem));
            Assert.False(obs5Mem.VisibleToPlayer);
            Assert.False(MatchState.IsContactOnRadar(in obs5Mem));
            Assert.Equal(0, obs5.DetectedByCount);
        }

        [Fact]
        public void LocalArenaSession_ImplementsUnifiedClientBoundary()
        {
            using var local = new LocalArenaSession(seed: 42, ArenaMapKind.Desert, "TestSolo");
            Assert.Equal(0, local.LocalContenderId);
            Assert.Equal("TestSolo", local.LocalContender.Name);
            Assert.Equal(ClientMatchOutcome.Active, local.LocalOutcome);
            Assert.Equal(NetworkMode.Solo, local.ConnectionStatus.Mode);

            float startZ = local.LocalContender.Z;
            for (int t = 0; t < 30; t++)
            {
                local.SubmitLocalInput(new PlayerInput(1f, 0f, local.LocalContender.X, local.LocalContender.Z + 50f, false, false, false), isPhysicsTick: true);
            }

            var (pos, _, _) = local.GetInterpolatedContenderPose(0, 1f);
            Assert.NotEqual(startZ, pos.Z);
        }
    }
}
