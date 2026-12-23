using System;
using System.Linq;
using System.Numerics;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.Core.Bots;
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
        public void SmartObjectOntology_RegistersCanonicalAffordancesAndSasTransitions()
        {
            SmartObjectOntology ontology = RustToDustAffordances.Ontology;
            Assert.NotNull(ontology);
            Assert.Equal(5, ontology.AffordanceCount);

            Assert.True(ontology.TryResolveAffordanceWireName("loot", out AffordanceHandle lootHandle));
            Assert.True(ontology.TryResolveAffordanceWireName("repair", out AffordanceHandle repairHandle));
            Assert.True(ontology.TryResolveAffordanceWireName("score_goal", out AffordanceHandle goalHandle));
            Assert.True(ontology.TryResolveAffordanceWireName("breach_wall", out AffordanceHandle breachHandle));
            Assert.True(ontology.TryResolveAffordanceWireName("hold_ring", out AffordanceHandle ringHandle));

            Assert.Equal((AffordanceHandle)RustToDustAffordances.Loot, lootHandle);
            Assert.Equal((AffordanceHandle)RustToDustAffordances.Repair, repairHandle);
            Assert.Equal((AffordanceHandle)RustToDustAffordances.ScoreGoal, goalHandle);
            Assert.Equal((AffordanceHandle)RustToDustAffordances.BreachWall, breachHandle);
            Assert.Equal((AffordanceHandle)RustToDustAffordances.HoldRing, ringHandle);

            // BreachableWall: Intact implies BlocksNavigation | BlocksLineOfSight; BreachWall transitions Intact -> Breached and clears BlocksNavigation.
            SmartObjectSnapshot intactWall = RustToDustAffordances.IntactWallSnapshot;
            Assert.Equal(
                SmartObjectWorldEffects.BlocksNavigation | SmartObjectWorldEffects.BlocksLineOfSight,
                ontology.GetWorldEffects(intactWall));
            Assert.True(ontology.CanExecute(intactWall, RustToDustAffordances.BreachWall, EinheriCapabilities.StandardGround, default, out _));
            Assert.False(ontology.CanExecute(intactWall, RustToDustAffordances.BreachWall, EinheriCapabilities.InteractObjective, default, out EinheriFailureReason capReason));
            Assert.Equal(EinheriFailureReason.UnsupportedCapability, capReason);

            Span<AffordanceHandle> plan = stackalloc AffordanceHandle[4];
            Assert.True(ontology.TryPlanClearEffect(
                intactWall,
                SmartObjectWorldEffects.BlocksNavigation,
                EinheriCapabilities.StandardGround,
                default,
                plan,
                out int planLen));
            Assert.Equal(1, planLen);
            Assert.Equal((AffordanceHandle)RustToDustAffordances.BreachWall, plan[0]);

            SmartObjectSnapshot breachedWall = intactWall.With(RustToDustAffordances.WallIntegrityVar.Set(WallIntegrity.Breached));
            Assert.Equal(RustToDustAffordances.BreachedWallSnapshot, breachedWall);
            Assert.Equal(SmartObjectWorldEffects.None, ontology.GetWorldEffects(breachedWall));
            Assert.False(ontology.CanExecute(breachedWall, RustToDustAffordances.BreachWall, EinheriCapabilities.StandardGround, default, out EinheriFailureReason breachedReason));
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, breachedReason);

            // GroundDrop: Repair advertises both loot & repair; Salvage advertises only loot.
            var repairAffs = new System.Collections.Generic.List<string>();
            ontology.GetAvailableAffordanceNames(RustToDustAffordances.RepairDropSnapshot, EinheriCapabilities.StandardGround, default, repairAffs);
            Assert.Equal(new[] { "loot", "repair" }, repairAffs);

            var salvageAffs = new System.Collections.Generic.List<string>();
            ontology.GetAvailableAffordanceNames(RustToDustAffordances.SalvageDropSnapshot, EinheriCapabilities.StandardGround, default, salvageAffs);
            Assert.Equal(new[] { "loot" }, salvageAffs);
            Assert.False(ontology.CanExecute(RustToDustAffordances.SalvageDropSnapshot, RustToDustAffordances.Repair, EinheriCapabilities.StandardGround, default, out EinheriFailureReason repairReason));
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, repairReason);

            // Football & Ring 0-var archetypes.
            var footballAffs = new System.Collections.Generic.List<string>();
            ontology.GetAvailableAffordanceNames(RustToDustAffordances.FootballSnapshot, EinheriCapabilities.StandardGround, default, footballAffs);
            Assert.Equal(new[] { "score_goal" }, footballAffs);

            var ringAffs = new System.Collections.Generic.List<string>();
            ontology.GetAvailableAffordanceNames(RustToDustAffordances.RingSnapshot, EinheriCapabilities.StandardGround, default, ringAffs);
            Assert.Equal(new[] { "hold_ring" }, ringAffs);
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
            Assert.Equal(adapter.Capabilities, obs0.Self.Capabilities);
            Assert.Same(RustToDustAffordances.Ontology, obs0.Ontology);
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
                    Assert.Equal(RustToDustAffordances.SalvageDropSnapshot, c.SmartObject);
                    Assert.True(obs0.Ontology!.CanExecute(c.SmartObject, RustToDustAffordances.Loot, obs0.Self.Capabilities, obs0.Self.ActorTags, out _));
                    Assert.False(obs0.Ontology!.CanExecute(c.SmartObject, RustToDustAffordances.Repair, obs0.Self.Capabilities, obs0.Self.ActorTags, out _));
                }
                else if (c.HandleId == RustToDustEinheriAdapter.DropHandleBase + (uint)repairDrop.Id)
                {
                    sawRepair = true;
                    Assert.Equal(EinheriContactKind.RepairPickup, c.Kind);
                    Assert.Equal(RustToDustAffordances.RepairDropSnapshot, c.SmartObject);
                    Assert.True(obs0.Ontology!.CanExecute(c.SmartObject, RustToDustAffordances.Loot, obs0.Self.Capabilities, obs0.Self.ActorTags, out _));
                    Assert.True(obs0.Ontology!.CanExecute(c.SmartObject, RustToDustAffordances.Repair, obs0.Self.Capabilities, obs0.Self.ActorTags, out _));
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
                Assert.True(adapter.HasActiveAimTarget);
                Assert.True(float.IsFinite(adapter.LastAimWorldPos.X) &&
                            float.IsFinite(adapter.LastAimWorldPos.Y) &&
                            float.IsFinite(adapter.LastAimWorldPos.Z));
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
            Assert.False(adapter.HasActiveAimTarget);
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

        private sealed class CountingHoldBrain : IBotBrain
        {
            public string Id => "test_counting_hold";
            public int DecideCalls { get; private set; }

            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
            {
                DecideCalls = 0;
            }

            public BotDecision Decide(in BotObservation obs)
            {
                DecideCalls++;
                return new BotDecision(
                    Throttle: -0.6f,
                    Steer: 0.4f,
                    AimWorldX: obs.Self.Position.X,
                    AimWorldZ: obs.Self.Position.Z + 20f,
                    Fire: false);
            }
        }

        [Fact]
        public void ExternalControl_PreventsDoubleDrive_AndReleasesCleanlyOnDisposeAndSetHumanSlot()
        {
            // Part A: AI slot — internal bot brain must not run while external control is held, and resumes after Dispose()
            using (var aiSession = new ArenaSession(
                seed: 7104,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false))
            {
                IsolateOthers(aiSession, keepA: 0);
                var spyAi = new CountingHoldBrain();
                aiSession.SetBotBrain(0, spyAi);

                var adapter = new RustToDustEinheriAdapter(aiSession, 0);
                Assert.True(adapter.HasExternalControl);

                var forwardOverride = TacticalIntent.RawOverride(new EinheriRawInput(new Vector3(0f, 0f, 0.75f)));
                adapter.Execute(in forwardOverride);
                aiSession.Step();

                Assert.Equal(0, spyAi.DecideCalls);
                Assert.InRange(aiSession.State.Contenders[0].ThrottleCmd, 0.70f, 0.80f);

                // Release via Dispose (and confirm idempotent ReleaseControl)
                adapter.Dispose();
                adapter.ReleaseControl();
                adapter.Dispose();
                Assert.False(adapter.HasExternalControl);

                aiSession.Step();
                Assert.Equal(1, spyAi.DecideCalls);
                Assert.InRange(aiSession.State.Contenders[0].ThrottleCmd, -0.65f, -0.55f);
            }

            // Part B: Human slot — human input must not clobber adapter while held, and SetHumanSlot clears external control
            using (var humanSession = new ArenaSession(
                seed: 7105,
                ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false))
            {
                IsolateOthers(humanSession, keepA: 0);
                using var adapter = new RustToDustEinheriAdapter(humanSession, 0);
                Assert.True(adapter.HasExternalControl);

                var adapterDrive = TacticalIntent.RawOverride(new EinheriRawInput(new Vector3(0f, 0f, 0.80f)));
                adapter.Execute(in adapterDrive);
                humanSession.SetHumanInput(0, new PlayerInput(-1f, 0.5f, 0f, 20f, false, false, false));
                humanSession.Step();

                Assert.InRange(humanSession.State.Contenders[0].ThrottleCmd, 0.75f, 0.85f);

                // SetHumanSlot releases external control cleanly
                humanSession.SetHumanSlot(0, true);
                humanSession.SetHumanInput(0, new PlayerInput(-1f, 0.5f, 0f, 20f, false, false, false));
                humanSession.Step();

                Assert.InRange(humanSession.State.Contenders[0].ThrottleCmd, -1.01f, -0.95f);
            }
        }

        [Fact]
        public void Execute_SanitizesNonFiniteSpeedScaleAndRawAxes()
        {
            using var session = new ArenaSession(
                seed: 7106,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            IsolateOthers(session, keepA: 0);
            session.SetContenderPose(0, -15f, 80f, yaw: 0f);
            using var adapter = new RustToDustEinheriAdapter(session, 0);

            var nanMove = new TacticalIntent(
                TacticalIntentKind.MoveTo,
                targetPosition: new Vector3(-15f, 0f, 110f),
                speedScale: float.NaN);
            adapter.Execute(in nanMove);
            session.Step();
            AssertFinitePose(session.State.Contenders[0]);
            Assert.True(float.IsFinite(session.State.Contenders[0].ThrottleCmd));

            var nanRaw = TacticalIntent.RawOverride(new EinheriRawInput(
                moveAxis: new Vector3(float.NaN, float.PositiveInfinity, float.NegativeInfinity)));
            adapter.Execute(in nanRaw);
            Assert.Equal(0f, session.State.Contenders[0].ThrottleCmd);
            Assert.Equal(0f, session.State.Contenders[0].SteerCmd);
            Assert.Equal(0f, session.State.Contenders[0].VerticalThrottleCmd);
            session.Step();
            AssertFinitePose(session.State.Contenders[0]);
        }

        [Fact]
        public void LootNearest_EnforcesFilterWithPreferredHandle_AndNeverDowngradesOrPingPongsOnChassis()
        {
            using var session = new ArenaSession(
                seed: 7107,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0);
            ClearGroundDrops(session);

            // Put contender 0 in a Ferret chassis
            session.SetContenderPose(0, 0f, 80f, yaw: 0f);
            session.State.SpawnChassisDrop(0f, 80f, Catalog.Ferret, isContested: true);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            Assert.Equal(Catalog.Ferret.Id, self.Grid.Spec.Id);

            // Clear the discarded Jackal drop, then spawn:
            // 1) A dead/wrecked Jackal chassis drop right next to self (2m away)
            // 2) A wrecked Ferret chassis drop right next to self (2.5m away)
            // 3) A weapon module drop 25m away
            ClearGroundDrops(session);
            var deadJackal = session.State.SpawnChassisDrop(2f, 80f, Catalog.Jackal, isContested: false, isSalvagedWreck: true);
            var deadFerret = session.State.SpawnChassisDrop(-2.5f, 80f, Catalog.Ferret, isContested: false, isSalvagedWreck: true);
            var autocannon = session.State.SpawnModuleDrop(0f, 105f, Catalog.Autocannon);

            using var adapter = new RustToDustEinheriAdapter(session, 0);

            // A. preferredHandle pointing to a Jackal chassis drop must NOT bypass EinheriLootFilter.Weapon
            var weaponLootWithWrongHandle = TacticalIntent.LootNearest(
                EinheriLootFilter.Weapon,
                preferredHandle: RustToDustEinheriAdapter.DropHandleBase + (uint)deadJackal.Id);
            EinheriExecutionFeedback fbWeapon = adapter.Execute(in weaponLootWithWrongHandle);
            Assert.NotEqual(EinheriIntentStatus.Blocked, fbWeapon.Status);
            Assert.False(self.HoldChassisSwapCmd);
            // Must steer toward the weapon drop at Z=105 rather than staying on top of Jackal at Z=80
            Assert.True(self.ThrottleCmd > 0f);

            // B. LootNearest(Any) or LootNearest(ChassisOrHull) targeting dead Jackal or same-tier Ferret must NEVER hold ChassisSwap or downgrade
            var anyLootWithJackalHandle = TacticalIntent.LootNearest(
                EinheriLootFilter.Any,
                preferredHandle: RustToDustEinheriAdapter.DropHandleBase + (uint)deadJackal.Id);
            for (int t = 0; t < 30; t++)
            {
                adapter.Execute(in anyLootWithJackalHandle);
                Assert.False(self.HoldChassisSwapCmd);
                session.Step();
            }
            Assert.Equal(Catalog.Ferret.Id, self.Grid.Spec.Id);

            var chassisOnlyWithFerretWreck = TacticalIntent.LootNearest(
                EinheriLootFilter.ChassisOrHull,
                preferredHandle: RustToDustEinheriAdapter.DropHandleBase + (uint)deadFerret.Id);
            for (int t = 0; t < 30; t++)
            {
                EinheriExecutionFeedback fbChassis = adapter.Execute(in chassisOnlyWithFerretWreck);
                Assert.False(self.HoldChassisSwapCmd);
                Assert.Equal(EinheriIntentStatus.Blocked, fbChassis.Status);
                session.Step();
            }
            Assert.Equal(Catalog.Ferret.Id, self.Grid.Spec.Id);
            Assert.False(autocannon.PickedUp);
        }

        [Fact]
        public void LootNearest_ChassisFilter_DoesNotCircleSameTierWreck_ReturnsTerminalInvalidTarget()
        {
            using var session = new ArenaSession(
                seed: 7109,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0);
            ClearGroundDrops(session);

            session.SetContenderPose(0, 0f, 80f, yaw: 0f);
            var sameTierJackalWreck = session.State.SpawnChassisDrop(
                15f,
                80f,
                Catalog.Jackal,
                isContested: false,
                isSalvagedWreck: true);

            using var adapter = new RustToDustEinheriAdapter(session, 0);

            // Observe() must not tag a same-tier wreck as ChassisOrHull or give it positive ValueScore
            EinheriObservation obs = adapter.Observe();
            ulong wreckHandle = RustToDustEinheriAdapter.DropHandleBase + (uint)sameTierJackalWreck.Id;
            for (int i = 0; i < obs.Contacts.Length; i++)
            {
                EinheriContact c = obs.Contacts[i];
                Assert.NotEqual(EinheriLootFilter.ChassisOrHull, c.LootCategory & EinheriLootFilter.ChassisOrHull);
                if (c.HandleId == wreckHandle)
                {
                    Assert.NotEqual(EinheriLootFilter.ChassisOrHull, c.LootCategory);
                    Assert.True(c.ValueScore <= 0f, $"Expected non-upgrade chassis drop to have ValueScore <= 0, got {c.ValueScore}.");
                }
            }

            // Execute(LootNearest(ChassisOrHull, fallbackPosition)) must return terminal Blocked/InvalidTarget
            // instead of driving to fallbackPosition and circling the crater
            var chassisLootWithFallback = TacticalIntent.LootNearest(
                EinheriLootFilter.ChassisOrHull,
                fallbackPosition: new Vector3(15f, self.Y, 80f));

            float startX = self.X;
            for (int t = 0; t < 15; t++)
            {
                EinheriExecutionFeedback fb = adapter.Execute(in chassisLootWithFallback);
                Assert.Equal(EinheriIntentStatus.Blocked, fb.Status);
                Assert.Equal(EinheriFailureReason.InvalidTarget, fb.FailureReason);
                Assert.True(fb.IsTerminal);
                Assert.False(self.HoldChassisSwapCmd);
                Assert.Equal(0f, self.ThrottleCmd);
                Assert.True(self.BrakeCmd);
                Assert.False(adapter.HasActiveAimTarget);
                session.Step();
            }

            Assert.True(MathF.Abs(self.X - startX) < 1.0f, $"Expected contender not to drive toward crater fallback (startX={startX:F2}, endX={self.X:F2}).");
        }

        [Fact]
        public void RetreatAndRepair_DoesNotHoldStationaryUnderEnemyLosOrRecentHits_AndTriggersMobileRepairPatch()
        {
            using var session = new ArenaSession(
                seed: 7108,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0, keepB: 1);
            ClearGroundDrops(session);

            // Place self at (0, 80) and visible enemy at (120, 80) with clear LOS within <= 260m
            session.SetContenderPose(0, 0f, 80f, yaw: -MathF.PI * 0.5f);
            session.SetContenderPose(1, 120f, 80f, yaw: -MathF.PI * 0.5f);
            session.SetBotBrain(1, new PassiveBotBrain());

            // Damage self below 0.75 health_ratio and give 1 Nanokit + 0 RepairPatches first
            self.Grid.ApplyReplicatedCoreHp(self.Grid.MaxCoreHp * 0.55f);
            self.StoredNanokits = 1;
            self.StoredRepairPatches = 0;

            using var adapter = new RustToDustEinheriAdapter(session, 0);
            var retreatIntent = TacticalIntent.RetreatAndRepair(new Vector3(-120f, self.Y, 80f));

            // Under enemy LOS within 260m: must NOT brake/hold stationary for Nanokit
            adapter.Execute(in retreatIntent);
            Assert.False(self.BrakeCmd);
            Assert.NotEqual(FieldRepairKind.InstantCoreKit, self.RepairChannelKind);
            Assert.True(MathF.Abs(self.ThrottleCmd) > 0.1f);

            // Now give a mobile Field Repair Patch and verify it triggers while moving under fire!
            self.StoredRepairPatches = 1;
            adapter.Execute(in retreatIntent);
            Assert.False(self.BrakeCmd);
            Assert.Equal(FieldRepairKind.SlowPatch, self.RepairChannelKind);
            Assert.True(MathF.Abs(self.ThrottleCmd) > 0.1f);

            // Clear patch channel/HoT and test recent-hit suppression even when enemy is > 260m away
            self.RepairChannelKind = FieldRepairKind.None;
            self.RepairChannelElapsedSec = 0f;
            self.StoredRepairPatches = 0;
            self.ActiveHoTKind = FieldRepairKind.None;
            self.ActiveHoTRemainingSec = 0f;
            session.SetContenderPose(1, 450f, 80f, yaw: -MathF.PI * 0.5f);
            self.IncomingDamage.Record(
                timestamp: session.State.Time,
                sourceKind: DamageSourceKind.Contender,
                sourceEntityId: 1,
                sourceName: "Foe",
                sourceChassisId: "jackal",
                sourceChassisName: "Jackal",
                weaponId: "autocannon",
                weaponName: "Autocannon",
                armorDamage: 0f,
                coreDamage: 15f,
                distanceMeters: 120f);

            adapter.Execute(in retreatIntent);
            Assert.False(self.BrakeCmd);
            Assert.NotEqual(FieldRepairKind.InstantCoreKit, self.RepairChannelKind);
        }

        [Fact]
        public void DisplacementStall_WallPinAndJitterEmitBlockedWithinTwoSeconds_AndProgressDoesNotFalseFire()
        {
            using var session = new ArenaSession(
                seed: 7110,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var box = session.State.ArenaCoverBoxes.First(b => b.HalfY >= 2.5f && b.HalfX >= 2.0f && b.HalfZ >= 2.0f);
            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0);
            ClearGroundDrops(session);

            // Swap slot 0 to Spectre walker
            float wallFrontZ = box.Z - box.HalfZ - Catalog.Spectre.HalfLength - 0.8f;
            session.SetContenderPose(0, box.X, wallFrontZ, yaw: 0f);
            session.State.SpawnChassisDrop(box.X, wallFrontZ, Catalog.Spectre, isContested: true);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            Assert.Equal(Catalog.Spectre.Id, self.Grid.Spec.Id);

            // 1. Spectre pinned against wall with contact jitter bouncing Speed 0.65-1.85 m/s fires Blocked(Obstructed) <= 2.0s and escalates terminal <= 5.5s.
            using (var wallAdapter = new RustToDustEinheriAdapter(session, 0))
            {
                var ramWall = TacticalIntent.MoveTo(new Vector3(box.X, self.Y, box.Z + box.HalfZ + 20f));
                int firstBlockedTick = -1;
                int terminalTick = -1;
                EinheriExecutionFeedback blockedFb = default;

                for (int t = 0; t < 330; t++)
                {
                    self.X = box.X;
                    self.Z = wallFrontZ + 0.25f * MathF.Sin(t * 0.7f);
                    self.Speed = (t & 1) == 0 ? 0.65f : 1.85f;

                    wallAdapter.Execute(in ramWall);
                    EinheriExecutionFeedback fb = wallAdapter.Observe().LastFeedback;
                    if (firstBlockedTick < 0 && fb.Status == EinheriIntentStatus.Blocked)
                    {
                        firstBlockedTick = t;
                        blockedFb = fb;
                    }
                    if (terminalTick < 0 && fb.Status == EinheriIntentStatus.Blocked && fb.IsTerminal)
                    {
                        terminalTick = t;
                        break;
                    }
                    session.Step();
                }

                Assert.InRange(firstBlockedTick, 0, 120);
                Assert.Equal(EinheriFailureReason.Obstructed, blockedFb.FailureReason);
                Assert.InRange(terminalTick, firstBlockedTick, 329);
            }

            // 2. Oscillating within < 1.0m at > 1.1 m/s instantaneous speed (with goalDist <= 9m so _nav.IsRecovering stays false) fires Blocked(Obstructed) <= 2.0s.
            session.SetContenderPose(0, 0f, 80f, yaw: 0f);
            using (var jitterAdapter = new RustToDustEinheriAdapter(session, 0))
            {
                var shortMove = TacticalIntent.MoveTo(new Vector3(0f, self.Y, 86f));
                int jitterBlockedTick = -1;
                EinheriExecutionFeedback jitterFb = default;

                for (int t = 0; t < 120; t++)
                {
                    self.X = 0f;
                    self.Z = 80f + 0.35f * MathF.Sin(t * 0.5f);
                    self.Speed = 1.65f;

                    jitterAdapter.Execute(in shortMove);
                    EinheriExecutionFeedback fb = jitterAdapter.Observe().LastFeedback;
                    if (fb.Status == EinheriIntentStatus.Blocked)
                    {
                        jitterBlockedTick = t;
                        jitterFb = fb;
                        break;
                    }
                    session.Step();
                }

                Assert.InRange(jitterBlockedTick, 0, 119);
                Assert.Equal(EinheriFailureReason.Obstructed, jitterFb.FailureReason);
            }

            // 3. Making >= 1.5m net progress per 1.5s in open Desert does NOT false-fire Blocked.
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);
            using (var openAdapter = new RustToDustEinheriAdapter(session, 0))
            {
                var clearMove = TacticalIntent.MoveTo(new Vector3(45f, self.Y, 80f));
                float startX = self.X;

                for (int t = 0; t < 180; t++)
                {
                    openAdapter.Execute(in clearMove);
                    EinheriExecutionFeedback fb = openAdapter.Observe().LastFeedback;
                    Assert.NotEqual(EinheriIntentStatus.Blocked, fb.Status);
                    session.Step();
                }

                Assert.True(self.X > startX + 10f, $"Expected Spectre to advance cleanly in open Desert (startX={startX:F2}, endX={self.X:F2}).");
            }

            // 4. VTOL strafing laterally (Steer-dominant, Throttle ~ 0) while pinned within < 1.0m fires Blocked(Obstructed) <= 2.0s.
            session.SetContenderPose(0, 0f, 80f, yaw: 0f);
            session.State.SpawnChassisDrop(0f, 80f, Catalog.Hornet, isContested: true);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            session.SetContenderPose(0, 0f, 80f, yaw: 0f, vtolHoverAgl: 18f);
            session.SetContenderPose(1, 0f, 180f, yaw: MathF.PI);
            session.SetBotBrain(1, new PassiveBotBrain());

            using (var strafeAdapter = new RustToDustEinheriAdapter(session, 0))
            {
                ulong foeHandle = TargetStableIds.ForContender(1);
                var lateralStrafe = TacticalIntent.OrbitOrFlank(
                    foeHandle,
                    orbitGoalPosition: new Vector3(7.5f, self.Y, 80f),
                    targetAimPosition: new Vector3(0f, self.Y, 180f),
                    desiredRange: 50f,
                    firePolicy: EinheriFirePolicy.HoldFire);
                int strafeBlockedTick = -1;
                EinheriExecutionFeedback strafeFb = default;

                for (int t = 0; t < 120; t++)
                {
                    self.X = 0.25f * MathF.Sin(t * 0.5f);
                    self.Z = 80f;
                    self.Speed = 1.50f;

                    strafeAdapter.Execute(in lateralStrafe);
                    Assert.True(MathF.Abs(self.SteerCmd) > 0.25f, $"Expected lateral VTOL |SteerCmd| > 0.25, got {self.SteerCmd:F2}.");
                    Assert.True(MathF.Abs(self.ThrottleCmd) <= 0.25f, $"Expected lateral VTOL |ThrottleCmd| <= 0.25, got {self.ThrottleCmd:F2}.");
                    EinheriExecutionFeedback fb = strafeAdapter.Observe().LastFeedback;
                    if (fb.Status == EinheriIntentStatus.Blocked)
                    {
                        strafeBlockedTick = t;
                        strafeFb = fb;
                        break;
                    }
                    session.Step();
                }

                Assert.InRange(strafeBlockedTick, 0, 119);
                Assert.Equal(EinheriFailureReason.Obstructed, strafeFb.FailureReason);
            }
        }

        [Fact]
        public void PivotInPlace_AndCombatStandoffHold_DoNotFalseFireBlocked()
        {
            using var session = new ArenaSession(
                seed: 7101,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0, keepB: 1);
            ClearGroundDrops(session);

            // Swap slot 0 to Spectre walker on the flat unobstructed Z=80 strip
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);
            session.State.SpawnChassisDrop(-15f, 80f, Catalog.Spectre, isContested: true);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            Assert.Equal(Catalog.Spectre.Id, self.Grid.Spec.Id);

            // 1. Ground/walker pivoting in place (|Throttle| <= 0.25, |Steer| > 0.25, !Brake) for > 2.5s must NOT emit Blocked(Obstructed).
            using (var pivotAdapter = new RustToDustEinheriAdapter(session, 0))
            {
                for (int t = 0; t < 160; t++)
                {
                    self.X = -15f;
                    self.Z = 80f;
                    self.Speed = 0f;

                    float turnGoalYaw = self.Yaw + 0.6f;
                    var slowPivot = TacticalIntent.MoveTo(
                        new Vector3(self.X + MathF.Sin(turnGoalYaw) * 8f, self.Y, self.Z + MathF.Cos(turnGoalYaw) * 8f),
                        speedScale: 0.20f);

                    pivotAdapter.Execute(in slowPivot);
                    Assert.False(self.BrakeCmd);
                    Assert.True(MathF.Abs(self.ThrottleCmd) <= 0.25f, $"Expected low |ThrottleCmd| <= 0.25 while pivoting, got {self.ThrottleCmd:F2}.");
                    Assert.True(MathF.Abs(self.SteerCmd) > 0.25f, $"Expected active |SteerCmd| > 0.25 while pivoting, got {self.SteerCmd:F2}.");

                    EinheriExecutionFeedback fb = pivotAdapter.Observe().LastFeedback;
                    Assert.NotEqual(EinheriIntentStatus.Blocked, fb.Status);
                    session.Step();
                }
            }

            // 2. EngageTarget holding within <= 4.0m of its moveGoal standoff point for > 2.5s must NOT emit Blocked(Obstructed).
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);
            session.SetContenderPose(1, 25f, 80f, yaw: -MathF.PI * 0.5f);
            session.SetBotBrain(1, new PassiveBotBrain());
            ulong foeHandle = TargetStableIds.ForContender(1);

            using (var engageAdapter = new RustToDustEinheriAdapter(session, 0))
            {
                var engageHold = TacticalIntent.EngageTarget(
                    foeHandle,
                    aimPosition: new Vector3(25f, self.Y + 1f, 80f),
                    moveGoal: new Vector3(-13f, self.Y, 80f),
                    desiredRange: 40f,
                    firePolicy: EinheriFirePolicy.HoldFire);

                for (int t = 0; t < 160; t++)
                {
                    self.X = -15f;
                    self.Z = 80f;
                    self.Speed = 0f;

                    engageAdapter.Execute(in engageHold);
                    EinheriExecutionFeedback fb = engageAdapter.Observe().LastFeedback;
                    Assert.True(fb.Status is EinheriIntentStatus.Accepted or EinheriIntentStatus.InProgress, $"Expected Accepted/InProgress at EngageTarget standoff, got {fb.Status} ({fb.FailureReason}).");
                    Assert.Equal(EinheriFailureReason.None, fb.FailureReason);
                    session.Step();
                }
            }

            // 3. AttackStructure holding within <= 4.0m of its standoff point for > 2.5s must NOT emit Blocked(Obstructed).
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);
            using (var structAdapter = new RustToDustEinheriAdapter(session, 0))
            {
                var attackStructHold = new TacticalIntent(
                    TacticalIntentKind.AttackStructure,
                    targetHandle: 0UL,
                    targetPosition: new Vector3(15f, self.Y, 80f),
                    secondaryPosition: new Vector3(-12.5f, self.Y, 80f),
                    firePolicy: EinheriFirePolicy.HoldFire);

                for (int t = 0; t < 160; t++)
                {
                    self.X = -15f;
                    self.Z = 80f;
                    self.Speed = 0f;

                    structAdapter.Execute(in attackStructHold);
                    EinheriExecutionFeedback fb = structAdapter.Observe().LastFeedback;
                    Assert.True(fb.Status is EinheriIntentStatus.Accepted or EinheriIntentStatus.InProgress, $"Expected Accepted/InProgress at AttackStructure standoff, got {fb.Status} ({fb.FailureReason}).");
                    Assert.Equal(EinheriFailureReason.None, fb.FailureReason);
                    session.Step();
                }
            }
        }

        [Fact]
        public void CarriedRepairKits_SlowPatchAndInstantCoreKit_ActivateAndHealOnSlot0ThroughLocalArenaSession()
        {
            using var localSession = new LocalArenaSession(
                seed: 7109,
                mapKind: ArenaMapKind.Desert,
                skipInitialDrop: true);

            ArenaSession session = localSession.Inner;
            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0);
            ClearGroundDrops(session);
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);

            using var adapter = new RustToDustEinheriAdapter(session, 0);
            var emptyHumanInput = new PlayerInput(0f, 0f, 0f, 0f, false, false, false);

            // Part A: Carried SlowPatch activates and heals even during a non-repair MoveTo intent
            // while LocalArenaSession.SubmitLocalInput is called with empty input right after Execute (Main.cs order).
            self.Grid.ApplyReplicatedCoreHp(self.Grid.MaxCoreHp * 0.50f);
            float hpBeforePatch = self.Grid.CoreHp;
            self.StoredRepairPatches = 1;
            self.StoredNanokits = 0;
            self.ActiveHoTKind = FieldRepairKind.None;
            self.ActiveHoTRemainingSec = 0f;

            var moveIntent = TacticalIntent.MoveTo(new Vector3(45f, self.Y, 80f), speedScale: 1f);
            bool sawPatchHoT = false;
            for (int t = 0; t < 90; t++)
            {
                adapter.Execute(in moveIntent);
                localSession.SubmitLocalInput(in emptyHumanInput, isPhysicsTick: true);
                if (self.ActiveHoTKind == FieldRepairKind.SlowPatch && self.ActiveHoTRemainingSec > 0f)
                {
                    sawPatchHoT = true;
                }
            }

            Assert.Equal((byte)0, self.StoredRepairPatches);
            Assert.True(sawPatchHoT, "Expected carried FieldRepairKind.SlowPatch to complete its 0.5s channel and start HoT.");
            Assert.True(self.Grid.CoreHp > hpBeforePatch + 1.0f, $"Expected SlowPatch to heal core HP (before={hpBeforePatch:F1}, after={self.Grid.CoreHp:F1}).");

            // Part B: Carried InstantCoreKit activates and heals out-of-combat even when intent is MoveTo (not RetreatAndRepair).
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);
            self.Grid.ApplyReplicatedCoreHp(self.Grid.MaxCoreHp * 0.45f);
            float hpBeforeNano = self.Grid.CoreHp;
            self.StoredRepairPatches = 0;
            self.StoredNanokits = 1;
            self.ActiveHoTKind = FieldRepairKind.None;
            self.ActiveHoTRemainingSec = 0f;
            self.RepairChannelKind = FieldRepairKind.None;
            self.RepairChannelElapsedSec = 0f;

            bool sawNanoHoT = false;
            for (int t = 0; t < 200; t++)
            {
                adapter.Execute(in moveIntent);
                localSession.SubmitLocalInput(in emptyHumanInput, isPhysicsTick: true);
                if (self.ActiveHoTKind == FieldRepairKind.InstantCoreKit && self.ActiveHoTRemainingSec > 0f)
                {
                    sawNanoHoT = true;
                }
            }

            Assert.Equal((byte)0, self.StoredNanokits);
            Assert.True(sawNanoHoT, "Expected carried FieldRepairKind.InstantCoreKit to brake, channel 2.0s, and activate HoT.");
            Assert.True(self.Grid.CoreHp > hpBeforeNano + 1.0f, $"Expected InstantCoreKit to heal core HP (before={hpBeforeNano:F1}, after={self.Grid.CoreHp:F1}).");
        }

        [Fact]
        public void LootNearest_NonChassisDropNextToChassisWreck_DoesNotAutoSwapChassis()
        {
            using var session = new ArenaSession(
                seed: 7110,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0);
            ClearGroundDrops(session);

            // Start in Kestrel (light walker)
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);
            session.State.SpawnChassisDrop(-15f, 80f, Catalog.Kestrel, isContested: true);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            Assert.Equal(Catalog.Kestrel.Id, self.Grid.Spec.Id);
            ClearGroundDrops(session);

            // Spawn a higher-tier Mule chassis wreck right next to a module drop (mirrors run4c state_0014).
            ModuleSpec radiatorSpec = Catalog.AllModules.First(m => m.Kind == HardpointKind.Radiator);
            session.State.SpawnChassisDrop(-13.5f, 80.5f, Catalog.Mule, isContested: false);
            var moduleDrop = session.State.SpawnModuleDrop(-14.0f, 80.0f, radiatorSpec);
            ulong moduleHandle = RustToDustEinheriAdapter.DropHandleBase + (uint)moduleDrop.Id;

            using var adapter = new RustToDustEinheriAdapter(session, 0);

            // Part A: Explicit module handle with LootFilter.Any must pick up the module and NEVER fall through to Mule swap.
            var explicitModuleLoot = TacticalIntent.LootNearest(EinheriLootFilter.Any, preferredHandle: moduleHandle);
            for (int t = 0; t < 60; t++)
            {
                adapter.Execute(in explicitModuleLoot);
                Assert.False(self.HoldChassisSwapCmd, $"Unexpected HoldChassisSwapCmd while chasing explicit module handle on tick {t}.");
                session.Step();
            }

            Assert.True(moduleDrop.PickedUp, "Expected targeted module drop to be picked up.");
            Assert.Equal(Catalog.Kestrel.Id, self.Grid.Spec.Id);

            // Part B: Unspecified handle with LootFilter.Module next to the Mule wreck must also NEVER trigger chassis swap.
            var secondModule = session.State.SpawnModuleDrop(-14.0f, 80.5f, radiatorSpec);
            var filteredModuleLoot = TacticalIntent.LootNearest(EinheriLootFilter.Module);
            for (int t = 0; t < 60; t++)
            {
                adapter.Execute(in filteredModuleLoot);
                Assert.False(self.HoldChassisSwapCmd, $"Unexpected HoldChassisSwapCmd during LootFilter.Module on tick {t}.");
                session.Step();
            }

            Assert.True(secondModule.PickedUp, "Expected second module drop to be picked up.");
            Assert.Equal(Catalog.Kestrel.Id, self.Grid.Spec.Id);
        }

        [Fact]
        public void VtolCondor_NavigatingTowardElevatedGoal_CommandsPositiveVerticalThrottleToClimb()
        {
            using var session = new ArenaSession(
                seed: 7111,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0);
            ClearGroundDrops(session);

            // Swap slot 0 into Condor VTOL and place at low hover altitude (12m AGL) with zero velocity.
            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f);
            session.State.SpawnChassisDrop(-15f, 80f, Catalog.Condor, isContested: true);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            Assert.True(self.Grid.Spec.IsVtol);
            ClearGroundDrops(session);

            session.SetContenderPose(0, -15f, 80f, yaw: MathF.PI * 0.5f, vtolHoverAgl: 12f);
            float startY = self.Y;
            float groundH = startY - 12f;

            using var adapter = new RustToDustEinheriAdapter(session, 0);

            // 1. MoveTo an elevated goal (e.g. cliff top at groundH + 65m) must command positive VerticalThrottle even from rest.
            var elevatedMove = TacticalIntent.MoveTo(new Vector3(40f, groundH + 65f, 80f), speedScale: 1f);
            adapter.Execute(in elevatedMove);
            Assert.True(
                self.VerticalThrottleCmd > 0.5f,
                $"Expected Condor VTOL to command positive VerticalThrottle toward elevated goal, got {self.VerticalThrottleCmd:F2}.");

            // 2. Stepping physics climbs the Condor significantly above its starting altitude.
            for (int t = 0; t < 90; t++)
            {
                adapter.Execute(in elevatedMove);
                session.Step();
                AssertFinitePose(self);
            }

            Assert.True(
                self.Y > startY + 8.0f,
                $"Expected Condor VTOL to climb toward elevated goal (startY={startY:F1}, endY={self.Y:F1}).");
        }

        [Fact]
        public void StoredNanokit_OutsideSafeRing_DoesNotBrakeToChannel_OnMoveToOrHoldRingObjective()
        {
            using var session = new ArenaSession(
                seed: 7112,
                ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false,
                enableCameraDrones: false);

            var self = session.State.Contenders[0];
            IsolateOthers(session, keepA: 0);
            ClearGroundDrops(session);

            using var adapter = new RustToDustEinheriAdapter(session, 0);
            var zone = adapter.Observe().Zone;

            // Position slot 0 just outside the safe ring (ringMargin < 0) where escapeUrgency is moderate (< 1.10).
            float outsideX = zone.SafeCenter.X + zone.SafeRadius + 25f;
            float outsideZ = zone.SafeCenter.Z;
            session.SetContenderPose(0, outsideX, outsideZ, yaw: -MathF.PI * 0.5f);
            self.Grid.ApplyReplicatedCoreHp(self.Grid.MaxCoreHp * 0.45f);
            self.StoredNanokits = 2;
            self.StoredRepairPatches = 0;

            // 1. MoveTo a point that is NOT near ring center (so ringGoal would have been false before the fix)
            var moveInward = TacticalIntent.MoveTo(
                new Vector3(zone.SafeCenter.X + zone.SafeRadius - 60f, self.Y, outsideZ),
                speedScale: 1f);
            for (int t = 0; t < 20; t++)
            {
                adapter.Execute(in moveInward);
                Assert.False(self.BrakeCmd, $"Expected no stationary Nanokit brake outside safe ring during MoveTo on tick {t}.");
                Assert.NotEqual(FieldRepairKind.InstantCoreKit, self.RepairChannelKind);
                session.Step();
            }
            Assert.Equal((byte)2, self.StoredNanokits);

            // 2. InteractObjective(HoldRingObjectiveHandle) while outside the safe ring must also not brake for Nanokit
            session.SetContenderPose(0, outsideX, outsideZ, yaw: -MathF.PI * 0.5f);
            var holdRingIntent = TacticalIntent.InteractObjective(
                RustToDustEinheriAdapter.HoldRingObjectiveHandle,
                new Vector3(zone.SafeCenter.X, self.Y, zone.SafeCenter.Z),
                affordance: RustToDustAffordances.HoldRing);
            for (int t = 0; t < 20; t++)
            {
                adapter.Execute(in holdRingIntent);
                Assert.False(self.BrakeCmd, $"Expected no stationary Nanokit brake outside safe ring during HoldRing on tick {t}.");
                Assert.NotEqual(FieldRepairKind.InstantCoreKit, self.RepairChannelKind);
                session.Step();
            }
            Assert.Equal((byte)2, self.StoredNanokits);
        }
    }
}
