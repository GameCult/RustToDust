using System;
using System.Linq;
using System.Numerics;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Common;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;
using Ymir.Box3D;

namespace RustToDust.Tests
{
    public sealed class VtolAndArcTests
    {
        private readonly ITestOutputHelper _output;

        public VtolAndArcTests(ITestOutputHelper output)
        {
            _output = output;
        }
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

                // Climb with VerticalThrottle = +1 for 2.75s (165 ticks) -> climbs freely past HoverMaxAltitudeM without overheating
                for (int t = 0; t < 165; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: 1f));
                    session.Step();
                }

                float ghClimbed = session.State.Terrain.SampleHeight(player.X, player.Z);
                float climbedAgl = player.Y - vtolSpec.HalfHeight - ghClimbed;
                Assert.True(climbedAgl > vtolSpec.HoverMaxAltitudeM + 2.0f,
                    $"{vtolSpec.Id}: expected climb past HoverMaxAltitudeM={vtolSpec.HoverMaxAltitudeM}m, got initial={initialAgl:F2}m -> climbed={climbedAgl:F2}m");

                // Hold hover with VerticalThrottle = 0 for 2.0s (120 ticks) to damp climb momentum, then hold 1.0s (60 ticks) steady
                for (int t = 0; t < 120; t++)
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
                float heldBottomY = player.Y - vtolSpec.HalfHeight;
                float heldAgl = heldBottomY - ghHeld;
                Assert.InRange(heldBottomY, player.TargetHoverAltY - 1.5f, player.TargetHoverAltY + 1.5f);
                Assert.InRange(heldAgl, settledAgl - 1.0f, settledAgl + 1.0f);

                // Descend with VerticalThrottle = -1 for 5.0s (300 ticks) -> touches down cleanly at 0m AGL with zero hover cushion
                for (int t = 0; t < 300; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: -1f));
                    session.Step();
                }
                float ghDesc = session.State.Terrain.SampleHeight(player.X, player.Z);
                float descAgl = player.Y - vtolSpec.HalfHeight - ghDesc;
                Assert.True(descAgl < heldAgl - 20f, $"{vtolSpec.Id}: expected descent from {heldAgl:F2}m, got {descAgl:F2}m");
                Assert.InRange(descAgl, -0.05f, 0.25f);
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
            session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f, vtolHoverAgl: 38f);
            // Step once to seat bodies cleanly
            session.SetHumanInput(0, new PlayerInput(0f, 0f, overheadVtol.X, overheadVtol.Z, false, false, true, AimWorldY: overheadVtol.Y));
            session.Step();

            float vtolArmorBefore = overheadVtol.Grid.TotalArmorRatio();

            // 1. Anvil's main cannons (-10..+30 deg) CANNOT fire at +69 deg overhead VTOL
            for (int t = 0; t < 20; t++)
            {
                session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f, vtolHoverAgl: 38f);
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
                $"Expected Anvil main cannons to report AllWeaponsOutOfArc (in={player.InArcWeaponCount}, out={player.OutOfArcWeaponCount}, pY={player.Y:F1}, vY={overheadVtol.Y:F1}, vSpec={overheadVtol.Grid.Spec.Id}, vAltY={overheadVtol.TargetHoverAltY:F1}, vAlive={overheadVtol.Alive}, vPos=({overheadVtol.X:F1},{overheadVtol.Z:F1}))");
            Assert.All(player.Grid.Mounted.Where(m => m.Spec.Kind == HardpointKind.Weapon), w => Assert.Equal(0f, w.Cooldown));
            Assert.Equal(vtolArmorBefore, overheadVtol.Grid.TotalArmorRatio());

            // 2. Mount a 1x1 Wide-Arc PointDefenseFlak (-10..+85 deg) onto Anvil's hp.weapon.sponson_r -> CAN hit overhead VTOL!
            Assert.True(player.Grid.TryMount(Catalog.PointDefenseFlak, "hp.weapon.sponson_r"));
            int pdTracers = 0;
            for (int t = 0; t < 25; t++)
            {
                session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f, vtolHoverAgl: 38f);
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
            session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f, vtolHoverAgl: 28f);

            float vtolArmorBefore = overheadVtol.Grid.TotalArmorRatio();
            bool sawAutoTracer = false;
            for (int t = 0; t < 45; t++)
            {
                session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f, vtolHoverAgl: 28f);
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
            session.SetContenderPose(player.Id, startX, tallMesa.Z, -MathF.PI * 0.5f, vtolHoverAgl: 10f); // facing -X so Throttle=-1 reverses into +X Mesa

            float minReverseAgl = float.PositiveInfinity;
            int undergroundReverseTicks = 0;
            for (int t = 0; t < 240; t++)
            {
                session.SetHumanInput(0, new PlayerInput(-1f, 0f, player.X - 30f, player.Z, false, false, false));
                session.Step();
                float gh = session.State.Terrain.SampleHeight(player.X, player.Z);
                float agl = (player.Y - player.Grid.Spec.HalfHeight) - gh;
                if (agl < minReverseAgl) minReverseAgl = agl;
                if (agl < -0.05f) undergroundReverseTicks++;
            }

            Assert.Equal(0, undergroundReverseTicks);
            Assert.True(minReverseAgl >= -0.05f, $"Reverse into +{bestHeight:F1}m mesa went underground: minAgl={minReverseAgl:F2}m");

            // 2. Drive off the Mesa cliff edge onto the surrounding plain (must never slam underground)
            session.SetContenderPose(player.Id, tallMesa.X + tallMesa.RadiusX * 0.15f, tallMesa.Z, MathF.PI * 0.5f, vtolHoverAgl: 10f); // facing +X off edge
            float plateauGh = session.State.Terrain.SampleHeight(player.X, player.Z);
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
                if (agl < -0.05f) undergroundDropTicks++;
            }

            Assert.Equal(0, undergroundDropTicks);
            Assert.True(minDropAgl >= -0.05f, $"Cliff drop off +{bestHeight:F1}m mesa went underground: minAgl={minDropAgl:F2}m");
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
            session.SetContenderPose(player.Id, 0f, 0f, 0f, vtolHoverAgl: 20f);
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
            Assert.True(hoverAglAfter >= -0.05f, $"Overheated sink went underground: {hoverAglAfter:F2}m");
        }

        [Fact]
        public void Vtol_UnconstrainedGroundTouchAndRoofLand_ZeroHoverCushion_SionAndDesert()
        {
            foreach (var vtolSpec in new[] { Catalog.Hornet, Catalog.Condor })
            {
                // 1. Desert: descend to 0m AGL touchdown/skim with zero bounce, then climb past HoverMaxAltitudeM
                using (var desert = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true))
                {
                    var p = desert.State.Contenders[0];
                    IsolateContenders(desert, p.Id);
                    desert.SetContenderPose(p.Id, 0f, 0f, 0f);
                    desert.State.SpawnChassisDrop(0f, 0f, vtolSpec);
                    Assert.True(desert.TrySwapNearbyChassis(0));
                    desert.SetContenderPose(p.Id, 0f, 0f, 0f, vtolHoverAgl: 8f);

                    for (int t = 0; t < 150; t++)
                    {
                        desert.SetHumanInput(0, new PlayerInput(0f, 0f, p.X, p.Z + 30f, false, false, false, VerticalThrottle: -1f));
                        desert.Step();
                    }
                    float groundAgl = (p.Y - vtolSpec.HalfHeight) - desert.State.Terrain.SampleHeight(p.X, p.Z);
                    Assert.InRange(groundAgl, -0.05f, 0.25f);

                    // Release VerticalThrottle=0 -> remains parked on ground with zero hover cushion bounce
                    float maxBounceAgl = groundAgl;
                    for (int t = 0; t < 45; t++)
                    {
                        desert.SetHumanInput(0, new PlayerInput(0f, 0f, p.X, p.Z + 30f, false, false, false, VerticalThrottle: 0f));
                        desert.Step();
                        float agl = (p.Y - vtolSpec.HalfHeight) - desert.State.Terrain.SampleHeight(p.X, p.Z);
                        if (agl > maxBounceAgl) maxBounceAgl = agl;
                    }
                    Assert.True(maxBounceAgl <= 0.25f, $"Desert {vtolSpec.Id}: bounced off 0m ground (maxAgl={maxBounceAgl:F2}m)");

                    // Climb freely past HoverMaxAltitudeM (> 55m AGL)
                    for (int t = 0; t < 300; t++)
                    {
                        desert.SetHumanInput(0, new PlayerInput(0f, 0f, p.X, p.Z + 30f, false, false, false, VerticalThrottle: 1f));
                        desert.Step();
                    }
                    float highAgl = (p.Y - vtolSpec.HalfHeight) - desert.State.Terrain.SampleHeight(p.X, p.Z);
                    Assert.True(highAgl > vtolSpec.HoverMaxAltitudeM + 10f,
                        $"Desert {vtolSpec.Id}: failed to climb past HoverMaxAltitudeM={vtolSpec.HoverMaxAltitudeM}m (got {highAgl:F2}m)");
                }

                // 2. Sion: touch down onto street (~0m AGL) and land directly onto sion_0040 roof with zero cushion bounce
                using (var sion = new ArenaSession(
                    seed: 42,
                    mapKind: ArenaMapKind.Sion,
                    slot0Human: true,
                    skipInitialDrop: true,
                    startInLobby: false,
                    squadSize: 1,
                    enableBackgroundCollisionWarm: false,
                    enableCameraDrones: false))
                {
                    var p = sion.State.Contenders[0];
                    IsolateContenders(sion, p.Id);
                    var b40 = sion.State.SionMap!.Buildings.First(b => b.Id == "sion_0040");

                    // Street touch at (113, -211)
                    sion.SetContenderPose(p.Id, 113f, -211f, 0f);
                    sion.State.SpawnChassisDrop(113f, -211f, vtolSpec);
                    Assert.True(sion.TrySwapNearbyChassis(0));
                    sion.SetContenderPose(p.Id, 113f, -211f, 0f, vtolHoverAgl: 8f);
                    for (int t = 0; t < 150; t++)
                    {
                        sion.SetHumanInput(0, new PlayerInput(0f, 0f, p.X, p.Z + 30f, false, false, false, VerticalThrottle: -1f));
                        sion.Step();
                    }
                    float streetAgl = (p.Y - vtolSpec.HalfHeight) - sion.State.Terrain.SampleHeight(p.X, p.Z);
                    Assert.InRange(streetAgl, -0.05f, 0.60f);

                    float maxStreetBounce = streetAgl;
                    for (int t = 0; t < 45; t++)
                    {
                        sion.SetHumanInput(0, new PlayerInput(0f, 0f, p.X, p.Z + 30f, false, false, false, VerticalThrottle: 0f));
                        sion.Step();
                        float sa = (p.Y - vtolSpec.HalfHeight) - sion.State.Terrain.SampleHeight(p.X, p.Z);
                        if (sa > maxStreetBounce) maxStreetBounce = sa;
                    }
                    Assert.True(maxStreetBounce <= streetAgl + 0.15f,
                        $"Sion street {vtolSpec.Id}: bounced off street (streetAgl={streetAgl:F2}m -> max={maxStreetBounce:F2}m)");

                    // Roof landing directly above sion_0040
                    float activeRoofY = sion.State.SionCity!.TryGetActiveRoofAt(b40.CenterX, b40.CenterZ, 0.5f, out _, out float arY)
                        ? arY
                        : b40.RoofY;
                    float roofAglSpawn = (activeRoofY - sion.State.Terrain.SampleHeight(b40.CenterX, b40.CenterZ)) + 6f;
                    sion.SetContenderPose(p.Id, b40.CenterX, b40.CenterZ, 0f, vtolHoverAgl: roofAglSpawn);
                    for (int t = 0; t < 150; t++)
                    {
                        sion.SetHumanInput(0, new PlayerInput(0f, 0f, p.X, p.Z + 30f, false, false, false, VerticalThrottle: -1f));
                        sion.Step();
                    }
                    float roofClearance = (p.Y - vtolSpec.HalfHeight) - activeRoofY;
                    Assert.InRange(roofClearance, -0.35f, 0.35f);

                    float maxRoofBounce = roofClearance;
                    for (int t = 0; t < 45; t++)
                    {
                        sion.SetHumanInput(0, new PlayerInput(0f, 0f, p.X, p.Z + 30f, false, false, false, VerticalThrottle: 0f));
                        sion.Step();
                        float rc = (p.Y - vtolSpec.HalfHeight) - activeRoofY;
                        if (rc > maxRoofBounce) maxRoofBounce = rc;
                    }
                    Assert.True(maxRoofBounce <= 0.35f, $"Sion {vtolSpec.Id}: bounced off roof (maxClearance={maxRoofBounce:F2}m)");
                }
            }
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
                session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f, vtolHoverAgl: 28f);

                float vtolArmorBefore = overheadVtol.Grid.TotalArmorRatio();
                int pdTracers = 0;
                for (int t = 0; t < 45; t++)
                {
                    session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f, vtolHoverAgl: 28f);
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
        public void SwapChassis_VtolToGroundToVtol_ResetsTargetHoverAltY()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true);
            var player = session.State.Contenders[0];
            IsolateContenders(session, player.Id);

            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
            Assert.True(session.TrySwapNearbyChassis(0));
            float gh = session.State.Terrain.SampleHeight(player.X, player.Z);
            Assert.Equal(gh + MatchRules.VtolDefaultHoverAgl, player.TargetHoverAltY, precision: 3);

            player.TargetHoverAltY = gh + 42f;
            player.VerticalThrottleCmd = 1f;

            // Swap to ground rig
            session.State.SpawnChassisDrop(player.X, player.Z, Catalog.Jackal);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal(0f, player.TargetHoverAltY);
            Assert.Equal(0f, player.VerticalThrottleCmd);

            // Swap back to VTOL -> must spawn cleanly at 10m hover, NOT stale 42m
            session.State.SpawnChassisDrop(player.X, player.Z, Catalog.Condor);
            Assert.True(session.TrySwapNearbyChassis(0));
            float ghSwap = session.State.Terrain.SampleHeight(player.X, player.Z);
            Assert.Equal(ghSwap + MatchRules.VtolDefaultHoverAgl, player.TargetHoverAltY, precision: 3);
            Assert.Equal(0f, player.VerticalThrottleCmd);
            float agl = (player.Y - player.Grid.Spec.HalfHeight) - ghSwap;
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

        private static (TerrainField Terrain, float[] Heights, int GridRes, float CellSize, float MinY, float MaxY)
            BuildSyntheticHeightmap(float sizeMeters, int gridRes, Func<float, float, float> heightFn)
        {
            float cellSize = sizeMeters / (gridRes - 1);
            float half = sizeMeters * 0.5f;
            var heights = new float[gridRes * gridRes];
            float minY = float.PositiveInfinity;
            float maxY = float.NegativeInfinity;
            for (int iz = 0; iz < gridRes; iz++)
            {
                float z = -half + iz * cellSize;
                int row = iz * gridRes;
                for (int ix = 0; ix < gridRes; ix++)
                {
                    float x = -half + ix * cellSize;
                    float h = heightFn(x, z);
                    heights[row + ix] = h;
                    if (h < minY) minY = h;
                    if (h > maxY) maxY = h;
                }
            }
            minY -= 4f;
            maxY += 10f;
            var terrain = TerrainField.LoadHeightmap(sizeMeters, gridRes, heights, minY, maxY, seed: 7UL);
            return (terrain, heights, gridRes, cellSize, minY, maxY);
        }

        private static (Box3DSoaWorld World, Box3DSoaBodyHandle Body, ContenderState Contender, MatchState DummyState)
            SpawnVtolOnSyntheticWorld(
                ChassisSpec spec,
                in (TerrainField Terrain, float[] Heights, int GridRes, float CellSize, float MinY, float MaxY) syn,
                float startX,
                float startZ,
                float yawRad,
                float initialAgl)
        {
            var world = new Box3DSoaWorld(capacity: 32, gravityX: 0f, gravityY: -WalkerState.ArenaGravity, gravityZ: 0f);
            float half = syn.Terrain.MapHalfExtent;
            world.AddStaticHeightField(
                Box3DPhysicsTileSync.HeightfieldTileStableIdBase,
                (-half, 0f, -half),
                syn.Heights,
                syn.GridRes,
                syn.GridRes,
                (syn.CellSize, 1.0f, syn.CellSize),
                syn.MinY,
                syn.MaxY,
                friction: 0.20f,
                restitution: 0.0f);

            var grid = Catalog.CreateWithDefaultLoadout(spec);
            var c = new ContenderState(0, "VtolPilot", isHuman: true, grid, startX, startZ, yawRad)
            {
                Lifecycle = ContenderLifecycle.Active
            };
            float groundY = syn.Terrain.SampleHeight(startX, startZ);
            c.TargetHoverAltY = groundY + initialAgl;
            float spawnY = c.TargetHoverAltY + spec.HalfHeight;
            Quaternion q0 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRad);
            float volume = 8f * spec.HalfWidth * spec.HalfHeight * spec.HalfLength;
            float density = spec.MassKg / MathF.Max(0.1f, volume);
            var body = world.AddBox(
                ArenaSession.ContenderStableIdBase,
                (startX, spawnY, startZ),
                (spec.HalfWidth, spec.HalfHeight, spec.HalfLength),
                density,
                (q0.X, q0.Y, q0.Z, q0.W),
                friction: 0.2f,
                restitution: 0.05f);
            c.Y = spawnY;
            c.CurrRotX = q0.X;
            c.CurrRotY = q0.Y;
            c.CurrRotZ = q0.Z;
            c.CurrRotW = q0.W;
            c.SnapPreviousPose();

            var dummyState = new MatchState(seed: 1, ArenaMapKind.Desert, skipInitialDrop: true);
            dummyState.Contenders[0] = c;
            return (world, body, c, dummyState);
        }

        private static void StepSyntheticVtol(
            MatchState dummyState,
            ContenderState c,
            Box3DSoaWorld world,
            Box3DSoaBodyHandle body,
            TerrainField terrain,
            in PlayerInput input)
        {
            MatchRules.ApplyHumanInput(dummyState, c.Id, input);
            ArenaSession.StepContenderPhysicsDrive(
                c, world, body, terrain, ArenaMapKind.Sion, walker: null, ArenaSession.FixedDt, injectEngineHeat: false);
            world.Step(ArenaSession.FixedDt, 1);
            ArenaSession.SyncContenderPoseFromLane(c, world.View, body.Lane, walker: null);
        }

        [Theory]
        [InlineData("hornet")]
        [InlineData("condor")]
        public void Vtol_MountainCrestPeek_HoldsWorldSpaceAltitudeWithoutTerrainDive(string chassisId)
        {
            var spec = Catalog.ChassisById[chassisId];
            var syn = BuildSyntheticHeightmap(240f, 241, (_, z) =>
                z <= 0f ? 120f : (z >= 20f ? 100f : 120f - 20f * (z / 20f)));

            var (world, body, c, dummyState) = SpawnVtolOnSyntheticWorld(spec, syn, 0f, -10f, yawRad: 0f, initialAgl: 10f);
            using (world)
            {
                Assert.Equal(130f, c.TargetHoverAltY, precision: 3);

                float maxBottomDev = 0f;
                float maxTargetDev = 0f;
                for (int t = 0; t < 180; t++)
                {
                    StepSyntheticVtol(dummyState, c, world, body, syn.Terrain,
                        new PlayerInput(1f, 0f, c.X, c.Z + 50f, false, false, false, VerticalThrottle: 0f));
                    maxBottomDev = MathF.Max(maxBottomDev, MathF.Abs((c.Y - spec.HalfHeight) - 130f));
                    maxTargetDev = MathF.Max(maxTargetDev, MathF.Abs(c.TargetHoverAltY - 130f));
                }

                float valleyGh = syn.Terrain.SampleHeight(c.X, c.Z);
                float agl = (c.Y - spec.HalfHeight) - valleyGh;
                _output.WriteLine($"MountainCrestPeek[{chassisId}]: z={c.Z:F2}m, valleyAgl={agl:F2}m, maxBottomDev={maxBottomDev:F4}m, maxTargetDev={maxTargetDev:F5}m");
                Assert.True(c.Z >= 25f, $"{chassisId}: expected VTOL to cross crest onto valley (z={c.Z:F2}m)");
                Assert.True(agl >= 29f && agl <= spec.HoverMaxAltitudeM + 0.5f,
                    $"{chassisId}: expected valley AGL in [29, {spec.HoverMaxAltitudeM}], got {agl:F2}m");
                Assert.True(maxBottomDev <= 0.5f,
                    $"{chassisId}: mountain crest peek dove/drifted from 130m world bottom Y (maxDev={maxBottomDev:F3}m)");
                Assert.True(maxTargetDev <= 0.01f,
                    $"{chassisId}: TargetHoverAltY drifted from 130m (maxTargetDev={maxTargetDev:F4}m)");
            }
        }

        [Theory]
        [InlineData("hornet")]
        [InlineData("condor")]
        public void Vtol_RisingSlope_LiftsWorldSpaceAltitudeSmoothlyWithoutCollision(string chassisId)
        {
            var spec = Catalog.ChassisById[chassisId];
            var syn = BuildSyntheticHeightmap(240f, 241, (_, z) =>
                z <= 0f ? 0f : (z >= 55f ? 25f : 25f * (z / 55f)));

            var (world, body, c, dummyState) = SpawnVtolOnSyntheticWorld(spec, syn, 0f, -30f, yawRad: 0f, initialAgl: 10f);
            using (world)
            {
                Assert.Equal(10f, c.TargetHoverAltY, precision: 3);

                float minBottomAgl = float.PositiveInfinity;
                for (int t = 0; t < 360; t++)
                {
                    StepSyntheticVtol(dummyState, c, world, body, syn.Terrain,
                        new PlayerInput(1f, 0f, c.X, c.Z + 50f, false, false, false, VerticalThrottle: 0f));
                    float gh = syn.Terrain.SampleHeight(c.X, c.Z);
                    float bottomAgl = (c.Y - spec.HalfHeight) - gh;
                    if (bottomAgl < minBottomAgl) minBottomAgl = bottomAgl;
                }

                _output.WriteLine($"RisingSlope[{chassisId}]: finalZ={c.Z:F2}m, minBottomAgl={minBottomAgl:F3}m, finalTargetY={c.TargetHoverAltY:F2}m");
                Assert.True(MathF.Abs(c.TargetHoverAltY - 10f) <= 0.05f,
                    $"{chassisId}: expected TargetHoverAltY to hold 10m without auto-climb (got {c.TargetHoverAltY:F2}m)");
                Assert.True(minBottomAgl >= -0.25f,
                    $"{chassisId}: rising slope clipped underground (minBottomAgl={minBottomAgl:F2}m)");
            }
        }

        [Theory]
        [InlineData("hornet")]
        [InlineData("condor")]
        public void Vtol_TallCliffDropAboveHoverMaxAltitude_BlocksClimbAndSettlesGently(string chassisId)
        {
            var spec = Catalog.ChassisById[chassisId];
            var syn = BuildSyntheticHeightmap(240f, 241, (_, z) =>
                z <= 0f ? 90f : (z >= 12f ? 0f : 90f * (1f - z / 12f)));

            var (world, body, c, dummyState) = SpawnVtolOnSyntheticWorld(spec, syn, 0f, -10f, yawRad: 0f, initialAgl: 10f);
            using (world)
            {
                float initialTargetY = c.TargetHoverAltY;
                Assert.Equal(100f, initialTargetY, precision: 3);

                // Phase A (210 ticks, VerticalThrottle = 0f): fly off cliff into agl > HoverMaxAltitudeM -> holds setpoint without ceiling pull-down
                float minVelY = float.PositiveInfinity;
                for (int t = 0; t < 210; t++)
                {
                    float throttle = c.Z < 24f ? 1f : 0f;
                    StepSyntheticVtol(dummyState, c, world, body, syn.Terrain,
                        new PlayerInput(throttle, 0f, c.X, c.Z + 50f, false, false, false, VerticalThrottle: 0f));
                    if (c.VelY < minVelY) minVelY = c.VelY;
                }
                float targetAfterPhaseA = c.TargetHoverAltY;
                Assert.True(c.Z >= 16f, $"{chassisId}: expected VTOL to fly over cliff edge (z={c.Z:F2}m)");
                Assert.True(minVelY >= -3.5f,
                    $"{chassisId}: cliff hold dipped too fast (minVelY={minVelY:F2} m/s)");
                Assert.True(MathF.Abs(targetAfterPhaseA - initialTargetY) <= 0.05f,
                    $"{chassisId}: expected TargetHoverAltY to hold 100m without ceiling pull-down ({initialTargetY:F2} -> {targetAfterPhaseA:F2})");

                // Phase B (120 ticks, VerticalThrottle = +1f): climb freely even while well above HoverMaxAltitudeM
                float maxVelYPhaseB = float.NegativeInfinity;
                for (int t = 0; t < 120; t++)
                {
                    StepSyntheticVtol(dummyState, c, world, body, syn.Terrain,
                        new PlayerInput(0f, 0f, c.X, c.Z + 50f, false, false, false, VerticalThrottle: 1f));
                    if (c.VelY > maxVelYPhaseB) maxVelYPhaseB = c.VelY;
                }
                float targetAfterPhaseB = c.TargetHoverAltY;
                Assert.True(targetAfterPhaseB - targetAfterPhaseA >= 12.0f,
                    $"{chassisId}: expected unlocked climb >=12m in Phase B ({targetAfterPhaseA:F2} -> {targetAfterPhaseB:F2})");
                Assert.True(maxVelYPhaseB >= 5.0f,
                    $"{chassisId}: expected strong upward climb velocity (maxVelY={maxVelYPhaseB:F2} m/s)");

                // Phase C (hold VerticalThrottle = 0f): remains high above HoverMaxAltitudeM with zero ceiling settle
                for (int t = 330; t < 600; t++)
                {
                    StepSyntheticVtol(dummyState, c, world, body, syn.Terrain,
                        new PlayerInput(0f, 0f, c.X, c.Z + 50f, false, false, false, VerticalThrottle: 0f));
                }
                float settledBottomY = c.Y - spec.HalfHeight;
                float basinGh = syn.Terrain.SampleHeight(c.X, c.Z);
                float settledAgl = settledBottomY - basinGh;
                _output.WriteLine($"TallCliffDrop[{chassisId}]: phaseA={initialTargetY:F2}->{targetAfterPhaseA:F2}m (minVelY={minVelY:F2}), phaseB={targetAfterPhaseA:F2}->{targetAfterPhaseB:F2}m (maxVelY={maxVelYPhaseB:F2}), settledAgl={settledAgl:F2}m (targetY={c.TargetHoverAltY:F2}m)");
                Assert.True(settledAgl > spec.HoverMaxAltitudeM + 50f,
                    $"{chassisId}: expected unlocked hold well above HoverMaxAltitudeM={spec.HoverMaxAltitudeM:F1}m, got {settledAgl:F2}m");
            }
        }

        private static void SetAllGridTemperatures(ChassisGrid grid, float temp)
        {
            for (int y = 0; y < grid.Spec.Height; y++)
            {
                for (int x = 0; x < grid.Spec.Width; x++)
                {
                    if (grid.Spec.IsActive(x, y))
                    {
                        grid.Temperature[x, y] = temp;
                    }
                }
            }
        }

        [Fact]
        public void Vtol_OverheatSinkThenCooldown_HoldsCurrentAltitudeWithoutCatapult()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            IsolateContenders(session, player.Id);

            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
            Assert.True(session.TrySwapNearbyChassis(0));
            session.SetContenderPose(player.Id, 0f, 0f, 0f, vtolHoverAgl: 35f);

            for (int t = 0; t < 30; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 30f, false, false, false, VerticalThrottle: 0f));
                session.Step();
            }
            float startBottomY = player.Y - player.Grid.Spec.HalfHeight;
            Assert.InRange(startBottomY - session.State.Terrain.SampleHeight(player.X, player.Z), 33.5f, 36.5f);

            var engine = player.Grid.Mounted.First(m => m.Spec.Kind == HardpointKind.Engine);

            // Overheat engine for 4s (240 ticks) with VerticalThrottle == 0f so craft sinks
            for (int t = 0; t < 240; t++)
            {
                SetAllGridTemperatures(player.Grid, engine.Spec.MaxTemp + 15f);
                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 30f, false, false, false, VerticalThrottle: 0f));
                session.Step();
            }
            float cooledBottomY = player.Y - player.Grid.Spec.HalfHeight;
            Assert.True(cooledBottomY < startBottomY - 10f,
                $"Expected overheated Hornet to sink >=10m from {startBottomY:F2}m, got {cooledBottomY:F2}m");

            // Cool engine immediately back to OptimalTemp (enginePerf = 1.0) with VerticalThrottle == 0f
            SetAllGridTemperatures(player.Grid, engine.Spec.OptimalTemp);
            player.Grid.StepHeat(0.02f);
            Assert.Equal(1.0f, player.Grid.ComputeEngineThermalPerformance(), precision: 2);

            float maxVelYAfterCooldown = float.NegativeInfinity;
            float maxBottomYAfterCooldown = cooledBottomY;
            for (int t = 0; t < 180; t++)
            {
                SetAllGridTemperatures(player.Grid, engine.Spec.OptimalTemp);
                session.SetHumanInput(0, new PlayerInput(0f, 0f, 0f, 30f, false, false, false, VerticalThrottle: 0f));
                session.Step();
                float bottomY = player.Y - player.Grid.Spec.HalfHeight;
                if (player.VelY > maxVelYAfterCooldown) maxVelYAfterCooldown = player.VelY;
                if (bottomY > maxBottomYAfterCooldown) maxBottomYAfterCooldown = bottomY;
            }

            _output.WriteLine($"OverheatCooldown: startBottomY={startBottomY:F2}m, cooledBottomY={cooledBottomY:F2}m, maxBottomAfter={maxBottomYAfterCooldown:F2}m, maxVelYAfter={maxVelYAfterCooldown:F2} m/s, finalTargetY={player.TargetHoverAltY:F2}m");
            Assert.True(maxVelYAfterCooldown <= 4.0f,
                $"Expected zero cool-down catapult (maxVelY <= 4.0 m/s), got {maxVelYAfterCooldown:F2} m/s");
            Assert.True(maxBottomYAfterCooldown <= cooledBottomY + 2.0f,
                $"Expected Hornet to hold cooled altitude <= {cooledBottomY + 2.0f:F2}m, got {maxBottomYAfterCooldown:F2}m");
        }

        [Theory]
        [InlineData("hornet")]
        [InlineData("condor")]
        public void Vtol_DiagonalSheerCliff_FourCornersStayAboveGround(string chassisId)
        {
            var spec = Catalog.ChassisById[chassisId];
            // 45-degree diagonal +20m sheer cliff along x + z = 12m
            var syn = BuildSyntheticHeightmap(240f, 241, (x, z) => (x + z) <= 12f ? 0f : 20f);

            var (world, body, c, dummyState) = SpawnVtolOnSyntheticWorld(spec, syn, 0f, 0f, yawRad: 0f, initialAgl: 2.5f);
            using (world)
            {
                float minCenterAgl = float.PositiveInfinity;
                float maxDiagReach = float.NegativeInfinity;
                int undergroundTicks = 0;
                for (int t = 0; t < 240; t++)
                {
                    StepSyntheticVtol(dummyState, c, world, body, syn.Terrain,
                        new PlayerInput(1f, 0f, c.X, c.Z + 50f, false, false, false, VerticalThrottle: 0f));

                    float bottomY = c.Y - spec.HalfHeight;
                    float centerAgl = bottomY - syn.Terrain.SampleHeight(c.X, c.Z);
                    if (centerAgl < minCenterAgl) minCenterAgl = centerAgl;
                    if (centerAgl < -0.25f) undergroundTicks++;
                    if (c.X + c.Z > maxDiagReach) maxDiagReach = c.X + c.Z;
                }

                _output.WriteLine($"DiagonalSheerCliff[{chassisId}]: finalPos=({c.X:F2},{c.Z:F2}), maxDiag={maxDiagReach:F2}m, minCenterAgl={minCenterAgl:F3}m, undergroundTicks={undergroundTicks}, targetY={c.TargetHoverAltY:F2}m");
                Assert.Equal(0, undergroundTicks);
                Assert.True(MathF.Abs(c.TargetHoverAltY - 2.5f) <= 0.05f,
                    $"{chassisId}: expected TargetHoverAltY to hold 2.5m without auto-climb, got {c.TargetHoverAltY:F2}m");
                Assert.True(maxDiagReach <= 12.5f,
                    $"{chassisId}: diagonal sheer cliff passed through wall (x+z={maxDiagReach:F2}m > 12.5m)");
                Assert.True(minCenterAgl >= -0.25f,
                    $"{chassisId}: diagonal sheer cliff clipped center underground (minCenterAgl={minCenterAgl:F3}m)");
            }
        }

        [Fact]
        public void Vtol_SheerLowStepAtHighSpeed_MaintainsClearanceWithoutFalseSlopeExemption()
        {
            // Part A: Sheer 3.5m vertical step hit at ~30 m/s by Hornet holds 2.5m setpoint and collides physically via Box3D without void clipping
            var spec = Catalog.Hornet;
            var synStep = BuildSyntheticHeightmap(240f, 241, (_, z) => z <= 0f ? 0f : 3.5f);
            var (world, body, c, dummyState) = SpawnVtolOnSyntheticWorld(spec, synStep, 0f, -45f, yawRad: 0f, initialAgl: 2.5f);
            using (world)
            {
                float minBottomAgl = float.PositiveInfinity;
                float maxSpeedBeforeStep = 0f;
                for (int t = 0; t < 360; t++)
                {
                    if (c.Z < -12f && c.Speed > maxSpeedBeforeStep) maxSpeedBeforeStep = c.Speed;
                    StepSyntheticVtol(dummyState, c, world, body, synStep.Terrain,
                        new PlayerInput(1f, 0f, c.X, c.Z + 50f, false, false, false, VerticalThrottle: 0f));
                    float gh = synStep.Terrain.SampleHeight(c.X, c.Z);
                    float bottomAgl = (c.Y - spec.HalfHeight) - gh;
                    if (bottomAgl < minBottomAgl) minBottomAgl = bottomAgl;
                }

                _output.WriteLine($"SheerLowStep[hornet]: approachSpeed={maxSpeedBeforeStep:F2} m/s, finalZ={c.Z:F2}m, minBottomAgl={minBottomAgl:F3}m, targetY={c.TargetHoverAltY:F2}m");
                Assert.True(maxSpeedBeforeStep >= 23f, $"Expected high approach speed >= 23 m/s, got {maxSpeedBeforeStep:F2} m/s");
                Assert.True(MathF.Abs(c.TargetHoverAltY - 2.5f) <= 0.05f,
                    $"Expected TargetHoverAltY to hold 2.5m without auto-climb, got {c.TargetHoverAltY:F2}m");
                Assert.True(minBottomAgl >= -0.25f,
                    $"Expected zero void clipping across sheer 3.5m vertical step, got minBottomAgl={minBottomAgl:F3}m");
            }

            // Part B: Continuous ~32-deg flyable ramp (25m over 40m) holds 10m setpoint and collides physically without void clipping
            var synRamp = BuildSyntheticHeightmap(240f, 241, (_, z) =>
                z <= 0f ? 0f : (z >= 40f ? 25f : 25f * (z / 40f)));
            var (wRamp, bRamp, cRamp, dRamp) = SpawnVtolOnSyntheticWorld(spec, synRamp, 0f, -30f, yawRad: 0f, initialAgl: 10f);
            using (wRamp)
            {
                float minRampAgl = float.PositiveInfinity;
                for (int t = 0; t < 360; t++)
                {
                    StepSyntheticVtol(dRamp, cRamp, wRamp, bRamp, synRamp.Terrain,
                        new PlayerInput(1f, 0f, cRamp.X, cRamp.Z + 50f, false, false, false, VerticalThrottle: 0f));
                    float gh = synRamp.Terrain.SampleHeight(cRamp.X, cRamp.Z);
                    float agl = (cRamp.Y - spec.HalfHeight) - gh;
                    if (agl < minRampAgl) minRampAgl = agl;
                }
                _output.WriteLine($"Ramp32Deg[hornet]: finalZ={cRamp.Z:F2}m, minRampAgl={minRampAgl:F3}m, targetY={cRamp.TargetHoverAltY:F2}m");
                Assert.True(MathF.Abs(cRamp.TargetHoverAltY - 10f) <= 0.05f,
                    $"Expected TargetHoverAltY to hold 10m without auto-climb, got {cRamp.TargetHoverAltY:F2}m");
                Assert.True(minRampAgl >= -0.25f, $"32-deg ramp clipped underground: minRampAgl={minRampAgl:F3}m");
            }
        }

        [Fact]
        public void Vtol_FreshContenderNanTargetHoverAltY_DefaultsTo10mAglOnElevatedTerrain()
        {
            var freshVtol = new ContenderState(0, "FreshVtol", isHuman: true, Catalog.CreateWithDefaultLoadout(Catalog.Hornet), 0f, 0f, 0f);
            Assert.True(float.IsNaN(freshVtol.TargetHoverAltY));

            var freshGround = new ContenderState(1, "FreshJackal", isHuman: true, Catalog.CreateWithDefaultLoadout(Catalog.Jackal), 0f, 0f, 0f);
            Assert.Equal(0f, freshGround.TargetHoverAltY);

            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            // Locate elevated Sion spot >= +52m
            float highX = 0f, highZ = 0f, highGh = float.NegativeInfinity;
            for (float z = -800f; z <= 800f; z += 10f)
            {
                for (float x = -800f; x <= 800f; x += 10f)
                {
                    float h = session.State.Terrain.SampleHeight(x, z);
                    if (h >= 52f)
                    {
                        highX = x; highZ = z; highGh = h;
                        break;
                    }
                }
                if (highGh >= 52f) break;
            }
            Assert.True(highGh >= 52f, $"Expected elevated >= +52m spot on Sion, got {highGh:F2}m");

            var player = session.State.Contenders[0];
            session.SetContenderPose(player.Id, highX, highZ, 0f);
            session.State.SpawnChassisDrop(highX, highZ, Catalog.Hornet);
            Assert.True(session.TrySwapNearbyChassis(0));

            // Simulate freshly constructed uninitialized VTOL (TargetHoverAltY == NaN) spawned via SetContenderPose(..., vtolHoverAgl: null)
            player.TargetHoverAltY = float.NaN;
            session.SetContenderPose(player.Id, highX, highZ, 0f, vtolHoverAgl: null);
            Assert.Equal(highGh + MatchRules.VtolDefaultHoverAgl, player.TargetHoverAltY, precision: 2);
            Assert.Equal(highGh + MatchRules.VtolDefaultHoverAgl + Catalog.Hornet.HalfHeight, player.Y, precision: 2);

            // Explicit TargetHoverAltY == 0f over negative terrain (<= -3m in Desert basin) stays respected
            using var desertSession = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            float lowX = 0f, lowZ = 0f, lowGh = float.PositiveInfinity;
            for (float z = -600f; z <= 600f; z += 20f)
            {
                for (float x = -600f; x <= 600f; x += 20f)
                {
                    float h = desertSession.State.Terrain.SampleHeight(x, z);
                    if (h < lowGh)
                    {
                        lowX = x; lowZ = z; lowGh = h;
                    }
                }
            }
            Assert.True(lowGh <= -3f, $"Expected negative <= -3m spot on Desert, got {lowGh:F2}m");
            var desertPlayer = desertSession.State.Contenders[0];
            desertSession.SetContenderPose(desertPlayer.Id, lowX, lowZ, 0f);
            desertSession.State.SpawnChassisDrop(lowX, lowZ, Catalog.Hornet);
            Assert.True(desertSession.TrySwapNearbyChassis(0));
            desertPlayer.TargetHoverAltY = 0f;
            desertSession.SetContenderPose(desertPlayer.Id, lowX, lowZ, 0f, vtolHoverAgl: null);
            Assert.Equal(0f, desertPlayer.TargetHoverAltY, precision: 3);
        }

        [Fact]
        public void Vtol_MouseYawTracksAimWorld_AndAdStrafeClampsDiagonalSpeed_WithCrispBank()
        {
            var settleSecById = new System.Collections.Generic.Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            foreach (var spec in new[] { Catalog.Hornet, Catalog.Condor })
            {
                // 1. Pure A/D strafe: perpendicular displacement, |yawDelta| < 0.03 rad, crisp +right/-left bank
                using (var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true))
                {
                    var player = session.State.Contenders[0];
                    IsolateContenders(session, player.Id);
                    session.SetContenderPose(player.Id, 0f, 0f, 0f);
                    session.State.SpawnChassisDrop(0f, 0f, spec);
                    Assert.True(session.TrySwapNearbyChassis(0));
                    session.SetContenderPose(player.Id, 0f, 0f, 0f, vtolHoverAgl: 14f);

                    float maxRightBank = float.NegativeInfinity;
                    float maxYawDrift = 0f;
                    for (int t = 0; t < 60; t++)
                    {
                        session.SetHumanInput(0, new PlayerInput(0f, 1f, player.X, player.Z + 120f, false, false, false));
                        session.Step();
                        maxYawDrift = MathF.Max(maxYawDrift, MathF.Abs(MatchRules.NormalizeAngle(player.Yaw)));
                        var q = new Quaternion(player.CurrRotX, player.CurrRotY, player.CurrRotZ, player.CurrRotW);
                        var fwd = Vector3.Normalize(new Vector3(MathF.Sin(player.Yaw), 0f, MathF.Cos(player.Yaw)));
                        var right = Vector3.Cross(fwd, Vector3.UnitY);
                        var up = Vector3.Transform(Vector3.UnitY, q);
                        maxRightBank = MathF.Max(maxRightBank, Vector3.Dot(up, right));
                    }
                    // +right in Ymir when Yaw=0 is -X
                    Assert.True(player.X < -5f, $"{spec.Id}: expected D strafe to move along +right (-X), got X={player.X:F2}m");
                    Assert.True(MathF.Abs(player.Z) < 2.0f, $"{spec.Id}: expected pure lateral D strafe, got Z={player.Z:F2}m");
                    Assert.True(maxYawDrift < 0.03f, $"{spec.Id}: D strafe yaw drift {maxYawDrift:F4} rad >= 0.03 rad");
                    Assert.True(maxRightBank > 0.12f, $"{spec.Id}: expected crisp +right bank on D strafe, got {maxRightBank:F4}");

                    float xBeforeLeft = player.X;
                    float minLeftBank = float.PositiveInfinity;
                    for (int t = 0; t < 150; t++)
                    {
                        session.SetHumanInput(0, new PlayerInput(0f, -1f, player.X, player.Z + 120f, false, false, false));
                        session.Step();
                        maxYawDrift = MathF.Max(maxYawDrift, MathF.Abs(MatchRules.NormalizeAngle(player.Yaw)));
                        var q = new Quaternion(player.CurrRotX, player.CurrRotY, player.CurrRotZ, player.CurrRotW);
                        var fwd = Vector3.Normalize(new Vector3(MathF.Sin(player.Yaw), 0f, MathF.Cos(player.Yaw)));
                        var right = Vector3.Cross(fwd, Vector3.UnitY);
                        var up = Vector3.Transform(Vector3.UnitY, q);
                        minLeftBank = MathF.Min(minLeftBank, Vector3.Dot(up, right));
                    }
                    Assert.True(player.X > xBeforeLeft + 8f, $"{spec.Id}: expected A strafe to move along -right (+X), got X={player.X:F2}m from {xBeforeLeft:F2}m");
                    Assert.True(maxYawDrift < 0.03f, $"{spec.Id}: A strafe yaw drift {maxYawDrift:F4} rad >= 0.03 rad");
                    Assert.True(minLeftBank < -0.12f, $"{spec.Id}: expected crisp -left bank on A strafe, got {minLeftBank:F4}");
                }

                // 2. W+D diagonal speed clamp <= spec.MaxSpeed * 1.02
                using (var diagSession = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true))
                {
                    var player = diagSession.State.Contenders[0];
                    IsolateContenders(diagSession, player.Id);
                    diagSession.SetContenderPose(player.Id, 0f, 0f, 0f);
                    diagSession.State.SpawnChassisDrop(0f, 0f, spec);
                    Assert.True(diagSession.TrySwapNearbyChassis(0));
                    diagSession.SetContenderPose(player.Id, 0f, 0f, 0f, vtolHoverAgl: 14f);

                    float maxHorizSpeed = 0f;
                    for (int t = 0; t < 180; t++)
                    {
                        diagSession.SetHumanInput(0, new PlayerInput(1f, 1f, player.X, player.Z + 120f, false, false, false));
                        diagSession.Step();
                        float speed = MathF.Sqrt(player.VelX * player.VelX + player.VelZ * player.VelZ);
                        if (speed > maxHorizSpeed) maxHorizSpeed = speed;
                    }
                    Assert.True(maxHorizSpeed <= spec.MaxSpeed * 1.02f,
                        $"{spec.Id}: W+D diagonal speed {maxHorizSpeed:F2} exceeded MaxSpeed*1.02 ({spec.MaxSpeed * 1.02f:F2})");
                    Assert.True(maxHorizSpeed >= spec.MaxSpeed * 0.65f,
                        $"{spec.Id}: W+D diagonal speed {maxHorizSpeed:F2} too slow vs MaxSpeed {spec.MaxSpeed:F2}");
                }

                // 3. Mouse-yaw tracking to +60 deg AimWorld with zero overshoot/ringing and tracer convergence
                using (var aimSession = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true))
                {
                    var player = aimSession.State.Contenders[0];
                    IsolateContenders(aimSession, player.Id);
                    aimSession.SetContenderPose(player.Id, 0f, 0f, 0f);
                    aimSession.State.SpawnChassisDrop(0f, 0f, spec);
                    Assert.True(aimSession.TrySwapNearbyChassis(0));
                    aimSession.SetContenderPose(player.Id, 0f, 0f, 0f, vtolHoverAgl: 14f);

                    float targetYaw = MathF.PI / 3f;
                    float aimX = MathF.Sin(targetYaw) * 120f;
                    float aimZ = MathF.Cos(targetYaw) * 120f;
                    float aimY = player.Y;
                    float settleSec = -1f;
                    float maxOvershoot = 0f;
                    int tracerCountBeforeFire = aimSession.State.Tracers.Count(tr =>
                        MathF.Abs(tr.StartX - player.X) < 10f && MathF.Abs(tr.StartZ - player.Z) < 10f);

                    for (int t = 0; t < 180; t++)
                    {
                        bool fire = t >= 150;
                        aimSession.SetHumanInput(0, new PlayerInput(0f, 0f, aimX, aimZ, Fire: fire, InteractPickup: false, Brake: false, AimWorldY: aimY));
                        aimSession.Step();

                        float desiredYaw = MathF.Atan2(aimX - player.X, aimZ - player.Z);
                        float signedErr = MatchRules.NormalizeAngle(desiredYaw - player.Yaw);
                        if (signedErr < 0f)
                        {
                            maxOvershoot = MathF.Max(maxOvershoot, -signedErr);
                        }
                        if (settleSec < 0f && MathF.Abs(signedErr) < 0.05f)
                        {
                            settleSec = (t + 1) * ArenaSession.FixedDt;
                        }
                    }

                    float finalYaw = MathF.Atan2(aimX - player.X, aimZ - player.Z);
                    float finalErr = MathF.Abs(MatchRules.NormalizeAngle(finalYaw - player.Yaw));
                    Assert.True(settleSec > 0f, $"{spec.Id}: failed to slew to +60 deg AimWorld within 3s (finalErr={finalErr:F4})");
                    Assert.True(finalErr < 0.05f, $"{spec.Id}: final AimWorld yaw error {finalErr:F4} >= 0.05 rad");
                    Assert.True(maxOvershoot < 0.025f, $"{spec.Id}: AimWorld yaw overshoot {maxOvershoot:F4} rad >= 0.025 rad");
                    settleSecById[spec.Id] = settleSec;

                    var playerTracers = aimSession.State.Tracers.Where(tr =>
                        MathF.Abs(tr.StartX - player.X) < 10f && MathF.Abs(tr.StartZ - player.Z) < 10f).ToList();
                    Assert.True(playerTracers.Count > tracerCountBeforeFire, $"{spec.Id}: expected fired tracers");
                    var tr = playerTracers[^1];
                    Vector3 start = new(tr.StartX, tr.StartY, tr.StartZ);
                    Vector3 end = new(tr.EndX, tr.EndY, tr.EndZ);
                    Vector3 seg = Vector3.Normalize(end - start);
                    Vector3 toAim = Vector3.Normalize(new Vector3(aimX, aimY, aimZ) - start);
                    float aimDot = Vector3.Dot(seg, toAim);
                    Assert.True(aimDot > 0.990f, $"{spec.Id}: tracer did not converge on AimWorld (dot={aimDot:F5})");
                }
            }

            Assert.True(settleSecById[Catalog.Hornet.Id] < settleSecById[Catalog.Condor.Id],
                $"Expected Hornet ({settleSecById[Catalog.Hornet.Id]:F3}s) to slew faster than Condor ({settleSecById[Catalog.Condor.Id]:F3}s)");
        }

        [Fact]
        public void Vtol_BotContenderAndSpectator_CircleStrafeWhileTrackingTarget()
        {
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true);
            var bot = session.State.Contenders[0];
            var target = session.State.Contenders[1];
            IsolateContenders(session, bot.Id, target.Id);

            session.SetContenderPose(bot.Id, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(bot.Id));
            session.SetContenderPose(bot.Id, 0f, 0f, 0f, vtolHoverAgl: 14f);
            session.SetBotBrain(bot.Id, new BaselineBotBrain(disableScavenging: true));

            session.SetContenderPose(target.Id, 0f, 70f, MathF.PI);
            session.SetBotBrain(target.Id, new BaselineBotBrain(disableScavenging: true));

            // Also place an active Condor VTOL spectator provoked against target
            var condorSpec = SpectatorLoadouts.CreateSpectatorState(9001, 2, Catalog.Condor, -55f, 35f, 42, 0);
            condorSpec.Stance = SpectatorStance.Provoked;
            condorSpec.TargetContenderId = target.Id;
            session.State.Spectators.ReplaceSlot(0, condorSpec, allowReplaceAlive: true);
            float specInitYaw = MathF.Atan2(target.X - (-55f), target.Z - 35f);
            session.SetSpectatorPose(condorSpec.Id, -55f, 35f, specInitYaw);
            condorSpec.HasTargetLos = true;
            condorSpec.LastKnownTargetX = target.X;
            condorSpec.LastKnownTargetY = target.Y;
            condorSpec.LastKnownTargetZ = target.Z;
            condorSpec.TimeSinceLastSeen = 0f;

            float botMinAlignDot = 1f;
            int botLateralTicks = 0;
            int specLateralTicks = 0;
            float specMinAlignDot = 1f;

            for (int t = 0; t < 240; t++)
            {
                // Pin target in place so we observe clean orbit/circle-strafe + nose tracking
                session.SetContenderPose(target.Id, 0f, 70f, MathF.PI);
                session.Step();

                if (t >= 45)
                {
                    float toTgtX = target.X - bot.X;
                    float toTgtZ = target.Z - bot.Z;
                    float toTgtLen = MathF.Sqrt(toTgtX * toTgtX + toTgtZ * toTgtZ);
                    if (toTgtLen > 1f)
                    {
                        float dot = (MathF.Sin(bot.Yaw) * toTgtX + MathF.Cos(bot.Yaw) * toTgtZ) / toTgtLen;
                        if (dot < botMinAlignDot) botMinAlignDot = dot;
                    }
                    if (MathF.Abs(bot.SteerCmd) > 0.15f && MathF.Sqrt(bot.VelX * bot.VelX + bot.VelZ * bot.VelZ) > 3f)
                    {
                        botLateralTicks++;
                    }

                    float sToTgtX = target.X - condorSpec.X;
                    float sToTgtZ = target.Z - condorSpec.Z;
                    float sLen = MathF.Sqrt(sToTgtX * sToTgtX + sToTgtZ * sToTgtZ);
                    if (sLen > 1f)
                    {
                        float sDot = (MathF.Sin(condorSpec.Yaw) * sToTgtX + MathF.Cos(condorSpec.Yaw) * sToTgtZ) / sLen;
                        if (sDot < specMinAlignDot) specMinAlignDot = sDot;
                    }
                    if (MathF.Abs(condorSpec.SteerCmd) > 0.15f && MathF.Sqrt(condorSpec.VelX * condorSpec.VelX + condorSpec.VelZ * condorSpec.VelZ) > 3f)
                    {
                        specLateralTicks++;
                    }
                }
            }

            _output.WriteLine($"Bot Hornet: minAlignDot={botMinAlignDot:F3}, lateralTicks={botLateralTicks} | Spec Condor: minAlignDot={specMinAlignDot:F3}, lateralTicks={specLateralTicks}");
            Assert.True(botMinAlignDot > 0.70f, $"Hornet contender bot spun away from target while strafing (minAlignDot={botMinAlignDot:F3})");
            Assert.True(botLateralTicks >= 20, $"Hornet contender bot stalled or failed to circle-strafe via Steer (lateralTicks={botLateralTicks})");
            Assert.True(specMinAlignDot > 0.70f, $"Condor spectator spun away from target while strafing (minAlignDot={specMinAlignDot:F3})");
            Assert.True(specLateralTicks >= 20, $"Condor spectator stalled or failed to circle-strafe via Steer (lateralTicks={specLateralTicks})");
        }

        private sealed class DirectNavVtolBrain : IBotBrain
        {
            private readonly BotNavigationController _nav = new();
            private readonly float _goalX;
            private readonly float _goalZ;

            public DirectNavVtolBrain(float goalX, float goalZ)
            {
                _goalX = goalX;
                _goalZ = goalZ;
            }

            public string Id => "direct_nav_vtol_test";

            public SteeringOutput LastSteering { get; private set; }
            public bool IsRecovering => _nav.IsRecovering;
            public int ConsecutiveStucks => _nav.ConsecutiveStucks;

            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) => _nav.Reset(slotId);

            public BotDecision Decide(in BotObservation obs)
            {
                _nav.BeginTick(in obs);
                var steering = _nav.SteerTowardGoal(
                    in obs,
                    _goalX,
                    _goalZ,
                    hasCombatTarget: false,
                    aimX: _goalX,
                    aimZ: _goalZ,
                    slowApproach: false);
                LastSteering = steering;
                return new BotDecision(
                    Throttle: steering.Throttle,
                    Steer: steering.Steer,
                    AimWorldX: _goalX,
                    AimWorldZ: _goalZ,
                    Fire: false,
                    Brake: false,
                    VerticalThrottle: steering.VerticalThrottle);
            }
        }

        [Fact]
        public void Vtol_CenteredFollowCamera_EliminatesCloseDownwardDriftAndPreservesMouseYaw()
        {
            // 1. Drop pod stays centered across all chassis; active VTOL follow-camera holds zero horizontal
            //    CamRight offset (Hornet, Condor), while ground/walker chassis apply bounded right OTS offset.
            var chassisSpecs = new[] { Catalog.Hornet, Catalog.Condor, Catalog.Bastion, Catalog.Jackal };
            var yaws = new[] { 0f, 0.72f, -1.15f };
            foreach (var spec in chassisSpecs)
            {
                foreach (float yaw in yaws)
                {
                    Vector3 contenderPos = new(12f, 25f, -18f);
                    foreach (var (inPod, initBlend) in new[] { (true, 1f), (false, 0.5f), (false, 0f) })
                    {
                        FollowCameraRigState rig = default;
                        rig.Reset(0.35f, initBlend);
                        var input = new FollowCameraInput(
                            ContenderPos: contenderPos,
                            IsInDropPod: inPod,
                            ChassisId: spec.Id,
                            HalfWidth: spec.HalfWidth,
                            HalfHeight: spec.HalfHeight,
                            HalfLength: spec.HalfLength,
                            CameraYawRad: yaw,
                            CameraZoom: 1f,
                            TargetActivePitchRad: 0.2f,
                            FovDeg: ClientCameraRigMath.DefaultFovDeg,
                            Dt: 1f / 60f,
                            IsVtol: spec.IsVtol,
                            IsWalker: spec.IsWalker);
                        var pose = ClientCameraRigMath.ComputeFollowCameraPose(in input, ref rig);
                        float signedRight = Vector3.Dot(pose.Position - contenderPos, pose.CamRight);
                        if (spec.IsVtol || inPod)
                        {
                            Assert.True(MathF.Abs(signedRight) < 1e-4f,
                                $"{spec.Id} (inPod={inPod}, blend={initBlend}, yaw={yaw:F2}) horizontal CamRight offset={signedRight:F6}m >= 1e-4m");
                        }
                        else if (initBlend <= 0f)
                        {
                            Assert.True(signedRight > 0.5f && signedRight <= 2.65f,
                                $"{spec.Id} (active ground, yaw={yaw:F2}) expected bounded right OTS offset in (0.5, 2.65], got {signedRight:F4}m");
                        }
                        else
                        {
                            Assert.True(signedRight > 0.0f && signedRight <= 2.65f,
                                $"{spec.Id} (blend={initBlend}, yaw={yaw:F2}) expected blended right OTS offset in (0, 2.65], got {signedRight:F4}m");
                        }
                    }
                }
            }

            // 2. VTOL 2.5-10m AGL at +45/+62 deg downward pitch holding W has <= 0.5 deg yaw drift,
            //    and +45 deg mouse yaw at 2.5m AGL / +62 deg tracks cleanly
            static (float AimX, float AimY, float AimZ) ComputeAimPoint(
                ArenaSession session,
                ContenderState player,
                float camYaw,
                float camPitchRad,
                ref FollowCameraRigState rig)
            {
                var spec = player.Grid.Spec;
                rig.CameraPitchRad = camPitchRad;
                var input = new FollowCameraInput(
                    ContenderPos: new Vector3(player.X, player.Y, player.Z),
                    IsInDropPod: false,
                    ChassisId: spec.Id,
                    HalfWidth: spec.HalfWidth,
                    HalfHeight: spec.HalfHeight,
                    HalfLength: spec.HalfLength,
                    CameraYawRad: camYaw,
                    CameraZoom: 1f,
                    TargetActivePitchRad: camPitchRad,
                    FovDeg: ClientCameraRigMath.DefaultFovDeg,
                    Dt: ArenaSession.FixedDt,
                    IsVtol: spec.IsVtol,
                    IsWalker: spec.IsWalker);
                var pose = ClientCameraRigMath.ComputeFollowCameraPose(
                    in input,
                    ref rig,
                    sampleTerrainHeight: session.State.Terrain.SampleHeight);

                Vector3 rayOrigin = pose.Position + pose.LookDir * ClientCameraRigMath.NearPlane;
                Vector3 rayDir = pose.LookDir;
                Vector3 pCenter = new(player.X, player.Y, player.Z);
                float camToCenterProj = Vector3.Dot(pCenter - rayOrigin, rayDir);
                float minForwardDot = MathF.Max(0.25f, spec.HalfLength * 0.25f);

                if (session.State.Terrain.Raycast(
                        rayOrigin.X, rayOrigin.Y, rayOrigin.Z,
                        rayDir.X, rayDir.Y, rayDir.Z,
                        450f,
                        out float hx, out float hy, out float hz, out _))
                {
                    Vector3 hit = new(hx, hy, hz);
                    float dist = Vector3.Distance(rayOrigin, hit);
                    if (Vector3.Dot(hit - pCenter, rayDir) >= minForwardDot && dist >= camToCenterProj - 0.5f)
                    {
                        return (hit.X, hit.Y, hit.Z);
                    }
                }
                Vector3 fallback = pCenter + Vector3.Normalize(new Vector3(MathF.Sin(camYaw), 0f, MathF.Cos(camYaw))) * 40f;
                return (fallback.X, fallback.Y, fallback.Z);
            }

            foreach (var vtolSpec in new[] { Catalog.Hornet, Catalog.Condor })
            {
                foreach (var (agl, pitchDeg) in new[] { (2.5f, 45f), (2.5f, 62f), (10f, 45f), (10f, 62f) })
                {
                    using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
                    var player = session.State.Contenders[0];
                    IsolateContenders(session, player.Id);
                    session.SetContenderPose(player.Id, 0f, 0f, 0f);
                    session.State.SpawnChassisDrop(0f, 0f, vtolSpec);
                    Assert.True(session.TrySwapNearbyChassis(0));
                    session.SetContenderPose(player.Id, 0f, 0f, 0f, vtolHoverAgl: agl);

                    FollowCameraRigState rig = default;
                    float pitchRad = pitchDeg * (MathF.PI / 180f);
                    rig.Reset(pitchRad, 0f);
                    float maxYawDriftDeg = 0f;

                    for (int t = 0; t < 180; t++)
                    {
                        var (ax, ay, az) = ComputeAimPoint(session, player, 0f, pitchRad, ref rig);
                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: 1f,
                            Steer: 0f,
                            AimWorldX: ax,
                            AimWorldZ: az,
                            Fire: false,
                            InteractPickup: false,
                            Brake: false,
                            AimWorldY: ay));
                        session.Step();
                        float driftDeg = MathF.Abs(MatchRules.NormalizeAngle(player.Yaw)) * (180f / MathF.PI);
                        if (driftDeg > maxYawDriftDeg) maxYawDriftDeg = driftDeg;
                    }

                    Assert.True(maxYawDriftDeg <= 0.5f,
                        $"{vtolSpec.Id} agl={agl:F1}m pitch=+{pitchDeg:F0}deg hold-W yaw drift {maxYawDriftDeg:F3}deg > 0.5deg");
                }

                // +45 deg mouse yaw tracking at 2.5m AGL, +62 deg downward pitch
                using (var yawSession = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true))
                {
                    var player = yawSession.State.Contenders[0];
                    IsolateContenders(yawSession, player.Id);
                    yawSession.SetContenderPose(player.Id, 0f, 0f, 0f);
                    yawSession.State.SpawnChassisDrop(0f, 0f, vtolSpec);
                    Assert.True(yawSession.TrySwapNearbyChassis(0));
                    yawSession.SetContenderPose(player.Id, 0f, 0f, 0f, vtolHoverAgl: 2.5f);

                    FollowCameraRigState rig = default;
                    float pitchRad = 62f * (MathF.PI / 180f);
                    rig.Reset(pitchRad, 0f);
                    const float targetCamYaw = MathF.PI / 4f;

                    for (int t = 0; t < 120; t++)
                    {
                        var (ax, ay, az) = ComputeAimPoint(yawSession, player, targetCamYaw, pitchRad, ref rig);
                        yawSession.SetHumanInput(0, new PlayerInput(
                            Throttle: 0f,
                            Steer: 0f,
                            AimWorldX: ax,
                            AimWorldZ: az,
                            Fire: false,
                            InteractPickup: false,
                            Brake: false,
                            AimWorldY: ay));
                        yawSession.Step();
                    }

                    float yawErrDeg = MathF.Abs(MatchRules.NormalizeAngle(player.Yaw - targetCamYaw)) * (180f / MathF.PI);
                    Assert.True(yawErrDeg < 3.0f,
                        $"{vtolSpec.Id} at 2.5m AGL/+62deg failed to track +45deg mouse yaw (err={yawErrDeg:F2}deg)");
                }
            }

            // 3. Close 1.5-4m wall standoff holds ~0 deg aim yaw
            foreach (float standoff in new[] { 1.5f, 2.5f, 4.0f })
            {
                Vector3 contenderPos = new(0f, 2.5f, 0f);
                FollowCameraRigState rig = default;
                rig.Reset(0.15f, 0f);
                var input = new FollowCameraInput(
                    ContenderPos: contenderPos,
                    IsInDropPod: false,
                    ChassisId: Catalog.Hornet.Id,
                    HalfWidth: Catalog.Hornet.HalfWidth,
                    HalfHeight: Catalog.Hornet.HalfHeight,
                    HalfLength: Catalog.Hornet.HalfLength,
                    CameraYawRad: 0f,
                    CameraZoom: 1f,
                    TargetActivePitchRad: 0.15f,
                    FovDeg: ClientCameraRigMath.DefaultFovDeg,
                    Dt: 1f / 60f,
                    IsVtol: Catalog.Hornet.IsVtol,
                    IsWalker: Catalog.Hornet.IsWalker);
                var pose = ClientCameraRigMath.ComputeFollowCameraPose(in input, ref rig);
                float tWall = (standoff - pose.Position.Z) / pose.LookDir.Z;
                Assert.True(tWall > ClientCameraRigMath.NearPlane);
                Vector3 wallHit = pose.Position + pose.LookDir * tWall;
                float aimYawDeg = MathF.Abs(MathF.Atan2(wallHit.X - contenderPos.X, wallHit.Z - contenderPos.Z)) * (180f / MathF.PI);
                Assert.True(aimYawDeg < 0.05f, $"Wall standoff {standoff:F1}m aim yaw {aimYawDeg:F4}deg >= 0.05deg");
            }

            // 4. Left/right cover corner peeking is symmetric
            static (bool Hit, float HitDist) RaycastAabb(Vector3 orig, Vector3 dir, float maxDist, Vector3 bMin, Vector3 bMax)
            {
                float tMin = 0f;
                float tMax = maxDist;
                for (int axis = 0; axis < 3; axis++)
                {
                    float o = axis == 0 ? orig.X : axis == 1 ? orig.Y : orig.Z;
                    float d = axis == 0 ? dir.X : axis == 1 ? dir.Y : dir.Z;
                    float mn = axis == 0 ? bMin.X : axis == 1 ? bMin.Y : bMin.Z;
                    float mx = axis == 0 ? bMax.X : axis == 1 ? bMax.Y : bMax.Z;
                    if (MathF.Abs(d) < 1e-6f)
                    {
                        if (o < mn || o > mx) return (false, 0f);
                    }
                    else
                    {
                        float inv = 1f / d;
                        float t1 = (mn - o) * inv;
                        float t2 = (mx - o) * inv;
                        if (t1 > t2) (t1, t2) = (t2, t1);
                        tMin = MathF.Max(tMin, t1);
                        tMax = MathF.Min(tMax, t2);
                        if (tMin > tMax) return (false, 0f);
                    }
                }
                return tMin >= 0f && tMin <= maxDist ? (true, tMin) : (false, 0f);
            }

            Vector3 leftCoverMin = new(-20f, 0f, -12f);
            Vector3 leftCoverMax = new(0f, 12f, 2f);
            Vector3 rightCoverMin = new(0f, 0f, -12f);
            Vector3 rightCoverMax = new(20f, 12f, 2f);

            FollowCameraRigState leftRig = default;
            leftRig.Reset(0.18f, 0f);
            var leftInput = new FollowCameraInput(
                ContenderPos: new Vector3(1.5f, 3.0f, 0f),
                IsInDropPod: false,
                ChassisId: Catalog.Hornet.Id,
                HalfWidth: Catalog.Hornet.HalfWidth,
                HalfHeight: Catalog.Hornet.HalfHeight,
                HalfLength: Catalog.Hornet.HalfLength,
                CameraYawRad: 0.25f,
                CameraZoom: 1f,
                TargetActivePitchRad: 0.18f,
                FovDeg: ClientCameraRigMath.DefaultFovDeg,
                Dt: 1f / 60f,
                IsVtol: Catalog.Hornet.IsVtol,
                IsWalker: Catalog.Hornet.IsWalker);
            var leftPose = ClientCameraRigMath.ComputeFollowCameraPose(
                in leftInput,
                ref leftRig,
                castStaticRay: (o, d, m) => RaycastAabb(o, d, m, leftCoverMin, leftCoverMax));

            FollowCameraRigState rightRig = default;
            rightRig.Reset(0.18f, 0f);
            var rightInput = leftInput with
            {
                ContenderPos = new Vector3(-1.5f, 3.0f, 0f),
                CameraYawRad = -0.25f
            };
            var rightPose = ClientCameraRigMath.ComputeFollowCameraPose(
                in rightInput,
                ref rightRig,
                castStaticRay: (o, d, m) => RaycastAabb(o, d, m, rightCoverMin, rightCoverMax));

            Assert.True(MathF.Abs(leftPose.Position.X + rightPose.Position.X) < 1e-4f,
                $"Asymmetric VTOL corner camera X: left={leftPose.Position.X:F4}, right={rightPose.Position.X:F4}");
            Assert.True(MathF.Abs(leftPose.Position.Y - rightPose.Position.Y) < 1e-4f);
            Assert.True(MathF.Abs(leftPose.Position.Z - rightPose.Position.Z) < 1e-4f);
        }

        [Fact]
        public void Vtol_ArenaBots_Detour69mSionBuildingWhenEngineDegraded_AndFlyOver22mBuildingWhenHealthy()
        {
            static void PinHornetEnginePerformance(ChassisGrid grid, float targetPerf)
            {
                for (int i = 0; i < grid.Mounted.Count; i++)
                {
                    var mod = grid.Mounted[i];
                    if (mod.Spec.Kind != HardpointKind.Engine) continue;
                    var hp = grid.FindHardpoint(mod.HardpointId);
                    if (hp is null) continue;
                    float highPlateau = mod.Spec.OptimalTemp + mod.Spec.PlateauWidth * 0.5f;
                    float temp = targetPerf >= 0.99f
                        ? mod.Spec.OptimalTemp
                        : mod.Spec.MaxTemp - Math.Clamp(targetPerf, 0.01f, 0.99f) * (mod.Spec.MaxTemp - highPlateau);
                    for (int dy = 0; dy < hp.Height; dy++)
                    {
                        for (int dx = 0; dx < hp.Width; dx++)
                        {
                            if (grid.Spec.IsActive(hp.X + dx, hp.Y + dy))
                            {
                                grid.Temperature[hp.X + dx, hp.Y + dy] = temp;
                            }
                        }
                    }
                    mod.CurrentTemp = temp;
                    mod.CurrentPerformance = mod.Spec.Performance(temp);
                }
            }

            // Part A: Degraded Hornet (enginePerf ~ 0.125) detours laterally around 69m sion_1365 without wall stall
            using (var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 1,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: false))
            {
                var b1365 = session.State.SionMap!.Buildings.First(b => b.Id == "sion_1365");
                Assert.True((b1365.RoofY - b1365.GroundY) > 60f, $"Expected 69m sion_1365, got {b1365.RoofY - b1365.GroundY:F1}m");

                var c0 = session.State.Contenders[0];
                IsolateContenders(session, c0.Id);
                session.SetContenderPose(c0.Id, b1365.CenterX, b1365.CenterZ - b1365.HalfZ - 34f, yaw: 0f);
                session.State.SpawnChassisDrop(c0.X, c0.Z, Catalog.Hornet);
                Assert.True(session.State.TrySwapNearbyChassis(c0.Id));

                float startZ = b1365.CenterZ - b1365.HalfZ - 34f;
                float goalX = b1365.CenterX;
                float goalZ = b1365.CenterZ + b1365.HalfZ + 38f;
                session.SetContenderPose(c0.Id, b1365.CenterX, startZ, yaw: 0f, vtolHoverAgl: 20f);
                session.SetBotBrain(c0.Id, new DirectNavVtolBrain(goalX, goalZ));

                float maxLateralOffset = 0f;
                float maxProgressZ = startZ;
                for (int t = 0; t < 1500; t++)
                {
                    PinHornetEnginePerformance(c0.Grid, 0.125f);
                    session.Step();
                    float latOff = MathF.Abs(c0.X - b1365.CenterX);
                    if (latOff > maxLateralOffset) maxLateralOffset = latOff;
                    if (c0.Z > maxProgressZ) maxProgressZ = c0.Z;
                    if (c0.Z > b1365.CenterZ + b1365.HalfZ + 10f)
                    {
                        break;
                    }
                }

                _output.WriteLine($"Degraded Hornet vs sion_1365: final=({c0.X:F1},{c0.Z:F1}), maxLatOff={maxLateralOffset:F1}m, maxZ={maxProgressZ:F1}m (farEdge={b1365.CenterZ + b1365.HalfZ:F1}m)");
                Assert.True(maxLateralOffset >= b1365.HalfX * 0.45f,
                    $"Degraded Hornet failed to detour laterally around 69m sion_1365 (maxLatOff={maxLateralOffset:F1}m, halfX={b1365.HalfX:F1}m)");
                Assert.True(maxProgressZ > b1365.CenterZ + 10f,
                    $"Degraded Hornet stalled on 69m sion_1365 wall (maxZ={maxProgressZ:F1}m, startZ={startZ:F1}m, centerZ={b1365.CenterZ:F1}m)");
            }

            // Part B: Healthy Hornet (enginePerf 1.0) flies straight over 21.8m sion_2068
            using (var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 1,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: false))
            {
                var b2068 = session.State.SionMap!.Buildings.First(b => b.Id == "sion_2068");
                float h2068 = b2068.RoofY - b2068.GroundY;
                Assert.InRange(h2068, 18f, 26f);

                var c0 = session.State.Contenders[0];
                IsolateContenders(session, c0.Id);
                float startZ = b2068.CenterZ - b2068.HalfZ - 34f;
                float goalX = b2068.CenterX;
                float goalZ = b2068.CenterZ + b2068.HalfZ + 34f;
                session.SetContenderPose(c0.Id, b2068.CenterX, startZ, yaw: 0f);
                session.State.SpawnChassisDrop(c0.X, c0.Z, Catalog.Hornet);
                Assert.True(session.State.TrySwapNearbyChassis(c0.Id));
                session.SetContenderPose(c0.Id, b2068.CenterX, startZ, yaw: 0f, vtolHoverAgl: 18f);
                session.SetBotBrain(c0.Id, new DirectNavVtolBrain(goalX, goalZ));

                bool overflewRoof = false;
                float maxLateralOffset = 0f;
                for (int t = 0; t < 1200; t++)
                {
                    PinHornetEnginePerformance(c0.Grid, 1.0f);
                    session.Step();
                    float latOff = MathF.Abs(c0.X - b2068.CenterX);
                    if (latOff > maxLateralOffset) maxLateralOffset = latOff;
                    if (MathF.Abs(c0.Z - b2068.CenterZ) < b2068.HalfZ * 0.5f &&
                        latOff < 20f &&
                        c0.Y - Catalog.Hornet.HalfHeight > b2068.RoofY + 1.0f)
                    {
                        overflewRoof = true;
                    }
                    if (c0.Z > b2068.CenterZ + b2068.HalfZ + 10f)
                    {
                        break;
                    }
                }

                _output.WriteLine($"Healthy Hornet vs sion_2068 (h={h2068:F1}m): final=({c0.X:F1},{c0.Z:F1}), overflew={overflewRoof}, maxLatOff={maxLateralOffset:F1}m");
                Assert.True(overflewRoof, "Expected healthy Hornet to overfly 21.8m sion_2068 cleanly");
                Assert.True(maxLateralOffset < 25f, $"Expected healthy Hornet to fly straight over sion_2068 without wide lateral detour (maxLatOff={maxLateralOffset:F1}m)");
                Assert.True(c0.Z > b2068.CenterZ + b2068.HalfZ,
                    $"Healthy Hornet failed to clear far edge of sion_2068 (finalZ={c0.Z:F1}m <= farEdge={b2068.CenterZ + b2068.HalfZ:F1}m)");
            }
        }

        [Fact]
        public void Vtol_ConsecutiveStucksDetour_ExitsInOpenDesertAndReaches200mGoal()
        {
            foreach (int stallTicks in new[] { 60, 115 })
            {
                using var session = new ArenaSession(
                    seed: 42,
                    mapKind: ArenaMapKind.Desert,
                    slot0Human: false,
                    skipInitialDrop: true,
                    startInLobby: false,
                    squadSize: 1,
                    enableBackgroundCollisionWarm: false,
                    enableCameraDrones: false);

                var c0 = session.State.Contenders[0];
                IsolateContenders(session, c0.Id);
                session.SetContenderPose(c0.Id, 0f, 0f, yaw: 0f);
                session.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
                Assert.True(session.State.TrySwapNearbyChassis(c0.Id));

                var brain = new DirectNavVtolBrain(0f, 200f);
                session.SetBotBrain(c0.Id, brain);

                // Stall VTOL >= 0.85s (60 ticks = 1.0s => 1 stuck; 115 ticks = 1.92s => 2 consecutive stucks)
                for (int t = 0; t < stallTicks; t++)
                {
                    session.SetContenderPose(c0.Id, 0f, 0f, yaw: 0f, vtolHoverAgl: 18f);
                    session.Step();
                }

                Assert.True(brain.ConsecutiveStucks >= 1,
                    $"stallTicks={stallTicks}: expected _consecutiveStucks >= 1 after >=0.85s stall, got {brain.ConsecutiveStucks}");
                Assert.True(brain.LastSteering.InUnstuckRecovery,
                    $"stallTicks={stallTicks}: expected VTOL to enter detour recovery right after stall");

                // Release in open Desert and verify it clears _consecutiveStucks, exits InUnstuckRecovery, and reaches (0, 200)
                bool exitedRecovery = false;
                bool reachedGoal = false;
                float minGoalDist = float.MaxValue;
                for (int t = 0; t < 720; t++)
                {
                    session.Step();
                    float dist = MathF.Sqrt(c0.X * c0.X + (200f - c0.Z) * (200f - c0.Z));
                    if (dist < minGoalDist) minGoalDist = dist;
                    if (!brain.LastSteering.InUnstuckRecovery && brain.ConsecutiveStucks == 0)
                    {
                        exitedRecovery = true;
                    }
                    if (dist <= 5.0f)
                    {
                        reachedGoal = true;
                        break;
                    }
                }

                _output.WriteLine($"VtolDetourRelease stallTicks={stallTicks}: final=({c0.X:F1},{c0.Z:F1}), minGoalDist={minGoalDist:F1}m, consecutiveStucks={brain.ConsecutiveStucks}, inRecovery={brain.LastSteering.InUnstuckRecovery}");
                Assert.True(exitedRecovery, $"stallTicks={stallTicks}: VTOL remained locked in detour recovery in open Desert");
                Assert.Equal(0, brain.ConsecutiveStucks);
                Assert.False(brain.LastSteering.InUnstuckRecovery);
                Assert.True(reachedGoal, $"stallTicks={stallTicks}: VTOL failed to reach 200m open-Desert goal (minGoalDist={minGoalDist:F1}m)");
            }
        }

        [Fact]
        public void Vtol_ChassisSwapFromUnstuckGroundRig_ClearsUnstuckStateImmediately()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 1,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: false);

            var c0 = session.State.Contenders[0];
            Assert.Equal(Catalog.Jackal.Id, c0.Grid.Spec.Id);
            IsolateContenders(session, c0.Id);
            session.SetContenderPose(c0.Id, 0f, 0f, yaw: 0f);

            var brain = new DirectNavVtolBrain(0f, 200f);
            session.SetBotBrain(c0.Id, brain);

            // Pin Jackal at origin until ground unstuck recovery triggers (> 0.70s)
            for (int t = 0; t < 55; t++)
            {
                session.SetContenderPose(c0.Id, 0f, 0f, yaw: 0f);
                session.Step();
            }

            Assert.True(brain.IsRecovering, "Expected Jackal to enter ground unstuck recovery (_unstuckTimer > 0f)");
            Assert.True(brain.LastSteering.InUnstuckRecovery, "Expected Jackal InUnstuckRecovery == true before swap");
            Assert.True(brain.ConsecutiveStucks >= 1, "Expected Jackal _consecutiveStucks >= 1 before swap");

            // Swap to Hornet at the exact same position (no >3m pose jump)
            session.State.SpawnChassisDrop(c0.X, c0.Z, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(c0.Id));
            Assert.Equal(Catalog.Hornet.Id, c0.Grid.Spec.Id);

            session.Step();

            Assert.False(brain.IsRecovering, "Expected chassis swap to clear _unstuckTimer immediately");
            Assert.Equal(0, brain.ConsecutiveStucks);
            Assert.False(brain.LastSteering.InUnstuckRecovery,
                "Expected Hornet InUnstuckRecovery to become false immediately on first tick after same-position swap from unstuck Jackal");

            // Verify clean forward flight in open Desert without re-entering recovery
            int recoveryTicksAfterSwap = 0;
            for (int t = 0; t < 240; t++)
            {
                session.Step();
                if (brain.LastSteering.InUnstuckRecovery)
                {
                    recoveryTicksAfterSwap++;
                }
            }
            Assert.Equal(0, recoveryTicksAfterSwap);
            Assert.True(c0.Z > 40f, $"Expected swapped Hornet to cruise toward 200m goal, got Z={c0.Z:F1}m");
        }

        [Fact]
        public void Vtol_SionHighAltitudeClimbAbove460m_StaysInsideMapHalfExtentWithZeroAltitudeClamp()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 1,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: false);

            var player = session.State.Contenders[0];
            IsolateContenders(session, player.Id);

            float halfExtent = session.State.Terrain.MapHalfExtent;
            float startZ = halfExtent - 40f;
            session.SetContenderPose(player.Id, 0f, startZ, yaw: 0f);
            session.State.SpawnChassisDrop(0f, startZ, Catalog.Hornet);
            Assert.True(session.TrySwapNearbyChassis(0));
            session.SetContenderPose(player.Id, 0f, startZ, yaw: 0f, vtolHoverAgl: 425f);

            // Climb above 460m (above Sion's 445m ArenaBoundaryBoxes ceiling) with no altitude clamp.
            for (int t = 0; t < 180; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: 0f,
                    AimWorldZ: halfExtent + 500f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false,
                    VerticalThrottle: 1f));
                session.Step();
            }

            float climbedBottomY = player.Y - player.Grid.Spec.HalfHeight;
            Assert.True(climbedBottomY > 460f,
                $"Expected Hornet to climb freely above 460m on Sion without altitude clamp, got bottomY={climbedBottomY:F2}m");

            // Fly full throttle toward Z > MapHalfExtent while remaining above 460m.
            float maxZSeen = player.Z;
            float minBottomYDuringRun = climbedBottomY;
            for (int t = 0; t < 240; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0f,
                    AimWorldX: 0f,
                    AimWorldZ: halfExtent + 500f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false,
                    VerticalThrottle: 0f));
                session.Step();

                if (player.Z > maxZSeen) maxZSeen = player.Z;
                float bottomY = player.Y - player.Grid.Spec.HalfHeight;
                if (bottomY < minBottomYDuringRun) minBottomYDuringRun = bottomY;
            }

            float expectedBound = halfExtent - MathF.Max(player.Grid.Spec.HalfWidth, player.Grid.Spec.HalfLength);
            _output.WriteLine(
                $"SionHighAltPerimeter: halfExtent={halfExtent:F1}, expectedBound={expectedBound:F2}, " +
                $"climbedBottomY={climbedBottomY:F2}, minBottomY={minBottomYDuringRun:F2}, " +
                $"finalPos=({player.X:F2},{player.Y:F2},{player.Z:F2}), velZ={player.VelZ:F3}, maxZSeen={maxZSeen:F2}");

            Assert.True(minBottomYDuringRun > 460f,
                $"Expected Hornet to hold above 460m without altitude clamp, got minBottomY={minBottomYDuringRun:F2}m");
            Assert.True(maxZSeen <= halfExtent,
                $"Hornet escaped MapHalfExtent={halfExtent:F1}m above 445m wall (maxZSeen={maxZSeen:F2}m)");
            Assert.InRange(player.Z, expectedBound - 0.5f, expectedBound + 0.05f);
            Assert.True(player.VelZ <= 0.05f,
                $"Expected outward VelZ zeroed against perimeter, got VelZ={player.VelZ:F3} m/s");
        }
    }
}
