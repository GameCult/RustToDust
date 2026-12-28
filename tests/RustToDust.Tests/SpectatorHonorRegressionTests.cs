using System;
using System.Collections.Generic;
using RustToDust.ArenaBots.Brains.Spectators;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SpectatorHonorRegressionTests
    {
        private static readonly HashSet<WeaponArchetypeKind> DishonorableExemplarArchetypes = new()
        {
            WeaponArchetypeKind.PulsedBeamSweeper,
            WeaponArchetypeKind.PointDefenseWeb,
            WeaponArchetypeKind.LoiteringLaserDrone,
            WeaponArchetypeKind.RefractingPrismLance,
            WeaponArchetypeKind.ArcDischargeLance,
            WeaponArchetypeKind.RailPlasmaBeam
        };

        [Fact]
        public void ClearedSpectator_WithOccludedAssignedTarget_FiresZeroShotsAtInnocentBystander()
        {
            using var session = new ArenaSession(seed: 1337, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            session.RecordStepEvents = true;

            var bystander = session.State.Contenders[0];
            var target = session.State.Contenders[1];

            // Isolate bystander (in-ring, directly in front of the hunter) and target (far away / occluded).
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(session.State.Contenders[i].Id, -650f + i * 10f, -650f, 0f);
            }

            session.SetContenderPose(bystander.Id, 0f, 0f, 0f);
            session.SetContenderPose(target.Id, 900f, 900f, 0f);
            target.MaxThermalRatio = 0f;

            float bystanderInitCore = bystander.Grid.CoreHp;
            float bystanderInitArmor = bystander.Grid.TotalArmorRatio();

            var hunter = SpectatorLoadouts.CreateSpectatorState(9001, 2, Catalog.Condor, 0f, 35f, 1337, 1);
            hunter.Stance = SpectatorStance.Cleared;
            hunter.TargetContenderId = target.Id;
            hunter.HasTargetLos = false;
            hunter.LastKnownTargetX = target.X;
            hunter.LastKnownTargetY = target.Y;
            hunter.LastKnownTargetZ = target.Z;
            hunter.TimeSinceLastSeen = 0.5f;

            session.State.Spectators.ReplaceSlot(0, hunter, allowReplaceAlive: true);
            // Place hunter directly facing the innocent bystander at close range.
            session.SetSpectatorPose(hunter.Id, 0f, -45f, 0f);

            int hunterOrdnanceFired = 0;
            for (int tick = 0; tick < 180; tick++)
            {
                // Keep target far out of sensor/LOS range and bystander pinned right in front of the hunter.
                session.SetContenderPose(bystander.Id, 0f, 0f, 0f);
                session.SetContenderPose(target.Id, 900f, 900f, 0f);
                hunter.HasTargetLos = false;

                session.Step();

                var pool = session.Ordnance.PoolSpan;
                for (int i = 0; i < pool.Length; i++)
                {
                    if (pool[i].Active && pool[i].IsSpectatorShooter)
                    {
                        hunterOrdnanceFired++;
                    }
                }
            }

            Assert.Equal(0, hunterOrdnanceFired);
            Assert.False(hunter.FireCmd);
            Assert.Equal(bystanderInitCore, bystander.Grid.CoreHp, precision: 4);
            Assert.Equal(bystanderInitArmor, bystander.Grid.TotalArmorRatio(), precision: 4);
        }

        [Fact]
        public void RingEscalation_And_SpectatorLoadouts_NeverSpawnExemplarInCondor()
        {
            Assert.True(RingEscalation.ReinforceGearTier(300f, airborne: true) <= 2);
            Assert.Equal(3, RingEscalation.ReinforceGearTier(300f, airborne: false));
            Assert.Equal(SpectatorTier.Patron, SpectatorLoadouts.TierForGearTier(RingEscalation.ReinforceGearTier(300f, airborne: true)));
            Assert.Equal(SpectatorTier.Exemplar, SpectatorLoadouts.TierForGearTier(RingEscalation.ReinforceGearTier(300f, airborne: false)));

            for (int seed = 1; seed <= 50; seed++)
            {
                var condor = SpectatorLoadouts.CreateSpectatorState(
                    id: 1000 + seed,
                    gearTier: 3,
                    chassis: Catalog.Condor,
                    angle: 0f,
                    ringOffset: 35f,
                    matchSeed: seed,
                    serial: seed);

                Assert.NotEqual(SpectatorTier.Exemplar, condor.Tier);
                Assert.Equal(SpectatorTier.Patron, condor.Tier);
            }
        }

        [Fact]
        public void ExemplarLoadouts_RefuseDishonorableBeamDroneAndApexWeapons_WhilePatronsCanStillBringThem()
        {
            ChassisSpec[] groundedChassis = { Catalog.Raptor, Catalog.Breaker, Catalog.Bastion, Catalog.Anvil };

            foreach (var chassis in groundedChassis)
            {
                for (int seed = 1; seed <= 100; seed++)
                {
                    var ex = SpectatorLoadouts.CreateSpectatorState(
                        id: 2000 + seed,
                        gearTier: 3,
                        chassis: chassis,
                        angle: 0f,
                        ringOffset: 35f,
                        matchSeed: seed,
                        serial: seed * 17);

                    Assert.Equal(SpectatorTier.Exemplar, ex.Tier);
                    Assert.False(ex.Grid.Spec.IsVtol);

                    foreach (var mounted in ex.Grid.Mounted)
                    {
                        if (mounted.Spec.Kind != HardpointKind.Weapon)
                        {
                            continue;
                        }

                        if (ProceduralWeaponGenerator.TryParseId(mounted.Spec.Id, out var key))
                        {
                            var arch = (WeaponArchetypeKind)key.Archetype;
                            Assert.False(
                                DishonorableExemplarArchetypes.Contains(arch),
                                $"Exemplar on {chassis.Id} (seed={seed}) mounted dishonorable weapon {arch} ({mounted.Spec.Name})");
                            Assert.True(
                                key.Tier <= 2,
                                $"Exemplar on {chassis.Id} (seed={seed}) mounted Apex tier-{key.Tier} weapon ({mounted.Spec.Name})");
                        }
                    }
                }
            }

            // Confirm Tourists / Patrons in Condors are still allowed to bring PulsedBeamSweeper / PointDefenseWeb.
            bool patronCondorBroughtDishonorableToy = false;
            for (int seed = 1; seed <= 100 && !patronCondorBroughtDishonorableToy; seed++)
            {
                var patronCondor = SpectatorLoadouts.CreateSpectatorState(
                    id: 3000 + seed,
                    gearTier: 2,
                    chassis: Catalog.Condor,
                    angle: 0f,
                    ringOffset: 35f,
                    matchSeed: seed,
                    serial: seed * 13);

                Assert.Equal(SpectatorTier.Patron, patronCondor.Tier);
                foreach (var mounted in patronCondor.Grid.Mounted)
                {
                    if (mounted.Spec.Kind == HardpointKind.Weapon &&
                        ProceduralWeaponGenerator.TryParseId(mounted.Spec.Id, out var key) &&
                        ((WeaponArchetypeKind)key.Archetype == WeaponArchetypeKind.PulsedBeamSweeper ||
                         (WeaponArchetypeKind)key.Archetype == WeaponArchetypeKind.PointDefenseWeb))
                    {
                        patronCondorBroughtDishonorableToy = true;
                        break;
                    }
                }
            }

            Assert.True(patronCondorBroughtDishonorableToy, "Expected Patron Condor pool to still allow PulsedBeamSweeper / PointDefenseWeb.");
        }
    }
}
