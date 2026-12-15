using System;
using System.Collections.Generic;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Core.Navigation;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;
using Ymir.Box3D;

namespace RustToDust.Tests
{
    public sealed class SionNavigableTrapAuditTests
    {
        private readonly ITestOutputHelper _output;

        private const ulong TestStaticBoxStableIdBase = 10UL;

        public SionNavigableTrapAuditTests(ITestOutputHelper output)
        {
            _output = output;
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

        private static (Box3DSoaWorld World, Box3DSoaBodyHandle Body, ContenderState Contender, WalkerState? Walker)
            SpawnContenderOnSyntheticWorld(
                ChassisSpec spec,
                in (TerrainField Terrain, float[] Heights, int GridRes, float CellSize, float MinY, float MaxY) syn,
                float startX,
                float startZ,
                float yawRad = 0f,
                float extraSpawnY = 0.02f)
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
            var c = new ContenderState(0, "TestPilot", isHuman: true, grid, startX, startZ, yawRad)
            {
                Lifecycle = ContenderLifecycle.Active
            };
            Quaternion q0 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRad);
            float groundY = syn.Terrain.SampleHeight(startX, startZ);

            Box3DSoaBodyHandle body;
            WalkerState? ws = null;
            if (spec.IsWalker)
            {
                WalkerLocomotion.GetWalkerCapsuleParams(spec, out float capR, out float capHalfL);
                float density = WalkerLocomotion.GetWalkerCapsuleDensity(spec, capR, capHalfL);
                float spawnY = groundY + capR + capHalfL + extraSpawnY;
                body = world.AddCapsule(
                    ArenaSession.ContenderStableIdBase,
                    (startX, spawnY, startZ),
                    capR,
                    capHalfL,
                    density,
                    (q0.X, q0.Y, q0.Z, q0.W),
                    friction: 0.0f,
                    restitution: 0.0f,
                    flags: Box3DSoaBodyFlags.LockAngularX
                         | Box3DSoaBodyFlags.LockAngularZ
                         | Box3DSoaBodyFlags.DisableContactRecycling);
                ws = new WalkerState(spec);
                ws.InitializePose(new Vector3(startX, spawnY, startZ), q0, world.View.Mass[body.Lane], syn.Terrain, world, body.Lane);
                c.Y = spawnY;
            }
            else
            {
                float physHalfH = spec.HalfHeight;
                float volume = 8f * spec.HalfWidth * physHalfH * spec.HalfLength;
                float density = spec.MassKg / MathF.Max(0.1f, volume);
                float spawnY = groundY + physHalfH + extraSpawnY;
                body = world.AddBox(
                    ArenaSession.ContenderStableIdBase,
                    (startX, spawnY, startZ),
                    (spec.HalfWidth, physHalfH, spec.HalfLength),
                    density,
                    (q0.X, q0.Y, q0.Z, q0.W),
                    friction: 0.2f,
                    restitution: 0.05f);
                c.Y = spawnY;
            }
            c.CurrRotX = q0.X;
            c.CurrRotY = q0.Y;
            c.CurrRotZ = q0.Z;
            c.CurrRotW = q0.W;
            c.SnapPreviousPose();
            return (world, body, c, ws);
        }

