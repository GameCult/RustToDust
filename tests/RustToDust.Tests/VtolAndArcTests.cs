using System;
using System.Linq;
using RustToDust.Core;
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
                using var session = new ArenaSession(seed: 42);
                IsolateContenders(session, 0);
                var player = session.State.Player;
                session.SetContenderPose(player.Id, 0f, 0f, 0f);

                session.State.SpawnChassisDrop(player.X, player.Z, vtolSpec);
                Assert.True(session.TrySwapNearbyChassis());
                Assert.Equal(vtolSpec.Id, player.Grid.Spec.Id);
                Assert.True(player.Grid.Spec.IsVtol);

                float gh0 = session.State.Terrain.SampleHeight(player.X, player.Z);
                float initialAgl = player.Y - vtolSpec.HalfHeight - gh0;

                // Climb with VerticalThrottle = +1 for 2.5s (150 ticks)
                for (int t = 0; t < 150; t++)
                {
                    session.Step(new PlayerInput(0.4f, 0.1f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: 1f));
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
                    session.Step(new PlayerInput(0f, 0f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: 0f));
                }
                float ghSettled = session.State.Terrain.SampleHeight(player.X, player.Z);
                float settledAgl = player.Y - vtolSpec.HalfHeight - ghSettled;
                for (int t = 0; t < 60; t++)
                {
                    session.Step(new PlayerInput(0f, 0f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: 0f));
                }
                float ghHeld = session.State.Terrain.SampleHeight(player.X, player.Z);
                float heldAgl = player.Y - vtolSpec.HalfHeight - ghHeld;
                Assert.InRange(heldAgl, player.TargetHoverAltAgl - 1.5f, player.TargetHoverAltAgl + 1.5f);
                Assert.InRange(heldAgl, settledAgl - 1.0f, settledAgl + 1.0f);

                // Descend with VerticalThrottle = -1 for 3s (180 ticks) - should settle smoothly near 2.5m clearance
                for (int t = 0; t < 180; t++)
                {
                    session.Step(new PlayerInput(0f, 0f, player.X, player.Z + 30f, false, false, false, VerticalThrottle: -1f));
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
            using var session = new ArenaSession(seed: 42);
            var player = session.State.Player;
            var overheadVtol = session.State.Contenders[1];
            var distantGroundRig = session.State.Contenders[2];
            IsolateContenders(session, player.Id, overheadVtol.Id);

            // Swap player to Anvil (heavy tracked tank, weapons capped at +30 deg pitch)
            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
            Assert.True(session.TrySwapNearbyChassis());
            Assert.Equal("anvil", player.Grid.Spec.Id);

            // Swap contender 1 to Hornet and position it high overhead (~14m horizontal, ~38m above player => ~+69 deg pitch!)
            session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f);
            session.State.SpawnChassisDrop(0f, 14f, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(overheadVtol.Id));
            Assert.Equal("hornet", overheadVtol.Grid.Spec.Id);
            overheadVtol.AiScavengeCooldown = 999f;
            overheadVtol.TargetHoverAltAgl = 38f;
            session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f);
            // Step once to seat bodies cleanly
            session.Step(new PlayerInput(0f, 0f, overheadVtol.X, overheadVtol.Z, false, false, true, AimWorldY: overheadVtol.Y));

            float vtolArmorBefore = overheadVtol.Grid.TotalArmorRatio();

            // 1. Anvil's main cannons (-10..+30 deg) CANNOT fire at +69 deg overhead VTOL
            for (int t = 0; t < 20; t++)
            {
                overheadVtol.TargetHoverAltAgl = 38f;
                session.SetContenderPose(overheadVtol.Id, 0f, 14f, 0f);
                session.Step(new PlayerInput(
                    0f, 0f,
                    overheadVtol.X, overheadVtol.Z,
                    Fire: true,
                    InteractPickup: false,
                    Brake: true,
                    AimWorldY: overheadVtol.Y));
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
                session.Step(new PlayerInput(
                    0f, 0f,
                    overheadVtol.X, overheadVtol.Z,
                    Fire: true,
                    InteractPickup: false,
                    Brake: true,
                    AimWorldY: overheadVtol.Y));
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
            session.SetContenderPose(distantGroundRig.Id, 0f, 154f, MathF.PI);
            // Unmount player's PD so only distant rig shoots now
            player.Grid.TryMount(Catalog.Mg762, "hp.weapon.sponson_r");

            float vtolArmorBeforeDistant = overheadVtol.Grid.TotalArmorRatio();
            for (int t = 0; t < 90; t++)
            {
                session.Step(new PlayerInput(0f, 0f, 0f, -20f, false, false, true));
            }
            Assert.True(overheadVtol.Grid.TotalArmorRatio() < vtolArmorBeforeDistant,
                "Expected distant ground rig 140m away (~15 deg pitch) to hit the hovering Hornet inside its 30 deg cannon arc");
        }

        [Fact]
        public void GroundRigWithWideArcPd_AutoTracksNearbyAirborneVtolWithoutManualFire()
        {
            using var session = new ArenaSession(seed: 42);
            var player = session.State.Player;
            var overheadVtol = session.State.Contenders[1];
            IsolateContenders(session, player.Id, overheadVtol.Id);

            // Swap player to Jackal, mount Wide-Arc PD, leave Fire = false and aim elsewhere!
            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            Assert.True(player.Grid.TryMount(Catalog.PointDefenseFlak, "hp.weapon.roof"));

            session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);
            session.State.SpawnChassisDrop(20f, 25f, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(overheadVtol.Id));
            Assert.Equal("hornet", overheadVtol.Grid.Spec.Id);
            overheadVtol.AiScavengeCooldown = 999f;
            overheadVtol.TargetHoverAltAgl = 28f;
            session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);

            float vtolArmorBefore = overheadVtol.Grid.TotalArmorRatio();
            bool sawAutoTracer = false;
            for (int t = 0; t < 45; t++)
            {
                overheadVtol.TargetHoverAltAgl = 28f;
                session.SetContenderPose(overheadVtol.Id, 20f, 25f, 0f);
                session.Step(new PlayerInput(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: 0f,
                    AimWorldZ: -50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: true));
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
            var state = new MatchState(seed: 42);
            var player = state.Player;

            // Swap to Anvil (starter Jackal transfers 1 weapon into hp.weapon.sponson_l, leaving hp.weapon.siege_l, hp.weapon.siege_r, hp.weapon.sponson_r empty!)
            state.SpawnChassisDrop(player.X, player.Z, Catalog.Anvil);
            Assert.True(state.TrySwapNearbyChassis());
            Assert.Null(player.Grid.GetMountedOn("hp.weapon.siege_l"));
            int cargoBefore = player.Grid.Cargo.Count;

            // Drop 1x1 PointDefenseFlak right at player and press [E]
            state.SpawnModuleDrop(player.X + 0.5f, player.Z, Catalog.PointDefenseFlak);
            MatchRules.ApplyPlayerInput(state, new PlayerInput(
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
            MatchRules.ApplyPlayerInput(state, new PlayerInput(
                0f, 0f, player.X, player.Z + 10f,
                Fire: false,
                InteractPickup: true,
                Brake: false));

            Assert.Equal(cargoBefore + 1, player.Grid.Cargo.Count);
            Assert.Equal(Catalog.Flak.Id, player.Grid.Cargo[^1].Id);
        }
    }
}
