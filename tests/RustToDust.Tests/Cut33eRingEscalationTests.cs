using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using RustToDust.ArenaBench;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Core.Navigation;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut33eRingEscalationTests
    {
        private readonly ITestOutputHelper _output;

        public Cut33eRingEscalationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class IdleBotBrain : IBotBrain
        {
            public string Id => "idle_stub";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs) =>
                new(0f, 0f, obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ, Fire: false, InteractPickup: false, Brake: true);
        }

        private sealed class PerfectAimHoldPositionBrain : IBotBrain
        {
            private BotThermalController _thermal;
            public string Id => "perfect_aim_hold";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) => _thermal.Reset();

            public BotDecision Decide(in BotObservation obs)
            {
                float selfX = obs.Self.Position.X;
                float selfZ = obs.Self.Position.Z;

                int bestIdx = -1;
                float bestDistSq = float.PositiveInfinity;
                for (int i = 0; i < obs.VisibleSpectators.Length; i++)
                {
                    ref readonly var s = ref obs.VisibleSpectators[i];
                    if (s.Stance == SpectatorStance.Neutral)
                    {
                        continue;
                    }
                    float dx = s.Position.X - selfX;
                    float dz = s.Position.Z - selfZ;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        bestIdx = i;
                    }
                }

                if (bestIdx < 0 && obs.VisibleSpectators.Length > 0)
                {
                    for (int i = 0; i < obs.VisibleSpectators.Length; i++)
                    {
                        ref readonly var s = ref obs.VisibleSpectators[i];
                        float dx = s.Position.X - selfX;
                        float dz = s.Position.Z - selfZ;
                        float d2 = dx * dx + dz * dz;
                        if (d2 < bestDistSq)
                        {
                            bestDistSq = d2;
                            bestIdx = i;
                        }
                    }
                }

                if (bestIdx >= 0)
                {
                    ref readonly var target = ref obs.VisibleSpectators[bestIdx];
                    float dx = target.Position.X - selfX;
                    float dz = target.Position.Z - selfZ;
                    float dist = MathF.Sqrt(dx * dx + dz * dz);
                    var plan = _thermal.Evaluate(in obs, dist, aimPitchDeg: 0f, holdRatio: 0.88f, resumeRatio: 0.60f, killPush: true);
                    float desiredYaw = MathF.Atan2(dx, dz);
                    float yawErr = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
                    float steer = MathF.Abs(yawErr) > 0.08f ? -Math.Clamp(yawErr * 1.4f, -1f, 1f) : 0f;
                    return new BotDecision(
                        Throttle: 0f,
                        Steer: steer,
                        AimWorldX: target.AimPosition.X,
                        AimWorldZ: target.AimPosition.Z,
                        Fire: plan.AnyWeaponToFire,
                        InteractPickup: false,
                        Brake: MathF.Abs(yawErr) <= 0.08f,
                        AimWorldY: target.AimPosition.Y,
                        ExtraSpreadRad: 0f,
                        FireGroupMask: plan.FireGroupMask);
                }

                return new BotDecision(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: selfX + MathF.Sin(obs.Self.Yaw) * 40f,
                    AimWorldZ: selfZ + MathF.Cos(obs.Self.Yaw) * 40f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: true,
                    AimWorldY: obs.Self.Position.Y,
                    ExtraSpreadRad: 0f);
            }
        }

        [Fact]
        public void RingEscalation_Monotonic_AndReachesTopTier()
        {
            float[] samples = { 0f, 1f, 12f, 24f, 48f, 70f, 120f, 140f, 180f, 300f, 600f };
            int prevHunters = RingEscalation.HuntersAllowed(samples[0]);
            float prevInterval = RingEscalation.ReinforceIntervalSec(samples[0]);
            int prevTier = RingEscalation.ReinforceGearTier(samples[0]);
            int prevChassisScore = Catalog.GetChassisUpgradeScore(RingEscalation.ReinforceChassis(samples[0]));

            for (int i = 1; i < samples.Length; i++)
            {
                float e = samples[i];
                int h = RingEscalation.HuntersAllowed(e);
                float interval = RingEscalation.ReinforceIntervalSec(e);
                int tier = RingEscalation.ReinforceGearTier(e);
                int chassisScore = Catalog.GetChassisUpgradeScore(RingEscalation.ReinforceChassis(e));

                Assert.True(h >= prevHunters, $"HuntersAllowed decreased at E={e}: {h} < {prevHunters}");
                Assert.True(interval <= prevInterval + 1e-6f, $"ReinforceIntervalSec increased at E={e}: {interval} > {prevInterval}");
                Assert.True(tier >= prevTier, $"ReinforceGearTier decreased at E={e}: {tier} < {prevTier}");
                Assert.True(chassisScore >= prevChassisScore, $"ReinforceChassis score decreased at E={e}: {chassisScore} < {prevChassisScore}");

                prevHunters = h;
                prevInterval = interval;
                prevTier = tier;
                prevChassisScore = chassisScore;
            }

            Assert.True(RingEscalation.HuntersAllowed(300f) > 8, "HuntersAllowed must exceed old 8-hunter cap at high aggro.");
            Assert.Equal(3, RingEscalation.ReinforceGearTier(300f));
            Assert.Equal(RingEscalation.Default.MinReinforceIntervalSec, RingEscalation.ReinforceIntervalSec(300f), precision: 4);
            Assert.Equal(Catalog.Anvil.Id, RingEscalation.ReinforceChassis(300f).Id);
        }

        [Fact]
        public void SpectatorRing_NoMultipliers()
        {
            var baselineRing = new SpectatorRing(seed: 101);
            var baselineByTier = new Dictionary<SpectatorTier, SpectatorState>
            {
                [SpectatorTier.Tourist] = baselineRing.Spectators.First(s => s.Tier == SpectatorTier.Tourist),
                [SpectatorTier.Patron] = baselineRing.Spectators.First(s => s.Tier == SpectatorTier.Patron),
                [SpectatorTier.Exemplar] = baselineRing.Spectators.First(s => s.Tier == SpectatorTier.Exemplar)
            };

            float[] aggroSamples = { 5f, 35f, 90f, 200f };
            for (int i = 0; i < aggroSamples.Length; i++)
            {
                float aggro = aggroSamples[i];
                int gearTier = RingEscalation.ReinforceGearTier(aggro);
                ChassisSpec chassis = RingEscalation.ReinforceChassis(aggro);
                var reinforced = SpectatorLoadouts.CreateSpectatorState(
                    id: 1056 + i,
                    gearTier: gearTier,
                    chassis: chassis,
                    angle: 0.5f,
                    ringOffset: 35f,
                    matchSeed: 42,
                    serial: 56 + i);

                var baseline = baselineByTier[reinforced.Tier];
                Assert.Equal(baseline.AimSpreadRad, reinforced.AimSpreadRad, precision: 6);
                Assert.Equal(baseline.RadarSignature, reinforced.RadarSignature, precision: 6);
                Assert.Equal(baseline.PreferredRange, reinforced.PreferredRange, precision: 6);

                (float expRadar, float expSpread, float expSpeed, float expRange) = reinforced.Tier switch
                {
                    SpectatorTier.Tourist => (1.0f, 0.14f, 18f, 95f),
                    SpectatorTier.Patron => (0.6f, 0.055f, 26f, 82f),
                    _ => (0.18f, 0.006f, chassis.MaxSpeed, 58f)
                };
                Assert.Equal(expSpread, reinforced.AimSpreadRad, precision: 6);
                Assert.Equal(expRadar, reinforced.RadarSignature, precision: 6);
                Assert.Equal(expSpeed, reinforced.MaxSpeed, precision: 6);
                Assert.Equal(expRange, reinforced.PreferredRange, precision: 6);

                if (reinforced.Tier == SpectatorTier.Exemplar)
                {
                    Assert.Equal(chassis.MaxSpeed, reinforced.MaxSpeed, precision: 6);
                }
                else
                {
                    Assert.Equal(baseline.MaxSpeed, reinforced.MaxSpeed, precision: 6);
                }

                // Verify chassis + module stats come strictly from ChassisSpec and ModuleSpec with no multipliers.
                var referenceGrid = new ChassisGrid(chassis);
                foreach (var mod in reinforced.Grid.Mounted)
                {
                    Assert.True(referenceGrid.TryMount(mod.Spec, mod.HardpointId));
                }
                Assert.Equal(referenceGrid.MaxCoreHp, reinforced.Grid.MaxCoreHp, precision: 4);
                Assert.Equal(referenceGrid.ComputeEngineSpeedFactor(), reinforced.Grid.ComputeEngineSpeedFactor(), precision: 6);
                for (int y = 0; y < chassis.Height; y++)
                {
                    for (int x = 0; x < chassis.Width; x++)
                    {
                        Assert.Equal(referenceGrid.MaxArmor[x, y], reinforced.Grid.MaxArmor[x, y], precision: 4);
                    }
                }
            }
        }

        [Fact]
        public void SpectatorRing_Reinforce_FillsOnlyDestroyedSlots_NewIds_Deterministic()
        {
            var ringA = new SpectatorRing(seed: 777);
            var ringB = new SpectatorRing(seed: 777);

            float outX = ringA.SafeCenterX + ringA.SafeRadius + 150f;
            float outZ = ringA.SafeCenterZ;
            var contacts = new[] { new RingContact(0, outX, outZ, Alive: true, Y: 2f) };

            var reqs = new ReinforcementRequest[4];

            // Body budget full: 0 requests even after sustained outside pressure
            const float dt = 1f / 60f;
            for (int t = 0; t < 60 * 20; t++)
            {
                ringA.UpdateClearance(contacts, dt, static (_, _) => true);
                ringB.UpdateClearance(contacts, dt, static (_, _) => true);
                Assert.Equal(0, ringA.StepEscalation(dt, contacts, reqs));
                Assert.Equal(0, ringB.StepEscalation(dt, contacts, reqs));
            }

            Assert.True(ringA.GetContenderClearanceAggro(0) > 120f,
                "ClearanceAggro must accumulate past the old 120 cap.");
            Assert.Equal(1.0f, ringA.GetContenderClearanceRatio(0), precision: 4);

            // Destroy slots 5 and 2; lowest destroyed index (2) must refill first, then 5, then stop.
            int oldId2 = ringA.Spectators[2].Id;
            int oldId5 = ringA.Spectators[5].Id;
            ringA.Spectators[5].Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, 1);
            ringA.Spectators[2].Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, 1);
            ringB.Spectators[5].Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, 1);
            ringB.Spectators[2].Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, 1);

            var seqA = new List<(int Slot, int Id, string Chassis, string[] Modules)>();
            var seqB = new List<(int Slot, int Id, string Chassis, string[] Modules)>();
            var seenIds = new HashSet<int>(ringA.Spectators.Select(s => s.Id));

            for (int t = 0; t < 60 * 5; t++)
            {
                ringA.UpdateClearance(contacts, dt, static (_, _) => true);
                int countA = ringA.StepEscalation(dt, contacts, reqs);
                for (int r = 0; r < countA; r++)
                {
                    var req = reqs[r];
                    int newId = ringA.AllocateNextSpectatorId();
                    int serial = newId - 1000;
                    Assert.True(seenIds.Add(newId), $"Reused spectator Id {newId}.");
                    Assert.NotEqual(oldId2, newId);
                    Assert.NotEqual(oldId5, newId);
                    var fresh = SpectatorLoadouts.CreateSpectatorState(
                        newId, req.GearTier, req.Chassis, 0f, 40f, ringA.Seed, serial);
                    fresh.Stance = SpectatorStance.Cleared;
                    fresh.TargetContenderId = req.ContenderId;
                    ringA.ReplaceSlot(req.SlotIndex, fresh);
                    Assert.True(ringA.Spectators[req.SlotIndex].Alive);
                    Assert.Equal(SpectatorStance.Cleared, ringA.Spectators[req.SlotIndex].Stance);
                    Assert.Equal(req.ContenderId, ringA.Spectators[req.SlotIndex].TargetContenderId);
                    seqA.Add((req.SlotIndex, newId, fresh.Grid.Spec.Id, fresh.Grid.Mounted.Select(m => m.Spec.Id).ToArray()));
                }

                ringB.UpdateClearance(contacts, dt, static (_, _) => true);
                int countB = ringB.StepEscalation(dt, contacts, reqs);
                for (int r = 0; r < countB; r++)
                {
                    var req = reqs[r];
                    int newId = ringB.AllocateNextSpectatorId();
                    int serial = newId - 1000;
                    var fresh = SpectatorLoadouts.CreateSpectatorState(
                        newId, req.GearTier, req.Chassis, 0f, 40f, ringB.Seed, serial);
                    fresh.Stance = SpectatorStance.Cleared;
                    fresh.TargetContenderId = req.ContenderId;
                    ringB.ReplaceSlot(req.SlotIndex, fresh);
                    seqB.Add((req.SlotIndex, newId, fresh.Grid.Spec.Id, fresh.Grid.Mounted.Select(m => m.Spec.Id).ToArray()));
                }
            }

            Assert.Equal(SpectatorRing.DefaultSpectatorCount, ringA.Spectators.Count);
            Assert.Equal(2, seqA.Count);
            Assert.Equal(2, seqA[0].Slot);
            Assert.Equal(5, seqA[1].Slot);
            Assert.Equal(seqA.Count, seqB.Count);
            for (int i = 0; i < seqA.Count; i++)
            {
                Assert.Equal(seqA[i].Slot, seqB[i].Slot);
                Assert.Equal(seqA[i].Id, seqB[i].Id);
                Assert.Equal(seqA[i].Chassis, seqB[i].Chassis);
                Assert.Equal(seqA[i].Modules, seqB[i].Modules);
            }
        }

        [Fact]
        public void ArenaSession_HeldOutsideFinalRing_TopSquadEliminated()
        {
            using var session = new ArenaSession(
                seed: 2001,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                squadSize: 4,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: true);

            // Advance ring to final disk and place spectators at their final-ring perimeter slots (as after 405s shrink).
            session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
            session.State.Spectators.UpdateSafeRadius(session.State.Time);
            float finalStartTime = session.State.Time;

            var ring = session.State.Spectators;
            for (int i = 0; i < ring.Spectators.Count; i++)
            {
                var sp = ring.Spectators[i];
                (float sx, float sz) = FindPassableAtRadius(
                    session.State,
                    ring.SafeCenterX,
                    ring.SafeCenterZ,
                    ring.SafeRadius + sp.RingOffset,
                    sp.RingAngle,
                    sp.Grid.Spec.Mobility);
                float syaw = MathF.Atan2(ring.SafeCenterX - sx, ring.SafeCenterZ - sz);
                session.SetSpectatorPose(sp.Id, sx, sz, syaw);
            }
            float targetRadius = ring.SafeRadius + 150f;
            float baseAngle = 0.35f;
            (float anchorX, float anchorZ) = FindPassableAtRadius(
                session.State,
                ring.SafeCenterX,
                ring.SafeCenterZ,
                targetRadius,
                baseAngle,
                Catalog.Anvil.Mobility);

            // Squad 0 (slots 0..3): top-tier heavy chassis (Anvil + tier-3 procedural weapons + Imperial core/rad/armor) + perfect aim stub.
            for (int i = 0; i < 4; i++)
            {
                session.SetBotBrain(i, new PerfectAimHoldPositionBrain());
                var c = session.State.Contenders[i];
                c.RespawnsRemaining = 0;
                c.Grid.SwapChassis(Catalog.Anvil);
                EquipTopTierGear(c.Grid, seed: 9000UL + (ulong)i);

                float ang = MathF.Atan2(anchorZ - ring.SafeCenterZ, anchorX - ring.SafeCenterX) + (i - 1.5f) * 0.04f;
                (float px, float pz) = FindPassableAtRadius(
                    session.State,
                    ring.SafeCenterX,
                    ring.SafeCenterZ,
                    targetRadius,
                    ang,
                    Catalog.Anvil.Mobility);
                float yaw = MathF.Atan2(ring.SafeCenterX - px, ring.SafeCenterZ - pz);
                session.SetContenderPose(i, px, pz, yaw);
            }

            // Keep slot 4 (squad 1) alive and idle at SafeCenter so MatchPhase stays Active while squad 0 fights outside;
            // eliminate slots 5..11 so only squad 0 is outside the ring.
            session.SetBotBrain(4, new IdleBotBrain());
            session.State.Contenders[4].RespawnsRemaining = 0;
            session.SetContenderPose(4, ring.SafeCenterX, ring.SafeCenterZ, 0f);
            for (int i = 5; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new IdleBotBrain());
                var other = session.State.Contenders[i];
                other.RespawnsRemaining = 0;
                other.Grid.ApplyReplicatedDamage(0, 0, 0f, 50f, 0f, other.Grid.HitSequence + 1);
                other.Lifecycle = ContenderLifecycle.Eliminated;
            }

            var events = new List<ISimEvent>(64);
            int reinforcements = 0;
            int spectatorsDestroyed = 0;
            double worstReinforceTickMs = 0.0;
            float? squadEliminatedElapsed = null;

            const int maxMeasureSec = 150;
            int maxTicks = maxMeasureSec * 60;
            for (int tick = 0; tick < maxTicks; tick++)
            {
                events.Clear();
                long t0 = Stopwatch.GetTimestamp();
                session.Step();
                long t1 = Stopwatch.GetTimestamp();
                session.DrainStepEvents(events);

                int tickReinforced = 0;
                for (int e = 0; e < events.Count; e++)
                {
                    if (events[e] is SpectatorReinforcedEvent)
                    {
                        tickReinforced++;
                        reinforcements++;
                    }
                    else if (events[e] is SpectatorDestroyedEvent)
                    {
                        spectatorsDestroyed++;
                    }
                }
                if (tickReinforced > 0)
                {
                    double ms = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                    if (ms > worstReinforceTickMs) worstReinforceTickMs = ms;
                }

                if (tick > 0 && tick % (30 * 60) == 0)
                {
                    int aliveC = Enumerable.Range(0, 4).Count(i => session.State.Contenders[i].Alive);
                    int aliveS = session.State.Spectators.Spectators.Count(s => s.Alive);
                    int clearedSpecs = session.State.Spectators.Spectators.Count(s => s.Alive && s.Stance != SpectatorStance.Neutral);
                    int closeSpecs = 0;
                    int hasLosSpecs = 0;
                    foreach (var sp in session.State.Spectators.Spectators)
                    {
                        if (!sp.Alive || sp.Stance == SpectatorStance.Neutral) continue;
                        if (sp.HasTargetLos) hasLosSpecs++;
                        for (int ci = 0; ci < 4; ci++)
                        {
                            var cc = session.State.Contenders[ci];
                            if (!cc.Alive) continue;
                            float dx = sp.X - cc.X, dz = sp.Z - cc.Z;
                            if (dx * dx + dz * dz <= 220f * 220f) { closeSpecs++; break; }
                        }
                    }
                    int knownCount = Enumerable.Range(0, 4).Count(ci => session.State.Spectators.TryGetContenderAwareness(ci, out _, out _, out _, out _));
                    _output.WriteLine($"  t+={session.State.Time - finalStartTime:F1}s alive={aliveC}/4 aliveS={aliveS} known={knownCount} aggro0={session.State.Spectators.GetContenderClearanceAggro(0):F1} cleared={clearedSpecs} close220m={closeSpecs} los={hasLosSpecs} dest={spectatorsDestroyed} reinf={reinforcements}");
                }

                bool anySquad0Alive = false;
                for (int i = 0; i < 4; i++)
                {
                    if (session.State.Contenders[i].Alive)
                    {
                        anySquad0Alive = true;
                        break;
                    }
                }
                if (!anySquad0Alive)
                {
                    squadEliminatedElapsed = session.State.Time - finalStartTime;
                    break;
                }
            }

            int aliveRemaining = Enumerable.Range(0, 4).Count(i => session.State.Contenders[i].Alive);
            _output.WriteLine(
                $"TopSquadHeldOutside(150m, Sion, 4x Anvil Tier3 + PerfectAim): " +
                $"eliminated={(squadEliminatedElapsed.HasValue ? $"{squadEliminatedElapsed.Value:F2}s" : $"NO ({aliveRemaining}/4 alive at {maxMeasureSec}s)")}, " +
                $"spectatorsDestroyed={spectatorsDestroyed}, reinforcements={reinforcements}, worstReinforceTickMs={worstReinforceTickMs:F3}ms");

            Assert.True(squadEliminatedElapsed.HasValue,
                $"Squad of 4 held 150m outside final ring was not eliminated within {maxMeasureSec}s ({aliveRemaining}/4 still alive, specDestroyed={spectatorsDestroyed}, reinforced={reinforcements}).");
            Assert.True(squadEliminatedElapsed.Value <= 90f,
                $"Expected top squad eliminated within 90s target, took {squadEliminatedElapsed.Value:F2}s (specDestroyed={spectatorsDestroyed}, reinforced={reinforcements}).");
        }

        [Fact]
        public void ArenaSession_NoEndOwnerAdded()
        {
            string repoRoot = FindRepoRoot();
            string srcDir = Path.Combine(repoRoot, "src");
            var assignments = new List<string>();
            foreach (string file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
            {
                string[] lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (Regex.IsMatch(lines[i], @"\bPhase\s*=\s*MatchPhase\.Completed\b"))
                    {
                        string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                        assignments.Add($"{rel}:{i + 1}");
                    }
                }
            }
            Assert.NotEmpty(assignments);
            Assert.All(assignments, loc => Assert.StartsWith("src/RustToDust.Core/MatchRules.cs:", loc, StringComparison.Ordinal));

            // Behavioural proof: stepping past BenchClock.MaxSeconds with 2 idle contenders inside safe ring stays Active.
            using var session = new ArenaSession(
                seed: 1001,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                enableCameraDrones: false);

            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new IdleBotBrain());
                var c = session.State.Contenders[i];
                c.RespawnsRemaining = 0;
                if (i < 2)
                {
                    session.SetContenderPose(i, session.State.Spectators.SafeCenterX + (i == 0 ? -10f : 10f), session.State.Spectators.SafeCenterZ, 0f);
                }
                else
                {
                    c.Grid.ApplyReplicatedDamage(0, 0, 0f, 50f, 0f, c.Grid.HitSequence + 1);
                    c.Lifecycle = ContenderLifecycle.Eliminated;
                }
            }

            session.State.Time = BenchClock.MaxSeconds - 2f;
            for (int t = 0; t < 300; t++)
            {
                session.Step();
            }
            Assert.Equal(MatchPhase.Active, session.State.Phase);
        }

        [Fact]
        public void ArenaSession_Reinforce_PerimeterPlacement_Events_AndBalanceTelemetry()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                enableCameraDrones: true);

            session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
            session.State.Spectators.UpdateSafeRadius(session.State.Time);
            var ring = session.State.Spectators;
            for (int i = 0; i < ring.Spectators.Count; i++)
            {
                var sp = ring.Spectators[i];
                (float sx, float sz) = FindPassableAtRadius(
                    session.State,
                    ring.SafeCenterX,
                    ring.SafeCenterZ,
                    ring.SafeRadius + sp.RingOffset,
                    sp.RingAngle,
                    sp.Grid.Spec.Mobility);
                session.SetSpectatorPose(sp.Id, sx, sz, MathF.Atan2(ring.SafeCenterX - sx, ring.SafeCenterZ - sz));
            }

            session.SetBotBrain(0, new IdleBotBrain());
            var c0 = session.State.Contenders[0];
            c0.RespawnsRemaining = 0;
            (float outX, float outZ) = FindPassableAtRadius(
                session.State,
                ring.SafeCenterX,
                ring.SafeCenterZ,
                ring.SafeRadius + 160f,
                0f,
                c0.Grid.Spec.Mobility);
            session.SetContenderPose(0, outX, outZ, 0f);
            session.SetBotBrain(1, new IdleBotBrain());
            session.SetContenderPose(1, ring.SafeCenterX, ring.SafeCenterZ, 0f);
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new IdleBotBrain());
                var other = session.State.Contenders[i];
                other.RespawnsRemaining = 0;
                other.Grid.ApplyReplicatedDamage(0, 0, 0f, 50f, 0f, other.Grid.HitSequence + 1);
                other.Lifecycle = ContenderLifecycle.Eliminated;
            }

            // Destroy slot 0 via ordnance sink so its body is cleanly removed.
            var spec0 = session.State.Spectators.Spectators[0];
            var sink = (IOrdnanceTargetSink)session;
            sink.ApplyDirectHit(
                ArenaSession.SpectatorStableIdBase + (ulong)spec0.Id,
                (spec0.X, spec0.Y, spec0.Z),
                Vector3.UnitZ,
                new Vector3(c0.X, c0.Y, c0.Z),
                WeaponVisualClass.Autocannon,
                "test_shot",
                isAirburst: false,
                damage: 50000f,
                heatTransfer: 0f,
                shooterContender: c0,
                shooterLabel: c0.Name,
                isSpectatorShooter: false,
                shooterEntityId: 0);
            Assert.False(spec0.Alive);

            var acc = new BalanceTelemetryAccumulator(session.State.Contenders, squadSize: 1);
            var stepEvents = new List<ISimEvent>(32);
            session.DrainStepEvents(stepEvents);

            SpectatorReinforcedEvent? reinforcedEv = null;
            for (int t = 0; t < 60 * 45; t++)
            {
                session.Step();
                stepEvents.Clear();
                session.DrainStepEvents(stepEvents);
                acc.RecordTickAndEvents(session.State, stepEvents);
                reinforcedEv ??= stepEvents.OfType<SpectatorReinforcedEvent>().FirstOrDefault();
                if (!c0.Alive && reinforcedEv is not null)
                {
                    break;
                }
            }

            Assert.NotNull(reinforcedEv);
            Assert.Equal(0, reinforcedEv!.SlotIndex);
            Assert.True(reinforcedEv.SpectatorId >= 1056);
            Assert.NotEmpty(reinforcedEv.ModuleIds);
            Assert.False(c0.Alive, "Contender 0 held 160m outside ring should be eliminated within 45s.");

            var reinforcedSpec = session.State.Spectators.Spectators[0];
            Assert.True(reinforcedSpec.Alive);
            Assert.Equal(reinforcedEv.SpectatorId, reinforcedSpec.Id);
            Assert.True(GroundTraversal.IsPassable(session.State, reinforcedSpec.X, reinforcedSpec.Z, reinforcedSpec.Grid.Spec.Mobility));

            float dx0 = reinforcedSpec.X - c0.X;
            float dz0 = reinforcedSpec.Z - c0.Z;
            Assert.True(dx0 * dx0 + dz0 * dz0 >= 79.9f * 79.9f, "Reinforcement must spawn >= 80m from contender.");

            // Verify BalanceTelemetryAccumulator end-to-end populates Reinforcements and SpectatorKillsOutsideRing.
            int count = session.State.Contenders.Count;
            var slotIds = Enumerable.Range(0, count).Select(i => i == 0 ? "idle_stub" : "idle_stub").ToArray();
            var fixture = new MatchFixture(0, ArenaMapKind.Desert, 42, 1, WithDrop: false, slotIds, slotIds);
            var slotResults = new SlotMatchResult[count];
            for (int i = 0; i < count; i++)
            {
                var ci = session.State.Contenders[i];
                slotResults[i] = new SlotMatchResult(
                    SlotId: i,
                    SquadId: (byte)i,
                    BotId: "idle_stub",
                    Place: i == 1 ? 1 : 2,
                    Survived: ci.Alive,
                    ContenderKills: 0,
                    SpectatorKills: 0,
                    DamageDealt: 0f,
                    UpgradesCompleted: 0,
                    SurvivalSec: session.State.Time,
                    DecisionStopwatchTicks: 0L,
                    DecisionCalls: 0,
                    MaxDecisionMs: 0.0,
                    EliminationOrder: i == 1 ? 0 : 1);
            }
            var builtRecord = acc.BuildMatchRecord(
                fixture,
                session.State.Time,
                MatchEndReason.LastStanding,
                slotResults,
                session.State.Contenders,
                runId: "cut33e-test",
                suite: "test",
                mode: "ffa",
                timestampUtc: "20261211_000000");
            Assert.Equal(2, builtRecord.SchemaVersion);
            Assert.True(builtRecord.Reinforcements >= 1, $"Expected Reinforcements >= 1, got {builtRecord.Reinforcements}");
            Assert.True(builtRecord.SpectatorKillsOutsideRing >= 1, $"Expected SpectatorKillsOutsideRing >= 1, got {builtRecord.SpectatorKillsOutsideRing}");

            // Check BalanceRecord v2 backwards compatibility when new fields are absent.
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_cut33e_bal_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string path = Path.Combine(tempDir, "bal.ndjson");
                string oldV2Line = """
                {"schemaVersion":2,"timestampUtc":"20261211_000000","runId":"r1","suite":"dev","mode":"ffa","mapKind":"Desert","seed":1001,"squadSize":1,"withDrop":false,"durationSec":180.0,"timedOut":false,"endReason":"LastStanding","aliveAtEnd":1,"contenders":[]}
                """;
                File.WriteAllText(path, oldV2Line.Trim() + Environment.NewLine, new UTF8Encoding(false));
                var read = BalanceTelemetryStore.ReadRecords(path);
                Assert.Single(read);
                Assert.Equal(0, read[0].Reinforcements);
                Assert.Equal(0, read[0].SpectatorKillsOutsideRing);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ArenaSession_SionTickAndReinforceSpawnBudget()
        {
            using var session = new ArenaSession(
                seed: 2129,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                startInLobby: false,
                enableCameraDrones: true,
                enableBackgroundCollisionWarm: false);

            var ring = session.State.Spectators;
            await session.TileSync.WarmIntactCollisionAsync(
                session.State.SionCity!.Catalog,
                session.State.SionMap!.Streets,
                ring.SafeCenterX,
                ring.SafeCenterZ,
                maxWorkers: 2);

            session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
            ring.UpdateSafeRadius(session.State.Time);

            for (int i = 0; i < ring.Spectators.Count; i++)
            {
                var sp = ring.Spectators[i];
                (float sx, float sz) = FindPassableAtRadius(
                    session.State,
                    ring.SafeCenterX,
                    ring.SafeCenterZ,
                    ring.SafeRadius + sp.RingOffset,
                    sp.RingAngle,
                    sp.Grid.Spec.Mobility);
                session.SetSpectatorPose(sp.Id, sx, sz, MathF.Atan2(ring.SafeCenterX - sx, ring.SafeCenterZ - sz));
            }

            // Place contender 0 outside final ring with thermal-controlled hold brain and kill contenders 2..11.
            session.SetBotBrain(0, new PerfectAimHoldPositionBrain());
            var c0 = session.State.Contenders[0];
            c0.RespawnsRemaining = 0;
            c0.Grid.SwapChassis(Catalog.Anvil);
            EquipTopTierGear(c0.Grid, seed: 9100UL);
            (float px, float pz) = FindPassableAtRadius(
                session.State,
                ring.SafeCenterX,
                ring.SafeCenterZ,
                ring.SafeRadius + 150f,
                0.35f,
                Catalog.Anvil.Mobility);
            session.SetContenderPose(0, px, pz, MathF.Atan2(ring.SafeCenterX - px, ring.SafeCenterZ - pz));
            await session.TileSync.WarmIntactCollisionAsync(
                session.State.SionCity!.Catalog,
                session.State.SionMap!.Streets,
                px,
                pz,
                maxWorkers: 2);

            session.SetBotBrain(1, new IdleBotBrain());
            session.State.Contenders[1].RespawnsRemaining = 0;
            session.SetContenderPose(1, ring.SafeCenterX, ring.SafeCenterZ, 0f);
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new IdleBotBrain());
                var other = session.State.Contenders[i];
                other.RespawnsRemaining = 0;
                other.Grid.ApplyReplicatedDamage(0, 0, 0f, 50f, 0f, other.Grid.HitSequence + 1);
                other.Lifecycle = ContenderLifecycle.Eliminated;
            }

            // Destroy 6 spectator slots via ordnance sink so reinforcement spawns are triggered cleanly.
            var sink = (IOrdnanceTargetSink)session;
            for (int s = 0; s < 6; s++)
            {
                var sp = ring.Spectators[s];
                sink.ApplyDirectHit(
                    ArenaSession.SpectatorStableIdBase + (ulong)sp.Id,
                    (sp.X, sp.Y, sp.Z),
                    Vector3.UnitZ,
                    new Vector3(c0.X, c0.Y, c0.Z),
                    WeaponVisualClass.Autocannon,
                    "budget_probe",
                    isAirburst: false,
                    damage: 50000f,
                    heatTransfer: 0f,
                    shooterContender: c0,
                    shooterLabel: c0.Name,
                    isSpectatorShooter: false,
                    shooterEntityId: 0);
            }

            const int ticks = 60 * 12;
            var tickMsList = new List<double>(ticks);
            var ringMsList = new List<double>(ticks);
            var aiMsList = new List<double>(ticks);
            double worstReinforceRingMs = 0.0;
            double worstReinforceTickMs = 0.0;
            int reinforcements = 0;
            var events = new List<ISimEvent>(32);

            bool prevPerf = ArenaSession.PerfEnabled;
            ArenaSession.PerfEnabled = true;
            try
            {
                // Warm 5 ticks first so one-time JIT/setup noise does not skew percentiles.
                for (int w = 0; w < 5; w++)
                {
                    session.Step();
                    events.Clear();
                    session.DrainStepEvents(events);
                    for (int e = 0; e < events.Count; e++)
                    {
                        if (events[e] is SpectatorReinforcedEvent) reinforcements++;
                    }
                }

                for (int t = 0; t < ticks; t++)
                {
                    double r0 = ArenaSession.PerfRingMs;
                    double a0 = ArenaSession.PerfAiMs;
                    long ts0 = Stopwatch.GetTimestamp();
                    session.Step();
                    long ts1 = Stopwatch.GetTimestamp();
                    double tickMs = (ts1 - ts0) * 1000.0 / Stopwatch.Frequency;
                    double ringMs = ArenaSession.PerfRingMs - r0;
                    double aiMs = ArenaSession.PerfAiMs - a0;

                    tickMsList.Add(tickMs);
                    ringMsList.Add(ringMs);
                    aiMsList.Add(aiMs);

                    events.Clear();
                    session.DrainStepEvents(events);
                    int tickReinforced = 0;
                    for (int e = 0; e < events.Count; e++)
                    {
                        if (events[e] is SpectatorReinforcedEvent)
                        {
                            tickReinforced++;
                            reinforcements++;
                        }
                    }
                    if (tickReinforced > 0)
                    {
                        if (ringMs > worstReinforceRingMs) worstReinforceRingMs = ringMs;
                        if (tickMs > worstReinforceTickMs) worstReinforceTickMs = tickMs;
                    }
                    if (session.State.Phase != MatchPhase.Active)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ArenaSession.PerfEnabled = prevPerf;
            }

            tickMsList.Sort();
            ringMsList.Sort();
            aiMsList.Sort();
            double p50 = tickMsList[tickMsList.Count / 2];
            double p95 = tickMsList[(int)((tickMsList.Count - 1) * 0.95)];
            double ringMean = ringMsList.Average();
            double aiMean = aiMsList.Average();

            _output.WriteLine(
                $"SionReinforceBudget(seed=2129): ticks={tickMsList.Count}, reinforcements={reinforcements}, " +
                $"SerialTick_p50={p50:0.000}ms, SerialTick_p95={p95:0.000}ms, " +
                $"PerfRingMs_avg={ringMean:0.000}ms, PerfAiMs_avg={aiMean:0.000}ms, " +
                $"worstReinforceRingMs={worstReinforceRingMs:0.000}ms, worstReinforceTickMs={worstReinforceTickMs:0.000}ms");

            Assert.True(reinforcements >= 3, $"Expected >= 3 reinforcements, got {reinforcements}");
            Assert.True(worstReinforceRingMs < 10.0, $"Expected worstReinforceRingMs < 10.0ms, got {worstReinforceRingMs:0.000}ms");
        }

        private static (float X, float Z) FindPassableAtRadius(
            MatchState state,
            float cx,
            float cz,
            float radius,
            float startAngle,
            MobilityKind mobility)
        {
            for (int i = 0; i < 72; i++)
            {
                float ang = startAngle + i * (MathF.Tau / 72f);
                float x = cx + MathF.Cos(ang) * radius;
                float z = cz + MathF.Sin(ang) * radius;
                if (GroundTraversal.IsPassable(state, x, z, mobility))
                {
                    return (x, z);
                }
            }
            return (cx + MathF.Cos(startAngle) * radius, cz + MathF.Sin(startAngle) * radius);
        }

        private static void EquipTopTierGear(ChassisGrid grid, ulong seed)
        {
            int wpnIdx = 0;
            foreach (var hp in grid.Spec.Hardpoints)
            {
                switch (hp.Kind)
                {
                    case HardpointKind.Engine:
                        grid.TryMount(Catalog.NobleCore, hp.Id);
                        break;
                    case HardpointKind.Radiator:
                        grid.TryMount(Catalog.GoldRadiator, hp.Id);
                        break;
                    case HardpointKind.Armor:
                        grid.TryMount(Catalog.GildedPlate, hp.Id);
                        break;
                    case HardpointKind.Weapon:
                        var mfg = (wpnIdx % 2 == 0) ? ManufacturerId.ThalassanForge : ManufacturerId.AuralianOptics;
                        var mod = ProceduralWeaponGenerator.RollForManufacturer(mfg, tier: 3, seed + (ulong)wpnIdx).Module;
                        if (!grid.TryMount(mod, hp.Id))
                        {
                            grid.TryMount(Catalog.GildedLance, hp.Id);
                        }
                        wpnIdx++;
                        break;
                }
            }
            WeaponGroupRules.GenerateWeaponGroups(grid);
        }

        private static string FindRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "RustToDust.slnx")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate RustToDust.sln from test base directory.");
        }
    }
}
