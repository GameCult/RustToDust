using System;
using System.Numerics;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut33hRingRiskTests
    {
        private sealed class SpyBrain : IBotBrain
        {
            public string Id => "spy_ring_risk";
            public float LastRingClearanceAggro { get; private set; }
            public float LastSafeRingFinalCenterX { get; private set; }
            public float LastSafeRingFinalCenterZ { get; private set; }
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs)
            {
                LastRingClearanceAggro = obs.Self.RingClearanceAggro;
                LastSafeRingFinalCenterX = obs.Match.SafeRingFinalCenterX;
                LastSafeRingFinalCenterZ = obs.Match.SafeRingFinalCenterZ;
                return new BotDecision(0f, 0f, obs.Self.Position.X + 10f, obs.Self.Position.Z, Fire: false, Brake: true);
            }
        }

        private sealed class FlatWorldQuery : IBotWorldQuery
        {
            public float MaxSensorRangeMeters => 450f;
            public float SampleTerrainHeight(float x, float z) => 0f;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) => (0f, 1f, 0f);
            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) => true;
            public bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
            {
                hitDistance = 0f;
                return false;
            }
            public bool IsPointBlocked(float x, float z, float padding = 0f) => false;
            public bool TryGetRouteWaypoint(float goalX, float goalZ, out float wpX, out float wpZ)
            {
                wpX = 0f;
                wpZ = 0f;
                return false;
            }
            public bool TryGetRingWaypoint(out float wpX, out float wpZ)
            {
                wpX = 0f;
                wpZ = 0f;
                return false;
            }
        }

        private static BotSelfState CreateSelf(
            ChassisSpec? chassis = null,
            Vector3? position = null,
            float yaw = 0f,
            float ringClearanceAggro = 0f,
            float coreHp = 100f)
        {
            ChassisSpec ch = chassis ?? Catalog.Jackal;
            return new BotSelfState(
                SlotId: 0,
                SquadId: 0,
                SquadSize: 1,
                SquadRank: 0,
                Lifecycle: ContenderLifecycle.Active,
                RespawnsRemaining: 0,
                Kills: 0,
                Position: position ?? Vector3.Zero,
                Velocity: Vector3.Zero,
                Rotation: Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f),
                Yaw: yaw,
                Speed: 0f,
                Chassis: ch,
                CoreHp: coreHp,
                MaxCoreHp: 100f,
                TotalArmorRatio: 1f,
                MaxThermalRatio: 0.2f,
                LegIntegrity: 1f,
                LoadoutVersion: 1,
                DamageVersion: 1,
                AimX: 0f,
                AimY: 1.5f,
                AimZ: 40f,
                DetectedByCount: 0,
                AllWeaponsOutOfArc: false,
                InArcWeaponCount: 1,
                OutOfArcWeaponCount: 0,
                DisabledWeaponCount: 0,
                TargetHoverAltY: 0f,
                InDropPod: false,
                PodPhase: OrbitalPodPhase.Popped,
                PodWaveIndex: 0,
                PodPosition: Vector3.Zero,
                PodVelocity: Vector3.Zero,
                PodYaw: 0f,
                PodLookForward: Vector2.UnitY,
                PodLastAgl: 0f,
                PodTargetX: 0f,
                PodTargetZ: 0f,
                AllowFlatRoofLanding: false,
                ActiveHoTRemainingSec: 0f,
                RingClearanceAggro: ringClearanceAggro);
        }

        private static BotMatchContext CreateMatchContext(
            float safeRadius = 300f,
            float startRadius = 560f,
            float endRadius = 85f,
            float shrinkRate = 1.32f,
            float finalCenterX = 0f,
            float finalCenterZ = 0f)
        {
            var (cx, cz) = SpectatorRing.InterpolateCenter(safeRadius, startRadius, endRadius, finalCenterX, finalCenterZ);
            return new BotMatchContext(
                MatchTime: 180f,
                Dt: 1f / 30f,
                MaxSimTime: 480f,
                MapKind: ArenaMapKind.Desert,
                ArenaHalfExtent: 800f,
                SquadSize: 1,
                SafeRingCenterX: cx,
                SafeRingCenterZ: cz,
                SafeRingRadius: safeRadius,
                SafeRingStartRadius: startRadius,
                SafeRingEndRadius: endRadius,
                SafeRingShrinkRateMps: shrinkRate,
                GraceRemainingSec: 0f,
                DropWave: default,
                SafeRingFinalCenterX: finalCenterX,
                SafeRingFinalCenterZ: finalCenterZ);
        }

        [Fact]
        public void RingRisk_AllowsHighValueChassisOutsideWhenAggroLow()
        {
            var world = new FlatWorldQuery();
            BotMatchContext match = CreateMatchContext(safeRadius: 300f, shrinkRate: 1.32f);
            // Starter Jackal near ring edge (+Z), chassis upgrade 15m outside safe ring
            BotSelfState selfLowAggro = CreateSelf(
                chassis: Catalog.Jackal,
                position: new Vector3(0f, 0f, 285f),
                yaw: 0f,
                ringClearanceAggro: 0f);

            var drop = new BotVisibleDrop(
                DropId: 42,
                X: 0f,
                Y: 0f,
                Z: 315f,
                Chassis: Catalog.Raptor,
                Module: null,
                ChassisUpgradeScore: Catalog.GetChassisUpgradeScore(Catalog.Raptor));

            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 0.2f, 1f, true, -10f, 30f)
            };

            var obs = new BotObservation
            {
                Self = selfLowAggro,
                Mounted = mounted,
                VisibleDrops = new[] { drop },
                Match = match,
                World = world
            };

            float outsideUtil = BotLoadoutHelpers.EvaluateDropUtility(in obs, in drop, chassisUpgradeWeight: 1.25f);
            Assert.True(outsideUtil > 0.2f, $"Expected positive discounted utility for nearby outside chassis upgrade, got {outsideUtil:F3}");

            // Confirm inside drop of same distance has strictly higher utility than outside drop
            var insideDrop = drop with { DropId = 43, Z = 255f };
            float insideUtil = BotLoadoutHelpers.EvaluateDropUtility(in obs, in insideDrop, chassisUpgradeWeight: 1.25f);
            Assert.True(insideUtil > outsideUtil, $"Expected inside utility ({insideUtil:F3}) > outside discounted utility ({outsideUtil:F3})");

            // Confirm all three surviving contender brains chase the outside chassis when aggro is low,
            // and turn back toward ring center once aggro spikes or the upgrade is acquired.
            var utilBrain = new UtilityBrain("utl_ring_risk", new UtilityStrategyConfig());
            utilBrain.Reset(1, 0, 0, ArenaMapKind.Desert);
            var goapBrain = new GoapBrain("goap_ring_risk", new GoapStrategyConfig { StrategyId = BotStrategyId.SalvageScavenger });
            goapBrain.Reset(1, 0, 0, ArenaMapKind.Desert);
            var btBrain = new BehaviorTreeBrain("bt_ring_risk", new BehaviorTreeStrategyConfig());
            btBrain.Reset(1, 0, 0, ArenaMapKind.Desert);

            // Place contender slightly outside ring at Z = 302 facing +Z (yaw = 0) toward drop at Z = 315
            var obsOutLowAggro = new BotObservation
            {
                Self = CreateSelf(Catalog.Jackal, new Vector3(0f, 0f, 302f), yaw: 0f, ringClearanceAggro: 0f),
                Mounted = mounted,
                VisibleDrops = new[] { drop },
                Match = match,
                World = world
            };

            BotDecision uGoOut = utilBrain.Decide(in obsOutLowAggro);
            BotDecision gGoOut = goapBrain.Decide(in obsOutLowAggro);
            BotDecision bGoOut = btBrain.Decide(in obsOutLowAggro);
            Assert.True(uGoOut.AimWorldZ > 302f && uGoOut.Throttle > 0.1f, $"UtilityBrain should steer out toward Z=315, AimZ={uGoOut.AimWorldZ:F1}");
            Assert.True(gGoOut.AimWorldZ > 302f && gGoOut.Throttle > 0.1f, $"GoapBrain should steer out toward Z=315, AimZ={gGoOut.AimWorldZ:F1}");
            Assert.True(bGoOut.AimWorldZ > 302f && bGoOut.Throttle > 0.1f, $"BehaviorTreeBrain should steer out toward Z=315, AimZ={bGoOut.AimWorldZ:F1}");

            // Once aggro climbs past threshold, all three brains turn back toward ring center (Z < 302)
            var obsOutHighAggro = new BotObservation
            {
                Self = CreateSelf(Catalog.Jackal, new Vector3(0f, 0f, 302f), yaw: 0f, ringClearanceAggro: SpectatorRing.ClearanceAggroThreshold * 1.5f),
                Mounted = mounted,
                VisibleDrops = new[] { drop },
                Match = match,
                World = world
            };
            BotDecision uEscape = utilBrain.Decide(in obsOutHighAggro);
            BotDecision gEscape = goapBrain.Decide(in obsOutHighAggro);
            BotDecision bEscape = btBrain.Decide(in obsOutHighAggro);
            Assert.True(uEscape.AimWorldZ < 302f, $"UtilityBrain should turn back inside when aggro climbs, AimZ={uEscape.AimWorldZ:F1}");
            Assert.True(gEscape.AimWorldZ < 302f, $"GoapBrain should turn back inside when aggro climbs, AimZ={gEscape.AimWorldZ:F1}");
            Assert.True(bEscape.AimWorldZ < 302f, $"BehaviorTreeBrain should turn back inside when aggro climbs, AimZ={bEscape.AimWorldZ:F1}");

            // After grabbing the chassis (now Raptor, no drop left) at low aggro, all three brains also return inside
            var obsSwappedNoDrop = new BotObservation
            {
                Self = CreateSelf(Catalog.Raptor, new Vector3(0f, 0f, 308f), yaw: 0f, ringClearanceAggro: 2f),
                Mounted = mounted,
                VisibleDrops = ReadOnlySpan<BotVisibleDrop>.Empty,
                Match = match,
                World = world
            };
            BotDecision uRet = utilBrain.Decide(in obsSwappedNoDrop);
            BotDecision gRet = goapBrain.Decide(in obsSwappedNoDrop);
            BotDecision bRet = btBrain.Decide(in obsSwappedNoDrop);
            Assert.True(uRet.AimWorldZ < 308f, $"UtilityBrain should return inside after chassis swap, AimZ={uRet.AimWorldZ:F1}");
            Assert.True(gRet.AimWorldZ < 308f, $"GoapBrain should return inside after chassis swap, AimZ={gRet.AimWorldZ:F1}");
            Assert.True(bRet.AimWorldZ < 308f, $"BehaviorTreeBrain should return inside after chassis swap, AimZ={bRet.AimWorldZ:F1}");
        }

        [Fact]
        public void RingRisk_RefusesLowValueDropOrHighAggroOrTightRing()
        {
            var world = new FlatWorldQuery();
            BotMatchContext normalMatch = CreateMatchContext(safeRadius: 300f, shrinkRate: 1.32f);
            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 0.2f, 1f, true, -10f, 30f)
            };

            // 1. Weak module pickup outside the ring -> 0 utility
            var moduleDropOutside = new BotVisibleDrop(
                DropId: 10,
                X: 0f,
                Y: 0f,
                Z: 312f,
                Chassis: null,
                Module: Catalog.Flak,
                ChassisUpgradeScore: 0);
            var obsLowAggro = new BotObservation
            {
                Self = CreateSelf(Catalog.Jackal, new Vector3(0f, 0f, 285f), ringClearanceAggro: 0f),
                Mounted = mounted,
                VisibleDrops = new[] { moduleDropOutside },
                Match = normalMatch,
                World = world
            };
            Assert.Equal(0f, BotLoadoutHelpers.EvaluateDropUtility(in obsLowAggro, in moduleDropOutside));
            Assert.Equal(0f, RingRisk.DiscountDropUtility(in obsLowAggro, 0f, 312f, rawUtility: 1.0f, isChassisUpgrade: false, isCriticalRepair: false));

            // 2. High-value chassis outside when RingClearanceAggro >= threshold * 1.5 -> 0 utility
            var chassisDropOutside = new BotVisibleDrop(
                DropId: 11,
                X: 0f,
                Y: 0f,
                Z: 315f,
                Chassis: Catalog.Raptor,
                Module: null,
                ChassisUpgradeScore: Catalog.GetChassisUpgradeScore(Catalog.Raptor));
            var obsHighAggro = new BotObservation
            {
                Self = CreateSelf(
                    Catalog.Jackal,
                    new Vector3(0f, 0f, 285f),
                    ringClearanceAggro: SpectatorRing.ClearanceAggroThreshold * 1.5f),
                Mounted = mounted,
                VisibleDrops = new[] { chassisDropOutside },
                Match = normalMatch,
                World = world
            };
            Assert.Equal(0f, BotLoadoutHelpers.EvaluateDropUtility(in obsHighAggro, in chassisDropOutside));

            // 3. Tight ring near SafeRingEndRadius -> 0 utility even for chassis upgrade at 0 aggro
            BotMatchContext tightMatch = CreateMatchContext(safeRadius: 95f, endRadius: 85f, shrinkRate: 1.32f);
            var tightChassisDrop = chassisDropOutside with { Z = 110f };
            var obsTightRing = new BotObservation
            {
                Self = CreateSelf(Catalog.Jackal, new Vector3(0f, 0f, 80f), ringClearanceAggro: 0f),
                Mounted = mounted,
                VisibleDrops = new[] { tightChassisDrop },
                Match = tightMatch,
                World = world
            };
            Assert.Equal(0f, BotLoadoutHelpers.EvaluateDropUtility(in obsTightRing, in tightChassisDrop));

            // 4. Deep-outside drop exceeding ProjectedAggro budget -> 0 utility
            var deepDrop = chassisDropOutside with { Z = 460f };
            Assert.Equal(0f, BotLoadoutHelpers.EvaluateDropUtility(in obsLowAggro, in deepDrop));
        }

        [Fact]
        public void RingRisk_RejectsOutsideContactsAndClampsDrift()
        {
            var world = new FlatWorldQuery();
            BotMatchContext match = CreateMatchContext(
                safeRadius: 220f,
                startRadius: 560f,
                endRadius: 85f,
                shrinkRate: 1.32f,
                finalCenterX: 120f,
                finalCenterZ: -80f);

            var self = CreateSelf(Catalog.Raptor, new Vector3(match.SafeRingCenterX, 0f, match.SafeRingCenterZ));

            // Only outside gunfire ping and outside radar ghost -> FindBestContact returns false
            var outsideOnlyObs = new BotObservation
            {
                Self = self,
                GunfirePings = new[] { new BotGunfirePing(match.SafeRingCenterX + 320f, match.SafeRingCenterZ, 0.5f) },
                RadarGhosts = new[] { new BotRadarGhost(match.SafeRingCenterX, match.SafeRingCenterZ + 310f, 1.0f, false, 7, false) },
                Match = match,
                World = world
            };
            Assert.False(BotTacticalQueries.FindBestContact(in outsideOnlyObs, out _, out _, out _));

            // Outside ping + inside ping -> skips outside ping and selects inside ping
            float insideX = match.SafeRingCenterX + 50f;
            float insideZ = match.SafeRingCenterZ + 20f;
            var mixedObs = new BotObservation
            {
                Self = self,
                GunfirePings = new[]
                {
                    new BotGunfirePing(match.SafeRingCenterX + 320f, match.SafeRingCenterZ, 0.2f),
                    new BotGunfirePing(insideX, insideZ, 0.4f)
                },
                Match = match,
                World = world
            };
            Assert.True(BotTacticalQueries.FindBestContact(in mixedObs, out float cx, out float cz, out _));
            Assert.Equal(insideX, cx, 3);
            Assert.Equal(insideZ, cz, 3);

            // ClampDriftGoal pulls outside drift back inside toward the moving future centre
            float driftX = match.SafeRingCenterX + 420f;
            float driftZ = match.SafeRingCenterZ - 140f;
            float dx = driftX - self.Position.X;
            float dz = driftZ - self.Position.Z;
            float eta = MathF.Sqrt(dx * dx + dz * dz) / MathF.Max(14f, self.Chassis.MaxSpeed);
            var (fcx, fcz, fr) = RingRisk.FutureSafeDisk(in outsideOnlyObs, eta);

            RingRisk.ClampDriftGoal(in outsideOnlyObs, ref driftX, ref driftZ);
            float distFromFutureCenter = MathF.Sqrt((driftX - fcx) * (driftX - fcx) + (driftZ - fcz) * (driftZ - fcz));
            Assert.True(distFromFutureCenter <= fr - RingRisk.DefaultSafeBufferM + 1e-2f,
                $"Expected clamped drift within future safe radius ({fr - RingRisk.DefaultSafeBufferM:F2}), got {distFromFutureCenter:F2}");

            // Contender brains with an outside gunfire ping ignore it and keep Aim inside safe disk
            var utilBrain = new UtilityBrain("utl_drift", new UtilityStrategyConfig());
            utilBrain.Reset(2, 0, 0, ArenaMapKind.Desert);
            var goapBrain = new GoapBrain("goap_drift", new GoapStrategyConfig());
            goapBrain.Reset(2, 0, 0, ArenaMapKind.Desert);
            var btBrain = new BehaviorTreeBrain("bt_drift", new BehaviorTreeStrategyConfig());
            btBrain.Reset(2, 0, 0, ArenaMapKind.Desert);

            var nearEdgeSelf = CreateSelf(
                Catalog.Raptor,
                new Vector3(match.SafeRingCenterX + match.SafeRingRadius - 45f, 0f, match.SafeRingCenterZ),
                yaw: MathF.PI * 0.5f,
                ringClearanceAggro: 0f);
            var edgeOutsidePingObs = new BotObservation
            {
                Self = nearEdgeSelf,
                GunfirePings = new[] { new BotGunfirePing(match.SafeRingCenterX + match.SafeRingRadius + 80f, match.SafeRingCenterZ, 0.3f) },
                Match = match,
                World = world
            };
            BotDecision ud = utilBrain.Decide(in edgeOutsidePingObs);
            BotDecision gd = goapBrain.Decide(in edgeOutsidePingObs);
            BotDecision bd = btBrain.Decide(in edgeOutsidePingObs);
            Assert.True(ud.AimWorldX < nearEdgeSelf.Position.X, $"UtilityBrain should not chase outside ping, AimX={ud.AimWorldX:F1}");
            Assert.True(gd.AimWorldX < nearEdgeSelf.Position.X, $"GoapBrain should not chase outside ping, AimX={gd.AimWorldX:F1}");
            Assert.True(bd.AimWorldX < nearEdgeSelf.Position.X, $"BehaviorTreeBrain should not chase outside ping, AimX={bd.AimWorldX:F1}");
        }

        [Fact]
        public void RingRisk_FutureSafeDiskTracksMovingFinalCenter()
        {
            var ring = new SpectatorRing(
                seed: 77,
                count: 8,
                initialRadius: 560f,
                minRadius: 85f,
                arenaHalfExtent: 800f,
                finalCenterX: 165f,
                finalCenterZ: -110f);
            ring.UpdateSafeRadius(SpectatorRing.GraceDuration + 120f);

            float shrinkRate = (ring.StartRadius - ring.EndRadius) / SpectatorRing.ShrinkDuration;
            var match = new BotMatchContext(
                MatchTime: SpectatorRing.GraceDuration + 120f,
                Dt: 1f / 30f,
                MaxSimTime: 480f,
                MapKind: ArenaMapKind.Sion,
                ArenaHalfExtent: 800f,
                SquadSize: 1,
                SafeRingCenterX: ring.SafeCenterX,
                SafeRingCenterZ: ring.SafeCenterZ,
                SafeRingRadius: ring.SafeRadius,
                SafeRingStartRadius: ring.StartRadius,
                SafeRingEndRadius: ring.EndRadius,
                SafeRingShrinkRateMps: shrinkRate,
                GraceRemainingSec: 0f,
                DropWave: default,
                SafeRingFinalCenterX: ring.FinalCenterX,
                SafeRingFinalCenterZ: ring.FinalCenterZ);

            var obs = new BotObservation
            {
                Self = CreateSelf(),
                Match = match,
                World = new FlatWorldQuery()
            };

            foreach (float eta in new[] { 0f, 5f, 20f, 60f })
            {
                var (fx, fz, fr) = RingRisk.FutureSafeDisk(in obs, eta);
                float expectedR = MathF.Max(ring.EndRadius, ring.SafeRadius - shrinkRate * eta);
                var (ex, ez) = ring.CenterAtRadius(expectedR);
                Assert.Equal(expectedR, fr, 3);
                Assert.Equal(ex, fx, 3);
                Assert.Equal(ez, fz, 3);
            }
        }

        [Fact]
        public void RingRisk_SpectatorsAreExempt()
        {
            var match = CreateMatchContext(safeRadius: 200f, shrinkRate: 1.32f);
            var obs = new BotObservation
            {
                Self = CreateSelf(ringClearanceAggro: 50f),
                Match = match,
                World = new FlatWorldQuery(),
                Spectator = new BotSpectatorContext(
                    Tier: SpectatorTier.Patron,
                    Stance: SpectatorStance.Provoked,
                    AssignedTargetContenderId: 0,
                    HasTargetLos: true,
                    LastKnownTargetX: 350f,
                    LastKnownTargetY: 0f,
                    LastKnownTargetZ: 0f,
                    TimeSinceLastSeen: 0f,
                    PerimeterSlotX: 250f,
                    PerimeterSlotZ: 0f,
                    RingOffset: 30f)
            };

            Assert.Equal(1.5f, RingRisk.DiscountDropUtility(in obs, 400f, 0f, 1.5f, false, false));
            Assert.False(RingRisk.LeavesFutureSafeDisk(in obs, 400f, 0f));
            Assert.Equal(0f, RingRisk.ComputeEscapeUrgency(in obs, -150f));
            float gx = 400f;
            float gz = 0f;
            RingRisk.ClampDriftGoal(in obs, ref gx, ref gz);
            Assert.Equal(400f, gx);
        }

        [Fact]
        public void ArenaSession_PopulatesRingClearanceAggroAndFinalCenter()
        {
            using var session = new ArenaSession(seed: 123, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableCameraDrones: false);
            session.ForceNoSpectatorLosForTest = true;
            var spy = new SpyBrain();
            session.SetBotBrain(1, spy);
            float outX = session.State.Spectators.SafeCenterX + session.State.Spectators.SafeRadius + 150f;
            float outZ = session.State.Spectators.SafeCenterZ;
            session.SetContenderPose(1, outX, outZ, 0f);

            for (int t = 0; t < 30; t++)
            {
                session.Step();
            }

            Assert.Equal(session.State.Spectators.FinalCenterX, spy.LastSafeRingFinalCenterX, 3);
            Assert.Equal(session.State.Spectators.FinalCenterZ, spy.LastSafeRingFinalCenterZ, 3);
            Assert.True(spy.LastRingClearanceAggro > 0f, "Expected BotSelfState.RingClearanceAggro to be populated from SpectatorRing.");
        }
    }
}
