using System;
using System.Numerics;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionTrackAndPitFixTests
    {
        private sealed class StepDropWorldQuery : IBotWorldQuery
        {
            private readonly float _dropAtZ;
            private readonly float _dropMeters;

            public StepDropWorldQuery(float dropAtZ, float dropMeters)
            {
                _dropAtZ = dropAtZ;
                _dropMeters = dropMeters;
            }

            public float MinX => -750f;
            public float MaxX => 750f;
            public float MinZ => -750f;
            public float MaxZ => 750f;
            public float MaxSensorRangeMeters => 450f;
            public float SampleTerrainHeight(float x, float z) => z >= _dropAtZ ? -_dropMeters : 0f;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) => (0f, 1f, 0f);
            public bool IsPointBlocked(float x, float z, float paddingMeters = 0f) => false;
            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) => true;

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

        [Fact]
        public void SionTracks_OpenSpanCanopyAndCatenaryPortal_ProduceZeroIntactPushOut()
        {
            var state = new MatchState(seed: 42, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
            Assert.NotNull(state.SionCity);
            SionCityDestructionState city = state.SionCity!;

            // 1. Gare SBB Perron Canopy 1 open track (-184.58, 7.75, 516.44)
            bool canopyPushed = city.TryResolveIntactBuildingOverlap(
                x: -184.58f,
                yBottom: 7.75f,
                yTop: 10.25f,
                z: 516.44f,
                padding: 1.6f,
                out float outCanopyX,
                out float outCanopyZ,
                out Vector2 canopyNormal);
            Assert.False(canopyPushed, $"Expected zero push-out under Perron Canopy 1, got ({outCanopyX}, {outCanopyZ}) normal={canopyNormal}");
            Assert.Equal(-184.58f, outCanopyX);
            Assert.Equal(516.44f, outCanopyZ);

            // 2. SBB Catenary Portal 7 open track center span (-230.98, 7.8, 531.3)
            bool catenaryPushed = city.TryResolveIntactBuildingOverlap(
                x: -230.98f,
                yBottom: 7.8f,
                yTop: 10.3f,
                z: 531.3f,
                padding: 1.6f,
                out float outCatX,
                out float outCatZ,
                out Vector2 catNormal);
            Assert.False(catenaryPushed, $"Expected zero push-out under SBB Catenary Portal 7, got ({outCatX}, {outCatZ}) normal={catNormal}");
            Assert.Equal(-230.98f, outCatX);
            Assert.Equal(531.3f, outCatZ);
        }

        [Fact]
        public void FindClearSionPoint_RejectsSunkenSpawnPlazaAndRiverbankPits()
        {
            var state = new MatchState(seed: 42, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);

            // 1. Sunken spawn-plaza pit (-407.4, 694.4)
            var (px1, pz1) = state.FindClearDropPoint(-407.4f, 694.4f, pad: 2.5f);
            float dist1 = MathF.Sqrt((px1 - (-407.4f)) * (px1 - (-407.4f)) + (pz1 - 694.4f) * (pz1 - 694.4f));
            Assert.True(dist1 >= 6.0f, $"Expected FindClearDropPoint to move outside spawn-plaza pit (-407.4, 694.4), got ({px1:F2}, {pz1:F2}) dist={dist1:F2}m");

            // 2. Sunken riverbank pit (395.0, -30.0)
            var (px2, pz2) = state.FindClearDropPoint(395.0f, -30.0f, pad: 2.5f);
            float dist2 = MathF.Sqrt((px2 - 395.0f) * (px2 - 395.0f) + (pz2 - (-30.0f)) * (pz2 - (-30.0f)));
            Assert.True(dist2 >= 6.0f, $"Expected FindClearDropPoint to move outside riverbank pit (395.0, -30.0), got ({px2:F2}, {pz2:F2}) dist={dist2:F2}m");
        }

        private sealed class SmoothSlopeWorldQuery : IBotWorldQuery
        {
            private readonly float _tanAngle;
            private readonly float _cosAngle;
            private readonly float _sinAngle;

            public SmoothSlopeWorldQuery(float slopeDegrees)
            {
                float rad = slopeDegrees * (MathF.PI / 180f);
                _tanAngle = MathF.Tan(rad);
                _cosAngle = MathF.Cos(rad);
                _sinAngle = MathF.Sin(rad);
            }

            public float MinX => -750f;
            public float MaxX => 750f;
            public float MinZ => -750f;
            public float MaxZ => 750f;
            public float MaxSensorRangeMeters => 450f;
            public float SampleTerrainHeight(float x, float z) => z * _tanAngle;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) => (0f, _cosAngle, -_sinAngle);
            public bool IsPointBlocked(float x, float z, float paddingMeters = 0f) => false;
            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) => true;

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

        [Fact]
        public void BotNavigationController_IsHeadingPassable_RejectsVerticalDropOffAndAllowsSmooth22DegSlope()
        {
            // 1. Sharp 2.5m drop-off at 3.0m ahead (between 2.0m and 4.5m probe) -> rejected.
            var farStepWorld = new StepDropWorldQuery(dropAtZ: 3.0f, dropMeters: 2.5f);
            Assert.False(BotNavigationController.IsHeadingPassable(farStepWorld, selfX: 0f, selfZ: 0f, yaw: 0f, pad: 2.2f));
            Assert.True(BotNavigationController.IsHeadingPassable(farStepWorld, selfX: 0f, selfZ: 0f, yaw: MathF.PI, pad: 2.2f));

            // 2. Sharp 2.5m drop-off at 1.5m ahead (within first 2.0m step) -> rejected.
            var nearStepWorld = new StepDropWorldQuery(dropAtZ: 1.5f, dropMeters: 2.5f);
            Assert.False(BotNavigationController.IsHeadingPassable(nearStepWorld, selfX: 0f, selfZ: 0f, yaw: 0f, pad: 2.2f));

            // 3. Smooth 22-degree dune/hill slope -> passable both uphill and downhill.
            var smoothSlopeWorld = new SmoothSlopeWorldQuery(slopeDegrees: 22f);
            Assert.True(BotNavigationController.IsHeadingPassable(smoothSlopeWorld, selfX: 0f, selfZ: 0f, yaw: 0f, pad: 2.2f));
            Assert.True(BotNavigationController.IsHeadingPassable(smoothSlopeWorld, selfX: 0f, selfZ: 0f, yaw: MathF.PI, pad: 2.2f));
        }
    }
}
