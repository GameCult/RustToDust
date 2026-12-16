using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class PlaytestFixesTests
    {
        private static void IsolateContenders(ArenaSession session, params int[] keepIds)
        {
            var keep = keepIds.ToHashSet();
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                var c = session.State.Contenders[i];
                if (!keep.Contains(c.Id))
                {
                    session.SetContenderPose(c.Id, -680f + i * 10f, -680f);
                }
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                var s = session.State.Spectators.Spectators[i];
                session.SetSpectatorPose(s.Id, 680f, -680f + i * 4f);
            }
        }

        [Fact]
        public void EqualStart_DesertAndSion_AllContendersStartJackal_MinSpacing220m_NoTick0Ambush()
        {
            int[] seeds = { 12, 42, 77 };
            ArenaMapKind[] maps = { ArenaMapKind.Desert, ArenaMapKind.Sion };

            foreach (var map in maps)
            {
                foreach (int seed in seeds)
                {
                    using var session = new ArenaSession(seed, map);
                    var state = session.State;
                    Assert.Equal(MatchState.ContenderCount, state.Contenders.Count);

                    // 1. Every contender (player + 11 AI) starts in stock Jackal with starter loadout
                    for (int i = 0; i < state.Contenders.Count; i++)
                    {
                        var c = state.Contenders[i];
                        Assert.Equal(Catalog.Jackal.Id, c.Grid.Spec.Id);
                        Assert.NotNull(c.Grid.GetMountedOn("hp.weapon.roof"));
                        Assert.NotNull(c.Grid.GetMountedOn("hp.engine.rear"));
                        Assert.NotNull(c.Grid.GetMountedOn("hp.radiator.rear"));
                    }

                    // 2. Pairwise minimum separation >= 220m across all 12 contenders
                    for (int i = 0; i < state.Contenders.Count; i++)
                    {
                        for (int j = i + 1; j < state.Contenders.Count; j++)
                        {
                            var a = state.Contenders[i];
                            var b = state.Contenders[j];
                            float dx = a.X - b.X;
                            float dz = a.Z - b.Z;
                            float dist = MathF.Sqrt(dx * dx + dz * dz);
                            Assert.True(dist >= 220f,
                                $"Map={map}, Seed={seed}: Contenders {a.Id} and {b.Id} spawned too close ({dist:F1}m < 220m)");
                        }
                    }

                    // 3. Step Wave 0 gear drop duration so Wave 0 gear pods touch down into GroundDrops:
                    //    only Light/Medium chassis (6) + Tier-0 modules (20) + SlowPatch (8), zero Heavy/Assault
                    int gearDropTicks = map == ArenaMapKind.Sion ? 1600 : 900;
                    for (int t = 0; t < gearDropTicks; t++)
                    {
                        session.Step();
                    }
                    var wave0GearTouchdowns = state.PodEvents
                        .Where(e =>
                            e.Kind == DropPodEventKind.PodTouchdownBlowPetals &&
                            e.WaveIndex == 0 &&
                            e.PodKind != OrbitalPodKind.Contender)
                        .ToList();
                    var droppedChassisIds = wave0GearTouchdowns
                        .Where(e => e.ChassisId is not null)
                        .Select(e => e.ChassisId!)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    string[] wave0Ids = { "hornet", "ferret", "kestrel", "mule", "raptor", "spectre" };
                    string[] heavyIds = { "condor", "manticore", "ironclad", "breaker", "mammoth", "paladin", "bastion", "anvil" };
                    foreach (string id in wave0Ids)
                    {
                        Assert.Contains(id, droppedChassisIds);
                    }
                    foreach (string id in heavyIds)
                    {
                        Assert.DoesNotContain(id, droppedChassisIds);
                    }
                    Assert.Equal(8, wave0GearTouchdowns.Count(e => e.RepairKind == FieldRepairKind.SlowPatch));
                    Assert.Equal(0, wave0GearTouchdowns.Count(e => e.RepairKind == FieldRepairKind.InstantCoreKit));

                    if (map == ArenaMapKind.Sion)
                    {
                        int nearRingDrops = wave0GearTouchdowns.Count(e =>
                        {
                            float r = MathF.Sqrt(e.X * e.X + e.Z * e.Z);
                            return r >= 110f && r <= 190f;
                        });
                        Assert.True(nearRingDrops >= 3,
                            $"Sion Seed={seed}: Expected >= 3 reachable drops within 110-190m ring sector, got {nearRingDrops}");
                    }

                    // 4. Zero tick-0 spawn ambush (instant ground start check)
                    using var instantSession = new ArenaSession(seed, map, skipInitialDrop: true);
                    var instantState = instantSession.State;
                    var player = instantState.Contenders[0];
                    float initialHp = player.Grid.CoreHp;
                    instantSession.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z + 10f, false, false, true));
                    instantSession.Step();

                    for (int i = 1; i < instantState.Contenders.Count; i++)
                    {
                        var ai = instantState.Contenders[i];
                        Assert.False(ai.FireCmd, $"Map={map}, Seed={seed}: AI {ai.Id} fired on tick 0!");
                    }
                    Assert.Equal(initialHp, player.Grid.CoreHp);
                }
            }
        }

        [Fact]
        public void AiScavenge_JackalMovesTowardAndSwapsIntoHornetAndMechDrops()
        {
            // Part A: AI Jackal (950 kg) must pick up Hornet (820 kg) via GetChassisUpgradeScore (> 0)
            {
                using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true);
                IsolateContenders(session, 0, 1);
                var player = session.State.Contenders[0];
                var ai = session.State.Contenders[1];

                // Clear unrelated drops so Hornet is the clean target
                foreach (var d in session.State.GroundDrops)
                {
                    d.PickedUp = true;
                }

                session.SetContenderPose(player.Id, -450f, -450f, yaw: 0f);
                session.SetContenderPose(ai.Id, 0f, 0f, yaw: 0f);

                session.State.SpawnChassisDrop(0f, 45f, Catalog.Hornet);
                Assert.True(Catalog.GetChassisUpgradeScore(Catalog.Hornet) > Catalog.GetChassisUpgradeScore(Catalog.Jackal));

                for (int tick = 0; tick < 240 && ai.Grid.Spec.Id == Catalog.Jackal.Id; tick++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                    session.Step();
                }

                Assert.Equal(Catalog.Hornet.Id, ai.Grid.Spec.Id);
            }

            // Part B: AI Jackal picks up heavy mech drop (Breaker)
            {
                using var session = new ArenaSession(seed: 77, ArenaMapKind.Desert, slot0Human: true);
                IsolateContenders(session, 0, 1);
                var player = session.State.Contenders[0];
                var ai = session.State.Contenders[1];

                foreach (var d in session.State.GroundDrops)
                {
                    d.PickedUp = true;
                }

                session.SetContenderPose(player.Id, -450f, -450f, yaw: 0f);
                session.SetContenderPose(ai.Id, 0f, 0f, yaw: 0f);

                session.State.SpawnChassisDrop(0f, 48f, Catalog.Breaker);
                for (int tick = 0; tick < 240 && ai.Grid.Spec.Id == Catalog.Jackal.Id; tick++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                    session.Step();
                }

                Assert.Equal(Catalog.Breaker.Id, ai.Grid.Spec.Id);
            }
        }

        [Fact]
        public void NaturalizedBotAim_OffAxisSlewAndJinkOvershoot_ZeroOccludedLeak()
        {
            // 1. 90-degree off-axis slew delay
            using (var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true))
            {
                IsolateContenders(session, 0, 1);
                var player = session.State.Contenders[0];
                var ai = session.State.Contenders[1];

                // Place AI facing +Z (yaw = 0) and player 60m due +X (90 degrees off-axis) in open LOS
                session.SetContenderPose(ai.Id, 0f, 0f, yaw: 0f);
                session.SetContenderPose(player.Id, 60f, 0f, yaw: 0f);
                session.SetBotBrain(ai.Id, new BaselineBotBrain(disableScavenging: true));

                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();
                Assert.Equal(player.Id, ai.AiTargetContenderId);
                Assert.False(ai.FireCmd, "90-degree off-axis AI must not snap-fire on tick 0 before slewing into cone");

                bool eventuallyFired = false;
                for (int t = 0; t < 75; t++)
                {
                    session.SetContenderPose(player.Id, 60f, 0f, yaw: 0f);
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                    session.Step();
                    if (ai.FireCmd)
                    {
                        eventuallyFired = true;
                        break;
                    }
                }
                Assert.True(eventuallyFired, "AI must acquire and fire after slewing onto 90-degree off-axis target");
            }

            // 2. Lateral jink overshoot > 2.5m at 70m + dynamic spread scaling with crossing angular rate
            {
                const float dt = 1f / 60f;
                var shooterGrid = Catalog.CreateStarterBuggy();
                var targetGrid = Catalog.CreateStarterBuggy();
                var target = new ContenderState(9, "Jinker", false, targetGrid, 0f, 70f, 0f);
                target.Y = 1.5f;

                var tracker = new PhysicalAimTracker();
                tracker.Reset(0f);
                var eyePos = new Vector3(0f, 2.0f, 0f);

                // Stationary spread baseline
                AimTrackerHelper.StepTrackedAim(
                    ref tracker, shooterGrid, eyePos, 0f, 0f, 0f, target, dt,
                    out _, out _, out _, out _);
                float stationarySpread = tracker.DynamicSpreadRad;

                // Steady lateral run at +30 m/s along +X for 1.2s (72 ticks)
                float vx = 30f;
                for (int t = 0; t < 72; t++)
                {
                    target.X += vx * dt;
                    target.VelX = vx;
                    target.VelZ = 0f;
                    AimTrackerHelper.StepTrackedAim(
                        ref tracker, shooterGrid, eyePos, 0f, 0f, 0f, target, dt,
                        out _, out _, out _, out _);
                }

                float crossingSpread = tracker.DynamicSpreadRad;
                Assert.True(crossingSpread > stationarySpread + 0.04f,
                    $"Expected crossing angular rate to inflate DynamicSpreadRad (stat={stationarySpread:F4}, cross={crossingSpread:F4})");

                // Sudden lateral jink: reverse to -30 m/s for 0.18s (11 ticks)
                vx = -30f;
                float maxOvershootX = 0f;
                for (int t = 0; t < 11; t++)
                {
                    target.X += vx * dt;
                    target.VelX = vx;
                    AimTrackerHelper.StepTrackedAim(
                        ref tracker, shooterGrid, eyePos, 0f, 0f, 0f, target, dt,
                        out float aimX, out _, out float aimZ, out _);
                    float err = MathF.Sqrt((aimX - target.X) * (aimX - target.X) + (aimZ - target.Z) * (aimZ - target.Z));
                    maxOvershootX = MathF.Max(maxOvershootX, err);
                }

                Assert.True(maxOvershootX > 2.5f,
                    $"Expected lateral jink overshoot > 2.5m at ~70m, got {maxOvershootX:F2}m");
            }

            // 3. Zero occluded fire / target leak when LOS breaks behind cover
            using (var session = new ArenaSession(seed: 12, ArenaMapKind.Desert, slot0Human: true))
            {
                IsolateContenders(session, 0, 1);
                var box = session.State.ArenaCoverBoxes[0];
                var player = session.State.Contenders[0];
                var ai = session.State.Contenders[1];

                float aiX = box.X;
                float aiZ = box.Z - box.HalfZ - 14f;
                float px = box.X + 12f;
                float pz = box.Z - box.HalfZ - 14f;
                session.SetContenderPose(ai.Id, aiX, aiZ, MathF.Atan2(px - aiX, pz - aiZ));
                session.SetContenderPose(player.Id, px, pz, 0f);
                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();
                Assert.Equal(player.Id, ai.AiTargetContenderId);
                Assert.True(ai.AimTracker.HasTarget);

                // Break LOS behind cover box and shift player laterally
                session.SetContenderPose(ai.Id, box.X, box.Z - box.HalfZ - 8f, 0f);
                session.SetContenderPose(player.Id, box.X, box.Z + box.HalfZ + 8f, 0f);
                for (int t = 0; t < 10; t++)
                {
                    session.SetContenderPose(player.Id, box.X + (t % 2 == 0 ? 2f : -2f), box.Z + box.HalfZ + 8f, 0f);
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                    session.Step();

                    Assert.Null(ai.AiTargetContenderId);
                    Assert.False(ai.FireCmd);
                    Assert.False(ai.AimTracker.HasTarget);
                    float distToHidden = MathF.Sqrt((ai.AimX - player.X) * (ai.AimX - player.X) + (ai.AimZ - player.Z) * (ai.AimZ - player.Z));
                    Assert.True(distToHidden > 5f, $"Occluded AI aim leaked hidden target coords (dist={distToHidden:F2}m)");
                }
            }
        }

        [Fact]
        public void RenderInterpolation_CameraAnchorAndContenderPose_ZeroHorizPhaseMismatchAcrossAlpha()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            IsolateContenders(session, 0);
            var player = session.State.Contenders[0];

            // Accelerate player forward for 30 ticks so Prev != Curr with genuine horizontal displacement & rotation
            for (int t = 0; t < 30; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0.35f,
                    AimWorldX: player.X + MathF.Sin(player.Yaw) * 40f,
                    AimWorldZ: player.Z + MathF.Cos(player.Yaw) * 40f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();
            }

            float stepHoriz = MathF.Sqrt(
                (player.X - player.PrevX) * (player.X - player.PrevX) +
                (player.Z - player.PrevZ) * (player.Z - player.PrevZ));
            Assert.True(stepHoriz > 0.05f, $"Expected non-trivial single-tick displacement, got {stepHoriz:F4}m");

            float[] alphas = { 0f, 0.25f, 0.5f, 0.75f, 1.0f };
            foreach (float alpha in alphas)
            {
                var (contenderPos, contenderRot, _) = session.GetInterpolatedContenderPose(player.Id, alpha);

                // Camera anchor pivot uses (contenderPos.X, _smoothedShoulderY, contenderPos.Z) with ZERO horizontal chase lag
                float expectedX = player.PrevX + (player.X - player.PrevX) * alpha;
                float expectedZ = player.PrevZ + (player.Z - player.PrevZ) * alpha;
                float camPivotX = contenderPos.X;
                float camPivotZ = contenderPos.Z;

                float mismatch = MathF.Sqrt(
                    (camPivotX - expectedX) * (camPivotX - expectedX) +
                    (camPivotZ - expectedZ) * (camPivotZ - expectedZ));
                Assert.True(mismatch < 1e-4f,
                    $"Alpha={alpha:F2}: Horizontal phase mismatch {mismatch:E3}m >= 1e-4m");
                Assert.InRange(contenderRot.Length(), 0.999f, 1.001f);
            }

            // SnapPreviousPose collapses alpha=0 and alpha=1
            player.SnapPreviousPose();
            var (p0, _, _) = session.GetInterpolatedContenderPose(player.Id, 0f);
            var (p1, _, _) = session.GetInterpolatedContenderPose(player.Id, 1f);
            Assert.True(Vector3.Distance(p0, p1) < 1e-5f);
        }

        [Fact]
        public void PointBlankConvergence_LargeChassis_NeverFiresBackward()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true);
            IsolateContenders(session, 0, 1);
            var player = session.State.Contenders[0];
            var target = session.State.Contenders[1];

            // Swap player to Bastion (largest heavy chassis) and target to Raptor (tall mech, small 0.8m footprint)
            session.SetContenderPose(player.Id, 0f, 0f, yaw: 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Bastion);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal(Catalog.Bastion.Id, player.Grid.Spec.Id);

            session.SetContenderPose(target.Id, 0f, 4.5f, yaw: MathF.PI);
            session.State.SpawnChassisDrop(0f, 4.5f, Catalog.Raptor);
            Assert.True(session.State.TrySwapNearbyChassis(target.Id));
            Assert.Equal(Catalog.Raptor.Id, target.Grid.Spec.Id);
            session.SetBotBrain(target.Id, new BaselineBotBrain(disableScavenging: true));

            // Step 1 tick to seat bodies, re-pin poses, then fire point-blank 4.5m in front (+Z)
            float aimY = player.Y + player.Grid.Spec.HalfHeight * 0.25f;
            session.SetHumanInput(0, new PlayerInput(0f, 0f, target.X, target.Z, false, false, true, AimWorldY: aimY));
            session.Step();
            session.SetContenderPose(player.Id, 0f, 0f, yaw: 0f);
            session.SetContenderPose(target.Id, 0f, 4.5f, yaw: MathF.PI);
            session.State.Tracers.Clear();

            aimY = player.Y + player.Grid.Spec.HalfHeight * 0.25f;
            float targetArmorBefore = target.Grid.TotalArmorRatio();
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: target.X,
                AimWorldZ: target.Z,
                Fire: true,
                InteractPickup: false,
                Brake: true,
                AimWorldY: aimY));
            session.Step();

            float bastionMuzzleY = player.Y + player.Grid.Spec.HalfHeight * 0.25f;
            var playerTracers1 = session.State.Tracers
                .Where(t => MathF.Abs(t.StartX - player.X) < 1f && MathF.Abs(t.StartY - bastionMuzzleY) < 0.25f)
                .ToList();
            Assert.NotEmpty(playerTracers1);
            foreach (var tracer in playerTracers1)
            {
                float dz = tracer.EndZ - tracer.StartZ;
                Assert.True(dz > 0f,
                    $"Point-blank Bastion shot fired backward! startZ={tracer.StartZ:F2}, endZ={tracer.EndZ:F2}");
                Assert.True(tracer.StartZ < target.Z,
                    $"Muzzle overshot target Z! startZ={tracer.StartZ:F2}, targetZ={target.Z:F2}");
            }

            // Place target just outside Bastion's front nose (non-overlapping) to confirm forward ray hits target cleanly
            float clearFrontZ = player.Grid.Spec.HalfLength + target.Grid.Spec.HalfLength + 0.5f;
            session.SetContenderPose(player.Id, 0f, 0f, yaw: 0f);
            session.SetContenderPose(target.Id, 0f, clearFrontZ, yaw: MathF.PI);
            session.State.Tracers.Clear();
            foreach (var m in player.Grid.Mounted)
            {
                m.Cooldown = 0f;
            }
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: target.X,
                AimWorldZ: target.Z,
                Fire: true,
                InteractPickup: false,
                Brake: true,
                AimWorldY: aimY));
            session.Step();

            bastionMuzzleY = player.Y + player.Grid.Spec.HalfHeight * 0.25f;
            var playerTracersFront = session.State.Tracers
                .Where(t => MathF.Abs(t.StartX - player.X) < 1f && MathF.Abs(t.StartY - bastionMuzzleY) < 0.25f)
                .ToList();
            Assert.NotEmpty(playerTracersFront);
            foreach (var tracer in playerTracersFront)
            {
                Assert.True(tracer.EndZ > tracer.StartZ,
                    $"Close front Bastion shot fired backward! startZ={tracer.StartZ:F2}, endZ={tracer.EndZ:F2}");
                Assert.True(tracer.StartZ < target.Z,
                    $"Close front muzzle overshot target Z! startZ={tracer.StartZ:F2}, targetZ={target.Z:F2}");
            }
            Assert.True(target.Grid.TotalArmorRatio() < targetArmorBefore,
                "Expected close front Bastion fire to hit Raptor");

            // Also verify even tighter point-blank (2.2m, strictly inside Bastion HalfLength) still fires strictly forward
            session.SetContenderPose(player.Id, 0f, 0f, yaw: 0f);
            session.SetContenderPose(target.Id, 0f, 2.2f, yaw: MathF.PI);
            session.State.Tracers.Clear();
            foreach (var m in player.Grid.Mounted)
            {
                m.Cooldown = 0f;
            }
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: target.X,
                AimWorldZ: target.Z,
                Fire: true,
                InteractPickup: false,
                Brake: true,
                AimWorldY: aimY));
            session.Step();

            bastionMuzzleY = player.Y + player.Grid.Spec.HalfHeight * 0.25f;
            var playerTracers2 = session.State.Tracers
                .Where(t => MathF.Abs(t.StartX - player.X) < 1f && MathF.Abs(t.StartY - bastionMuzzleY) < 0.25f)
                .ToList();
            Assert.NotEmpty(playerTracers2);
            foreach (var tracer in playerTracers2)
            {
                Assert.True(tracer.EndZ > tracer.StartZ,
                    $"Ultra-close 2.2m Bastion shot fired backward! startZ={tracer.StartZ:F2}, endZ={tracer.EndZ:F2}");
                Assert.True(tracer.StartZ < target.Z,
                    $"Ultra-close 2.2m muzzle overshot target Z! startZ={tracer.StartZ:F2}, targetZ={target.Z:F2}");
            }
        }

        [Fact]
        public void EqualStart_50Seeds_DesertAndSion_AllPairsAtLeast220m()
        {
            foreach (var map in new[] { ArenaMapKind.Desert, ArenaMapKind.Sion })
            {
                for (int seed = 1; seed <= 50; seed++)
                {
                    var state = new MatchState(seed, map);
                    Assert.Equal(MatchState.ContenderCount, state.Contenders.Count);

                    float minDist = float.PositiveInfinity;
                    int minA = -1, minB = -1;
                    for (int i = 0; i < state.Contenders.Count; i++)
                    {
                        for (int j = i + 1; j < state.Contenders.Count; j++)
                        {
                            float dx = state.Contenders[i].X - state.Contenders[j].X;
                            float dz = state.Contenders[i].Z - state.Contenders[j].Z;
                            float d = MathF.Sqrt(dx * dx + dz * dz);
                            if (d < minDist)
                            {
                                minDist = d;
                                minA = i;
                                minB = j;
                            }
                        }
                    }

                    Assert.True(minDist >= 220.0f,
                        $"Map={map}, Seed={seed}: Contenders {minA} and {minB} pairwise separation {minDist:F2}m < 220.0m");
                }
            }
        }

        [Fact]
        public void AiScavenge_PrefersBetterUpgradeInPickupRange_OverCloserInferiorWreck()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true);
            IsolateContenders(session, 0, 1);
            var player = session.State.Contenders[0];
            var ai = session.State.Contenders[1];

            foreach (var d in session.State.GroundDrops)
            {
                d.PickedUp = true;
            }

            session.SetContenderPose(player.Id, -450f, -450f, yaw: 0f);
            session.SetContenderPose(ai.Id, 0f, 0f, yaw: 0f);

            // Closer abandoned Jackal wreck at 1.5m vs superior Hornet at 5.5m (both within PickupRadius = 7.0m)
            session.State.SpawnChassisDrop(0f, 1.5f, Catalog.Jackal);
            session.State.SpawnChassisDrop(0f, 5.5f, Catalog.Hornet);

            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();

            Assert.Equal(Catalog.Hornet.Id, ai.Grid.Spec.Id);
        }
    }
}
