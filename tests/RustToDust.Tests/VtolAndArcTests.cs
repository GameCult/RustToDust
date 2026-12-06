using System;
using System.Linq;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class VtolAndArcTests
    {
        private static void IsolateContenders(ArenaSession session, params int[] keepIds)
        {
            var keep = keepIds.ToHashSet();
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                var c = session.State.Contenders[i];
                if (!keep.Contains(c.Id))
                {
                    session.SetContenderPose(c.Id, -650f + i * 10f, -650f);
                }
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                var s = session.State.Spectators.Spectators[i];
                session.SetSpectatorPose(s.Id, 650f, -650f + i * 4f);
            }
        }

        [Fact]
        public void Vtol_HornetAndCondor_ClimbHoverAndDescendViaVerticalThrottle()
        {
            foreach (var vtolSpec in new[] { Catalog.Hornet, Catalog.Condor })
            {
                using var session = new ArenaSession(seed: 42, slot0Human: true);
                IsolateContenders(session, 0);
                var player = session.State.Contenders[0];
                session.SetContenderPose(player.Id, 0f, 0f, 0f);

                session.State.SpawnChassisDrop(player.X, player.Z, vtolSpec);
                Assert.True(session.TrySwapNearbyChassis(0));
                Assert.Equal(vtolSpec.Id, player.Grid.Spec.Id);
                Assert.True(player.Grid.Spec.IsVtol);

                float gh0 = session.State.Terrain.SampleHeight(player.X, player.Z);
                float initialAgl = player.Y - vtolSpec.HalfHeight - gh0;

                // Climb with VerticalThrottle = +1 for 2.5s (150 ticks)
                for (int t = 0; t < 150; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0.4f, 0.1f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: 1f));
                    session.Step();
                }

                float ghClimbed = session.State.Terrain.SampleHeight(player.X, player.Z);
                float climbedAgl = player.Y - vtolSpec.HalfHeight - ghClimbed;
                Assert.True(climbedAgl > initialAgl + 12f,
                    $"{vtolSpec.Id}: expected climb > 12m, got initial={initialAgl:F2}m -> climbed={climbedAgl:F2}m");
                Assert.True(climbedAgl <= vtolSpec.HoverMaxAltitudeM + 2.0f,
                    $"{vtolSpec.Id}: exceeded HoverMaxAltitudeM {vtolSpec.HoverMaxAltitudeM}m (got {climbedAgl:F2}m)");

                // Hold hover with VerticalThrottle = 0 for 2.0s (120 ticks) -> settles to TargetHoverAltAgl and holds steady
                for (int t = 0; t < 60; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: 0f));
                    session.Step();
                }
                float ghSettled = session.State.Terrain.SampleHeight(player.X, player.Z);
                float settledAgl = player.Y - vtolSpec.HalfHeight - ghSettled;
                for (int t = 0; t < 60; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: 0f));
                    session.Step();
                }
                float ghHeld = session.State.Terrain.SampleHeight(player.X, player.Z);
                float heldAgl = player.Y - vtolSpec.HalfHeight - ghHeld;
                Assert.InRange(heldAgl, player.TargetHoverAltAgl - 1.5f, player.TargetHoverAltAgl + 1.5f);
                Assert.InRange(heldAgl, settledAgl - 1.0f, settledAgl + 1.0f);

                // Descend with VerticalThrottle = -1 for 3s (180 ticks) - should settle smoothly near 2.5m clearance
                for (int t = 0; t < 180; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: -1f));
                    session.Step();
                }
                float ghDesc = session.State.Terrain.SampleHeight(player.X, player.Z);
                float descAgl = player.Y - vtolSpec.HalfHeight - ghDesc;
                Assert.True(descAgl < heldAgl - 8f, $"{vtolSpec.Id}: expected descent from {heldAgl:F2}m, got {descAgl:F2}m");
                Assert.InRange(descAgl, 1.5f, 4.5f);
            }
        }

        [Fact]
        public void MwllTriangle_ZenithBlindSpot_MainCannonBlocked_WideArcPdAndDistantGroundRigHit()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true);
            var player = session.State.Contenders[0];
            var overheadVtol = session.State.Contenders[1];
            var distantGroundRig = session.State.Contenders[2];
            IsolateContenders(session, player.Id, overheadVtol.Id);

            // Swap player to Anvil (heavy tracked tank, weapons capped at +30 deg pitch)
            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal("anvil", player.Grid.Spec.Id);

            // Swap contender 1 to Hornet and position it high overhead (~14m horizontal, ~38m above player => ~+69 deg pitch!)
            session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f);
            session.State.SpawnChassisDrop(0f, 14f, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(overheadVtol.Id));
            Assert.Equal("hornet", overheadVtol.Grid.Spec.Id);
            session.SetBotBrain(overheadVtol.Id, new BaselineBotBrain(disableScavenging: true));
            overheadVtol.TargetHoverAltAgl = 38f;
            session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f);
            // Step once to seat bodies cleanly
            session.SetHumanInput(0, new PlayerInput(0f, 0f, overheadVtol.X, overheadVtol.Z, false, false, true, AimWorldY: overheadVtol.Y));
            session.Step();

            float vtolArmorBefore = overheadVtol.Grid.TotalArmorRatio();

            // 1. Anvil's main cannons (-10..+30 deg) CANNOT fire at +69 deg overhead VTOL
            for (int t = 0; t < 20; t++)
            {
                overheadVtol.TargetHoverAltAgl = 38f;
                session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f);
                session.SetHumanInput(0, new PlayerInput(
                    0f, 0f,
                    overheadVtol.X, overheadVtol.Z,
                    Fire: true,
                    InteractPickup: false,
                    Brake: true,
                    AimWorldY: overheadVtol.Y));
                session.Step();
            }
            Assert.True(player.AllWeaponsOutOfArc,
                $"Expected Anvil main cannons to report AllWeaponsOutOfArc (in={player.InArcWeaponCount}, out={player.OutOfArcWeaponCount}, pY={player.Y:F1}, vY={overheadVtol.Y:F1}, vSpec={overheadVtol.Grid.Spec.Id}, vAlt={overheadVtol.TargetHoverAltAgl:F1}, vAlive={overheadVtol.Alive}, vPos=({overheadVtol.X:F1},{overheadVtol.Z:F1}))");
            Assert.All(player.Grid.Mounted.Where(m => m.Spec.Kind == HardpointKind.Weapon), w => Assert.Equal(0f, w.Cooldown));
            Assert.Equal(vtolArmorBefore, overheadVtol.Grid.TotalArmorRatio());

            // 2. Mount a 1x1 Wide-Arc PointDefenseFlak (-10..+85 deg) onto Anvil's hp.weapon.sponson_r -> CAN hit overhead VTOL!
            Assert.True(player.Grid.TryMount(Catalog.PointDefenseFlak, "hp.weapon.sponson_r"));
            int pdTracers = 0;
            for (int t = 0; t < 25; t++)
            {
                overheadVtol.TargetHoverAltAgl = 38f;
                session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f);
                session.SetHumanInput(0, new PlayerInput(
                    0f, 0f,
                    overheadVtol.X, overheadVtol.Z,
                    Fire: true,
                    InteractPickup: false,
                    Brake: true,
                    AimWorldY: overheadVtol.Y));
                session.Step();
                pdTracers += session.State.Tracers.Count;
            }
            Assert.False(player.AllWeaponsOutOfArc, "Expected Wide-Arc PD module to clear overhead out-of-arc block");
            Assert.True(pdTracers > 0, "Expected Wide-Arc PD to fire at overhead VTOL");
            Assert.True(overheadVtol.Grid.TotalArmorRatio() < vtolArmorBefore,
                "Expected Wide-Arc PD burst to damage overhead VTOL");

            // 3. Second ground rig (Anvil, MaxPitchDeg = 30 deg) placed 140m away (~+15 deg pitch) CAN hit the overhead VTOL!
            session.SetContenderPose(distantGroundRig.Id, 0f, 154f, MathF.PI);
            session.State.SpawnChassisDrop(0f, 154f, Catalog.Anvil);
            Assert.True(session.State.TrySwapNearbyChassis(distantGroundRig.Id));
            Assert.True(distantGroundRig.Grid.TryMount(Catalog.Autocannon, "hp.weapon.siege_l"));
            session.SetContenderPose(distantGroundRig.Id, 0f, 154f, MathF.PI);
            // Unmount player's PD so only distant rig shoots now
            player.Grid.TryMount(Catalog.Mg762, "hp.weapon.sponson_r");

            float vtolArmorBeforeDistant = overheadVtol.Grid.TotalArmorRatio();
            for (int t = 0; t < 90; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, -20f, false, false, true));
                session.Step();
            }
            Assert.True(overheadVtol.Grid.TotalArmorRatio() < vtolArmorBeforeDistant,
                "Expected distant ground rig 140m away (~15 deg pitch) to hit the hovering Hornet inside its 30 deg cannon arc");
        }

        [Fact]
        public void GroundRigWithWideArcPd_AutoTracksNearbyAirborneVtolWithoutManualFire()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true);
            var player = session.State.Contenders[0];
            var overheadVtol = session.State.Contenders[1];
            IsolateContenders(session, player.Id, overheadVtol.Id);

            // Swap player to Jackal, mount Wide-Arc PD, leave Fire = false and aim elsewhere!
            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            Assert.True(player.Grid.TryMount(Catalog.PointDefenseFlak, "hp.weapon.roof"));

            session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);
            session.State.SpawnChassisDrop(20f, 25f, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(overheadVtol.Id));
            Assert.Equal("hornet", overheadVtol.Grid.Spec.Id);
            session.SetBotBrain(overheadVtol.Id, new BaselineBotBrain(disableScavenging: true));
            overheadVtol.TargetHoverAltAgl = 28f;
            session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);

            float vtolArmorBefore = overheadVtol.Grid.TotalArmorRatio();
            bool sawAutoTracer = false;
            for (int t = 0; t < 45; t++)
            {
                overheadVtol.TargetHoverAltAgl = 28f;
                session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: 0f,
                    AimWorldZ: -50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: true));
                session.Step();
                if (session.State.Tracers.Count > 0)
                {
                    sawAutoTracer = true;
                }
            }

            Assert.True(sawAutoTracer, "Expected auto-PD to fire tracers at airborne VTOL within 140m even while Fire=false");
            Assert.True(overheadVtol.Grid.TotalArmorRatio() < vtolArmorBefore,
                $"Expected auto-PD tracking to hit airborne VTOL (before={vtolArmorBefore:F3}, after={overheadVtol.Grid.TotalArmorRatio():F3}, vY={overheadVtol.Y:F1}, vSpec={overheadVtol.Grid.Spec.Id}, tracers={session.State.Tracers.Count}, lastTracer={(session.State.Tracers.Count > 0 ? $"{session.State.Tracers[^1].EndX:F1},{session.State.Tracers[^1].EndY:F1},{session.State.Tracers[^1].EndZ:F1}" : "none")})");
        }

        [Fact]
        public void QuickBolt_MountsScavengedModuleIntoEmptyMatchingHardpointBeforeCargo()
        {
            var state = new MatchState(seed: 42, skipInitialDrop: true);
            var player = state.Contenders[0];
            player.IsHuman = true;

            // Swap to Anvil (starter Jackal transfers 1 weapon into hp.weapon.sponson_l, leaving hp.weapon.siege_l, hp.weapon.siege_r, hp.weapon.sponson_r empty!)
            state.SpawnChassisDrop(player.X, player.Z, Catalog.Anvil);
            Assert.True(state.TrySwapNearbyChassis(0));
            Assert.Null(player.Grid.GetMountedOn("hp.weapon.siege_l"));
            int cargoBefore = player.Grid.Cargo.Count;

            // Drop 1x1 PointDefenseFlak right at player and press [E]
            state.SpawnModuleDrop(player.X + 0.5f, player.Z, Catalog.PointDefenseFlak);
            MatchRules.ApplyHumanInput(state, 0, new PlayerInput(
                0f, 0f, player.X, player.Z + 10f,
                Fire: false,
                InteractPickup: true,
                Brake: false));

            // Must bolt straight onto empty hp.weapon.siege_l, NOT Cargo!
            var mountedSiege = player.Grid.GetMountedOn("hp.weapon.siege_l");
            Assert.NotNull(mountedSiege);
            Assert.Equal(Catalog.PointDefenseFlak.Id, mountedSiege!.Spec.Id);
            Assert.Equal(cargoBefore, player.Grid.Cargo.Count);
            Assert.Equal(BroadcastKind.QuickBolt, state.Broadcast.Latest?.Kind);

            // Now fill remaining weapon slots; next weapon pickup must fall back to Cargo!
            Assert.True(player.Grid.TryMount(Catalog.Autocannon, "hp.weapon.siege_r"));
            Assert.True(player.Grid.TryMount(Catalog.Mg762, "hp.weapon.sponson_r"));
            state.SpawnModuleDrop(player.X + 0.5f, player.Z, Catalog.Flak);
            MatchRules.ApplyHumanInput(state, 0, new PlayerInput(
                0f, 0f, player.X, player.Z + 10f,
                Fire: false,
                InteractPickup: true,
                Brake: false));

            Assert.Equal(cargoBefore + 1, player.Grid.Cargo.Count);
            Assert.Equal(Catalog.Flak.Id, player.Grid.Cargo[^1].Id);
        }

        [Fact]
        public void Vtol_ReverseIntoTallMesaAndCliffDrop_ZeroUndergroundTicks()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            IsolateContenders(session, player.Id);

            // Pick the tallest Mesa in generated terrain
            TerrainBrush tallMesa = default;
            float bestHeight = -1f;
            for (int i = 0; i < session.State.Terrain.Brushes.Count; i++)
            {
                var b = session.State.Terrain.Brushes[i];
                if (b.Kind == TerrainBrushKind.Mesa && b.HeightDelta > bestHeight)
                {
                    bestHeight = b.HeightDelta;
                    tallMesa = b;
                }
            }
            Assert.True(bestHeight >= 22f, "Expected a tall Mesa in seed 42");

            session.State.SpawnChassisDrop(player.X, player.Z, Catalog.Hornet);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal("hornet", player.Grid.Spec.Id);

            // 1. Reverse (-Z/+X away from yaw) straight into the tall Mesa cliff face
            float startX = tallMesa.X - tallMesa.RadiusX - 24f;
            session.SetContenderPose(player.Id, startX, tallMesa.Z, -MathF.PI * 0.5f); // facing -X so Throttle=-1 reverses into +X Mesa
            player.TargetHoverAltAgl = 10f;

            float minReverseAgl = float.PositiveInfinity;
            int undergroundReverseTicks = 0;
            for (int t = 0; t < 240; t++)
            {
                session.SetHumanInput(0, new PlayerInput(-1f, 0f, player.X - 30f, player.Z, false, false, false));
                session.Step();
                float gh = session.State.Terrain.SampleHeight(player.X, player.Z);
                float agl = (player.Y - player.Grid.Spec.HalfHeight) - gh;
                if (agl < minReverseAgl) minReverseAgl = agl;
                if (agl < 0f) undergroundReverseTicks++;
            }

            Assert.Equal(0, undergroundReverseTicks);
            Assert.True(minReverseAgl >= 0.5f, $"Reverse into +{bestHeight:F1}m mesa dipped too low: minAgl={minReverseAgl:F2}m");

            // 2. Drive off the Mesa cliff edge onto the surrounding plain (must never slam underground)
            session.SetContenderPose(player.Id, tallMesa.X + tallMesa.RadiusX * 0.15f, tallMesa.Z, MathF.PI * 0.5f); // facing +X off edge
            player.TargetHoverAltAgl = 10f;
            // Re-seat on plateau top
            float plateauGh = session.State.Terrain.SampleHeight(player.X, player.Z);
            session.SetContenderPose(player.Id, player.X, player.Z, MathF.PI * 0.5f);
            Assert.True(plateauGh > 15f, $"Expected plateau height > 15m, got {plateauGh:F2}m");

            float minDropAgl = float.PositiveInfinity;
            int undergroundDropTicks = 0;
            for (int t = 0; t < 240; t++)
            {
                session.SetHumanInput(0, new PlayerInput(1f, 0f, player.X + 30f, player.Z, false, false, false));
                session.Step();
                float gh = session.State.Terrain.SampleHeight(player.X, player.Z);
                float agl = (player.Y - player.Grid.Spec.HalfHeight) - gh;
                if (agl < minDropAgl) minDropAgl = agl;
                if (agl < 0f) undergroundDropTicks++;
            }

            Assert.Equal(0, undergroundDropTicks);
            Assert.True(minDropAgl >= 0.5f, $"Cliff drop off +{bestHeight:F1}m mesa dipped too low: minAgl={minDropAgl:F2}m");
        }

        [Fact]
        public void Vtol_OverheatedEngineToZeroPerf_LosesClimbAuthorityAndSinksTowardMinClearance()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true);
            var player = session.State.Contenders[0];
            IsolateContenders(session, player.Id);

            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
            Assert.True(session.TrySwapNearbyChassis(0));

            // Establish steady 20m hover
            player.TargetHoverAltAgl = 20f;
            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            for (int t = 0; t < 45; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 30f, false, false, false));
                session.Step();
            }
            float hoverAglBefore = (player.Y - player.Grid.Spec.HalfHeight) - session.State.Terrain.SampleHeight(player.X, player.Z);
            Assert.InRange(hoverAglBefore, 17.5f, 22.5f);

            // Overheat engine to Performance == 0.00 continuously during sink check
            for (int t = 0; t < 150; t++)
            {
                player.Grid.InjectHardpointHeat("hp.engine.core", 15000f);
                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 30f, false, false, false, VerticalThrottle: 1f));
                session.Step();
            }

            float hoverAglAfter = (player.Y - player.Grid.Spec.HalfHeight) - session.State.Terrain.SampleHeight(player.X, player.Z);
            Assert.Equal(0f, player.Grid.ComputeEngineThermalPerformance(), precision: 2);
            Assert.True(hoverAglAfter < hoverAglBefore - 5f,
                $"Expected overheated VTOL (enginePerf=0.00) to sink from {hoverAglBefore:F2}m, got {hoverAglAfter:F2}m");
            Assert.True(hoverAglAfter >= 0.5f, $"Overheated sink went underground: {hoverAglAfter:F2}m");
        }

        [Fact]
        public void StrippedZeroArmorHardpoint_DisablesManualFireAndAutoPointDefense()
        {
            // 1. Manual FireMountedWeapons disabled when hardpoint armor == 0
            using (var session = new ArenaSession(seed: 42, slot0Human: true))
            {
                var player = session.State.Contenders[0];
                var target = session.State.Contenders[1];
                IsolateContenders(session, player.Id, target.Id);

                session.SetContenderPose(player.Id, 0f, 0f, 0f);
                session.SetContenderPose(target.Id, 0f, 30f, MathF.PI);
                target.Grid.Mounted.RemoveAll(m => m.Spec.Kind == HardpointKind.Weapon);
                float targetArmorBefore = target.Grid.TotalArmorRatio();

                var roofHp = player.Grid.FindHardpoint("hp.weapon.roof");
                Assert.NotNull(roofHp);
                Assert.True(player.Grid.IsHardpointOperational(roofHp!));

                // Strip all armor cells under hp.weapon.roof to 0
                for (int dy = 0; dy < roofHp!.Height; dy++)
                {
                    for (int dx = 0; dx < roofHp.Width; dx++)
                    {
                        player.Grid.Armor[roofHp.X + dx, roofHp.Y + dy] = 0f;
                    }
                }
                Assert.False(player.Grid.IsHardpointOperational(roofHp));

                int tracersFired = 0;
                for (int t = 0; t < 20; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, target.X, target.Z, Fire: true, InteractPickup: false, Brake: true, AimWorldY: target.Y));
                    session.Step();
                    tracersFired += session.State.Tracers.Count(tr =>
                        MathF.Abs(tr.StartX - player.X) < 10f && MathF.Abs(tr.StartZ - player.Z) < 10f);
                }

                Assert.Equal(0, tracersFired);
                Assert.Equal(targetArmorBefore, target.Grid.TotalArmorRatio());
                Assert.True(player.DisabledWeaponCount > 0);
                Assert.All(player.Grid.Mounted.Where(m => m.Spec.Kind == HardpointKind.Weapon), w => Assert.Equal(0f, w.Cooldown));
            }

            // 2. Auto-PD TryAutoPointDefenseFire disabled when PD hardpoint armor == 0
            using (var session = new ArenaSession(seed: 42, slot0Human: true))
            {
                var player = session.State.Contenders[0];
                var overheadVtol = session.State.Contenders[1];
                IsolateContenders(session, player.Id, overheadVtol.Id);

                session.SetContenderPose(player.Id, 0f, 0f, 0f);
                Assert.True(player.Grid.TryMount(Catalog.PointDefenseFlak, "hp.weapon.roof"));
                var roofHp = player.Grid.FindHardpoint("hp.weapon.roof")!;
                for (int dy = 0; dy < roofHp.Height; dy++)
                {
                    for (int dx = 0; dx < roofHp.Width; dx++)
                    {
                        player.Grid.Armor[roofHp.X + dx, roofHp.Y + dy] = 0f;
                    }
                }
                Assert.False(player.Grid.IsHardpointOperational(roofHp));

                session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);
                session.State.SpawnChassisDrop(20f, 25f, Catalog.Hornet);
                Assert.True(session.State.TrySwapNearbyChassis(overheadVtol.Id));
                overheadVtol.Grid.Mounted.RemoveAll(m => m.Spec.Kind == HardpointKind.Weapon);
                session.SetBotBrain(overheadVtol.Id, new BaselineBotBrain(disableScavenging: true));
                overheadVtol.TargetHoverAltAgl = 28f;
                session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);

                float vtolArmorBefore = overheadVtol.Grid.TotalArmorRatio();
                int pdTracers = 0;
                for (int t = 0; t < 45; t++)
                {
                    overheadVtol.TargetHoverAltAgl = 28f;
                    session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, -50f, Fire: false, InteractPickup: false, Brake: true));
                    session.Step();
                    pdTracers += session.State.Tracers.Count(tr =>
                        MathF.Abs(tr.StartX - player.X) < 10f && MathF.Abs(tr.StartZ - player.Z) < 10f);
                }

                Assert.Equal(0, pdTracers);
                Assert.Equal(vtolArmorBefore, overheadVtol.Grid.TotalArmorRatio());
            }
        }

        [Fact]
        public void SwapChassis_VtolToGroundToVtol_ResetsTargetHoverAltAgl()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true);
            var player = session.State.Contenders[0];
            IsolateContenders(session, player.Id);

            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal(10f, player.TargetHoverAltAgl);

            player.TargetHoverAltAgl = 42f;
            player.VerticalThrottleCmd = 1f;

            // Swap to ground rig
            session.State.SpawnChassisDrop(player.X, player.Z, Catalog.Jackal);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal(3.0f, player.TargetHoverAltAgl);
            Assert.Equal(0f, player.VerticalThrottleCmd);

            // Swap back to VTOL -> must spawn cleanly at 10m hover, NOT stale 42m
            session.State.SpawnChassisDrop(player.X, player.Z, Catalog.Condor);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal(10.0f, player.TargetHoverAltAgl);
            Assert.Equal(0f, player.VerticalThrottleCmd);
            float gh = session.State.Terrain.SampleHeight(player.X, player.Z);
            float agl = (player.Y - player.Grid.Spec.HalfHeight) - gh;
            Assert.InRange(agl, 9.5f, 10.5f);
        }

        [Fact]
        public void InteractPickup_UsesUnifiedNearestDropPriority_ChassisCloserThanModule()
        {
            var state = new MatchState(seed: 42, skipInitialDrop: true);
            var player = state.Contenders[0];
            player.IsHuman = true;

            // Remove pre-scattered drops near player to keep test deterministic
            state.GroundDrops.Clear();

            var modDrop = state.SpawnModuleDrop(player.X + 3.0f, player.Z, Catalog.Flak);
            var chassisDrop = state.SpawnChassisDrop(player.X + 0.5f, player.Z, Catalog.Anvil);

            var nearest = state.FindNearestInteractableDrop(0);
            Assert.Same(chassisDrop, nearest);

            MatchRules.ApplyHumanInput(state, 0, new PlayerInput(
                0f, 0f, player.X, player.Z + 10f,
                Fire: false,
                InteractPickup: true,
                Brake: false));

            Assert.Equal(Catalog.Anvil.Id, player.Grid.Spec.Id);
            Assert.True(chassisDrop.PickedUp);
            Assert.False(modDrop.PickedUp);
        }
    }
}
