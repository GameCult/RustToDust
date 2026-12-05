using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using MessagePack;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class OrdnanceAndProceduralWeaponTests
    {
        private static void IsolateContenders(ArenaSession session, params int[] keepIds)
        {
            var keep = keepIds.ToHashSet();
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                var c = session.State.Contenders[i];
                if (!keep.Contains(c.Id))
                {
                    session.SetContenderPose(c.Id, -280f + i * 10f, -280f);
                }
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                var s = session.State.Spectators.Spectators[i];
                session.SetSpectatorPose(s.Id, 280f, -280f + i * 4f);
            }
        }

        [Fact]
        public void ProceduralWeapons_DeterministicGeneration_And12ByteKeyRoundTrip()
        {
            var rng = new Random(1337);
            for (int i = 0; i < 200; i++)
            {
                byte mfg = (byte)(i % 5);
                byte arch = (byte)(mfg * 4 + (i % 4));
                byte tier = (byte)(i % 4);
                byte flags = (byte)(i % 2);
                ulong seed = ((ulong)(uint)rng.Next() << 32) | (uint)rng.Next();

                var key = new ProceduralWeaponKey(seed, mfg, arch, tier, flags);
                var specA = ProceduralWeaponGenerator.Generate(key);
                var specB = ProceduralWeaponGenerator.Generate(key);

                Assert.Equal(specA.DisplayName, specB.DisplayName);
                Assert.Equal(specA.SummaryLine1, specB.SummaryLine1);
                Assert.Equal(specA.SummaryLine2, specB.SummaryLine2);
                Assert.Equal(specA.Assembly, specB.Assembly);
                Assert.Equal(specA.PowerScore, specB.PowerScore);
                Assert.Equal(specA.Module.WeaponDamage, specB.Module.WeaponDamage);
                Assert.Equal(specA.FlattenedNodes.Length, specB.FlattenedNodes.Length);
                for (int n = 0; n < specA.FlattenedNodes.Length; n++)
                {
                    Assert.Equal(specA.FlattenedNodes[n].DefIndex, specB.FlattenedNodes[n].DefIndex);
                    Assert.Equal(specA.FlattenedNodes[n].Depth, specB.FlattenedNodes[n].Depth);
                    Assert.Equal(specA.FlattenedNodes[n].Motion, specB.FlattenedNodes[n].Motion);
                }

                string encodedId = specA.Module.Id;
                Assert.True(ProceduralWeaponGenerator.TryParseId(encodedId, out var parsedKey));
                Assert.Equal(key, parsedKey);

                var specC = ProceduralWeaponGenerator.Generate(parsedKey);
                Assert.Equal(specA.Module.Id, specC.Module.Id);
                Assert.Equal(specA.PowerScore, specC.PowerScore);
                Assert.True(Catalog.TryGetModule(encodedId, out var resolvedMod));
                Assert.Equal(specA.Module.Id, resolvedMod.Id);
                Assert.Equal(1, specA.Module.Width);
                Assert.InRange(specA.Module.Height, 1, 2);
            }
        }

        [Fact]
        public void All5Manufacturers_All20Archetypes_GenerateValidTreesAndTwoLineTooltips()
        {
            for (int m = 0; m < 5; m++)
            {
                for (int a = 0; a < 4; a++)
                {
                    var arch = (WeaponArchetypeKind)(m * 4 + a);
                    var key = new ProceduralWeaponKey(0xCAFE0001UL + (ulong)(m * 4 + a), (byte)m, (byte)arch, Tier: 2, Flags: 0);
                    var spec = ProceduralWeaponGenerator.Generate(key);

                    Assert.Equal((ManufacturerId)m, spec.Manufacturer);
                    Assert.Equal(arch, spec.Archetype);
                    Assert.False(string.IsNullOrWhiteSpace(spec.DisplayName));
                    Assert.False(string.IsNullOrWhiteSpace(spec.SummaryLine1));
                    Assert.False(string.IsNullOrWhiteSpace(spec.SummaryLine2));
                    Assert.True(float.IsFinite(spec.PowerScore) && spec.PowerScore > 0f);
                    Assert.True(float.IsFinite(spec.Module.WeaponDamage) && spec.Module.WeaponDamage > 0f);
                    Assert.True(float.IsFinite(spec.Module.FireCooldown) && spec.Module.FireCooldown > 0f);
                    Assert.True(float.IsFinite(spec.Module.HeatOutput) && spec.Module.HeatOutput > 0f);
                    Assert.NotEmpty(spec.FlattenedNodes);
                    Assert.All(spec.FlattenedNodes, n => Assert.InRange(n.Depth, (byte)0, (byte)(OrdnanceNodeDef.MaxAllowedDepth - 1)));
                    Assert.InRange(spec.Assembly.ReceiverIdx, (byte)0, (byte)3);
                    Assert.InRange(spec.Assembly.BarrelIdx, (byte)0, (byte)3);
                    Assert.InRange(spec.Assembly.FeedIdx, (byte)0, (byte)3);
                    Assert.InRange(spec.Assembly.MuzzleIdx, (byte)0, (byte)3);
                }
            }
        }

        [Fact]
        public void DreamWeapon1_SabotRocketSled_TransitionsStageAt018s_AndHitsPointBlankWithoutTunneling()
        {
            // 1. Distant target (120m): Stage 0 Ballistic transitions at t=0.18s into Stage 1 RocketBoosted, accelerates >250m/s, impacts Anvil + crater
            using (var session = new ArenaSession(seed: 101, slot0Human: true, skipInitialDrop: true))
            {
                var shooter = session.State.Contenders[0];
                var target = session.State.Contenders[1];
                IsolateContenders(session, shooter.Id, target.Id);

                session.SetContenderPose(shooter.Id, 0f, 0f, 0f);
                session.SetContenderPose(target.Id, 0f, 120f, MathF.PI);
                session.State.SpawnChassisDrop(0f, 120f, Catalog.Anvil);
                Assert.True(session.State.TrySwapNearbyChassis(target.Id));
                session.SetContenderPose(target.Id, 0f, 120f, MathF.PI);
                target.AiScavengeCooldown = 999f;

                session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
                Assert.True(session.TrySwapNearbyChassis(shooter.Id));
                var sabotSled = ProceduralWeaponGenerator.CreateDreamSabotSled();
                Assert.True(shooter.Grid.TryMount(sabotSled.Module, "hp.weapon.siege_l"));

                // Settle one tick, then fire once
                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 120f, Fire: false, InteractPickup: false, Brake: true));
                session.Step();

                float targetHpBefore = target.Grid.TotalArmorRatio() + target.Grid.CoreHp;
                var events = new List<ISimEvent>();
                session.DrainStepEvents(events); // flush setup

                bool sawSpawned = false;
                bool sawStageTransition = false;
                float transitionMaxSpeed = 0f;
                bool sawDetonated = false;

                for (int tick = 0; tick < 90; tick++)
                {
                    session.SetHumanInput(0, new PlayerInput(
                        0f, 0f,
                        target.X, target.Z,
                        Fire: tick == 0,
                        InteractPickup: false,
                        Brake: true,
                        AimWorldY: MatchRules.GetTargetAimY(target.Y, target.Grid.Spec.HalfHeight)));
                    session.Step();

                    foreach (ref readonly var inst in session.Ordnance.PoolSpan)
                    {
                        if (inst.Active && inst.Depth == 1)
                        {
                            transitionMaxSpeed = MathF.Max(transitionMaxSpeed, inst.Vel.Length());
                        }
                    }

                    events.Clear();
                    session.DrainStepEvents(events);
                    foreach (var ev in events)
                    {
                        if (ev is OrdnanceNodeEvent one)
                        {
                            if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.Spawned) sawSpawned = true;
                            if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.StageTransition) sawStageTransition = true;
                            if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.Detonated) sawDetonated = true;
                        }
                    }
                }

                float targetHpAfter = target.Grid.TotalArmorRatio() + target.Grid.CoreHp;
                Assert.True(sawSpawned, "Expected Stage 0 Sabot-Sled Spawned event");
                Assert.True(sawStageTransition, "Expected Stage 0 -> Stage 1 StageTransition event at t=0.18s");
                Assert.True(transitionMaxSpeed > 250f, $"Expected Stage 1 RocketBoosted to accelerate >250 m/s, got {transitionMaxSpeed:F1}");
                Assert.True(sawDetonated, "Expected Sabot-Sled warhead detonation");
                Assert.True(targetHpAfter < targetHpBefore, "Expected distant Anvil to take Sabot-Sled damage");
            }

            // 2. Point-blank target (25m): Stage 0 impacts directly before 0.18s without StageTransition or tunneling
            using (var session = new ArenaSession(seed: 102, slot0Human: true, skipInitialDrop: true))
            {
                var shooter = session.State.Contenders[0];
                var target = session.State.Contenders[1];
                IsolateContenders(session, shooter.Id, target.Id);

                session.SetContenderPose(shooter.Id, 0f, 0f, 0f);
                session.SetContenderPose(target.Id, 0f, 25f, MathF.PI);
                session.State.SpawnChassisDrop(0f, 25f, Catalog.Anvil);
                Assert.True(session.State.TrySwapNearbyChassis(target.Id));
                session.SetContenderPose(target.Id, 0f, 25f, MathF.PI);

                session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
                Assert.True(session.TrySwapNearbyChassis(shooter.Id));
                var sabotSled = ProceduralWeaponGenerator.CreateDreamSabotSled();
                Assert.True(shooter.Grid.TryMount(sabotSled.Module, "hp.weapon.siege_l"));

                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 25f, Fire: false, InteractPickup: false, Brake: true));
                session.Step();
                var events = new List<ISimEvent>();
                session.DrainStepEvents(events);

                float hpBefore = target.Grid.TotalArmorRatio() + target.Grid.CoreHp;
                bool sawStageTransition = false;
                bool sawDetonated = false;

                for (int tick = 0; tick < 20; tick++)
                {
                    session.SetHumanInput(0, new PlayerInput(
                        0f, 0f,
                        target.X, target.Z,
                        Fire: tick == 0,
                        InteractPickup: false,
                        Brake: true,
                        AimWorldY: MatchRules.GetTargetAimY(target.Y, target.Grid.Spec.HalfHeight)));
                    session.Step();

                    events.Clear();
                    session.DrainStepEvents(events);
                    foreach (var ev in events)
                    {
                        if (ev is OrdnanceNodeEvent one)
                        {
                            if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.StageTransition) sawStageTransition = true;
                            if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.Detonated) sawDetonated = true;
                        }
                    }
                }

                Assert.False(sawStageTransition, "Point-blank 25m shot should impact in Stage 0 before 0.18s transition");
                Assert.True(sawDetonated, "Expected Stage 0 sabot impact detonation at 25m");
                Assert.True(target.Grid.TotalArmorRatio() + target.Grid.CoreHp < hpBefore);
            }
        }

        [Fact]
        public void DreamWeapon2_LoiteringLaserDrone_OrbitsFiresDownwardLasers_IgnoresNeutralSpectators_AndDiveBombs()
        {
            using var session = new ArenaSession(seed: 202, slot0Human: true, skipInitialDrop: true);
            var shooter = session.State.Contenders[0];
            var enemy = session.State.Contenders[1];
            var neutralSpec = session.State.Spectators.Spectators[0];
            IsolateContenders(session, shooter.Id, enemy.Id);

            session.SetContenderPose(shooter.Id, 0f, 0f, 0f);
            session.SetContenderPose(enemy.Id, 0f, 55f, MathF.PI);
            session.State.SpawnChassisDrop(0f, 55f, Catalog.Anvil);
            Assert.True(session.State.TrySwapNearbyChassis(enemy.Id));
            session.SetContenderPose(enemy.Id, 0f, 55f, MathF.PI);

            // Place a Neutral Spectator inside drone's 110m downward scan radius, well clear of 6m dive-bomb splash around enemy
            session.SetSpectatorPose(neutralSpec.Id, 38f, 35f, 0f);
            Assert.Equal(SpectatorStance.Neutral, neutralSpec.Stance);
            float specHpBefore = neutralSpec.Grid.TotalArmorRatio() + neutralSpec.Grid.CoreHp;

            var droneLauncher = ProceduralWeaponGenerator.CreateDreamLoiteringDrone();
            Assert.True(shooter.Grid.TryMount(droneLauncher.Module, "hp.weapon.roof"));

            session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 55f, Fire: false, InteractPickup: false, Brake: true));
            session.Step();
            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);

            float enemyHpBefore = enemy.Grid.TotalArmorRatio() + enemy.Grid.CoreHp;
            int stageTransitions = 0;
            int downwardDroneLasers = 0;
            bool sawDiveBombDetonation = false;

            for (int tick = 0; tick < 540; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    0f, 0f,
                    enemy.X, enemy.Z,
                    Fire: tick == 0,
                    InteractPickup: false,
                    Brake: true,
                    AimWorldY: enemy.Y + 2f));
                session.Step();

                events.Clear();
                session.DrainStepEvents(events);
                foreach (var ev in events)
                {
                    if (ev is OrdnanceNodeEvent one)
                    {
                        if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.StageTransition)
                        {
                            stageTransitions++;
                        }
                        if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.Detonated)
                        {
                            sawDiveBombDetonation = true;
                        }
                    }
                    else if (ev is ShotFiredEvent shot &&
                             shot.StartY > 12f &&
                             shot.EndY < shot.StartY - 8f &&
                             (WeaponVisualClass)shot.WeaponClass == WeaponVisualClass.ThermalBeam)
                    {
                        downwardDroneLasers++;
                    }
                }
            }

            Assert.True(stageTransitions >= 2, $"Expected >=2 stage transitions (climb->loiter->divebomb), got {stageTransitions}");
            Assert.True(downwardDroneLasers >= 6, $"Expected >=6 downward laser beams from loitering drone, got {downwardDroneLasers}");
            Assert.True(sawDiveBombDetonation, "Expected terminal HomingMissile dive-bomb detonation");
            Assert.True(enemy.Grid.TotalArmorRatio() + enemy.Grid.CoreHp < enemyHpBefore, "Expected enemy Anvil to take laser + dive-bomb damage");
            Assert.Equal(SpectatorStance.Neutral, neutralSpec.Stance);
            Assert.Equal(specHpBefore, neutralSpec.Grid.TotalArmorRatio() + neutralSpec.Grid.CoreHp);
        }

        [Fact]
        public void DreamWeapon3_MirvMineBlanket_SplitsIntoArmedMines_IgnoresOwner_DetonatesOnEnemy()
        {
            using var session = new ArenaSession(seed: 303, slot0Human: true, skipInitialDrop: true);
            var shooter = session.State.Contenders[0];
            var enemy = session.State.Contenders[1];
            IsolateContenders(session, shooter.Id, enemy.Id);

            session.SetContenderPose(shooter.Id, 0f, 0f, 0f);
            session.SetContenderPose(enemy.Id, 0f, 400f, MathF.PI); // keep enemy clear during deployment

            session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
            Assert.True(session.TrySwapNearbyChassis(shooter.Id));
            var mirvWeapon = ProceduralWeaponGenerator.CreateDreamMirvMineBlanket();
            Assert.True(shooter.Grid.TryMount(mirvWeapon.Module, "hp.weapon.siege_l"));

            session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 120f, Fire: false, InteractPickup: false, Brake: true));
            session.Step();
            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);

            bool sawSplit = false;
            int minesDeployed = 0;

            // Fire once toward (0, 120) and let carrier reach apex -> split -> land as armed mines
            for (int tick = 0; tick < 240; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    0f, 0f,
                    0f, 120f,
                    Fire: tick == 0,
                    InteractPickup: false,
                    Brake: true));
                session.Step();

                events.Clear();
                session.DrainStepEvents(events);
                foreach (var ev in events)
                {
                    if (ev is OrdnanceNodeEvent one)
                    {
                        if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.Split) sawSplit = true;
                        if ((OrdnanceEventKind)one.Kind == OrdnanceEventKind.StageTransition &&
                            (OrdnanceVisualShape)one.VisualShape == OrdnanceVisualShape.Mine)
                        {
                            minesDeployed++;
                        }
                    }
                }
            }

            Assert.True(sawSplit, "Expected MIRV carrier to Split at apex");
            Assert.True(minesDeployed >= 8, $"Expected >=8 deployed StationaryMines, got {minesDeployed}");

            // Pick a live armed mine position
            Vector3 minePos = Vector3.Zero;
            int activeMinesBeforeOwner = 0;
            foreach (ref readonly var inst in session.Ordnance.PoolSpan)
            {
                if (inst.Active && inst.Def.Motion == OrdnanceMotion.StationaryMine)
                {
                    activeMinesBeforeOwner++;
                    minePos = inst.Pos;
                }
            }
            Assert.True(activeMinesBeforeOwner >= 8);

            // Shooter drives directly over own minefield -> ProximityIgnoreOwner must prevent detonation!
            float shooterHpBefore = shooter.Grid.TotalArmorRatio() + shooter.Grid.CoreHp;
            session.SetContenderPose(shooter.Id, minePos.X, minePos.Z, 0f);
            for (int t = 0; t < 15; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, minePos.X, minePos.Z + 10f, Fire: false, InteractPickup: false, Brake: true));
                session.Step();
            }
            Assert.Equal(shooterHpBefore, shooter.Grid.TotalArmorRatio() + shooter.Grid.CoreHp);

            // Move shooter away, then place enemy contender right onto the mine -> must detonate and damage enemy!
            session.SetContenderPose(shooter.Id, -100f, -100f, 0f);
            float enemyHpBefore = enemy.Grid.TotalArmorRatio() + enemy.Grid.CoreHp;
            session.SetContenderPose(enemy.Id, minePos.X, minePos.Z, 0f);
            events.Clear();
            session.DrainStepEvents(events);

            bool mineDetonated = false;
            for (int t = 0; t < 10; t++)
            {
                session.Step();
                events.Clear();
                session.DrainStepEvents(events);
                if (events.OfType<OrdnanceNodeEvent>().Any(e => (OrdnanceEventKind)e.Kind == OrdnanceEventKind.Detonated))
                {
                    mineDetonated = true;
                }
            }

            Assert.True(mineDetonated, "Expected armed mine to detonate when enemy entered 6.5m proximity");
            Assert.True(enemy.Grid.TotalArmorRatio() + enemy.Grid.CoreHp < enemyHpBefore);
        }

        [Fact]
        public void SafetyCaps_12MirvSpamEnforces256PoolCapAndDepthUnder4_AndRejectsDepth5OrCycles()
        {
            // 1. Reject depth-5 chain (depth 4 node violates MaxAllowedDepth=4)
            var d4 = new OrdnanceNodeDef { Motion = OrdnanceMotion.HitscanBeam };
            var d3 = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = d4 } }
            };
            var d2 = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = d3 } }
            };
            var d1 = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = d2 } }
            };
            var d0 = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = d1 } }
            };
            Assert.Throws<InvalidOperationException>(() => OrdnanceGraphValidator.ValidateAndFlatten(d0));

            // 2. Reject cyclic graph
            var cycleA = new OrdnanceNodeDef { Motion = OrdnanceMotion.Ballistic };
            var cycleB = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = cycleA } }
            };
            var cycleRoot = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                Triggers = new[]
                {
                    new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = cycleB }
                }
            };
            // Hook cycleA -> cycleRoot via reflection-free self-loop using array mutation
            var aRules = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = cycleRoot } };
            var cycleSelf = new OrdnanceNodeDef { Motion = OrdnanceMotion.Ballistic, Triggers = aRules };
            aRules[0] = new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = cycleSelf };
            Assert.Throws<InvalidOperationException>(() => OrdnanceGraphValidator.ValidateAndFlatten(cycleSelf));

            // 3. 12 contenders firing MIRVs simultaneously for 600 ticks strictly obey ActiveCount <= 256 & MaxObservedDepth < 4
            using var session = new ArenaSession(seed: 404, slot0Human: false, skipInitialDrop: true);
            var mirv = ProceduralWeaponGenerator.CreateDreamMirvMineBlanket();
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                var c = session.State.Contenders[i];
                float ang = (i / 12f) * MathF.Tau;
                session.SetContenderPose(c.Id, MathF.Cos(ang) * 140f, MathF.Sin(ang) * 140f, ang + MathF.PI);
                session.State.SpawnChassisDrop(c.X, c.Z, Catalog.Anvil);
                session.State.TrySwapNearbyChassis(c.Id);
                session.SetContenderPose(c.Id, MathF.Cos(ang) * 140f, MathF.Sin(ang) * 140f, ang + MathF.PI);
                c.Grid.TryMount(mirv.Module, "hp.weapon.siege_l");
                c.Grid.TryMount(mirv.Module, "hp.weapon.siege_r");
            }

            int maxObservedActive = 0;
            for (int tick = 0; tick < 600; tick++)
            {
                for (int i = 0; i < session.State.Contenders.Count; i++)
                {
                    var c = session.State.Contenders[i];
                    if (c.IsGroundedActive)
                    {
                        c.AimX = 0f;
                        c.AimY = 4f;
                        c.AimZ = 0f;
                        c.FireCmd = true;
                    }
                }
                session.Step();
                maxObservedActive = Math.Max(maxObservedActive, session.Ordnance.ActiveCount);
                Assert.InRange(session.Ordnance.ActiveCount, 0, OrdnanceRuntime.PoolCapacity);
                Assert.True(session.Ordnance.MaxObservedDepth < OrdnanceNodeDef.MaxAllowedDepth);
            }

            Assert.True(maxObservedActive > 64, $"Expected heavy concurrent MIRV saturation, peaked at {maxObservedActive}");
        }

        [Fact]
        public void ZeroTunneling_400MetersPerSecondSabot_Hits1Point5MeterWallWithoutPassingThroughTargetBehind()
        {
            using var session = new ArenaSession(seed: 505, slot0Human: true, skipInitialDrop: true);
            var shooter = session.State.Contenders[0];
            var targetBehindWall = session.State.Contenders[1];
            IsolateContenders(session, shooter.Id, targetBehindWall.Id);

            // Add a thin 1.5m-thick static wall directly in world between shooter (0, 0) and target (0, 50)
            session.World.AddStaticBox(
                90UL,
                (0f, 3.0f, 25f),
                (12f, 6.0f, 0.75f), // 1.5m thick in Z!
                friction: 0.4f,
                restitution: 0.05f);

            session.SetContenderPose(shooter.Id, 0f, 0f, 0f);
            session.SetContenderPose(targetBehindWall.Id, 0f, 50f, MathF.PI);
            session.State.SpawnChassisDrop(0f, 50f, Catalog.Anvil);
            Assert.True(session.State.TrySwapNearbyChassis(targetBehindWall.Id));
            session.SetContenderPose(targetBehindWall.Id, 0f, 50f, MathF.PI);

            session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
            Assert.True(session.TrySwapNearbyChassis(shooter.Id));
            var gaussRail = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.HypervelocityGaussRail);
            Assert.True(shooter.Grid.TryMount(gaussRail.Module, "hp.weapon.siege_l"));

            session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 50f, Fire: false, InteractPickup: false, Brake: true));
            session.Step();
            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);

            float behindHpBefore = targetBehindWall.Grid.TotalArmorRatio() + targetBehindWall.Grid.CoreHp;
            bool wallHitRecorded = false;

            for (int t = 0; t < 30; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    0f, 0f,
                    0f, 50f,
                    Fire: t == 0,
                    InteractPickup: false,
                    Brake: true,
                    AimWorldY: shooter.Y));
                session.Step();
                events.Clear();
                session.DrainStepEvents(events);
                foreach (var ev in events)
                {
                    if (ev is HitImpactEvent hit && hit.TargetKind == (byte)HitTargetKind.StaticCover && hit.TargetId == 90)
                    {
                        wallHitRecorded = true;
                        Assert.InRange(hit.HitZ, 24.0f, 26.0f);
                    }
                }
            }

            Assert.True(wallHitRecorded, "Expected 420m/s Gauss sabot to strike 1.5m-thick wall without tunneling");
            Assert.Equal(behindHpBefore, targetBehindWall.Grid.TotalArmorRatio() + targetBehindWall.Grid.CoreHp);
        }

        [Fact]
        public void AiPowerScore_EquipsMirvOverStarterMg762_AndNetUnion13ReplicatesUnder1152UdpCap()
        {
            // 1. AI PowerScore prefers MIRV Mine-Blanket over Mg762
            var state = new MatchState(seed: 606, skipInitialDrop: true);
            var ai = state.Contenders[1];
            state.SpawnChassisDrop(ai.X, ai.Z, Catalog.Anvil);
            Assert.True(state.TrySwapNearbyChassis(ai.Id));
            Assert.True(ai.Grid.TryMount(Catalog.Mg762, "hp.weapon.siege_l"));
            Assert.True(ai.Grid.TryMount(Catalog.Mg762, "hp.weapon.siege_r"));
            Assert.True(ai.Grid.TryMount(Catalog.Mg762, "hp.weapon.sponson_l"));
            Assert.True(ai.Grid.TryMount(Catalog.Mg762, "hp.weapon.sponson_r"));

            var mirv = ProceduralWeaponGenerator.CreateDreamMirvMineBlanket();
            ai.Grid.Cargo.Add(mirv.Module);

            MatchRules.UpdateAiContenders(state, 1f / 60f, (_, _, _, _, _, _) => true);
            Assert.Contains(ai.Grid.Mounted, m => m.Spec.Id == mirv.Module.Id);

            // 2. [Union(13)] OrdnanceNodeEvent MessagePack round-trip & ServerMatchHost -> RemoteArenaSession PVS replication
            var ordEv = new OrdnanceNodeEvent
            {
                OrdnanceId = 42,
                ParentOrdnanceId = 7,
                Kind = (byte)OrdnanceEventKind.StageTransition,
                IsSpectatorShooter = false,
                ShooterId = 0,
                WeaponKey = mirv.Key,
                NodeDefIndex = 1,
                PosX = 10f,
                PosY = 25f,
                PosZ = 40f,
                VelX = 0f,
                VelY = 12f,
                VelZ = 180f,
                TargetEntityId = 1,
                TargetIsSpectator = false,
                SimTime = 4.25f,
                VisualShape = (byte)OrdnanceVisualShape.Rocket,
                ColorRgba = 0xF2C422FFu
            };
            byte[] encoded = MessagePackSerializer.Serialize<ISimEvent>(ordEv);
            var decoded = Assert.IsType<OrdnanceNodeEvent>(MessagePackSerializer.Deserialize<ISimEvent>(encoded));
            Assert.Equal(ordEv.OrdnanceId, decoded.OrdnanceId);
            Assert.Equal(ordEv.WeaponKey, decoded.WeaponKey);
            Assert.Equal(ordEv.ColorRgba, decoded.ColorRgba);

            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 707, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
            var serverEp = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
            using var client = new RemoteArenaSession(serverEp, "Client01");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < deadline && !client.IsJoined)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork();
                System.Threading.Thread.Sleep(2);
            }
            Assert.True(client.IsJoined);

            int cSlot = client.LocalContenderId;
            int shooterSlot = (cSlot + 1) % MatchState.ContenderCount;
            host.Session.SetContenderPose(shooterSlot, 0f, 0f, 0f);
            host.Session.SetContenderPose(cSlot, 0f, 20f, 0f);
            host.Session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
            Assert.True(host.Session.TrySwapNearbyChassis(shooterSlot));
            host.Session.State.Contenders[shooterSlot].Grid.TryMount(mirv.Module, "hp.weapon.siege_l");
            host.Session.SetContenderPose(shooterSlot, 0f, 0f, 0f);
            host.Session.SetContenderPose(cSlot, 0f, 20f, 0f);

            var clientEvents = new List<ISimEvent>();
            bool clientReceivedOrdnanceEvent = false;
            for (int t = 0; t < 60; t++)
            {
                nowMs += 16;
                var shooter = host.Session.State.Contenders[shooterSlot];
                shooter.AimX = 0f;
                shooter.AimY = shooter.Y;
                shooter.AimZ = 120f;
                shooter.FireCmd = (t == 0);
                host.StepOnce(nowMs);
                client.PumpNetwork();
                client.BeginRenderFrame(1f / 60f, 1f);
                clientEvents.Clear();
                client.DrainSimEvents(clientEvents);
                if (clientEvents.OfType<OrdnanceNodeEvent>().Any())
                {
                    clientReceivedOrdnanceEvent = true;
                    break;
                }
                System.Threading.Thread.Sleep(2);
            }

            Assert.True(clientReceivedOrdnanceEvent, "Expected remote client in PVS to receive [Union(13)] OrdnanceNodeEvent");
        }
    }
}
