using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Numerics;
using RustToDust.Core;
using RustToDust.DirectoryService;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class CameraDroneSwarmTests
    {
        private readonly ITestOutputHelper _output;

        public CameraDroneSwarmTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void TrueState_OccludedSionCombatant_SwarmedOverheadAboveRoofWithoutRadarWallhack()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: true);

            var state = session.State;
            Assert.NotNull(state.CameraDrones);
            Assert.Equal(CameraDroneSwarm.DefaultDroneCount, state.CameraDrones!.Count);
            Assert.NotNull(state.SionCity);

            // Pick a prominent intact Sion building near the arena center so we can park an occluded hot combatant on one side
            // and a remote observer on the opposite side with LOS fully blocked by masonry.
            var buildings = state.SionCity!.Catalog.Buildings;
            CgaBuildingMeta chosen = default;
            bool foundBldg = false;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                float distFromCenter = MathF.Sqrt(cx * cx + cz * cz);
                float h = b.RoofY - b.GroundY;
                if (distFromCenter < 360f && h >= 10f && h <= 24f && b.BoundsMax.X - b.BoundsMin.X >= 14f && b.BoundsMax.Z - b.BoundsMin.Z >= 14f)
                {
                    chosen = b;
                    foundBldg = true;
                    break;
                }
            }
            Assert.True(foundBldg, "Expected a suitable central Sion building for occlusion test.");

            // Park contender 0 right beside the -X wall of the building, contender 1 on the opposite +X side (occluded!)
            float bCenterZ = 0.5f * (chosen.BoundsMin.Z + chosen.BoundsMax.Z);
            float hotX = chosen.BoundsMin.X - 4.0f;
            float hotZ = bCenterZ;
            float obsX = chosen.BoundsMax.X + 18.0f;
            float obsZ = bCenterZ;

            var hot = state.Contenders[0];
            var obs = state.Contenders[1];
            session.SetContenderPose(hot.Id, hotX, hotZ);
            session.SetContenderPose(obs.Id, obsX, obsZ);

            // Park other contenders far away and cold so contender 0 is unmistakably the peak hotspot
            for (int i = 2; i < state.Contenders.Count; i++)
            {
                float ang = (i - 2) * (MathF.Tau / 10f);
                session.SetContenderPose(i, MathF.Cos(ang) * 780f, MathF.Sin(ang) * 780f);
            }

            hot.Kills = 3;
            hot.DamageDealt = 420f;
            hot.BroadcastAttention = 35f;

            // Keep contender 0 parked & emitting gunfire pings while stepping 360 ticks (6 s) so 60-drone Sion swarm converges
            var holdInput = new PlayerInput(0f, 0f, hotX + 20f, hotZ, Fire: false, InteractPickup: false, Brake: true);
            for (int t = 0; t < 360; t++)
            {
                session.SetHumanInput(0, holdInput);
                if (t % 30 == 0)
                {
                    state.RecordGunfire(hot.X, hot.Z);
                }
                session.Step();
                // Keep observer pinned on opposite side of the building
                session.SetContenderPose(obs.Id, obsX, obsZ);
            }

            // Confirm LOS between obs and hot is actually blocked and observer's radar contact stays occluded!
            bool directLos = session.HasLineOfSight(
                obs.X, MatchRules.GetObserverEyeY(obs.Y, obs.Grid.Spec), obs.Z,
                hot.X, MatchRules.GetObserverEyeY(hot.Y, hot.Grid.Spec), hot.Z);
            Assert.False(directLos, "Expected Sion masonry building to occlude LOS between observer and hot contender.");

            var obsDetect = state.GetOrCreateObserverState(obs.Id);
            Assert.True(obsDetect.TryGetContenderContact(hot.Id, out var mem));
            Assert.False(mem.VisibleToPlayer, "Server camera drone swarming must NEVER leak occluded contender onto radar!");

            // Verify drones swarmed overhead around the occluded hot contender, clearing terrain & roof cleanly
            var drones = state.CameraDrones;
            int nearbyCount = 0;
            int shootableInside45Deg = 0;
            for (int i = 0; i < drones.Count; i++)
            {
                if ((CameraDroneLifecycle)drones.Lifecycle[i] == CameraDroneLifecycle.DestroyedPause) continue;
                float surfY = CameraDroneSwarm.SampleClearanceSurfaceY(state, drones.PosX[i], drones.PosZ[i]);
                float agl = drones.PosY[i] - surfY;
                Assert.True(agl >= CameraDroneSwarm.MinOrbitAgl - 0.25f,
                    $"Drone {i} dipped below minimum clearance AGL ({agl:F2}m < {CameraDroneSwarm.MinOrbitAgl}m).");

                float dx = drones.PosX[i] - hot.X;
                float dz = drones.PosZ[i] - hot.Z;
                float horizDist = MathF.Sqrt(dx * dx + dz * dz);
                if (horizDist <= 75f)
                {
                    nearbyCount++;
                    float elevRad = MathF.Atan2(drones.PosY[i] - (hot.Y + 2f), MathF.Max(1f, horizDist));
                    float elevDeg = elevRad * (180f / MathF.PI);
                    if (elevDeg <= 45f)
                    {
                        shootableInside45Deg++;
                    }
                }
            }

            _output.WriteLine($"Occluded Sion hot contender: nearbyDrones={nearbyCount}, shootableInside45Deg={shootableInside45Deg}");
            Assert.True(nearbyCount >= 8, $"Expected >= 8 drones swarming occluded hot contender within 75m, got {nearbyCount}.");
            Assert.True(shootableInside45Deg >= 3, $"Expected >= 3 nearby drones shootable within MaxPitchDeg=45deg at 60-drone density, got {shootableInside45Deg}.");
        }

        [Fact]
        public void PreFightProximity_Within140m_ElevatesDroneInterestAndCluster()
        {
            using var session = new ArenaSession(
                seed: 77,
                mapKind: ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                enableCameraDrones: true);

            var state = session.State;
            var drones = state.CameraDrones!;
            // Put two hostiles 90 m apart near (0, 0) with 0 kills/damage/gunfire; isolate all other contenders far away
            session.SetContenderPose(0, -45f, 0f);
            session.SetContenderPose(1, 45f, 0f);
            for (int i = 2; i < state.Contenders.Count; i++)
            {
                float ang = (i - 2) * (MathF.Tau / 10f);
                session.SetContenderPose(i, MathF.Cos(ang) * 480f, MathF.Sin(ang) * 480f);
            }

            for (int t = 0; t < 180; t++)
            {
                session.SetContenderPose(0, -45f, 0f);
                session.SetContenderPose(1, 45f, 0f);
                session.Step();
            }

            int promisingOnPair = 0;
            for (int i = 0; i < drones.Count; i++)
            {
                if ((CameraDroneLifecycle)drones.Lifecycle[i] == CameraDroneLifecycle.Tracking &&
                    (CameraDroneTargetKind)drones.TargetKind[i] == CameraDroneTargetKind.Contender &&
                    (drones.TargetIndex[i] == 0 || drones.TargetIndex[i] == 1) &&
                    (CameraDroneIntensity)drones.Intensity[i] >= CameraDroneIntensity.Promising)
                {
                    promisingOnPair++;
                }
            }

            _output.WriteLine($"Pre-fight proximity (<140m) promising drones assigned to pair: {promisingOnPair}");
            Assert.True(promisingOnPair >= 4, $"Expected >= 4 Promising drones tracking pre-fight pair < 140m apart, got {promisingOnPair}.");
        }

        [Fact]
        public void ShootDown_HitscanProjectileAndBlast_SyncsExactDroneIdReentryAndGlobalBroadcast()
        {
            // Part A: Loopback MP Hitscan shoot-down + exact DroneId parity + global DroneDestroyedEvent + Reentry + Broadcast
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                port: 0,
                seed: 91,
                mapKind: ArenaMapKind.Desert,
                autoRestartSec: 0);

            using var clientA = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "ShooterA");
            using var clientB = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "ObserverB");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var joinDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            for (int t = 0; DateTimeOffset.UtcNow < joinDeadline && (!clientA.IsJoined || !clientB.IsJoined); t++)
            {
                host.StepOnce(nowMs + t * 16);
                clientA.BeginRenderFrame(1.0 / 60.0, 1.0f);
                clientB.BeginRenderFrame(1.0 / 60.0, 1.0f);
                System.Threading.Thread.Sleep(2);
            }
            Assert.True(clientA.IsJoined && clientB.IsJoined, "Both remote clients must join loopback host.");
            int expectedDesertCount = CameraDroneSwarm.DefaultCountForMap(ArenaMapKind.Desert);
            Assert.Equal(expectedDesertCount, clientA.CameraDroneCapacity);
            Assert.Equal(expectedDesertCount, clientB.CameraDroneCapacity);

            int slotA = clientA.LocalContenderId;
            int slotB = clientB.LocalContenderId;
            var serverState = host.Session.State;
            var shooter = serverState.Contenders[slotA];
            var observer = serverState.Contenders[slotB];

            // Wait for Wave 0 orbital drop pods to touch down naturally so physics bodies and walkers are cleanly spawned
            long simNowMs = nowMs;
            var idleInput = new PlayerInput(0f, 0f, 0f, 0f, Fire: false, InteractPickup: false, Brake: true);
            for (int waitTick = 0; waitTick < 1200 && (!shooter.IsGroundedActive || !observer.IsGroundedActive); waitTick++)
            {
                simNowMs += 16;
                if (waitTick % 12 == 0)
                {
                    clientA.SubmitLocalInput(idleInput, isPhysicsTick: true);
                    clientB.SubmitLocalInput(idleInput, isPhysicsTick: true);
                }
                host.StepOnce(simNowMs);
                if (waitTick % 4 == 0)
                {
                    clientA.PumpNetwork(simNowMs);
                    clientB.PumpNetwork(simNowMs);
                    clientA.BeginRenderFrame(1.0 / 60.0, 1.0f);
                    clientB.BeginRenderFrame(1.0 / 60.0, 1.0f);
                }
            }
            Assert.True(clientA.IsJoined && clientB.IsJoined, "Clients must remain connected through Wave 0 descent.");
            Assert.True(shooter.IsGroundedActive && observer.IsGroundedActive, "Expected Wave 0 pods to touch down.");
            host.Session.SetContenderPose(slotA, 0f, 0f, yaw: 0f);
            host.Session.SetContenderPose(slotB, 460f, 0f, yaw: MathF.PI);

            // Mount a crisp zero-spread hitscan beam (GildedLance) on ShooterA so single beam cleanly kills 18 HP drone
            var lanceGrid = new ChassisGrid(Catalog.Paladin);
            Assert.True(lanceGrid.TryMount(Catalog.GildedLance, "hp.weapon.arm_l"));
            Assert.True(lanceGrid.TryMount(Catalog.NobleCore, "hp.engine.chest"));
            Assert.True(lanceGrid.TryMount(Catalog.GoldRadiator, "hp.radiator.back_l"));
            WeaponGroupRules.GenerateWeaponGroups(lanceGrid);
            shooter.Grid = lanceGrid;
            shooter.LoadoutVersion++;

            // Place exact drone #17 straight ahead of ShooterA at ~32 m range, +16 m above shooter (26.5 deg pitch < 45 deg)
            ushort targetDroneId = 17;
            Vector3 dronePos = new(shooter.X, shooter.Y + 16f, shooter.Z + 32f);
            serverState.CameraDrones!.SetDronePoseForTest(targetDroneId, dronePos, Vector3.Zero);

            // Pump enough ticks for NearLive (5 Hz = every 12 ticks) to sync drone #17 to ClientA
            var eventsA = new List<ISimEvent>();
            var eventsB = new List<ISimEvent>();
            for (int t = 0; t < 24; t++)
            {
                serverState.CameraDrones.SetDronePoseForTest(targetDroneId, dronePos, Vector3.Zero);
                simNowMs += 16;
                host.StepOnce(simNowMs);
                clientA.PumpNetwork(simNowMs);
                clientB.PumpNetwork(simNowMs);
                clientA.BeginRenderFrame(1.0 / 60.0, 1.0f);
                clientB.BeginRenderFrame(1.0 / 60.0, 1.0f);
                clientA.DrainSimEvents(eventsA);
                clientB.DrainSimEvents(eventsB);
            }
            eventsA.Clear();
            eventsB.Clear();

            // Client A aims CastWorldRayClosest at drone #17 and confirms exact DroneId parity!
            Vector3 rayOrigin = new(shooter.X, shooter.Y + 2f, shooter.Z);
            Vector3 toDrone = dronePos - rayOrigin;
            var clientHit = clientA.CastWorldRayClosest(rayOrigin, toDrone * 1.5f);
            Assert.True(clientHit.Hit, "ClientA CastWorldRayClosest must hit replicated camera drone.");
            Assert.True(TargetStableIds.TryDecodeCameraDroneId(clientHit.StableId, out ushort decodedId));
            Assert.Equal(targetDroneId, decodedId);

            // Also verify TargetSelector [T] lock-on ignores camera drones (free-aim only!)
            Assert.False(TargetStableIds.TryDecode(clientHit.StableId, out _, out _));

            // Fire Client A's hitscan beam at the converged hit point
            float prevAttn = shooter.BroadcastAttention;
            long prevBroadcastVer = serverState.Broadcast.Version;
            var fireInput = new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: clientHit.Point.X,
                AimWorldZ: clientHit.Point.Z,
                Fire: true,
                InteractPickup: false,
                Brake: true,
                AimWorldY: clientHit.Point.Y);

            DroneDestroyedEvent? evA = null;
            DroneDestroyedEvent? evB = null;
            for (int t = 0; t < 30 && (evA is null || evB is null); t++)
            {
                if (t < 3)
                {
                    serverState.CameraDrones.SetDronePoseForTest(targetDroneId, dronePos, Vector3.Zero);
                }
                clientA.SubmitLocalInput(fireInput with { Fire = t < 3 }, isPhysicsTick: true);
                System.Threading.Thread.Sleep(2);
                simNowMs += 16;
                host.StepOnce(simNowMs);
                System.Threading.Thread.Sleep(2);
                clientA.PumpNetwork(simNowMs);
                clientB.PumpNetwork(simNowMs);
                clientA.BeginRenderFrame(1.0 / 60.0, 1.0f);
                clientB.BeginRenderFrame(1.0 / 60.0, 1.0f);
                clientA.DrainSimEvents(eventsA);
                clientB.DrainSimEvents(eventsB);
                evA ??= eventsA.OfType<DroneDestroyedEvent>().FirstOrDefault(e => e.DroneId == targetDroneId);
                evB ??= eventsB.OfType<DroneDestroyedEvent>().FirstOrDefault(e => e.DroneId == targetDroneId);
            }

            Assert.NotNull(evA);
            Assert.NotNull(evB);
            Assert.Equal(targetDroneId, evA!.DroneId);
            Assert.Equal(targetDroneId, evB!.DroneId);
            Assert.Equal(slotA, evA.KillerContenderId);
            Assert.Equal(slotA, evB.KillerContenderId);
            Assert.Equal((byte)CameraDroneKillKind.Direct, evA.KillKind);
            Assert.True(shooter.BroadcastAttention >= prevAttn + 30f, $"Expected BroadcastAttention +35 jump, got {shooter.BroadcastAttention:F1}.");
            Assert.True(serverState.Broadcast.Version > prevBroadcastVer);
            Assert.Contains(serverState.Broadcast.Lines, l => l.Kind == BroadcastKind.CameraDroneSwat);

            // Step past DestroyedPause (0.45 s = 27 ticks) and verify exact DroneId plunges in Reentry from > 350 m toward ShooterA!
            for (int t = 0; t < 35; t++)
            {
                simNowMs += 16;
                host.StepOnce(simNowMs);
            }
            Assert.Equal((byte)CameraDroneLifecycle.Reentry, serverState.CameraDrones.Lifecycle[targetDroneId]);
            Assert.True(serverState.CameraDrones.PosY[targetDroneId] > 280f,
                $"Expected Reentry drone high in sky plunging down, got Y={serverState.CameraDrones.PosY[targetDroneId]:F1}m.");
            Assert.True(serverState.CameraDrones.VelY[targetDroneId] < -40f,
                $"Expected rapid downward reentry dive velocity, got VelY={serverState.CameraDrones.VelY[targetDroneId]:F1}m/s.");

            // Part B: Dynamic ballistic projectile shoot-down
            using var projSession = new ArenaSession(seed: 105, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableCameraDrones: true);
            var pState = projSession.State;
            var pShooter = pState.Contenders[0];
            projSession.SetContenderPose(0, 0f, 0f, yaw: 0f);
            ushort projDroneId = 15;
            Vector3 pDronePos = new(0f, pShooter.Y + 14f, 28f);
            pState.CameraDrones!.SetDronePoseForTest(projDroneId, pDronePos, Vector3.Zero);

            var rocketWeapon = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.SabotSlugCannon);
            var rocketMod = new MountedModule(rocketWeapon.Module, "hp.weapon.main", rocketWeapon.Module.OptimalTemp);
            var rocketRoot = OrdnanceCatalogMapper.ResolveRoot(rocketWeapon.Module);
            Vector3 muzzle = new(0f, pShooter.Y + 2f, 2f);
            Vector3 shotDir = Vector3.Normalize(pDronePos - muzzle);
            projSession.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: rocketMod,
                ShooterStableId: TargetStableIds.ForContender(0),
                ShooterContender: pShooter,
                ShooterLabel: pShooter.Name,
                IsSpectatorShooter: false,
                ShooterEntityId: 0,
                ShooterPos: new Vector3(pShooter.X, pShooter.Y, pShooter.Z),
                MuzzlePos: muzzle,
                AimDir: shotDir,
                AimDist: Vector3.Distance(muzzle, pDronePos),
                SpreadRad: 0f,
                TargetEntityStableId: 0UL,
                RootDef: rocketRoot,
                WeaponKey: null));

            var projEvents = new List<ISimEvent>();
            DroneDestroyedEvent? projKill = null;
            for (int t = 0; t < 20 && projKill is null; t++)
            {
                if (pState.CameraDrones.Lifecycle[projDroneId] != (byte)CameraDroneLifecycle.DestroyedPause)
                {
                    pState.CameraDrones.SetDronePoseForTest(projDroneId, pDronePos, Vector3.Zero);
                }
                projSession.Step();
                projEvents.Clear();
                projSession.DrainStepEvents(projEvents);
                projKill = projEvents.OfType<DroneDestroyedEvent>().FirstOrDefault(e => e.DroneId == projDroneId);
            }
            Assert.NotNull(projKill);
            Assert.Equal((byte)CameraDroneKillKind.Direct, projKill!.KillKind);

            // Part C: Airburst / explosion splash shoot-down
            ushort blastDroneId = 18;
            Vector3 bDronePos = new(10f, pShooter.Y + 18f, 35f);
            pState.CameraDrones.SetDronePoseForTest(blastDroneId, bDronePos, Vector3.Zero);
            projSession.DrainStepEvents(projEvents);
            projEvents.Clear();

            ((IOrdnanceTargetSink)projSession).ApplySplashDamage(
                center: bDronePos + new Vector3(3.2f, 0f, 0f),
                radius: 4.5f,
                splashDamage: 32f,
                heatTransfer: 0f,
                WeaponVisualClass.Explosive,
                "flak",
                pShooter,
                pShooter.Name,
                isSpectatorShooter: false,
                shooterEntityId: 0,
                ignoreStableId: 0UL);
            projSession.DrainStepEvents(projEvents);

            var blastKill = projEvents.OfType<DroneDestroyedEvent>().FirstOrDefault(e => e.DroneId == blastDroneId);
            Assert.NotNull(blastKill);
            Assert.Equal((byte)CameraDroneKillKind.Blast, blastKill!.KillKind);
        }

        [Fact]
        public void UnifiedClearanceAggro_SingleSpectatorRingMeter_EscalatesAndDecaysWithoutLeakingHiddenCoords()
        {
            var ring = new SpectatorRing(seed: 314);
            // Contender 0 sits deep inside safe ring at (25, 0, -40) — completely occluded from spectators (hasLos = false)
            var hiddenContact = new RingContact(0, 25f, -40f, Alive: true, Y: 2f);
            var contacts = new[] { hiddenContact };

            // Swat #1 (+8) -> below threshold (20) -> 0 cleared
            ring.OnCameraDroneDestroyed(0, droneX: 40f, droneY: 22f, droneZ: -20f, out float aggro1, out bool crossed1);
            Assert.Equal(8.0f, aggro1, precision: 3);
            Assert.False(crossed1);
            ring.UpdateClearance(contacts, dt: 1f / 60f, static (_, _) => false);
            Assert.Equal(0, ring.CountClearedFor(0));

            // Swat #2 (+8 -> 16) -> still below threshold (20) -> 0 cleared
            ring.OnCameraDroneDestroyed(0, droneX: 42f, droneY: 24f, droneZ: -18f, out float aggro2, out bool crossed2);
            Assert.Equal(16.0f, aggro2, precision: 3);
            Assert.False(crossed2);
            ring.UpdateClearance(contacts, dt: 1f / 60f, static (_, _) => false);
            Assert.Equal(0, ring.CountClearedFor(0));

            // Rest inside safe ring for 6 seconds: hold (2s) + 4s decay (4 * 0.65 = 2.6) -> aggro drops below 14
            for (int t = 0; t < 360; t++)
            {
                ring.UpdateClearance(contacts, dt: 1f / 60f, static (_, _) => false);
            }
            float afterDecay = ring.GetContenderClearanceAggro(0);
            Assert.True(afterDecay < 14.0f && afterDecay > 10.0f, $"Expected smooth safe-ring decay, got {afterDecay:F2}.");
            Assert.Equal(0, ring.CountClearedFor(0));

            // Two more swats push over threshold (afterDecay + 16 >= 26 >= 20)
            const float skyDroneX = 110f;
            const float skyDroneY = 26f;
            const float skyDroneZ = 85f;
            ring.OnCameraDroneDestroyed(0, skyDroneX, skyDroneY, skyDroneZ, out _, out bool crossed3);
            Assert.True(crossed3, "Crossing 20.0f ClearanceAggro must flag crossedThreshold.");

            // Pass 2 dispatches Cleared spectator using ONLY the public sky drone coordinate — NEVER hiddenContact (25, -40)!
            ring.UpdateClearance(contacts, dt: 1f / 60f, static (_, _) => false);
            int clearedNow = ring.CountClearedFor(0);
            Assert.True(clearedNow >= 1, $"Expected >= 1 Cleared spectator after crossing ClearanceAggroThreshold, got {clearedNow}.");

            var clearedSpec = ring.Spectators.First(s => s.Stance == SpectatorStance.Cleared && s.TargetContenderId == 0);
            Assert.False(clearedSpec.HasTargetLos);
            Assert.Equal(skyDroneX, clearedSpec.LastKnownTargetX, precision: 3);
            Assert.Equal(skyDroneY, clearedSpec.LastKnownTargetY, precision: 3);
            Assert.Equal(skyDroneZ, clearedSpec.LastKnownTargetZ, precision: 3);

            // Now rest inside safe ring until ClearanceAggro decays below 20.0f -> Cleared spectator returns to Neutral
            for (int t = 0; t < 1800 && ring.GetContenderClearanceAggro(0) >= SpectatorRing.ClearanceAggroThreshold; t++)
            {
                ring.UpdateClearance(contacts, dt: 1f / 60f, static (_, _) => false);
            }
            ring.UpdateClearance(contacts, dt: 1f / 60f, static (_, _) => false);
            Assert.True(ring.GetContenderClearanceAggro(0) < SpectatorRing.ClearanceAggroThreshold);
            Assert.Equal(0, ring.CountClearedFor(0));

            // Hybrid escalation proof: 2 drone swats (16f) + brief boundary exit builds the EXACT SAME meter past 20f!
            var ringHybrid = new SpectatorRing(seed: 315);
            ringHybrid.OnCameraDroneDestroyed(0, 0f, 20f, 0f, out _, out _);
            ringHybrid.OnCameraDroneDestroyed(0, 0f, 20f, 0f, out float preExitAggro, out _);
            Assert.Equal(16.0f, preExitAggro, precision: 3);

            // Step 15 m outside safe circle for 2.0 s -> +(1.6 + 15*0.08)*2.0 = +5.6 -> 21.6 >= 20.0f!
            var outsideContact = new[] { new RingContact(0, ringHybrid.SafeCenterX + ringHybrid.SafeRadius + 15f, ringHybrid.SafeCenterZ, Alive: true, Y: 2f) };
            for (int t = 0; t < 120; t++)
            {
                ringHybrid.UpdateClearance(outsideContact, dt: 1f / 60f, static (_, _) => true);
            }
            Assert.True(ringHybrid.GetContenderClearanceAggro(0) >= SpectatorRing.ClearanceAggroThreshold,
                $"Expected hybrid drone+boundary aggro >= 20, got {ringHybrid.GetContenderClearanceAggro(0):F2}.");

            // Stepping back inside safe circle immediately still retains Cleared status while aggro >= 20!
            ringHybrid.UpdateClearance(new[] { new RingContact(0, ringHybrid.SafeCenterX, ringHybrid.SafeCenterZ, Alive: true, Y: 2f) }, dt: 1f / 60f, static (_, _) => true);
            Assert.True(ringHybrid.CountClearedFor(0) >= 1,
                "Unified ClearanceAggro >= 20 built via drone+boundary hybrid must keep spectator Cleared until aggro decays.");
        }

        [Fact]
        public void WireProtocolV6_ZeroCorePvsBloat_14ByteRecordDeadReckoningAndBandwidthBudget()
        {
            // 1. ProtocolVersion = 13 / "rtd-14a" across Net & Directory
            Assert.Equal((ushort)13, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-14a", JoinReqMsg.CurrentClientVersion);
            Assert.Equal(13, new DirectoryHeartbeatRequest().ProtocolVersion);
            Assert.Equal(13, new DirectoryHeartbeatSnapshot("Test", "127.0.0.1", 7777, "desert", 42, 0, 13, "Active", 0).ProtocolVersion);

            // 2. CorePvs 0-byte invariance (enableCameraDrones true vs false produces byte-identical CorePvs payload)
            var stateWith = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true, cameraDroneCount: 240);
            var stateWithout = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            byte[] coreWith = SnapshotCodec.EncodeCorePvs(
                1, 5, 10, 1.0f, 1, 100, 560f, MatchPhase.Active, null, 0, 0xFFF,
                stateWith.Contenders[0], Vector3.Zero, new List<NetContenderState>(), new List<NetWalkerEntry>(), new List<NetSpectatorState>());
            byte[] coreWithout = SnapshotCodec.EncodeCorePvs(
                1, 5, 10, 1.0f, 1, 100, 560f, MatchPhase.Active, null, 0, 0xFFF,
                stateWithout.Contenders[0], Vector3.Zero, new List<NetContenderState>(), new List<NetWalkerEntry>(), new List<NetSpectatorState>());
            Assert.Equal(coreWithout.Length, coreWith.Length);
            Assert.Equal(coreWithout, coreWith);

            // 3. Exact 14B header + 14B record wire sizes, MTU <= 728B, and 4.77 KB/s/peer bandwidth proof
            var swarm = stateWith.CameraDrones!;
            int farCount240 = swarm.Count - ServerMatchHost.DroneNearLiveCount;
            int chunkCount240 = ServerMatchHost.ComputeDroneFarChunkCount(farCount240);
            int chunkSize240 = ServerMatchHost.ComputeDroneFarChunkSize(farCount240, chunkCount240);
            Assert.Equal(4, chunkCount240);
            Assert.Equal(51, chunkSize240);
            ushort[] nearIds = Enumerable.Range(0, ServerMatchHost.DroneNearLiveCount).Select(i => (ushort)i).ToArray();
            ushort[] farIds = Enumerable.Range(ServerMatchHost.DroneNearLiveCount, chunkSize240).Select(i => (ushort)i).ToArray();

            byte[] nearPkt = SnapshotCodec.EncodeDroneSwarmState(1, 10, pageFlags: 0, localClearanceAggroByte: 170, swarm, nearIds);
            byte[] farPkt = SnapshotCodec.EncodeDroneSwarmState(1, 11, pageFlags: 1, localClearanceAggroByte: 170, swarm, farIds);

            Assert.Equal(518, nearPkt.Length);
            Assert.Equal(728, farPkt.Length);
            Assert.True(farPkt.Length <= SnapshotCodec.MaxLatestPayloadBytes);
            double kbPerSec = (nearPkt.Length * 5.0 + farPkt.Length * 3.0) / 1000.0;
            _output.WriteLine($"DroneSwarmState wire proof: NearLive={nearPkt.Length}B @ 5Hz, FarChunk={farPkt.Length}B @ 3Hz => {kbPerSec:F2} KB/s/peer");
            Assert.True(kbPerSec <= 4.80, $"Expected <= 4.80 KB/s/peer, got {kbPerSec:F2} KB/s.");

            // Round-trip precision check
            Assert.True(SnapshotCodec.TryDecodeDroneSwarmState(nearPkt, out var decodedNear));
            Assert.Equal((uint)1, decodedNear.MatchGeneration);
            Assert.Equal((uint)10, decodedNear.SnapshotSeq);
            Assert.Equal((byte)0, decodedNear.PageFlags);
            Assert.Equal((byte)170, decodedNear.LocalClearanceAggroByte);
            Assert.Equal((ushort)240, decodedNear.TotalActiveCount);
            Assert.Equal(36, decodedNear.Drones.Count);
            for (int i = 0; i < decodedNear.Drones.Count; i++)
            {
                var r = decodedNear.Drones[i];
                Assert.InRange(MathF.Abs(r.Pos.X - swarm.PosX[r.DroneId]), 0f, 0.065f);
                Assert.InRange(MathF.Abs(r.Pos.Y - swarm.PosY[r.DroneId]), 0f, 0.02f);
                Assert.InRange(MathF.Abs(r.Pos.Z - swarm.PosZ[r.DroneId]), 0f, 0.065f);
                Assert.InRange(MathF.Abs(r.Vel.X - swarm.VelX[r.DroneId]), 0f, 0.55f);
                Assert.InRange(MathF.Abs(r.Vel.Y - swarm.VelY[r.DroneId]), 0f, 0.55f);
                Assert.InRange(MathF.Abs(r.Vel.Z - swarm.VelZ[r.DroneId]), 0f, 0.55f);
            }

            // 4. Dead-reckoning accuracy <= 12 cm over 200 ms on settled orbiting drones (explicit 240-drone stress density)
            using var drSession = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableCameraDrones: true, cameraDroneCount: 240);
            for (int t = 0; t < 180; t++) drSession.Step(); // settle into smooth orbits

            var drSwarm = drSession.State.CameraDrones!;
            ushort[] allIds = Enumerable.Range(0, 36).Select(i => (ushort)i).ToArray();
            byte[] snap0 = SnapshotCodec.EncodeDroneSwarmState(1, 1, 0, 0, drSwarm, allIds);
            Assert.True(SnapshotCodec.TryDecodeDroneSwarmState(snap0, out var dec0));

            // Advance 12 ticks = 200 ms and compare dead-reckoned decoded Pos + Vel * 0.2s against live server position
            for (int t = 0; t < 12; t++) drSession.Step();
            var errs = new List<float>(36);
            for (int i = 0; i < dec0.Drones.Count; i++)
            {
                var r = dec0.Drones[i];
                if ((CameraDroneLifecycle)drSwarm.Lifecycle[r.DroneId] == CameraDroneLifecycle.Tracking ||
                    (CameraDroneLifecycle)drSwarm.Lifecycle[r.DroneId] == CameraDroneLifecycle.Patrol)
                {
                    Vector3 predicted = r.Pos + r.Vel * (12f * ArenaSession.FixedDt);
                    Vector3 actual = new(drSwarm.PosX[r.DroneId], drSwarm.PosY[r.DroneId], drSwarm.PosZ[r.DroneId]);
                    errs.Add(Vector3.Distance(predicted, actual));
                }
            }
            errs.Sort();
            float medianErr = errs[errs.Count / 2];
            _output.WriteLine($"200 ms Pos+Vel dead-reckoning drift: median={medianErr * 100f:F2} cm, p90={errs[(int)(errs.Count * 0.9f)] * 100f:F2} cm");
            Assert.True(medianErr <= 0.12f, $"Expected median 200 ms dead-reckoning error <= 12 cm, got {medianErr * 100f:F2} cm.");

            // 5. InitialDroneSwarmBlob join parity + LocalClearanceAggroByte HUD ratio sync
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 55, mapKind: ArenaMapKind.Desert, autoRestartSec: 0);
            using var remote = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "JoinParity");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var joinDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            for (int t = 0; DateTimeOffset.UtcNow < joinDeadline && !remote.IsJoined; t++)
            {
                host.StepOnce(nowMs + t * 16);
                remote.BeginRenderFrame(1.0 / 60.0, 1.0f);
                System.Threading.Thread.Sleep(2);
            }
            Assert.True(remote.IsJoined);
            int expectedDesertCount = CameraDroneSwarm.DefaultCountForMap(ArenaMapKind.Desert);
            Assert.Equal(expectedDesertCount, remote.CameraDroneCapacity);
            var sampleBuf = new CameraDroneRenderSample[expectedDesertCount];
            int sampled = remote.SampleInterpolatedCameraDrones(1f, sampleBuf);
            Assert.Equal(expectedDesertCount, sampled);

            // Wait for Wave 0 pod touchdown so local contender is grounded & tracked by SpectatorRing, then verify LocalClearanceAggroByte replicates ratio to remote!
            var localOnHost = host.Session.State.Contenders[remote.LocalContenderId];
            var idleInput2 = new PlayerInput(0f, 0f, 0f, 0f, Fire: false, InteractPickup: false, Brake: true);
            long simMs = nowMs + 1000;
            for (int t = 0; t < 1200 && !localOnHost.IsGroundedActive; t++)
            {
                simMs += 16;
                if (t % 12 == 0)
                {
                    remote.SubmitLocalInput(idleInput2, isPhysicsTick: true);
                }
                host.StepOnce(simMs);
                if (t % 4 == 0)
                {
                    remote.PumpNetwork(simMs);
                    remote.BeginRenderFrame(1.0 / 60.0, 1.0f);
                }
            }
            Assert.True(remote.IsJoined, "Remote client must remain connected through Wave 0 descent.");
            Assert.True(localOnHost.IsGroundedActive, "Expected Wave 0 pod to touch down.");
            host.Session.State.Spectators.OnCameraDroneDestroyed(remote.LocalContenderId, 0f, 20f, 0f, out _, out _);
            host.Session.State.Spectators.OnCameraDroneDestroyed(remote.LocalContenderId, 0f, 20f, 0f, out _, out _);
            for (int t = 0; t < 24; t++)
            {
                simMs += 16;
                host.StepOnce(simMs);
                remote.PumpNetwork(simMs);
                remote.BeginRenderFrame(1.0 / 60.0, 1.0f);
            }
            float hostRatio = host.Session.State.Spectators.GetContenderClearanceRatio(remote.LocalContenderId);
            float remoteRatio = remote.ViewState.Spectators.GetContenderClearanceRatio(remote.LocalContenderId);
            Assert.True(remoteRatio > 0.40f, $"Expected replicated clearance ratio > 0.40, got {remoteRatio:F3} (host={hostRatio:F3}).");
            Assert.InRange(MathF.Abs(remoteRatio - hostRatio), 0f, 0.04f);
        }

        [Fact]
        public void SwarmPerformance_240And320Drones_UnderCpuBudget_ZeroBox3DBodies_AndParallelDeterminism()
        {
            // 1. Zero Box3D dynamic bodies added
            using (var withoutDrones = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false))
            using (var withDrones = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true))
            {
                Assert.Equal(withoutDrones.World.View.Count, withDrones.World.View.Count);
                Assert.Equal(withoutDrones.World.FreeBodySlots, withDrones.World.FreeBodySlots);
                Assert.Equal(CameraDroneSwarm.DefaultCountForMap(ArenaMapKind.Desert), withDrones.State.CameraDrones!.Count);
            }

            // 2. Strict determinism: enableParallelAi false vs true with enableCameraDrones = true
            using (var seq = new ArenaSession(seed: 88, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableParallelAi: false, enableCameraDrones: true))
            using (var par = new ArenaSession(seed: 88, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableParallelAi: true, enableCameraDrones: true))
            {
                for (int t = 0; t < 90; t++)
                {
                    seq.Step();
                    par.Step();
                }
                var ds = seq.State.CameraDrones!;
                var dp = par.State.CameraDrones!;
                Assert.Equal(ds.Count, dp.Count);
                for (int i = 0; i < ds.Count; i++)
                {
                    Assert.Equal(BitConverter.SingleToInt32Bits(ds.PosX[i]), BitConverter.SingleToInt32Bits(dp.PosX[i]));
                    Assert.Equal(BitConverter.SingleToInt32Bits(ds.PosY[i]), BitConverter.SingleToInt32Bits(dp.PosY[i]));
                    Assert.Equal(BitConverter.SingleToInt32Bits(ds.PosZ[i]), BitConverter.SingleToInt32Bits(dp.PosZ[i]));
                    Assert.Equal(BitConverter.SingleToInt32Bits(ds.VelX[i]), BitConverter.SingleToInt32Bits(dp.VelX[i]));
                    Assert.Equal(BitConverter.SingleToInt32Bits(ds.VelY[i]), BitConverter.SingleToInt32Bits(dp.VelY[i]));
                    Assert.Equal(BitConverter.SingleToInt32Bits(ds.VelZ[i]), BitConverter.SingleToInt32Bits(dp.VelZ[i]));
                    Assert.Equal(ds.Lifecycle[i], dp.Lifecycle[i]);
                    Assert.Equal(ds.Intensity[i], dp.Intensity[i]);
                }
            }

            // 3. Server CPU perf budget (< 0.35 ms/tick mean for 240 drones, also measured for 320 MaxCapacity)
            using (var perf240 = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true, cameraDroneCount: 240))
            {
                for (int w = 0; w < 30; w++) perf240.Step(); // JIT warmup
                ArenaSession.PerfEnabled = true;
                ArenaSession.PerfDronesMs = 0.0;
                const int ticks = 300;
                for (int t = 0; t < ticks; t++)
                {
                    perf240.Step();
                }
                double mean240Ms = ArenaSession.PerfDronesMs / ticks;
                ArenaSession.PerfEnabled = false;
                _output.WriteLine($"CameraDroneSwarm 240-drone mean CPU: {mean240Ms:F4} ms/tick (budget < 0.35 ms/tick)");
                Assert.True(mean240Ms < 0.35, $"Expected 240-drone step < 0.35 ms/tick, got {mean240Ms:F4} ms/tick.");
            }

            using (var perf320 = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true, cameraDroneCount: CameraDroneSwarm.MaxCapacity))
            {
                for (int w = 0; w < 30; w++) perf320.Step();
                ArenaSession.PerfEnabled = true;
                ArenaSession.PerfDronesMs = 0.0;
                const int ticks = 300;
                for (int t = 0; t < ticks; t++)
                {
                    perf320.Step();
                }
                double mean320Ms = ArenaSession.PerfDronesMs / ticks;
                ArenaSession.PerfEnabled = false;
                _output.WriteLine($"CameraDroneSwarm 320-drone mean CPU: {mean320Ms:F4} ms/tick (budget < 0.35 ms/tick)");
                Assert.True(mean320Ms < 0.35, $"Expected 320-drone step < 0.35 ms/tick, got {mean320Ms:F4} ms/tick.");
            }
        }

        [Fact]
        public void SoulProbe1_DroneDestroyedEvent_NeverLeaksOccludedShooterCoordinates()
        {
            // Structural wire-schema check: ReentryTargetX/Z must NOT exist on global DroneDestroyedEvent
            Assert.Null(typeof(DroneDestroyedEvent).GetProperty("ReentryTargetX"));
            Assert.Null(typeof(DroneDestroyedEvent).GetProperty("ReentryTargetZ"));

            using var host = new ServerMatchHost(IPAddress.Loopback, port: 0, seed: 42, mapKind: ArenaMapKind.Desert, autoRestartSec: 0);
            using var clientA = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "OccludedShooter");
            using var clientB = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "DistantPeer");

            long simMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var joinDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < joinDeadline && (!clientA.IsJoined || !clientB.IsJoined))
            {
                simMs += 16;
                host.StepOnce(simMs);
                clientA.PumpNetwork(simMs);
                clientB.PumpNetwork(simMs);
                clientA.BeginRenderFrame(1.0 / 60.0, 1.0f);
                clientB.BeginRenderFrame(1.0 / 60.0, 1.0f);
                System.Threading.Thread.Sleep(2);
            }
            Assert.True(clientA.IsJoined && clientB.IsJoined);

            int slotA = clientA.LocalContenderId;
            int slotB = clientB.LocalContenderId;
            var shooter = host.Session.State.Contenders[slotA];
            var distant = host.Session.State.Contenders[slotB];
            var idleInput = new PlayerInput(0f, 0f, 0f, 0f, Fire: false, InteractPickup: false, Brake: true);
            for (int t = 0; t < 1200 && (!shooter.IsGroundedActive || !distant.IsGroundedActive); t++)
            {
                simMs += 16;
                if (t % 12 == 0)
                {
                    clientA.SubmitLocalInput(idleInput, isPhysicsTick: true);
                    clientB.SubmitLocalInput(idleInput, isPhysicsTick: true);
                }
                host.StepOnce(simMs);
                if (t % 4 == 0)
                {
                    clientA.PumpNetwork(simMs);
                    clientB.PumpNetwork(simMs);
                    clientA.BeginRenderFrame(1.0 / 60.0, 1.0f);
                    clientB.BeginRenderFrame(1.0 / 60.0, 1.0f);
                }
            }
            Assert.True(shooter.IsGroundedActive && distant.IsGroundedActive);

            // Shooter sits at (-180, -140), drone hovers offset in sky at (-120, y+22, -95), DistantPeer far away at (+440, +380)
            host.Session.SetContenderPose(slotA, -180f, -140f, yaw: 0f);
            host.Session.SetContenderPose(slotB, 440f, 380f, yaw: MathF.PI);
            float shooterAtKillX = shooter.X;
            float shooterAtKillZ = shooter.Z;
            ushort droneId = 19;
            Vector3 skyDronePos = new(-120f, host.Session.State.Terrain.SampleHeight(-120f, -95f) + 22f, -95f);
            host.Session.State.CameraDrones!.SetDronePoseForTest(droneId, skyDronePos, Vector3.Zero);

            var evB = new List<ISimEvent>();
            clientB.DrainSimEvents(evB);
            evB.Clear();

            ((IOrdnanceTargetSink)host.Session).ApplyAirborneTargetImpact(
                TargetStableIds.ForCameraDrone(droneId),
                skyDronePos,
                Vector3.UnitY,
                damage: 50f,
                shooterContender: shooter,
                isSpectatorShooter: false,
                shooterEntityId: slotA);

            DroneDestroyedEvent? receivedB = null;
            for (int t = 0; t < 16 && receivedB is null; t++)
            {
                simMs += 16;
                host.StepOnce(simMs);
                clientB.PumpNetwork(simMs);
                clientB.BeginRenderFrame(1.0 / 60.0, 1.0f);
                clientB.DrainSimEvents(evB);
                receivedB = evB.OfType<DroneDestroyedEvent>().FirstOrDefault(e => e.DroneId == droneId);
            }

            Assert.NotNull(receivedB);
            Assert.Equal(skyDronePos.X, receivedB!.X, precision: 2);
            Assert.Equal(skyDronePos.Y, receivedB.Y, precision: 2);
            Assert.Equal(skyDronePos.Z, receivedB.Z, precision: 2);
            // Event coords are strictly the sky drone wreck coords, NOT shooter's (-180, -140)
            Assert.True(MathF.Abs(receivedB.X - shooterAtKillX) > 40f);
            Assert.True(MathF.Abs(receivedB.Z - shooterAtKillZ) > 30f);
            // Server internally still schedules reentry homing toward shooter's sector
            Assert.Equal(shooterAtKillX, host.Session.State.CameraDrones.AnchorX[droneId], precision: 2);
            Assert.Equal(shooterAtKillZ, host.Session.State.CameraDrones.AnchorZ[droneId], precision: 2);
        }

        [Fact]
        public void SoulProbe2_OutOfOrderAndDuplicateDroneSwarmState_NeverResurrectsDestroyedDrone()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, port: 0, seed: 61, mapKind: ArenaMapKind.Desert, autoRestartSec: 0);
            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "ReorderClient");

            long simMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var joinDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < joinDeadline && !client.IsJoined)
            {
                simMs += 16;
                host.StepOnce(simMs);
                client.PumpNetwork(simMs);
                client.BeginRenderFrame(1.0 / 60.0, 1.0f);
                System.Threading.Thread.Sleep(2);
            }
            Assert.True(client.IsJoined);

            int slot = client.LocalContenderId;
            var local = host.Session.State.Contenders[slot];
            ushort droneId = 12;
            Vector3 dronePos = new(local.X, 40f, local.Z + 25f);
            host.Session.State.CameraDrones!.SetDronePoseForTest(droneId, dronePos, Vector3.Zero, CameraDroneLifecycle.Tracking);

            // Let 1 NearLive DroneSwarmState arrive normally, then capture the NEXT pre-destroy NearLive packet and hold it back
            // to simulate an out-of-order delayed UDP datagram!
            byte[]? deliveredPreDestroy = null;
            byte[]? delayedOutOfOrder = null;
            int dronePktsSeen = 0;
            client.DebugInboundLatestDropFilter = payload =>
            {
                if (payload.Length > 0 && (LatestPacketKind)payload[0] == LatestPacketKind.DroneSwarmState &&
                    SnapshotCodec.TryDecodeDroneSwarmState(payload, out var dec) &&
                    dec.Drones.Any(d => d.DroneId == droneId && d.Lifecycle == CameraDroneLifecycle.Tracking))
                {
                    dronePktsSeen++;
                    if (dronePktsSeen == 1)
                    {
                        deliveredPreDestroy = payload;
                        return false; // allow first packet through
                    }
                    if (dronePktsSeen == 2)
                    {
                        delayedOutOfOrder = payload;
                        return true; // hold back out-of-order packet until AFTER DroneDestroyedEvent!
                    }
                }
                return false;
            };

            for (int t = 0; t < 36 && delayedOutOfOrder is null; t++)
            {
                host.Session.State.CameraDrones.SetDronePoseForTest(droneId, dronePos, Vector3.Zero, CameraDroneLifecycle.Tracking);
                simMs += 16;
                host.StepOnce(simMs);
                client.PumpNetwork(simMs);
                client.BeginRenderFrame(1.0 / 60.0, 1.0f);
            }
            Assert.NotNull(deliveredPreDestroy);
            Assert.NotNull(delayedOutOfOrder);

            // Now destroy droneId on server while pausing further DroneSwarmState delivery
            client.DebugInboundLatestDropFilter = payload =>
                payload.Length > 0 && (LatestPacketKind)payload[0] == LatestPacketKind.DroneSwarmState;

            var evs = new List<ISimEvent>();
            client.DrainSimEvents(evs);
            evs.Clear();

            ((IOrdnanceTargetSink)host.Session).ApplyAirborneTargetImpact(
                TargetStableIds.ForCameraDrone(droneId),
                dronePos,
                Vector3.UnitY,
                damage: 50f,
                shooterContender: local,
                isSpectatorShooter: false,
                shooterEntityId: slot);

            DroneDestroyedEvent? dde = null;
            for (int t = 0; t < 12 && dde is null; t++)
            {
                simMs += 16;
                host.StepOnce(simMs);
                client.PumpNetwork(simMs);
                client.BeginRenderFrame(1.0 / 60.0, 1.0f);
                client.DrainSimEvents(evs);
                dde = evs.OfType<DroneDestroyedEvent>().FirstOrDefault(e => e.DroneId == droneId);
            }
            Assert.NotNull(dde);
            Assert.True(dde!.ServerDroneSeq >= 2u, $"Expected ServerDroneSeq stamped on DroneDestroyedEvent, got {dde.ServerDroneSeq}.");

            var sampleBuf = new CameraDroneRenderSample[CameraDroneSwarm.MaxCapacity];
            bool IsDroneVisible()
            {
                int n = client.SampleInterpolatedCameraDrones(1f, sampleBuf);
                for (int i = 0; i < n; i++)
                {
                    if (sampleBuf[i].DroneId == droneId) return true;
                }
                return false;
            }

            Assert.False(IsDroneVisible(), "DroneDestroyedEvent must immediately suppress the victim drone.");

            // 1. Inject delayed out-of-order Tracking packet (seq == ServerDroneSeq > _lastDroneSwarmSeq!)
            client.DebugInjectInboundLatestPayload(delayedOutOfOrder!);
            Assert.False(IsDroneVisible(), "Out-of-order pre-destroy Tracking packet (seq <= ServerDroneSeq) MUST NOT ghost-resurrect destroyed drone!");

            // 2. Inject duplicate of the already-processed packet (seq == _lastDroneSwarmSeq)
            client.DebugInjectInboundLatestPayload(delayedOutOfOrder!);
            Assert.False(IsDroneVisible(), "Duplicate SnapshotSeq packet MUST NOT ghost-resurrect destroyed drone!");

            // 3. Inject older stale packet (seq < _lastDroneSwarmSeq)
            client.DebugInjectInboundLatestPayload(deliveredPreDestroy!);
            Assert.False(IsDroneVisible(), "Older stale SnapshotSeq packet MUST NOT ghost-resurrect destroyed drone!");

            // 4. Resume live DroneSwarmState and step past DestroyedPause -> fresh Reentry (seq > ServerDroneSeq) cleanly un-suppresses!
            client.DebugInboundLatestDropFilter = null;
            bool reenteredVisible = false;
            for (int t = 0; t < 50 && !reenteredVisible; t++)
            {
                simMs += 16;
                host.StepOnce(simMs);
                client.PumpNetwork(simMs);
                client.BeginRenderFrame(1.0 / 60.0, 1.0f);
                int n = client.SampleInterpolatedCameraDrones(1f, sampleBuf);
                for (int i = 0; i < n; i++)
                {
                    if (sampleBuf[i].DroneId == droneId && sampleBuf[i].Lifecycle == CameraDroneLifecycle.Reentry)
                    {
                        reenteredVisible = true;
                        break;
                    }
                }
            }
            Assert.True(reenteredVisible, "Post-destroy Reentry packet (seq > ServerDroneSeq) must un-suppress the replacement drone.");
        }

        [Fact]
        public void SoulProbe3_RapidDroneKills_Respect12SecondBroadcastCooldown()
        {
            using var session = new ArenaSession(seed: 73, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableCameraDrones: true);
            var shooter = session.State.Contenders[0];
            var sink = (IOrdnanceTargetSink)session;
            var drones = session.State.CameraDrones!;

            int CountSwatBroadcasts() => session.State.Broadcast.Lines.Count(l => l.Kind == BroadcastKind.CameraDroneSwat);
            Assert.Equal(0, CountSwatBroadcasts());

            // 5 rapid drone kills in < 0.5 s (5 ticks):
            // #1 emits initial callout (aggro=8), #2 throttled (aggro=16), #3 emits threshold crossing (aggro=24 >= 20),
            // #4 & #5 MUST be throttled by the 12 s cooldown!
            for (int k = 0; k < 5; k++)
            {
                ushort id = (ushort)(10 + k);
                Vector3 pos = new(drones.PosX[id], drones.PosY[id], drones.PosZ[id]);
                sink.ApplyAirborneTargetImpact(TargetStableIds.ForCameraDrone(id), pos, Vector3.UnitY, 50f, shooter, isSpectatorShooter: false, shooterEntityId: 0);
                session.Step();
            }

            Assert.Equal(5, shooter.DroneSwatsThisMatch);
            int afterBurst = CountSwatBroadcasts();
            Assert.True(afterBurst <= 2, $"Expected <= 2 CameraDroneSwat lines during 5-kill burst (<0.5s), got {afterBurst}.");
            Assert.Equal(2, afterBurst);

            // Advance 12.5 seconds (750 ticks) so 12 s cooldown genuinely expires, then kill a 6th drone -> emits line #3
            session.State.Time += 12.5f;
            ushort id6 = 16;
            Vector3 pos6 = new(drones.PosX[id6], drones.PosY[id6], drones.PosZ[id6]);
            sink.ApplyAirborneTargetImpact(TargetStableIds.ForCameraDrone(id6), pos6, Vector3.UnitY, 50f, shooter, isSpectatorShooter: false, shooterEntityId: 0);
            Assert.Equal(3, CountSwatBroadcasts());
        }

        [Fact]
        public void SoulProbe4_MaxCapacity320FarPagination_CoversAll320DronesInsideMtu()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true, cameraDroneCount: CameraDroneSwarm.MaxCapacity);
            var swarm = state.CameraDrones!;
            Assert.Equal(320, swarm.Count);

            int nearCount = ServerMatchHost.DroneNearLiveCount;
            int farCount = swarm.Count - nearCount; // 284
            int chunkCount = ServerMatchHost.ComputeDroneFarChunkCount(farCount);
            int chunkSize = ServerMatchHost.ComputeDroneFarChunkSize(farCount, chunkCount);
            Assert.Equal(5, chunkCount);
            Assert.Equal(57, chunkSize);

            var coveredIds = new HashSet<ushort>();
            ushort[] nearIds = Enumerable.Range(0, nearCount).Select(i => (ushort)i).ToArray();
            byte[] nearPkt = SnapshotCodec.EncodeDroneSwarmState(1, 1, pageFlags: 0, localClearanceAggroByte: 0, swarm, nearIds);
            Assert.True(nearPkt.Length <= SnapshotCodec.MaxLatestPayloadBytes);
            Assert.True(SnapshotCodec.TryDecodeDroneSwarmState(nearPkt, out var decNear));
            foreach (var r in decNear.Drones) coveredIds.Add(r.DroneId);

            ushort[] farIds = Enumerable.Range(nearCount, farCount).Select(i => (ushort)i).ToArray();
            for (int c = 0; c < chunkCount; c++)
            {
                int start = c * chunkSize;
                int len = Math.Min(chunkSize, farCount - start);
                byte[] farPkt = SnapshotCodec.EncodeDroneSwarmState(1, (uint)(2 + c), pageFlags: (byte)(1 + c), localClearanceAggroByte: 0, swarm, farIds.AsSpan(start, len));
                Assert.True(farPkt.Length <= 812 && farPkt.Length <= SnapshotCodec.MaxLatestPayloadBytes,
                    $"Far chunk {c} exceeded 812B/MTU cap ({farPkt.Length}B).");
                Assert.True(SnapshotCodec.TryDecodeDroneSwarmState(farPkt, out var decFar));
                Assert.Equal((byte)(1 + c), decFar.PageFlags);
                Assert.Equal((ushort)320, decFar.TotalActiveCount);
                foreach (var r in decFar.Drones) coveredIds.Add(r.DroneId);
            }

            Assert.Equal(320, coveredIds.Count);
            for (ushort id = 0; id < 320; id++)
            {
                Assert.Contains(id, coveredIds);
            }
        }

        [Fact]
        public void SoulProbe4D_DynamicProjectileDirectHit_DoesNotDoubleSplashSurvivingDrone_AndTagsAirburst()
        {
            using var session = new ArenaSession(seed: 109, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableCameraDrones: true);
            var shooter = session.State.Contenders[0];
            session.SetContenderPose(0, 0f, 0f, yaw: 0f);

            var drones = session.State.CameraDrones!;
            ushort directId = 10;
            ushort neighborId = 11;
            Vector3 directPos = new(0f, shooter.Y + 14f, 24f);
            Vector3 neighborPos = directPos + new Vector3(2.2f, 0f, 0f);
            drones.SetDronePoseForTest(directId, directPos, Vector3.Zero);
            drones.SetDronePoseForTest(neighborId, neighborPos, Vector3.Zero);

            // Dynamic ballistic shell: DirectDamage = 12, SplashDamage = 10, SplashRadius = 6, IsAirburst = false
            // Against 18 HP drone: direct hit MUST leave 6 HP (NOT 18 - 12 - 10 <= 0 double-splash!),
            // while neighbor 2.2 m away DOES take splash damage, and emitted HitImpactEvent tags IsAirburst = true!
            var shellDef = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                InitialSpeed = 240f,
                GravityScale = 0f,
                Range = 180f,
                MaxLifetime = 1.5f,
                DirectDamage = 12f,
                SplashDamage = 10f,
                SplashRadius = 6.0f,
                IsAirburst = false,
                VisualClass = WeaponVisualClass.Explosive,
                AudioClass = OrdnanceAudioClass.CannonHeavy,
                ColorRgba = 0xFF8833FFu,
                TracerTtl = 0.1f,
                Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate } }
            };
            var dummyMod = new MountedModule(Catalog.Recoilless, "hp.weapon.main", Catalog.Recoilless.OptimalTemp);
            Vector3 muzzle = new(0f, shooter.Y + 2f, 2f);
            Vector3 dir = Vector3.Normalize(directPos - muzzle);

            var evs = new List<ISimEvent>();
            session.DrainStepEvents(evs);
            evs.Clear();

            session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: dummyMod,
                ShooterStableId: TargetStableIds.ForContender(0),
                ShooterContender: shooter,
                ShooterLabel: shooter.Name,
                IsSpectatorShooter: false,
                ShooterEntityId: 0,
                ShooterPos: new Vector3(shooter.X, shooter.Y, shooter.Z),
                MuzzlePos: muzzle,
                AimDir: dir,
                AimDist: Vector3.Distance(muzzle, directPos),
                SpreadRad: 0f,
                TargetEntityStableId: 0UL,
                RootDef: shellDef,
                WeaponKey: null));

            HitImpactEvent? directImpactEv = null;
            for (int t = 0; t < 15 && directImpactEv is null; t++)
            {
                // Keep drones pinned in place without resetting Hp
                drones.PosX[directId] = directPos.X; drones.PosY[directId] = directPos.Y; drones.PosZ[directId] = directPos.Z;
                drones.PosX[neighborId] = neighborPos.X; drones.PosY[neighborId] = neighborPos.Y; drones.PosZ[neighborId] = neighborPos.Z;
                drones.RebuildSpatialHash();

                session.Step();
                session.DrainStepEvents(evs);
                directImpactEv = evs.OfType<HitImpactEvent>().FirstOrDefault(h => h.TargetId == (int)TargetStableIds.ForCameraDrone(directId));
            }

            Assert.NotNull(directImpactEv);
            Assert.True(directImpactEv!.IsAirburst, "Ballistic camera-drone impact must tag IsAirburst=true so PomDecalPool never stamps mid-air wall decals.");
            Assert.DoesNotContain(evs.OfType<DroneDestroyedEvent>(), d => d.DroneId == directId);
            Assert.NotEqual((byte)CameraDroneLifecycle.DestroyedPause, drones.Lifecycle[directId]);
            Assert.Equal(6.0f, drones.Hp[directId], precision: 2);
            Assert.True(drones.Hp[neighborId] < CameraDroneSwarm.MaxHp,
                $"Expected neighbor drone 2.2m away to take splash damage, Hp={drones.Hp[neighborId]:F2}.");
        }

        [Fact]
        public void SoulProbe6_StaticWorldStableIdExcludesCameraDrones_AndWidenedPass2PersistsOutsideRing()
        {
            // Mutation B2 guard: CameraDroneBase range must NEVER classify as StaticWorld
            Assert.False(ArenaSession.IsStaticWorldStableId(TargetStableIds.CameraDroneBase));
            Assert.False(ArenaSession.IsStaticWorldStableId(TargetStableIds.ForCameraDrone(CameraDroneSwarm.MaxCapacity - 1)));
            Assert.True(ArenaSession.IsStaticWorldStableId(Box3DPhysicsTileSync.HeightfieldTileStableIdBase));

            // LOW #6 hygiene: widened 1600 m Pass-2 radius persists whenever ClearanceAggro >= 20f even if outsideDist > 0f
            var ring = new SpectatorRing(seed: 412);
            // Push all spectators far (> 320 m) from sky incident coordinate (0, 20, 0) while contender steps 5 m outside SafeRadius!
            // With old (outsideDist <= 0f) guard, Pass-2 shrunk to 240 m and failed to clear any spectator when occluded.
            ring.OnCameraDroneDestroyed(0, droneX: 0f, droneY: 20f, droneZ: 0f, out _, out _);
            ring.OnCameraDroneDestroyed(0, droneX: 0f, droneY: 20f, droneZ: 0f, out _, out _);
            ring.OnCameraDroneDestroyed(0, droneX: 0f, droneY: 20f, droneZ: 0f, out float aggro, out _);
            Assert.True(aggro >= SpectatorRing.ClearanceAggroThreshold);

            var outsideOccluded = new[] { new RingContact(0, ring.SafeCenterX + ring.SafeRadius + 5f, ring.SafeCenterZ, Alive: true, Y: 2f) };
            ring.UpdateClearance(outsideOccluded, dt: 1f / 60f, static (_, _) => false);
            Assert.True(ring.CountClearedFor(0) >= 1,
                "Expected widened Pass-2 radius to clear spectator when ClearanceAggro >= 20f even while outsideDist > 0f.");
        }

        [Fact]
        public void Sion240Drones_180TicksWithCombatAndCollapse_MaintainsHardFloorAndStepUnderBudget()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: true);

            var state = session.State;
            var drones = state.CameraDrones!;
            Assert.Equal(CameraDroneSwarm.DefaultDroneCount, drones.Count);

            // Warm 120 ticks (Tier 1 JIT + initial patrol-tile FloorSlab geometries), then benchmark 180 steady-state ticks
            var holdInput = new PlayerInput(0f, 0f, 50f, 0f, Fire: false, InteractPickup: false, Brake: false);
            for (int t = 0; t < 120; t++)
            {
                session.SetHumanInput(0, holdInput);
                session.Step();
            }

            double totalDroneMs = 0.0;
            for (int t = 0; t < 180; t++)
            {
                if (t % 20 == 0)
                {
                    state.RecordGunfire(state.Contenders[0].X, state.Contenders[0].Z);
                }
                if (t == 90 && state.SionCity is not null)
                {
                    // Collapse a central building to bump ColVersion mid-flight
                    var b = state.SionCity.Catalog.Buildings[100];
                    state.SionCity.ApplyFractureState(b.BuildingId, 1UL, 1UL);
                }

                var sw = Stopwatch.StartNew();
                drones.Step(1f / 60f, state, state.Terrain.MapHalfExtent);
                sw.Stop();
                totalDroneMs += sw.Elapsed.TotalMilliseconds;

                for (int i = 0; i < drones.Count; i++)
                {
                    if ((CameraDroneLifecycle)drones.Lifecycle[i] == CameraDroneLifecycle.DestroyedPause) continue;
                    float surfY = CameraDroneSwarm.SampleClearanceSurfaceY(state, drones.PosX[i], drones.PosZ[i]);
                    float agl = drones.PosY[i] - surfY;
                    Assert.True(agl >= CameraDroneSwarm.MinOrbitAgl - 0.25f,
                        $"Tick {t} drone {i} violated clearance floor: {agl:F3}m < {CameraDroneSwarm.MinOrbitAgl - 0.25f:F3}m");
                }
            }

            double avgMs = totalDroneMs / 180.0;
            _output.WriteLine($"Sion {drones.Count}-drone Step avg over 180 ticks: {avgMs:F3}ms/tick (total={totalDroneMs:F2}ms)");
            Assert.True(avgMs <= 0.45, $"CameraDroneSwarm.Step avg exceeded 0.45ms/tick CI budget: {avgMs:F3}ms/tick");
        }

        [Fact]
        public void DirectedFraming_FiveShotKinds_DeterministicAndLosScored()
        {
            Assert.Equal(60, CameraDroneSwarm.DefaultDroneCount);
            Assert.Equal(20, CameraDroneSwarm.DesertDroneCount);
            Assert.Equal(60, CameraDroneSwarm.DefaultCountForMap(ArenaMapKind.Sion));
            Assert.Equal(20, CameraDroneSwarm.DefaultCountForMap(ArenaMapKind.Desert));

            var zeroState = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: true, cameraDroneCount: 0);
            Assert.Null(zeroState.CameraDrones);
            var explicit240 = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true, cameraDroneCount: 240);
            Assert.Equal(240, explicit240.CameraDrones!.Count);

            static CameraDroneRenderSample[] RunScenario(int seed)
            {
                using var session = new ArenaSession(
                    seed: seed,
                    mapKind: ArenaMapKind.Sion,
                    slot0Human: true,
                    skipInitialDrop: true,
                    enableBackgroundCollisionWarm: false,
                    enableCameraDrones: true);

                var state = session.State;
                session.SetContenderPose(0, -24f, 0f, yaw: 0.4f);
                session.SetContenderPose(1, 24f, 0f, yaw: -1.1f);
                state.Contenders[0].Kills = 2;
                state.Contenders[0].BroadcastAttention = 25f;
                state.Contenders[1].Kills = 1;
                for (int i = 2; i < state.Contenders.Count; i++)
                {
                    float ang = (i - 2) * (MathF.Tau / 10f);
                    session.SetContenderPose(i, MathF.Cos(ang) * 760f, MathF.Sin(ang) * 760f);
                }

                for (int t = 0; t < 60; t++)
                {
                    session.SetContenderPose(0, -24f, 0f, yaw: 0.4f);
                    session.SetContenderPose(1, 24f, 0f, yaw: -1.1f);
                    if (t % 20 == 0) state.RecordGunfire(0f, 0f);
                    session.Step();
                }

                var drones = state.CameraDrones!;
                var buf = new CameraDroneRenderSample[drones.Count];
                int n = drones.SampleRenderStates(1f, buf);
                return buf[..n];
            }

            var runA = RunScenario(123);
            var runB = RunScenario(123);
            Assert.Equal(60, runA.Length);
            Assert.Equal(runA.Length, runB.Length);

            var observedKinds = new HashSet<CameraDroneShotKind>();
            var distinctFovs = new HashSet<float>();
            for (int i = 0; i < runA.Length; i++)
            {
                Assert.Equal(runA[i].DroneId, runB[i].DroneId);
                Assert.Equal(runA[i].ShotKind, runB[i].ShotKind);
                Assert.Equal(BitConverter.SingleToInt32Bits(runA[i].Pos.X), BitConverter.SingleToInt32Bits(runB[i].Pos.X));
                Assert.Equal(BitConverter.SingleToInt32Bits(runA[i].Pos.Y), BitConverter.SingleToInt32Bits(runB[i].Pos.Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(runA[i].Pos.Z), BitConverter.SingleToInt32Bits(runB[i].Pos.Z));
                Assert.Equal(BitConverter.SingleToInt32Bits(runA[i].LookTarget.X), BitConverter.SingleToInt32Bits(runB[i].LookTarget.X));
                Assert.Equal(BitConverter.SingleToInt32Bits(runA[i].LookTarget.Y), BitConverter.SingleToInt32Bits(runB[i].LookTarget.Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(runA[i].LookTarget.Z), BitConverter.SingleToInt32Bits(runB[i].LookTarget.Z));
                Assert.Equal(BitConverter.SingleToInt32Bits(runA[i].FovDeg), BitConverter.SingleToInt32Bits(runB[i].FovDeg));
                Assert.Equal(BitConverter.SingleToInt32Bits(runA[i].ShotScore), BitConverter.SingleToInt32Bits(runB[i].ShotScore));

                observedKinds.Add(runA[i].ShotKind);
                distinctFovs.Add(runA[i].FovDeg);
            }

            foreach (CameraDroneShotKind kind in Enum.GetValues<CameraDroneShotKind>())
            {
                Assert.Contains(kind, observedKinds);
            }
            Assert.True(distinctFovs.Count >= 5, $"Expected 5 distinct FOVs across ShotKinds, got {distinctFovs.Count}.");

            // Occlusion-aware ShotScore check: identical tracking drones where drone 0 has clear LOS and drone 1 is occluded
            var losState = new MatchState(seed: 77, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true, cameraDroneCount: 4);
            var losSwarm = losState.CameraDrones!;
            var c0 = losState.Contenders[0];
            c0.X = 0f;
            c0.Z = 0f;
            c0.Y = losState.Terrain.SampleHeight(0f, 0f) + c0.Grid.Spec.HalfHeight;
            losSwarm.Step(1f / 60f, losState, losState.Terrain.MapHalfExtent); // consume tick 0 reassign
            for (ushort d = 0; d < 2; d++)
            {
                losSwarm.TargetKind[d] = (byte)CameraDroneTargetKind.Contender;
                losSwarm.TargetIndex[d] = 0;
                losSwarm.AnchorX[d] = c0.X;
                losSwarm.AnchorZ[d] = c0.Z;
                losSwarm.ShotKind[d] = (byte)CameraDroneShotKind.SlowHeroOrbit;
            }
            losSwarm.SetDronePoseForTest(0, new Vector3(28f, c0.Y + 20f, 0f), Vector3.Zero, CameraDroneLifecycle.Tracking, CameraDroneIntensity.Promising);
            losSwarm.SetDronePoseForTest(1, new Vector3(-28f, c0.Y + 20f, 0f), Vector3.Zero, CameraDroneLifecycle.Tracking, CameraDroneIntensity.Promising);
            for (int t = 0; t < 4; t++)
            {
                losSwarm.Step(1f / 60f, losState, losState.Terrain.MapHalfExtent,
                    hasLineOfSight: (ax, ay, az, bx, by, bz) => ax > 0f);
            }
            Assert.True(losSwarm.ShotScore[0] > losSwarm.ShotScore[1] * 2.0f,
                $"Expected clear-LOS drone ShotScore ({losSwarm.ShotScore[0]:F3}) >> occluded drone ShotScore ({losSwarm.ShotScore[1]:F3}).");

            // 4x CPU reduction check on Sion: 60 drones vs 240 drones
            static double MeasureSionDroneStepMs(int count)
            {
                using var session = new ArenaSession(
                    seed: 42,
                    mapKind: ArenaMapKind.Sion,
                    slot0Human: true,
                    skipInitialDrop: true,
                    enableBackgroundCollisionWarm: false,
                    enableCameraDrones: true,
                    cameraDroneCount: count);
                var drones = session.State.CameraDrones!;
                for (int t = 0; t < 90; t++)
                {
                    drones.Step(ArenaSession.FixedDt, session.State, session.State.Terrain.MapHalfExtent, session.HasLineOfSight);
                }
                double totalMs = 0.0;
                for (int t = 0; t < 180; t++)
                {
                    var sw = Stopwatch.StartNew();
                    drones.Step(ArenaSession.FixedDt, session.State, session.State.Terrain.MapHalfExtent, session.HasLineOfSight);
                    sw.Stop();
                    totalMs += sw.Elapsed.TotalMilliseconds;
                }
                return totalMs / 180.0;
            }

            double ms240 = MeasureSionDroneStepMs(240);
            double ms60 = MeasureSionDroneStepMs(60);
            _output.WriteLine($"Sion drone Step CPU: 240={ms240:F4}ms/tick -> 60={ms60:F4}ms/tick (ratio={ms240 / Math.Max(1e-6, ms60):F2}x)");
            Assert.True(ms60 < ms240 * 0.65, $"Expected 60-drone Step ({ms60:F4}ms) substantially faster than 240-drone ({ms240:F4}ms).");
        }
    }
}
