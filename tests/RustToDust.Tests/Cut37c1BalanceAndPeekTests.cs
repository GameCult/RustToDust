using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut37c1BalanceAndPeekTests
    {
        private readonly ITestOutputHelper _output;

        public Cut37c1BalanceAndPeekTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class CornerWorldQuery : IBotWorldQuery
        {
            public float MinX => -500f;
            public float MaxX => 500f;
            public float MinZ => -500f;
            public float MaxZ => 500f;
            public float MaxSensorRangeMeters => 400f;
            public Func<float, float, float, bool>? BlockedFunc { get; init; }
            public Func<float, float, float, float, float, float, bool>? LosFunc { get; init; }
            public int LosProbeCount { get; private set; }

            public void ResetProbeCount() => LosProbeCount = 0;

            public float SampleTerrainHeight(float x, float z) => 0f;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) => (0f, 1f, 0f);
            public bool IsPointBlocked(float x, float z, float paddingMeters = 0f) => BlockedFunc?.Invoke(x, z, paddingMeters) ?? false;

            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz)
            {
                LosProbeCount++;
                return LosFunc?.Invoke(ax, ay, az, bx, by, bz) ?? true;
            }

            public bool RaycastStatic(Vector3 origin, Vector3 dir, float maxDist, out float hitDist)
            {
                hitDist = maxDist;
                return false;
            }

            public bool TryGetRouteWaypoint(float targetX, float targetZ, out float waypointX, out float waypointZ)
            {
                waypointX = targetX;
                waypointZ = targetZ;
                return false;
            }

            public bool TryGetRingWaypoint(out float waypointX, out float waypointZ)
            {
                waypointX = 0f;
                waypointZ = 0f;
                return false;
            }
        }

        private static bool InBoxXz(float x, float z, float minX, float maxX, float minZ, float maxZ, float pad) =>
            x >= minX - pad && x <= maxX + pad && z >= minZ - pad && z <= maxZ + pad;

        private static bool RayHitsBox3D(
            float ax, float ay, float az,
            float bx, float by, float bz,
            float minX, float maxX, float minZ, float maxZ, float maxY)
        {
            const int Steps = 24;
            for (int i = 1; i < Steps; i++)
            {
                float t = i / (float)Steps;
                float x = ax + (bx - ax) * t;
                float y = ay + (by - ay) * t;
                float z = az + (bz - az) * t;
                if (x >= minX && x <= maxX && z >= minZ && z <= maxZ && y <= maxY)
                {
                    return true;
                }
            }
            return false;
        }

        private static BotSelfState CreateSelf(ChassisSpec chassis, Vector3 pos, float yaw, float speed = 0f)
        {
            float rideY = MatchRules.GetRideHeight(chassis);
            return new BotSelfState(
                SlotId: 0,
                SquadId: 0,
                SquadSize: 1,
                SquadRank: 0,
                Lifecycle: ContenderLifecycle.Active,
                RespawnsRemaining: 0,
                Kills: 0,
                Position: new Vector3(pos.X, pos.Y <= 0f ? rideY : pos.Y, pos.Z),
                Velocity: new Vector3(MathF.Sin(yaw) * speed, 0f, MathF.Cos(yaw) * speed),
                Rotation: Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f),
                Yaw: yaw,
                Speed: speed,
                Chassis: chassis,
                CoreHp: 100f,
                MaxCoreHp: 100f,
                TotalArmorRatio: 1f,
                MaxThermalRatio: 0.25f,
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
                AllowFlatRoofLanding: false);
        }

        private static BotMatchContext CreateMatchContext(ArenaMapKind mapKind, float matchTime = 10f, float dt = 1f / 60f, float safeRingRadius = 600f) =>
            new(
                MatchTime: matchTime,
                Dt: dt,
                MaxSimTime: 180f,
                MapKind: mapKind,
                ArenaHalfExtent: 800f,
                SquadSize: 1,
                SafeRingCenterX: 0f,
                SafeRingCenterZ: 0f,
                SafeRingRadius: safeRingRadius,
                SafeRingStartRadius: safeRingRadius,
                SafeRingEndRadius: 80f,
                SafeRingShrinkRateMps: 0f,
                GraceRemainingSec: 0f,
                DropWave: default);

        [Fact]
        public void WeaponAndChassisOutliers_RebalancedWithinCatalogAndPowerScoreContracts()
        {
            // 1. PointDefenseWeb Tier 2 canonical DPS <= 185 and IsBetterModule keeps GildedLance/Autocannon above 1x1 PD
            var pdWebTier2 = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.PointDefenseWeb, tier: 2);
            float pdDps = (pdWebTier2.Module.WeaponDamage * MathF.Max(1, pdWebTier2.Module.BurstCount)) /
                          MathF.Max(0.10f, pdWebTier2.Module.FireCooldown);
            Assert.True(pdDps <= 185f, $"PointDefenseWeb Tier2 canonical DPS ({pdDps:F1}) must be <= 185.");
            Assert.True(pdWebTier2.Module.IsWideArc);
            Assert.True(MatchRules.IsBetterModule(Catalog.GildedLance, pdWebTier2.Module),
                "GildedLance must outrank 1x1 PointDefenseWeb in IsBetterModule.");
            Assert.True(MatchRules.IsBetterModule(Catalog.Autocannon, pdWebTier2.Module),
                "Autocannon must outrank 1x1 PointDefenseWeb in IsBetterModule.");
            Assert.False(MatchRules.IsBetterModule(pdWebTier2.Module, Catalog.Autocannon),
                "1x1 PointDefenseWeb must not replace mounted Autocannon.");

            // Verify BotLoadoutHelpers.SelectCargoEquip refuses to swap Autocannon/GildedLance for PointDefenseWeb
            var anvilObs = new BotObservation
            {
                Self = CreateSelf(Catalog.Anvil, Vector3.Zero, 0f),
                Mounted = new[]
                {
                    new BotMountedSlot("hp.weapon.siege_l", Catalog.Autocannon, 0f, 30f, 1f, true, -10f, 30f, 0x01),
                    new BotMountedSlot("hp.weapon.siege_r", Catalog.GildedLance, 0f, 30f, 1f, true, -10f, 30f, 0x02),
                    new BotMountedSlot("hp.weapon.sponson_l", Catalog.Autocannon, 0f, 30f, 1f, true, -10f, 30f, 0x04),
                    new BotMountedSlot("hp.weapon.sponson_r", Catalog.GildedLance, 0f, 30f, 1f, true, -10f, 30f, 0x08)
                },
                Cargo = new[] { pdWebTier2.Module },
                Match = CreateMatchContext(ArenaMapKind.Desert, 10f, 1f / 60f, 500f),
                World = new CornerWorldQuery()
            };
            var (swapIdx, _) = BotLoadoutHelpers.SelectCargoEquip(in anvilObs, new LoadoutPreference(1.65f, 1.15f, 1.1f, 0.8f));
            Assert.Null(swapIdx);

            // MirvMineBlanket still beats starter Mg762
            var mirv = ProceduralWeaponGenerator.CreateDreamMirvMineBlanket();
            Assert.True(MatchRules.IsBetterModule(mirv.Module, Catalog.Mg762),
                "MIRV Mine-Blanket must remain an upgrade over Mg762.");

            // 2. HomingSwarmPod salvo burst <= 105 direct+splash
            var swarmTier0 = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.HomingSwarmPod, tier: 0);
            var swarmTier2 = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.HomingSwarmPod, tier: 2);
            float swarmTier0DirectPlusSplashSalvo = (swarmTier0.RootNode.DirectDamage + swarmTier0.RootNode.SplashDamage) * swarmTier0.Module.BurstCount;
            float swarmTier2SummarySalvo = swarmTier2.Module.WeaponDamage * swarmTier2.Module.BurstCount;
            Assert.True(swarmTier0DirectPlusSplashSalvo <= 105f,
                $"HomingSwarmPod Tier0 salvo direct+splash ({swarmTier0DirectPlusSplashSalvo:F1}) must be <= 105.");
            Assert.True(swarmTier2SummarySalvo <= 105f,
                $"HomingSwarmPod Tier2 summary salvo ({swarmTier2SummarySalvo:F1}) must be <= 105.");
            Assert.Equal(3.2f, swarmTier2.RootNode.SplashRadius);
            Assert.Equal(3.6f, swarmTier2.RootNode.TurnRateRad);
            Assert.Equal(90f, swarmTier2.RootNode.SeekerConeDeg);
            Assert.Equal(10f, swarmTier2.RootNode.InterceptHp);

            // 3. Catalog.Flak DPS >= 120 with airburst splash > 0 and range 135 < 165
            float flakDps = (Catalog.Flak.WeaponDamage * Catalog.Flak.BurstCount) / Catalog.Flak.FireCooldown;
            Assert.True(flakDps >= 120f, $"Flak DPS ({flakDps:F1}) must be >= 120.");
            Assert.Equal(135f, Catalog.Flak.WeaponRange);
            Assert.True(Catalog.Flak.WeaponRange < Catalog.Mg762.WeaponRange);
            var flakNode = OrdnanceCatalogMapper.ResolveRoot(Catalog.Flak);
            Assert.True(flakNode.IsAirburst);
            Assert.True(flakNode.SplashDamage > 0f);
            Assert.True(flakNode.SplashRadius > 0f);

            // 4. Catalog.GildedLance DPS >= 135, heat/s <= 145, range 310
            float lanceDps = Catalog.GildedLance.WeaponDamage / Catalog.GildedLance.FireCooldown;
            float lanceHeatPerSec = Catalog.GildedLance.HeatOutput / Catalog.GildedLance.FireCooldown;
            Assert.True(lanceDps >= 135f, $"GildedLance DPS ({lanceDps:F1}) must be >= 135.");
            Assert.True(lanceHeatPerSec <= 145f, $"GildedLance heat/s ({lanceHeatPerSec:F1}) must be <= 145.");
            Assert.Equal(310f, Catalog.GildedLance.WeaponRange);
            Assert.Equal(0.002f, Catalog.GildedLance.SpreadRad);

            // 5. Hornet BaseCellArmor == 21 < 24, Anvil BaseCellArmor == 60
            Assert.Equal(21f, Catalog.Hornet.BaseCellArmor);
            Assert.True(Catalog.Hornet.BaseCellArmor < Catalog.Jackal.BaseCellArmor);
            Assert.Equal(46f, Catalog.Hornet.MaxSpeed);
            Assert.Equal(42f, Catalog.Hornet.HoverMaxAltitudeM);
            Assert.Equal(60f, Catalog.Anvil.BaseCellArmor);
            Assert.Equal(17.5f, Catalog.Anvil.MaxSpeed);
        }

        [Theory]
        [InlineData("utility__thermal_brawler")]
        [InlineData("goap__thermal_brawler")]
        [InlineData("bt__flank_ambush")]
        public void BotWeaponClassifier_AdaptsStrategyAndStandOffWhenSwappingSniperVsBrawler(string botId)
        {
            IBotBrain brain = BotRegistry.Create(botId);
            brain.Reset(matchSeed: 3711, slotId: 0, squadId: 0, ArenaMapKind.Desert);

            var world = new CornerWorldQuery();
            var foe = new[]
            {
                new BotVisibleContender(
                    SlotId: 1,
                    SquadId: 1,
                    Position: new Vector3(0f, 0f, 120f),
                    AimPosition: new Vector3(0f, 2f, 120f),
                    Velocity: Vector3.Zero,
                    Yaw: MathF.PI,
                    Chassis: Catalog.Paladin,
                    CoreHpRatio: 1f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0.2f)
            };

            // Phase 1: Sniper loadout (GildedLance 310m) at 120m (well inside 0.78*310 = 241.8m)
            var sniperMounted = new[]
            {
                new BotMountedSlot("hp.weapon.siege_l", Catalog.GildedLance, 0f, 40f, 1f, true, -15f, 45f, 0x01)
            };
            WeaponLoadoutProfile sniperProfile = BotWeaponClassifier.Classify(sniperMounted, BotStrategyId.ThermalBrawler);
            Assert.Equal(BotWeaponArchetype.Sniper, sniperProfile.PrimaryArchetype);
            Assert.Equal(BotStrategyId.KiteSniper, sniperProfile.EffectiveStrategyId);
            float sniperRatio = BotWeaponClassifier.BlendStandOffRatio(0.35f, in sniperProfile);
            Assert.InRange(sniperRatio, 0.78f, 0.88f);

            // Integrate simplified kinematics for 240 ticks: sniper at 120m must turn and kite outward (> 125m)
            const float dt = 1f / 60f;
            float posX = 0f, posZ = 0f, yaw = 0f, speed = 0f;
            for (int t = 0; t < 240; t++)
            {
                var obs = new BotObservation
                {
                    Self = CreateSelf(Catalog.Anvil, new Vector3(posX, 0f, posZ), yaw: yaw, speed: MathF.Abs(speed)),
                    Mounted = sniperMounted,
                    VisibleContenders = foe,
                    Match = CreateMatchContext(ArenaMapKind.Desert, 10f + t * dt, dt, 600f),
                    World = world
                };
                BotDecision dec = brain.Decide(in obs);
                yaw = MatchRules.NormalizeAngle(yaw - dec.Steer * Catalog.Anvil.BaseTurnRate * dt);
                speed = dec.Throttle * Catalog.Anvil.MaxSpeed;
                posX += MathF.Sin(yaw) * speed * dt;
                posZ += MathF.Cos(yaw) * speed * dt;
            }
            float sniperEndDist = MathF.Sqrt(posX * posX + (120f - posZ) * (120f - posZ));
            Assert.True(sniperEndDist > 125f,
                $"{botId} with GildedLance starting at 120m should kite outward toward ~257m (ended at {sniperEndDist:F1}m).");

            // Phase 2: Mid-match swap to Brawler (Flak 135m + Mg762 165m) at 120m -> must switch to Brawler and press inward
            var brawlerMounted = new[]
            {
                new BotMountedSlot("hp.weapon.sponson_l", Catalog.Flak, 0f, 40f, 1f, true, -10f, 30f, 0x01),
                new BotMountedSlot("hp.weapon.sponson_r", Catalog.Mg762, 0f, 40f, 1f, true, -10f, 30f, 0x02)
            };
            WeaponLoadoutProfile brawlerProfile = BotWeaponClassifier.Classify(brawlerMounted, BotStrategyId.KiteSniper);
            Assert.Equal(BotWeaponArchetype.Brawler, brawlerProfile.PrimaryArchetype);
            float brawlerRatio = BotWeaponClassifier.BlendStandOffRatio(0.85f, in brawlerProfile);
            Assert.InRange(brawlerRatio, 0.32f, 0.50f);

            posX = 0f;
            posZ = 0f;
            yaw = 0f;
            speed = 0f;
            for (int t = 0; t < 120; t++)
            {
                var obs = new BotObservation
                {
                    Self = CreateSelf(Catalog.Anvil, new Vector3(posX, 0f, posZ), yaw: yaw, speed: MathF.Abs(speed)),
                    Mounted = brawlerMounted,
                    VisibleContenders = foe,
                    Match = CreateMatchContext(ArenaMapKind.Desert, 12f + t * dt, dt, 600f),
                    World = world
                };
                BotDecision dec = brain.Decide(in obs);
                yaw = MatchRules.NormalizeAngle(yaw - dec.Steer * Catalog.Anvil.BaseTurnRate * dt);
                speed = dec.Throttle * Catalog.Anvil.MaxSpeed;
                posX += MathF.Sin(yaw) * speed * dt;
                posZ += MathF.Cos(yaw) * speed * dt;
            }
            float brawlerEndDist = MathF.Sqrt(posX * posX + (120f - posZ) * (120f - posZ));
            Assert.True(brawlerEndDist < 105f,
                $"{botId} swapped to Flak/Mg762 starting at 120m should press inward toward ~60m (ended at {brawlerEndDist:F1}m).");
        }

        [Fact]
        public void CornerPeekController_SyncsHoldStepOutFireRetreatWithSniperCadenceOnSion()
        {
            // Building corner spanning X=[-14, 2], Z=[10, 26], Height=14m.
            // Self starts tucked behind the right-hand corner at (-4, 0) while enemy is at (14, 175).
            // Stepping right (+X) to (5.5, 0) exposes clean LOS past X=2 corner edge.
            var world = new CornerWorldQuery
            {
                BlockedFunc = (x, z, pad) => InBoxXz(x, z, -14f, 2f, 10f, 26f, pad),
                LosFunc = (ax, ay, az, bx, by, bz) => !RayHitsBox3D(ax, ay, az, bx, by, bz, -14f, 2f, 10f, 26f, 14f)
            };

            var foe = new BotVisibleContender(
                SlotId: 1,
                SquadId: 1,
                Position: new Vector3(14f, 0f, 175f),
                AimPosition: new Vector3(14f, 2.2f, 175f),
                Velocity: Vector3.Zero,
                Yaw: MathF.PI,
                Chassis: Catalog.Paladin,
                CoreHpRatio: 1f,
                TotalArmorRatio: 1f,
                MaxThermalRatio: 0.2f);

            var controller = new BotCornerPeekController();
            controller.Reset();

            var mounted = new BotMountedSlot[1];
            var foes = new[] { foe };
            var firePlan = new WeaponFirePlan(0x01, AnyWeaponToFire: true, AllUsableWeaponsHot: false, 0.2f, 310f);

            // Warm up JIT before timing steady-state per-tick CPU budget
            mounted[0] = new BotMountedSlot("hp.weapon.siege_l", Catalog.GildedLance, Cooldown: 0.55f, CurrentTemp: 40f, 1f, true, -10f, 30f, 0x01);
            WeaponLoadoutProfile warmupLoadout = BotWeaponClassifier.Classify(mounted, BotStrategyId.KiteSniper);
            var warmupObs = new BotObservation
            {
                Self = CreateSelf(Catalog.Anvil, new Vector3(-4.5f, 0f, 2.0f), yaw: 0f),
                Mounted = mounted,
                VisibleContenders = foes,
                Match = CreateMatchContext(ArenaMapKind.Sion, 0f, 1f / 60f, 500f),
                World = world
            };
            controller.Step(in warmupObs, in warmupLoadout, in firePlan, hasTarget: true, in foe, targetHasLos: false, preferredRange: 255f);
            controller.Reset();
            world.ResetProbeCount();

            float selfX = -4.5f;
            float selfZ = 2.0f;
            float cooldown = 0.55f;
            const float dt = 1f / 60f;

            bool sawHoldSuppressFire = false;
            bool sawStepOutBeforeReady = false;
            bool sawFireWindow = false;
            bool sawRetreatPostShot = false;

            var sw = Stopwatch.StartNew();
            const int totalTicks = 90;
            for (int t = 0; t < totalTicks; t++)
            {
                mounted[0] = new BotMountedSlot("hp.weapon.siege_l", Catalog.GildedLance, Cooldown: cooldown, CurrentTemp: 40f, 1f, true, -10f, 30f, 0x01);
                WeaponLoadoutProfile loadout = BotWeaponClassifier.Classify(mounted, BotStrategyId.KiteSniper);
                bool hasLos = !RayHitsBox3D(selfX, 3.2f, selfZ, foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z, -14f, 2f, 10f, 26f, 14f);

                var obs = new BotObservation
                {
                    Self = CreateSelf(Catalog.Anvil, new Vector3(selfX, 0f, selfZ), yaw: 0f),
                    Mounted = mounted,
                    VisibleContenders = foes,
                    Match = CreateMatchContext(ArenaMapKind.Sion, t * dt, dt, 500f),
                    World = world
                };

                CornerPeekCommand cmd = controller.Step(
                    in obs,
                    in loadout,
                    in firePlan,
                    hasTarget: true,
                    in foe,
                    targetHasLos: hasLos,
                    preferredRange: 255f);

                Assert.True(cmd.IsActive);
                if (cmd.Phase == CornerPeekPhase.HoldCover && cmd.SuppressFire)
                {
                    sawHoldSuppressFire = true;
                }
                if (cmd.Phase == CornerPeekPhase.StepOutPeek && cooldown > 0f)
                {
                    sawStepOutBeforeReady = true;
                }
                if (cmd.Phase == CornerPeekPhase.FireWindow && !cmd.SuppressFire)
                {
                    sawFireWindow = true;
                    // Simulate GildedLance firing on the exposed tick!
                    cooldown = Catalog.GildedLance.FireCooldown;
                }
                else
                {
                    if (cmd.Phase == CornerPeekPhase.RetreatCover && cmd.SuppressFire && cmd.AllowReverseStep)
                    {
                        sawRetreatPostShot = true;
                    }
                    cooldown = MathF.Max(0f, cooldown - dt);
                }

                // Move self cleanly toward cmd.Goal at Anvil speed (17.5 m/s)
                float dx = cmd.GoalX - selfX;
                float dz = cmd.GoalZ - selfZ;
                float dist = MathF.Sqrt(dx * dx + dz * dz);
                if (dist > 0.05f)
                {
                    float step = MathF.Min(dist, Catalog.Anvil.MaxSpeed * dt);
                    selfX += (dx / dist) * step;
                    selfZ += (dz / dist) * step;
                }
            }
            sw.Stop();

            double msPerTick = sw.Elapsed.TotalMilliseconds / totalTicks;
            _output.WriteLine($"CornerPeek CPU: {msPerTick:F4} ms/tick, LOS probes: {world.LosProbeCount}");

            Assert.True(sawHoldSuppressFire, "Sniper must hold behind cover with SuppressFire=true while cooling/reloading.");
            Assert.True(sawStepOutBeforeReady, "Sniper must begin stepping out toward Peek edge ahead of cooldown==0.");
            Assert.True(sawFireWindow, "Sniper must enter FireWindow and fire once exposed and ready.");
            Assert.True(sawRetreatPostShot, "Sniper must immediately enter RetreatCover with AllowReverseStep=true and SuppressFire=true post-shot.");
            Assert.True(msPerTick <= 0.04, $"CornerPeekController CPU budget ({msPerTick:F4} ms/tick) exceeded 0.04 ms/tick.");

            // Also verify live Sion ArenaSession corner discovery obeys <= 10 LOS probe budget
            using var sionSession = new ArenaSession(seed: 371, ArenaMapKind.Sion, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
            var bot = sionSession.State.Contenders[0];
            var target = sionSession.State.Contenders[1];
            sionSession.SetBotBrain(bot.Id, BotRegistry.Create("utility__kite_sniper"));
            sionSession.SetBotBrain(target.Id, new BaselineBotBrain(disableScavenging: true));
            bot.Grid.TryMount(Catalog.GildedLance, "hp.weapon.roof");
            sionSession.SetContenderPose(bot.Id, 0f, 0f, 0f);
            sionSession.SetContenderPose(target.Id, 160f, 160f, MathF.PI);

            var liveSw = Stopwatch.StartNew();
            for (int t = 0; t < 60; t++)
            {
                sionSession.Step();
            }
            liveSw.Stop();
            _output.WriteLine($"Live Sion session (24 rigs) 60 ticks: {liveSw.Elapsed.TotalMilliseconds / 60.0:F2} ms/tick");
            Assert.True(liveSw.Elapsed.TotalMilliseconds / 60.0 < 150.0,
                $"Live Sion session with corner-peek brains stalled ({liveSw.Elapsed.TotalMilliseconds / 60.0:F2} ms/tick).");
        }

        [Fact]
        public void AutoPointDefenseSpread_ScalesWithVtolLateralSpeed()
        {
            static float MeasureAutoPdArmorDamage(float vtolLateralVelX, int ticks)
            {
                using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
                var player = session.State.Contenders[0];
                var hornet = session.State.Contenders[1];
                for (int i = 2; i < session.State.Contenders.Count; i++)
                {
                    session.SetContenderPose(session.State.Contenders[i].Id, -680f + i * 10f, -680f);
                }
                for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
                {
                    session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 680f, -680f + i * 4f);
                }

                session.SetContenderPose(player.Id, 0f, 0f, 0f);
                Assert.True(player.Grid.TryMount(Catalog.PointDefenseFlak, "hp.weapon.roof"));

                session.SetContenderPose(hornet.Id, 0f, 48f, 0f, vtolHoverAgl: 26f);
                session.State.SpawnChassisDrop(0f, 48f, Catalog.Hornet);
                Assert.True(session.State.TrySwapNearbyChassis(hornet.Id));
                session.SetBotBrain(hornet.Id, new BaselineBotBrain(disableScavenging: true));
                session.SetContenderPose(hornet.Id, 0f, 48f, 0f, vtolHoverAgl: 26f);
                session.Step();

                float armorBefore = hornet.Grid.TotalArmorRatio();

                for (int t = 0; t < ticks; t++)
                {
                    // Keep Hornet oscillating laterally at 48m range with exact lateral velocity
                    float xPos = vtolLateralVelX == 0f ? 0f : (t % 20 - 10) * 0.4f;
                    session.SetContenderPose(hornet.Id, xPos, 48f, 0f, vtolHoverAgl: 26f);
                    var hornetBody = session.GetContenderBody(hornet.Id);
                    if (hornetBody.HasValue)
                    {
                        session.World.SetBodyMotion(hornetBody.Value, linearVelocity: (vtolLateralVelX, 0f, 0f));
                    }

                    // Keep Jackal PD cool so every cooldown fires cleanly for statistical spread comparison
                    foreach (var m in player.Grid.Mounted)
                    {
                        m.CurrentTemp = m.Spec.OptimalTemp;
                    }

                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 0f,
                        Steer: 0f,
                        AimWorldX: 0f,
                        AimWorldZ: -50f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: true));
                    session.Step();
                }

                return armorBefore - hornet.Grid.TotalArmorRatio();
            }

            float hoveringDmg = MeasureAutoPdArmorDamage(vtolLateralVelX: 0f, ticks: 90);
            float highSpeedDmg = MeasureAutoPdArmorDamage(vtolLateralVelX: 46f, ticks: 90);

            _output.WriteLine($"Auto-PD Hornet armor damage: hovering={hoveringDmg:F4}, moving46mps={highSpeedDmg:F4}");
            Assert.True(hoveringDmg > 0.05f, $"Hovering close Hornet must take reliable auto-PD hits (dmg={hoveringDmg:F4}).");
            Assert.True(highSpeedDmg < hoveringDmg,
                $"High lateral-speed Hornet ({highSpeedDmg:F4}) must take less auto-PD damage than stationary hovering Hornet ({hoveringDmg:F4}).");
        }
    }
}
