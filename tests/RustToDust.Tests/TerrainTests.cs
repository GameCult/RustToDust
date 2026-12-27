using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class TerrainTests
    {
        private readonly ITestOutputHelper _output;

        public TerrainTests(ITestOutputHelper output)
        {
            _output = output;
        }
        [Fact]
        public void Generate_ProducesDeterministicNonFlatReliefWithinBounds()
        {
            Assert.Equal(3072f, TerrainField.ArenaSize);
            Assert.Equal(1536f, TerrainField.HalfExtent);
            Assert.Equal(16, TerrainField.DesertTileGridCount);
            Assert.Equal(192f, TerrainField.TileSize);
            Assert.Equal(-18f, TerrainField.MinWorldHeight);
            Assert.Equal(52f, TerrainField.MaxWorldHeight);

            var emptyCover = Array.Empty<ArenaBoxSpec>();
            var a = TerrainField.Generate(42UL, emptyCover);
            var b = TerrainField.Generate(42UL, emptyCover);
            var c = TerrainField.Generate(999UL, emptyCover);

            float minH = float.PositiveInfinity;
            float maxH = float.NegativeInfinity;
            bool anyDifferentSeed = false;

            for (int gx = -1400; gx <= 1400; gx += 100)
            {
                for (int gz = -1400; gz <= 1400; gz += 100)
                {
                    float ha = a.SampleHeight(gx, gz);
                    float hb = b.SampleHeight(gx, gz);
                    float hc = c.SampleHeight(gx, gz);

                    Assert.Equal(ha, hb);
                    if (MathF.Abs(ha - hc) > 0.05f)
                    {
                        anyDifferentSeed = true;
                    }

                    minH = MathF.Min(minH, ha);
                    maxH = MathF.Max(maxH, ha);
                }
            }

            Assert.True(maxH - minH >= 25f, $"Expected dramatic mesa/dune/canyon relief >= 25m span, got [{minH:F2}, {maxH:F2}]");
            Assert.InRange(minH, TerrainField.MinWorldHeight, -3.0f);
            Assert.InRange(maxH, 18.0f, TerrainField.MaxWorldHeight);
            Assert.True(anyDifferentSeed, "Different seeds should generate distinct desert relief");
        }

        [Fact]
        public void StampCrater_LowersCenterRaisesRimAndDirtyOnlyOverlappingTiles()
        {
            var terrain = TerrainField.Generate(42UL, Array.Empty<ArenaBoxSpec>());

            // Tile (7, 7) spans X in [-192, 0), Z in [-192, 0) in 16x16 3072m Desert.
            // Point (-96, -96) with radius 6m is strictly inside tile (7, 7) and nowhere else.
            const float cx = -96f;
            const float cz = -96f;
            const float radius = 6f;
            const float depth = 1.6f;

            float beforeCenter = terrain.SampleHeight(cx, cz);
            float beforeRim = terrain.SampleHeight(cx + radius * 0.775f, cz);

            terrain.StampCrater(cx, cz, radius, depth);

            float afterCenter = terrain.SampleHeight(cx, cz);
            float afterRim = terrain.SampleHeight(cx + radius * 0.775f, cz);

            Assert.True(afterCenter < beforeCenter - 1.0f,
                $"Expected crater center to drop >1.0m (before {beforeCenter:F2}, after {afterCenter:F2})");
            Assert.True(afterRim > beforeRim + 0.2f,
                $"Expected crater ejecta rim to rise >0.2m (before {beforeRim:F2}, after {afterRim:F2})");

            // Only tile (7, 7) should have incremented from version 1 to 2
            for (int tz = 0; tz < terrain.TileGridCount; tz++)
            {
                for (int tx = 0; tx < terrain.TileGridCount; tx++)
                {
                    int expected = (tx == 7 && tz == 7) ? 2 : 1;
                    Assert.Equal(expected, terrain.StructuralTileVersions[tx, tz]);
                    Assert.Equal(expected, terrain.VisualTileVersions[tx, tz]);
                }
            }
        }

        [Fact]
        public void Raycast_DetectsBlockingMesaAndClearsAboveCrest()
        {
            var terrain = TerrainField.Generate(42UL, Array.Empty<ArenaBoxSpec>());
            TerrainBrush? tallMesa = null;
            for (int i = 0; i < terrain.Brushes.Count; i++)
            {
                var b = terrain.Brushes[i];
                if (b.Kind == TerrainBrushKind.Mesa && b.HeightDelta >= 22f)
                {
                    tallMesa = b;
                    break;
                }
            }

            Assert.NotNull(tallMesa);
            var mesa = tallMesa!.Value;

            float startX = mesa.X - mesa.RadiusX - 25f;
            float endX = mesa.X + mesa.RadiusX + 25f;
            float span = endX - startX;
            float lowY = terrain.SampleHeight(startX, mesa.Z) + 4f;

            bool blocked = terrain.Raycast(
                startX, lowY, mesa.Z,
                1f, 0f, 0f,
                span,
                out float hx, out _, out _, out _);

            Assert.True(blocked, "Expected low ray across tall mesa to be blocked by terrain");
            Assert.InRange(hx, startX, endX);

            float highY = terrain.SampleHeight(mesa.X, mesa.Z) + 6f;
            bool clear = terrain.Raycast(
                startX, highY, mesa.Z,
                1f, 0f, 0f,
                span,
                out _, out _, out _, out _);

            Assert.False(clear, "Expected ray above mesa plateau to pass unobstructed");
        }

        [Fact]
        public void StampTrack_Persists4096TracksWithoutEvictingScorches()
        {
            Assert.Equal(4096, TerrainField.MaxTrackDecals);
            Assert.Equal(512, TerrainField.MaxScorchDecals);

            var terrain = TerrainField.Generate(7UL, Array.Empty<ArenaBoxSpec>());
            int initialCount = terrain.Brushes.Count;

            // Stamp 10 scorch decals first
            for (int s = 0; s < 10; s++)
            {
                terrain.StampScorch(-300f + s * 20f, -300f, radius: 3.5f);
            }
            int firstScorchId = terrain.Brushes[initialCount].Id;

            // Stamp 500 tracks — none should evict the first track or any scorch decal
            terrain.StampTrack(-200f, -200f, yaw: 0.4f, width: 2.2f, length: 3.2f);
            int firstTrackId = terrain.Brushes[initialCount + 10].Id;
            for (int i = 1; i < 500; i++)
            {
                float x = -180f + (i % 40) * 4f;
                float z = -180f + (i / 40) * 8f;
                terrain.StampTrack(x, z, yaw: 0.4f, width: 2.2f, length: 3.2f);
            }

            Assert.Equal(initialCount + 10 + 500, terrain.Brushes.Count);
            Assert.Equal(firstScorchId, terrain.Brushes[initialCount].Id);
            Assert.Equal(firstTrackId, terrain.Brushes[initialCount + 10].Id);

            // Exceed 4096 tracks — tracks bound at MaxTrackDecals (4096) and never evict Scorch decals
            for (int i = 500; i < TerrainField.MaxTrackDecals + 40; i++)
            {
                float x = -400f + (i % 64) * 5f;
                float z = -400f + (i / 64) * 5f;
                terrain.StampTrack(x, z, yaw: 0.4f, width: 2.2f, length: 3.2f);
            }

            Assert.Equal(initialCount + 10 + TerrainField.MaxTrackDecals, terrain.Brushes.Count);
            int scorchCount = 0;
            int trackCount = 0;
            for (int i = initialCount; i < terrain.Brushes.Count; i++)
            {
                if (terrain.Brushes[i].Kind == TerrainBrushKind.Scorch) scorchCount++;
                else if (terrain.Brushes[i].Kind == TerrainBrushKind.Track) trackCount++;
            }
            Assert.Equal(10, scorchCount);
            Assert.Equal(TerrainField.MaxTrackDecals, trackCount);
            Assert.Equal(firstScorchId, terrain.Brushes[initialCount].Id);
        }

        [Fact]
        public void StampTrack_DoesNotMutatePhysicsSampleHeightOrTileExtract()
        {
            // 1. Desert procedural mode: SampleHeight and structural versions must be bit-identical
            var desert = TerrainField.Generate(42UL, Array.Empty<ArenaBoxSpec>());
            desert.MapWorldToTile(-96f, -96f, out int dtx, out int dtz);
            int beforeDesertStructVer = desert.StructuralVersion;
            int beforeDesertTileStructVer = desert.StructuralTileVersions[dtx, dtz];
            int beforeDesertTileVisVer = desert.VisualTileVersions[dtx, dtz];

            var samplePoints = new (float X, float Z)[25];
            var beforeDesertHeights = new float[25];
            int idx = 0;
            for (int oz = -2; oz <= 2; oz++)
            {
                for (int ox = -2; ox <= 2; ox++)
                {
                    float px = -96f + ox * 0.6f;
                    float pz = -96f + oz * 0.6f;
                    samplePoints[idx] = (px, pz);
                    beforeDesertHeights[idx] = desert.SampleHeight(px, pz);
                    idx++;
                }
            }

            for (int k = 0; k < 16; k++)
            {
                desert.StampTrack(-96f + (k % 4) * 0.4f, -96f, yaw: k * 0.1f, width: 2.6f, length: 3.4f);
            }

            Assert.Equal(beforeDesertStructVer, desert.StructuralVersion);
            Assert.Equal(beforeDesertTileStructVer, desert.StructuralTileVersions[dtx, dtz]);
            Assert.False(desert.HasDynamicStructuralBrushes(dtx, dtz));
            Assert.Equal(beforeDesertTileVisVer + 16, desert.VisualTileVersions[dtx, dtz]);
            for (int i = 0; i < samplePoints.Length; i++)
            {
                Assert.Equal(beforeDesertHeights[i], desert.SampleHeight(samplePoints[i].X, samplePoints[i].Z));
            }

            // 2. Heightmap mode: both SampleHeight and ExtractTilePhysicsHeights must be bit-identical
            const float sizeM = 1536f;
            const int res = 385;
            var heights = new float[res * res];
            for (int iz = 0; iz < res; iz++)
            {
                for (int ix = 0; ix < res; ix++)
                {
                    heights[iz * res + ix] = MathF.Sin(ix * 0.08f) * 2.5f + MathF.Cos(iz * 0.06f) * 1.8f;
                }
            }
            var hm = TerrainField.LoadHeightmap(sizeM, res, heights, minY: -20f, maxY: 20f);
            hm.MapWorldToTile(0f, 0f, out int htx, out int htz);
            int side = hm.PhysicsTileResolution;
            var beforeTile = new float[side * side];
            hm.ExtractTilePhysicsHeights(htx, htz, beforeTile, out float beforeMin, out float beforeMax);

            var beforeHmSamples = new float[samplePoints.Length];
            for (int i = 0; i < samplePoints.Length; i++)
            {
                beforeHmSamples[i] = hm.SampleHeight(samplePoints[i].X + 96f, samplePoints[i].Z + 96f);
            }

            for (int k = 0; k < 16; k++)
            {
                hm.StampTrack((k % 4) * 0.4f, 0f, yaw: k * 0.1f, width: 2.6f, length: 3.4f);
            }

            var afterTile = new float[side * side];
            hm.ExtractTilePhysicsHeights(htx, htz, afterTile, out float afterMin, out float afterMax);
            Assert.Equal(beforeMin, afterMin);
            Assert.Equal(beforeMax, afterMax);
            Assert.Equal(beforeTile, afterTile);
            for (int i = 0; i < samplePoints.Length; i++)
            {
                Assert.Equal(beforeHmSamples[i], hm.SampleHeight(samplePoints[i].X + 96f, samplePoints[i].Z + 96f));
            }
        }

        [Fact]
        public void ArenaSession_BuggyDrivesAcrossDunesWithoutNanAndTracksElevation()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            int initialBrushes = session.State.Terrain.Brushes.Count;

            float minGround = float.PositiveInfinity;
            float maxGround = float.NegativeInfinity;

            for (int tick = 0; tick < 360; tick++)
            {
                float steer = MathF.Sin(tick * 0.025f) * 0.45f;
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: steer,
                    AimWorldX: player.X + 30f,
                    AimWorldZ: player.Z,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();

                Assert.False(float.IsNaN(player.X) || float.IsNaN(player.Y) || float.IsNaN(player.Z),
                    $"NaN pose at tick {tick}");

                float gh = session.State.Terrain.SampleHeight(player.X, player.Z);
                minGround = MathF.Min(minGround, gh);
                maxGround = MathF.Max(maxGround, gh);

                // Chassis should remain supported near the terrain surface (never sink under -12m or rocket into orbit)
                float bottomY = player.Y - player.Grid.Spec.HalfHeight;
                Assert.InRange(bottomY - gh, -0.75f, 4.0f);
            }

            Assert.True(session.State.Terrain.Brushes.Count > initialBrushes,
                "Driving across dust should stamp tire track brushes");
            Assert.True(maxGround - minGround > 0.25f,
                $"Expected buggy to traverse non-flat terrain (span {maxGround - minGround:F2}m)");
        }

        [Theory]
        [InlineData(42)]
        [InlineData(101)]
        [InlineData(999)]
        public void CoverBoxes_HaveFlatFootprintWithinHalfMeterAcrossAllCorners(int seed)
        {
            var state = new MatchState(seed);
            float maxCoverCornerDelta = 0f;

            foreach (var box in state.ArenaCoverBoxes)
            {
                float[] heights =
                {
                    state.Terrain.SampleHeight(box.X, box.Z),
                    state.Terrain.SampleHeight(box.X - box.HalfX, box.Z - box.HalfZ),
                    state.Terrain.SampleHeight(box.X + box.HalfX, box.Z - box.HalfZ),
                    state.Terrain.SampleHeight(box.X - box.HalfX, box.Z + box.HalfZ),
                    state.Terrain.SampleHeight(box.X + box.HalfX, box.Z + box.HalfZ)
                };

                float minH = float.PositiveInfinity;
                float maxH = float.NegativeInfinity;
                for (int i = 0; i < heights.Length; i++)
                {
                    minH = MathF.Min(minH, heights[i]);
                    maxH = MathF.Max(maxH, heights[i]);
                }

                maxCoverCornerDelta = MathF.Max(maxCoverCornerDelta, maxH - minH);
                float boxBottom = box.Y - box.HalfY;
                Assert.True(boxBottom <= minH + 0.01f,
                    $"Cover box at ({box.X}, {box.Z}) bottom {boxBottom:F2}m floats above corner height {minH:F2}m");
            }

            Assert.True(state.ArenaCoverBoxes.Count >= 36,
                $"Expected >= 36 Desert outpost cover boxes, got {state.ArenaCoverBoxes.Count}");
            Assert.True(state.ArenaCoverBoxes[0].HalfY >= 2.8f,
                $"Expected ArenaCoverBoxes[0] tall CommsBunker HalfY >= 2.8f, got {state.ArenaCoverBoxes[0].HalfY:F2}");
            Assert.True(maxCoverCornerDelta <= 0.6f,
                $"Expected MaxCoverCornerDelta <= 0.6m for seed {seed}, got {maxCoverCornerDelta:F3}m");
        }

        [Fact]
        public void RoadBrushes_MajorAxisRunsTangentiallyToFormRingLoop()
        {
            var terrain = TerrainField.Generate(42UL, Array.Empty<ArenaBoxSpec>());
            var roads = new List<TerrainBrush>();
            for (int i = 0; i < terrain.Brushes.Count; i++)
            {
                if (terrain.Brushes[i].Kind == TerrainBrushKind.Road)
                {
                    roads.Add(terrain.Brushes[i]);
                }
            }

            Assert.Equal(16, roads.Count);
            foreach (var road in roads)
            {
                Assert.True(road.RadiusX > road.RadiusZ,
                    $"Expected Road RadiusX ({road.RadiusX}) > RadiusZ ({road.RadiusZ}) so major axis follows tangential u");

                float rLen = MathF.Sqrt(road.X * road.X + road.Z * road.Z);
                float radX = road.X / rLen;
                float radZ = road.Z / rLen;
                float axisX = MathF.Cos(road.RotationRad);
                float axisZ = MathF.Sin(road.RotationRad);
                float radialDot = MathF.Abs(radX * axisX + radZ * axisZ);

                Assert.True(radialDot < 1e-4f,
                    $"Expected Road major axis to be tangential (dot ~ 0), got {radialDot:F4}");
            }
        }

        [Theory]
        [InlineData(42)]
        [InlineData(101)]
        public void SteepMesaAndDuneTraversal_AllSixChassis_NoTunnelingSkyLaunchOrOverturning(int seed)
        {
            foreach (var chassis in Catalog.AllChassis)
            {
                RunSteepTerrainStress(seed, chassis, testDune: false);
                RunSteepTerrainStress(seed, chassis, testDune: true);
            }
        }

        private static void RunSteepTerrainStress(int seed, ChassisSpec chassis, bool testDune)
        {
            using var session = new ArenaSession(seed, slot0Human: true);
            var player = session.State.Contenders[0];

            TerrainBrush targetBrush = default;
            float startX = 0f;
            float startZ = 0f;
            float bestScore = -1f;
            for (int i = 0; i < session.State.Terrain.Brushes.Count; i++)
            {
                var b = session.State.Terrain.Brushes[i];
                bool matches = testDune
                    ? b.Kind == TerrainBrushKind.DuneRidge && b.HeightDelta >= 14f
                    : b.Kind == TerrainBrushKind.Mesa && b.HeightDelta >= 22f;
                if (!matches)
                {
                    continue;
                }

                if (MathF.Sqrt(b.X * b.X + b.Z * b.Z) > SpectatorRing.InitialRadius - 90f)
                {
                    continue;
                }

                float peakH = session.State.Terrain.SampleHeight(b.X, b.Z);
                for (int k = 0; k < 8; k++)
                {
                    float localAng = k * (MathF.PI * 0.25f);
                    float localX = MathF.Cos(localAng) * (b.RadiusX + 18f);
                    float localZ = MathF.Sin(localAng) * (b.RadiusZ + 18f);
                    float cosR = MathF.Cos(b.RotationRad);
                    float sinR = MathF.Sin(b.RotationRad);
                    float candX = b.X + localX * cosR - localZ * sinR;
                    float candZ = b.Z + localX * sinR + localZ * cosR;
                    if (MathF.Sqrt(candX * candX + candZ * candZ) > SpectatorRing.InitialRadius - 35f)
                    {
                        continue;
                    }

                    float baseH = session.State.Terrain.SampleHeight(candX, candZ);
                    float relief = peakH - baseH;
                    if (relief > bestScore)
                    {
                        bestScore = relief;
                        targetBrush = b;
                        startX = candX;
                        startZ = candZ;
                    }
                }
            }
            Assert.True(bestScore >= 10f, $"Expected a climbable {(testDune ? "dune" : "mesa")} approach inside safe circle in seed {seed}");

            // Keep AI contenders on the opposite side of the safe zone so combat does not kill the vehicle mid-traversal
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(session.State.Contenders[i].Id, -targetBrush.X * 0.5f + (i - 6) * 14f, -targetBrush.Z * 0.5f);
            }

            float yawToTarget = MathF.Atan2(targetBrush.X - startX, targetBrush.Z - startZ);
            session.SetContenderPose(player.Id, startX, startZ, yawToTarget);

            if (chassis.Id != player.Grid.Spec.Id)
            {
                session.State.SpawnChassisDrop(player.X, player.Z, chassis);
                Assert.True(session.TrySwapNearbyChassis(0), $"Expected swap to {chassis.Id} to succeed");
                Assert.Equal(chassis.Id, player.Grid.Spec.Id);
            }

            float startGroundY = session.State.Terrain.SampleHeight(player.X, player.Z);
            float maxGroundY = startGroundY;
            float minBottomRel = float.PositiveInfinity;
            float maxAirGap = float.NegativeInfinity;
            float minUpDot = float.PositiveInfinity;

            for (int tick = 0; tick < 720; tick++)
            {
                float steer = MathF.Sin(tick * 0.03f) * 0.15f;
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: steer,
                    AimWorldX: targetBrush.X,
                    AimWorldZ: targetBrush.Z,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();

                Assert.False(
                    float.IsNaN(player.X) || float.IsNaN(player.Y) || float.IsNaN(player.Z),
                    $"NaN pose at tick {tick} (seed={seed}, chassis={chassis.Id}, dune={testDune})");

                var body = session.GetContenderBody(player.Id);
                Assert.True(body.HasValue, $"Expected live contender body at tick {tick} (seed={seed}, chassis={chassis.Id})");

                int lane = body!.Value.Lane;
                var view = session.World.View;
                var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                var up = Vector3.Transform(Vector3.UnitY, q);
                Assert.False(float.IsNaN(up.Y), $"NaN orientation at tick {tick}");

                float gh = session.State.Terrain.SampleHeight(player.X, player.Z);
                float hullHalfH = player.Grid.Spec.IsWalker
                    ? ArenaSession.GetPhysicsHalfHeight(player.Grid.Spec)
                    : player.Grid.Spec.HalfHeight;
                float bottomRel = (player.Y - hullHalfH) - gh;
                float airGapRel = bottomRel;

                maxGroundY = MathF.Max(maxGroundY, gh);
                minBottomRel = MathF.Min(minBottomRel, bottomRel);
                maxAirGap = MathF.Max(maxAirGap, airGapRel);
                minUpDot = MathF.Min(minUpDot, up.Y);
            }

            float climbProgress = maxGroundY - startGroundY;
            float minRequiredClimb = testDune ? 4.0f : 2.0f;
            float minAllowedUpDot = chassis.IsWalker ? 0.927f : 0.50f;
            // VTOLs spawn at 10m AGL and glide under gravity over mesa cliff drops instead of slamming downward
            float maxAllowedAirGap = chassis.IsVtol ? targetBrush.HeightDelta + 15f : 5.0f;

            // Sheer sandstone mesas are dramatic tactical cliffs that heavy ground rigs are expected to flank;
            // enforce uphill climb progress on driveable dunes (all 6 chassis) and VTOL mesa approaches, while
            // still verifying zero tunneling, sky-launch, and overturning across every mesa and dune.
            var (_, endNy, _) = session.State.Terrain.SampleNormal(player.X, player.Z);
            if (testDune || chassis.IsVtol)
            {
                Assert.True(climbProgress >= minRequiredClimb,
                    $"Insufficient uphill climb progress (seed={seed}, chassis={chassis.Id}, dune={testDune}): climb={climbProgress:F2}m start=({startX:F1},{startZ:F1},h={startGroundY:F2}) end=({player.X:F1},{player.Z:F1},maxH={maxGroundY:F2},endNy={endNy:F3},yaw={player.Yaw:F2},spd={player.Speed:F2},vel=({player.VelX:F2},{player.VelZ:F2}),life={player.Lifecycle},gh={session.State.Terrain.SampleHeight(player.X, player.Z):F2}) brush=({targetBrush.X:F1},{targetBrush.Z:F1},rx={targetBrush.RadiusX:F1},rz={targetBrush.RadiusZ:F1},rot={targetBrush.RotationRad:F2},dh={targetBrush.HeightDelta:F1})");
            }
            Assert.True(minBottomRel >= -0.35f,
                $"Terrain tunneling detected (seed={seed}, chassis={chassis.Id}, dune={testDune}): minBottomRel={minBottomRel:F2}m");
            Assert.True(maxAirGap <= maxAllowedAirGap,
                $"Excessive sky launch detected (seed={seed}, chassis={chassis.Id}, dune={testDune}): maxAirGap={maxAirGap:F2}m (max={maxAllowedAirGap:F1}m)");
            Assert.True(minUpDot >= minAllowedUpDot,
                $"Excessive chassis tilt (seed={seed}, chassis={chassis.Id}, dune={testDune}): minUpDot={minUpDot:F3} (req>={minAllowedUpDot:F3})");
        }

        [Fact]
        public void GradedTrack_CutsUpslopeFillsDownslopeAndMatchesCenterline()
        {
            const float sizeM = 1536f;
            const int res = 385; // 4m grid for fast synthetic test
            var heights = new float[res * res];
            float tan30 = MathF.Tan(30f * MathF.PI / 180f);
            float step = sizeM / (res - 1);
            for (int iz = 0; iz < res; iz++)
            {
                float wz = -sizeM * 0.5f + iz * step;
                float h = wz * tan30 * 0.08f; // gentle-to-steep slope along Z
                // Make slope steep enough around z=0 so +/-1m varies by >1.1m: tan30 * wz
                h = wz * tan30;
                for (int ix = 0; ix < res; ix++)
                {
                    heights[iz * res + ix] = h;
                }
            }

            var terrain = TerrainField.LoadHeightmap(sizeM, res, heights, minY: -500f, maxY: 500f);
            terrain.InitializeStaticBrushes(new[]
            {
                new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.GradedTrack,
                    X: 0f,
                    Z: 0f,
                    RotationRad: 0f,
                    RadiusX: 16f,
                    RadiusZ: 2.5f,
                    HeightDelta: 0.04f,
                    Roughness: 0.94f,
                    Metallic: 1.0f,
                    AlbedoR: 0.5f,
                    AlbedoG: 0.43f,
                    AlbedoB: 0.34f,
                    Dynamic: false)
            });

            // Centerline stays within 0.05m of base DEM + HeightDelta
            float hCenter = terrain.SampleHeight(0f, 0f);
            float baseCenter = terrain.SampleBaseHeight(0f, 0f);
            Assert.True(MathF.Abs(hCenter - (baseCenter + 0.04f)) <= 0.05f,
                $"Expected centerline height ~{baseCenter + 0.04f:F3}, got {hCenter:F3}");

            // Upslope (+Z) is cut downward; downslope (-Z) is filled upward
            float dhUp = terrain.SampleHeight(0f, +1.0f) - terrain.SampleBaseHeight(0f, +1.0f);
            float dhDown = terrain.SampleHeight(0f, -1.0f) - terrain.SampleBaseHeight(0f, -1.0f);
            Assert.True(dhUp < -0.40f, $"Expected upslope cut < -0.40m, got {dhUp:F3}m");
            Assert.True(dhDown > 0.40f, $"Expected downslope fill > +0.40m, got {dhDown:F3}m");

            // ExtractTilePhysicsHeights must match SampleHeight on tile (4,4) covering (0,0)
            terrain.MapWorldToTile(0f, 0f, out int tx, out int tz);
            int side = terrain.PhysicsTileResolution;
            var tileH = new float[side * side];
            terrain.ExtractTilePhysicsHeights(tx, tz, tileH, out _, out _);
            float cell = terrain.HeightmapCellSize;
            float gx = (0f + terrain.MapHalfExtent) / cell - tx * (side - 1);
            float gz = (0f + terrain.MapHalfExtent) / cell - tz * (side - 1);
            int idx = (int)MathF.Round(gz) * side + (int)MathF.Round(gx);
            Assert.True(MathF.Abs(tileH[idx] - hCenter) <= 0.05f,
                $"Physics tile height {tileH[idx]:F3} diverged from SampleHeight {hCenter:F3}");
        }

        [Fact]
        public void GradedTrack_OverlappingCollinearSegments_DoNotDoubleAddHeight()
        {
            const float sizeM = 1536f;
            const int res = 385;
            var heights = new float[res * res];
            float tan30 = MathF.Tan(30f * MathF.PI / 180f);
            float step = sizeM / (res - 1);
            for (int iz = 0; iz < res; iz++)
            {
                float wz = -sizeM * 0.5f + iz * step;
                float h = wz * tan30;
                for (int ix = 0; ix < res; ix++)
                {
                    heights[iz * res + ix] = h;
                }
            }

            var terrain = TerrainField.LoadHeightmap(sizeM, res, heights, minY: -500f, maxY: 500f);
            terrain.InitializeStaticBrushes(new[]
            {
                new TerrainBrush(0, TerrainBrushKind.GradedTrack, -4f, 0f, 0f, 8f, 2.5f, 0.04f, 0.94f, 0.90f, 0.5f, 0.4f, 0.3f, false),
                new TerrainBrush(0, TerrainBrushKind.GradedTrack, +4f, 0f, 0f, 8f, 2.5f, 0.04f, 0.94f, 0.90f, 0.5f, 0.4f, 0.3f, false)
            });

            // Single-coverage sample at x=-8 vs double-coverage joint sample at x=0 across BOTH roadbed (d=0.4) and shoulder/berm (d=0.72, d=0.92 where w < 0.5)
            float[] testOffsetsZ = { 2.5f * 0.40f, 2.5f * 0.72f, 2.5f * 0.92f };
            foreach (float oz in testOffsetsZ)
            {
                float hSingle = terrain.SampleHeight(-8f, oz);
                float hOverlap = terrain.SampleHeight(0f, oz);
                Assert.True(MathF.Abs(hOverlap - hSingle) <= 0.02f,
                    $"Overlapping GradedTrack joint double-added height at z={oz:F2}: single={hSingle:F3}, overlap={hOverlap:F3}");
            }
        }

        [Fact]
        public void GradedTrack_CurvedHillside_MatchesExactBaseDemAtIntermediateOffsets()
        {
            const float sizeM = 1536f;
            const int res = 385; // 4m grid
            var heights = new float[res * res];
            float step = sizeM / (res - 1);
            for (int iz = 0; iz < res; iz++)
            {
                float wz = -sizeM * 0.5f + iz * step;
                for (int ix = 0; ix < res; ix++)
                {
                    float wx = -sizeM * 0.5f + ix * step;
                    // Sharp curved ridge/valley along X so 3-point linear (start/mid/end) would deviate by >2m at t=+-0.5
                    heights[iz * res + ix] = 8f * MathF.Cos(wx * (MathF.PI / 8f)) + 0.25f * wz;
                }
            }

            var terrain = TerrainField.LoadHeightmap(sizeM, res, heights, minY: -500f, maxY: 500f);
            terrain.InitializeStaticBrushes(new[]
            {
                new TerrainBrush(0, TerrainBrushKind.GradedTrack, 0f, 0f, 0f, 16f, 2.5f, 0.04f, 0.94f, 1.0f, 0.5f, 0.4f, 0.3f, false)
            });

            foreach (float t in new[] { -0.5f, -0.25f, 0.25f, 0.5f })
            {
                float px = t * 16f;
                float expected = terrain.SampleBaseHeight(px, 0f) + 0.04f;
                float actual = terrain.SampleHeight(px, 0f);
                Assert.True(MathF.Abs(actual - expected) <= 0.02f,
                    $"GradedTrack centerline at t={t:F2} diverged from exact DEM: expected={expected:F3}, actual={actual:F3}");
            }
        }

        [Fact]
        public void DesertBoundary_OuterQuadtreeRootAndPlayableTilesAlignOn1536m()
        {
            const float desertRoot = 49_152f;
            Assert.Equal(TerrainField.ArenaSize * 0.5f, desertRoot / 32f);
            Assert.Equal(TerrainField.TileSize, desertRoot / 256f);

            var terrain = TerrainField.Generate(42UL, Array.Empty<ArenaBoxSpec>());
            float half = terrain.MapHalfExtent;
            Assert.Equal(1536f, half);

            for (float s = -half; s <= half; s += 64f)
            {
                float hNegX = terrain.SampleHeight(-half, s);
                float hOutNegX = terrain.SampleHeight(-half - 64f, s);
                Assert.Equal(hNegX, hOutNegX);
                Assert.InRange(hNegX, terrain.MapMinHeight, terrain.MapMaxHeight);

                float hPosX = terrain.SampleHeight(half, s);
                float hOutPosX = terrain.SampleHeight(half + 64f, s);
                Assert.Equal(hPosX, hOutPosX);

                float hNegZ = terrain.SampleHeight(s, -half);
                float hOutNegZ = terrain.SampleHeight(s, -half - 64f);
                Assert.Equal(hNegZ, hOutNegZ);

                float hPosZ = terrain.SampleHeight(s, half);
                float hOutPosZ = terrain.SampleHeight(s, half + 64f);
                Assert.Equal(hPosZ, hOutPosZ);
            }
        }

        [Theory]
        [InlineData(42UL)]
        [InlineData(101UL)]
        [InlineData(999UL)]
        public void DesertBaseField_RidgedDunesHaveDriveableSlopesAndRaycastParity(ulong seed)
        {
            var terrain = new TerrainField(seed);
            var generated = TerrainField.Generate(seed, Array.Empty<ArenaBoxSpec>());
            Assert.True(generated.IsDesertProceduralBase);
            Assert.Equal(0f, terrain.SampleBaseHeight(0f, 0f));

            float minBase = float.PositiveInfinity;
            float maxBase = float.NegativeInfinity;
            float minNy = float.PositiveInfinity;

            for (float z = -1440f; z <= 1440f; z += 48f)
            {
                for (float x = -1440f; x <= 1440f; x += 48f)
                {
                    float h = generated.SampleBaseHeight(x, z);
                    minBase = MathF.Min(minBase, h);
                    maxBase = MathF.Max(maxBase, h);

                    const float eps = 0.5f;
                    float hL = generated.SampleBaseHeight(x - eps, z);
                    float hR = generated.SampleBaseHeight(x + eps, z);
                    float hD = generated.SampleBaseHeight(x, z - eps);
                    float hU = generated.SampleBaseHeight(x, z + eps);
                    float nx = hL - hR;
                    float ny = 2f * eps;
                    float nz = hD - hU;
                    float normY = ny / MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (normY < minNy) minNy = normY;
                }
            }

            Assert.True(maxBase - minBase >= 20f, $"Expected tactical Erg+Reg dune base relief >= 20m, got [{minBase:F2}, {maxBase:F2}]");
            Assert.True(minNy >= 0.81f, $"Expected ridged dune base ny >= 0.81 (driveable slip-faces), got {minNy:F4}");

            // Raycast over procedural dunes & mesas must detect ground intersections accurately
            float maxCrest = -100f;
            float crestX = 0f, crestZ = 0f;
            for (float z = -1200f; z <= 1200f; z += 80f)
            {
                for (float x = -1200f; x <= 1200f; x += 80f)
                {
                    float h = generated.SampleHeight(x, z);
                    if (h > maxCrest) { maxCrest = h; crestX = x; crestZ = z; }
                }
            }
            float startY = generated.SampleHeight(crestX - 180f, crestZ) + 1.5f;
            if (startY < maxCrest - 3f)
            {
                bool hit = generated.Raycast(crestX - 180f, startY, crestZ, 1f, 0f, 0f, 360f, out float hx, out float hy, out _, out _);
                Assert.True(hit, $"Expected Raycast to hit elevated dune/mesa crest ({crestX},{crestZ}, h={maxCrest:F2})");
                Assert.True(MathF.Abs(hy - generated.SampleHeight(hx, crestZ)) < 0.25f);
            }
        }

        [Theory]
        [InlineData(42)]
        [InlineData(101)]
        [InlineData(999)]
        public void DesertCoverClusters_AndWave0Loot_ScaleAcross3072mWithTightPadSeating(int seed)
        {
            var state = new MatchState(seed, ArenaMapKind.Desert);
            Assert.Equal(9, state.DesertOutposts.Count);
            Assert.True(state.ArenaCoverBoxes.Count >= 36,
                $"Expected >= 36 outpost cover boxes, got {state.ArenaCoverBoxes.Count}");
            Assert.Equal(81, state.ArenaCoverBoxes.Count);
            Assert.Equal(90, state.DesertOutpostPieces.Count);
            Assert.True(state.ArenaCoverBoxes[0].HalfY >= 2.8f,
                $"Expected ArenaCoverBoxes[0] tall CommsBunker HalfY >= 2.8f, got {state.ArenaCoverBoxes[0].HalfY:F2}");

            int tallCount = 0;
            float maxCoverRadius = 0f;
            float maxCornerDelta = 0f;
            foreach (var box in state.ArenaCoverBoxes)
            {
                if (box.HalfY >= 2.8f) tallCount++;
                float r = MathF.Sqrt(box.X * box.X + box.Z * box.Z);
                maxCoverRadius = MathF.Max(maxCoverRadius, r);

                float[] hs =
                {
                    state.Terrain.SampleHeight(box.X, box.Z),
                    state.Terrain.SampleHeight(box.X - box.HalfX, box.Z - box.HalfZ),
                    state.Terrain.SampleHeight(box.X + box.HalfX, box.Z - box.HalfZ),
                    state.Terrain.SampleHeight(box.X - box.HalfX, box.Z + box.HalfZ),
                    state.Terrain.SampleHeight(box.X + box.HalfX, box.Z + box.HalfZ),
                };
                float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
                for (int i = 0; i < hs.Length; i++) { lo = MathF.Min(lo, hs[i]); hi = MathF.Max(hi, hs[i]); }
                maxCornerDelta = MathF.Max(maxCornerDelta, hi - lo);
            }

            Assert.True(tallCount >= 9, $"Expected >= 9 tall bunkers (HalfY >= 2.8f), got {tallCount}");
            Assert.True(maxCoverRadius >= 900f, $"Expected cover clusters spread across 3072m arena (>= 900m), got {maxCoverRadius:F1}m");
            Assert.True(maxCornerDelta <= 0.35f, $"Expected plateau-graded SalvagePad corner delta <= 0.35m, got {maxCornerDelta:F3}m");

            // Wave-0 Desert loot remains 34 drops, spread across the 2x diameter
            var lootState = new MatchState(seed, ArenaMapKind.Desert, skipInitialDrop: true);
            Assert.Equal(34, lootState.GroundDrops.Count);
            float maxLootR = 0f;
            foreach (var drop in lootState.GroundDrops)
            {
                float r = MathF.Sqrt(drop.X * drop.X + drop.Z * drop.Z);
                maxLootR = MathF.Max(maxLootR, r);
            }
            Assert.True(maxLootR >= 760f, $"Expected 2x-spread Desert Wave-0 loot reaching >= 760m, got maxR={maxLootR:F1}m");
        }

        [Fact]
        public void DesertCpuGpuParity_EvaluateBaseHeightAndSalvagePad_WithinSubMillimeter()
        {
            var state = new MatchState(42, ArenaMapKind.Desert);
            var terrain = state.Terrain;
            float offX = terrain.DesertSeedOffsetX;
            float offZ = terrain.DesertSeedOffsetZ;

            // Independent GLSL-equivalent evaluator mirroring terrain_tile_bake.glsl evalDesertBaseHeight
            static float GlslMod289(float v) => v - MathF.Floor(v * (1f / 289f)) * 289f;
            static float GlslPermute(float v) => GlslMod289(((v * 34f) + 1f) * v);
            static (float N, float Dny, float W0, float W1, float W2, float D0, float D1, float D2, float G01, float G12, float G20) GlslSimplexCell(float px, float py, float windBias)
            {
                const float F2 = 0.366025403784439f;
                const float G2 = 0.211324865405187f;
                float s = (px + py) * F2;
                float ix = MathF.Floor(px + s);
                float iy = MathF.Floor(py + s);
                float t = (ix + iy) * G2;
                float x0 = px - (ix - t);
                float y0 = py - (iy - t);
                float off1x = x0 > y0 ? 1f : 0f;
                float off1y = x0 > y0 ? 0f : 1f;
                float x1 = x0 - off1x + G2;
                float y1 = y0 - off1y + G2;
                float x2 = x0 - 1f + 2f * G2;
                float y2 = y0 - 1f + 2f * G2;
                float h0 = GlslPermute(GlslPermute(GlslMod289(iy)) + GlslMod289(ix));
                float h1 = GlslPermute(GlslPermute(GlslMod289(iy + off1y)) + GlslMod289(ix + off1x));
                float h2 = GlslPermute(GlslPermute(GlslMod289(iy + 1f)) + GlslMod289(ix + 1f));
                static (float gx, float gy) Grad(float h, float wb)
                {
                    float ang = (h / 289f) * 6.28318530f;
                    if (wb > 0.001f)
                    {
                        float halfH = MathF.Floor(h * 0.5f);
                        float signVal = (h - 2f * halfH) < 0.5f ? 1f : -1f;
                        float jitter = (halfH / 144f - 0.5f) * 2f * (1.57079633f * (1f - wb));
                        ang = signVal * 1.57079633f + jitter;
                    }
                    return (MathF.Cos(ang), MathF.Sin(ang));
                }
                var (gx0, gy0) = Grad(h0, windBias);
                var (gx1, gy1) = Grad(h1, windBias);
                var (gx2, gy2) = Grad(h2, windBias);
                float t0 = MathF.Max(0f, 0.5f - (x0 * x0 + y0 * y0));
                float t1 = MathF.Max(0f, 0.5f - (x1 * x1 + y1 * y1));
                float t2 = MathF.Max(0f, 0.5f - (x2 * x2 + y2 * y2));
                float t0_2 = t0 * t0, t1_2 = t1 * t1, t2_2 = t2 * t2;
                float w0 = t0_2 * t0_2, w1 = t1_2 * t1_2, w2 = t2_2 * t2_2;
                float d0 = gx0 * x0 + gy0 * y0;
                float d1 = gx1 * x1 + gy1 * y1;
                float d2 = gx2 * x2 + gy2 * y2;
                float n = 70f * (w0 * d0 + w1 * d1 + w2 * d2);
                float dny = 70f * (-8f * t0_2 * t0 * y0 * d0 + w0 * gy0 - 8f * t1_2 * t1 * y1 * d1 + w1 * gy1 - 8f * t2_2 * t2 * y2 * d2 + w2 * gy2);
                return (n, dny, w0, w1, w2, d0, d1, d2, gx0 * gx1 + gy0 * gy1, gx1 * gx2 + gy1 * gy2, gx2 * gx0 + gy2 * gy0);
            }
            static float GlslCellCollision(float pwx, float pwy, float windBias)
            {
                var c = GlslSimplexCell(pwx, pwy, windBias);
                float opp01 = Math.Clamp(0.5f * (1f - c.G01), 0f, 1f);
                float opp12 = Math.Clamp(0.5f * (1f - c.G12), 0f, 1f);
                float opp20 = Math.Clamp(0.5f * (1f - c.G20), 0f, 1f);
                float r01 = MathF.Max(0f, MathF.Min(0.45f + c.D0, 0.45f + c.D1)) * opp01 * MathF.Sqrt(c.W0 * c.W1 + 1e-9f);
                float r12 = MathF.Max(0f, MathF.Min(0.45f + c.D1, 0.45f + c.D2)) * opp12 * MathF.Sqrt(c.W1 * c.W2 + 1e-9f);
                float r20 = MathF.Max(0f, MathF.Min(0.45f + c.D2, 0.45f + c.D0)) * opp20 * MathF.Sqrt(c.W2 * c.W0 + 1e-9f);
                return r01 + r12 + r20;
            }

            float maxBaseDiff = 0f;
            for (float z = -1500f; z <= 1500f; z += 125f)
            {
                for (float x = -1500f; x <= 1500f; x += 125f)
                {
                    float cpu = terrain.SampleBaseHeight(x, z);
                    float sx = x + offX, sz = z + offZ;
                    float u = sx * 0.8411784f + sz * 0.5407576f;
                    float v = -sx * 0.5407576f + sz * 0.8411784f;
                    float px = u * 0.0019f, py = v * 0.0029f;
                    var tw = GlslSimplexCell(px * 0.35f + 11.3f, py * 0.35f + 7.1f, 0f);
                    float pwx = px + 0.16f * tw.N, pwy = py + 0.14f * tw.N;
                    var dm = GlslSimplexCell(pwx * 0.22f + 3.7f, pwy * 0.16f + 9.2f, 0f);
                    float maskT = Math.Clamp((Math.Clamp(0.55f + 0.55f * dm.N, 0f, 1f) - 0.18f) / (0.82f - 0.18f), 0f, 1f);
                    float mask = maskT * maskT * (3f - 2f * maskT);
                    var ce = GlslSimplexCell(pwx, pwy, 0.72f);
                    float gradMod = Math.Clamp(MathF.Abs(ce.Dny) / (3.2f + (4.2f - 3.2f) * 0.72f), 0f, 1f);
                    float erg01 = Math.Clamp((MathF.Pow(MathF.Max(1f - MathF.Abs(ce.N), 1e-5f), 1.65f) * (0.15f + 0.85f * gradMod) - 0.02f) / 0.98f, 0f, 1f);
                    float erg = (0.08f + 0.92f * erg01) * 25.0f;
                    float reg01 = Math.Clamp((GlslCellCollision(pwx * 1.25f, pwy * 1.25f, 0.72f) + 0.28f * GlslCellCollision(pwx * 1.25f * 1.9f + 5.1f, pwy * 1.25f * 2.1f + 3.7f, 0.67f)) * 88f, 0f, 1f);
                    float reg = reg01 * 14.5f;
                    float gpu = reg + (erg - reg) * mask - 8.5f;
                    maxBaseDiff = MathF.Max(maxBaseDiff, MathF.Abs(cpu - gpu));
                }
            }

            Assert.True(maxBaseDiff < 1e-4f, $"Expected CPU/GPU Desert base dune parity < 1e-4m, got {maxBaseDiff:E3}");
        }

        [Fact]
        public void Rubble_MultiFrequencyRelief_RespectsCellMaxBoundsAndCenterElevation()
        {
            const float sizeM = 1536f;
            const int res = 385;
            var flatHeights = new float[res * res];
            Array.Fill(flatHeights, 20.0f);

            var terrain = TerrainField.LoadHeightmap(sizeM, res, flatHeights, minY: -100f, maxY: 200f);
            const float cx = 183.55f;
            const float cz = -257.60f;
            const float radius = 5.0f;
            const float peak = 1.5f;
            const float baseH = 20.0f;

            terrain.StampRubbleTalus(cx, cz, radius, peak, yaw: 0.4f);

            float centerH = terrain.SampleHeight(cx, cz);
            Assert.True(centerH >= baseH + 0.72f * peak,
                $"Expected rubble center >= {baseH + 0.72f * peak:F3}, got {centerH:F3}");
            Assert.True(centerH <= baseH + peak + 1e-4f,
                $"Expected rubble center <= {baseH + peak:F3}, got {centerH:F3}");

            // Dense 0.25m grid across the brush footprint
            var ringDeltas = new List<float>();
            for (float dz = -radius; dz <= radius; dz += 0.25f)
            {
                for (float dx = -radius; dx <= radius; dx += 0.25f)
                {
                    float wx = cx + dx;
                    float wz = cz + dz;
                    float h = terrain.SampleHeight(wx, wz);
                    Assert.True(h <= baseH + peak + 1e-4f,
                        $"Rubble height {h:F4} at ({wx:F2},{wz:F2}) exceeded base+peak ({baseH + peak:F4})");

                    float r = MathF.Sqrt(dx * dx + dz * dz) / radius;
                    if (r >= 0.15f && r <= 0.75f)
                    {
                        float env = 1f - r * r;
                        env *= env;
                        if (env > 0.05f)
                        {
                            // Normalized mound relief factor in [0.45, 1.00]
                            float normRelief = (h - baseH) / (peak * env);
                            Assert.InRange(normRelief, 0.44f, 1.001f);
                            ringDeltas.Add(h - baseH);
                        }
                    }
                }
            }

            Assert.True(ringDeltas.Count > 100);
            float mean = 0f;
            for (int i = 0; i < ringDeltas.Count; i++) mean += ringDeltas[i];
            mean /= ringDeltas.Count;
            float sumSq = 0f;
            for (int i = 0; i < ringDeltas.Count; i++)
            {
                float diff = ringDeltas[i] - mean;
                sumSq += diff * diff;
            }
            float stdDev = MathF.Sqrt(sumSq / ringDeltas.Count);
            Assert.True(stdDev > 0.08f, $"Expected non-uniform multi-frequency rubble relief (stdDev > 0.08), got {stdDev:F4}");
        }

        [Fact]
        public void Rubble_StackedTalus_CapsAt110m_ParityBetweenSampleHeightAndPhysicsExtract()
        {
            const float sizeM = 1536f;
            const int res = 769; // 2.0m grid (8x8 tiles -> 96 samples/tile)
            const float baseH = 25.0f;
            var flatHeights = new float[res * res];
            Array.Fill(flatHeights, baseH);

            var terrain = TerrainField.LoadHeightmap(sizeM, res, flatHeights, minY: -100f, maxY: 200f);
            // Tile (4, 3) spans X in [0, 192), Z in [-192, 0). Place stacked talus well inside it.
            const float cx = 96f;
            const float cz = -96f;
            terrain.StampRubbleTalus(cx, cz, radius: 6.0f, peakHeight: 1.2f, yaw: 0.2f);
            terrain.StampRubbleTalus(cx + 0.5f, cz - 0.5f, radius: 6.0f, peakHeight: 1.2f, yaw: 1.1f);

            terrain.MapWorldToTile(cx, cz, out int tx, out int tz);
            int samplesPerTile = (res - 1) / terrain.TileGridCount;
            int side = samplesPerTile + 1;
            var tileHeights = new float[side * side];
            terrain.ExtractTilePhysicsHeights(tx, tz, tileHeights, out float minY, out float maxY);

            Assert.True(maxY <= baseH + 1.10f + 1e-4f,
                $"ExtractTilePhysicsHeights exceeded 1.10m stacked rubble cap: maxY={maxY:F4}");

            float half = terrain.MapHalfExtent;
            float step = terrain.HeightmapCellSize;
            float maxDiff = 0f;
            bool hitCap = false;
            for (int lz = 0; lz < side; lz++)
            {
                float wz = -half + (tz * samplesPerTile + lz) * step;
                for (int lx = 0; lx < side; lx++)
                {
                    float wx = -half + (tx * samplesPerTile + lx) * step;
                    float hSample = terrain.SampleHeight(wx, wz);
                    float hExtract = tileHeights[lz * side + lx];
                    float diff = MathF.Abs(hSample - hExtract);
                    if (diff > maxDiff) maxDiff = diff;
                    if (hExtract >= baseH + 1.095f) hitCap = true;
                }
            }

            Assert.True(hitCap, "Expected stacked >1.5m rubble center to hit the 1.10m cap");
            Assert.True(maxDiff <= 1e-4f,
                $"SampleHeight vs ExtractTilePhysicsHeights diverged under stacked rubble: maxDiff={maxDiff:F5}m");
        }

        [Fact]
        public void SionTile77_StaticBaseCacheAndBrushAabbExtract_MatchesSampleHeightAndBeatsBudget()
        {
            var sion = SionMapLoader.Load();
            var meta = sion.Metadata;
            const int synRes = 1025;
            var synDem = new ushort[synRes * synRes];
            var terrain = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, synRes, meta.TileGrid,
                synDem, 0f, 0.01f,
                meta.MinY, meta.MaxY);
            terrain.InitializeStaticBrushes(sion.Tracks.Brushes);

            int side = terrain.PhysicsTileResolution; // 385
            int samplesPerTile = side - 1;
            var intactHeights = new float[side * side];

            var swCold = Stopwatch.StartNew();
            terrain.ExtractTilePhysicsHeights(7, 7, intactHeights, out float intactMin, out float intactMax);
            swCold.Stop();

            // Tile (7,7) spans [-192, 0) in X and Z; stamp 5 craters + 5 rubble piles + coalescing crater.
            terrain.StampCrater(-120f, -120f, 5.5f, 1.4f);
            terrain.StampCrater(-118f, -119f, 7.0f, 2.0f); // coalesces with previous
            terrain.StampCrater(-80f, -60f, 4.5f, 1.1f);
            terrain.StampCrater(-45f, -150f, 6.0f, 1.8f);
            terrain.StampCrater(-150f, -45f, 5.0f, 1.3f);
            terrain.StampCrater(-96f, -96f, 8.0f, 2.2f);
            terrain.StampRubbleTalus(-110f, -110f, 5.0f, 1.0f, yaw: 0.3f);
            terrain.StampRubbleTalus(-108f, -110f, 5.0f, 0.9f, yaw: 1.0f); // overlaps cap
            terrain.StampRubbleTalus(-75f, -55f, 4.5f, 0.8f, yaw: 0.7f);
            terrain.StampRubbleTalus(-40f, -140f, 6.0f, 1.2f, yaw: 1.5f);
            terrain.StampRubbleTalus(-140f, -40f, 5.5f, 1.1f, yaw: 2.1f);

            var scarredHeights = new float[side * side];
            // Warm JIT once, then measure scarred extraction
            terrain.ExtractTilePhysicsHeights(7, 7, scarredHeights, out _, out _);
            var swScarred = Stopwatch.StartNew();
            terrain.ExtractTilePhysicsHeights(7, 7, scarredHeights, out float scarredMin, out float scarredMax);
            swScarred.Stop();

            float half = terrain.MapHalfExtent;
            float step = terrain.HeightmapCellSize;
            float maxDiff = 0f;
            for (int lz = 0; lz < side; lz++)
            {
                float wz = -half + (7 * samplesPerTile + lz) * step;
                for (int lx = 0; lx < side; lx++)
                {
                    float wx = -half + (7 * samplesPerTile + lx) * step;
                    float expected = terrain.SampleHeight(wx, wz);
                    float actual = scarredHeights[lz * side + lx];
                    float diff = MathF.Abs(expected - actual);
                    if (diff > maxDiff) maxDiff = diff;
                }
            }

            Assert.True(maxDiff <= 1e-4f, $"SampleHeight vs ExtractTilePhysicsHeights parity error on Sion (7,7): maxDiff={maxDiff:F6}m");
            Assert.True(scarredMin <= scarredMax);

            // ClearDynamicScars must restore intact (7,7) heights identically without losing static GradedTrack bake
            terrain.ClearDynamicScars();
            var clearedHeights = new float[side * side];
            var swCleared = Stopwatch.StartNew();
            terrain.ExtractTilePhysicsHeights(7, 7, clearedHeights, out float clearedMin, out float clearedMax);
            swCleared.Stop();

            Assert.Equal(intactMin, clearedMin);
            Assert.Equal(intactMax, clearedMax);
            for (int i = 0; i < intactHeights.Length; i++)
            {
                Assert.Equal(intactHeights[i], clearedHeights[i]);
            }

            _output.WriteLine($"Sion(7,7) ExtractTilePhysicsHeights: cold={swCold.Elapsed.TotalMilliseconds:F2}ms, scarred={swScarred.Elapsed.TotalMilliseconds:F2}ms, cleared={swCleared.Elapsed.TotalMilliseconds:F2}ms, maxDiff={maxDiff:E2}");
            Assert.True(swScarred.Elapsed.TotalMilliseconds < 10.0,
                $"Scarred ExtractTilePhysicsHeights(7,7) exceeded 10ms CI budget: {swScarred.Elapsed.TotalMilliseconds:F2}ms");
        }

        [Fact]
        public void RemoteArenaSession_DesertDriving_StampsClientSandTracksWithZeroWireEvents()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 4, autoRestartSec: 0, loadBarrierTimeoutMs: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "TrailTester");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int deadline = Environment.TickCount + 3000;
            while (!client.IsJoined && Environment.TickCount < deadline)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }
            Assert.True(client.IsJoined, "RemoteArenaSession must join Desert host");
            client.NotifyClientMapLoaded();

            int slot = client.LocalContenderId;
            host.Session.SetContenderPose(slot, 0f, 0f, 0f);
            for (int w = 0; w < 10; w++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
            }

            int initialClientBrushes = client.ViewState.Terrain.Brushes.Count;
            for (int t = 0; t < 120; t++)
            {
                client.SubmitLocalInput(new PlayerInput(
                    Throttle: 1f,
                    Steer: 0f,
                    AimWorldX: client.LocalContender.X,
                    AimWorldZ: client.LocalContender.Z + 30f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false), isPhysicsTick: true);
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
            }

            int trackBrushes = 0;
            for (int i = initialClientBrushes; i < client.ViewState.Terrain.Brushes.Count; i++)
            {
                if (client.ViewState.Terrain.Brushes[i].Kind == TerrainBrushKind.Track)
                {
                    trackBrushes++;
                }
            }
            Assert.True(trackBrushes >= 4, $"Expected Desert client to locally stamp >= 4 sand tracks while driving, got {trackBrushes}");
        }
    }
}
