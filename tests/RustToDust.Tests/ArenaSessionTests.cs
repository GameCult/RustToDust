using System;
using System.Collections.Generic;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class ArenaSessionTests
    {
        [Fact]
        public void DrivingAndFiring_MovesBuggyInYmirAndBuildsWeaponHeat()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            float startX = player.X;
            float startZ = player.Z;
            float startYaw = player.Yaw;
            int tracerTicks = 0;

            for (int tick = 0; tick < 120; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0.45f,
                    AimWorldX: player.X + 40f,
                    AimWorldZ: player.Z + 10f,
                    Fire: true,
                    InteractPickup: false,
                    Brake: false));
                session.Step();

                if (session.State.Tracers.Count > 0)
                {
                    tracerTicks++;
                }
            }

            float dx = player.X - startX;
            float dz = player.Z - startZ;
            float displacement = MathF.Sqrt(dx * dx + dz * dz);
            float yawDelta = MathF.Abs(MatchRules.NormalizeAngle(player.Yaw - startYaw));

            Assert.True(displacement > 10f, $"Expected >10m displacement, got {displacement:F2}m");
            Assert.True(yawDelta > 0.2f, $"Expected yaw change >0.2 rad, got {yawDelta:F2} rad");

            var weapon = player.Grid.GetMountedOn("hp.weapon.roof");
            Assert.NotNull(weapon);
            Assert.True(weapon!.CurrentTemp > ChassisGrid.AmbientTemp + 5f);
            Assert.True(tracerTicks > 0);
        }

        [Fact]
        public void ChassisSwap_ToManticoreAndRaptor_ReplacesBodyWithoutLeakingYmirLanes()
        {
            using var session = new ArenaSession(seed: 77, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            int initialFreeSlots = session.World.FreeBodySlots;

            // Step once to settle world
            session.Step();

            // Spawn Manticore (Dorsal) right beside player and swap
            session.State.SpawnChassisDrop(player.X + 1f, player.Z + 1f, Catalog.Manticore);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal("manticore", player.Grid.Spec.Id);
            Assert.Equal(GridPlane.Dorsal, player.Grid.Spec.Plane);

            // Step so Ymir reclaims old tombstone lane
            session.Step();
            Assert.Equal(initialFreeSlots, session.World.FreeBodySlots);

            // Now spawn Raptor (Coronal) beside player and swap
            session.State.SpawnChassisDrop(player.X + 1f, player.Z + 1f, Catalog.Raptor);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal("raptor", player.Grid.Spec.Id);
            Assert.Equal(GridPlane.Coronal, player.Grid.Spec.Plane);

            session.Step();
            Assert.Equal(initialFreeSlots, session.World.FreeBodySlots);
        }

        [Fact]
        public void Raycast_RespectsStaticCoverWalls()
        {
            using var session = new ArenaSession(seed: 12);
            var c0 = session.State.ArenaCoverBoxes[0];
            float rayStartZ = c0.Z - c0.HalfZ - 5f;
            float raySpanZ = c0.HalfZ * 2f + 10f;

            // A ray from one side of cover block #0 to the other must hit the static cover wall!
            var blockedHit = session.World.CastRayClosest((c0.X, c0.Y, rayStartZ), (0f, 0f, raySpanZ));
            Assert.True(blockedHit.Hit);
            Assert.True(blockedHit.Point.Z < c0.Z, $"Expected cover hit before z={c0.Z:F2}, got z={blockedHit.Point.Z:F2}");
            Assert.InRange(blockedHit.StableId, 10UL, 99UL); // Static cover StableId range

            // Ray high above the cover block passes unobstructed
            var clearHit = session.World.CastRayClosest((c0.X, c0.Y + c0.HalfY + 2.0f, rayStartZ), (0f, 0f, raySpanZ));
            Assert.False(clearHit.Hit);
        }

        [Fact]
        public void BroadsideFire_UsesDirectionalSupportRadiusNotMaxExtent()
        {
            using var session = new ArenaSession(seed: 19, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];

            // Swap to Tank / Anvil (HalfWidth = 1.93m, HalfLength = 2.83m) where broadside vs forward differs by ~0.9m.
            session.State.SpawnChassisDrop(player.X + 0.5f, player.Z + 0.5f, Catalog.Tank);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal(Catalog.Tank.Id, player.Grid.Spec.Id);

            // Step once to settle body, then aim strictly perpendicular (broadside) to player's Yaw.
            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, false));
            session.Step();
            float broadsideX = MathF.Cos(player.Yaw);
            float broadsideZ = -MathF.Sin(player.Yaw);

            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: player.X + broadsideX * 30f,
                AimWorldZ: player.Z + broadsideZ * 30f,
                Fire: true,
                InteractPickup: false,
                Brake: true));
            session.Step();

            Assert.NotEmpty(session.State.Tracers);
            var tracer = session.State.Tracers[^1];
            float dx = tracer.StartX - player.X;
            float dz = tracer.StartZ - player.Z;
            float muzzleHorizDist = MathF.Sqrt(dx * dx + dz * dz);

            // Expected broadside clearance = HalfWidth (1.65) + 0.35 = 2.00m (well below HalfLength + 0.55 = 3.20m)
            Assert.InRange(muzzleHorizDist, player.Grid.Spec.HalfWidth + 0.25f, player.Grid.Spec.HalfWidth + 0.50f);
        }

        [Fact]
        public void TracerEvent_AssignsMonotonicId_AndPreservesAcrossAdvance()
        {
            using var session = new ArenaSession(seed: 19, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            float aimX = player.X + MathF.Sin(player.Yaw) * 25f;
            float aimZ = player.Z + MathF.Cos(player.Yaw) * 25f;

            var ids = new List<int>();
            for (int tick = 0; tick < 30 && ids.Count < 2; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, aimX, aimZ, Fire: true, InteractPickup: false, Brake: true));
                session.Step();
                foreach (var t in session.State.Tracers)
                {
                    if (!ids.Contains(t.Id))
                    {
                        ids.Add(t.Id);
                    }
                }
            }

            Assert.True(ids.Count >= 2, $"Expected at least 2 distinct tracer IDs, got {ids.Count}");
            Assert.True(ids[0] > 0 && ids[1] > ids[0], $"Expected monotonic tracer IDs, got [{ids[0]}, {ids[1]}]");

            int trackedId = session.State.Tracers[^1].Id;
            float ttlBefore = session.State.Tracers[^1].Ttl;
            MatchRules.AdvanceTracers(session.State, 0.01f);
            var after = session.State.Tracers.Find(t => t.Id == trackedId);
            Assert.Equal(trackedId, after.Id);
            Assert.True(after.Ttl < ttlBefore);
        }

        [Fact]
        public void ChassisSwap_ToManticore_TailRecoillessFiresAndHitsTarget()
        {
            using var session = new ArenaSession(seed: 77, slot0Human: true, skipInitialDrop: true);
            session.SetContenderPose(0, 0f, 0f, 0f);
            var player = session.State.Contenders[0];
            session.Step();

            session.State.SpawnChassisDrop(player.X + 1f, player.Z + 1f, Catalog.Manticore);
            Assert.True(session.TrySwapNearbyChassis(0));
            Assert.Equal("manticore", player.Grid.Spec.Id);

            Assert.True(player.Grid.TryMount(Catalog.Recoilless, "hp.weapon.tail"));
            var tailGun = player.Grid.GetMountedOn("hp.weapon.tail");
            Assert.NotNull(tailGun);
            Assert.Equal("recoilless", tailGun!.Spec.Id);

            // Position enemy contender directly ahead in open sight
            var enemy = session.State.Contenders[1];
            float targetX = player.X + MathF.Sin(player.Yaw) * 28f;
            float targetZ = player.Z + MathF.Cos(player.Yaw) * 28f;
            session.SetContenderPose(enemy.Id, targetX, targetZ, player.Yaw + MathF.PI);
            float enemyHpBefore = enemy.Grid.CoreHp + enemy.Grid.TotalArmorRatio() * 1000f;

            // Fire all weapon groups (including recoilless on hp.weapon.tail)
            float dmgBefore = player.DamageDealt;
            bool sawRecoillessTracer = false;
            for (int tick = 0; tick < 25; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    0f, 0f, targetX, targetZ,
                    Fire: true, InteractPickup: false, Brake: true,
                    FireGroupMask: 0x0F));
                session.Step();
                if (session.State.Tracers.Exists(t => t.WeaponId == "recoilless"))
                {
                    sawRecoillessTracer = true;
                }
                if (player.DamageDealt > dmgBefore && sawRecoillessTracer)
                {
                    break;
                }
            }

            Assert.True(sawRecoillessTracer, "Expected Manticore hp.weapon.tail recoilless to emit a tracer");
            Assert.True(player.DamageDealt > dmgBefore, "Expected Manticore hp.weapon.tail recoilless to fire and damage enemy target");
            Assert.True(enemy.Grid.CoreHp + enemy.Grid.TotalArmorRatio() * 1000f < enemyHpBefore);
        }
    }
}