        private static float GetEngineTemp(ChassisGrid grid)
        {
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                if (grid.Mounted[i].Spec.Kind == HardpointKind.Engine)
                {
                    return grid.Mounted[i].CurrentTemp;
                }
            }
            throw new InvalidOperationException($"No engine mounted on {grid.Spec.Id}");
        }

        private static void StepSyntheticContender(
            MatchState dummyState,
            ContenderState c,
            Box3DSoaWorld world,
            Box3DSoaBodyHandle body,
            TerrainField terrain,
            WalkerState? ws,
            in PlayerInput input,
            bool injectHeat = true)
        {
            MatchRules.ApplyHumanInput(dummyState, c.Id, input);
            ArenaSession.StepContenderPhysicsDrive(
                c, world, body, terrain, ArenaMapKind.Sion, ws, ArenaSession.FixedDt, injectEngineHeat: injectHeat);
            world.Step(ArenaSession.FixedDt, 1);
            if (c.Grid.Spec.IsWalker && ws is not null)
            {
                WalkerLocomotion.PostStepWalker(
                    ws, c.Grid, terrain, world, body, world.View.Mass[body.Lane], ArenaSession.FixedDt);
            }
            ArenaSession.SyncContenderPoseFromLane(c, world.View, body.Lane, ws);
            if (injectHeat)
            {
                c.Grid.StepHeat(ArenaSession.FixedDt);
                c.MaxThermalRatio = c.Grid.ComputeMaxThermalRatio();
            }
        }

        private static MatchState WrapSingleContenderState(ContenderState c, TerrainField terrain)
        {
            var state = new MatchState(seed: 1, ArenaMapKind.Desert, skipInitialDrop: true);
            state.Contenders[0] = c;
            return state;
        }

        [Fact]
        public void ContenderScramble_SpaceBrakeConflictResolution_AndHandbrakePreservation()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            session.SetContenderPose(player.Id, 0f, -60f, 0f);

            // 1. Accelerate to ~15 m/s on flat ground
            for (int t = 0; t < 90; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f, Steer: 0f, AimWorldX: 0f, AimWorldZ: 100f,
                    Fire: false, InteractPickup: false, Brake: false, VerticalThrottle: 0f));
                session.Step();
            }
            float cruiseSpeed = player.Speed;
            Assert.True(cruiseSpeed > 12f, $"Expected cruise speed > 12 m/s, got {cruiseSpeed:F2}");

            // 2. Holding [Space] ALONE (VerticalThrottle=1, Throttle=0, Steer=0, Brake=true) MUST brake cleanly (NOT scramble)
            for (int t = 0; t < 45; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 0f, Steer: 0f, AimWorldX: 0f, AimWorldZ: 100f,
                    Fire: false, InteractPickup: false, Brake: true, VerticalThrottle: 1f));
                session.Step();
                Assert.True(player.BrakeCmd, "Space alone must retain BrakeCmd=true");
                Assert.False(player.IsScrambling, "Space alone without WASD must never engage scramble");
            }
            Assert.True(player.Speed < cruiseSpeed * 0.45f,
                $"Expected handbrake to decay speed rapidly from {cruiseSpeed:F2} m/s, got {player.Speed:F2} m/s");

            // 3. Holding [Space]+W (VerticalThrottle=1, Throttle=1, Brake=true) MUST override BrakeCmd=false and engage scramble!
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 1f, Steer: 0f, AimWorldX: 0f, AimWorldZ: 100f,
                Fire: false, InteractPickup: false, Brake: true, VerticalThrottle: 1f));
            session.Step();
            Assert.False(player.BrakeCmd, "[Space]+W must override BrakeCmd=false on ground mechs");
            Assert.True(player.IsScrambling, "[Space]+W on grounded non-VTOL must engage IsScrambling");

            // 4. Holding [Shift]+W (VerticalThrottle=0, Throttle=1, Brake=true) MUST still brake normally
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 1f, Steer: 0f, AimWorldX: 0f, AimWorldZ: 100f,
                Fire: false, InteractPickup: false, Brake: true, VerticalThrottle: 0f));
            session.Step();
            Assert.True(player.BrakeCmd, "[Shift]+W without VerticalThrottle must keep BrakeCmd=true");
            Assert.False(player.IsScrambling);

            // 5. VTOL (Hornet) holding VerticalThrottle=1 + Throttle=1 must NEVER engage ground scramble
            Assert.False(ContenderScramble.IsScrambleCommanded(Catalog.Hornet, 1f, 1f, 0f));
        }

        [Theory]
        [InlineData("spectre")]
        [InlineData("jackal")]
        [InlineData("mule")]
        [InlineData("ironclad")]
        [InlineData("anvil")]
        public void Scramble_Synthetic1Point8mVTrenchWithGrazingWall_StallsNormally_ClimbsContinuouslyWithRealHeat(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));

            // 1.8m deep ditch: flat bottom y=0 for z <= 0, 52 deg exit bank from z=0..1.40m (y=0..1.80m), flat upper deck y=1.80m for z >= 1.40m
            const float bankRise = 1.80f;
            const float bankRun = 1.40f; // atan(1.80 / 1.40) = 52.1 deg (> 45 deg walker & > 38.7 deg wheeled/tracked, < 58 deg scramble!)
            var syn = BuildSyntheticHeightmap(120f, 241, (_, z) =>
            {
                if (z <= 0f) return 0f;
                if (z >= bankRun) return bankRise;
                return bankRise * (z / bankRun);
            });

            // Measure baseline flat-ground normal cruise engine heat delta over 180 ticks for comparison
            float normalHeatDelta;
            {
                var flat = BuildSyntheticHeightmap(120f, 121, (_, _) => 0f);
                var (fw, fb, fc, fws) = SpawnContenderOnSyntheticWorld(spec, flat, 0f, -20f, 0f);
                using (fw)
                {
                    var state = WrapSingleContenderState(fc, flat.Terrain);
                    float t0 = GetEngineTemp(fc.Grid);
                    for (int t = 0; t < 180; t++)
                    {
                        StepSyntheticContender(state, fc, fw, fb, flat.Terrain, fws,
                            new PlayerInput(1f, 0f, 0f, 50f, false, false, false, VerticalThrottle: 0f));
                    }
                    normalHeatDelta = GetEngineTemp(fc.Grid) - t0;
                }
            }

            // Spawn inside ditch facing +Z with a lateral vertical building wall grazing within 0.05m of +X flank!
            float startZ = -(spec.HalfLength + 0.60f);
            float halfWidthEff = spec.IsWalker ? Math.Clamp(MathF.Min(spec.HalfWidth, spec.HalfLength) * 0.65f, 0.55f, 2.60f) : spec.HalfWidth;
            var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(spec, syn, 0f, startZ, yawRad: 0f);
            using (world)
            {
                // Lateral building facade grazing +X flank at +0.06m clearance
                world.AddStaticBox(
                    TestStaticBoxStableIdBase + 10UL,
                    (halfWidthEff + 0.06f + 2.0f, 5.0f, 0f),
                    (2.0f, 6.0f, 18.0f),
                    friction: 0.10f,
                    restitution: 0.0f);

                var state = WrapSingleContenderState(c, syn.Terrain);

                // Phase A (Mutation check): Normal drive (VerticalThrottle=0) MUST stall inside the 52 deg ditch
                for (int t = 0; t < 180; t++)
                {
                    StepSyntheticContender(state, c, world, body, syn.Terrain, ws,
                        new PlayerInput(1f, 0f, 0f, 50f, false, false, false, VerticalThrottle: 0f));
                }
                float expectedBottomY = spec.IsWalker ? WalkerLocomotion.GetRideHeight(spec) : spec.HalfHeight;
                float upperTargetY = bankRise + expectedBottomY - 0.25f;
                Assert.True(c.Y < upperTargetY,
                    $"{chassisId}: mutation check failed — climbed 52 deg bank WITHOUT scramble! Y={c.Y:F2} >= {upperTargetY:F2}, Z={c.Z:F2}");

                // Phase B (Scramble extraction): Hold [Space]+W (VerticalThrottle=1, Throttle=1, Brake=true!)
                float tempBeforeScramble = GetEngineTemp(c.Grid);
                float maxTickDisp = 0f;
                float maxScrambleSpeed = 0f;
                int scrambleTicks = 0;
                float tempAfter180 = tempBeforeScramble;
                bool escaped = false;

                for (int t = 1; t <= 420; t++)
                {
                    Vector3 prevPos = new(c.X, c.Y, c.Z);
                    StepSyntheticContender(state, c, world, body, syn.Terrain, ws,
                        new PlayerInput(1f, 0f, 0f, 50f, false, false, Brake: true, VerticalThrottle: 1f));

                    Assert.False(c.BrakeCmd, $"{chassisId}: BrakeCmd must be overridden false during [Space]+W scramble");
                    if (c.IsScrambling)
                    {
                        scrambleTicks++;
                        float tickDisp = Vector3.Distance(prevPos, new Vector3(c.X, c.Y, c.Z));
                        if (tickDisp > maxTickDisp) maxTickDisp = tickDisp;
                        if (c.Speed > maxScrambleSpeed) maxScrambleSpeed = c.Speed;
                    }
                    if (t == 180)
                    {
                        tempAfter180 = GetEngineTemp(c.Grid);
                    }
                    if (c.Y >= upperTargetY && c.Z >= bankRun + 0.5f)
                    {
                        escaped = true;
                        if (t >= 180) break;
                    }
                }

                float scrambleHeatDelta = tempAfter180 - tempBeforeScramble;
                _output.WriteLine(
                    $"{chassisId} 1.8m/52deg ditch+wall: escaped={escaped}, Y={c.Y:F2} (target>={upperTargetY:F2}), Z={c.Z:F2}, " +
                    $"scrambleTicks={scrambleTicks}, maxSpd={maxScrambleSpeed:F2} m/s, maxTickDisp={maxTickDisp:F4} m, " +
                    $"heatDelta3s={scrambleHeatDelta:F1}C vs normal={normalHeatDelta:F1}C");

                Assert.True(escaped, $"{chassisId} failed to climb out of 1.8m/52deg ditch under Low-Gear Scramble (Y={c.Y:F2}, Z={c.Z:F2})");
                Assert.True(scrambleTicks >= 60, $"{chassisId} expected sustained scramble ticks, got {scrambleTicks}");
                Assert.True(maxTickDisp <= 0.065f, $"{chassisId} teleported during scramble: maxTickDisp={maxTickDisp:F4}m > 0.065m");
                Assert.True(maxScrambleSpeed <= 2.55f, $"{chassisId} exceeded scramble speed cap: {maxScrambleSpeed:F2} m/s > 2.55 m/s");
                Assert.True(scrambleHeatDelta > normalHeatDelta + 4.0f,
                    $"{chassisId} expected elevated scramble engine heat ({scrambleHeatDelta:F1}C) > normal ({normalHeatDelta:F1}C) + 4C");
            }
        }

        [Fact]
        public void Scramble_WalkerDiscrete2Point1mRetainingLedge_ContinuousZeroTeleportHoist()
        {
            var spec = Catalog.Spectre; // HalfHeight=4.495m, maxScrambleReach=2.34m
            var flat = BuildSyntheticHeightmap(120f, 121, (_, _) => 0f);
            var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(spec, flat, 0f, -3.6f, yawRad: 0f);
            Assert.NotNull(ws);
            using (world)
            {
                // 2.1m tall vertical retaining ledge with a wide flat walkable top shelf starting at z = 0
                world.AddStaticBox(
                    TestStaticBoxStableIdBase + 20UL,
                    (0f, 1.05f, 10.0f),
                    (12.0f, 1.05f, 10.0f),
                    friction: 0.25f,
                    restitution: 0.0f);

                var state = WrapSingleContenderState(c, flat.Terrain);
                float startY = c.Y;

                // Normal drive stalls against the 2.1m vertical retaining wall
                for (int t = 0; t < 120; t++)
                {
                    StepSyntheticContender(state, c, world, body, flat.Terrain, ws,
                        new PlayerInput(1f, 0f, 0f, 50f, false, false, false, VerticalThrottle: 0f));
                }
                Assert.True(c.Y < startY + 0.50f, $"Spectre climbed 2.1m wall without scramble: Y={c.Y:F2} vs start={startY:F2}");

                // Scramble latches continuous hoist (NOT 1-tick teleport!) and lands on top shelf (y = 2.1m + rideH)
                int hoistTicks = 0;
                float maxTickDy = 0f;
                bool landedOnTop = false;
                float targetTopY = 2.10f + WalkerLocomotion.GetRideHeight(spec) - 0.15f;

                for (int t = 1; t <= 300; t++)
                {
                    float prevY = c.Y;
                    StepSyntheticContender(state, c, world, body, flat.Terrain, ws,
                        new PlayerInput(1f, 0f, 0f, 50f, false, false, Brake: true, VerticalThrottle: 1f));
                    float dy = MathF.Abs(c.Y - prevY);
                    if (dy > maxTickDy) maxTickDy = dy;
                    if (ws!.IsScrambleClimbing) hoistTicks++;
                    if (c.Y >= targetTopY && c.Z >= 1.2f)
                    {
                        landedOnTop = true;
                        break;
                    }
                }

                _output.WriteLine($"Spectre 2.1m ledge: landed={landedOnTop}, Y={c.Y:F2} (target>={targetTopY:F2}), Z={c.Z:F2}, hoistTicks={hoistTicks}, maxTickDy={maxTickDy:F4}m");
                Assert.True(landedOnTop, $"Spectre failed to hoist onto 2.1m retaining shelf (Y={c.Y:F2}, Z={c.Z:F2})");
                Assert.True(hoistTicks >= 40, $"Expected continuous multi-tick hoist (>= 40 ticks), got {hoistTicks}");
                Assert.True(maxTickDy <= 0.055f, $"Expected zero-teleport continuous hoist <= 0.055 m/tick, got {maxTickDy:F4} m");
            }
        }

        [Theory]
        [InlineData("anvil")]
        [InlineData("mule")]
        public void Scramble_BlastCrater_StallsNormally_CrawlsOutUnderScramble(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));

            // Steep-walled blast crater: 2.3m deep bowl with ~48-52 deg inner wall around r = 2.0..4.4m
            const float craterDepth = 2.3f;
            var syn = BuildSyntheticHeightmap(120f, 241, (x, z) =>
            {
                float r = MathF.Sqrt(x * x + z * z);
                if (r <= 2.0f) return -craterDepth;
                if (r >= 4.4f) return 0f;
                float u = (r - 2.0f) / 2.4f;
                return -craterDepth * (1f - u);
            });

            var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(spec, syn, 0f, -0.5f, yawRad: 0f);
            using (world)
            {
                var state = WrapSingleContenderState(c, syn.Terrain);

                // Normal drive stalls inside crater
                for (int t = 0; t < 180; t++)
                {
                    StepSyntheticContender(state, c, world, body, syn.Terrain, ws,
                        new PlayerInput(1f, 0f, 0f, 60f, false, false, false, VerticalThrottle: 0f));
                }
                float rNormal = MathF.Sqrt(c.X * c.X + c.Z * c.Z);
                Assert.True(rNormal < 4.5f, $"{chassisId} escaped steep blast crater without scramble: r={rNormal:F2}m");

                // Low-gear scramble crawls cleanly over crater rim
                float temp0 = GetEngineTemp(c.Grid);
                bool escaped = false;
                for (int t = 0; t < 420; t++)
                {
                    StepSyntheticContender(state, c, world, body, syn.Terrain, ws,
                        new PlayerInput(1f, 0f, 0f, 60f, false, false, Brake: true, VerticalThrottle: 1f));
                    float r = MathF.Sqrt(c.X * c.X + c.Z * c.Z);
                    if (r >= 5.2f && c.Y >= spec.HalfHeight - 0.25f)
                    {
                        escaped = true;
                        break;
                    }
                }
                float tempDelta = GetEngineTemp(c.Grid) - temp0;
                _output.WriteLine($"{chassisId} blast crater: escaped={escaped}, r={MathF.Sqrt(c.X * c.X + c.Z * c.Z):F2}m, Y={c.Y:F2}, heatDelta={tempDelta:F1}C");
                Assert.True(escaped, $"{chassisId} failed to climb out of blast crater under scramble");
                Assert.True(tempDelta > 4.0f, $"{chassisId} expected real thermal cost climbing crater, got +{tempDelta:F1}C");
            }
        }

        [Fact]
        public void Scramble_WalkerVTrenchYawTurnOut_DoesNotFreeze()
        {
            var spec = Catalog.Spectre;
            // Narrow V-trench along Z with steep 55 deg flanks on +/-X
            var syn = BuildSyntheticHeightmap(120f, 241, (x, _) => MathF.Min(3.0f, MathF.Abs(x) * 1.428f));
            var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(spec, syn, 0f, 0f, yawRad: 0f);
            Assert.NotNull(ws);
            using (world)
            {
                // Blind dead-end vertical wall right in front at z = +2.4m
                world.AddStaticBox(
                    TestStaticBoxStableIdBase + 30UL,
                    (0f, 4.0f, 4.4f),
                    (6.0f, 5.0f, 2.0f),
                    friction: 0.2f,
                    restitution: 0.0f);

                var state = WrapSingleContenderState(c, syn.Terrain);
                float startYaw = c.Yaw;
                float accumYaw = 0f;
                float prevYaw = startYaw;
                for (int t = 0; t < 90; t++)
                {
                    StepSyntheticContender(state, c, world, body, syn.Terrain, ws,
                        new PlayerInput(0.2f, Steer: 1f, 50f, 0f, false, false, Brake: true, VerticalThrottle: 1f));
                    accumYaw += MathF.Abs(MatchRules.NormalizeAngle(c.Yaw - prevYaw));
                    prevYaw = c.Yaw;
                }
                _output.WriteLine($"Spectre V-trench yaw turn-out: accumYaw={accumYaw:F2} rad over 1.5s");
                Assert.True(accumYaw >= 1.2f, $"Expected walker yaw to stay alive in V-trench (>= 1.2 rad), got {accumYaw:F2} rad");
            }
        }

        [Theory]
        [InlineData("spectre")]
        [InlineData("paladin")]
        [InlineData("ironclad")]
        [InlineData("mule")]
        public void Scramble_AntiExploit_Rejects6mVerticalBuildingWallAnd80DegCliff(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));

            // Test 1: 6.0m vertical building facade
            var flat = BuildSyntheticHeightmap(120f, 121, (_, _) => 0f);
            {
                var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(spec, flat, 0f, -4.5f, yawRad: 0f);
                using (world)
                {
                    world.AddStaticBox(
                        TestStaticBoxStableIdBase + 40UL,
                        (0f, 3.0f, 6.0f),
                        (12.0f, 3.0f, 6.0f),
                        friction: 0.25f,
                        restitution: 0.0f);
                    var state = WrapSingleContenderState(c, flat.Terrain);
                    float startY = c.Y;
                    float maxY = startY;
                    for (int t = 0; t < 300; t++)
                    {
                        StepSyntheticContender(state, c, world, body, flat.Terrain, ws,
                            new PlayerInput(1f, 0f, 0f, 60f, false, false, Brake: true, VerticalThrottle: 1f));
                        if (c.Y > maxY) maxY = c.Y;
                    }
                    _output.WriteLine($"{chassisId} 6m wall denial: startY={startY:F2}, maxY={maxY:F2}, Z={c.Z:F2}");
                    Assert.True(maxY < startY + 0.65f,
                        $"ANTI-EXPLOIT VIOLATION: {chassisId} scaled 6m building wall! startY={startY:F2}, maxY={maxY:F2}");
                }
            }

            // Test 2: 80 deg cliff (tan(80 deg) = 5.671, ny = 0.1736) rising 12m high
            var cliff = BuildSyntheticHeightmap(120f, 241, (_, z) =>
            {
                if (z <= 0f) return 0f;
                return MathF.Min(12.0f, z * 5.671f);
            });
            {
                var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(spec, cliff, 0f, -4.5f, yawRad: 0f);
                using (world)
                {
                    var state = WrapSingleContenderState(c, cliff.Terrain);
                    float startY = c.Y;
                    float maxY = startY;
                    for (int t = 0; t < 300; t++)
                    {
                        StepSyntheticContender(state, c, world, body, cliff.Terrain, ws,
                            new PlayerInput(1f, 0f, 0f, 60f, false, false, Brake: true, VerticalThrottle: 1f));
                        if (c.Y > maxY) maxY = c.Y;
                    }
                    _output.WriteLine($"{chassisId} 80deg cliff denial: startY={startY:F2}, maxY={maxY:F2}, Z={c.Z:F2}");
                    Assert.True(maxY < startY + 0.65f,
                        $"ANTI-EXPLOIT VIOLATION: {chassisId} scaled 80 deg cliff! startY={startY:F2}, maxY={maxY:F2}");
                }
            }
        }

        [Theory]
        [InlineData("spectre")]
        [InlineData("jackal")]
        public void Scramble_AntiExploit_MidAirFreefallZeroHover(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));
            var flat = BuildSyntheticHeightmap(120f, 121, (_, _) => 0f);
            var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(spec, flat, 0f, 0f, yawRad: 0f, extraSpawnY: 4.5f);
            using (world)
            {
                var state = WrapSingleContenderState(c, flat.Terrain);
                for (int t = 0; t < 20; t++)
                {
                    StepSyntheticContender(state, c, world, body, flat.Terrain, ws,
                        new PlayerInput(1f, 0f, 0f, 60f, false, false, Brake: true, VerticalThrottle: 1f));
                    Assert.False(c.IsScrambling, $"{chassisId} must NEVER engage IsScrambling in mid-air freefall (tick {t})");
                }
                Assert.True(c.VelY < -3.0f, $"{chassisId} expected real gravity freefall (vel.Y < -3.0), got {c.VelY:F2}");
            }
        }

        [Fact]
        public void Scramble_CorePvsBit5Replication_ZeroExtraBytes_AndWalkerCheckpointParity()
        {
            Assert.Equal(10, ServerMatchHost.ProtocolVersion);

            var grid = new ChassisGrid(Catalog.Spectre);
            var c = new ContenderState(0, "Pilot", true, grid, 12f, -8f, 0.4f)
            {
                Lifecycle = ContenderLifecycle.Active,
                IsScrambling = false
            };

            byte[] pktOff = SnapshotCodec.EncodeCorePvs(
                matchGeneration: 1, snapshotSeq: 10, simTick: 100, simTime: 1.66f,
                ackedInputSeq: 5, echoSendMs: 123, safeRadius: 500f,
                phase: MatchPhase.Active, winnerContenderId: null, detectedByCount: 0,
                contenderPvsMask: 0, localContender: c, localAngVel: Vector3.Zero,
                pvsContenders: Array.Empty<NetContenderState>(),
                pvsWalkers: Array.Empty<NetWalkerEntry>(),
                combatSpectators: Array.Empty<NetSpectatorState>(),
                out _, currentWaveIndex: 0, nextWaveAtTick: 0, respawnCutoffReached: false,
                localPodPhase: OrbitalPodPhase.Popped);

            c.IsScrambling = true;
            byte[] pktOn = SnapshotCodec.EncodeCorePvs(
                matchGeneration: 1, snapshotSeq: 11, simTick: 101, simTime: 1.68f,
                ackedInputSeq: 6, echoSendMs: 124, safeRadius: 500f,
                phase: MatchPhase.Active, winnerContenderId: null, detectedByCount: 0,
                contenderPvsMask: 0, localContender: c, localAngVel: Vector3.Zero,
                pvsContenders: Array.Empty<NetContenderState>(),
                pvsWalkers: Array.Empty<NetWalkerEntry>(),
                combatSpectators: Array.Empty<NetSpectatorState>(),
                out _, currentWaveIndex: 0, nextWaveAtTick: 0, respawnCutoffReached: false,
                localPodPhase: OrbitalPodPhase.Popped);

            Assert.Equal(pktOff.Length, pktOn.Length);
            Assert.True(SnapshotCodec.TryDecodeCorePvs(pktOff, out var decOff));
            Assert.True(SnapshotCodec.TryDecodeCorePvs(pktOn, out var decOn));
            Assert.False(decOff.LocalIsScrambling);
            Assert.True(decOn.LocalIsScrambling);

            // WalkerCheckpoint roundtrip must preserve scramble climb + Starke LMP gait state bit-identically for rollback replay
            var ws = new WalkerState(Catalog.Spectre)
            {
                IsScrambling = true,
                IsScrambleClimbing = true,
                ScrambleTargetTopY = 14.25f,
                ScrambleDir = new Vector3(0.6f, 0f, 0.8f),
                ScrambleClimbTimer = 0.85f,
                LastScrambleEndedAt = 12.4f,
                PivotLegIdx = 1,
                HasPendingPivot = true
            };
            ws.Phase[0] = 0.37f;
            ws.Phase[1] = 0.84f;
            ws.PhaseAmplitude[0] = 0.92f;
            ws.PhaseAmplitude[1] = 0.15f;
            ws.IsSwinging[0] = false;
            ws.IsSwinging[1] = true;
            ws.SwingDuration[0] = 0.24f;
            ws.SwingDuration[1] = 0.19f;

            var cp = ws.CaptureCheckpoint();
            var ws2 = new WalkerState(Catalog.Spectre);
            ws2.RestoreCheckpoint(in cp);
            Assert.True(ws2.IsScrambling);
            Assert.True(ws2.IsScrambleClimbing);
            Assert.Equal(14.25f, ws2.ScrambleTargetTopY, precision: 4);
            Assert.Equal(new Vector3(0.6f, 0f, 0.8f), ws2.ScrambleDir);
            Assert.Equal(0.85f, ws2.ScrambleClimbTimer, precision: 4);
            Assert.Equal(12.4f, ws2.LastScrambleEndedAt, precision: 4);
            Assert.Equal(1, ws2.PivotLegIdx);
            Assert.True(ws2.HasPendingPivot);
            Assert.Equal(0.37f, ws2.Phase[0]);
            Assert.Equal(0.84f, ws2.Phase[1]);
            Assert.Equal(0.92f, ws2.PhaseAmplitude[0]);
            Assert.Equal(0.15f, ws2.PhaseAmplitude[1]);
            Assert.False(ws2.IsSwinging[0]);
            Assert.True(ws2.IsSwinging[1]);
            Assert.Equal(0.24f, ws2.SwingDuration[0]);
            Assert.Equal(0.19f, ws2.SwingDuration[1]);
        }

        [Fact]
        public void SionStaticBox3D_NavigableTrapAudit_ZeroTier3UrbanSoftLocks()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var terrain = session.State.Terrain;
            var streets = session.State.SionMap!.Streets;
            var city = session.State.SionCity!;
            var cityCatalog = city.Catalog;

            const float step = 2.0f;
            const float half = 1152.0f;
            int n = (int)MathF.Round(2f * half / step) + 1; // 1153

            var surfY = new float[n * n];
            var isBuilding = new bool[n * n];
            var isStreet = new bool[n * n];
            var inPlayable = new bool[n * n];

            // Pre-fill playable mask & base terrain height
            for (int iz = 0; iz < n; iz++)
            {
                float z = -half + iz * step;
                int row = iz * n;
                for (int ix = 0; ix < n; ix++)
                {
                    float x = -half + ix * step;
                    inPlayable[row + ix] = (x * x + z * z) <= 1150f * 1150f;
                    surfY[row + ix] = terrain.SampleHeight(x, z);
                }
            }

            // Stream tile-by-tile through REAL Box3DSoaWorld (Heightfield + Street decks + StaticBuilding blockers, ignoring trees/floodlights)
            using var world = new Box3DSoaWorld(capacity: 512, gravityX: 0f, gravityY: -20f, gravityZ: 0f);
            var tileSync = new Box3DPhysicsTileSync();
            const float tileSize = SionStreetCatalog.TileSizeMeters;
            const float mapHalf = SionStreetCatalog.ArenaHalfExtent;

            int sampledUrbanCells = 0;
            int buildingCells = 0;
            int streetCells = 0;

            for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
            {
                float tileZ0 = -mapHalf + tz * tileSize;
                float tileZ1 = tileZ0 + tileSize;
                if (tileZ1 < -half || tileZ0 > half) continue;

                for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
                {
                    float tileX0 = -mapHalf + tx * tileSize;
                    float tileX1 = tileX0 + tileSize;
                    if (tileX1 < -half || tileX0 > half) continue;

                    bool hasStreetTile = streets.TryGetTile(tx, tz, out var stTile) && stTile is not null;
                    bool hasBldgTile = cityCatalog.GetBuildingIdsForTile(tx, tz).Count > 0;
                    if (!hasStreetTile && !hasBldgTile)
                    {
                        continue;
                    }

                    float cx = 0.5f * (tileX0 + tileX1);
                    float cz = 0.5f * (tileZ0 + tileZ1);
                    tileSync.SyncWindow(world, terrain, cx, cz, halfTileRadius: 1);
                    tileSync.SyncStreetWindow(world, streets, cx, cz, halfTileRadius: 1, terrain);
                    tileSync.SyncBuildingWindow(world, city, cx, cz, halfTileRadius: 1);
                    world.Step(ArenaSession.FixedDt, 1);

                    int ix0 = Math.Clamp((int)MathF.Ceiling((tileX0 + half) / step), 0, n - 1);
                    int ix1 = Math.Clamp((int)MathF.Floor((tileX1 + half) / step), 0, n - 1);
                    int iz0 = Math.Clamp((int)MathF.Ceiling((tileZ0 + half) / step), 0, n - 1);
                    int iz1 = Math.Clamp((int)MathF.Floor((tileZ1 + half) / step), 0, n - 1);

                    for (int iz = iz0; iz <= iz1; iz++)
                    {
                        float wz = -half + iz * step;
                        int row = iz * n;
                        for (int ix = ix0; ix <= ix1; ix++)
                        {
                            int idx = row + ix;
                            if (!inPlayable[idx]) continue;
                            float wx = -half + ix * step;
                            float baseY = surfY[idx];

                            // Raycast straight down through live Box3D static geometry
                            float castTop = baseY + 40f;
                            var hit = world.CastRayClosest((wx, castTop, wz), (0f, -55f, 0f));
                            if (hit.Hit)
                            {
                                if (Box3DPhysicsTileSync.IsBuildingTileStableId(hit.StableId))
                                {
                                    isBuilding[idx] = true;
                                    buildingCells++;
                                }
                                else if (Box3DPhysicsTileSync.IsStreetTileStableId(hit.StableId))
                                {
                                    // Ignore elevated overpass decks (> 4.5m above DEM) when measuring ground-level walkability
                                    if (hit.Point.Y - baseY <= 4.5f && hit.Normal.Y >= 0.35f)
                                    {
                                        surfY[idx] = MathF.Max(baseY, hit.Point.Y);
                                        isStreet[idx] = true;
                                        streetCells++;
                                    }
                                }
                            }
                            sampledUrbanCells++;
                        }
                    }
                }
            }

            // Build 4-cell (8m) street-adjacent urban mask and blocked mask (buildings + outside playable)
            var blocked = new bool[n * n];
            var nearStreet = new bool[n * n];
            for (int i = 0; i < n * n; i++)
            {
                blocked[i] = !inPlayable[i] || isBuilding[i];
            }
            for (int iz = 0; iz < n; iz++)
            {
                int row = iz * n;
                for (int ix = 0; ix < n; ix++)
                {
                    if (!isStreet[row + ix]) continue;
                    int zMin = Math.Max(0, iz - 4);
                    int zMax = Math.Min(n - 1, iz + 4);
                    int xMin = Math.Max(0, ix - 4);
                    int xMax = Math.Min(n - 1, ix + 4);
                    for (int nz = zMin; nz <= zMax; nz++)
                    {
                        int nrow = nz * n;
                        for (int nx = xMin; nx <= xMax; nx++)
                        {
                            if (!blocked[nrow + nx])
                            {
                                nearStreet[nrow + nx] = true;
                            }
                        }
                    }
                }
            }

            // Seed from Place de la Planta (-346, -118)
            int seedX = Math.Clamp((int)MathF.Round((-346f + half) / step), 0, n - 1);
            int seedZ = Math.Clamp((int)MathF.Round((-118f + half) / step), 0, n - 1);
            Assert.False(blocked[seedZ * n + seedX], "Place de la Planta seed must be unblocked");

            float walkerMaxLedge = ContenderScramble.ComputeWalkerMaxLedgeReach(Catalog.Spectre);
            int rejectedSheerSteps = 0;

            // Dedicated terrain+streets-only world for exact midpoint cliff verification (free of building overhangs)
            using var slopeWorld = new Box3DSoaWorld(capacity: 256, gravityX: 0f, gravityY: -20f, gravityZ: 0f);
            var slopeTileSync = new Box3DPhysicsTileSync();
            int lastMidTx = -999, lastMidTz = -999;

            float SampleGroundOrStreetY(float wx, float wz, float refHighY, bool checkStreets)
            {
                float h = terrain.SampleHeight(wx, wz);
                if (!checkStreets) return h;
                int mtx = Math.Clamp((int)MathF.Floor((wx + mapHalf) / tileSize), 0, SionStreetCatalog.TileGrid - 1);
                int mtz = Math.Clamp((int)MathF.Floor((wz + mapHalf) / tileSize), 0, SionStreetCatalog.TileGrid - 1);
                if (mtx != lastMidTx || mtz != lastMidTz)
                {
                    float mcx = -mapHalf + (mtx + 0.5f) * tileSize;
                    float mcz = -mapHalf + (mtz + 0.5f) * tileSize;
                    slopeTileSync.SyncWindow(slopeWorld, terrain, mcx, mcz, halfTileRadius: 1);
                    slopeTileSync.SyncStreetWindow(slopeWorld, streets, mcx, mcz, halfTileRadius: 1, terrain);
                    slopeWorld.Step(ArenaSession.FixedDt, 1);
                    lastMidTx = mtx;
                    lastMidTz = mtz;
                }
                var midHit = slopeWorld.CastRayClosest((wx, refHighY + 4.0f, wz), (0f, -18.0f, 0f));
                if (midHit.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(midHit.StableId))
                {
                    float streetY = (refHighY + 4.0f) - 18.0f * midHit.Fraction;
                    if (streetY - h <= 4.5f && midHit.Normal.Y >= 0.35f)
                    {
                        h = MathF.Max(h, streetY);
                    }
                }
                return h;
            }

            bool[] RunBfs(int nGrid, float[] heights, bool[] blockedMask, int startIdx, float maxRise4, float maxRise8, bool reverse, bool enforceContinuousAboveLedge)
            {
                var vis = new bool[nGrid * nGrid];
                var q = new Queue<int>(65536);
                vis[startIdx] = true;
                q.Enqueue(startIdx);
                ReadOnlySpan<int> dxs = stackalloc int[] { -1, 1, 0, 0, -1, -1, 1, 1 };
                ReadOnlySpan<int> dzs = stackalloc int[] { 0, 0, -1, 1, -1, 1, -1, 1 };
                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    int cz = cur / nGrid;
                    int cx = cur - cz * nGrid;
                    float yc = heights[cur];
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + dxs[k];
                        int nz = cz + dzs[k];
                        if ((uint)nx >= (uint)nGrid || (uint)nz >= (uint)nGrid) continue;
                        int next = nz * nGrid + nx;
                        if (blockedMask[next] || vis[next]) continue;
                        float mr = k < 4 ? maxRise4 : maxRise8;
                        float dy = reverse ? (yc - heights[next]) : (heights[next] - yc);
                        if (dy > mr) continue;

                        if (enforceContinuousAboveLedge && dy > walkerMaxLedge)
                        {
                            // Reject sheer vertical drops > Spectre's 2.34m max ledge reach: subdivide the 2m/2.83m edge
                            // and verify NO single vertical jump exceeds walkerMaxLedge (2.34m).
                            float curWx = -half + cx * step;
                            float curWz = -half + cz * step;
                            float nextWx = -half + nx * step;
                            float nextWz = -half + nz * step;
                            bool checkStreets = isStreet[cur] || isStreet[next];
                            float highY = MathF.Max(yc, heights[next]);
                            bool noSheerCliff;
                            if (dy <= 2f * walkerMaxLedge)
                            {
                                float midY = SampleGroundOrStreetY(0.5f * (curWx + nextWx), 0.5f * (curWz + nextWz), highY, checkStreets);
                                noSheerCliff = (yc - midY) <= walkerMaxLedge && (midY - heights[next]) <= walkerMaxLedge;
                            }
                            else
                            {
                                float y1 = SampleGroundOrStreetY(curWx + (nextWx - curWx) * (1f / 3f), curWz + (nextWz - curWz) * (1f / 3f), highY, checkStreets);
                                float y2 = SampleGroundOrStreetY(curWx + (nextWx - curWx) * (2f / 3f), curWz + (nextWz - curWz) * (2f / 3f), highY, checkStreets);
                                noSheerCliff = (yc - y1) <= walkerMaxLedge && (y1 - y2) <= walkerMaxLedge && (y2 - heights[next]) <= walkerMaxLedge;
                            }
                            if (!noSheerCliff)
                            {
                                rejectedSheerSteps++;
                                continue;
                            }
                        }

                        vis[next] = true;
                        q.Enqueue(next);
                    }
                }
                return vis;
            }

            int seedIdx = seedZ * n + seedX;
            bool[] dropReachable = RunBfs(n, surfY, blocked, seedIdx, maxRise4: 2.0f, maxRise8: 2.83f, reverse: false, enforceContinuousAboveLedge: false);

            // Cut 23 Scramble escape threshold: <= 2.34m sheer ledge OR <= 65 deg verified continuous slope
            float maxClimb65_4 = MathF.Tan(65f * MathF.PI / 180f) * step;
            float maxClimb65_8 = maxClimb65_4 * MathF.Sqrt(2f);
            bool[] escapeScramble = RunBfs(n, surfY, blocked, seedIdx, maxClimb65_4, maxClimb65_8, reverse: true, enforceContinuousAboveLedge: true);
            bool[] escapeNormal45 = RunBfs(n, surfY, blocked, seedIdx, maxRise4: 2.0f, maxRise8: 2.83f, reverse: true, enforceContinuousAboveLedge: false);

            var tier3Traps = new List<(float X, float Z, float Y)>();
            int tier2Count = 0;
            int dropReachCount = 0;
            for (int i = 0; i < n * n; i++)
            {
                if (!dropReachable[i]) continue;
                dropReachCount++;
                if (!nearStreet[i]) continue;
                if (!escapeNormal45[i]) tier2Count++;
                if (!escapeScramble[i])
                {
                    int iz = i / n;
                    int ix = i - iz * n;
                    tier3Traps.Add((-half + ix * step, -half + iz * step, surfY[i]));
                }
            }

            _output.WriteLine(
                $"Sion live Box3D audit: sampledUrban={sampledUrbanCells:N0}, streetCells={streetCells:N0}, bldgCells={buildingCells:N0}, " +
                $"dropReachable={dropReachCount:N0}, rejectedSheerSteps={rejectedSheerSteps}, Tier2(<=45deg urban)={tier2Count}, Tier3(<=65deg scramble soft-locks)={tier3Traps.Count}");
            // Print exact neighbor geometry for any remaining Tier-3 trap cell to distinguish real cliffs from BFS artifacts
            foreach (var trap in tier3Traps.GetRange(0, Math.Min(5, tier3Traps.Count)))
            {
                int ix = Math.Clamp((int)MathF.Round((trap.X + half) / step), 0, n - 1);
                int iz = Math.Clamp((int)MathF.Round((trap.Z + half) / step), 0, n - 1);
                int idx = iz * n + ix;
                _output.WriteLine($"  Tier-3 trap cell: ({trap.X:F1}, {trap.Z:F1}) y={trap.Y:F2} isStreet={isStreet[idx]} esc45={escapeNormal45[idx]}");
            }

            Assert.True(streetCells >= 50_000, $"Audit raycast must see live Sion street tiles (>= 50k cells), got {streetCells}");
            Assert.True(buildingCells >= 50_000, $"Audit raycast must see live Sion building tiles (>= 50k cells), got {buildingCells}");
            Assert.True(tier2Count < 500, $"Tier-2 urban <=45deg pocket budget exceeded: {tier2Count} >= 500");

            // With Cut 29b bare-earth trench & basement lightwell remediation, enforce 0 street-surface
            // traps AND 0 remaining Tier-3 urban soft-lock cells across the entire playable arena.
            int streetTier3Count = 0;
            foreach (var trap in tier3Traps)
            {
                int ix = Math.Clamp((int)MathF.Round((trap.X + half) / step), 0, n - 1);
                int iz = Math.Clamp((int)MathF.Round((trap.Z + half) / step), 0, n - 1);
                if (isStreet[iz * n + ix]) streetTier3Count++;
            }
            Assert.Equal(0, streetTier3Count);
            Assert.Empty(tier3Traps);
        }

        [Fact]
        public void SionLivePocketSpotChecks_WalkerWheeledTracked_ClimbVerticallyOntoUpperRim()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true)
            {
                RecordStepEvents = false,
                EnableNetworkPvs = false
            };

            // Park bots far away so no combat interferes with vertical climb spot-checks
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetHumanSlot(i, isHuman: true);
                session.SetHumanInput(i, new PlayerInput(0f, 0f, 0f, 0f, false, false, Brake: true));
                session.SetContenderPose(i, -346f + i * 8f, -118f, 0f);
            }

            var player = session.State.Contenders[0];
            var terrain = session.State.Terrain;

            float FindBestClimbYaw(float px, float pz, bool isWalker)
            {
                // Sync tiles around pocket so Box3D raycasts see real streets & buildings
                session.SetContenderPose(0, px, pz, 0f);
                session.Step();
                float h0 = terrain.SampleHeight(px, pz);
                float bestYaw = 0f;
                float bestGain = float.NegativeInfinity;
                for (int k = 0; k < 16; k++)
                {
                    float a = (k / 16f) * MathF.Tau;
                    float fx = MathF.Sin(a);
                    float fz = MathF.Cos(a);
                    // Reject directions blocked by buildings or trees within 6m
                    var fwdRay = session.World.CastRayClosest((px, h0 + 1.5f, pz), (fx * 6.5f, 0f, fz * 6.5f));
                    if (fwdRay.Hit && (Box3DPhysicsTileSync.IsBuildingTileStableId(fwdRay.StableId) || Box3DPhysicsTileSync.IsTreeTileStableId(fwdRay.StableId)))
                    {
                        continue;
                    }
                    // Sample target height 6m ahead
                    var topHit = session.World.CastRayClosest((px + fx * 6.0f, h0 + 15f, pz + fz * 6.0f), (0f, -25f, 0f));
                    if (!topHit.Hit || Box3DPhysicsTileSync.IsBuildingTileStableId(topHit.StableId)) continue;
                    float gain = topHit.Point.Y - h0;
                    if (!isWalker)
                    {
                        // For wheeled/tracked vehicles, ensure the full 6m climb path stays within <=56 deg
                        // (vehicles intentionally block on >58 deg cliffs as an anti-exploit rule).
                        bool slopeOk = true;
                        for (float d = 1.5f; d <= 6.0f; d += 1.5f)
                        {
                            var stepHit = session.World.CastRayClosest((px + fx * d, h0 + 15f, pz + fz * d), (0f, -25f, 0f));
                            if (!stepHit.Hit ||
                                Box3DPhysicsTileSync.IsBuildingTileStableId(stepHit.StableId) ||
                                stepHit.Normal.Y < ContenderScramble.GroundDriveMaxSlopeNormalY + 0.03f)
                            {
                                slopeOk = false;
                                break;
                            }
                        }
                        if (!slopeOk) continue;
                    }
                    if (gain > bestGain)
                    {
                        bestGain = gain;
                        bestYaw = a;
                    }
                }
                return bestYaw;
            }

            var spotCases = new[]
            {
                (Chassis: Catalog.Spectre, Label: "(460.4, 295.0) La Sionne bank [Spectre]", Px: 460.4f, Pz: 295.0f, MinGainY: 0.45f, FixedYaw: (float?)null),
                (Chassis: Catalog.Anvil,   Label: "(460.4, 295.0) sunken triangle [Anvil]",   Px: 460.4f, Pz: 295.0f, MinGainY: 0.45f, FixedYaw: (float?)null),
                (Chassis: Catalog.Mule,    Label: "(460.4, 295.0) sunken triangle [Mule]",    Px: 460.4f, Pz: 295.0f, MinGainY: 0.45f, FixedYaw: (float?)null),
                (Chassis: Catalog.Spectre, Label: "(94.1, 39.4) urban pocket [Spectre]",      Px: 94.1f,  Pz: 39.4f,  MinGainY: 0.40f, FixedYaw: (float?)null)
            };

            var failures = new List<string>();
            foreach (var sc in spotCases)
            {
                if (player.Grid.Spec.Id != sc.Chassis.Id)
                {
                    session.State.SpawnChassisDrop(player.X, player.Z, sc.Chassis);
                    Assert.True(session.TrySwapNearbyChassis(0));
                }
                float yaw = sc.FixedYaw ?? FindBestClimbYaw(sc.Px, sc.Pz, sc.Chassis.IsWalker);
                session.SetContenderPose(0, sc.Px, sc.Pz, yaw);
                Vector3 startPos = new(player.X, player.Y, player.Z);
                float peakY = startPos.Y;
                int scramTicks = 0;
                for (int t = 0; t < 240; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1f, Steer: 0f,
                        AimWorldX: player.X + MathF.Sin(yaw) * 40f,
                        AimWorldZ: player.Z + MathF.Cos(yaw) * 40f,
                        Fire: false, InteractPickup: false, Brake: true, VerticalThrottle: 1f));
                    session.Step();
                    if (player.IsScrambling) scramTicks++;
                    if (player.Y > peakY) peakY = player.Y;
                }
                float disp = MathF.Sqrt((player.X - startPos.X) * (player.X - startPos.X) + (player.Z - startPos.Z) * (player.Z - startPos.Z));
                float gainY = peakY - startPos.Y;
                // Check what is directly ahead of final pose
                var frontHit = session.World.CastRayClosest((player.X, player.Y, player.Z), (MathF.Sin(yaw) * 6f, 0f, MathF.Cos(yaw) * 6f));
                _output.WriteLine($"Sion live spot-check {sc.Label} (yaw={yaw:F2}): start=({startPos.X:F1},{startPos.Y:F2},{startPos.Z:F1}) -> end=({player.X:F1},{player.Y:F2},{player.Z:F1}) disp={disp:F2}m gainY={gainY:F2}m scram={scramTicks} frontHit=({frontHit.Hit},sid={frontHit.StableId},d={frontHit.Fraction * 6f:F2},ny={frontHit.Normal.Y:F2})");
                if (disp < 2.0f || gainY < sc.MinGainY)
                {
                    failures.Add($"{sc.Label}: disp={disp:F2}m gainY={gainY:F2}m");
                }
            }
            Assert.Empty(failures);
        }

        [Fact]
        public void Spectre_ActiveLedgeHoist_ReverseInputCancelsHoistImmediately()
        {
            var syn = BuildSyntheticHeightmap(80f, 81, (_, _) => 0f);
            var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(Catalog.Spectre, syn, 0f, -2.1f, yawRad: 0f);
            using var _ = world;
            Assert.NotNull(ws);

            float ledgeHeight = 2.1f;
            float ledgeFrontZ = 0f;
            world.AddStaticBox(
                TestStaticBoxStableIdBase + 50UL,
                (0f, ledgeHeight * 0.5f, 3.0f),
                (5.0f, ledgeHeight * 0.5f, 3.0f),
                friction: 0.4f,
                restitution: 0.0f);

            var state = WrapSingleContenderState(c, syn.Terrain);
            float startY = c.Y;
            bool enteredHoist = false;
            float zAtCancel = c.Z;

            // Phase 1: Engage [Space]+W hoist until visibly mid-climb
            for (int t = 0; t < 150; t++)
            {
                StepSyntheticContender(state, c, world, body, syn.Terrain, ws, new PlayerInput(1f, 0f, 0f, 20f, false, false, Brake: true, VerticalThrottle: 1f));
                if (ws!.IsScrambleClimbing && c.Y > startY + 0.35f)
                {
                    enteredHoist = true;
                    zAtCancel = c.Z;
                    break;
                }
            }
            Assert.True(enteredHoist, "Spectre should have engaged active ledge hoist before reverse-cancel test");

            // Phase 2: Switch immediately to [Space]+S — hoist must cancel immediately and walker must back away
            int ticksStillClimbing = 0;
            for (int t = 0; t < 60; t++)
            {
                StepSyntheticContender(state, c, world, body, syn.Terrain, ws, new PlayerInput(-1f, 0f, 0f, 20f, false, false, Brake: true, VerticalThrottle: 1f));
                if (t > 0 && ws!.IsScrambleClimbing)
                {
                    ticksStillClimbing++;
                }
            }

            _output.WriteLine($"Spectre reverse-cancel hoist: zAtCancel={zAtCancel:F2} -> endZ={c.Z:F2}, endY={c.Y:F2} (startY={startY:F2}), ticksStillClimbing={ticksStillClimbing}");
            Assert.Equal(0, ticksStillClimbing);
            Assert.False(ws!.IsScrambleClimbing);
            Assert.True(c.Z < ledgeFrontZ, $"Reverse input must not pull walker onto ledge: endZ={c.Z:F2}");
            Assert.True(c.Z < zAtCancel - 0.25f, $"Walker must back away under [Space]+S: zAtCancel={zAtCancel:F2}, endZ={c.Z:F2}");
            Assert.True(c.Y < startY + 1.2f, $"Walker must not crest ledge on [Space]+S: endY={c.Y:F2}");
        }

        [Fact]
        public void Anvil_SlopedBaseVerticalWall_NoFakeNoseLiftOrBobbing()
        {
            float slopeTan = MathF.Tan(20f * MathF.PI / 180f);
            var syn = BuildSyntheticHeightmap(80f, 81, (_, z) => z * slopeTan);
            var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(Catalog.Anvil, syn, 0f, -1.5f, yawRad: 0f);
            using var _ = world;

            float wallFrontZ = 4.0f;
            float wallGroundY = syn.Terrain.SampleHeight(0f, wallFrontZ);
            // 8m vertical wall embedded below slope at z = 4..8m
            world.AddStaticBox(
                TestStaticBoxStableIdBase + 60UL,
                (0f, wallGroundY + 3.0f, wallFrontZ + 2.0f),
                (12.0f, 4.5f, 2.0f),
                friction: 0.4f,
                restitution: 0.0f);

            var state = WrapSingleContenderState(c, syn.Terrain);
            bool contactedWall = false;
            float yAtContact = 0f;
            float maxYAfterContact = float.NegativeInfinity;
            float minYAfterContact = float.PositiveInfinity;

            for (int t = 0; t < 240; t++)
            {
                StepSyntheticContender(state, c, world, body, syn.Terrain, ws, new PlayerInput(1f, 0f, 0f, 30f, false, false, Brake: true, VerticalThrottle: 1f));
                if (!contactedWall && c.Z >= wallFrontZ - Catalog.Anvil.HalfLength - 0.55f)
                {
                    contactedWall = true;
                    yAtContact = c.Y;
                    maxYAfterContact = c.Y;
                    minYAfterContact = c.Y;
                }
                else if (contactedWall)
                {
                    if (c.Y > maxYAfterContact) maxYAfterContact = c.Y;
                    if (c.Y < minYAfterContact) minYAfterContact = c.Y;
                }
            }

            float groundUnderEnd = syn.Terrain.SampleHeight(c.X, c.Z);
            float noseLift = maxYAfterContact - yAtContact;
            float bobSpan = maxYAfterContact - minYAfterContact;
            _output.WriteLine($"Anvil sloped-base 8m wall: contacted={contactedWall}, endZ={c.Z:F2}, yAtContact={yAtContact:F2}, maxY={maxYAfterContact:F2}, noseLift={noseLift:F2}m, bobSpan={bobSpan:F2}m, groundUnderEnd={groundUnderEnd:F2}");

            Assert.True(contactedWall, "Anvil must drive up the 20-deg slope to contact the vertical wall");
            Assert.True(c.Z < wallFrontZ, $"Anvil must remain in front of wall: endZ={c.Z:F2}");
            Assert.True(noseLift < 0.35f, $"Solid vertical wall on slope must not cause fake nose-lift: noseLift={noseLift:F2}m");
            Assert.True(bobSpan < 0.40f, $"Solid vertical wall on slope must not cause vertical bobbing: bobSpan={bobSpan:F2}m");
            Assert.True(maxYAfterContact < groundUnderEnd + Catalog.Anvil.HalfHeight + 0.50f,
                $"Anvil climbed above ground ride height against solid wall: maxY={maxYAfterContact:F2} vs ground+h={groundUnderEnd + Catalog.Anvil.HalfHeight:F2}");
        }

        [Theory]
        [InlineData("v0_baseline", "jackal")]
        [InlineData("v0_baseline", "spectre")]
        [InlineData("v0_baseline", "anvil")]
        [InlineData("goap__flank_ambush", "spectre")]
        public void Bots_RealBlastCrater_BaselineAndGoapEscapeViaPhysicalScramble(string brainId, string chassisId)
        {
            using var session = new ArenaSession(seed: 17, ArenaMapKind.Sion, slot0Human: false, skipInitialDrop: true)
            {
                RecordStepEvents = false,
                EnableNetworkPvs = false
            };

            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));
            IBotBrain brain = brainId == "v0_baseline"
                ? new BaselineBotBrain()
                : BotRegistry.Create(brainId);

            // Open flat Sion plaza (Place de la Planta) with high-res ~1m heightfield so radius=5.2m, depth=2.2m is truly steep
            float cx = -346f, cz = -118f;

            // Stamp a real deep blast crater (radius=5.2m, depth=2.2m) and sync live Box3D heightfields
            var crater = new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = cx,
                Z = cz,
                Radius = 5.2f,
                Depth = 2.2f
            };
            session.State.ApplyTerrainStamp(crater, recordInLedger: true);
            session.TileSync.FlushDirtyHeightfields(session.World, session.State.Terrain, maxTilesPerTick: 16);

            // Slot 0 = bot under test; park all other slots as passive human targets outside the crater
            session.SetHumanSlot(0, isHuman: false);
            session.SetBotBrain(0, brain);
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetHumanSlot(i, isHuman: true);
                session.SetHumanInput(i, new PlayerInput(0f, 0f, cx, cz, Fire: false, InteractPickup: false, Brake: true));
                float angle = (i / (float)session.State.Contenders.Count) * MathF.Tau;
                session.SetContenderPose(i, cx + MathF.Cos(angle) * 28f, cz + MathF.Sin(angle) * 28f, angle + MathF.PI);
            }

            var bot = session.State.Contenders[0];
            session.SetContenderPose(0, cx, cz, 0f);
            session.State.SpawnChassisDrop(cx, cz, spec);
            Assert.True(session.TrySwapNearbyChassis(0));
            session.SetContenderPose(0, cx, cz, 0f);

            float prevX = bot.X, prevY = bot.Y, prevZ = bot.Z;
            float maxTickDisp = 0f;
            float maxScrambleTickDisp = 0f;
            int scrambleTicks = 0;
            bool escaped = false;
            int escapeTick = -1;

            for (int t = 0; t < 1800; t++)
            {
                session.Step();
                if (bot.IsScrambling) scrambleTicks++;
                float dx = bot.X - prevX;
                float dy = bot.Y - prevY;
                float dz = bot.Z - prevZ;
                float stepDist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                if (t > 2 && stepDist > maxTickDisp) maxTickDisp = stepDist;
                if (t > 2 && bot.IsScrambling && stepDist > maxScrambleTickDisp) maxScrambleTickDisp = stepDist;
                prevX = bot.X; prevY = bot.Y; prevZ = bot.Z;

                float distFromCenter = MathF.Sqrt((bot.X - cx) * (bot.X - cx) + (bot.Z - cz) * (bot.Z - cz));
                if (distFromCenter > 6.5f)
                {
                    escaped = true;
                    escapeTick = t;
                    break;
                }
            }

            float finalDist = MathF.Sqrt((bot.X - cx) * (bot.X - cx) + (bot.Z - cz) * (bot.Z - cz));
            _output.WriteLine($"Bot crater escape [{brainId} / {chassisId}]: escaped={escaped} at tick={escapeTick} ({escapeTick / 60f:F1}s), dist={finalDist:F2}m, scrambleTicks={scrambleTicks}, maxTickDisp={maxTickDisp:F3}m, maxScrambleDisp={maxScrambleTickDisp:F3}m");

            Assert.True(escaped, $"Bot {brainId} on {chassisId} failed to escape radius=5.2m depth=2.2m crater within 30s (finalDist={finalDist:F2}m, scrambleTicks={scrambleTicks})");
            Assert.True(scrambleTicks > 0, $"Bot {brainId} on {chassisId} should use physical scramble to escape deep crater");
            Assert.True(maxScrambleTickDisp < 0.25f, $"Zero-teleport invariant violated during scramble: maxScrambleDisp={maxScrambleTickDisp:F3}m");
            Assert.True(maxTickDisp < 0.70f, $"Zero-teleport invariant violated during bot crater escape: maxTickDisp={maxTickDisp:F3}m");
        }

        [Fact]
        public void Multiplayer_WalkerHoist_ClientPredictionTracksContinuousAndPauseResumeWithoutBlastArcLockout()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "HoistPilot");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            static bool PumpUntil(ServerMatchHost h, RemoteArenaSession c, Func<bool> pred, ref long tMs, int maxMs)
            {
                long deadline = tMs + maxMs;
                while (tMs < deadline)
                {
                    if (pred()) return true;
                    tMs += 16;
                    h.StepOnce(tMs);
                    c.BeginRenderFrame(1.0 / 60.0, 1f);
                    Thread.Sleep(1);
                }
                return pred();
            }

            Assert.True(PumpUntil(host, client, () => client.IsJoined, ref nowMs, 4000), "UDP client should join Sion ServerMatchHost");
            int slot = client.LocalContenderId;
            var srv = host.Session.State.Contenders[slot];

            // Park all other contenders far away as passive humans so combat never disturbs the hoist test
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (i == slot) continue;
                host.Session.SetHumanSlot(i, isHuman: true);
                host.Session.SetHumanInput(i, new PlayerInput(0f, 0f, 0f, 0f, false, false, Brake: true));
                host.Session.SetContenderPose(i, -346f + (i * 8f), -118f, 0f);
            }

            // Swap local slot to Spectre at Place de la Planta
            host.Session.SetContenderPose(slot, -346f, -118f, 0f);
            host.Session.State.SpawnChassisDrop(-346f, -118f, Catalog.Spectre);
            Assert.True(host.Session.TrySwapNearbyChassis(slot));

            // Find a real Sion climbable bank (open La Sionne ver=100 at (94.1, 39.4), since (-411.3, -8.0) was filled flat in Cut 29b)
            // where server+client share identical static geometry (skipping building/tree-blocked headings just like FindBestClimbYaw):
            float startX = 94.1f;
            float startZ = 39.4f;
            host.Session.SetContenderPose(slot, startX, startZ, 0f);
            host.Session.Step();
            float h0 = host.Session.State.Terrain.SampleHeight(startX, startZ);
            float bestYaw = 0f;
            float bestH = float.NegativeInfinity;
            for (int k = 0; k < 16; k++)
            {
                float a = (k / 16f) * MathF.Tau;
                float fx = MathF.Sin(a), fz = MathF.Cos(a);
                var fwdRay = host.Session.World.CastRayClosest((startX, h0 + 1.5f, startZ), (fx * 6.5f, 0f, fz * 6.5f));
                if (fwdRay.Hit && (Box3DPhysicsTileSync.IsBuildingTileStableId(fwdRay.StableId) || Box3DPhysicsTileSync.IsTreeTileStableId(fwdRay.StableId)))
                    continue;
                var topHit = host.Session.World.CastRayClosest((startX + fx * 6.0f, h0 + 15f, startZ + fz * 6.0f), (0f, -25f, 0f));
                if (!topHit.Hit || Box3DPhysicsTileSync.IsBuildingTileStableId(topHit.StableId)) continue;
                if (topHit.Point.Y > bestH) { bestH = topHit.Point.Y; bestYaw = a; }
            }

            void ResetToPocket()
            {
                host.Session.SetContenderPose(slot, startX, startZ, bestYaw);
                for (int i = 0; i < 15; i++)
                {
                    client.SubmitLocalInput(new PlayerInput(0f, 0f, startX, startZ, false, false, Brake: true), true);
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    client.BeginRenderFrame(1.0 / 60.0, 1f);
                    Thread.Sleep(1);
                }
            }

            // Phase 1: Continuous [Space]+W scramble climb
            ResetToPocket();
            float p1StartY = srv.Y;
            int p1SrvScram = 0, p1CliScram = 0, p1Mismatch = 0, p1MaxMismatchStreak = 0, p1CurStreak = 0;
            float p1MaxErr = 0f, p1MaxSrvVy = 0f;

            for (int t = 0; t < 150; t++)
            {
                float aimX = srv.X + MathF.Sin(bestYaw) * 40f;
                float aimZ = srv.Z + MathF.Cos(bestYaw) * 40f;
                client.SubmitLocalInput(new PlayerInput(1f, 0f, aimX, aimZ, false, false, Brake: true, VerticalThrottle: 1f), true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                Thread.Sleep(1);
                if (srv.VelY > p1MaxSrvVy) p1MaxSrvVy = srv.VelY;

                if (t >= 6)
                {
                    bool sScram = srv.IsScrambling;
                    bool cScram = client.LocalContender.IsScrambling;
                    if (sScram) p1SrvScram++;
                    if (cScram) p1CliScram++;
                    if (sScram && !cScram)
                    {
                        p1Mismatch++;
                        p1CurStreak++;
                        if (p1CurStreak > p1MaxMismatchStreak) p1MaxMismatchStreak = p1CurStreak;
                    }
                    else
                    {
                        p1CurStreak = 0;
                    }
                    float err = Vector3.Distance(
                        new Vector3(srv.X, srv.Y, srv.Z),
                        new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z));
                    if (err > p1MaxErr) p1MaxErr = err;
                }
            }

            float p1GainY = srv.Y - p1StartY;
            _output.WriteLine($"MP Continuous Scramble: gainY={p1GainY:F2}m, maxSrvVy={p1MaxSrvVy:F2}m/s, srvScram={p1SrvScram}, cliScram={p1CliScram}, mismatch={p1Mismatch} (maxStreak={p1MaxMismatchStreak}), maxPredErr={p1MaxErr:F4}m");

            // Phase 2: 10-tick pause mid-climb + resume (reproduces Soul #1 SyncIdleReconciledPose blast-arc lockout)
            ResetToPocket();
            int p2ResumeSrvScram = 0, p2ResumeCliScram = 0, p2ResumeMaxLockoutStreak = 0, p2CurLockout = 0;
            float p2ResumeMaxErr = 0f;

            for (int t = 0; t < 180; t++)
            {
                bool inPause = t >= 40 && t < 50; // 10-tick idle pause so _unackedInputs drains & SyncIdleReconciledPose runs!
                float aimX = srv.X + MathF.Sin(bestYaw) * 40f;
                float aimZ = srv.Z + MathF.Cos(bestYaw) * 40f;
                var inp = inPause
                    ? new PlayerInput(0f, 0f, aimX, aimZ, false, false, Brake: false, VerticalThrottle: 0f)
                    : new PlayerInput(1f, 0f, aimX, aimZ, false, false, Brake: true, VerticalThrottle: 1f);

                client.SubmitLocalInput(inp, true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                Thread.Sleep(1);

                if (t >= 56)
                {
                    bool sScram = srv.IsScrambling;
                    bool cScram = client.LocalContender.IsScrambling;
                    if (sScram) p2ResumeSrvScram++;
                    if (cScram) p2ResumeCliScram++;
                    if (sScram && !cScram)
                    {
                        p2CurLockout++;
                        if (p2CurLockout > p2ResumeMaxLockoutStreak) p2ResumeMaxLockoutStreak = p2CurLockout;
                    }
                    else
                    {
                        p2CurLockout = 0;
                    }
                    float err = Vector3.Distance(
                        new Vector3(srv.X, srv.Y, srv.Z),
                        new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z));
                    if (err > p2ResumeMaxErr) p2ResumeMaxErr = err;
                }
            }

            _output.WriteLine($"MP Pause+Resume Scramble: postResumeSrvScram={p2ResumeSrvScram}, postResumeCliScram={p2ResumeCliScram}, maxLockoutStreak={p2ResumeMaxLockoutStreak}, maxPredErr={p2ResumeMaxErr:F4}m");

            Assert.True(p1SrvScram >= 60, $"Server should actively scramble on Sion climb: {p1SrvScram}");
            Assert.True(p1MaxMismatchStreak <= 3, $"Client must not drop IsScrambling during continuous climb (maxStreak={p1MaxMismatchStreak})");
            Assert.True(p1MaxErr <= 0.06f, $"Client continuous climb predErr too high: {p1MaxErr:F4}m > 0.06m");

            Assert.True(p2ResumeSrvScram >= 60, $"Server should resume scrambling after 10-tick pause: {p2ResumeSrvScram}");
            Assert.True(p2ResumeMaxLockoutStreak <= 3, $"SyncIdleReconciledPose must NOT lock out client scramble after pause (maxLockoutStreak={p2ResumeMaxLockoutStreak})");
            Assert.True(p2ResumeMaxErr <= 0.06f, $"Client post-resume predErr too high: {p2ResumeMaxErr:F4}m > 0.06m");
        }

        [Fact]
        public void Multiplayer_WalkerVerticalLedgeHoist_True1Point75MpsHoistReconcilesWithoutBlastArcLockout()
        {
            // Explicitly reproduce Soul Pass #1's HIGH finding on a TRUE discrete vertical ledge hoist (vy ~ 1.75 m/s)
            // using a deterministic Sion vertical retaining edge whose step height sits inside Spectre's [1.3, 2.15m] hoist reach.
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "VerticalHoistPilot");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            static bool PumpUntil(ServerMatchHost h, RemoteArenaSession c, Func<bool> pred, ref long tMs, int maxMs)
            {
                long deadline = tMs + maxMs;
                while (tMs < deadline)
                {
                    if (pred()) return true;
                    tMs += 16;
                    h.StepOnce(tMs);
                    c.BeginRenderFrame(1.0 / 60.0, 1f);
                    Thread.Sleep(1);
                }
                return pred();
            }

            Assert.True(PumpUntil(host, client, () => client.IsJoined, ref nowMs, 5000));
            int slot = client.LocalContenderId;
            var srv = host.Session.State.Contenders[slot];

            // Park all other slots far away as idle humans
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                if (i == slot) continue;
                host.Session.SetHumanSlot(i, isHuman: true);
                host.Session.SetHumanInput(i, new PlayerInput(0f, 0f, 0f, 0f, false, false, Brake: true));
                host.Session.SetContenderPose(i, -346f + i * 8f, -118f, 0f);
            }

            // Scan a real deterministic Sion 1.2..2.1m vertical retaining ledge (flat ground -> flat street/roof top)
            // around Sion's urban hills so BOTH ServerMatchHost and RemoteArenaSession share identical static geometry!
            var terrain = host.Session.State.Terrain;
            var streets = host.Session.State.SionMap!.Streets;
            var city = host.Session.State.SionCity!;
            float bestStartX = 0f, bestStartZ = 0f, bestYaw = 0f, bestStepH = -1f;
            float[] searchCentersX = { 94f, 460f, -150f, 250f, -346f };
            float[] searchCentersZ = { 39f, 295f, -200f, -130f, -118f };
            for (int cIdx = 0; cIdx < searchCentersX.Length && bestStepH < 1.55f; cIdx++)
            {
                float scx = searchCentersX[cIdx];
                float scz = searchCentersZ[cIdx];
                host.Session.TileSync.SyncWindow(host.Session.World, terrain, scx, scz, halfTileRadius: 1);
                host.Session.TileSync.SyncStreetWindow(host.Session.World, streets, scx, scz, halfTileRadius: 1, terrain);
                host.Session.TileSync.SyncBuildingWindow(host.Session.World, city, scx, scz, halfTileRadius: 1);
                host.Session.World.Step(ArenaSession.FixedDt, 1);

                for (float wz = scz - 40f; wz <= scz + 40f && bestStepH < 1.55f; wz += 4f)
                {
                    for (float wx = scx - 40f; wx <= scx + 40f && bestStepH < 1.55f; wx += 4f)
                    {
                        float ty0 = terrain.SampleHeight(wx, wz);
                        var (_, ny0, _) = terrain.SampleNormal(wx, wz);
                        if (ny0 < 0.85f) continue;
                        var h0 = host.Session.World.CastRayClosest((wx, ty0 + 30f, wz), (0f, -40f, 0f));
                        if (!h0.Hit || Box3DPhysicsTileSync.IsBuildingTileStableId(h0.StableId)) continue;
                        float baseY = h0.Point.Y;
                        if (h0.Normal.Y < 0.85f) continue;

                        for (int k = 0; k < 4; k++)
                        {
                            float yaw = k * (MathF.PI * 0.5f);
                            float fx = MathF.Sin(yaw);
                            float fz = MathF.Cos(yaw);
                            // Check if 2.0m ahead has a crisp 1.25..2.10m vertical ledge with flat walkable top (ny >= 0.86)
                            var hMid = host.Session.World.CastRayClosest((wx + fx * 1.4f, baseY + 12f, wz + fz * 1.4f), (0f, -20f, 0f));
                            var hTop = host.Session.World.CastRayClosest((wx + fx * 2.4f, baseY + 12f, wz + fz * 2.4f), (0f, -20f, 0f));
                            var hBack = host.Session.World.CastRayClosest((wx - fx * 1.5f, baseY + 12f, wz - fz * 1.5f), (0f, -20f, 0f));
                            if (!hTop.Hit || !hBack.Hit) continue;
                            if (Box3DPhysicsTileSync.IsBuildingTileStableId(hTop.StableId) || Box3DPhysicsTileSync.IsBuildingTileStableId(hBack.StableId)) continue;
                            if (hTop.Normal.Y < 0.88f || hBack.Normal.Y < 0.82f) continue;
                            if (MathF.Abs(hBack.Point.Y - baseY) > 0.35f) continue;
                            float stepH = hTop.Point.Y - baseY;
                            if (stepH < 1.25f || stepH > 2.15f) continue;
                            // Confirm wall face (not gentle ramp): midpoint either still low or steep wall
                            bool steepStep = !hMid.Hit || hMid.Normal.Y < 0.65f || (hTop.Point.Y - hMid.Point.Y) > 0.85f || (hMid.Point.Y - baseY) > 0.85f;
                            if (steepStep && stepH > bestStepH)
                            {
                                bestStepH = stepH;
                                bestStartX = wx;
                                bestStartZ = wz;
                                bestYaw = yaw;
                            }
                        }
                    }
                }
            }
            _output.WriteLine($"Found deterministic Sion vertical ledge: ({bestStartX:F1},{bestStartZ:F1}) yaw={bestYaw:F2} stepH={bestStepH:F2}m");

            host.Session.SetContenderPose(slot, -346f, -118f, 0f);
            host.Session.State.SpawnChassisDrop(-346f, -118f, Catalog.Spectre);
            Assert.True(host.Session.TrySwapNearbyChassis(slot));
            Assert.True(bestStepH >= 1.25f, $"Expected a deterministic Sion vertical ledge in [1.25, 2.15m], found {bestStepH:F2}m");

            void ResetToLedge()
            {
                host.Session.SetContenderPose(slot, bestStartX, bestStartZ, bestYaw);
                for (int i = 0; i < 18; i++)
                {
                    client.SubmitLocalInput(new PlayerInput(0f, 0f, bestStartX, bestStartZ, false, false, Brake: true), true);
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    client.BeginRenderFrame(1.0 / 60.0, 1f);
                    Thread.Sleep(1);
                }
            }

            // Phase 1: Continuous [Space]+W hoist
            ResetToLedge();
            float p1StartY = srv.Y;
            float p1MaxSrvVy = 0f, p1MaxErr = 0f;
            int p1SrvScram = 0, p1CliScram = 0, p1MaxMismatchStreak = 0, p1CurStreak = 0;

            for (int t = 0; t < 180; t++)
            {
                float aimX = srv.X + MathF.Sin(bestYaw) * 40f;
                float aimZ = srv.Z + MathF.Cos(bestYaw) * 40f;
                client.SubmitLocalInput(new PlayerInput(1f, 0f, aimX, aimZ, false, false, Brake: true, VerticalThrottle: 1f), true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                Thread.Sleep(1);
                if (srv.VelY > p1MaxSrvVy) p1MaxSrvVy = srv.VelY;

                if (t >= 6)
                {
                    if (srv.IsScrambling) p1SrvScram++;
                    if (client.LocalContender.IsScrambling) p1CliScram++;
                    if (srv.IsScrambling && !client.LocalContender.IsScrambling)
                    {
                        p1CurStreak++;
                        if (p1CurStreak > p1MaxMismatchStreak) p1MaxMismatchStreak = p1CurStreak;
                    }
                    else p1CurStreak = 0;

                    float err = Vector3.Distance(
                        new Vector3(srv.X, srv.Y, srv.Z),
                        new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z));
                    if (err > p1MaxErr) p1MaxErr = err;
                }
            }
            float p1PeakGainY = srv.Y - p1StartY;
            _output.WriteLine($"MP Vertical Hoist Continuous: end=({srv.X:F1},{srv.Y:F2},{srv.Z:F1}) gainY={p1PeakGainY:F2}m, maxSrvVy={p1MaxSrvVy:F2}m/s, srvScram={p1SrvScram}, cliScram={p1CliScram}, maxMismatchStreak={p1MaxMismatchStreak}, maxPredErr={p1MaxErr:F4}m");

            // Phase 2: Mid-hoist 10-tick input pause (triggers SyncIdleReconciledPose during hoist) + resume
            ResetToLedge();
            float p2StartY = srv.Y;
            int pauseStartTick = -1;
            int p2PostSrvScram = 0, p2PostCliScram = 0, p2MaxLockout = 0, p2CurLockout = 0;
            float p2MaxSrvVy = 0f, p2PostMaxErr = 0f;

            for (int t = 0; t < 240; t++)
            {
                if (pauseStartTick < 0 && srv.VelY > 1.25f && srv.Y > p2StartY + 0.30f)
                {
                    pauseStartTick = t;
                }
                bool inPause = pauseStartTick >= 0 && t >= pauseStartTick && t < pauseStartTick + 10;
                float aimX = srv.X + MathF.Sin(bestYaw) * 40f;
                float aimZ = srv.Z + MathF.Cos(bestYaw) * 40f;
                var inp = inPause
                    ? new PlayerInput(0f, 0f, aimX, aimZ, false, false, Brake: false, VerticalThrottle: 0f)
                    : new PlayerInput(1f, 0f, aimX, aimZ, false, false, Brake: true, VerticalThrottle: 1f);

                client.SubmitLocalInput(inp, true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                Thread.Sleep(1);
                if (srv.VelY > p2MaxSrvVy) p2MaxSrvVy = srv.VelY;

                if (pauseStartTick >= 0 && t >= pauseStartTick + 16)
                {
                    if (srv.IsScrambling) p2PostSrvScram++;
                    if (client.LocalContender.IsScrambling) p2PostCliScram++;
                    if (srv.IsScrambling && !client.LocalContender.IsScrambling)
                    {
                        p2CurLockout++;
                        if (p2CurLockout > p2MaxLockout) p2MaxLockout = p2CurLockout;
                    }
                    else p2CurLockout = 0;

                    float err = Vector3.Distance(
                        new Vector3(srv.X, srv.Y, srv.Z),
                        new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z));
                    if (err > p2PostMaxErr) p2PostMaxErr = err;
                }
            }

            _output.WriteLine($"MP Vertical Hoist Pause+Resume (pausedAt={pauseStartTick}): endY={srv.Y:F2} (start={p2StartY:F2}), maxSrvVy={p2MaxSrvVy:F2}m/s, postSrvScram={p2PostSrvScram}, postCliScram={p2PostCliScram}, maxLockout={p2MaxLockout}, postMaxPredErr={p2PostMaxErr:F4}m");

            Assert.True(p1MaxSrvVy >= 1.35f, $"Phase 1 must trigger genuine vertical hoist (vy >= 1.35 m/s), got {p1MaxSrvVy:F2} m/s");
            Assert.True(p1MaxMismatchStreak <= 3, $"Continuous vertical hoist client IsScrambling lockout: maxStreak={p1MaxMismatchStreak}");
            Assert.True(p1MaxErr <= 0.06f, $"Continuous vertical hoist maxPredErr too high: {p1MaxErr:F4}m > 0.06m");

            Assert.True(pauseStartTick >= 0, "Phase 2 must hit genuine mid-hoist pause trigger (vy > 1.25 m/s)");
            Assert.True(p2PostSrvScram >= 30, $"Server must resume hoist/scramble after 10-tick pause: {p2PostSrvScram}");
            Assert.True(p2MaxLockout <= 3, $"SyncIdleReconciledPose must NOT lock out client scramble after mid-hoist pause (maxLockout={p2MaxLockout})");
            Assert.True(p2PostMaxErr <= 0.06f, $"Post-resume vertical hoist maxPredErr too high: {p2PostMaxErr:F4}m > 0.06m");
        }

        [Theory]
        [InlineData("anvil")]
        [InlineData("jackal")]
        public void GroundDrive_BlockedOnSteepCliff_AndSpaceSteerInPlace_DoNotInjectScrambleClimbHeat(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));
            Assert.Equal(1.0f, ContenderScramble.ComputeEngineHeatMultiplier(spec, scrambleActive: true, throttleCmd: 1f, blockedBySteepCliff: true), precision: 3);
            Assert.Equal(0.0f, ContenderScramble.ComputeEngineHeatMultiplier(spec, scrambleActive: true, throttleCmd: 0f, blockedBySteepCliff: false), precision: 3);
            Assert.Equal(ContenderScramble.GroundDriveHeatMultiplier, ContenderScramble.ComputeEngineHeatMultiplier(spec, scrambleActive: true, throttleCmd: 1f, blockedBySteepCliff: false), precision: 3);

            var flat = BuildSyntheticHeightmap(120f, 121, (_, _) => 0f);
            float normalHeatDelta;
            {
                var (fw, fb, fc, fws) = SpawnContenderOnSyntheticWorld(spec, flat, 0f, -20f, 0f);
                using (fw)
                {
                    var state = WrapSingleContenderState(fc, flat.Terrain);
                    float t0 = GetEngineTemp(fc.Grid);
                    for (int t = 0; t < 120; t++)
                    {
                        StepSyntheticContender(state, fc, fw, fb, flat.Terrain, fws,
                            new PlayerInput(1f, 0f, 0f, 50f, false, false, false, VerticalThrottle: 0f));
                    }
                    normalHeatDelta = GetEngineTemp(fc.Grid) - t0;
                }
            }

            float unblockedClimbHeatDelta;
            {
                var (cw, cb, cc, cws) = SpawnContenderOnSyntheticWorld(spec, flat, 0f, -20f, 0f);
                using (cw)
                {
                    var state = WrapSingleContenderState(cc, flat.Terrain);
                    float t0 = GetEngineTemp(cc.Grid);
                    for (int t = 0; t < 120; t++)
                    {
                        StepSyntheticContender(state, cc, cw, cb, flat.Terrain, cws,
                            new PlayerInput(1f, 0f, 0f, 50f, false, false, Brake: true, VerticalThrottle: 1f));
                    }
                    unblockedClimbHeatDelta = GetEngineTemp(cc.Grid) - t0;
                }
            }

            // SPC+A/D in place (throttle = 0) must inject zero climb heat
            {
                var (sw, sb, sc, sws) = SpawnContenderOnSyntheticWorld(spec, flat, 0f, -20f, 0f);
                using (sw)
                {
                    var state = WrapSingleContenderState(sc, flat.Terrain);
                    float t0 = GetEngineTemp(sc.Grid);
                    for (int t = 0; t < 120; t++)
                    {
                        StepSyntheticContender(state, sc, sw, sb, flat.Terrain, sws,
                            new PlayerInput(0f, 1f, 0f, 50f, false, false, Brake: true, VerticalThrottle: 1f));
                    }
                    float steerHeatDelta = GetEngineTemp(sc.Grid) - t0;
                    Assert.True(steerHeatDelta <= 0.05f,
                        $"{chassisId}: SPC+A/D in place must not inject climb heat (delta={steerHeatDelta:F2}C)");
                }
            }

            // Tall 76 deg cliff (>58 deg and >> lipReach): SPC+W must brake and inject <= 1.0x heat (no 3.2x roast)
            var cliff = BuildSyntheticHeightmap(120f, 241, (_, z) =>
            {
                if (z <= 0f) return 0f;
                if (z >= 2.0f) return 8.0f;
                return 8.0f * (z / 2.0f);
            });
            var (kw, kb, kc, kws) = SpawnContenderOnSyntheticWorld(spec, cliff, 0f, -(spec.HalfLength + 0.55f), 0f);
            using (kw)
            {
                var state = WrapSingleContenderState(kc, cliff.Terrain);
                float t0 = GetEngineTemp(kc.Grid);
                for (int t = 0; t < 120; t++)
                {
                    StepSyntheticContender(state, kc, kw, kb, cliff.Terrain, kws,
                        new PlayerInput(1f, 0f, 0f, 50f, false, false, Brake: true, VerticalThrottle: 1f));
                }
                float cliffHeatDelta = GetEngineTemp(kc.Grid) - t0;
                Assert.True(kc.Z < 1.5f, $"{chassisId}: expected steep 76 deg cliff to block advance, got Z={kc.Z:F2}");
                Assert.True(cliffHeatDelta <= normalHeatDelta * 1.15f && cliffHeatDelta < unblockedClimbHeatDelta * 0.55f,
                    $"{chassisId}: blocked SPC+W cliff heat must stay <= normal 1.0x ({normalHeatDelta:F2}C), not 3.2x ({unblockedClimbHeatDelta:F2}C); got {cliffHeatDelta:F2}C");
            }
        }

        [Theory]
        [InlineData("anvil")]
        [InlineData("jackal")]
        public void GroundDrive_MidairRampLaunch_ZeroesYawSteerAndTraction_WhileVtolKeepsMidairYaw(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));
            var flat = BuildSyntheticHeightmap(200f, 101, (_, _) => 0f);
            var (world, body, c, ws) = SpawnContenderOnSyntheticWorld(spec, flat, 0f, -20f, yawRad: 0f, extraSpawnY: 22f);
            using (world)
            {
                var state = WrapSingleContenderState(c, flat.Terrain);
                int lane = body.Lane;
                world.SetBodyMotion(body, linearVelocity: (0f, 0f, 10f), angularVelocity: (0f, 2.5f, 0f));

                float prevAbsYawRate = MathF.Abs(world.View.AngularVelocityY[lane]);
                for (int t = 0; t < 30; t++)
                {
                    StepSyntheticContender(state, c, world, body, flat.Terrain, ws,
                        new PlayerInput(1f, 1f, 50f, 50f, false, false, Brake: false, VerticalThrottle: 1f),
                        injectHeat: false);
                    float curAbsYawRate = MathF.Abs(world.View.AngularVelocityY[lane]);
                    Assert.True(curAbsYawRate <= prevAbsYawRate + 1e-3f,
                        $"{chassisId}: midair yaw rate must damp monotonically without helicopter steering (tick={t}, prev={prevAbsYawRate:F3}, cur={curAbsYawRate:F3})");
                    prevAbsYawRate = curAbsYawRate;
                }
                Assert.True(prevAbsYawRate < 1.8f, $"{chassisId}: expected midair yaw rate to damp from 2.5 rad/s, got {prevAbsYawRate:F3}");
                Assert.True(world.View.VelocityZ[lane] <= 10.05f,
                    $"{chassisId}: expected 0 midair traction (vz <= 10.05), got {world.View.VelocityZ[lane]:F3}");
            }

            // VTOL contender must keep full midair yaw steering authority
            var (vWorld, vBody, vC, vWs) = SpawnContenderOnSyntheticWorld(Catalog.Hornet, flat, 0f, 0f, yawRad: 0f, extraSpawnY: 20f);
            using (vWorld)
            {
                vC.TargetHoverAltY = 20f;
                var vState = WrapSingleContenderState(vC, flat.Terrain);
                for (int t = 0; t < 20; t++)
                {
                    StepSyntheticContender(vState, vC, vWorld, vBody, flat.Terrain, vWs,
                        new PlayerInput(1f, 1f, 50f, 50f, false, false, Brake: false, VerticalThrottle: 0f),
                        injectHeat: false);
                }
                Assert.True(MathF.Abs(vWorld.View.AngularVelocityY[vBody.Lane]) > 0.5f,
                    $"Expected VTOL Hornet to keep midair yaw torque, got angVelY={vWorld.View.AngularVelocityY[vBody.Lane]:F3}");
            }
        }

        [Fact]
        public void GroundDrive_DitchLipAndBox3DBellySupport_CrossesWithoutHoldingSpace()
        {
            // Part A1: Narrow ditch (corners drop into ditch while edge-midpoints/belly carry tank across without SPC)
            var ridgeTerrain = BuildSyntheticHeightmap(120f, 241, (_, z) =>
            {
                float az = MathF.Abs(z);
                if (az >= 1.2f) return 0f;
                return -0.75f * (1f - az / 1.2f);
            });
            {
                var (w, b, c, ws) = SpawnContenderOnSyntheticWorld(Catalog.Anvil, ridgeTerrain, 0f, -5.5f, yawRad: 0f);
                using (w)
                {
                    var state = WrapSingleContenderState(c, ridgeTerrain.Terrain);
                    for (int t = 0; t < 300; t++)
                    {
                        StepSyntheticContender(state, c, w, b, ridgeTerrain.Terrain, ws,
                            new PlayerInput(1f, 0f, 0f, 60f, false, false, Brake: false, VerticalThrottle: 0f),
                            injectHeat: false);
                    }
                    Assert.True(c.Z > 3.0f, $"Expected Anvil to cross high-centering berm crest without SPC, ended at Z={c.Z:F2}");
                }
            }

            // Part A2: Steep >58 deg short ditch lip <= lipReach under SPC+W is NOT falsely blocked by steep-cliff guard
            var shortSteepLip = BuildSyntheticHeightmap(120f, 241, (_, z) =>
            {
                if (z <= 0f) return 0f;
                if (z >= 0.35f) return 0.65f;
                return 0.65f * (z / 0.35f);
            });
            {
                var (w, b, c, ws) = SpawnContenderOnSyntheticWorld(Catalog.Anvil, shortSteepLip, 0f, -4.0f, yawRad: 0f);
                using (w)
                {
                    var state = WrapSingleContenderState(c, shortSteepLip.Terrain);
                    for (int t = 0; t < 360; t++)
                    {
                        StepSyntheticContender(state, c, w, b, shortSteepLip.Terrain, ws,
                            new PlayerInput(1f, 0f, 0f, 60f, false, false, Brake: true, VerticalThrottle: 1f),
                            injectHeat: false);
                    }
                    Assert.True(c.Z > 1.5f, $"Expected Anvil to climb short 61 deg ditch lip (0.65m <= lipReach) with SPC+W, ended at Z={c.Z:F2}");
                }
            }

            // Part B: Narrow static Box3D ridge/slab where 4 corners overhang (groundedCorners == 0) grants traction without SPC
            var flat = BuildSyntheticHeightmap(120f, 121, (_, _) => 0f);
            {
                const float beamTopY = 0.80f;
                var (w, b, c, ws) = SpawnContenderOnSyntheticWorld(Catalog.Anvil, flat, 0f, 0f, yawRad: 0f, extraSpawnY: beamTopY + 0.02f);
                using (w)
                {
                    float beamHalfW = Catalog.Anvil.HalfWidth * 0.55f;
                    w.AddStaticBox(
                        1UL, // GroundStableId
                        (0f, beamTopY * 0.5f, 6.0f),
                        (beamHalfW, beamTopY * 0.5f, 10.0f),
                        friction: 0.25f,
                        restitution: 0.0f);

                    var state = WrapSingleContenderState(c, flat.Terrain);
                    for (int t = 0; t < 180; t++)
                    {
                        StepSyntheticContender(state, c, w, b, flat.Terrain, ws,
                            new PlayerInput(1f, 0f, 0f, 60f, false, false, Brake: false, VerticalThrottle: 0f),
                            injectHeat: false);
                    }
                    Assert.True(c.Z > 3.0f && c.Speed > 1.5f,
                        $"Expected Anvil perched on narrow Box3D beam to drive cleanly without SPC, got Z={c.Z:F2} speed={c.Speed:F2}");
                }
            }
        }

        [Theory]
        [InlineData("anvil")]
        [InlineData("jackal")]
        public void GroundDrive_PlainReverseDownSteepBank_DoesNotTriggerCliffLockout(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));
            // ~40.4 deg upward bank in +Z (ny = 0.7618 < NormalGroundDriveCliffGuardNy 0.78f)
            const float bankSlope = 0.85f;
            var bank = BuildSyntheticHeightmap(120f, 241, (_, z) => z <= -40f ? 0f : MathF.Min(60f, (z + 40f) * bankSlope));

            float RunBank(float throttleCmd)
            {
                var (w, b, c, ws) = SpawnContenderOnSyntheticWorld(spec, bank, 0f, 0f, yawRad: 0f);
                using (w)
                {
                    var state = WrapSingleContenderState(c, bank.Terrain);
                    for (int t = 0; t < 120; t++)
                    {
                        StepSyntheticContender(state, c, w, b, bank.Terrain, ws,
                            new PlayerInput(throttleCmd, 0f, 0f, 60f, false, false, Brake: false, VerticalThrottle: 0f),
                            injectHeat: false);
                    }
                    return c.Z;
                }
            }

            float zIdle = RunBank(0f);
            float zPlainS = RunBank(-1f);
            _output.WriteLine($"{chassisId} steep bank reverse: zIdle={zIdle:F2}m, zPlainS={zPlainS:F2}m");
            Assert.True(zPlainS < zIdle - 2.0f,
                $"Expected {chassisId} plain S reverse downhill on ~40 deg bank to travel significantly further downhill than idle control (zPlainS={zPlainS:F2}, zIdle={zIdle:F2})");
        }

        [Theory]
        [InlineData("jackal")]
        [InlineData("ferret")]
        [InlineData("ironclad")]
        [InlineData("anvil")]
        public void GroundDrive_FlatSionStreetOverSteepBuriedDem_PlainWDrivesSmoothlyWithoutCliffLockout(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true)
            {
                RecordStepEvents = false,
                EnableNetworkPvs = false
            };

            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetHumanSlot(i, isHuman: true);
                session.SetHumanInput(i, new PlayerInput(0f, 0f, 0f, 0f, false, false, Brake: true));
                session.SetContenderPose(i, -346f + i * 8f, -118f, 0f);
            }

            var player = session.State.Contenders[0];
            session.State.SpawnChassisDrop(player.X, player.Z, spec);
            Assert.True(session.TrySwapNearbyChassis(0));

            var streetSpots = new (float X, float Z, string Label)[]
            {
                (-84.0f, -356.0f, "Sion street (-84, -356)"),
                (180.0f, -60.0f,  "Sion street (180, -60)"),
                (-280.0f, 760.0f, "Sion elevated street (-280, 760)"),
                (264.0f, 496.0f,  "Sion elevated street (264, 496)")
            };

            foreach (var spot in streetSpots)
            {
                // Ensure tile & street mesh are resident before picking unobstructed uphill-wrt-DEM street heading
                session.SetContenderPose(0, spot.X, spot.Z, 0f);
                session.Step();

                var (dnx, dny, dnz) = session.State.Terrain.SampleNormal(spot.X, spot.Z);
                Vector2 demDownHoriz = new(dnx, dnz);
                bool hasDemSlope = demDownHoriz.LengthSquared() > 1e-4f;
                if (hasDemSlope) demDownHoriz = Vector2.Normalize(demDownHoriz);

                float bestYaw = 0f;
                float bestRun = float.NegativeInfinity;
                float bestUpDot = 0f;
                for (int k = 0; k < 16; k++)
                {
                    float a = (k / 16f) * MathF.Tau;
                    float fx = MathF.Sin(a);
                    float fz = MathF.Cos(a);
                    float upDot = hasDemSlope ? -(fx * demDownHoriz.X + fz * demDownHoriz.Y) : 1f;
                    if (upDot <= 0.25f)
                    {
                        continue;
                    }
                    var fwdRay = session.World.CastRayClosest((spot.X, player.Y + 0.25f, spot.Z), (fx * 12.0f, 0f, fz * 12.0f));
                    if (fwdRay.Hit && (Box3DPhysicsTileSync.IsBuildingTileStableId(fwdRay.StableId) || Box3DPhysicsTileSync.IsTreeTileStableId(fwdRay.StableId)))
                    {
                        continue;
                    }
                    var aheadStreet = session.World.CastRayClosest((spot.X + fx * 6.0f, player.Y + 3.0f, spot.Z + fz * 6.0f), (0f, -8.0f, 0f));
                    if (aheadStreet.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(aheadStreet.StableId) && aheadStreet.Normal.Y >= 0.90f)
                    {
                        float clear = fwdRay.Hit ? fwdRay.Fraction * 12.0f : 12.0f;
                        if (clear > bestRun)
                        {
                            bestRun = clear;
                            bestYaw = a;
                            bestUpDot = upDot;
                        }
                    }
                }
                Assert.True(bestRun > 0f, $"Expected an unobstructed uphill-wrt-DEM street heading at {spot.Label}");

                session.SetContenderPose(0, spot.X, spot.Z, bestYaw);
                Vector3 startPos = new(player.X, player.Y, player.Z);
                for (int t = 0; t < 120; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1f, Steer: 0f,
                        AimWorldX: player.X + MathF.Sin(bestYaw) * 40f,
                        AimWorldZ: player.Z + MathF.Cos(bestYaw) * 40f,
                        Fire: false, InteractPickup: false, Brake: false, VerticalThrottle: 0f));
                    session.Step();
                }

                float disp = MathF.Sqrt((player.X - startPos.X) * (player.X - startPos.X) + (player.Z - startPos.Z) * (player.Z - startPos.Z));
                _output.WriteLine($"[{chassisId}] {spot.Label} yaw={bestYaw:F2} demNy={dny:F3} upDot={bestUpDot:F2}: disp={disp:F2}m end=({player.X:F1},{player.Y:F2},{player.Z:F1}) speed={player.Speed:F2}");
                Assert.True(disp >= 5.0f,
                    $"Expected {chassisId} plain W on flat {spot.Label} over buried DEM to drive smoothly without cliff lockout (disp={disp:F2}m < 5.0m)");
            }
        }

        private sealed class FixedGoalNavBrain : IBotBrain
        {
            private readonly BotNavigationController _nav = new();
            private readonly float _goalX;
            private readonly float _goalZ;
            public bool SawRecovery { get; private set; }
            public bool SawReverseInRecovery { get; private set; }

            public FixedGoalNavBrain(float goalX, float goalZ)
            {
                _goalX = goalX;
                _goalZ = goalZ;
            }

            public string Id => "test_fixed_goal_nav";
            public string DisplayName => "Test Fixed Goal Nav";
            public string StrategySummary => "Drives directly via BotNavigationController to a fixed Sion route goal.";

            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
            {
                _nav.Reset(slotId);
                SawRecovery = false;
                SawReverseInRecovery = false;
            }

            public BotDecision Decide(in BotObservation obs)
            {
                _nav.BeginTick(in obs);
                var steering = _nav.SteerTowardGoal(
                    in obs,
                    _goalX,
                    _goalZ,
                    hasCombatTarget: false,
                    aimX: _goalX,
                    aimZ: _goalZ);
                if (steering.InUnstuckRecovery)
                {
                    SawRecovery = true;
                    if (steering.Throttle < -0.1f)
                    {
                        SawReverseInRecovery = true;
                    }
                }
                return new BotDecision(
                    Throttle: steering.Throttle,
                    Steer: steering.Steer,
                    AimWorldX: _goalX,
                    AimWorldZ: _goalZ,
                    Fire: false,
                    Brake: false,
                    AimWorldY: obs.Self.Position.Y,
                    VerticalThrottle: steering.VerticalThrottle,
                    ExtraSpreadRad: 0f,
                    FireGroupMask: 0);
            }
        }

        [Fact]
        public void Wheeled_SionDeadEndKTurn_AndNavigationSuite_PassAtLeast95Percent()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: false, skipInitialDrop: true)
            {
                RecordStepEvents = false,
                EnableNetworkPvs = false
            };

            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetHumanSlot(i, isHuman: true);
                session.SetHumanInput(i, new PlayerInput(0f, 0f, 0f, 0f, false, false, Brake: true));
                session.SetContenderPose(i, -680f + i * 6f, -680f, 0f);
            }

            var nav = session.State.Nav!;
            var bot = session.State.Contenders[0];
            var scratch = new NavAStarScratch();
            var path = new List<int>();

            // Part A: Find genuine Sion street spots facing a building wall ~3.5-5.0m ahead with >= 14m open street behind
            var deadEndSpots = new List<(float StartX, float StartZ, float Yaw, float GoalX, float GoalZ)>();
            var searchAnchors = new (float X, float Z)[]
            {
                (-84f, -356f), (180f, -60f), (-346f, -118f), (-210f, 80f), (60f, -220f), (-120f, 220f)
            };
            foreach (var (ax, az) in searchAnchors)
            {
                for (float dx = -60f; dx <= 60f && deadEndSpots.Count < 4; dx += 12f)
                {
                    for (float dz = -60f; dz <= 60f && deadEndSpots.Count < 4; dz += 12f)
                    {
                        float px = ax + dx;
                        float pz = az + dz;
                        if (!nav.IsWorldPassable(px, pz, MobilityKind.Wheeled) ||
                            !nav.IsInGiantComponent(nav.WorldToCellIndex(px, pz), MobilityKind.Wheeled))
                        {
                            continue;
                        }
                        session.SetContenderPose(0, px, pz, 0f);
                        session.Step();

                        for (int k = 0; k < 8; k++)
                        {
                            float yaw = k * (MathF.PI * 0.25f);
                            float fx = MathF.Sin(yaw);
                            float fz = MathF.Cos(yaw);
                            var fwdHit = session.World.CastRayClosest((px, bot.Y + 0.35f, pz), (fx * 7.0f, 0f, fz * 7.0f));
                            if (!fwdHit.Hit || !Box3DPhysicsTileSync.IsBuildingTileStableId(fwdHit.StableId))
                            {
                                continue;
                            }
                            float wallDist = fwdHit.Fraction * 7.0f;
                            if (wallDist < 3.0f || wallDist > 5.0f)
                            {
                                continue;
                            }
                            var rearHit = session.World.CastRayClosest((px, bot.Y + 0.35f, pz), (-fx * 18.0f, 0f, -fz * 18.0f));
                            if (rearHit.Hit)
                            {
                                continue;
                            }
                            float gx = px - fx * 22.0f;
                            float gz = pz - fz * 22.0f;
                            if (!nav.IsWorldPassable(gx, gz, MobilityKind.Wheeled) ||
                                !nav.FindPath(px, pz, gx, gz, MobilityKind.Wheeled, scratch, path))
                            {
                                continue;
                            }
                            deadEndSpots.Add((px, pz, yaw, gx, gz));
                            break;
                        }
                    }
                }
            }
            Assert.True(deadEndSpots.Count >= 2, $"Expected >= 2 Sion building dead-end K-turn test sites, found {deadEndSpots.Count}");

            foreach (var spec in new[] { Catalog.Jackal, Catalog.Mule })
            {
                session.State.SpawnChassisDrop(bot.X, bot.Z, spec);
                Assert.True(session.TrySwapNearbyChassis(0));

                for (int sIdx = 0; sIdx < Math.Min(2, deadEndSpots.Count); sIdx++)
                {
                    var spot = deadEndSpots[sIdx];
                    var brain = new FixedGoalNavBrain(spot.GoalX, spot.GoalZ);
                    session.SetBotBrain(0, brain);
                    session.SetContenderPose(0, spot.StartX, spot.StartZ, spot.Yaw);

                    bool escaped = false;
                    float minGoalDist = float.PositiveInfinity;
                    for (int t = 0; t < 540; t++)
                    {
                        session.Step();
                        float dGoal = MathF.Sqrt((bot.X - spot.GoalX) * (bot.X - spot.GoalX) + (bot.Z - spot.GoalZ) * (bot.Z - spot.GoalZ));
                        if (dGoal < minGoalDist) minGoalDist = dGoal;
                        if (dGoal <= 8.0f)
                        {
                            escaped = true;
                            break;
                        }
                    }

                    _output.WriteLine(
                        $"[Sion Dead-End K-Turn] {spec.Id,-6} spot#{sIdx} ({spot.StartX:F1},{spot.StartZ:F1}) -> ({spot.GoalX:F1},{spot.GoalZ:F1}): " +
                        $"escaped={escaped} minDist={minGoalDist:F2}m sawRecovery={brain.SawRecovery} sawReverse={brain.SawReverseInRecovery}");
                    Assert.True(brain.SawReverseInRecovery, $"{spec.Id} spot#{sIdx}: expected K-turn reverse leg when facing Sion wall");
                    Assert.True(escaped, $"{spec.Id} spot#{sIdx}: failed to escape Sion dead-end wall via K-turn (minDist={minGoalDist:F2}m)");
                }
            }

            // Part B: Sion urban navigation routes across Jackal & Mule (>= 95% pass without nose-lock)
            var routes = new List<(float Sx, float Sz, float Syaw, float Gx, float Gz)>();
            for (float ox = -360f; ox <= 360f && routes.Count < 12; ox += 48f)
            {
                for (float oz = -360f; oz <= 360f && routes.Count < 12; oz += 48f)
                {
                    if (!nav.IsWorldPassable(ox, oz, MobilityKind.Wheeled) ||
                        !nav.IsInGiantComponent(nav.WorldToCellIndex(ox, oz), MobilityKind.Wheeled) ||
                        session.State.Occupancy.IsBlocked(ox, oz, 2.0f))
                    {
                        continue;
                    }
                    bool tooClose = false;
                    for (int prev = 0; prev < routes.Count; prev++)
                    {
                        float pdx = routes[prev].Sx - ox;
                        float pdz = routes[prev].Sz - oz;
                        if (pdx * pdx + pdz * pdz < 96f * 96f)
                        {
                            tooClose = true;
                            break;
                        }
                    }
                    if (tooClose) continue;

                    for (int d = 0; d < 4; d++)
                    {
                        float ang = (d * 0.5f + 0.25f) * MathF.PI;
                        float gx = ox + MathF.Sin(ang) * 48f;
                        float gz = oz + MathF.Cos(ang) * 48f;
                        if (nav.IsWorldPassable(gx, gz, MobilityKind.Wheeled) &&
                            !session.State.Occupancy.IsBlocked(gx, gz, 2.0f) &&
                            nav.IsInGiantComponent(nav.WorldToCellIndex(gx, gz), MobilityKind.Wheeled) &&
                            nav.FindPath(ox, oz, gx, gz, MobilityKind.Wheeled, scratch, path) &&
                            path.Count >= 4 &&
                            path.Count <= 28)
                        {
                            nav.CellToWorld(path[^1], out float endX, out float endZ);
                            float endDx = endX - gx;
                            float endDz = endZ - gz;
                            if (endDx * endDx + endDz * endDz > 6.0f * 6.0f)
                            {
                                continue;
                            }
                            // Start angled 90 deg off from goal to force urban cornering / K-turn where constrained
                            routes.Add((ox, oz, MatchRules.NormalizeAngle(ang + 1.55f), gx, gz));
                            break;
                        }
                    }
                }
            }
            Assert.True(routes.Count >= 10, $"Expected >= 10 valid Sion urban routes, got {routes.Count}");

            int totalRuns = 0;
            int passedRuns = 0;
            var routeFailures = new List<string>();
            foreach (var spec in new[] { Catalog.Jackal, Catalog.Mule })
            {
                session.State.SpawnChassisDrop(bot.X, bot.Z, spec);
                Assert.True(session.TrySwapNearbyChassis(0));

                for (int rIdx = 0; rIdx < routes.Count; rIdx++)
                {
                    var r = routes[rIdx];
                    totalRuns++;
                    var brain = new FixedGoalNavBrain(r.Gx, r.Gz);
                    session.SetHumanSlot(0, isHuman: true);
                    session.SetContenderPose(0, r.Sx, r.Sz, r.Syaw);
                    for (int sTick = 0; sTick < 20; sTick++)
                    {
                        session.SetHumanInput(0, new PlayerInput(0f, 0f, r.Sx + MathF.Sin(r.Syaw) * 20f, r.Sz + MathF.Cos(r.Syaw) * 20f, false, false, Brake: true));
                        session.Step();
                    }
                    session.SetHumanSlot(0, isHuman: false);
                    session.SetBotBrain(0, brain);
                    session.SetContenderPose(0, r.Sx, r.Sz, r.Syaw);

                    bool reached = false;
                    float bestDist = float.PositiveInfinity;
                    for (int t = 0; t < 900; t++)
                    {
                        session.Step();
                        float d = MathF.Sqrt((bot.X - r.Gx) * (bot.X - r.Gx) + (bot.Z - r.Gz) * (bot.Z - r.Gz));
                        if (d < bestDist) bestDist = d;
                        if (d <= 10.5f)
                        {
                            reached = true;
                            break;
                        }
                    }

                    if (reached)
                    {
                        passedRuns++;
                    }
                    else
                    {
                        routeFailures.Add($"{spec.Id} route#{rIdx} ({r.Sx:F0},{r.Sz:F0})->({r.Gx:F0},{r.Gz:F0}) bestDist={bestDist:F1}m");
                    }
                }
            }

            double passRate = totalRuns > 0 ? (double)passedRuns / totalRuns : 0.0;
            _output.WriteLine($"[Sion Urban Nav Suite] {passedRuns}/{totalRuns} ({passRate * 100.0:F1}%) passed; failures: {string.Join("; ", routeFailures)}");
            Assert.True(passRate >= 0.95, $"Expected >= 95% Sion urban navigation pass rate, got {passedRuns}/{totalRuns} ({passRate * 100.0:F1}%): {string.Join("; ", routeFailures)}");
        }
    }
}
