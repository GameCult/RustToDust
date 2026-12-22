using System;
using System.Linq;
using System.Numerics;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.Ymir;
using RustToDust.Ymir.Einheri;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class EinheriAdapterTests
    {
        private static void IsolateOthers(ArenaSession session, int keepA, int keepB = -1)
        {
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                if (i == keepA || i == keepB)
                {
                    continue;
                }
                session.SetContenderPose(i, -650f + i * 10f, -650f);
                session.SetBotBrain(i, new PassiveBotBrain());
            }
            foreach (var s in session.State.Spectators.Spectators)
            {
                session.SetSpectatorPose(s.Id, 680f, 680f);
            }
        }

        private static void ClearGroundDrops(ArenaSession session)
        {
            foreach (var d in session.State.GroundDrops)
            {
                d.PickedUp = true;
            }
        }

        private static void AssertFinitePose(ContenderState c)
        {
            Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z), "Position must remain finite.");
            Assert.True(float.IsFinite(c.VelX) && float.IsFinite(c.VelY) && float.IsFinite(c.VelZ), "Velocity must remain finite.");
            Assert.True(float.IsFinite(c.Yaw) && float.IsFinite(c.Speed), "Yaw/Speed must remain finite.");
        }

        [Fact]
        public void AffordanceCatalog_RegistersCanonicalSlotsDeterministically()
        {
            Assert.True(RustToDustAffordances.Catalog.TryGetBit("loot", out ulong lootBit));
            Assert.True(RustToDustAffordances.Catalog.TryGetBit("repair", out ulong repairBit));
            Assert.True(RustToDustAffordances.Catalog.TryGetBit("score_goal", out ulong goalBit));
            Assert.True(RustToDustAffordances.Catalog.TryGetBit("breach_wall", out ulong breachBit));
            Assert.True(RustToDustAffordances.Catalog.TryGetBit("hold_ring", out ulong ringBit));

            Assert.Equal(RustToDustAffordances.LootMask, lootBit);
            Assert.Equal(RustToDustAffordances.RepairMask, repairBit);
            Assert.Equal(RustToDustAffordances.ScoreGoalMask, goalBit);
            Assert.Equal(RustToDustAffordances.BreachWallMask, breachBit);
            Assert.Equal(RustToDustAffordances.HoldRingMask, ringBit);
        }

        [Theory]
        [InlineData("jackal")]
        [InlineData("anvil")]
        [InlineData("hornet")]
        public void Adapter_ObserveAndExecute_CoversMoveEngageLootRepairOrbitAndRawOverride(string chassisId)
        {
            using var session = new ArenaSession(
                seed: 7101,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            var foe = session.State.Contenders[1];
            IsolateOthers(session, keepA: 0, keepB: 1);
            ClearGroundDrops(session);

            if (!string.Equals(chassisId, "jackal", StringComparison.OrdinalIgnoreCase))
            {
                ChassisSpec spec = chassisId switch
                {
                    "anvil" => Catalog.Anvil,
                    "hornet" => Catalog.Hornet,
                    _ => Catalog.Jackal
                };
                session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);
                session.State.SpawnChassisDrop(-15f, 80f, spec, isContested: true);
                Assert.True(session.State.TrySwapNearbyChassis(0));
            }

            // Unobstructed flat Desert strip along Z=80
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f, vtolHoverAgl: chassisId == "hornet" ? 18f : null);
            session.SetContenderPose(1, 25f, 80f, yaw: -MathF.PI * 0.5f);
            session.SetBotBrain(1, new PassiveBotBrain());

            // Spawn a weapon module drop and an instant repair drop nearby
            var weaponDrop = session.State.SpawnModuleDrop(-5f, 94f, Catalog.Autocannon);
            var repairDrop = session.State.SpawnRepairDrop(-5f, 66f, FieldRepairKind.InstantCoreKit);

            var adapter = new RustToDustEinheriAdapter(session, 0);

            // Verify capability flags match chassis locomotion
            if (chassisId == "hornet")
            {
                Assert.True((adapter.Capabilities & EinheriCapabilities.Flight3D) != 0);
            }
            else
            {
                Assert.False((adapter.Capabilities & EinheriCapabilities.Flight3D) != 0);
            }
            Assert.NotNull(adapter.MotionModel);

            // Step 1: Observe
            EinheriObservation obs0 = adapter.Observe();
            Assert.Equal(0u, obs0.Tick.ActorId);
            Assert.Equal(chassisId == "hornet", obs0.Self.Is3D);
            Assert.True(obs0.Zone.HasActiveZone);

            ulong foeHandle = TargetStableIds.ForContender(1);
            bool sawFoe = false;
            bool sawLoot = false;
            bool sawRepair = false;
            for (int i = 0; i < obs0.Contacts.Length; i++)
            {
                EinheriContact c = obs0.Contacts[i];
                if (c.HandleId == foeHandle)
                {
                    sawFoe = true;
                    Assert.Equal(EinheriContactKind.HostileCombatant, c.Kind);
                    Assert.True(c.IsLiveSensed);
                    Assert.True(c.CanEngage);
                    Assert.Equal(0f, c.PositionUncertaintyM);
                }
                else if (c.HandleId == RustToDustEinheriAdapter.DropHandleBase + (uint)weaponDrop.Id)
                {
                    sawLoot = true;
                    Assert.Equal(EinheriContactKind.LootDrop, c.Kind);
                    Assert.True((c.AffordanceMask & RustToDustAffordances.LootMask) != 0);
                }
                else if (c.HandleId == RustToDustEinheriAdapter.DropHandleBase + (uint)repairDrop.Id)
                {
                    sawRepair = true;
                    Assert.Equal(EinheriContactKind.RepairPickup, c.Kind);
                    Assert.True((c.AffordanceMask & RustToDustAffordances.RepairMask) != 0);
                }
            }
            Assert.True(sawFoe, $"Expected visible foe handle for {chassisId}.");
            Assert.True(sawLoot, $"Expected visible weapon drop handle for {chassisId}.");
            Assert.True(sawRepair, $"Expected visible repair drop handle for {chassisId}.");

            // Step 2: MoveTo
            Vector3 startPos = new(self.X, self.Y, self.Z);
            var moveIntent = TacticalIntent.MoveTo(new Vector3(10f, self.Y, 80f), speedScale: 1f);
            for (int t = 0; t < 60; t++)
            {
                EinheriExecutionFeedback fb = adapter.Execute(in moveIntent);
                Assert.NotEqual(EinheriIntentStatus.InvalidHandle, fb.Status);
                Assert.NotEqual(EinheriIntentStatus.Unsupported, fb.Status);
                session.Step();
                AssertFinitePose(self);
            }
            Assert.True(self.X > startPos.X + 1.5f, $"Expected {chassisId} to advance toward MoveTo goal (start={startPos.X:F2}, end={self.X:F2}).");

            // Step 3: EngageTarget
            var engageIntent = TacticalIntent.EngageTarget(
                foeHandle,
                new Vector3(foe.X, foe.Y + 1f, foe.Z),
                moveGoal: default,
                desiredRange: 55f,
                firePolicy: EinheriFirePolicy.FireWhenAligned);
            for (int t = 0; t < 20; t++)
            {
                EinheriExecutionFeedback fb = adapter.Execute(in engageIntent);
                Assert.True(fb.Status is EinheriIntentStatus.Accepted or EinheriIntentStatus.InProgress);
                session.Step();
                AssertFinitePose(self);
            }

            // Step 4: OrbitOrFlank
            var orbitIntent = TacticalIntent.OrbitOrFlank(
                foeHandle,
                orbitGoalPosition: default,
                targetAimPosition: new Vector3(foe.X, foe.Y + 1f, foe.Z),
                desiredRange: 50f,
                firePolicy: EinheriFirePolicy.Opportunistic);
            for (int t = 0; t < 15; t++)
            {
                EinheriExecutionFeedback fb = adapter.Execute(in orbitIntent);
                Assert.True(fb.Status is EinheriIntentStatus.Accepted or EinheriIntentStatus.InProgress);
                session.Step();
                AssertFinitePose(self);
            }

            // Step 5: LootNearest
            var lootIntent = TacticalIntent.LootNearest(EinheriLootFilter.Weapon, preferredHandle: RustToDustEinheriAdapter.DropHandleBase + (uint)weaponDrop.Id);
            for (int t = 0; t < 15; t++)
            {
                EinheriExecutionFeedback fb = adapter.Execute(in lootIntent);
                Assert.NotEqual(EinheriIntentStatus.InvalidHandle, fb.Status);
                session.Step();
                AssertFinitePose(self);
            }

            // Step 6: RetreatAndRepair
            var repairIntent = TacticalIntent.RetreatAndRepair(
                new Vector3(repairDrop.X, self.Y, repairDrop.Z),
                repairHandle: RustToDustEinheriAdapter.DropHandleBase + (uint)repairDrop.Id);
            for (int t = 0; t < 15; t++)
            {
                EinheriExecutionFeedback fb = adapter.Execute(in repairIntent);
                Assert.NotEqual(EinheriIntentStatus.Unsupported, fb.Status);
                session.Step();
                AssertFinitePose(self);
            }

            // Step 7: RawOverride
            var rawIntent = TacticalIntent.RawOverride(new EinheriRawInput(
                moveAxis: new Vector3(0.25f, chassisId == "hornet" ? 0.3f : 0f, 0.85f),
                aimDirection: new Vector3(0f, 0f, 1f),
                primaryFire: 1f,
                secondaryFire: 0f,
                actionMask: 0u,
                hasAimDirection: true));
            EinheriExecutionFeedback rawFb = adapter.Execute(in rawIntent);
            Assert.Equal(EinheriIntentStatus.Accepted, rawFb.Status);
            Assert.InRange(self.ThrottleCmd, 0.80f, 0.90f);
            Assert.InRange(self.SteerCmd, 0.20f, 0.30f);
            Assert.True(self.FireCmd);
            session.Step();
            AssertFinitePose(self);
        }

        [Fact]
        public void GoapEinherjarBrain_DrivesRealJackalFor180TicksWithoutNaNOrException()
        {
            using var session = new ArenaSession(
                seed: 7102,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            var foe = session.State.Contenders[1];
            IsolateOthers(session, keepA: 0, keepB: 1);

            session.SetContenderPose(0, -35f, 0f, yaw: MathF.PI * 0.5f);
            session.SetContenderPose(1, 55f, 0f, yaw: -MathF.PI * 0.5f);
            session.SetBotBrain(1, new BaselineBotBrain(disableScavenging: true));

            var adapter = new RustToDustEinheriAdapter(session, 0);
            var goap = new GoapEinherjarBrain();
            goap.Reset(session.State.Seed, actorId: 0u, teamId: self.SquadId);

            Vector3 startPos = new(self.X, self.Y, self.Z);
            float maxDisplacement = 0f;

            for (int tick = 0; tick < 180; tick++)
            {
                EinheriObservation obs = adapter.Observe();
                TacticalIntent intent = goap.Decide(in obs);
                EinheriExecutionFeedback fb = adapter.Execute(in intent);
                Assert.NotEqual(EinheriIntentStatus.Unsupported, fb.Status);

                session.Step();
                AssertFinitePose(self);

                float disp = Vector3.Distance(startPos, new Vector3(self.X, self.Y, self.Z));
                if (disp > maxDisplacement)
                {
                    maxDisplacement = disp;
                }
            }

            Assert.True(maxDisplacement > 2.0f, $"Expected GoapEinherjarBrain to maneuver Jackal over 180 ticks, maxDisplacement={maxDisplacement:F2}m.");
        }

        [Fact]
        public void EstimateAffordance_AndStructuredBlockerFeedback_AreAccurate()
        {
            using var session = new ArenaSession(
                seed: 7103,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var box = session.State.ArenaCoverBoxes.First(b => b.HalfY >= 2.5f && b.HalfX >= 2.0f && b.HalfZ >= 2.0f);
            var self = session.State.Contenders[0];
            var foe = session.State.Contenders[1];
            IsolateOthers(session, keepA: 0, keepB: 1);
            ClearGroundDrops(session);

            // Place Jackal facing straight into the static bunker wall at close range
            float startZ = box.Z - box.HalfZ - self.Grid.Spec.HalfLength - 1.5f;
            session.SetContenderPose(0, box.X, startZ, yaw: 0f);
            session.SetContenderPose(1, box.X + 80f, startZ, yaw: -MathF.PI * 0.5f);
            session.SetBotBrain(1, new PassiveBotBrain());

            var adapter = new RustToDustEinheriAdapter(session, 0);

            // Affordance checks
            EinheriAffordanceEstimate rawEst = adapter.EstimateAffordance(TacticalIntent.RawOverride(EinheriRawInput.None));
            Assert.Equal(1f, rawEst.Confidence);

            EinheriAffordanceEstimate invalidEngage = adapter.EstimateAffordance(
                TacticalIntent.EngageTarget(targetHandle: 999_999UL, aimPosition: Vector3.Zero, moveGoal: Vector3.Zero));
            Assert.False(invalidEngage.IsExecutable);
            Assert.Equal(EinheriFailureReason.InvalidTarget, invalidEngage.Reason);

            EinheriAffordanceEstimate outOfBoundsMove = adapter.EstimateAffordance(
                TacticalIntent.MoveTo(new Vector3(5000f, 0f, 5000f)));
            Assert.False(outOfBoundsMove.IsExecutable);
            Assert.Equal(EinheriFailureReason.Unreachable, outOfBoundsMove.Reason);

            ulong validFoeHandle = TargetStableIds.ForContender(1);
            EinheriAffordanceEstimate validEngage = adapter.EstimateAffordance(
                TacticalIntent.EngageTarget(validFoeHandle, new Vector3(foe.X, foe.Y + 1f, foe.Z), default));
            Assert.True(validEngage.IsExecutable);
            Assert.True(validEngage.Confidence > 0.5f);

            // Drive directly into the static bunker until structured blocker feedback fires
            var ramWallIntent = TacticalIntent.MoveTo(new Vector3(box.X, self.Y, box.Z + box.HalfZ + 20f));
            bool observedBlocked = false;
            EinheriExecutionFeedback blockedFeedback = default;

            for (int t = 0; t < 110; t++)
            {
                EinheriExecutionFeedback fb = adapter.Execute(in ramWallIntent);
                if (fb.Status == EinheriIntentStatus.Blocked)
                {
                    observedBlocked = true;
                    blockedFeedback = fb;
                    break;
                }
                session.Step();
            }

            Assert.True(observedBlocked, "Expected driving into static bunker box to emit EinheriIntentStatus.Blocked feedback.");
            Assert.Equal(EinheriFailureReason.Obstructed, blockedFeedback.FailureReason);
            Assert.True(blockedFeedback.BlockerDirection.LengthSquared() > 0.5f, "Expected normalized BlockerDirection vector.");
            Assert.True(blockedFeedback.BlockerDistanceM >= 0f, "Expected non-negative BlockerDistanceM.");

            // Verify next Observe() surfaces the exact structured blocker feedback
            EinheriObservation postBlockObs = adapter.Observe();
            Assert.Equal(EinheriIntentStatus.Blocked, postBlockObs.LastFeedback.Status);
            Assert.Equal(blockedFeedback.BlockerDirection, postBlockObs.LastFeedback.BlockerDirection);
            Assert.Equal(blockedFeedback.BlockerHandle, postBlockObs.LastFeedback.BlockerHandle);
        }
    }
}
