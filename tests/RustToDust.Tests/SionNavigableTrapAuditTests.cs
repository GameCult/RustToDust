using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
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
            Assert.Equal(5, ServerMatchHost.ProtocolVersion);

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

            // WalkerCheckpoint roundtrip must preserve scramble climb state cleanly for rollback replay
            var ws = new WalkerState(Catalog.Spectre)
            {
                IsScrambling = true,
                IsScrambleClimbing = true,
                ScrambleTargetTopY = 14.25f,
                ScrambleDir = new Vector3(0.6f, 0f, 0.8f),
                ScrambleClimbTimer = 0.85f,
                LastScrambleEndedAt = 12.4f
            };
            var cp = ws.CaptureCheckpoint();
            var ws2 = new WalkerState(Catalog.Spectre);
            ws2.RestoreCheckpoint(in cp);
            Assert.True(ws2.IsScrambling);
            Assert.True(ws2.IsScrambleClimbing);
            Assert.Equal(14.25f, ws2.ScrambleTargetTopY, precision: 4);
            Assert.Equal(new Vector3(0.6f, 0f, 0.8f), ws2.ScrambleDir);
            Assert.Equal(0.85f, ws2.ScrambleClimbTimer, precision: 4);
            Assert.Equal(12.4f, ws2.LastScrambleEndedAt, precision: 4);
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

            static bool[] RunBfs(int n, float[] surfY, bool[] blocked, int seedIdx, float maxRise4, float maxRise8, bool reverse)
            {
                var vis = new bool[n * n];
                var q = new Queue<int>(65536);
                vis[seedIdx] = true;
                q.Enqueue(seedIdx);
                ReadOnlySpan<int> dxs = stackalloc int[] { -1, 1, 0, 0, -1, -1, 1, 1 };
                ReadOnlySpan<int> dzs = stackalloc int[] { 0, 0, -1, 1, -1, 1, -1, 1 };
                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    int cz = cur / n;
                    int cx = cur - cz * n;
                    float yc = surfY[cur];
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + dxs[k];
                        int nz = cz + dzs[k];
                        if ((uint)nx >= (uint)n || (uint)nz >= (uint)n) continue;
                        int next = nz * n + nx;
                        if (blocked[next] || vis[next]) continue;
                        float mr = k < 4 ? maxRise4 : maxRise8;
                        float dy = reverse ? (yc - surfY[next]) : (surfY[next] - yc);
                        if (dy <= mr)
                        {
                            vis[next] = true;
                            q.Enqueue(next);
                        }
                    }
                }
                return vis;
            }

            int seedIdx = seedZ * n + seedX;
            bool[] dropReachable = RunBfs(n, surfY, blocked, seedIdx, maxRise4: 2.0f, maxRise8: 2.83f, reverse: false);

            // Cut 23 Scramble escape threshold: <= 65 deg continuous slope (tan(65 deg) * 2m = 4.29m, diag 6.07m)
            float maxClimb65_4 = MathF.Tan(65f * MathF.PI / 180f) * step;
            float maxClimb65_8 = maxClimb65_4 * MathF.Sqrt(2f);
            bool[] escapeScramble = RunBfs(n, surfY, blocked, seedIdx, maxClimb65_4, maxClimb65_8, reverse: true);
            bool[] escapeNormal45 = RunBfs(n, surfY, blocked, seedIdx, maxRise4: 2.0f, maxRise8: 2.83f, reverse: true);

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
                $"dropReachable={dropReachCount:N0}, Tier2(<=45deg urban)={tier2Count}, Tier3(<=65deg scramble soft-locks)={tier3Traps.Count}");
            foreach (var trap in tier3Traps.GetRange(0, Math.Min(10, tier3Traps.Count)))
            {
                _output.WriteLine($"  Tier-3 trap cell: ({trap.X:F1}, {trap.Z:F1}) y={trap.Y:F2}");
            }

            Assert.True(streetCells >= 50_000, $"Audit raycast must see live Sion street tiles (>= 50k cells), got {streetCells}");
            Assert.True(buildingCells >= 50_000, $"Audit raycast must see live Sion building tiles (>= 50k cells), got {buildingCells}");
            Assert.Empty(tier3Traps);
            Assert.True(tier2Count < 500, $"Tier-2 urban <=45deg pocket budget exceeded: {tier2Count} >= 500");

            // Real-coordinate live Sion ArenaSession spot-check at historical pockets
            var player = session.State.Contenders[0];
            session.State.SpawnChassisDrop(player.X, player.Z, Catalog.Spectre);
            Assert.True(session.TrySwapNearbyChassis(0));

            foreach (var (label, px, pz, yaw) in new[]
            {
                ("(-411.3, -8.0) remediated apron", -411.3f, -8.0f, 0f),
                ("(94.1, 39.4) urban pocket", 94.1f, 39.4f, 0.78f),
                ("(460.4, 295.0) sunken triangle", 460.4f, 295.0f, -1.57f)
            })
            {
                session.SetContenderPose(0, px, pz, yaw);
                Vector3 startPos = new(player.X, player.Y, player.Z);
                for (int t = 0; t < 180; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1f, Steer: 0f,
                        AimWorldX: player.X + MathF.Sin(yaw) * 40f,
                        AimWorldZ: player.Z + MathF.Cos(yaw) * 40f,
                        Fire: false, InteractPickup: false, Brake: true, VerticalThrottle: 1f));
                    session.Step();
                }
                float disp = MathF.Sqrt((player.X - startPos.X) * (player.X - startPos.X) + (player.Z - startPos.Z) * (player.Z - startPos.Z));
                _output.WriteLine($"Sion live spot-check {label}: start=({startPos.X:F1},{startPos.Y:F1},{startPos.Z:F1}) -> end=({player.X:F1},{player.Y:F1},{player.Z:F1}) disp={disp:F2}m");
                Assert.True(disp >= 2.0f, $"Spectre failed to move cleanly out of {label}: disp={disp:F2}m");
            }
        }
    }
}
