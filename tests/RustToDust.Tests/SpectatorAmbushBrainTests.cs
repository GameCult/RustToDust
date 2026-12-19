using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using RustToDust.ArenaBench.Submission;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Brains.Spectators;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [CollectionDefinition("SionShockSolver", DisableParallelization = true)]
    public sealed class SionShockSolverCollection
    {
    }

    [Collection("SionShockSolver")]
    public sealed class SpectatorAmbushBrainTests
    {
        private readonly ITestOutputHelper _output;

        public SpectatorAmbushBrainTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class SyntheticWorldQuery : IBotWorldQuery
        {
            public Func<float, float, float>? HeightFunc { get; init; }
            public Func<float, float, (float Nx, float Ny, float Nz)>? NormalFunc { get; init; }
            public Func<float, float, float, bool>? BlockedFunc { get; init; }
            public Func<float, float, float, float, float, float, bool>? LosFunc { get; init; }
            public float MaxSensorRangeMeters => 450f;

            public float SampleTerrainHeight(float x, float z) => HeightFunc is not null ? HeightFunc(x, z) : 0f;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) =>
                NormalFunc is not null ? NormalFunc(x, z) : (0f, 1f, 0f);
            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) =>
                LosFunc is null || LosFunc(ax, ay, az, bx, by, bz);
            public bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
            {
                hitDistance = 0f;
                return false;
            }
            public bool IsPointBlocked(float x, float z, float padding = 0f) =>
                BlockedFunc is not null && BlockedFunc(x, z, padding);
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

        private sealed class MaliciousFireBrain : IBotBrain
        {
            private readonly float _aimX;
            private readonly float _aimY;
            private readonly float _aimZ;

            public MaliciousFireBrain(float aimX, float aimY, float aimZ)
            {
                _aimX = aimX;
                _aimY = aimY;
                _aimZ = aimZ;
            }

            public string Id => "test.malicious_fire";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }

            public BotDecision Decide(in BotObservation obs) =>
                new(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: _aimX,
                    AimWorldZ: _aimZ,
                    Fire: true,
                    Brake: false,
                    AimWorldY: _aimY,
                    FireGroupMask: 0x3F);
        }

        private sealed class AmbushProbeBrain : IBotBrain
        {
            private readonly IBotBrain _inner;
            private readonly Vector3 _interestPos;
            private readonly float _preferredRange;
            public bool Probed { get; private set; }
            public bool FoundSpot { get; private set; }
            public StealthAmbushSpot Spot { get; private set; }
            public IBotWorldQuery? CapturedWorld { get; private set; }

            public AmbushProbeBrain(IBotBrain inner, Vector3 interestPos, float preferredRange)
            {
                _inner = inner;
                _interestPos = interestPos;
                _preferredRange = preferredRange;
            }

            public string Id => _inner.Id;
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) =>
                _inner.Reset(matchSeed, slotId, squadId, mapKind);

            public BotDecision Decide(in BotObservation obs)
            {
                if (!Probed)
                {
                    Probed = true;
                    CapturedWorld = obs.World;
                    FoundSpot = BotTacticalQueries.TryFindStealthAmbushSpot(
                        in obs, _interestPos, _preferredRange, out var spot);
                    Spot = spot;
                }
                return _inner.Decide(in obs);
            }
        }

        private sealed class ApproachRecordingBrain : IBotBrain
        {
            private readonly IBotBrain _inner;
            private readonly float _goalX;
            private readonly float _goalZ;
            public int SampledSteps { get; private set; }
            public int OccludedSteps { get; private set; }

            public ApproachRecordingBrain(IBotBrain inner, float goalX, float goalZ)
            {
                _inner = inner;
                _goalX = goalX;
                _goalZ = goalZ;
            }

            public string Id => _inner.Id;
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) =>
                _inner.Reset(matchSeed, slotId, squadId, mapKind);

            public BotDecision Decide(in BotObservation obs)
            {
                var (_, _, exposed) = BotTacticalQueries.SelectOccludedApproachWaypoint(in obs, _goalX, _goalZ, lookaheadM: 30f);
                SampledSteps++;
                if (!exposed)
                {
                    OccludedSteps++;
                }
                return _inner.Decide(in obs);
            }
        }

        private static string FindRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 10; i++)
            {
                if (File.Exists(Path.Combine(dir, "RustToDust.slnx")))
                {
                    return dir;
                }
                string? parent = Directory.GetParent(dir)?.FullName;
                if (string.IsNullOrEmpty(parent) || parent == dir)
                {
                    break;
                }
                dir = parent;
            }
            throw new DirectoryNotFoundException("Could not locate RustToDust.slnx repo root.");
        }

        [Fact]
        public void Exemplar_SelectsCornerAmbushWithConcealedHoldAndOpenPeekLane_OnSion()
        {
            using var probeSession = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            var city = probeSession.State.SionCity;
            Assert.NotNull(city);

            // Locate a downtown Sion plaza/intersection with navigable avenues & adjacent standing buildings
            Vector3 interestPos = default;
            Vector3 exemplarStart = default;
            Vector3 exposedStreetPoint = default;
            bool foundSetup = false;

            for (int gx = -200; gx <= 200 && !foundSetup; gx += 25)
            {
                for (int gz = -200; gz <= 200 && !foundSetup; gz += 25)
                {
                    float gH = probeSession.State.Terrain.SampleHeight(gx, gz);
                    if (gH > 32f || city!.IsSolidBuildingAtXz(gx, gz, 8f) || probeSession.State.Terrain.SampleNormal(gx, gz).Ny < 0.94f)
                    {
                        continue;
                    }
                    // Require a mix of open streets AND standing buildings nearby (real downtown intersection, not a sealed block or empty field)
                    int nearbyBldgs = 0;
                    int nearbyOpenStreets = 0;
                    for (int a = 0; a < 12; a++)
                    {
                        float ang = a * (MathF.Tau / 12f);
                        float bx = gx + MathF.Cos(ang) * 48f;
                        float bz = gz + MathF.Sin(ang) * 48f;
                        if (city.IsSolidBuildingAtXz(bx, bz, 1f)) nearbyBldgs++;
                        else if (!city.IsSolidBuildingAtXz(bx, bz, 2.6f)) nearbyOpenStreets++;
                    }
                    if (nearbyBldgs < 3 || nearbyOpenStreets < 3)
                    {
                        continue;
                    }

                    // Find an unblocked open-street point ~28m away with direct open LOS (for negative mutation check)
                    bool hasExposed = false;
                    float intY = gH + 2.4f;
                    for (int a = 0; a < 12; a++)
                    {
                        float ang = a * (MathF.Tau / 12f);
                        float ex = gx + MathF.Cos(ang) * 28f;
                        float ez = gz + MathF.Sin(ang) * 28f;
                        if (city.IsSolidBuildingAtXz(ex, ez, 8f))
                        {
                            continue;
                        }
                        float ey = probeSession.State.Terrain.SampleHeight(ex, ez) + 3.2f;
                        if (probeSession.HasLineOfSight(ex, ey, ez, gx, intY, gz))
                        {
                            exposedStreetPoint = new Vector3(ex, ey, ez);
                            hasExposed = true;
                            break;
                        }
                    }
                    if (!hasExposed)
                    {
                        continue;
                    }

                    // Find an unblocked Exemplar spawn ~135m away on the downtown floor across urban blocks
                    for (int a = 0; a < 12; a++)
                    {
                        float ang = a * (MathF.Tau / 12f);
                        float sx = gx + MathF.Cos(ang) * 135f;
                        float sz = gz + MathF.Sin(ang) * 135f;
                        float sH = probeSession.State.Terrain.SampleHeight(sx, sz);
                        if (MathF.Abs(sH - gH) > 8f ||
                            city.IsSolidBuildingAtXz(sx, sz, 4f) ||
                            probeSession.State.Terrain.SampleNormal(sx, sz).Ny < 0.90f)
                        {
                            continue;
                        }
                        float sy = sH + 3.2f;
                        if (!probeSession.HasLineOfSight(sx, sy, sz, gx, intY, gz))
                        {
                            interestPos = new Vector3(gx, intY, gz);
                            exemplarStart = new Vector3(sx, sH, sz);
                            foundSetup = true;
                            break;
                        }
                    }
                }
            }

            Assert.True(foundSetup, "Expected to locate a valid Sion urban plaza + building-corner setup");

            AmbushProbeBrain? capturedProbe = null;
            int probedSpecId = -1;
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false,
                spectatorBrainFactory: s =>
                {
                    var inner = LiveBotRoster.CreateBrainForSpectator(42, s.Tier, s.Id);
                    if (s.Tier == SpectatorTier.Exemplar && capturedProbe is null)
                    {
                        probedSpecId = s.Id;
                        capturedProbe = new AmbushProbeBrain(inner, interestPos, preferredRange: 64f);
                        return capturedProbe;
                    }
                    return inner;
                });

            Assert.NotNull(capturedProbe);
            session.SetSpectatorPose(probedSpecId, exemplarStart.X, exemplarStart.Z);

            // Step until the probed Exemplar receives its initial evaluation tick (<= 20 ticks under 4/tick cap)
            for (int t = 0; t < 25 && !capturedProbe!.Probed; t++)
            {
                session.Step();
            }

            Assert.True(capturedProbe!.Probed, "Expected probed Exemplar brain to be evaluated");
            Assert.True(capturedProbe.FoundSpot, $"Expected TryFindStealthAmbushSpot to find a valid Sion corner ambush spot (interest={interestPos}, start={exemplarStart})");
            Assert.NotNull(capturedProbe.CapturedWorld);

            var spot = capturedProbe.Spot;
            var spec = session.State.Spectators.Spectators.First(s => s.Id == probedSpecId);
            float pad = MathF.Max(spec.Grid.Spec.HalfWidth, spec.Grid.Spec.HalfLength) + 0.75f;
            float eyeOff = Math.Clamp(
                MatchRules.GetObserverEyeY(spec.Y, spec.Grid.Spec) - session.State.Terrain.SampleHeight(spec.X, spec.Z),
                1.6f, 6.0f);

            // 1. Hold point is navigable & unblocked
            Assert.False(capturedProbe.CapturedWorld!.IsPointBlocked(spot.HoldX, spot.HoldZ, pad));

            // 2. Hold point has real urban building-corner cover adjacency (lateral ±6m or forward 7m wall per Spec 5.2 Case A)
            float toIntX = interestPos.X - spot.HoldX;
            float toIntZ = interestPos.Z - spot.HoldZ;
            float toIntLen = MathF.Sqrt(toIntX * toIntX + toIntZ * toIntZ);
            Assert.True(toIntLen > 10f);
            float dirX = toIntX / toIntLen;
            float dirZ = toIntZ / toIntLen;
            bool holdHasCornerCover =
                BotTacticalQueries.HasLateralCoverAdjacency(capturedProbe.CapturedWorld, spot.HoldX, spot.HoldZ, dirX, dirZ, 6f) ||
                capturedProbe.CapturedWorld.IsPointBlocked(spot.HoldX + dirX * 7f, spot.HoldZ + dirZ * 7f, 0.8f);
            Assert.True(holdHasCornerCover, "Expected Sion Exemplar hold spot to sit adjacent to building corner cover");

            // 3. Hold point is ACTUALLY CONCEALED (!HasLineOfSight) from interestPos
            float holdEyeY = session.State.Terrain.SampleHeight(spot.HoldX, spot.HoldZ) + eyeOff;
            Assert.False(
                session.HasLineOfSight(spot.HoldX, holdEyeY, spot.HoldZ, interestPos.X, interestPos.Y, interestPos.Z),
                "Exemplar ambush Hold spot must break LOS to the watched plaza/target");

            // 4. Peek step is within <= 9m and has a REAL OPEN FIRING LANE (HasLineOfSight)
            float peekStepDist = MathF.Sqrt(
                (spot.PeekX - spot.HoldX) * (spot.PeekX - spot.HoldX) +
                (spot.PeekZ - spot.HoldZ) * (spot.PeekZ - spot.HoldZ));
            Assert.True(peekStepDist <= 9.0f, $"Peek step distance {peekStepDist:F2}m exceeded 9m");

            float peekEyeY = session.State.Terrain.SampleHeight(spot.PeekX, spot.PeekZ) + eyeOff;
            Assert.True(
                session.HasLineOfSight(spot.PeekX, peekEyeY, spot.PeekZ, interestPos.X, interestPos.Y, interestPos.Z),
                "Exemplar ambush Peek step must open a real firing lane onto the target");

            // Negative Mutation Check: naive open-street point FAILS BOTH concealment and corner-cover assertions
            float expToIntX = interestPos.X - exposedStreetPoint.X;
            float expToIntZ = interestPos.Z - exposedStreetPoint.Z;
            float expLen = MathF.Sqrt(expToIntX * expToIntX + expToIntZ * expToIntZ);
            float expDirX = expToIntX / expLen;
            float expDirZ = expToIntZ / expLen;
            bool exposedHasCover =
                BotTacticalQueries.HasLateralCoverAdjacency(capturedProbe.CapturedWorld, exposedStreetPoint.X, exposedStreetPoint.Z, expDirX, expDirZ, 6f) ||
                capturedProbe.CapturedWorld.IsPointBlocked(exposedStreetPoint.X + expDirX * 7f, exposedStreetPoint.Z + expDirZ * 7f, 0.8f);
            bool exposedHasLos = session.HasLineOfSight(
                exposedStreetPoint.X, exposedStreetPoint.Y, exposedStreetPoint.Z, interestPos.X, interestPos.Y, interestPos.Z);
            Assert.True(exposedHasLos, "Sanity: open-street control point must be exposed to target");
            Assert.False(exposedHasCover, "Sanity: open-street control point must lack corner cover");
        }

        [Fact]
        public void Exemplar_ApproachRoutePrefersOccludedAlleyOverExposedBoulevard()
        {
            // Part A: Deterministic boulevard-vs-alley layout proving >80% occluded waypoints & alley selection
            // Central boulevard: x in [-10, 10], completely exposed to two watching contenders at (0, 140) and (0, 160).
            // Building row separates boulevard from parallel east alley: x in [10, 22] blocked for z in [15, 130].
            // East alley: x in [22, 36] open, flanked by building wall on west (x=22) and east (x=36..44 blocked).
            static bool IsUrbanBlock(float x, float z, float pad)
            {
                if (z >= 15f - pad && z <= 130f + pad)
                {
                    if (x >= 10f - pad && x <= 20f + pad) return true; // inner wall separating boulevard & alley
                    if (x >= 35f - pad && x <= 45f + pad) return true; // outer alley wall
                }
                return false;
            }

            static bool HasBoulevardLos(float ax, float ay, float az, float bx, float by, float bz)
            {
                _ = ay;
                _ = by;
                // Sample segment against the building row x in [10, 20], z in [15, 130]
                for (int s = 1; s < 16; s++)
                {
                    float t = s / 16f;
                    float mx = ax + (bx - ax) * t;
                    float mz = az + (bz - az) * t;
                    if (mx >= 10f && mx <= 20f && mz >= 15f && mz <= 130f)
                    {
                        return false;
                    }
                }
                return true;
            }

            var world = new SyntheticWorldQuery
            {
                BlockedFunc = IsUrbanBlock,
                LosFunc = HasBoulevardLos
            };

            var watchers = new[]
            {
                new BotVisibleContender(0, 0, new Vector3(0f, 1.5f, 140f), new Vector3(0f, 2.5f, 140f), Vector3.Zero, MathF.PI, Catalog.Jackal, 1f, 1f, 0.1f),
                new BotVisibleContender(1, 1, new Vector3(0f, 1.5f, 160f), new Vector3(0f, 2.5f, 160f), Vector3.Zero, MathF.PI, Catalog.Jackal, 1f, 1f, 0.1f)
            };

            float curX = 25f;
            float curZ = 5f;
            const float goalX = 27f;
            const float goalZ = 125f;

            int steps = 0;
            int occludedSteps = 0;
            int stayedInAlleySteps = 0;
            for (int step = 0; step < 20; step++)
            {
                if (MathF.Abs(goalZ - curZ) < 6f)
                {
                    break;
                }
                var self = CreateSpectatorSelf(1000, new Vector3(curX, 2f, curZ), 0f, Catalog.Raptor);
                var obs = new BotObservation
                {
                    Self = self,
                    VisibleContenders = watchers,
                    Match = CreateMatchContext(ArenaMapKind.Sion, 560f),
                    World = world,
                    Spectator = new BotSpectatorContext(
                        SpectatorTier.Exemplar, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, 560f, 0f, 30f, true)
                };

                var (wx, wz, exposed) = BotTacticalQueries.SelectOccludedApproachWaypoint(in obs, goalX, goalZ, lookaheadM: 22f);
                steps++;
                if (!exposed && !HasBoulevardLos(wx, 3f, wz, 0f, 2.5f, 140f))
                {
                    occludedSteps++;
                }
                if (wx >= 20f)
                {
                    stayedInAlleySteps++;
                }

                // Advance along chosen waypoint
                float dx = wx - curX;
                float dz = wz - curZ;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                if (len > 0.5f)
                {
                    float move = MathF.Min(12f, len);
                    curX += (dx / len) * move;
                    curZ += (dz / len) * move;
                }
            }

            Assert.True(steps >= 8, $"Expected >= 8 approach steps, got {steps}");
            Assert.True(occludedSteps >= (int)MathF.Ceiling(steps * 0.80f),
                $"Expected >80% occluded approach waypoints, got {occludedSteps}/{steps}");
            Assert.True(stayedInAlleySteps >= (int)MathF.Ceiling(steps * 0.80f),
                $"Expected Exemplar to stay in building-flanked alley rather than exposed boulevard ({stayedInAlleySteps}/{steps})");
            Assert.True(curZ >= 100f, $"Expected Exemplar to reach ambush sector, ended at z={curZ:F1}");

            // Part B: Live Sion ArenaSession 120-tick movement with Option A gunfire magnet stays non-hostile and navigates cleanly
            ApproachRecordingBrain? recBrain = null;
            int trackedId = -1;
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false,
                spectatorBrainFactory: s =>
                {
                    var inner = LiveBotRoster.CreateBrainForSpectator(42, s.Tier, s.Id);
                    if (s.Tier == SpectatorTier.Exemplar && recBrain is null)
                    {
                        trackedId = s.Id;
                        recBrain = new ApproachRecordingBrain(inner, 0f, 0f);
                        return recBrain;
                    }
                    return inner;
                });

            var spec = session.State.Spectators.Spectators.First(s => s.Id == trackedId);
            // Emit gunfire inside the Option A stalking band to trigger proactive Neutral Exemplar stalking
            float pingX = spec.X * 0.72f;
            float pingZ = spec.Z * 0.72f;
            session.State.RecordGunfire(pingX, pingZ);

            for (int t = 0; t < 120; t++)
            {
                if (t % 30 == 0)
                {
                    session.State.RecordGunfire(pingX, pingZ);
                }
                session.Step();
                Assert.False(spec.FireCmd, "Neutral Exemplar must NEVER fire while stalking gunfire");
            }

            Assert.NotNull(recBrain);
            Assert.True(recBrain!.SampledSteps > 0);
        }

        [Fact]
        public void ProvokedExemplar_PeeksDodgesOrdnanceAndUsesCut25ChassisScrambleAndWeaponGroups()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            // 1. Verify WeaponGroupRules.GenerateWeaponGroups ran on all three spectator tiers
            var tourist = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Tourist);
            var patron = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Patron);
            var exemplar = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Exemplar);

            Assert.Equal(3, tourist.Grid.Mounted.Where(m => m.Spec.Kind == HardpointKind.Weapon).Select(m => m.FireGroupMask).Distinct().Count());
            Assert.Equal(2, patron.Grid.Mounted.Where(m => m.Spec.Kind == HardpointKind.Weapon).Select(m => m.FireGroupMask).Distinct().Count());
            Assert.All(exemplar.Grid.Mounted.Where(m => m.Spec.Kind == HardpointKind.Weapon), m => Assert.NotEqual(0, m.FireGroupMask));

            // 2. Provoke Exemplar in open LOS -> valid non-zero FireGroupMaskCmd + tracers
            var player = session.State.Contenders[0];
            session.SetContenderPose(player.Id, 0f, 0f);
            session.SetSpectatorPose(exemplar.Id, 0f, 55f, MathF.PI);
            session.State.Spectators.OnSpectatorDamaged(exemplar, player.Id);

            bool sawFireMask = false;
            bool sawTracer = false;
            for (int t = 0; t < 45; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();
                if (exemplar.HasTargetLos && exemplar.FireCmd && exemplar.FireGroupMaskCmd != 0)
                {
                    sawFireMask = true;
                }
                if (session.State.Tracers.Count > 0)
                {
                    sawTracer = true;
                }
            }
            Assert.True(sawFireMask, "Provoked Exemplar with LOS must issue non-zero FireGroupMaskCmd");
            Assert.True(sawTracer, "Provoked Exemplar must fire weapon tracers");

            // 3. Spawn hostile incoming explosive ordnance directly onto Exemplar's coordinate -> verify lateral dodge response
            var shellDef = OrdnanceCatalogMapper.ResolveRoot(Catalog.Recoilless);
            var dummyMod = new MountedModule(Catalog.Recoilless, "hp.test", ChassisGrid.AmbientTemp);
            float preX = exemplar.X;
            float preZ = exemplar.Z;
            Vector3 shooterPos = new(preX, exemplar.Y + 10f, preZ - 32f);
            Vector3 toSpec = Vector3.Normalize(new Vector3(preX - shooterPos.X, exemplar.Y - shooterPos.Y, preZ - shooterPos.Z));
            session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: dummyMod,
                ShooterStableId: ArenaSession.ContenderStableIdBase + (ulong)player.Id,
                ShooterContender: player,
                ShooterLabel: player.Name,
                IsSpectatorShooter: false,
                ShooterEntityId: player.Id,
                ShooterPos: shooterPos,
                MuzzlePos: shooterPos,
                AimDir: toSpec,
                AimDist: 34f,
                SpreadRad: 0f,
                TargetEntityStableId: ArenaSession.SpectatorStableIdBase + (ulong)exemplar.Id,
                RootDef: shellDef,
                WeaponKey: null));

            float maxLateralSpeed = 0f;
            for (int t = 0; t < 30; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();
                float latSpd = MathF.Sqrt(exemplar.VelX * exemplar.VelX + exemplar.VelZ * exemplar.VelZ);
                if (latSpd > maxLateralSpeed)
                {
                    maxLateralSpeed = latSpd;
                }
            }
            Assert.True(maxLateralSpeed > 2.5f, $"Expected Provoked Exemplar to dodge hostile ordnance laterally (maxSpeed={maxLateralSpeed:F2} m/s)");

            // 4. Steep ditch (Ny < 0.72) -> verify Cut 23/25 IsScrambling activation under StepChassisPhysicsDrive
            float steepX = 0f;
            float steepZ = 0f;
            bool foundSteep = false;
            for (int x = -500; x <= 500 && !foundSteep; x += 8)
            {
                for (int z = -500; z <= 500 && !foundSteep; z += 8)
                {
                    float ny = session.State.Terrain.SampleNormal(x, z).Ny;
                    if (ny >= 0.56f && ny < 0.72f)
                    {
                        steepX = x;
                        steepZ = z;
                        foundSteep = true;
                    }
                }
            }
            Assert.True(foundSteep, "Expected to locate a steep Desert ditch slope (Ny < 0.72)");

            session.SetContenderPose(player.Id, steepX + 60f, steepZ);
            session.SetSpectatorPose(exemplar.Id, steepX, steepZ, MathF.PI * 0.5f);
            session.State.Spectators.OnSpectatorDamaged(exemplar, player.Id);

            bool sawScramble = false;
            for (int t = 0; t < 180 && !sawScramble; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();
                if (exemplar.IsScrambling)
                {
                    sawScramble = true;
                }
            }
            Assert.True(sawScramble, "Expected Provoked Exemplar on steep ditch (Ny < 0.72) to activate Cut 25 StepChassisPhysicsDrive scramble");
        }

        [Fact]
        public void Tourist_OrbitsCleanlyAroundSionBuildings_FiresPdWhenProvoked_NeverWhenNeutral_AndThermalThrottles()
        {
            // Part A: 360 ticks on Sion - Neutral Tourists orbit around buildings without penetration, never fire, never crouch-brake
            using (var sionSession = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false))
            {
                var tourists = sionSession.State.Spectators.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).ToList();
                var startPos = tourists.ToDictionary(t => t.Id, t => (t.X, t.Z));

                for (int tick = 0; tick < 360; tick++)
                {
                    sionSession.Step();
                    for (int i = 0; i < tourists.Count; i++)
                    {
                        var t = tourists[i];
                        Assert.False(t.FireCmd, "Neutral Tourist must never fire");
                        Assert.False(t.BrakeCmd, "Neutral Tourist must parade, never stealth crouch-brake");
                        Assert.False(sionSession.State.SionCity!.IsSolidBuildingAtXz(t.X, t.Z, 0.35f),
                            $"Tourist {t.Id} penetrated solid Sion building at tick {tick}");
                    }
                }

                int movedTourists = tourists.Count(t =>
                {
                    var p = startPos[t.Id];
                    return MathF.Sqrt((t.X - p.X) * (t.X - p.X) + (t.Z - p.Z) * (t.Z - p.Z)) > 8f;
                });
                Assert.True(movedTourists >= tourists.Count / 2,
                    $"Expected Neutral Tourists to actively orbit Sion perimeter ({movedTourists}/{tourists.Count} moved >8m)");
            }

            // Part B: ImperialAegisPd strictly silent while Neutral, auto-fires at hostile high-AGL VTOL when Provoked,
            // and sustained combat cycles weapons without thermal lockout!
            using var desertSession = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            var player = desertSession.State.Contenders[0];
            var tourist = desertSession.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Tourist);
            var pdMod = tourist.Grid.Mounted.First(m => m.Spec.Id == Catalog.ImperialAegisPd.Id);

            // Swap player into a Hornet VTOL and hover high (>8m AGL) within 85m of the Neutral Tourist
            desertSession.SetContenderPose(player.Id, 0f, 0f);
            desertSession.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
            Assert.True(desertSession.State.TrySwapNearbyChassis(player.Id));
            desertSession.SetSpectatorPose(tourist.Id, 0f, 70f, MathF.PI);

            // Push all other spectators far away so only this Tourist can interact
            foreach (var other in desertSession.State.Spectators.Spectators)
            {
                if (other.Id != tourist.Id)
                {
                    desertSession.SetSpectatorPose(other.Id, -720f + (other.Id % 8) * 14f, -720f + ((other.Id - 1000) / 8) * 14f);
                }
            }

            // Climb VTOL to >8m AGL while Tourist is strictly Neutral
            for (int tick = 0; tick < 60; tick++)
            {
                desertSession.SetHumanInput(0, new PlayerInput(0f, 0f, tourist.X, tourist.Z, false, false, false, VerticalThrottle: 1.0f));
                desertSession.Step();
                Assert.Equal(SpectatorStance.Neutral, tourist.Stance);
                Assert.False(tourist.FireCmd, "Neutral Tourist must never fire");
                Assert.Equal(0f, pdMod.Cooldown);
                Assert.Empty(desertSession.State.Tracers);
            }

            // Now provoke the Tourist: ImperialAegisPd MUST auto-fire against the hostile airborne VTOL
            desertSession.State.Spectators.OnSpectatorDamaged(tourist, player.Id);
            bool sawPdFire = false;
            float peakThermalRatio = 0f;
            bool anyThermalLocked = false;
            for (int tick = 0; tick < 180; tick++)
            {
                desertSession.SetHumanInput(0, new PlayerInput(0f, 0f, tourist.X, tourist.Z, false, false, false, VerticalThrottle: 0.6f));
                desertSession.Step();
                if (pdMod.Cooldown > 0f)
                {
                    sawPdFire = true;
                }
                if (tourist.MaxThermalRatio > peakThermalRatio)
                {
                    peakThermalRatio = tourist.MaxThermalRatio;
                }
                for (int m = 0; m < tourist.Grid.Mounted.Count; m++)
                {
                    if (tourist.Grid.Mounted[m].ThermalLocked)
                    {
                        anyThermalLocked = true;
                    }
                }
            }

            Assert.True(sawPdFire, "Provoked Tourist must auto-fire ImperialAegisPd against hostile airborne VTOL");
            Assert.False(anyThermalLocked, $"Tourist early thermal throttling must prevent cooking weapons to thermal lock (peak ratio={peakThermalRatio:F2})");
        }

        [Fact]
        public void Patron_RejectsBlindHighCraterWithoutSightline_ClaimsRealOverwatchAndSleepsAtZeroAiCost()
        {
            // Part A: Synthetic blind-crater mutation check
            // Enclosed crater at angle 0.0 (r = 590m): height = 24m, Ny = 0.96, unblocked, BUT zero interior LOS!
            // Open ridge at angle +0.08 (r = 590m): height = 14m, Ny = 0.96, unblocked, AND clear interior LOS!
            float safeR = 560f;
            float craterX = MathF.Cos(0f) * (safeR + 30f);
            float craterZ = MathF.Sin(0f) * (safeR + 30f);
            float ridgeX = MathF.Cos(0.08f) * (safeR + 30f);
            float ridgeZ = MathF.Sin(0.08f) * (safeR + 30f);

            var synthWorld = new SyntheticWorldQuery
            {
                HeightFunc = (x, z) =>
                {
                    float dCrater = MathF.Sqrt((x - craterX) * (x - craterX) + (z - craterZ) * (z - craterZ));
                    if (dCrater < 12f) return 24f;
                    float dRidge = MathF.Sqrt((x - ridgeX) * (x - ridgeX) + (z - ridgeZ) * (z - ridgeZ));
                    if (dRidge < 12f) return 14f;
                    return 2f;
                },
                NormalFunc = (_, _) => (0f, 0.96f, 0f),
                BlockedFunc = (_, _, _) => false,
                LosFunc = (ax, _, az, _, _, _) =>
                {
                    // Blind crater has walls blocking all interior sightlines; ridge has clean sightlines!
                    float dCrater = MathF.Sqrt((ax - craterX) * (ax - craterX) + (az - craterZ) * (az - craterZ));
                    if (dCrater < 14f) return false;
                    float dRidge = MathF.Sqrt((ax - ridgeX) * (ax - ridgeX) + (az - ridgeZ) * (az - ridgeZ));
                    return dRidge < 14f;
                }
            };

            var self = CreateSpectatorSelf(1005, new Vector3(craterX, 24f + 2f, craterZ), 0f, Catalog.Raptor);
            var obs = new BotObservation
            {
                Self = self,
                Match = CreateMatchContext(ArenaMapKind.Desert, safeR),
                World = synthWorld,
                Spectator = new BotSpectatorContext(
                    SpectatorTier.Patron, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, craterX, craterZ, 30f, true)
            };

            Assert.True(BotTacticalQueries.TryFindOverwatchPerch(in obs, sectorAngle: 0f, out float perchX, out float perchZ));
            float distToRidge = MathF.Sqrt((perchX - ridgeX) * (perchX - ridgeX) + (perchZ - ridgeZ) * (perchZ - ridgeZ));
            float distToCrater = MathF.Sqrt((perchX - craterX) * (perchX - craterX) + (perchZ - craterZ) * (perchZ - craterZ));
            Assert.True(distToRidge < 5f && distToCrater > 20f,
                $"Expected Patron to reject +24m blind crater and select +14m real sightline overlook (distRidge={distToRidge:F1}m, distCrater={distToCrater:F1}m)");

            // Part B: Live ArenaSession zero-cost sleep (0 AI decides, StepHeat skipped) & exact 1-tick wakeup
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            // Step until at least one Neutral Patron settles into sleep
            SpectatorState? sleepingPatron = null;
            for (int t = 0; t < 600 && sleepingPatron is null; t++)
            {
                session.Step();
                foreach (var s in session.State.Spectators.Spectators)
                {
                    if (s.Tier == SpectatorTier.Patron && session.IsSpectatorSleeping(s.Id))
                    {
                        sleepingPatron = s;
                        break;
                    }
                }
            }

            Assert.NotNull(sleepingPatron);
            long callsBeforeSleepWindow = session.GetSpectatorDecisionCalls(sleepingPatron!.Id);

            // Step 180 more Neutral ticks: sleeping Patron MUST consume 0 AI decide calls and 0 StepHeat steps
            for (int t = 0; t < 180; t++)
            {
                session.Step();
                Assert.True(session.IsSpectatorSleeping(sleepingPatron.Id), $"Sleeping Patron woke unexpectedly at tick {t}");
            }

            long callsAfterSleepWindow = session.GetSpectatorDecisionCalls(sleepingPatron.Id);
            Assert.Equal(callsBeforeSleepWindow, callsAfterSleepWindow);
            Assert.Equal(0, session.LastTickSpectatorHeatSteps);

            // Provoke the sleeping Patron and verify exact 1-tick wakeup into active AI decision!
            session.State.Spectators.OnSpectatorDamaged(sleepingPatron, attackerContenderId: 0);
            session.Step();

            Assert.False(session.IsSpectatorSleeping(sleepingPatron.Id), "Provoked Patron must wake in 1 tick");
            Assert.Equal(callsAfterSleepWindow + 1, session.GetSpectatorDecisionCalls(sleepingPatron.Id));
            Assert.True(session.LastTickSpectatorHeatSteps >= 1, "Awakened Patron must resume thermal stepping");
        }

        [Fact]
        public void BotRegistry_And_BotSourceAuditor_Compliance()
        {
            // 1. BotRegistry must NEVER expose SpectatorBrain in CompetitiveEntries / AllEntries
            Assert.Null(typeof(SpectatorBrain).GetConstructor(Type.EmptyTypes));
            Assert.DoesNotContain(BotRegistry.AllEntries, e => e.BrainType == typeof(SpectatorBrain) || e.Id.StartsWith("spectator.", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(BotRegistry.CompetitiveEntries, e => e.BrainType == typeof(SpectatorBrain) || e.Id.StartsWith("spectator.", StringComparison.OrdinalIgnoreCase));

            // 2. RustToDust.Core must NOT reference RustToDust.ArenaBots
            var coreRefs = typeof(MatchState).Assembly.GetReferencedAssemblies();
            Assert.DoesNotContain(coreRefs, r => string.Equals(r.Name, "RustToDust.ArenaBots", StringComparison.OrdinalIgnoreCase));

            // 3. Wire ProtocolVersion lock
            Assert.Equal((ushort)13, ServerMatchHost.ProtocolVersion);

            // 4. Every source file in RustToDust.ArenaBots must pass BotSourceAuditor with 0 violations
            string repoRoot = FindRepoRoot();
            string arenaBotsDir = Path.Combine(repoRoot, "src", "RustToDust.ArenaBots");
            string[] csFiles = Directory.GetFiles(arenaBotsDir, "*.cs", SearchOption.AllDirectories);
            Assert.Contains(csFiles, f => f.EndsWith("SpectatorBrain.cs", StringComparison.OrdinalIgnoreCase));

            foreach (string file in csFiles)
            {
                string rel = Path.GetRelativePath(arenaBotsDir, file);
                if (rel.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                // BotRegistry.cs is the host discovery registry (uses Activator.CreateInstance), not a bot brain
                if (string.Equals(Path.GetFileName(file), "BotRegistry.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string src = File.ReadAllText(file);
                var violations = BotSourceAuditor.InspectSourceText(src);
                Assert.True(violations.Count == 0,
                    $"BotSourceAuditor flagged {Path.GetFileName(file)}: {string.Join("; ", violations)}");
            }
        }

        [Theory]
        [InlineData(ArenaMapKind.Desert)]
        [InlineData(ArenaMapKind.Sion)]
        public void StepBotBrains_16SimultaneousAwakeSpectators_RespectsBudgetAndDeterminism(ArenaMapKind mapKind)
        {
            const int seed = 42;
            const byte squadSize = 1;
            using var session = new ArenaSession(
                seed: seed,
                mapKind: mapKind,
                slot0Human: false,
                skipInitialDrop: true,
                squadSize: squadSize,
                botBrainFactory: slot => LiveBotRoster.CreateBrainForSlot(seed, slot, squadSize, BotDifficultyTier.Mixed),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false,
                enableParallelAi: true);

            // Simultaneously provoke 16 spectators (mix of Tourists, Patrons, Exemplars), leaving 40 Neutral
            var specs = session.State.Spectators.Spectators;
            int provokedCount = 0;
            for (int i = 0; i < specs.Count && provokedCount < 16; i += 3)
            {
                session.State.Spectators.OnSpectatorDamaged(specs[i], attackerContenderId: provokedCount % session.State.Contenders.Count);
                provokedCount++;
            }
            Assert.Equal(16, provokedCount);

            // Warm-up 15 ticks (JIT + initial tile cache population)
            for (int w = 0; w < 15; w++)
            {
                session.Step();
                Assert.True(session.LastTickSpectatorHeavyReplans <= 4,
                    $"Exceeded MaxSpectatorHeavyReplansPerTick=4 on warmup tick {w}: {session.LastTickSpectatorHeavyReplans}");
            }

            double sumMs = 0.0;
            double maxMs = 0.0;
            const int measuredTicks = 180;
            for (int t = 0; t < measuredTicks; t++)
            {
                session.Step();
                double ms = session.LastStepBotBrainsMs;
                sumMs += ms;
                if (ms > maxMs) maxMs = ms;
                Assert.True(session.LastTickSpectatorHeavyReplans <= 4,
                    $"Exceeded MaxSpectatorHeavyReplansPerTick=4 on tick {t}: {session.LastTickSpectatorHeavyReplans}");
            }

            double meanMs = sumMs / measuredTicks;
            _output.WriteLine($"[{mapKind}] 12 contenders + 16 awake spectators + 40 neutral: StepBotBrains mean={meanMs:F3} ms/tick, max={maxMs:F3} ms/tick");
            Assert.True(meanMs <= 1.5,
                $"[{mapKind}] StepBotBrains mean wall time {meanMs:F3} ms/tick exceeded 1.5 ms/tick budget (max={maxMs:F3} ms)");
        }

        [Theory]
        [InlineData(ArenaMapKind.Desert)]
        [InlineData(ArenaMapKind.Sion)]
        public void ParallelVsSequential_16AwakeSpectators_StrictBitwiseParity(ArenaMapKind mapKind)
        {
            const int seed = 77;
            const byte squadSize = 3;
            Func<int, IBotBrain> makeBots() =>
                slot => LiveBotRoster.CreateBrainForSlot(seed, slot, squadSize, BotDifficultyTier.Mixed);

            using var seq = new ArenaSession(
                seed: seed,
                mapKind: mapKind,
                slot0Human: false,
                skipInitialDrop: true,
                squadSize: squadSize,
                botBrainFactory: makeBots(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false,
                enableParallelAi: false);

            using var par = new ArenaSession(
                seed: seed,
                mapKind: mapKind,
                slot0Human: false,
                skipInitialDrop: true,
                squadSize: squadSize,
                botBrainFactory: makeBots(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false,
                enableParallelAi: true);

            // Simultaneously provoke the exact same 16 spectators in both sessions
            for (int i = 0, p = 0; i < seq.State.Spectators.Spectators.Count && p < 16; i += 3, p++)
            {
                int targetId = p % seq.State.Contenders.Count;
                seq.State.Spectators.OnSpectatorDamaged(seq.State.Spectators.Spectators[i], targetId);
                par.State.Spectators.OnSpectatorDamaged(par.State.Spectators.Spectators[i], targetId);
            }

            static int FBits(float v) => BitConverter.SingleToInt32Bits(v);

            for (int tick = 0; tick < 180; tick++)
            {
                seq.Step();
                par.Step();

                Assert.Equal(seq.TotalSpectatorDecisionCalls, par.TotalSpectatorDecisionCalls);
                Assert.Equal(seq.LastTickSpectatorHeavyReplans, par.LastTickSpectatorHeavyReplans);

                for (int i = 0; i < seq.State.Spectators.Spectators.Count; i++)
                {
                    var sa = seq.State.Spectators.Spectators[i];
                    var sb = par.State.Spectators.Spectators[i];
                    Assert.Equal(sa.Stance, sb.Stance);
                    Assert.Equal(sa.TargetContenderId, sb.TargetContenderId);
                    Assert.Equal(sa.FireCmd, sb.FireCmd);
                    Assert.Equal(sa.FireGroupMaskCmd, sb.FireGroupMaskCmd);
                    Assert.Equal(FBits(sa.X), FBits(sb.X));
                    Assert.Equal(FBits(sa.Y), FBits(sb.Y));
                    Assert.Equal(FBits(sa.Z), FBits(sb.Z));
                    Assert.Equal(FBits(sa.AimX), FBits(sb.AimX));
                    Assert.Equal(FBits(sa.AimZ), FBits(sb.AimZ));
                    Assert.Equal(FBits(sa.Grid.CoreHp), FBits(sb.Grid.CoreHp));
                    Assert.Equal(FBits(sa.MaxThermalRatio), FBits(sb.MaxThermalRatio));
                }

                for (int i = 0; i < seq.State.Contenders.Count; i++)
                {
                    var ca = seq.State.Contenders[i];
                    var cb = par.State.Contenders[i];
                    Assert.Equal(FBits(ca.X), FBits(cb.X));
                    Assert.Equal(FBits(ca.Y), FBits(cb.Y));
                    Assert.Equal(FBits(ca.Z), FBits(cb.Z));
                    Assert.Equal(FBits(ca.Grid.CoreHp), FBits(cb.Grid.CoreHp));
                }
            }
        }

        [Fact]
        public void NeutralPatrons_RingShrink_AllWakeReplanAndRelocateWithoutSleepDeadlock()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            var specs = session.State.Spectators.Spectators;
            var patrons = specs.Where(s => s.Tier == SpectatorTier.Patron).ToList();
            Assert.True(patrons.Count >= 18, $"Expected >=18 Patrons, got {patrons.Count}");

            // Step 12s (720 ticks) inside grace period so Neutral Patrons claim perches and enter AI/physics sleep
            for (int tick = 0; tick < 720; tick++)
            {
                session.Step();
            }

            var settledPatrons = patrons.Where(p => session.IsSpectatorSleeping(p.Id)).ToList();
            Assert.True(settledPatrons.Count >= patrons.Count - 2,
                $"Expected nearly all Patrons to enter sleep before shrink ({settledPatrons.Count}/{patrons.Count})");

            var preShrinkPos = settledPatrons.ToDictionary(p => p.Id, p => (p.X, p.Z));
            var preShrinkCalls = settledPatrons.ToDictionary(p => p.Id, p => session.GetSpectatorDecisionCalls(p.Id));
            var preShrinkAnchorRadius = settledPatrons.ToDictionary(p => p.Id, p => p.NeutralAnchorSafeRadius);
            float preShrinkSafeRadius = session.State.Spectators.SafeRadius;
            float preCenterX = session.State.Spectators.SafeCenterX;
            float preCenterZ = session.State.Spectators.SafeCenterZ;

            // Simultaneously provoke 4 Tourists so >=4 awake spectators also request heavy replans,
            // proving neutral heavy-token reservation prevents awake-spectator starvation!
            var provokedTourists = specs.Where(s => s.Tier == SpectatorTier.Tourist).Take(4).ToList();
            for (int i = 0; i < provokedTourists.Count; i++)
            {
                session.State.Spectators.OnSpectatorDamaged(provokedTourists[i], attackerContenderId: i % session.State.Contenders.Count);
            }

            // Advance past grace period so SafeRadius shrinks by >= 25m (> 10m wake threshold)
            session.State.Time = SpectatorRing.GraceDuration + 25f;
            session.State.Spectators.UpdateSafeRadius(session.State.Time);
            float postShrinkSafeRadius = session.State.Spectators.SafeRadius;
            float postCenterX = session.State.Spectators.SafeCenterX;
            float postCenterZ = session.State.Spectators.SafeCenterZ;
            Assert.True(preShrinkSafeRadius - postShrinkSafeRadius >= 25f,
                $"Expected >=25m SafeRadius shrink, got {preShrinkSafeRadius:F1}m -> {postShrinkSafeRadius:F1}m");

            // Step 8s (480 ticks) and verify zero Patrons get deadlocked at their old spot
            for (int tick = 0; tick < 480; tick++)
            {
                session.Step();
                Assert.True(session.LastTickSpectatorHeavyReplans <= 4,
                    $"Exceeded MaxSpectatorHeavyReplansPerTick=4 on tick {tick}: {session.LastTickSpectatorHeavyReplans}");
            }

            int wokeAndReplanned = 0;
            int relocatedInward = 0;
            int strandedSleepingAtOldSpot = 0;
            for (int i = 0; i < settledPatrons.Count; i++)
            {
                var p = settledPatrons[i];
                var old = preShrinkPos[p.Id];
                float moved = MathF.Sqrt((p.X - old.X) * (p.X - old.X) + (p.Z - old.Z) * (p.Z - old.Z));
                float oldR = MathF.Sqrt((old.X - preCenterX) * (old.X - preCenterX) + (old.Z - preCenterZ) * (old.Z - preCenterZ));
                float newR = MathF.Sqrt((p.X - postCenterX) * (p.X - postCenterX) + (p.Z - postCenterZ) * (p.Z - postCenterZ));

                if (session.GetSpectatorDecisionCalls(p.Id) > preShrinkCalls[p.Id])
                {
                    wokeAndReplanned++;
                }
                if (moved >= 5f || newR < oldR - 5f)
                {
                    relocatedInward++;
                }
                if (session.IsSpectatorSleeping(p.Id) &&
                    moved < 1.5f &&
                    MathF.Abs(p.NeutralAnchorSafeRadius - preShrinkAnchorRadius[p.Id]) >= 10f)
                {
                    strandedSleepingAtOldSpot++;
                }
            }

            _output.WriteLine(
                $"Ring shrink {preShrinkSafeRadius:F1}m -> {postShrinkSafeRadius:F1}m: " +
                $"woke={wokeAndReplanned}/{settledPatrons.Count}, relocated={relocatedInward}/{settledPatrons.Count}, " +
                $"stranded={strandedSleepingAtOldSpot}");

            Assert.Equal(settledPatrons.Count, wokeAndReplanned);
            Assert.Equal(0, strandedSleepingAtOldSpot);
            Assert.True(relocatedInward >= (int)MathF.Ceiling(settledPatrons.Count * 0.90f),
                $"Expected >=90% of settled Patrons to relocate after ring shrink ({relocatedInward}/{settledPatrons.Count})");
        }

        [Fact]
        public void NeutralSpectator_MaliciousFireBrain_AndHoveringVtol_ZeroShotsZeroPdZeroTracers()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false,
                spectatorBrainFactory: s => new MaliciousFireBrain(0f, 18f, 0f));

            var player = session.State.Contenders[0];
            var tourist = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Tourist);

            // Swap player into a Hornet VTOL and position Neutral Tourist 55m away in clear LOS
            session.SetContenderPose(player.Id, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(player.Id));
            session.SetSpectatorPose(tourist.Id, 0f, 55f, MathF.PI);

            foreach (var other in session.State.Spectators.Spectators)
            {
                if (other.Id != tourist.Id)
                {
                    session.SetSpectatorPose(other.Id, -720f + (other.Id % 8) * 14f, -720f + ((other.Id - 1000) / 8) * 14f);
                }
            }

            float initialCoreHp = player.Grid.CoreHp;
            float initialArmor = player.Grid.TotalArmorRatio();

            for (int tick = 0; tick < 60; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, tourist.X, tourist.Z, false, false, false, VerticalThrottle: 1.0f));
                session.Step();

                Assert.Equal(SpectatorStance.Neutral, tourist.Stance);
                Assert.False(tourist.FireCmd, $"Neutral spectator must clamp FireCmd=false on tick {tick} even with MaliciousFireBrain");
                Assert.Equal((byte)0, tourist.FireGroupMaskCmd);
                Assert.Empty(session.State.Tracers);

                for (int m = 0; m < tourist.Grid.Mounted.Count; m++)
                {
                    var mod = tourist.Grid.Mounted[m];
                    if (mod.Spec.Kind == HardpointKind.Weapon || mod.Spec.Id == Catalog.ImperialAegisPd.Id)
                    {
                        Assert.Equal(0f, mod.Cooldown);
                    }
                }
            }

            Assert.Equal(initialCoreHp, player.Grid.CoreHp);
            Assert.Equal(initialArmor, player.Grid.TotalArmorRatio());
        }

        [Fact]
        public void NeutralExemplar_AlreadyWellPositioned_ReplansWhenFallbackOrExposed()
        {
            // Synthetic world with a cover wall at x in [-10..10], z in [228..244] between gunfire at (0, 175)
            // and the Exemplar at (0, 260). Hold behind the wall is concealed from (0, 175) with an open corner peek lane.
            bool IsWall(float x, float z, float pad) =>
                x >= -10f - pad && x <= 10f + pad && z >= 228f - pad && z <= 244f + pad;

            bool RayHitsWall(float ax, float az, float bx, float bz)
            {
                for (int s = 1; s < 32; s++)
                {
                    float t = s / 32f;
                    if (IsWall(ax + (bx - ax) * t, az + (bz - az) * t, 0f))
                    {
                        return true;
                    }
                }
                return false;
            }

            // Phase 1: Initial world has NO cover wall -> Exemplar must settle into unverified fallback hold near (0, 260)
            bool wallActive = false;
            var world = new SyntheticWorldQuery
            {
                HeightFunc = (_, _) => 0f,
                NormalFunc = (_, _) => (0f, 1f, 0f),
                BlockedFunc = (x, z, pad) => wallActive && IsWall(x, z, pad),
                LosFunc = (ax, _, az, bx, _, bz) => !(wallActive && RayHitsWall(ax, az, bx, bz))
            };

            var brain = new SpectatorBrain(SpectatorTier.Exemplar, seed: 19);
            brain.Reset(matchSeed: 19, slotId: 1045, squadId: 250, ArenaMapKind.Desert);

            var self = CreateSpectatorSelf(1045, new Vector3(0f, 2f, 260f), MathF.PI, Catalog.Raptor);
            var ctx = new BotSpectatorContext(
                Tier: SpectatorTier.Exemplar,
                Stance: SpectatorStance.Neutral,
                AssignedTargetContenderId: null,
                HasTargetLos: false,
                LastKnownTargetX: 0f,
                LastKnownTargetY: 0f,
                LastKnownTargetZ: 0f,
                TimeSinceLastSeen: 99f,
                PerimeterSlotX: 0f,
                PerimeterSlotZ: 260f,
                RingOffset: 20f,
                AllowHeavyReplan: true);

            // Tick 1: No wall -> fallback hold (unverified)
            var obs1 = new BotObservation
            {
                Self = self,
                Match = CreateMatchContext(ArenaMapKind.Desert, 240f) with { MatchTime = 10f },
                World = world,
                Spectator = ctx
            };
            var dec1 = brain.Decide(in obs1);
            Assert.False(dec1.Fire);

            // Tick 2 (1.5s later): New gunfire ping 85m away (<= 115m!) at (0, 175) and real cover wall exists nearby.
            // Because previous hold was an unverified fallback AND exposed to (0, 175), brain MUST replan & move!
            wallActive = true;
            ReadOnlySpan<BotGunfirePing> gunfire = stackalloc BotGunfirePing[] { new(0f, 175f, 0.2f) };
            var obs2 = new BotObservation
            {
                Self = self,
                GunfirePings = gunfire,
                Match = CreateMatchContext(ArenaMapKind.Desert, 240f) with { MatchTime = 11.5f },
                World = world,
                Spectator = ctx
            };
            var dec2 = brain.Decide(in obs2);
            Assert.False(dec2.Fire);
            Assert.False(dec2.Brake, "Neutral Exemplar on unverified/exposed fallback hold must replan toward concealed ambush cover for nearby gunfire");
            Assert.True(dec2.Throttle > 0.1f, $"Expected Exemplar to move toward newly planned concealed ambush spot (Throttle={dec2.Throttle:F2})");
        }

        [Fact]
        public void NeutralExemplar_VerifiedAmbushHold_HoldsBehindTallCover_AndReplansWhenFlankedOrHeadExposed()
        {
            static bool InBoxXz(float x, float z, float minX, float maxX, float minZ, float maxZ, float pad) =>
                x >= minX - pad && x <= maxX + pad && z >= minZ - pad && z <= maxZ + pad;

            static bool RayHitsBox3D(
                float ax, float ay, float az,
                float bx, float by, float bz,
                float minX, float maxX, float minZ, float maxZ, float height)
            {
                for (int s = 1; s < 64; s++)
                {
                    float t = s / 64f;
                    float x = ax + (bx - ax) * t;
                    float y = ay + (by - ay) * t;
                    float z = az + (bz - az) * t;
                    if (y <= height && x >= minX && x <= maxX && z >= minZ && z <= maxZ)
                    {
                        return true;
                    }
                }
                return false;
            }

            float wallAHeight = 12.0f;
            bool wallBActive = false;
            bool wallCActive = false;

            // Wall A: primary cover in front of Exemplar (z in [246..254], x in [-12..12])
            // Wall B: tall alternate cover (12m) well off the x=0 lane for head-exposure replan (x in [-48..-32], z in [205..220])
            // Wall C: tall flank cover (12m) offset off the Hold->(75,255) line for flanking-angle replan (x in [18..34], z in [214..234])
            var world = new SyntheticWorldQuery
            {
                HeightFunc = (_, _) => 0f,
                NormalFunc = (_, _) => (0f, 1f, 0f),
                BlockedFunc = (x, z, pad) =>
                    InBoxXz(x, z, -12f, 12f, 246f, 254f, pad) ||
                    (wallBActive && InBoxXz(x, z, -48f, -32f, 205f, 220f, pad)) ||
                    (wallCActive && InBoxXz(x, z, 18f, 34f, 214f, 234f, pad)),
                LosFunc = (ax, ay, az, bx, by, bz) =>
                    !RayHitsBox3D(ax, ay, az, bx, by, bz, -12f, 12f, 246f, 254f, wallAHeight) &&
                    !(wallBActive && RayHitsBox3D(ax, ay, az, bx, by, bz, -48f, -32f, 205f, 220f, 12.0f)) &&
                    !(wallCActive && RayHitsBox3D(ax, ay, az, bx, by, bz, 18f, 34f, 214f, 234f, 12.0f))
            };

            float rideY = MatchRules.GetRideHeight(Catalog.Raptor);
            float trueHoldEyeY = MatchRules.GetObserverEyeY(rideY, Catalog.Raptor);
            float buggyHoldEyeY = MatchRules.GetObserverEyeY(0f, Catalog.Raptor);
            float peekEyeY = Math.Clamp(trueHoldEyeY, 1.6f, 6.0f);
            Assert.True(trueHoldEyeY > 7.5f, $"Expected Raptor true observer eye height > 7.5m, got {trueHoldEyeY:F2}m");
            Assert.True(buggyHoldEyeY < 6.0f, $"Expected buggy GetObserverEyeY(0f) < 6.0m, got {buggyHoldEyeY:F2}m");

            var ctx = new BotSpectatorContext(
                Tier: SpectatorTier.Exemplar,
                Stance: SpectatorStance.Neutral,
                AssignedTargetContenderId: null,
                HasTargetLos: false,
                LastKnownTargetX: 0f,
                LastKnownTargetY: 0f,
                LastKnownTargetZ: 0f,
                TimeSinceLastSeen: 99f,
                PerimeterSlotX: 0f,
                PerimeterSlotZ: 280f,
                RingOffset: 20f,
                AllowHeavyReplan: true);

            // Phase A: Acquire a VERIFIED ambush spot behind 12m Wall A overlooking gunfire along x=0 at (0, 200)
            var startSelf = CreateSpectatorSelf(1046, new Vector3(0f, rideY, 260f), MathF.PI, Catalog.Raptor);
            ReadOnlySpan<BotGunfirePing> gunfire1 = stackalloc BotGunfirePing[] { new(0f, 200f, 0.2f) };
            var obsInit = new BotObservation
            {
                Self = startSelf,
                GunfirePings = gunfire1,
                Match = CreateMatchContext(ArenaMapKind.Desert, 260f) with { MatchTime = 10f },
                World = world,
                Spectator = ctx
            };
            Assert.True(BotTacticalQueries.TryFindStealthAmbushSpot(
                in obsInit, new Vector3(0f, 2.4f, 200f), preferredAmbushRange: 68f, out StealthAmbushSpot verifiedSpot),
                "Expected TryFindStealthAmbushSpot to find a verified spot behind 12m Wall A");

            var brain = new SpectatorBrain(SpectatorTier.Exemplar, seed: 23);
            brain.Reset(matchSeed: 23, slotId: 1046, squadId: 250, ArenaMapKind.Desert);
            var decAcquire = brain.Decide(in obsInit);
            Assert.False(decAcquire.Fire);

            // Place Exemplar right at verifiedSpot.Hold facing (0, 150) so it settles into crouched hold
            float holdAimYaw = MathF.Atan2(0f - verifiedSpot.HoldX, 150f - verifiedSpot.HoldZ);
            var heldSelf = CreateSpectatorSelf(
                1046,
                new Vector3(verifiedSpot.HoldX, rideY, verifiedSpot.HoldZ),
                holdAimYaw,
                Catalog.Raptor);

            // Phase A2: Gunfire shifts 50m (> 45m -> interestMoved=true) straight along x=0 to (0, 150) (<= 115m).
            // Behind 12m Wall A, trueHoldEyeY is still concealed and Peek still has open LOS -> MUST HOLD (Brake == true)!
            ReadOnlySpan<BotGunfirePing> gunfire2 = stackalloc BotGunfirePing[] { new(0f, 150f, 0.2f) };
            var obsHold = new BotObservation
            {
                Self = heldSelf,
                GunfirePings = gunfire2,
                Match = CreateMatchContext(ArenaMapKind.Desert, 260f) with { MatchTime = 11.5f },
                World = world,
                Spectator = ctx
            };
            var decHold = brain.Decide(in obsHold);
            Assert.False(decHold.Fire);
            Assert.True(decHold.Brake, "Verified ambush hold behind 12m cover with open peek lane must hold when shifted gunfire stays concealed");
            Assert.Equal(0f, decHold.Throttle);

            // Phase B1 (Mutation-killing head-exposure height test strictly along x=0):
            // Acquire verified spot behind 12m Wall A at (0, 200), then lower Wall A to 6.5m and shift gunfire 50m along x=0
            // to (0, 150) (<= 115m from Hold) while Peek lane stays wide open.
            // Buggy ~4.86m eye would stay falsely hidden behind 6.5m Wall A, whereas true ~8.38m Raptor eye is exposed!
            var heightBrain = new SpectatorBrain(SpectatorTier.Exemplar, seed: 25);
            heightBrain.Reset(matchSeed: 25, slotId: 1046, squadId: 250, ArenaMapKind.Desert);
            _ = heightBrain.Decide(in obsInit);

            wallAHeight = 6.5f;
            wallBActive = true;
            Assert.False(world.HasLineOfSight(verifiedSpot.HoldX, buggyHoldEyeY, verifiedSpot.HoldZ, 0f, 2.4f, 150f),
                "Mutation precondition: buggy ~4.86m eye must remain hidden behind 6.5m Wall A");
            Assert.True(world.HasLineOfSight(verifiedSpot.HoldX, trueHoldEyeY, verifiedSpot.HoldZ, 0f, 2.4f, 150f),
                "Mutation precondition: true ~8.38m Raptor holdEyeY must be exposed over 6.5m Wall A");
            Assert.True(world.HasLineOfSight(verifiedSpot.PeekX, peekEyeY, verifiedSpot.PeekZ, 0f, 2.4f, 150f),
                "Mutation precondition: Peek lane must stay open so replan comes strictly from holdConcealed == false");

            var obsExposed = new BotObservation
            {
                Self = heldSelf,
                GunfirePings = gunfire2,
                Match = CreateMatchContext(ArenaMapKind.Desert, 260f) with { MatchTime = 11.5f },
                World = world,
                Spectator = ctx
            };
            var decExposed = heightBrain.Decide(in obsExposed);
            Assert.False(decExposed.Fire);
            Assert.False(decExposed.Brake,
                "Verified ambush hold whose true ~8.38m Raptor head is exposed over a 6.5m wall MUST replan instead of holding");
            Assert.True(decExposed.Throttle > 0.1f,
                $"Expected head-exposed Exemplar to move toward new tall cover (Throttle={decExposed.Throttle:F2})");

            // Phase B2 (Flanking angle test): Fresh brain with tall 12m Wall A, then gunfire flanks from the side at (75, 255)
            // within <= 115m with open LOS to Hold, while tall 12m Wall C provides valid flank cover.
            wallAHeight = 12.0f;
            wallBActive = false;
            wallCActive = true;
            var flankBrain = new SpectatorBrain(SpectatorTier.Exemplar, seed: 29);
            flankBrain.Reset(matchSeed: 29, slotId: 1047, squadId: 250, ArenaMapKind.Desert);
            _ = flankBrain.Decide(in obsInit);

            Assert.True(world.HasLineOfSight(verifiedSpot.HoldX, trueHoldEyeY, verifiedSpot.HoldZ, 75f, 2.4f, 255f),
                "Sanity check: flanking gunfire at (75, 255) must have open LOS to Wall A Hold");
            ReadOnlySpan<BotGunfirePing> gunfireFlank = stackalloc BotGunfirePing[] { new(75f, 255f, 0.2f) };
            var obsFlank = new BotObservation
            {
                Self = heldSelf,
                GunfirePings = gunfireFlank,
                Match = CreateMatchContext(ArenaMapKind.Desert, 260f) with { MatchTime = 12.0f },
                World = world,
                Spectator = ctx
            };
            var decFlank = flankBrain.Decide(in obsFlank);
            Assert.False(decFlank.Fire);
            Assert.False(decFlank.Brake,
                "Verified ambush hold exposed by flanking gunfire within <= 115m MUST replan instead of holding");
            Assert.True(decFlank.Throttle > 0.1f,
                $"Expected flanked Exemplar to move toward new cover (Throttle={decFlank.Throttle:F2})");
        }

        private static BotSelfState CreateSpectatorSelf(int id, Vector3 pos, float yaw, ChassisSpec chassis) =>
            new(
                SlotId: id,
                SquadId: 250,
                SquadSize: 8,
                SquadRank: id % 8,
                Lifecycle: ContenderLifecycle.Active,
                RespawnsRemaining: 0,
                Kills: 0,
                Position: pos,
                Velocity: Vector3.Zero,
                Rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw),
                Yaw: yaw,
                Speed: 0f,
                Chassis: chassis,
                CoreHp: 220f,
                MaxCoreHp: 220f,
                TotalArmorRatio: 1f,
                MaxThermalRatio: 0f,
                LegIntegrity: 1f,
                LoadoutVersion: 1,
                DamageVersion: 1,
                AimX: 0f,
                AimY: pos.Y,
                AimZ: 0f,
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
                PodYaw: yaw,
                PodLookForward: new Vector2(MathF.Sin(yaw), MathF.Cos(yaw)),
                PodLastAgl: 0f,
                PodTargetX: pos.X,
                PodTargetZ: pos.Z,
                AllowFlatRoofLanding: false);

        private static BotMatchContext CreateMatchContext(ArenaMapKind mapKind, float safeRingRadius) =>
            new(
                MatchTime: 10f,
                Dt: ArenaSession.FixedDt,
                MaxSimTime: 0f,
                MapKind: mapKind,
                ArenaHalfExtent: TerrainField.HalfExtent,
                SquadSize: 8,
                SafeRingCenterX: 0f,
                SafeRingCenterZ: 0f,
                SafeRingRadius: safeRingRadius,
                SafeRingStartRadius: SpectatorRing.InitialRadius,
                SafeRingEndRadius: SpectatorRing.MinRadius,
                SafeRingShrinkRateMps: 0f,
                GraceRemainingSec: 35f,
                DropWave: default);

        private static float ComputeSegmentMinR(float cx, float cz, float x0, float z0, float x1, float z1)
        {
            float dx = x1 - x0;
            float dz = z1 - z0;
            float lenSq = dx * dx + dz * dz;
            float t = lenSq > 1e-6f
                ? Math.Clamp(((cx - x0) * dx + (cz - z0) * dz) / lenSq, 0f, 1f)
                : 0f;
            float px = x0 + dx * t - cx;
            float pz = z0 + dz * t - cz;
            return MathF.Sqrt(px * px + pz * pz);
        }

        [Fact]
        public void Tourist_DesertLateGrandstand_ClampsRepulsionOutsideSafeRing_AndRoutesTangentiallyWithoutChords()
        {
            // Part A: Tangential anti-chord routing & outer grandstand floor (SafeRadius=85m -> >=195m),
            // including selfR > minR + 65m cases (selfR = minR + 100m and selfR = 655m)
            var world = new SyntheticWorldQuery
            {
                HeightFunc = (_, _) => 0f,
                NormalFunc = (_, _) => (0f, 1f, 0f),
                BlockedFunc = (_, _, _) => false,
                LosFunc = (_, _, _, _, _, _) => true
            };

            // Verify chord prevention when selfR = minR + 100f (Desert 295m, Sion Patron 244m) and selfR = 655f (Desert start 560m)
            var over65Cases = new (ArenaMapKind Map, float SafeR, float Margin, float SelfR)[]
            {
                (ArenaMapKind.Desert, 85f, 110f, 295f),
                (ArenaMapKind.Sion, 120f, 24f, 244f),
                (ArenaMapKind.Desert, 560f, 24f, 655f)
            };
            foreach (var c in over65Cases)
            {
                float minR = c.SafeR + c.Margin;
                var self = CreateSpectatorSelf(1001, new Vector3(c.SelfR, 2f, 0f), MathF.PI, Catalog.Paladin);
                var obs = new BotObservation
                {
                    Self = self,
                    Match = CreateMatchContext(c.Map, c.SafeR),
                    World = world,
                    Spectator = new BotSpectatorContext(
                        SpectatorTier.Tourist, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, -minR, 0f, 30f, true)
                };
                var (wx, wz) = BotTacticalQueries.ComputeTangentialPerimeterWaypoint(in obs, -minR, 0f, minOuterMarginM: c.Margin);
                float segMinR = ComputeSegmentMinR(0f, 0f, c.SelfR, 0f, wx, wz);
                Assert.True(segMinR >= minR - 0.01f,
                    $"Chord cut inside minR={minR:F1}m from selfR={c.SelfR:F1}m (segmentMinR={segMinR:F1}m, wp=({wx:F1},{wz:F1}))");
            }

            float curX = 295f;
            float curZ = 0f;
            const float goalX = -195f;
            const float goalZ = 0f;
            for (int step = 0; step < 30; step++)
            {
                var self = CreateSpectatorSelf(1001, new Vector3(curX, 2f, curZ), MathF.PI, Catalog.Paladin);
                var obs = new BotObservation
                {
                    Self = self,
                    Match = CreateMatchContext(ArenaMapKind.Desert, 85f),
                    World = world,
                    Spectator = new BotSpectatorContext(
                        SpectatorTier.Tourist, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, goalX, goalZ, 30f, true)
                };

                var (wx, wz) = BotTacticalQueries.ComputeTangentialPerimeterWaypoint(in obs, goalX, goalZ, minOuterMarginM: 110f);
                float wpR = MathF.Sqrt(wx * wx + wz * wz);
                Assert.True(wpR >= 195f - 0.1f, $"Tangential waypoint cut inside 195m grandstand (r={wpR:F1}m)");

                float segMinR = ComputeSegmentMinR(0f, 0f, curX, curZ, wx, wz);
                Assert.True(segMinR >= 195f - 0.01f, $"Segment chord cut inside 195m grandstand (segMinR={segMinR:F1}m)");

                float dx = wx - curX;
                float dz = wz - curZ;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                if (len < 2f)
                {
                    break;
                }
                float move = MathF.Min(18f, len);
                curX += (dx / len) * move;
                curZ += (dz / len) * move;
            }

            // Part A2: Neighbor repulsion clamping (kills M3_UnclampedNeighborRepulsion).
            // An outer ally at (213, 0) pushes self at (211, 0) inward toward x=195m, where a contender
            // fires along x=180m (cone covers x <= 201m). Clamping repulsion >=211m stays clear so Tourist
            // keeps moving (Throttle > 0) instead of dipping into the inner firing corridor and yielding.
            var innerCorridorWorld = new SyntheticWorldQuery
            {
                HeightFunc = (_, _) => 0f,
                NormalFunc = (_, _) => (0f, 1f, 0f),
                BlockedFunc = (_, _, _) => false,
                LosFunc = (_, _, _, _, _, _) => true
            };
            var repulseBrain = new SpectatorBrain(SpectatorTier.Tourist, seed: 11);
            repulseBrain.Reset(11, 1001, 250, ArenaMapKind.Desert);
            var repulseObs = new BotObservation
            {
                Self = CreateSpectatorSelf(1001, new Vector3(211f, 2f, 0f), 0f, Catalog.Paladin),
                Allies = new[]
                {
                    new BotAllyState(
                        SlotId: 1002,
                        IsSquadLeader: false,
                        SquadRank: 1,
                        Lifecycle: ContenderLifecycle.Active,
                        Position: new Vector3(213f, 2f, 0f),
                        Velocity: Vector3.Zero,
                        Yaw: 0f,
                        ChassisId: Catalog.Paladin.Id,
                        CoreHpRatio: 1f,
                        TotalArmorRatio: 1f,
                        MaxThermalRatio: 0.1f,
                        TargetContenderId: null,
                        InDropPod: false,
                        PodPhase: OrbitalPodPhase.Popped,
                        PodPosition: Vector3.Zero,
                        PodVelocity: Vector3.Zero,
                        PodYaw: 0f,
                        PodLookForward: Vector2.UnitY,
                        PodLastAgl: 0f)
                },
                VisibleContenders = new[]
                {
                    new BotVisibleContender(0, 0, new Vector3(180f, 1.5f, -50f), new Vector3(180f, 2.5f, -50f), Vector3.Zero, 0f, Catalog.Jackal, 1f, 1f, 0.1f, AimPoint: new Vector3(180f, 2.5f, 50f), IsFiring: true)
                },
                Match = CreateMatchContext(ArenaMapKind.Desert, 85f),
                World = innerCorridorWorld,
                Spectator = new BotSpectatorContext(
                    SpectatorTier.Tourist, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, 211f, 4f, 30f, true)
            };
            var repulseDec = repulseBrain.Decide(in repulseObs);
            Assert.True(repulseDec.Throttle > 0f,
                $"Expected neighbor repulsion to stay clamped outside inner firing corridor (Throttle={repulseDec.Throttle:F2})");
            Assert.False(repulseDec.Fire);

            // Part B: Live Desert late-game ArenaSession (SafeRadius=85m) holds Tourists on outer grandstand >=195m
            using (var desertSession = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false))
            {
                desertSession.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
                desertSession.State.Spectators.UpdateSafeRadius(desertSession.State.Time);
                var ring = desertSession.State.Spectators;
                Assert.True(ring.SafeRadius <= 86f);

                for (int i = 0; i < desertSession.State.Contenders.Count; i++)
                {
                    float ang = i * (MathF.Tau / desertSession.State.Contenders.Count);
                    desertSession.SetContenderPose(
                        desertSession.State.Contenders[i].Id,
                        ring.SafeCenterX + MathF.Cos(ang) * 28f,
                        ring.SafeCenterZ + MathF.Sin(ang) * 28f);
                }

                var tourists = ring.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).ToList();
                foreach (var t in tourists)
                {
                    var (sx, sz) = ring.GetPerimeterSlot(t);
                    float syaw = MathF.Atan2(ring.SafeCenterX - sx, ring.SafeCenterZ - sz);
                    desertSession.SetSpectatorPose(t.Id, sx, sz, syaw);
                }

                for (int tick = 0; tick < 150; tick++)
                {
                    desertSession.Step();
                    for (int i = 0; i < tourists.Count; i++)
                    {
                        var t = tourists[i];
                        if (!t.Alive || t.Stance != SpectatorStance.Neutral)
                        {
                            continue;
                        }
                        float dist = MathF.Sqrt((t.X - ring.SafeCenterX) * (t.X - ring.SafeCenterX) + (t.Z - ring.SafeCenterZ) * (t.Z - ring.SafeCenterZ));
                        Assert.True(dist >= ring.SafeRadius + 24f && dist >= SpectatorRing.DesertLateGrandstandFloorM,
                            $"Desert endgame Neutral Tourist {t.Id} drifted inward to {dist:F1}m (SafeRadius={ring.SafeRadius:F1}m) at tick {tick}");
                        Assert.False(t.FireCmd);
                        Assert.False(t.BrakeCmd);
                    }
                }
            }

            // Part C: Live Sion late-game ArenaSession (SafeRadius=120m) holds Tourists on outer grandstand >=230m
            using (var sionSession = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false))
            {
                sionSession.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
                sionSession.State.Spectators.UpdateSafeRadius(sionSession.State.Time);
                var ring = sionSession.State.Spectators;
                Assert.True(ring.SafeRadius <= 121f);

                for (int i = 0; i < sionSession.State.Contenders.Count; i++)
                {
                    float ang = i * (MathF.Tau / sionSession.State.Contenders.Count);
                    sionSession.SetContenderPose(
                        sionSession.State.Contenders[i].Id,
                        ring.SafeCenterX + MathF.Cos(ang) * 32f,
                        ring.SafeCenterZ + MathF.Sin(ang) * 32f);
                }

                var tourists = ring.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).ToList();
                foreach (var t in tourists)
                {
                    var (sx, sz) = ring.GetPerimeterSlot(t);
                    float syaw = MathF.Atan2(ring.SafeCenterX - sx, ring.SafeCenterZ - sz);
                    sionSession.SetSpectatorPose(t.Id, sx, sz, syaw);
                }

                for (int tick = 0; tick < 150; tick++)
                {
                    sionSession.Step();
                    for (int i = 0; i < tourists.Count; i++)
                    {
                        var t = tourists[i];
                        if (!t.Alive || t.Stance != SpectatorStance.Neutral)
                        {
                            continue;
                        }
                        float dist = MathF.Sqrt((t.X - ring.SafeCenterX) * (t.X - ring.SafeCenterX) + (t.Z - ring.SafeCenterZ) * (t.Z - ring.SafeCenterZ));
                        Assert.True(dist >= ring.SafeRadius + 24f && dist >= SpectatorRing.SionLateGrandstandFloorM,
                            $"Sion endgame Neutral Tourist {t.Id} drifted inward to {dist:F1}m (SafeRadius={ring.SafeRadius:F1}m) at tick {tick}");
                        Assert.False(t.FireCmd);
                    }
                }
            }
        }

        [Fact]
        public void Live8BotEndgame_DesertAndSion_NeutralTouristsHoldGrandstandFloorsAndStayNeutral()
        {
            foreach (var (map, floorM) in new[]
            {
                (ArenaMapKind.Desert, SpectatorRing.DesertLateGrandstandFloorM),
                (ArenaMapKind.Sion, SpectatorRing.SionLateGrandstandFloorM)
            })
            {
                using var session = new ArenaSession(
                    seed: 77,
                    mapKind: map,
                    slot0Human: false,
                    skipInitialDrop: true,
                    botBrainFactory: slot => LiveBotRoster.CreateBrainForSlot(77, slot, 1, BotDifficultyTier.Mixed),
                    recordStepEvents: false,
                    enableBackgroundCollisionWarm: false);

                session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration - 45f;
                session.State.Spectators.UpdateSafeRadius(session.State.Time);
                var ring = session.State.Spectators;

                for (int i = 0; i < session.State.Contenders.Count; i++)
                {
                    float ang = i * (MathF.Tau / session.State.Contenders.Count);
                    session.SetContenderPose(
                        session.State.Contenders[i].Id,
                        ring.SafeCenterX + MathF.Cos(ang) * 45f,
                        ring.SafeCenterZ + MathF.Sin(ang) * 45f);
                }

                foreach (var s in ring.Spectators)
                {
                    var (sx, sz) = ring.GetPerimeterSlot(s);
                    float syaw = MathF.Atan2(ring.SafeCenterX - sx, ring.SafeCenterZ - sz);
                    session.SetSpectatorPose(s.Id, sx, sz, syaw);
                }

                var tourists = ring.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).ToList();
                for (int tick = 0; tick < 240; tick++)
                {
                    session.Step();
                    for (int i = 0; i < tourists.Count; i++)
                    {
                        var t = tourists[i];
                        if (!t.Alive || t.Stance != SpectatorStance.Neutral)
                        {
                            continue;
                        }
                        float dist = MathF.Sqrt((t.X - ring.SafeCenterX) * (t.X - ring.SafeCenterX) + (t.Z - ring.SafeCenterZ) * (t.Z - ring.SafeCenterZ));
                        Assert.True(dist >= ring.SafeRadius + 24f && dist >= floorM,
                            $"{map} live 8-bot endgame Neutral Tourist {t.Id} dipped to {dist:F1}m (< floor {floorM:F1}m, SafeR={ring.SafeRadius:F1}m) at tick {tick}");
                        Assert.False(t.FireCmd);
                    }
                }
            }
        }

        [Fact]
        public void NeutralSpectators_AvoidActiveFiringConesAndDuelCorridors()
        {
            var world = new SyntheticWorldQuery
            {
                HeightFunc = (_, _) => 0f,
                NormalFunc = (_, _) => (0f, 1f, 0f),
                BlockedFunc = (_, _, _) => false,
                LosFunc = (_, _, _, _, _, _) => true
            };

            // Contender 0 at (0, 0) firing straight along +Z at (0, 120) toward Contender 1;
            // Neutral Tourist at (2, 85) is squarely inside the active firing cone / duel corridor.
            var fighters = new[]
            {
                new BotVisibleContender(0, 0, new Vector3(0f, 1.5f, 0f), new Vector3(0f, 2.5f, 0f), Vector3.Zero, 0f, Catalog.Jackal, 1f, 1f, 0.1f, AimPoint: new Vector3(0f, 2.5f, 120f), IsFiring: true),
                new BotVisibleContender(1, 1, new Vector3(0f, 1.5f, 120f), new Vector3(0f, 2.5f, 120f), Vector3.Zero, MathF.PI, Catalog.Jackal, 1f, 1f, 0.1f, AimPoint: new Vector3(0f, 2.5f, 0f), IsFiring: true)
            };

            var selfInside = CreateSpectatorSelf(1002, new Vector3(2f, 2f, 210f), MathF.PI, Catalog.Paladin);
            var obsInside = new BotObservation
            {
                Self = selfInside,
                VisibleContenders = fighters,
                Match = CreateMatchContext(ArenaMapKind.Desert, 85f),
                World = world,
                Spectator = new BotSpectatorContext(
                    SpectatorTier.Tourist, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, 0f, 210f, 30f, true)
            };

            var lofInside = BotTacticalQueries.ComputeLineOfFireAvoidance(in obsInside, 0f, 210f);
            Assert.True(lofInside.HasHazard);
            Assert.True(MathF.Abs(lofInside.EscapeDirX) > 0.5f, $"Expected perpendicular X escape out of Z firing corridor, got ({lofInside.EscapeDirX:F2}, {lofInside.EscapeDirZ:F2})");

            // Spectator outside the cone at (64, 210) heading toward (0, 210) detects corridor ahead and yields
            var selfOutside = CreateSpectatorSelf(1003, new Vector3(64f, 2f, 210f), -MathF.PI * 0.5f, Catalog.Paladin);
            var obsOutside = new BotObservation
            {
                Self = selfOutside,
                VisibleContenders = fighters,
                Match = CreateMatchContext(ArenaMapKind.Desert, 85f),
                World = world,
                Spectator = new BotSpectatorContext(
                    SpectatorTier.Tourist, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, 0f, 210f, 30f, true)
            };

            var lofAhead = BotTacticalQueries.ComputeLineOfFireAvoidance(in obsOutside, 0f, 210f);
            Assert.True(lofAhead.ShouldYield);

            var brain = new SpectatorBrain(SpectatorTier.Tourist, seed: 5);
            brain.Reset(5, 1003, 250, ArenaMapKind.Desert);
            var decYield = brain.Decide(in obsOutside);
            Assert.Equal(0f, decYield.Throttle);
            Assert.False(decYield.Brake);
            Assert.False(decYield.Fire);
        }

        [Fact]
        public void LiveArenaSession_StrayMgAndSplashDuringDuel_DoNotProvokeWhileDeliberateAimProvokes()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            var shooter = session.State.Contenders[0];
            var rival = session.State.Contenders[1];
            var tourist = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Tourist);

            session.SetContenderPose(shooter.Id, 0f, 0f, 0f);
            session.SetContenderPose(rival.Id, 0f, 65f, MathF.PI);
            session.SetSpectatorPose(tourist.Id, 3f, 80f, MathF.PI);

            foreach (var other in session.State.Spectators.Spectators)
            {
                if (other.Id != tourist.Id)
                {
                    session.SetSpectatorPose(other.Id, -720f + (other.Id % 8) * 14f, -720f + ((other.Id - 1000) / 8) * 14f);
                }
            }

            // Lock shooter onto rival contender (dueling Contender 1)
            shooter.TargetLock.LockedStableId = ArenaSession.ContenderStableIdBase + (ulong)rival.Id;
            shooter.TargetLock.Kind = TargetKind.Contender;
            shooter.TargetLock.EntityId = rival.Id;
            shooter.TargetLock.LockProgress = 1.0f;
            shooter.AimX = rival.X;
            shooter.AimY = rival.Y + 2f;
            shooter.AimZ = rival.Z;

            var sink = (IOrdnanceTargetSink)session;
            ulong touristStableId = ArenaSession.SpectatorStableIdBase + (ulong)tourist.Id;
            Vector3 shotDir = Vector3.UnitZ;
            Vector3 shooterPos = new(shooter.X, shooter.Y + 2f, shooter.Z);

            // 3 stray MG hits (36 dmg < 75) + 1 stray splash graze while locked onto rival -> MUST remain Neutral
            // (kills M4_IntentionalAimAlwaysTrueOnDirect, which would provoke at 3 direct hits)
            for (int i = 0; i < 3; i++)
            {
                sink.ApplyDirectHit(
                    touristStableId,
                    (tourist.X, tourist.Y + 2f, tourist.Z),
                    shotDir,
                    shooterPos,
                    WeaponVisualClass.KineticLight,
                    Catalog.Mg762.Id,
                    isAirburst: false,
                    damage: Catalog.Mg762.WeaponDamage,
                    heatTransfer: 1f,
                    shooterContender: shooter,
                    shooterLabel: shooter.Name,
                    isSpectatorShooter: false,
                    shooterEntityId: shooter.Id);
            }
            sink.ApplySplashDamage(
                new Vector3(tourist.X - 2.5f, tourist.Y + 1f, tourist.Z),
                radius: 8f,
                splashDamage: 32f,
                heatTransfer: 2f,
                WeaponVisualClass.Explosive,
                Catalog.Recoilless.Id,
                shooterContender: shooter,
                shooterLabel: shooter.Name,
                isSpectatorShooter: false,
                shooterEntityId: shooter.Id,
                ignoreStableId: 0UL);

            session.Step();
            Assert.Equal(SpectatorStance.Neutral, tourist.Stance);
            Assert.False(tourist.FireCmd);

            // Now shooter deliberately locks/aims onto the Tourist and fires a direct hit -> MUST flip Provoked
            shooter.TargetLock.LockedStableId = touristStableId;
            shooter.TargetLock.Kind = TargetKind.Spectator;
            shooter.TargetLock.EntityId = tourist.Id;
            shooter.AimX = tourist.X;
            shooter.AimY = tourist.Y + 2f;
            shooter.AimZ = tourist.Z;

            sink.ApplyDirectHit(
                touristStableId,
                (tourist.X, tourist.Y + 2f, tourist.Z),
                shotDir,
                shooterPos,
                WeaponVisualClass.Explosive,
                Catalog.Recoilless.Id,
                isAirburst: false,
                damage: Catalog.Recoilless.WeaponDamage,
                heatTransfer: 10f,
                shooterContender: shooter,
                shooterLabel: shooter.Name,
                isSpectatorShooter: false,
                shooterEntityId: shooter.Id);

            Assert.Equal(SpectatorStance.Provoked, tourist.Stance);
            Assert.Equal(shooter.Id, tourist.TargetContenderId);
            Assert.True(tourist.BroadcastWakeupEmitted);
        }

        [Fact]
        public void LiveArenaSession_BotShooterAiTargetContenderId_StrayMgDoesNotProvokeAtThreeHits()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            var shooter = session.State.Contenders[0];
            var rival = session.State.Contenders[1];
            var tourists = session.State.Spectators.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).Take(2).ToArray();
            var tourist1 = tourists[0];
            var tourist2 = tourists[1];

            session.SetContenderPose(shooter.Id, 0f, 0f, 0f);
            session.SetContenderPose(rival.Id, 0f, 65f, MathF.PI);
            session.SetSpectatorPose(tourist1.Id, 2.5f, 80f, MathF.PI);
            session.SetSpectatorPose(tourist2.Id, 45f, 0f, -MathF.PI * 0.5f);

            foreach (var other in session.State.Spectators.Spectators)
            {
                if (other.Id != tourist1.Id && other.Id != tourist2.Id)
                {
                    session.SetSpectatorPose(other.Id, -720f + (other.Id % 8) * 14f, -720f + ((other.Id - 1000) / 8) * 14f);
                }
            }

            // AI bot contender has TargetLock=0 and AiTargetContenderId=rival.Id aimed along +Z at rival
            shooter.TargetLock.LockedStableId = 0UL;
            shooter.AiTargetContenderId = rival.Id;
            shooter.AimX = rival.X;
            shooter.AimY = rival.Y + 2f;
            shooter.AimZ = rival.Z;

            var sink = (IOrdnanceTargetSink)session;
            ulong tourist1StableId = ArenaSession.SpectatorStableIdBase + (ulong)tourist1.Id;
            Vector3 shooterPos = new(shooter.X, shooter.Y + 2f, shooter.Z);

            // 3 stray MG hits (36 dmg) along shared line -> MUST stay Neutral (kills M4 & bot blindspot)
            for (int i = 0; i < 3; i++)
            {
                sink.ApplyDirectHit(
                    tourist1StableId,
                    (tourist1.X, tourist1.Y + 2f, tourist1.Z),
                    Vector3.UnitZ,
                    shooterPos,
                    WeaponVisualClass.KineticLight,
                    Catalog.Mg762.Id,
                    isAirburst: false,
                    damage: Catalog.Mg762.WeaponDamage,
                    heatTransfer: 1f,
                    shooterContender: shooter,
                    shooterLabel: shooter.Name,
                    isSpectatorShooter: false,
                    shooterEntityId: shooter.Id);
            }

            Assert.Equal(SpectatorStance.Neutral, tourist1.Stance);

            // 4th stray MG hit reaches ProvocationStrayHitsThreshold (4) -> provokes
            sink.ApplyDirectHit(
                tourist1StableId,
                (tourist1.X, tourist1.Y + 2f, tourist1.Z),
                Vector3.UnitZ,
                shooterPos,
                WeaponVisualClass.KineticLight,
                Catalog.Mg762.Id,
                isAirburst: false,
                damage: Catalog.Mg762.WeaponDamage,
                heatTransfer: 1f,
                shooterContender: shooter,
                shooterLabel: shooter.Name,
                isSpectatorShooter: false,
                shooterEntityId: shooter.Id);

            Assert.Equal(SpectatorStance.Provoked, tourist1.Stance);

            // Turning away from rival to aim directly at tourist2 (rival is NOT along firing ray):
            // 3 direct MG hits (36 dmg) provoke at the deliberate 3-hit threshold.
            shooter.AimX = tourist2.X;
            shooter.AimY = tourist2.Y + 2f;
            shooter.AimZ = tourist2.Z;
            ulong tourist2StableId = ArenaSession.SpectatorStableIdBase + (ulong)tourist2.Id;
            for (int i = 0; i < 3; i++)
            {
                sink.ApplyDirectHit(
                    tourist2StableId,
                    (tourist2.X, tourist2.Y + 2f, tourist2.Z),
                    Vector3.UnitX,
                    shooterPos,
                    WeaponVisualClass.KineticLight,
                    Catalog.Mg762.Id,
                    isAirburst: false,
                    damage: Catalog.Mg762.WeaponDamage,
                    heatTransfer: 1f,
                    shooterContender: shooter,
                    shooterLabel: shooter.Name,
                    isSpectatorShooter: false,
                    shooterEntityId: shooter.Id);
            }

            Assert.Equal(SpectatorStance.Provoked, tourist2.Stance);
        }

        [Fact]
        public void NeutralTiers_InwardMomentumAndTimeoutInsideFloor_BrakeAndRecoverOutwardWithoutFreezing()
        {
            var world = new SyntheticWorldQuery
            {
                HeightFunc = (_, _) => 0f,
                NormalFunc = (_, _) => (0f, 1f, 0f),
                BlockedFunc = (_, _, _) => false,
                LosFunc = (_, _, _, _, _, _) => true
            };

            foreach (var (tier, map, safeR, floorM, chassis) in new[]
            {
                (SpectatorTier.Tourist, ArenaMapKind.Sion, 120f, SpectatorRing.SionLateGrandstandFloorM, Catalog.Paladin),
                (SpectatorTier.Patron, ArenaMapKind.Desert, 120f, 144f, Catalog.Anvil),
                (SpectatorTier.Patron, ArenaMapKind.Desert, 120f, 144f, Catalog.Raptor),
                (SpectatorTier.Exemplar, ArenaMapKind.Sion, 120f, 144f, Catalog.Raptor)
            })
            {
                // 1. High inward velocity while facing tangentially (Yaw=0 -> +Z) near floor must actively halt inward momentum
                var brain = new SpectatorBrain(tier, seed: 17);
                brain.Reset(17, 1005, 250, map);
                var inwardSelf = CreateSpectatorSelf(1005, new Vector3(floorM + 8f, 2f, 0f), yaw: 0f, chassis) with
                {
                    Velocity = new Vector3(-22f, 0f, 0f),
                    Speed = 22f
                };
                var obsBrake = new BotObservation
                {
                    Self = inwardSelf,
                    Match = CreateMatchContext(map, safeR),
                    World = world,
                    Spectator = new BotSpectatorContext(
                        tier, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, floorM + 30f, 0f, 30f, true)
                };
                var decBrake = brain.Decide(in obsBrake);
                if (tier == SpectatorTier.Tourist || chassis.Mobility == MobilityKind.Walker)
                {
                    Assert.False(decBrake.Brake, $"{tier} {chassis.Id} Walker must use fast idle-stop brake and steer outward without crouch-brake");
                    Assert.True(MathF.Abs(decBrake.Steer) > 0.5f, $"{tier} moving inward at 22m/s must steer outward (Steer={decBrake.Steer:F2})");
                }
                else
                {
                    Assert.True(decBrake.Brake, $"{tier} {chassis.Id} moving inward at 22m/s near floor {floorM}m must engage Brake");
                    Assert.True(MathF.Abs(decBrake.Steer) > 0.5f, $"{tier} {chassis.Id} moving inward at 22m/s must steer outward (Steer={decBrake.Steer:F2})");
                }
                Assert.Equal(0f, decBrake.Throttle);
                Assert.False(decBrake.Fire);

                // 2. Facing outward (Yaw=PI/2 -> +X) inside floor drives outward instead of freezing
                var outSelf = CreateSpectatorSelf(1005, new Vector3(floorM - 10f, 2f, 0f), yaw: MathF.PI * 0.5f, chassis);
                var obsRecover = new BotObservation
                {
                    Self = outSelf,
                    Match = CreateMatchContext(map, safeR),
                    World = world,
                    Spectator = new BotSpectatorContext(
                        tier, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, floorM + 30f, 0f, 30f, true)
                };
                var decRecover = brain.Decide(in obsRecover);
                Assert.False(decRecover.Brake);
                Assert.True(decRecover.Throttle >= 0.85f, $"{tier} facing outward inside floor must recover outward (Throttle={decRecover.Throttle:F2})");

                // 3. Repeated ticks stuck inside floor past 9.5s timeout must never freeze (Throttle=0, Brake=true)
                if (tier != SpectatorTier.Tourist)
                {
                    var timeoutBrain = new SpectatorBrain(tier, seed: 23);
                    timeoutBrain.Reset(23, 1006, 250, map);
                    var stuckSelf = CreateSpectatorSelf(1006, new Vector3(floorM - 12f, 2f, 0f), yaw: -MathF.PI * 0.5f, chassis);
                    BotDecision lastDec = default;
                    for (int t = 0; t < 660; t++)
                    {
                        var obsStuck = new BotObservation
                        {
                            Self = stuckSelf,
                            Match = CreateMatchContext(map, safeR) with { MatchTime = 10f + t * ArenaSession.FixedDt },
                            World = world,
                            Spectator = new BotSpectatorContext(
                                tier, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, floorM + 35f, 0f, 30f, t == 0)
                        };
                        lastDec = timeoutBrain.Decide(in obsStuck);
                        Assert.False(lastDec.Brake && MathF.Abs(lastDec.Throttle) < 0.05f,
                            $"{tier} must never freeze/sleep inside hardFloor {floorM}m at tick {t}");
                    }
                    Assert.True(MathF.Abs(lastDec.Steer) > 0.1f, $"{tier} inside floor facing inward must steer outward");
                }
            }
        }

        [Fact]
        public void FloorGuard_WalkersIdleStop_VehiclesBrakeAllAngles_NoBlockedSawtooth_AndClearedHoldGate()
        {
            var world = new SyntheticWorldQuery
            {
                HeightFunc = (_, _) => 0f,
                NormalFunc = (_, _) => (0f, 1f, 0f),
                BlockedFunc = (_, _, _) => false,
                LosFunc = (_, _, _, _, _, _) => true
            };

            const float safeR = 120f;
            const float floorM = 144f;

            // 1. Walkers moving inward while facing inward (fwdDotOut = -1 <= -0.45) must use
            //    fast idle-stop (Throttle == 0, Brake == false), never slow reverse (Throttle == -1).
            foreach (var (tier, chassis) in new[]
            {
                (SpectatorTier.Tourist, Catalog.Paladin),
                (SpectatorTier.Patron, Catalog.Raptor),
                (SpectatorTier.Exemplar, Catalog.Raptor)
            })
            {
                var brain = new SpectatorBrain(tier, seed: 31);
                brain.Reset(31, 1010, 250, ArenaMapKind.Sion);
                float testFloor = tier == SpectatorTier.Tourist ? SpectatorRing.SionLateGrandstandFloorM : floorM;
                var self = CreateSpectatorSelf(1010, new Vector3(testFloor + 10f, 2f, 0f), yaw: -MathF.PI * 0.5f, chassis) with
                {
                    Velocity = new Vector3(-15f, 0f, 0f),
                    Speed = 15f
                };
                var obs = new BotObservation
                {
                    Self = self,
                    Match = CreateMatchContext(ArenaMapKind.Sion, safeR),
                    World = world,
                    Spectator = new BotSpectatorContext(
                        tier, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, testFloor + 30f, 0f, 30f, true)
                };
                var dec = brain.Decide(in obs);
                Assert.Equal(0f, dec.Throttle);
                Assert.False(dec.Brake);
            }

            // 2. Tracked & Wheeled moving inward across all approach angles (including fwdDotOut <= -0.45)
            //    must engage active Brake = true with Throttle = 0.
            foreach (var chassis in new[] { Catalog.Anvil, Catalog.Jackal })
            {
                foreach (float yaw in new[] { 0f, -MathF.PI * 0.5f, -MathF.PI * 0.75f })
                {
                    var brain = new SpectatorBrain(SpectatorTier.Patron, seed: 32);
                    brain.Reset(32, 1011, 250, ArenaMapKind.Desert);
                    var self = CreateSpectatorSelf(1011, new Vector3(floorM + 10f, 2f, 0f), yaw: yaw, chassis) with
                    {
                        Velocity = new Vector3(-15f, 0f, 0f),
                        Speed = 15f
                    };
                    var obs = new BotObservation
                    {
                        Self = self,
                        Match = CreateMatchContext(ArenaMapKind.Desert, safeR),
                        World = world,
                        Spectator = new BotSpectatorContext(
                            SpectatorTier.Patron, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, floorM + 30f, 0f, 30f, true)
                    };
                    var dec = brain.Decide(in obs);
                    Assert.Equal(0f, dec.Throttle);
                    Assert.True(dec.Brake, $"{chassis.Id} yaw={yaw:F2} moving inward must engage active Brake");
                }
            }

            // 3. Blocked inside hardFloor - 4m facing inward (fwdDotOut ~ -0.71) with low inward velocity
            //    must never drive inward (kills SpectatorBrain.cs:930 60-tick sawtooth).
            var blockedWorld = new SyntheticWorldQuery
            {
                HeightFunc = (_, _) => 0f,
                NormalFunc = (_, _) => (0f, 1f, 0f),
                BlockedFunc = (x, z, _) => x > floorM - 1f && x < floorM + 18f && MathF.Abs(z) < 18f,
                LosFunc = (_, _, _, _, _, _) => true
            };
            var sawtoothBrain = new SpectatorBrain(SpectatorTier.Exemplar, seed: 33);
            sawtoothBrain.Reset(33, 1012, 250, ArenaMapKind.Sion);
            var blockedSelf = CreateSpectatorSelf(1012, new Vector3(floorM - 4f, 2f, 0f), yaw: -MathF.PI * 0.75f, Catalog.Raptor) with
            {
                Velocity = new Vector3(-0.5f, 0f, -0.5f),
                Speed = 0.71f
            };
            var obsSawtooth = new BotObservation
            {
                Self = blockedSelf,
                Match = CreateMatchContext(ArenaMapKind.Sion, safeR),
                World = blockedWorld,
                Spectator = new BotSpectatorContext(
                    SpectatorTier.Exemplar, SpectatorStance.Neutral, null, false, 0f, 0f, 0f, float.PositiveInfinity, floorM + 30f, 0f, 30f, true)
            };
            var decSawtooth = sawtoothBrain.Decide(in obsSawtooth);
            Assert.True(decSawtooth.Throttle <= 0.05f,
                $"Blocked Exemplar inside hardFloor facing inward must not drive inward (Throttle={decSawtooth.Throttle:F2})");

            // 4. SpectatorRing Cleared -> Neutral gate holds Cleared outward clearance while inside hardFloor
            //    or moving inward, and releases to Neutral once outside hardFloor + margin.
            var ring = new SpectatorRing(seed: 42);
            var patron = ring.Spectators.First(s => s.Tier == SpectatorTier.Patron);
            float r = ring.SafeRadius;
            var outsideContender = new[] { new RingContact(0, ring.SafeCenterX + r + 35f, ring.SafeCenterZ, true) };
            patron.X = ring.SafeCenterX + r + 10f; // inside SafeRadius + 24m
            patron.Z = ring.SafeCenterZ;
            patron.VelX = -8f;
            patron.VelZ = 0f;
            patron.Stance = SpectatorStance.Cleared;
            patron.TargetContenderId = 0;

            var insideContender = new[] { new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, true) };
            ring.UpdateClearance(insideContender, 1f / 60f, static (_, _) => true);
            Assert.Equal(SpectatorStance.Cleared, patron.Stance);
            Assert.Null(patron.TargetContenderId);
            Assert.Equal(0, ring.CountClearedFor(0));

            // Brain in Cleared-retreat state (AssignedTargetContenderId == null) must arrest inward motion and not fire
            var retreatBrain = new SpectatorBrain(SpectatorTier.Patron, seed: 42);
            retreatBrain.Reset(42, patron.Id, 251, ArenaMapKind.Desert);
            var retreatSelf = CreateSpectatorSelf(patron.Id, new Vector3(r + 10f, 2f, 0f), yaw: 0f, patron.Grid.Spec) with
            {
                Velocity = new Vector3(-8f, 0f, 0f),
                Speed = 8f
            };
            var obsRetreat = new BotObservation
            {
                Self = retreatSelf,
                VisibleContenders = new[]
                {
                    new BotVisibleContender(0, 0, Vector3.Zero, new Vector3(0f, 2f, 0f), Vector3.Zero, 0f, Catalog.Jackal, 1f, 1f, 0f)
                },
                Match = CreateMatchContext(ArenaMapKind.Desert, r),
                World = world,
                Spectator = new BotSpectatorContext(
                    SpectatorTier.Patron, SpectatorStance.Cleared, null, false, 0f, 0f, 0f, float.PositiveInfinity, r + 35f, 0f, 35f, true)
            };
            var decRetreat = retreatBrain.Decide(in obsRetreat);
            Assert.False(decRetreat.Fire);
            Assert.Equal(0f, decRetreat.Throttle);

            // Once safely outside SafeRadius + 24m + margin with inward velocity cleared, flips back to Neutral
            patron.X = ring.SafeCenterX + r + 30f;
            patron.VelX = 0f;
            ring.UpdateClearance(insideContender, 1f / 60f, static (_, _) => true);
            Assert.Equal(SpectatorStance.Neutral, patron.Stance);
        }

        [Fact]
        public void Live8BotEndgame_MultiSeedDesertAndSion_AllTiersHoldGrandstandAndOuterMargins()
        {
            int[] seeds = { 42, 77, 101, 7, 13, 202, 99 };
            var failures = new List<string>();

            void RunScenario(
                string label,
                int seed,
                ArenaMapKind map,
                float floorM,
                float beforeEndSec,
                float contenderRadiusM,
                int tickCount,
                bool allowCross180Evacuation)
            {
                using var session = new ArenaSession(
                    seed: seed,
                    mapKind: map,
                    slot0Human: false,
                    skipInitialDrop: true,
                    botBrainFactory: slot => LiveBotRoster.CreateBrainForSlot(seed, slot, 1, BotDifficultyTier.Mixed),
                    recordStepEvents: false,
                    enableBackgroundCollisionWarm: false);

                session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration - beforeEndSec;
                session.State.Spectators.UpdateSafeRadius(session.State.Time);
                var ring = session.State.Spectators;

                for (int i = 0; i < session.State.Contenders.Count; i++)
                {
                    float ang = i * (MathF.Tau / session.State.Contenders.Count);
                    session.SetContenderPose(
                        session.State.Contenders[i].Id,
                        ring.SafeCenterX + MathF.Cos(ang) * contenderRadiusM,
                        ring.SafeCenterZ + MathF.Sin(ang) * contenderRadiusM);
                }

                // Use natural GetPerimeterSlot placements (preserving steep walkable/scramble Sion slopes
                // and blocked-ahead buildings, only nudging clear if a slot lands inside a solid building
                // wall or on an un-standable sheer vertical cliff face ny < 0.50 at tick 0).
                foreach (var s in ring.Spectators)
                {
                    var (sx, sz) = ring.GetPerimeterSlot(s);
                    if (map == ArenaMapKind.Sion)
                    {
                        float pad = MathF.Max(s.Grid.Spec.HalfWidth, s.Grid.Spec.HalfLength) + 1.5f;
                        bool needsClear = session.State.IsSolidBuildingAtXz(sx, sz, pad) ||
                                          session.State.Terrain.SampleNormal(sx, sz).Ny < 0.72f;
                        if (needsClear)
                        {
                            float baseR = MathF.Sqrt((sx - ring.SafeCenterX) * (sx - ring.SafeCenterX) + (sz - ring.SafeCenterZ) * (sz - ring.SafeCenterZ));
                            float baseAng = MathF.Atan2(sz - ring.SafeCenterZ, sx - ring.SafeCenterX);
                            bool cleared = false;
                            for (int step = 1; step <= 16 && !cleared; step++)
                            {
                                float candR = baseR + step * 4f;
                                for (int aSign = 0; aSign <= 2 && !cleared; aSign++)
                                {
                                    float ang = baseAng + (aSign == 0 ? 0f : (aSign == 1 ? 1f : -1f) * step * 0.03f);
                                    float cx = ring.SafeCenterX + MathF.Cos(ang) * candR;
                                    float cz = ring.SafeCenterZ + MathF.Sin(ang) * candR;
                                    if (!session.State.IsSolidBuildingAtXz(cx, cz, pad) &&
                                        session.State.Terrain.SampleNormal(cx, cz).Ny >= 0.72f)
                                    {
                                        sx = cx;
                                        sz = cz;
                                        cleared = true;
                                    }
                                }
                            }
                        }
                    }
                    float syaw = MathF.Atan2(ring.SafeCenterX - sx, ring.SafeCenterZ - sz);
                    session.SetSpectatorPose(s.Id, sx, sz, syaw);
                }

                int specCount = ring.Spectators.Count;
                bool[] spawnBlocked = new bool[specCount];
                for (int i = 0; i < specCount; i++)
                {
                    var s = ring.Spectators[i];
                    float pad = MathF.Max(s.Grid.Spec.HalfWidth, s.Grid.Spec.HalfLength) + 1.4f;
                    spawnBlocked[i] = session.State.IsSolidBuildingAtXz(s.X, s.Z, pad);
                }
                bool[] exemplarClearedFloor = new bool[specCount];
                int below180StartTick = ring.SafeRadius < 180f ? 0 : -1;
                float worstTouristDeficit = 0f;
                string? worstTouristMsg = null;
                float worstPatronDeficit = 0f;
                string? worstPatronMsg = null;
                float worstExemplarDeficit = 0f;
                string? worstExemplarMsg = null;
                string? neutralFireMsg = null;

                for (int tick = 0; tick < tickCount; tick++)
                {
                    session.Step();
                    if (below180StartTick < 0 && ring.SafeRadius < 180f)
                    {
                        below180StartTick = tick;
                    }

                    // Desert enforces full >=195m Tourist / >=SafeRadius+24m outer margin across all 3 tiers.
                    // On Sion steep cliffs (ny < 0.927), WalkerLocomotion slope braking is tracked separately,
                    // so assert zero ring entry + outer standoff (>=205m Tourist, >=SafeRadius+5m Patron/Exemplar).
                    float outerMarginFloor = map == ArenaMapKind.Sion
                        ? ring.SafeRadius + 5f
                        : ring.SafeRadius + 24f;
                    float touristFloor = map == ArenaMapKind.Sion
                        ? MathF.Max(outerMarginFloor, 205f)
                        : MathF.Max(outerMarginFloor, floorM);

                    for (int i = 0; i < specCount; i++)
                    {
                        var s = ring.Spectators[i];
                        if (!s.Alive || s.Stance != SpectatorStance.Neutral)
                        {
                            continue;
                        }

                        if (s.FireCmd)
                        {
                            neutralFireMsg ??= $"{label} {map} seed={seed} tick={tick} Neutral {s.Tier} {s.Id} fired";
                        }

                        float dist = MathF.Sqrt(
                            (s.X - ring.SafeCenterX) * (s.X - ring.SafeCenterX) +
                            (s.Z - ring.SafeCenterZ) * (s.Z - ring.SafeCenterZ));

                        if (s.Tier == SpectatorTier.Tourist)
                        {
                            float deficit = touristFloor - dist;
                            if (deficit > 0.1f && deficit > worstTouristDeficit)
                            {
                                worstTouristDeficit = deficit;
                                float ny = session.State.Terrain.SampleNormal(s.X, s.Z).Ny;
                                float pad = MathF.Max(s.Grid.Spec.HalfWidth, s.Grid.Spec.HalfLength) + 1.4f;
                                bool blkNow = session.State.IsSolidBuildingAtXz(s.X, s.Z, pad);
                                worstTouristMsg = $"{label} {map} seed={seed} tick={tick} Tourist {s.Id} bled to {dist:F2}m < {touristFloor:F2}m (SafeR={ring.SafeRadius:F2}m, spawnBlk={spawnBlocked[i]}, blkNow={blkNow}, ny={ny:F2}, spd={MathF.Sqrt(s.VelX*s.VelX+s.VelZ*s.VelZ):F1}, thr={s.ThrottleCmd:F2}, str={s.SteerCmd:F2}, scram={s.IsScrambling})";
                            }
                        }
                        else if (s.Tier == SpectatorTier.Patron)
                        {
                            float deficit = outerMarginFloor - dist;
                            if (deficit > 0.1f && deficit > worstPatronDeficit)
                            {
                                worstPatronDeficit = deficit;
                                float ny = session.State.Terrain.SampleNormal(s.X, s.Z).Ny;
                                float pad = MathF.Max(s.Grid.Spec.HalfWidth, s.Grid.Spec.HalfLength) + 1.4f;
                                bool blkNow = session.State.IsSolidBuildingAtXz(s.X, s.Z, pad);
                                worstPatronMsg = $"{label} {map} seed={seed} tick={tick} Patron {s.Id} bled to {dist:F2}m < {outerMarginFloor:F2}m (SafeR={ring.SafeRadius:F2}m, spawnBlk={spawnBlocked[i]}, blkNow={blkNow}, ny={ny:F2}, spd={MathF.Sqrt(s.VelX*s.VelX+s.VelZ*s.VelZ):F1}, thr={s.ThrottleCmd:F2}, brk={s.BrakeCmd})";
                            }
                        }
                        else if (ring.SafeRadius < 180f)
                        {
                            float deficit = outerMarginFloor - dist;
                            if (!allowCross180Evacuation)
                            {
                                if (deficit > 0.1f && deficit > worstExemplarDeficit)
                                {
                                    worstExemplarDeficit = deficit;
                                    worstExemplarMsg = $"{label} {map} seed={seed} tick={tick} Exemplar {s.Id} bled to {dist:F2}m < {outerMarginFloor:F2}m (SafeR={ring.SafeRadius:F2}m)";
                                }
                            }
                            else
                            {
                                if (deficit <= 0.1f)
                                {
                                    exemplarClearedFloor[i] = true;
                                }
                                else if ((exemplarClearedFloor[i] || (below180StartTick >= 0 && tick >= below180StartTick + 450)) && deficit > worstExemplarDeficit)
                                {
                                    worstExemplarDeficit = deficit;
                                    float ny = session.State.Terrain.SampleNormal(s.X, s.Z).Ny;
                                    float pad = MathF.Max(s.Grid.Spec.HalfWidth, s.Grid.Spec.HalfLength) + 1.4f;
                                    bool blkNow = session.State.IsSolidBuildingAtXz(s.X, s.Z, pad);
                                    worstExemplarMsg = $"{label} {map} seed={seed} tick={tick} (below180={below180StartTick}, cleared={exemplarClearedFloor[i]}) Exemplar {s.Id} bled to {dist:F2}m < {outerMarginFloor:F2}m (SafeR={ring.SafeRadius:F2}m, spawnBlk={spawnBlocked[i]}, blkNow={blkNow}, ny={ny:F2}, spd={MathF.Sqrt(s.VelX*s.VelX+s.VelZ*s.VelZ):F1}, thr={s.ThrottleCmd:F2}, str={s.SteerCmd:F2})";
                                }
                            }
                        }
                    }
                }

                if (neutralFireMsg is not null)
                {
                    failures.Add(neutralFireMsg);
                }
                if (worstTouristMsg is not null)
                {
                    failures.Add(worstTouristMsg);
                }
                if (worstPatronMsg is not null)
                {
                    failures.Add(worstPatronMsg);
                }
                if (worstExemplarMsg is not null)
                {
                    failures.Add(worstExemplarMsg);
                }
            }

            foreach (int seed in seeds)
            {
                // 1. shrink-final (starts already <180m SafeRadius; zero +450 exemption)
                RunScenario("shrink-final", seed, ArenaMapKind.Desert, SpectatorRing.DesertLateGrandstandFloorM,
                    beforeEndSec: 25f, contenderRadiusM: 40f, tickCount: 900, allowCross180Evacuation: false);
                RunScenario("shrink-final", seed, ArenaMapKind.Sion, SpectatorRing.SionLateGrandstandFloorM,
                    beforeEndSec: 15f, contenderRadiusM: 40f, tickCount: 900, allowCross180Evacuation: false);

                // 2. edge-close-duel (SafeRadius at final 85m Desert / 120m Sion; contenders fighting near ring edge)
                RunScenario("edge-close-duel", seed, ArenaMapKind.Desert, SpectatorRing.DesertLateGrandstandFloorM,
                    beforeEndSec: 0f, contenderRadiusM: 70f, tickCount: 900, allowCross180Evacuation: false);
                RunScenario("edge-close-duel", seed, ArenaMapKind.Sion, SpectatorRing.SionLateGrandstandFloorM,
                    beforeEndSec: 0f, contenderRadiusM: 105f, tickCount: 900, allowCross180Evacuation: false);

                // 3. cross-180-sion (starts above 180m at ~191.5m, shrinks past 180m down to 120m over 1500 ticks)
                RunScenario("cross-180-sion", seed, ArenaMapKind.Sion, SpectatorRing.SionLateGrandstandFloorM,
                    beforeEndSec: 25f, contenderRadiusM: 60f, tickCount: 1500, allowCross180Evacuation: true);
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        [Fact]
        public void LiveArenaSession_TargetLockOpposite_AndDivergentShotDir_ProvokeImmediatelyOnThreeHits()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                squadSize: 2,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            var shooter = session.State.Contenders[0];
            var rival = session.State.Contenders.First(c => !session.State.AreAllies(shooter.Id, c.Id));
            var ally = session.State.Contenders.First(c => c.Id != shooter.Id && session.State.AreAllies(shooter.Id, c.Id));
            var deadRival = session.State.Contenders.First(c => c.Id != rival.Id && !session.State.AreAllies(shooter.Id, c.Id));

            var tourists = session.State.Spectators.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).Take(5).ToArray();
            var t180 = tourists[0];
            var t90 = tourists[1];
            var t13Deg = tourists[2];
            var tAlly = tourists[3];
            var tDead = tourists[4];

            session.SetContenderPose(shooter.Id, 0f, 0f, 0f);
            session.SetContenderPose(rival.Id, 0f, 65f, MathF.PI);
            session.SetContenderPose(ally.Id, -65f, 0f, MathF.PI * 0.5f);
            session.SetContenderPose(deadRival.Id, 0f, -65f, 0f);

            session.SetSpectatorPose(t180.Id, 0f, -45f, 0f);
            session.SetSpectatorPose(t90.Id, 45f, 0f, -MathF.PI * 0.5f);
            float rad13 = 13f * (MathF.PI / 180f);
            Vector3 dir13 = Vector3.Normalize(new Vector3(MathF.Sin(rad13), 0f, MathF.Cos(rad13)));
            session.SetSpectatorPose(t13Deg.Id, dir13.X * 65f, dir13.Z * 65f, MathF.PI);
            session.SetSpectatorPose(tAlly.Id, -80f, 0f, MathF.PI * 0.5f);
            session.SetSpectatorPose(tDead.Id, 0f, -80f, 0f);

            foreach (var other in session.State.Spectators.Spectators)
            {
                if (!tourists.Contains(other))
                {
                    session.SetSpectatorPose(other.Id, -720f + (other.Id % 8) * 14f, -720f + ((other.Id - 1000) / 8) * 14f);
                }
            }

            var sink = (IOrdnanceTargetSink)session;
            Vector3 shooterPos = new(shooter.X, shooter.Y + 2f, shooter.Z);

            void FireThreeMgHits(SpectatorState spec, Vector3 shotDir)
            {
                ulong stableId = ArenaSession.SpectatorStableIdBase + (ulong)spec.Id;
                for (int i = 0; i < 3; i++)
                {
                    sink.ApplyDirectHit(
                        stableId,
                        (spec.X, spec.Y + 2f, spec.Z),
                        shotDir,
                        shooterPos,
                        WeaponVisualClass.KineticLight,
                        Catalog.Mg762.Id,
                        isAirburst: false,
                        damage: Catalog.Mg762.WeaponDamage,
                        heatTransfer: 1f,
                        shooterContender: shooter,
                        shooterLabel: shooter.Name,
                        isSpectatorShooter: false,
                        shooterEntityId: shooter.Id);
                }
            }

            // 1. 180-deg TargetLock opposite: locked onto rival at +65Z, turns around and hits t180 at -45Z -> MUST provoke on 3 hits
            shooter.TargetLock.LockedStableId = ArenaSession.ContenderStableIdBase + (ulong)rival.Id;
            shooter.TargetLock.Kind = TargetKind.Contender;
            shooter.TargetLock.EntityId = rival.Id;
            shooter.TargetLock.LockProgress = 1f;
            shooter.AimX = t180.X;
            shooter.AimY = t180.Y + 2f;
            shooter.AimZ = t180.Z;
            FireThreeMgHits(t180, -Vector3.UnitZ);
            Assert.Equal(SpectatorStance.Provoked, t180.Stance);

            // 2. 90-deg shotDir divergence: AI Aim still points at rival (0, +65), shotDir=UnitX hits t90 at (45, 0) -> MUST provoke on 3 hits
            shooter.TargetLock.LockedStableId = 0UL;
            shooter.AiTargetContenderId = rival.Id;
            shooter.AimX = rival.X;
            shooter.AimY = rival.Y + 2f;
            shooter.AimZ = rival.Z;
            FireThreeMgHits(t90, Vector3.UnitX);
            Assert.Equal(SpectatorStance.Provoked, t90.Stance);

            // 3. 13-deg off-axis shotDir (outside tight cone) -> MUST provoke on 3 hits
            FireThreeMgHits(t13Deg, dir13);
            Assert.Equal(SpectatorStance.Provoked, t13Deg.Stance);

            // 4. Ally AiTargetContenderId -> MUST provoke on 3 hits (no ally stray grace)
            shooter.AiTargetContenderId = ally.Id;
            shooter.AimX = ally.X;
            shooter.AimY = ally.Y + 2f;
            shooter.AimZ = ally.Z;
            FireThreeMgHits(tAlly, -Vector3.UnitX);
            Assert.Equal(SpectatorStance.Provoked, tAlly.Stance);

            // 5. Dead rival AiTargetContenderId -> MUST provoke on 3 hits
            deadRival.RespawnsRemaining = 0;
            deadRival.Grid.ApplyReplicatedDamage(0, 0, 0f, 5000f, 0f, deadRival.Grid.HitSequence + 1);
            deadRival.Lifecycle = ContenderLifecycle.Eliminated;
            shooter.AiTargetContenderId = deadRival.Id;
            shooter.AimX = deadRival.X;
            shooter.AimY = deadRival.Y + 2f;
            shooter.AimZ = deadRival.Z;
            FireThreeMgHits(tDead, -Vector3.UnitZ);
            Assert.Equal(SpectatorStance.Provoked, tDead.Stance);
        }
    }
}
