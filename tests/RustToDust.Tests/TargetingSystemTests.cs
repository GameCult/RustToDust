using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using GameCult.Networking;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class TargetingSystemTests
    {
        private sealed class IdleBotBrain : IBotBrain
        {
            public string Id => "idle";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs) =>
                new(0f, 0f, 0f, 0f, Fire: false, InteractPickup: false, Brake: true);
        }

        private static void IsolateContenders(ArenaSession session, params int[] keepAliveIds)
        {
            var keep = new HashSet<int>(keepAliveIds);
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                var c = session.State.Contenders[i];
                if (!keep.Contains(c.Id))
                {
                    c.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, c.Grid.HitSequence + 1);
                    c.RespawnsRemaining = 0;
                    c.Lifecycle = ContenderLifecycle.Eliminated;
                }
            }
        }

        private static (Vector3 FrontPos, Vector3 BehindWallPos, Vector3 WallAimPos) FindSionOpaqueBuildingWall8m(ArenaSession session)
        {
            var sion = session.State.SionMap!;
            var city = session.State.SionCity!;
            var terrain = session.State.Terrain;

            for (int i = 0; i < city.Catalog.Buildings.Count; i++)
            {
                var b = city.Catalog.Buildings[i];
                float halfX = 0.5f * (b.BoundsMax.X - b.BoundsMin.X);
                float halfZ = 0.5f * (b.BoundsMax.Z - b.BoundsMin.Z);
                float bCx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float bCz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                float groundY = terrain.SampleHeight(bCx, bCz);
                if (halfX < 7f || halfZ < 7f || (b.RoofY - groundY) < 10f)
                {
                    continue;
                }

                // Place player 6m outside the -Z wall face, raycast to exact wall surface, and place enemy 8m behind wall surface
                float wallFaceZ = b.BoundsMin.Z;
                Vector3 front = new(bCx, terrain.SampleHeight(bCx, wallFaceZ - 6f) + 1.5f, wallFaceZ - 6f);
                Vector3 probeEnd = new(bCx, terrain.SampleHeight(bCx, bCz) + 1.5f, bCz);
                if (sion.IsInsideAnyBuildingXz(front.X, front.Z, 4.0f) ||
                    sion.IsInsideAnyBuildingXz(front.X, front.Z - 14f, 4.0f))
                {
                    continue;
                }
                var wallHit = session.CastWorldRayClosest(front, probeEnd - front);
                if (!wallHit.Hit || !Box3DPhysicsTileSync.IsBuildingTileStableId(wallHit.StableId))
                {
                    continue;
                }
                Vector3 behind = new(bCx, terrain.SampleHeight(bCx, wallHit.Point.Z + 8f) + 1.5f, wallHit.Point.Z + 8f);
                Vector3 wallAim = new(wallHit.Point.X, wallHit.Point.Y + 1.0f, wallHit.Point.Z);
                float openY = terrain.SampleHeight(front.X, front.Z - 14f) + 1.6f;
                if (!session.HasLineOfSight(front.X, front.Y + 1f, front.Z, behind.X, behind.Y + 1f, behind.Z) &&
                    !session.HasLineOfSight(front.X, front.Y + 5f, front.Z, behind.X, behind.Y + 5f, behind.Z) &&
                    session.HasLineOfSight(front.X, front.Y + 0.5f, front.Z, front.X, openY, front.Z - 14f))
                {
                    return (front, behind, wallAim);
                }
            }
            throw new InvalidOperationException("Expected at least one tall Sion building blocking LOS at 8m behind wall.");
        }

        private static bool PumpUntil(
            ServerMatchHost host,
            RemoteArenaSession[] clients,
            Func<bool> predicate,
            ref long nowMs,
            int maxSteps = 240)
        {
            for (int i = 0; i < maxSteps; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                for (int c = 0; c < clients.Length; c++)
                {
                    clients[c].BeginRenderFrame(1.0 / 60.0, 1f);
                }
                if (predicate())
                {
                    return true;
                }
                Thread.Sleep(1);
            }
            return predicate();
        }

        [Fact]
        public void TargetSelector_StrictVisibleOnly_RejectsOccludedAndNeutralSpectators()
        {
            var state = new MatchState(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var obs = state.Contenders[0];
            obs.X = 0f; obs.Z = 0f; obs.Y = 2f;

            var visNear = state.Contenders[1];
            visNear.X = 0f; visNear.Z = 30f; visNear.Y = 2f;

            var occluded = state.Contenders[2];
            occluded.X = 0f; occluded.Z = 8f; occluded.Y = 2f;

            var visFar = state.Contenders[3];
            visFar.X = 0f; visFar.Z = 60f; visFar.Y = 2f;

            var neutralSpec = state.Spectators.Spectators[0];
            neutralSpec.X = 5f; neutralSpec.Z = 15f; neutralSpec.Y = 2f;
            neutralSpec.Stance = SpectatorStance.Neutral;

            var provokedSpec = state.Spectators.Spectators[1];
            provokedSpec.X = 0f; provokedSpec.Z = 45f; provokedSpec.Y = 2f;
            provokedSpec.Stance = SpectatorStance.Provoked;

            var det = state.GetOrCreateObserverState(obs.Id);
            det.GetOrCreateContenderContactRef(visNear.Id).VisibleToPlayer = true;
            det.GetOrCreateContenderContactRef(occluded.Id).VisibleToPlayer = false;
            det.GetOrCreateContenderContactRef(visFar.Id).VisibleToPlayer = true;
            det.GetOrCreateSpectatorContactRef(neutralSpec.Id).VisibleToPlayer = true;
            det.GetOrCreateSpectatorContactRef(provokedSpec.Id).VisibleToPlayer = true;

            // Nearest skips occluded 8m contender and neutral 15m spectator -> picks 30m visible contender
            ulong nearest = TargetSelector.SelectNearest(state, obs.Id, det, new Vector3(obs.X, obs.Y, obs.Z));
            Assert.Equal(TargetStableIds.ForContender(visNear.Id), nearest);

            // Reticle pointed directly at occluded 8m contender must pick visible 30m contender, never occluded or neutral
            ulong reticle = TargetSelector.SelectUnderReticle(
                state, obs.Id, det,
                new Vector3(0f, 2f, 0f),
                new Vector3(0f, 0f, 1f));
            Assert.Equal(TargetStableIds.ForContender(visNear.Id), reticle);

            // Deterministic cycle by (planarDistSq, stableId): visNear (30m) -> provokedSpec (45m) -> visFar (60m) -> wrap to visNear
            ulong c1 = TargetSelector.CycleTarget(state, obs.Id, det, new Vector3(0f, 2f, 0f), 0, +1);
            Assert.Equal(TargetStableIds.ForContender(visNear.Id), c1);
            ulong c2 = TargetSelector.CycleTarget(state, obs.Id, det, new Vector3(0f, 2f, 0f), c1, +1);
            Assert.Equal(TargetStableIds.ForSpectator(provokedSpec.Id), c2);
            ulong c3 = TargetSelector.CycleTarget(state, obs.Id, det, new Vector3(0f, 2f, 0f), c2, +1);
            Assert.Equal(TargetStableIds.ForContender(visFar.Id), c3);
            ulong cWrap = TargetSelector.CycleTarget(state, obs.Id, det, new Vector3(0f, 2f, 0f), c3, +1);
            Assert.Equal(c1, cWrap);

            // Reverse wraparound
            ulong cPrev = TargetSelector.CycleTarget(state, obs.Id, det, new Vector3(0f, 2f, 0f), c1, -1);
            Assert.Equal(c3, cPrev);

            // IsValidVisibleHostile rejects both occluded and neutral
            Assert.False(TargetSelector.IsValidVisibleHostile(state, obs.Id, det, TargetStableIds.ForContender(occluded.Id), out _, out _));
            Assert.False(TargetSelector.IsValidVisibleHostile(state, obs.Id, det, TargetStableIds.ForSpectator(neutralSpec.Id), out _, out _));
        }

        [Fact]
        public void Solo_WallHackNegative_ForgedExplicitTargetAndHomingMissileRejectOccludedEnemy8mBehindWall()
        {
            using var local = new LocalArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
            var session = local.Inner;
            var player = session.State.Contenders[0];
            var enemy = session.State.Contenders[1];
            IsolateContenders(session, player.Id, enemy.Id);
            session.SetBotBrain(enemy.Id, new IdleBotBrain());

            var (frontPos, behindPos, wallAim) = FindSionOpaqueBuildingWall8m(session);
            float yawAtoB = MathF.Atan2(behindPos.X - frontPos.X, behindPos.Z - frontPos.Z);
            session.SetContenderPose(player.Id, frontPos.X, frontPos.Z, yawAtoB);
            session.SetContenderPose(enemy.Id, behindPos.X, behindPos.Z, yawAtoB + MathF.PI);

            // Mount a HomingSwarmPod on player
            var swarmSpec = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.HomingSwarmPod);
            player.Grid.SwapChassis(Catalog.Anvil);
            player.Grid.Mounted.Clear();
            Assert.True(player.Grid.TryMount(swarmSpec.Module, "hp.weapon.siege_r"));

            // Step once with no target op to establish LOS = false
            local.SubmitLocalInput(new PlayerInput(0f, 0f, wallAim.X, wallAim.Z, Fire: false, InteractPickup: false, Brake: true, AimWorldY: wallAim.Y), true);
            Assert.True(session.State.GetOrCreateObserverState(player.Id).TryGetContenderContact(enemy.Id, out var enemyMem));
            Assert.False(enemyMem.VisibleToPlayer);

            // 1. Forged ExplicitTargetStableId pointing at occluded enemy 8m behind wall MUST be rejected!
            ushort forgedId = (ushort)TargetStableIds.ForContender(enemy.Id);
            local.SubmitLocalInput(new PlayerInput(
                0f, 0f, wallAim.X, wallAim.Z,
                Fire: false, InteractPickup: false, Brake: true,
                AimWorldY: wallAim.Y,
                TargetOp: TargetSelectionOp.SelectExplicit,
                TargetOpSeq: 1,
                ExplicitTargetStableId: forgedId), true);
            Assert.Equal(0UL, player.TargetLock.LockedStableId);

            // 2. SelectUnderReticle & SelectNearest MUST also reject occluded enemy!
            local.SubmitLocalInput(new PlayerInput(
                0f, 0f, wallAim.X, wallAim.Z,
                Fire: false, InteractPickup: false, Brake: true,
                AimWorldY: wallAim.Y,
                TargetOp: TargetSelectionOp.SelectUnderReticle,
                TargetOpSeq: 2), true);
            Assert.Equal(0UL, player.TargetLock.LockedStableId);

            local.SubmitLocalInput(new PlayerInput(
                0f, 0f, wallAim.X, wallAim.Z,
                Fire: false, InteractPickup: false, Brake: true,
                AimWorldY: wallAim.Y,
                TargetOp: TargetSelectionOp.SelectNearest,
                TargetOpSeq: 3), true);
            Assert.Equal(0UL, player.TargetLock.LockedStableId);

            // 3. Fire homing weapon toward the occluded enemy behind the wall:
            //    Must NOT acquire TargetStableId on launch or curve onto occluded enemy!
            float enemyHpBefore = enemy.Grid.CoreHp + enemy.Grid.TotalArmorRatio();
            local.SubmitLocalInput(new PlayerInput(
                0f, 0f, wallAim.X, wallAim.Z,
                Fire: true, InteractPickup: false, Brake: true,
                AimWorldY: wallAim.Y,
                FireGroupMask: WeaponGroupRules.AlphaStrikeBit), true);

            for (int t = 0; t < 30; t++)
            {
                var pool = session.Ordnance.PoolSpan;
                for (int p = 0; p < pool.Length; p++)
                {
                    if (pool[p].Active && pool[p].Def.Motion == OrdnanceMotion.HomingMissile)
                    {
                        Assert.NotEqual(TargetStableIds.ForContender(enemy.Id), pool[p].TargetStableId);
                    }
                }
                local.SubmitLocalInput(new PlayerInput(0f, 0f, wallAim.X, wallAim.Z, Fire: false, InteractPickup: false, Brake: true, AimWorldY: wallAim.Y), true);
            }

            Assert.Equal(enemyHpBefore, enemy.Grid.CoreHp + enemy.Grid.TotalArmorRatio());
        }

        [Fact]
        public void RemoteUdp_WallHackNegative_ForgedExplicitTargetRejected_AndZeroTelemetryLeakedWhenOccluded()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var client = new RemoteArenaSession(ep, "HonestPilot");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(PumpUntil(host, new[] { client }, () => client.IsJoined, ref nowMs));

            int obsId = client.LocalContenderId;
            int enemyId = obsId == 0 ? 1 : 0;
            var serverObs = host.Session.State.Contenders[obsId];
            IsolateContenders(host.Session, obsId, enemyId);
            host.Session.SetBotBrain(enemyId, new BaselineBotBrain(disableScavenging: true));

            var (sideA, sideB, _) = FindSionOpaqueBuildingWall8m(host.Session);
            host.Session.SetContenderPose(obsId, sideA.X, sideA.Z, 0f);
            host.Session.SetContenderPose(enemyId, sideB.X, sideB.Z, MathF.PI);

            var observedEvents = new List<ISimEvent>();
            ushort forgedEnemyStableId = (ushort)TargetStableIds.ForContender(enemyId);

            for (int t = 0; t < 20; t++)
            {
                client.SubmitLocalInput(new PlayerInput(
                    0f, 0f, sideB.X, sideB.Z,
                    Fire: false, InteractPickup: false, Brake: true,
                    AimWorldY: sideB.Y,
                    TargetOp: t == 2 ? TargetSelectionOp.SelectExplicit : TargetSelectionOp.None,
                    TargetOpSeq: t == 2 ? (byte)1 : (byte)0,
                    ExplicitTargetStableId: t == 2 ? forgedEnemyStableId : (ushort)0), isPhysicsTick: true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                client.DrainSimEvents(observedEvents);
            }

            Assert.Equal(0UL, serverObs.TargetLock.LockedStableId);
            Assert.Equal(0UL, client.LocalTargetLock.LockedStableId);
            Assert.DoesNotContain(observedEvents, e => e is LockedTargetTelemetryEvent);
        }

        [Fact]
        public void LosLossFreeze_LiveServerDamageWhileOccludedNeverUpdatesClientLastKnownAndClearsAt1_5s()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var client = new RemoteArenaSession(ep, "LockPilot");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(PumpUntil(host, new[] { client }, () => client.IsJoined, ref nowMs));

            int obsId = client.LocalContenderId;
            int enemyId = obsId == 0 ? 1 : 0;
            var serverObs = host.Session.State.Contenders[obsId];
            var serverEnemy = host.Session.State.Contenders[enemyId];
            IsolateContenders(host.Session, obsId, enemyId);
            host.Session.SetBotBrain(enemyId, new IdleBotBrain());

            // 1. Place player and enemy in open sight 14m apart outside the Sion building so LOS is live and telemetry syncs
            var (sideA, sideB, _) = FindSionOpaqueBuildingWall8m(host.Session);
            host.Session.SetContenderPose(obsId, sideA.X, sideA.Z, MathF.PI);
            host.Session.SetContenderPose(enemyId, sideA.X, sideA.Z - 14f, 0f);
            Assert.True(host.Session.HasLineOfSight(
                serverObs.X, MatchRules.GetObserverEyeY(serverObs.Y, serverObs.Grid.Spec), serverObs.Z,
                serverEnemy.X, MatchRules.GetTargetAimY(serverEnemy.Y, serverEnemy.Grid.Spec), serverEnemy.Z));

            var events = new List<ISimEvent>();
            for (int t = 0; t < 25; t++)
            {
                client.SubmitLocalInput(new PlayerInput(
                    0f, 0f, serverEnemy.X, serverEnemy.Z,
                    Fire: false, InteractPickup: false, Brake: true,
                    AimWorldY: serverEnemy.Y + 1.5f,
                    TargetOp: t == 2 ? TargetSelectionOp.SelectNearest : TargetSelectionOp.None,
                    TargetOpSeq: t == 2 ? (byte)1 : (byte)0), isPhysicsTick: true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                client.DrainSimEvents(events);
                Thread.Sleep(1);
            }

            ulong expectedStable = TargetStableIds.ForContender(enemyId);
            Assert.Equal(expectedStable, serverObs.TargetLock.LockedStableId);
            Assert.True(serverObs.TargetLock.HasLiveLos, "Server TargetLock should have live LOS in open 14m sightline");
            Assert.Equal(expectedStable, client.LocalTargetLock.LockedStableId);
            Assert.True(client.LocalTargetLock.HasLiveLos, "Client TargetLock should have live LOS");
            Assert.True(client.LocalTargetLock.LockProgress > 0.2f);
            Assert.Equal(serverEnemy.Grid.CoreHp, client.LocalTargetLock.LastKnownCoreHp);
            Assert.True(client.LocalTargetLock.LastKnownArmorLen > 0);
            Assert.Contains(events, e => e is LockedTargetTelemetryEvent tel && tel.TargetStableId == (ushort)expectedStable);

            float frozenCoreHp = client.LocalTargetLock.LastKnownCoreHp;
            byte frozenArmor0 = client.LocalTargetLock.LastKnownArmorBytes[0];
            float frozenX = client.LocalTargetLock.LastKnownX;
            float frozenZ = client.LocalTargetLock.LastKnownZ;

            // 2. Move player & enemy to opposite sides of opaque cover so LOS breaks immediately
            host.Session.SetContenderPose(obsId, sideA.X, sideA.Z, 0f);
            host.Session.SetContenderPose(enemyId, sideB.X, sideB.Z, MathF.PI);
            events.Clear();

            for (int t = 0; t < 6; t++)
            {
                client.SubmitLocalInput(new PlayerInput(0f, 0f, sideB.X, sideB.Z, Fire: false, InteractPickup: false, Brake: true), isPhysicsTick: true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                client.DrainSimEvents(events);
            }

            Assert.False(serverObs.TargetLock.HasLiveLos);
            Assert.False(client.LocalTargetLock.HasLiveLos);
            Assert.Equal(expectedStable, client.LocalTargetLock.LockedStableId);

            // 3. Inflict heavy damage & move enemy while occluded -> client MUST receive ZERO telemetry & stay frozen!
            events.Clear();
            serverEnemy.Grid.ApplyHit(0f, 0f, 0.5f, 45f, 15f);
            serverEnemy.DamageVersion++;
            float liveDamagedHp = serverEnemy.Grid.CoreHp;
            Assert.True(liveDamagedHp < frozenCoreHp || serverEnemy.Grid.QuantizeArmorBytes()[0] != frozenArmor0);

            // Step ~0.6s (< 1.5s grace): lock must still hold in ghost state with ZERO telemetry leaked
            for (int t = 0; t < 36; t++)
            {
                client.SubmitLocalInput(new PlayerInput(0f, 0f, sideB.X, sideB.Z, Fire: false, InteractPickup: false, Brake: true), isPhysicsTick: true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                client.DrainSimEvents(events);
            }

            Assert.DoesNotContain(events, e => e is LockedTargetTelemetryEvent);
            Assert.Equal(expectedStable, client.LocalTargetLock.LockedStableId);
            Assert.False(client.LocalTargetLock.HasLiveLos);
            Assert.Equal(frozenCoreHp, client.LocalTargetLock.LastKnownCoreHp);
            Assert.Equal(frozenArmor0, client.LocalTargetLock.LastKnownArmorBytes[0]);
            Assert.Equal(frozenX, client.LocalTargetLock.LastKnownX);
            Assert.Equal(frozenZ, client.LocalTargetLock.LastKnownZ);

            // 4. Step past 1.5s grace -> lock MUST clear cleanly
            for (int t = 0; t < 70; t++)
            {
                client.SubmitLocalInput(new PlayerInput(0f, 0f, sideB.X, sideB.Z, Fire: false, InteractPickup: false, Brake: true), isPhysicsTick: true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
            }

            Assert.Equal(0UL, serverObs.TargetLock.LockedStableId);
            Assert.Equal(0UL, client.LocalTargetLock.LockedStableId);
        }

        [Fact]
        public void LockStateMachine_ConeBuildDecay_AndHardLockSetsIncomingMissileWarning()
        {
            using var local = new LocalArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var session = local.Inner;
            var player = session.State.Contenders[0];
            var enemy = session.State.Contenders[1];
            IsolateContenders(session, player.Id, enemy.Id);
            session.SetBotBrain(enemy.Id, new IdleBotBrain());

            session.SetContenderPose(player.Id, 0f, 0f, 0f);
            session.SetContenderPose(enemy.Id, 0f, 40f, MathF.PI);

            // Acquire nearest and hold aim directly on enemy (inside 14 deg cone) for 0.7s -> > 0.99f hard lock
            for (int t = 0; t < 45; t++)
            {
                local.SubmitLocalInput(new PlayerInput(
                    0f, 0f,
                    enemy.X, enemy.Z,
                    Fire: false, InteractPickup: false, Brake: true,
                    AimWorldY: MatchRules.GetTargetAimY(enemy.Y, enemy.Grid.Spec),
                    TargetOp: t == 0 ? TargetSelectionOp.SelectNearest : TargetSelectionOp.None,
                    TargetOpSeq: t == 0 ? (byte)1 : (byte)0), true);
            }

            Assert.True(player.TargetLock.IsHardLocked, $"Expected hard lock >= 0.99, got {player.TargetLock.LockProgress:F3}");
            Assert.True(enemy.TargetLock.IncomingMissileLock, "Hard-locked victim must receive IncomingMissileLock warning");

            // Aim 90 deg off-cone while keeping LOS -> LockProgress decays at -0.6/s down to 0.15f floor (never below 0.15f)
            for (int t = 0; t < 120; t++)
            {
                local.SubmitLocalInput(new PlayerInput(
                    0f, 0f,
                    40f, 0f,
                    Fire: false, InteractPickup: false, Brake: true,
                    AimWorldY: player.Y + 1.5f), true);
            }

            Assert.InRange(player.TargetLock.LockProgress, TargetLockState.LockDecayFloor - 0.001f, TargetLockState.LockDecayFloor + 0.02f);
            Assert.False(enemy.TargetLock.IncomingMissileLock);
        }

        [Fact]
        public void BallisticsMath_TryComputeIntercept_AnalyticalPrecisionAndHitscanRejection()
        {
            Vector3 shooter = new(0f, 2f, 0f);
            Vector3 target = new(60f, 2f, 120f);
            Vector3 targetVel = new(-18f, 0f, 9f);
            float shotSpeed = 140f;

            Assert.False(BallisticsMath.TryComputeIntercept(
                OrdnanceMotion.HitscanBeam, shooter, Vector3.Zero, shotSpeed, 300f, target, targetVel, out _, out _));
            Assert.False(BallisticsMath.TryComputeIntercept(
                OrdnanceMotion.Ballistic, shooter, Vector3.Zero, 0f, 300f, target, targetVel, out _, out _));
            Assert.False(BallisticsMath.TryComputeIntercept(
                OrdnanceMotion.Ballistic, shooter, Vector3.Zero, shotSpeed, 50f, target, targetVel, out _, out _));

            Assert.True(BallisticsMath.TryComputeIntercept(
                OrdnanceMotion.Ballistic, shooter, Vector3.Zero, shotSpeed, 300f, target, targetVel,
                out Vector3 intercept, out float tof));

            Vector3 shotDir = Vector3.Normalize(intercept - shooter);
            Vector3 projectileAtTof = shooter + shotDir * (shotSpeed * tof);
            Vector3 targetAtTof = target + targetVel * tof;
            float err = Vector3.Distance(projectileAtTof, targetAtTof);
            Assert.True(err < 0.1f, $"Expected <0.1m analytical intercept error, got {err:F4}m");
        }

        [Fact]
        public void SnapshotCodec_ClientInput38ByteRoundTrip_LegacyCompat_AndCorePvsUnder1058Mtu()
        {
            var input = new PlayerInput(
                Throttle: 0.5f,
                Steer: -0.5f,
                AimWorldX: 40f,
                AimWorldZ: 90f,
                Fire: true,
                InteractPickup: false,
                Brake: false,
                AimWorldY: 3.5f,
                VerticalThrottle: 0.25f,
                FireGroupMask: 0x05,
                TargetOp: TargetSelectionOp.SelectExplicit,
                TargetOpSeq: 19,
                ExplicitTargetStableId: 1007);

            byte[] enc = SnapshotCodec.EncodeClientInput(new ClientInputPacket(4, 123, 888, input, InteractSeq: 5));
            Assert.Equal(38, enc.Length);

            Assert.True(SnapshotCodec.TryDecodeClientInput(enc, out var dec));
            Assert.Equal(TargetSelectionOp.SelectExplicit, dec.Input.TargetOp);
            Assert.Equal((byte)19, dec.Input.TargetOpSeq);
            Assert.Equal((ushort)1007, dec.Input.ExplicitTargetStableId);
            Assert.Equal((byte)0x05, dec.Input.FireGroupMask);

            // Lenient legacy lengths: 32, 34, 35, 36
            Assert.True(SnapshotCodec.TryDecodeClientInput(enc.AsSpan(0, 32), out var dec32));
            Assert.Equal(TargetSelectionOp.None, dec32.Input.TargetOp);
            Assert.True(SnapshotCodec.TryDecodeClientInput(enc.AsSpan(0, 34), out _));
            Assert.True(SnapshotCodec.TryDecodeClientInput(enc.AsSpan(0, 35), out _));
            Assert.True(SnapshotCodec.TryDecodeClientInput(enc.AsSpan(0, 36), out var dec36));
            Assert.Equal(TargetSelectionOp.SelectExplicit, dec36.Input.TargetOp);
            Assert.Equal((ushort)0, dec36.Input.ExplicitTargetStableId);

            // CorePvs MTU ceiling + TargetLock header round-trip
            var local = new ContenderState(0, "Alpha", true, new ChassisGrid(Catalog.Paladin), 0f, 0f, 0f);
            local.TargetLock.LockedStableId = 1004;
            local.TargetLock.LockProgress = 0.75f;
            local.TargetLock.HasLiveLos = false;
            local.TargetLock.IncomingMissileLock = true;
            local.TargetLock.LosLostGraceRemaining = 1.15f;

            var contenders = new List<NetContenderState>();
            var walkers = new List<NetWalkerEntry>();
            var specs = new List<NetSpectatorState>();
            for (int i = 1; i < MatchState.ContenderCount; i++)
            {
                contenders.Add(new NetContenderState { SlotId = (byte)i, Alive = true, Pos = new Vector3(i * 5f, 2f, 20f), Rot = Quaternion.Identity });
                var ws = new WalkerVisualSnapshot { LegCount = 4 };
                walkers.Add(new NetWalkerEntry { IsContender = true, EntityId = (byte)i, Snapshot = ws });
            }
            for (int i = 0; i < 6; i++)
            {
                specs.Add(new NetSpectatorState { Id = (byte)i, Alive = true, Stance = SpectatorStance.Provoked, Pos = new Vector3(50f, 2f, i * 4f), Rot = Quaternion.Identity });
            }

            byte[] corePvs = SnapshotCodec.EncodeCorePvs(
                1, 10, 20, 0.5f, 8, 100, 400f, MatchPhase.Active, null, 1, 0xFFF,
                local, Vector3.Zero, contenders, walkers, specs);
            Assert.True(corePvs.Length <= SnapshotCodec.MaxLatestPayloadBytes,
                $"CorePvs exceeded {SnapshotCodec.MaxLatestPayloadBytes} B: {corePvs.Length} B");

            Assert.True(SnapshotCodec.TryDecodeCorePvs(corePvs, out var decodedPvs));
            Assert.Equal((ushort)1004, decodedPvs.AuthoritativeLockedTargetStableId);
            Assert.InRange(decodedPvs.LockProgressByte / 255f, 0.74f, 0.76f);
            Assert.Equal(0, decodedPvs.TargetLockFlags & 0x01); // HasLiveLos = false
            Assert.NotEqual(0, decodedPvs.TargetLockFlags & 0x02); // IncomingMissileLock = true
            float decodedGrace = ((decodedPvs.TargetLockFlags >> 2) & 0x3F) * 0.05f;
            Assert.InRange(decodedGrace, 1.10f, 1.20f);
        }

        [Fact]
        public void ServerMatchHost_Rejects_V1_rtd5c_Client()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 4, autoRestartSec: 60.0);
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            using var conn = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                Mode = CultNetRudpSocketMode.Client,
                RuntimeId = "legacy-rtd5c-client",
                Socket = sock,
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                ConnectionId = 0x52544431,
                ResendDelayMs = 100,
                MaxFragmentBytes = SnapshotCodec.MaxLatestFrameBytes,
                MaxPayloadBytes = 256 * 1024,
                MaxPendingReliablePackets = 2048
            });
            conn.Connect();

            long nowMs = 10_000;
            bool sentJoin = false;
            JoinRejectedMsg? rejected = null;
            bool sawAccepted = false;
            bool sawEntitySync = false;
            bool sawCorePvs = false;

            for (int step = 0; step < 120 && rejected is null; step++)
            {
                nowMs += 16;
                if (conn.Connected && !sentJoin)
                {
                    sentJoin = true;
                    byte[] payload = SnapshotCodec.SerializeSchemaMessage(new JoinReqMsg
                    {
                        Callsign = "LegacyPilot",
                        ReconnectToken = Guid.Empty,
                        ClientVersion = "rtd-5c"
                    });
                    byte[] wire = SnapshotCodec.WrapSchema(payload, producerEpoch: 0, sequence: 1);
                    conn.SendSchema(wire);
                }

                host.StepOnce(nowMs);
                while (conn.TryReceiveOnce(out var frame) && frame is not null)
                {
                    var rt = SnapshotCodec.Unwrap(frame.Payload);
                    if (string.Equals(frame.ChannelId, SnapshotCodec.ChannelSchema, StringComparison.Ordinal))
                    {
                        var msg = SnapshotCodec.DeserializeSchemaMessage(rt.Payload);
                        if (msg is JoinRejectedMsg rej) rejected = rej;
                        else if (msg is JoinAcceptedMsg) sawAccepted = true;
                        else if (msg is EntitySyncSnapshotMsg) sawEntitySync = true;
                    }
                    else if (string.Equals(frame.ChannelId, SnapshotCodec.ChannelLatest, StringComparison.Ordinal) &&
                             SnapshotCodec.TryDecodeCorePvs(rt.Payload.Span, out _))
                    {
                        sawCorePvs = true;
                    }
                }
                Thread.Sleep(1);
            }

            Assert.NotNull(rejected);
            Assert.Contains("rtd-5c", rejected!.Reason, StringComparison.Ordinal);
            Assert.Contains(JoinReqMsg.CurrentClientVersion, rejected.Reason, StringComparison.Ordinal);
            Assert.Contains("https://rtd.gamecult.org", rejected.Reason, StringComparison.Ordinal);
            Assert.False(sawAccepted);
            Assert.False(sawEntitySync);
            Assert.False(sawCorePvs);
            Assert.Equal(0, host.ConnectedHumanCount);
        }

        [Fact]
        public void RemoteArenaSession_LateLockedTargetTelemetry_DoesNotReArmClearedLock()
        {
            using var srvSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            srvSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)srvSocket.LocalEndPoint!).Port;

            using var srv = new CultNetRudpSocketTransportServer(new CultNetRudpSocketTransportServerOptions
            {
                RuntimeId = "mock-rtd-srv",
                Socket = srvSocket,
                ConnectionId = 0x52544431,
                ResendDelayMs = 100,
                MaxFragmentBytes = SnapshotCodec.MaxLatestFrameBytes,
                MaxPayloadBytes = 256 * 1024,
                MaxPendingReliablePackets = 2048
            });

            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, port), "Tester");
            CultNetRudpSocketServerPeer? connectedPeer = null;
            long schemaSeq = 1;
            long latestSeq = 1;

            var localState = new ContenderState(0, "Tester", true, new ChassisGrid(Catalog.Paladin), 0f, 0f, 0f)
            {
                Lifecycle = ContenderLifecycle.Active
            };
            var initState = new InitialMatchStateDto
            {
                Seed = 42,
                MapKind = (byte)ArenaMapKind.Desert,
                SimTime = 0.2f,
                Phase = (byte)MatchPhase.Active,
                MatchGeneration = 1,
                SquadSize = 1
            };

            for (int step = 0; step < 120 && !client.IsJoined; step++)
            {
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                while (srv.TryReceiveOnce(out var frame) && frame is not null)
                {
                    if (string.Equals(frame.Frame.ChannelId, SnapshotCodec.ChannelSchema, StringComparison.Ordinal))
                    {
                        var rt = SnapshotCodec.Unwrap(frame.Frame.Payload);
                        if (SnapshotCodec.DeserializeSchemaMessage(rt.Payload) is JoinReqMsg)
                        {
                            connectedPeer = frame.Peer;
                            byte[] acc = SnapshotCodec.SerializeSchemaMessage(new JoinAcceptedMsg
                            {
                                PeerId = 1,
                                ReconnectToken = Guid.NewGuid(),
                                AssignedContenderId = 0,
                                MatchGeneration = 1,
                                InitialState = initState
                            });
                            srv.SendSchema(connectedPeer, SnapshotCodec.WrapSchema(acc, 1, schemaSeq++));
                        }
                    }
                }
                srv.PollResends();
                Thread.Sleep(1);
            }

            Assert.True(client.IsJoined);
            Assert.NotNull(connectedPeer);

            var emptyContenders = new List<NetContenderState>();
            var emptyWalkers = new List<NetWalkerEntry>();
            var emptySpecs = new List<NetSpectatorState>();

            // 1. CorePvs sets authoritative lock onto 1004
            localState.TargetLock.LockedStableId = 1004;
            localState.TargetLock.LockProgress = 0.8f;
            localState.TargetLock.HasLiveLos = true;
            byte[] pvsLock = SnapshotCodec.EncodeCorePvs(
                1, 1, 10, 0.3f, 1, 1, 400f, MatchPhase.Active, null, 0, 0x1,
                localState, Vector3.Zero, emptyContenders, emptyWalkers, emptySpecs);
            srv.Send(connectedPeer!, SnapshotCodec.ChannelLatest, SnapshotCodec.WrapLatest(pvsLock, 1, latestSeq++));

            for (int s = 0; s < 15 && client.LocalTargetLock.LockedStableId != 1004; s++)
            {
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                Thread.Sleep(1);
            }
            Assert.Equal(1004UL, client.LocalTargetLock.LockedStableId);

            // 2. CorePvs authoritatively clears the lock (LockedStableId = 0)
            localState.TargetLock.Clear();
            byte[] pvsClear = SnapshotCodec.EncodeCorePvs(
                1, 2, 11, 0.35f, 2, 2, 400f, MatchPhase.Active, null, 0, 0x1,
                localState, Vector3.Zero, emptyContenders, emptyWalkers, emptySpecs);
            srv.Send(connectedPeer!, SnapshotCodec.ChannelLatest, SnapshotCodec.WrapLatest(pvsClear, 1, latestSeq++));

            for (int s = 0; s < 15 && client.LocalTargetLock.LockedStableId != 0; s++)
            {
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                Thread.Sleep(1);
            }
            Assert.Equal(0UL, client.LocalTargetLock.LockedStableId);

            // 3. Late LockedTargetTelemetryEvent arrives AFTER CorePvs cleared the lock -> must NOT re-arm or leak!
            byte[] lateBatch = SnapshotCodec.SerializeSchemaMessage(new SimEventBatchMsg
            {
                BatchSeq = 1,
                SimTick = 10,
                SimTime = 0.3f,
                MatchGeneration = 1,
                Events = new List<ISimEvent>
                {
                    new LockedTargetTelemetryEvent
                    {
                        TargetStableId = 1004,
                        Name = "LatePhantom",
                        ChassisId = Catalog.Paladin.Id,
                        CoreHp = 150f,
                        MaxCoreHp = 200f,
                        ArmorBytes = new byte[12],
                        DamageVersion = 3
                    }
                }
            });
            srv.SendSchema(connectedPeer!, SnapshotCodec.WrapSchema(lateBatch, 1, schemaSeq++));

            var drained = new List<ISimEvent>(4);
            for (int s = 0; s < 20; s++)
            {
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                client.DrainSimEvents(drained);
                srv.PollResends();
                Thread.Sleep(1);
            }

            Assert.Equal(0UL, client.LocalTargetLock.LockedStableId);
            Assert.False(client.LocalTargetLock.HasLiveLos);
            Assert.Equal(string.Empty, client.LocalTargetLock.LastKnownName);
            Assert.Equal(0f, client.LocalTargetLock.LastKnownCoreHp);
        }
    }
}
