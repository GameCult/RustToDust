using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;
using Ymir.Box3D;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class MechWeightAndHysteresisTests
    {
        private readonly ITestOutputHelper _output;

        public MechWeightAndHysteresisTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static ArenaSession CreateIsolatedSession(ChassisSpec spec, bool slot0Human = true)
        {
            var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: slot0Human, skipInitialDrop: true);
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, 500f + i * 18f, 500f, 0f);
            }
            var c0 = session.State.Contenders[0];
            session.SetContenderPose(0, 0f, -60f, 0f);
            if (!string.Equals(c0.Grid.Spec.Id, spec.Id, StringComparison.Ordinal))
            {
                session.State.SpawnChassisDrop(0f, -60f, spec);
                Assert.True(session.TrySwapNearbyChassis(0), $"Failed to swap slot 0 to {spec.Id}");
            }
            if (spec.IsVtol)
            {
                session.SetContenderPose(0, 0f, 0f, 0f, vtolHoverAgl: 14f);
            }
            else
            {
                session.SetContenderPose(0, 0f, -60f, 0f);
            }
            PinEngineWarm(c0.Grid);
            return session;
        }

        private static void PinEngineWarm(ChassisGrid grid)
        {
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                var mod = grid.Mounted[i];
                if (mod.Spec.Kind != HardpointKind.Engine) continue;
                var hp = grid.FindHardpoint(mod.HardpointId);
                if (hp is null) continue;
                float optimal = mod.Spec.OptimalTemp;
                for (int dy = 0; dy < hp.Height; dy++)
                {
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        if (grid.Spec.IsActive(hp.X + dx, hp.Y + dy))
                        {
                            grid.Temperature[hp.X + dx, hp.Y + dy] = optimal;
                        }
                    }
                }
            }
        }

        private static bool PumpUntil(ServerMatchHost host, RemoteArenaSession client, Func<bool> predicate, ref long nowMs, int timeoutMs)
        {
            int maxSteps = Math.Max(1, timeoutMs / 8);
            for (int i = 0; i < maxSteps; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1.0 / 60.0, 1f);
                if (predicate()) return true;
                Thread.Sleep(1);
            }
            return predicate();
        }

        private static void StepLockstepTick(
            ServerMatchHost host,
            RemoteArenaSession client,
            ref long nowMs,
            bool hasInput,
            Func<uint>? getInterceptedCoreSimTick = null)
        {
            long nextNowMs = nowMs + 16;
            if (hasInput)
            {
                // Poll host incoming datagrams until this tick's ClientInputPacket arrives from the
                // client Tokio worker (bounded at 100ms), eliminating fixed-sleep scheduling races.
                uint expectedInputSeq = client.LastSubmittedInputSeq;
                int contenderId = client.LocalContenderId;
                long inputDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 100L) / 1000L;
                while (!host.PollIncomingAndHasInputSeq(nextNowMs, contenderId, expectedInputSeq) &&
                       Stopwatch.GetTimestamp() < inputDeadline)
                {
                    Thread.Sleep(1);
                }
            }

            uint prevSnapshotSeq = client.LastSnapshotSeq;
            nowMs = nextNowMs;
            host.StepOnce(nowMs);

            if ((host.SimTick & 1u) == 0u)
            {
                // Host emits CorePvs at 30 Hz (even SimTicks). Poll PumpNetwork until this tick's snapshot
                // reaches the client (applied directly or intercepted by a test drop filter), bounded at 100ms.
                uint expectedSimTick = host.SimTick;
                long deadlineTicks = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 100L) / 1000L;
                while (true)
                {
                    client.PumpNetwork();
                    bool arrived = getInterceptedCoreSimTick is not null
                        ? getInterceptedCoreSimTick() >= expectedSimTick
                        : client.LastSnapshotSeq != prevSnapshotSeq;
                    if (arrived || Stopwatch.GetTimestamp() >= deadlineTicks)
                    {
                        break;
                    }
                    Thread.Sleep(1);
                }
            }

            client.BeginRenderFrame(1.0 / 60.0, 1f);
        }

        private sealed class ScriptedParityBotBrain : IBotBrain
        {
            private readonly Func<int, ContenderState, BotDecision> _script;
            private int _tick;

            public ScriptedParityBotBrain(Func<int, ContenderState, BotDecision> script)
            {
                _script = script;
            }

            public string Id => "test.parity.scripted";

            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
            {
                _tick = 0;
            }

            public BotDecision Decide(in BotObservation obs)
            {
                // Unused in direct drive when overridden via DecideForTick; use observation coordinates.
                var decision = _script(_tick, null!);
                _tick++;
                return decision;
            }
        }

        [Fact]
        public void ReversalCommitment_AndStrideCoupling_AcrossWalkersAndGroundDrive()
        {
            var walkerSpecs = new[] { Catalog.Kestrel, Catalog.Spectre, Catalog.Paladin };
            var walkerRevTimes = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            foreach (var spec in walkerSpecs)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                var ws = session.GetWalkerState(true, c.Id);
                Assert.NotNull(ws);

                // Phase 1: Accelerate forward for 3.5 s (210 ticks) to steady cruise & measure stride period
                bool prevLeg0Planted = ws!.Planted[0];
                var leg0PlantTimes = new List<float>();
                float t90Fwd = -1f;
                float targetFwd90 = spec.MaxSpeed * 0.90f;

                for (int t = 0; t < 210; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1f,
                        Steer: 0f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    if (t90Fwd < 0f && c.VelZ >= targetFwd90)
                    {
                        t90Fwd = (t + 1) * ArenaSession.FixedDt;
                    }

                    bool curPlanted = ws.Planted[0];
                    if (t >= 90 && !prevLeg0Planted && curPlanted)
                    {
                        leg0PlantTimes.Add((t + 1) * ArenaSession.FixedDt);
                    }
                    prevLeg0Planted = curPlanted;
                }

                float vSteady = c.VelZ;
                Assert.True(vSteady >= spec.MaxSpeed * 0.92f, $"{spec.Id}: failed to reach cruise ({vSteady:F2} vs {spec.MaxSpeed:F2})");
                Assert.True(leg0PlantTimes.Count >= 2, $"{spec.Id}: expected >= 2 stride plant edges during cruise, got {leg0PlantTimes.Count}");

                float strideSum = 0f;
                for (int i = 1; i < leg0PlantTimes.Count; i++)
                {
                    strideSum += leg0PlantTimes[i] - leg0PlantTimes[i - 1];
                }
                float stride2x = strideSum / (leg0PlantTimes.Count - 1);

                // Phase 2: Slam full reverse Throttle = -1.0 and measure t0_rev, t90_rev, and physical stance support
                float t0Rev = -1f;
                float t90Rev = -1f;
                int groundedFloatTicks = 0;
                int minPlantedReq = ws.Geom.LegCount == 2 ? 1 : 2;
                float targetRev90 = -0.90f * vSteady;

                for (int t = 0; t < 300; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: -1f,
                        Steer: 0f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    if (ws.Grounded)
                    {
                        int planted = 0;
                        for (int i = 0; i < ws.Geom.LegCount; i++)
                        {
                            if (ws.Planted[i] && !ws.IsSwinging[i]) planted++;
                        }
                        if (planted < minPlantedReq) groundedFloatTicks++;
                    }
                    if (t0Rev < 0f && c.VelZ <= 0.05f)
                    {
                        t0Rev = (t + 1) * ArenaSession.FixedDt;
                    }
                    if (t90Rev < 0f && c.VelZ <= targetRev90)
                    {
                        t90Rev = (t + 1) * ArenaSession.FixedDt;
                        break;
                    }
                }

                Assert.Equal(0, groundedFloatTicks);
                Assert.True(t0Rev >= 0.20f, $"{spec.Id}: expected finite physical deceleration window t0_rev={t0Rev:F3}s >= 0.20s");
                Assert.True(t90Rev > 0f, $"{spec.Id}: did not reach -90% steady speed in 5.0 s");
                float revToStrideRatio = t90Rev / stride2x;
                walkerRevTimes[spec.Id] = t90Rev;

                _output.WriteLine(
                    $"[Walker Reversal] {spec.Id,-10} vSteady={vSteady:F2}m/s t90_fwd={t90Fwd:F3}s t0_rev={t0Rev:F3}s " +
                    $"t90_rev={t90Rev:F3}s stride2x={stride2x:F3}s ratio={revToStrideRatio:F2}x");

                Assert.True(revToStrideRatio >= 1.50f,
                    $"{spec.Id}: t90_rev/stride2x = {revToStrideRatio:F2}x < 1.50x");
            }

            Assert.True(walkerRevTimes["kestrel"] >= 0.85f, $"Kestrel t90_rev={walkerRevTimes["kestrel"]:F3}s < 0.85s");
            Assert.True(walkerRevTimes["spectre"] >= 1.25f, $"Spectre t90_rev={walkerRevTimes["spectre"]:F3}s < 1.25s");
            Assert.True(walkerRevTimes["paladin"] >= 1.65f, $"Paladin t90_rev={walkerRevTimes["paladin"]:F3}s < 1.65s");
            Assert.True(walkerRevTimes["paladin"] > walkerRevTimes["spectre"] && walkerRevTimes["spectre"] > walkerRevTimes["kestrel"],
                $"Expected Paladin ({walkerRevTimes["paladin"]:F3}s) > Spectre ({walkerRevTimes["spectre"]:F3}s) > Kestrel ({walkerRevTimes["kestrel"]:F3}s)");

            // Ground vehicles (Wheeled Jackal & Tracked Anvil)
            foreach (var spec in new[] { Catalog.Jackal, Catalog.Anvil })
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];

                for (int t = 0; t < 210; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1f,
                        Steer: 0f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();
                }

                float vSteady = c.VelZ;
                Assert.True(vSteady >= spec.MaxSpeed * 0.65f, $"{spec.Id}: failed forward cruise ({vSteady:F2}m/s)");

                bool sawClutchDwell = false;
                float t0Rev = -1f;
                float t90Rev = -1f;
                float targetRev90 = -0.90f * vSteady;

                for (int t = 0; t < 420; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: -1f,
                        Steer: 0f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    if (c.DriveReversalHoldTimer > 0f)
                    {
                        sawClutchDwell = true;
                    }
                    if (t0Rev < 0f && c.VelZ <= 0.05f)
                    {
                        t0Rev = (t + 1) * ArenaSession.FixedDt;
                    }
                    if (t90Rev < 0f && c.VelZ <= targetRev90)
                    {
                        t90Rev = (t + 1) * ArenaSession.FixedDt;
                        break;
                    }
                }

                _output.WriteLine(
                    $"[Ground Reversal] {spec.Id,-10} vSteady={vSteady:F2}m/s t0_rev={t0Rev:F3}s t90_rev={t90Rev:F3}s clutchDwell={sawClutchDwell}");

                Assert.True(sawClutchDwell, $"{spec.Id}: expected explicit clutch dwell DriveReversalHoldTimer > 0");
                Assert.True(t90Rev >= 3.0f, $"{spec.Id}: expected reversal completion >= 3.0s, got {t90Rev:F3}s");
            }
        }

        [Fact]
        public void ZeroSingleTickYawSnap_MassOrderedAcrossAllFourMobilities()
        {
            var cases = new (ChassisSpec Spec, float MaxTickDeltaOmega, float MinYawRevSec)[]
            {
                (Catalog.Kestrel, 0.65f, 0.30f),
                (Catalog.Spectre, 0.40f, 0.42f),
                (Catalog.Paladin, 0.22f, 0.65f),
                (Catalog.Ferret,  0.55f, 0.30f),
                (Catalog.Anvil,   0.22f, 0.70f),
            };

            var yawRevSecById = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            foreach (var (spec, maxTickDelta, minYawRevSec) in cases)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                int lane = session.GetContenderBody(c.Id)!.Value.Lane;

                // Spin +1.0 steer for 1.5 s (90 ticks)
                float prevOmega = session.World.View.AngularVelocityY[lane];
                float maxObservedDelta = 0f;
                for (int t = 0; t < 90; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 0f,
                        Steer: 1f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    float curOmega = session.World.View.AngularVelocityY[lane];
                    float dOmega = MathF.Abs(curOmega - prevOmega);
                    if (dOmega > maxObservedDelta) maxObservedDelta = dOmega;
                    prevOmega = curOmega;
                }

                float spinOmegaStart = prevOmega;
                Assert.True(spinOmegaStart < -1.0f, $"{spec.Id}: failed to reach negative angular velocity for Steer=+1 ({spinOmegaStart:F2})");
                float targetRevOmega = 0.90f * MathF.Abs(spinOmegaStart);

                // Flip Steer = -1.0 for 1.5 s (90 ticks)
                float yaw0Sec = -1f;
                float yaw90Sec = -1f;
                float flipTick0Delta = 0f;

                for (int t = 0; t < 90; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 0f,
                        Steer: -1f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    float curOmega = session.World.View.AngularVelocityY[lane];
                    float dOmega = MathF.Abs(curOmega - prevOmega);
                    if (t == 0) flipTick0Delta = dOmega;
                    if (dOmega > maxObservedDelta) maxObservedDelta = dOmega;
                    prevOmega = curOmega;

                    if (yaw0Sec < 0f && curOmega >= 0f)
                    {
                        yaw0Sec = (t + 1) * ArenaSession.FixedDt;
                    }
                    if (yaw90Sec < 0f && curOmega >= targetRevOmega)
                    {
                        yaw90Sec = (t + 1) * ArenaSession.FixedDt;
                    }
                }

                yawRevSecById[spec.Id] = yaw90Sec;
                _output.WriteLine(
                    $"[Yaw Inertia] {spec.Id,-10} ({spec.Mobility,-7}, {spec.MassKg,4:F0}kg) startOmega={spinOmegaStart:F2} " +
                    $"yaw0={yaw0Sec:F3}s yaw90={yaw90Sec:F3}s tick0Delta={flipTick0Delta:F3} maxDelta={maxObservedDelta:F3} (cap={maxTickDelta:F2})");

                Assert.True(maxObservedDelta <= maxTickDelta,
                    $"{spec.Id}: per-tick angular velocity jump {maxObservedDelta:F3} rad/s > {maxTickDelta:F2} rad/s");
                Assert.True(yaw90Sec >= minYawRevSec,
                    $"{spec.Id}: yaw reversal time {yaw90Sec:F3}s < {minYawRevSec:F2}s");
            }

            // VTOLs: A/D Steer=+-1 holds zero yaw under fixed forward AimWorld, while AimWorld +-90 deg reversals obey snap caps and mass ordering.
            var vtolCases = new (ChassisSpec Spec, float MaxTickDeltaOmega, float MinYawRevSec)[]
            {
                (Catalog.Hornet, 0.65f, 0.20f),
                (Catalog.Condor, 0.40f, 0.30f),
            };
            foreach (var (spec, maxTickDelta, minYawRevSec) in vtolCases)
            {
                // 1. Verify Steer=+-1 produces zero yaw when AimWorld is fixed forward along hull nose
                using (var strafeSession = CreateIsolatedSession(spec))
                {
                    var cs = strafeSession.State.Contenders[0];
                    int sLane = strafeSession.GetContenderBody(cs.Id)!.Value.Lane;
                    for (int t = 0; t < 30; t++)
                    {
                        PinEngineWarm(cs.Grid);
                        float steer = t < 15 ? 1f : -1f;
                        strafeSession.SetHumanInput(0, new PlayerInput(
                            Throttle: 0f,
                            Steer: steer,
                            AimWorldX: cs.X,
                            AimWorldZ: cs.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: false));
                        strafeSession.Step();
                        Assert.True(MathF.Abs(cs.Yaw) < 0.02f,
                            $"{spec.Id}: Steer={steer} with fixed forward AimWorld drifted yaw to {cs.Yaw:F4} rad");
                        Assert.True(MathF.Abs(strafeSession.World.View.AngularVelocityY[sLane]) < 0.03f,
                            $"{spec.Id}: Steer={steer} with fixed forward AimWorld spun angVelY={strafeSession.World.View.AngularVelocityY[sLane]:F4}");
                    }
                }

                // 2. AimWorld +-90 deg yaw reversal inertia and zero single-tick snap
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                int lane = session.GetContenderBody(c.Id)!.Value.Lane;
                float prevOmega = session.World.View.AngularVelocityY[lane];
                float maxObservedDelta = 0f;

                for (int t = 0; t < 45; t++)
                {
                    PinEngineWarm(c.Grid);
                    float aimYaw = c.Yaw - MathF.PI * 0.5f;
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 0f,
                        Steer: 0f,
                        AimWorldX: c.X + MathF.Sin(aimYaw) * 100f,
                        AimWorldZ: c.Z + MathF.Cos(aimYaw) * 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    float curOmega = session.World.View.AngularVelocityY[lane];
                    float dOmega = MathF.Abs(curOmega - prevOmega);
                    if (dOmega > maxObservedDelta) maxObservedDelta = dOmega;
                    prevOmega = curOmega;
                }

                float spinOmegaStart = prevOmega;
                Assert.True(spinOmegaStart < -1.0f, $"{spec.Id}: failed to reach negative angular velocity for -90 deg AimWorld ({spinOmegaStart:F2})");
                float targetRevOmega = 0.90f * MathF.Abs(spinOmegaStart);

                float yaw0Sec = -1f;
                float yaw90Sec = -1f;
                float flipTick0Delta = 0f;
                for (int t = 0; t < 90; t++)
                {
                    PinEngineWarm(c.Grid);
                    float aimYaw = c.Yaw + MathF.PI * 0.5f;
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 0f,
                        Steer: 0f,
                        AimWorldX: c.X + MathF.Sin(aimYaw) * 100f,
                        AimWorldZ: c.Z + MathF.Cos(aimYaw) * 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    float curOmega = session.World.View.AngularVelocityY[lane];
                    float dOmega = MathF.Abs(curOmega - prevOmega);
                    if (t == 0) flipTick0Delta = dOmega;
                    if (dOmega > maxObservedDelta) maxObservedDelta = dOmega;
                    prevOmega = curOmega;

                    if (yaw0Sec < 0f && curOmega >= 0f)
                    {
                        yaw0Sec = (t + 1) * ArenaSession.FixedDt;
                    }
                    if (yaw90Sec < 0f && curOmega >= targetRevOmega)
                    {
                        yaw90Sec = (t + 1) * ArenaSession.FixedDt;
                    }
                }

                yawRevSecById[spec.Id] = yaw90Sec;
                _output.WriteLine(
                    $"[VTOL AimYaw Inertia] {spec.Id,-10} ({spec.MassKg,4:F0}kg) startOmega={spinOmegaStart:F2} " +
                    $"yaw0={yaw0Sec:F3}s yaw90={yaw90Sec:F3}s tick0Delta={flipTick0Delta:F3} maxDelta={maxObservedDelta:F3} (cap={maxTickDelta:F2})");

                Assert.True(maxObservedDelta <= maxTickDelta,
                    $"{spec.Id}: per-tick angular velocity jump {maxObservedDelta:F3} rad/s > {maxTickDelta:F2} rad/s");
                Assert.True(yaw90Sec >= minYawRevSec,
                    $"{spec.Id}: AimWorld yaw reversal time {yaw90Sec:F3}s < {minYawRevSec:F2}s");
            }

            Assert.True(yawRevSecById["paladin"] > yawRevSecById["spectre"] && yawRevSecById["spectre"] > yawRevSecById["kestrel"],
                $"Walkers must be mass-ordered: Paladin={yawRevSecById["paladin"]:F3}s > Spectre={yawRevSecById["spectre"]:F3}s > Kestrel={yawRevSecById["kestrel"]:F3}s");
            Assert.True(yawRevSecById["anvil"] > yawRevSecById["ferret"],
                $"Tracked must be mass-ordered: Anvil={yawRevSecById["anvil"]:F3}s > Ferret={yawRevSecById["ferret"]:F3}s");
            Assert.True(yawRevSecById["condor"] > yawRevSecById["hornet"],
                $"VTOL must be mass-ordered: Condor={yawRevSecById["condor"]:F3}s > Hornet={yawRevSecById["hornet"]:F3}s");
        }

        [Fact]
        public void WheeledAckermann_ZeroPivotAtRest_NonzeroTurningRadius_AndReverseInversion()
        {
            var specs = new[] { Catalog.Jackal, Catalog.Mule, Catalog.Mammoth };
            var measuredRadiusById = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            foreach (var spec in specs)
            {
                // 1. Zero pivot at rest (Throttle = 0, Steer = +-1)
                using (var session = CreateIsolatedSession(spec))
                {
                    var c = session.State.Contenders[0];
                    int lane = session.GetContenderBody(c.Id)!.Value.Lane;
                    float startYaw = c.Yaw;
                    float maxAbsOmega = 0f;

                    for (int t = 0; t < 45; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: 0f,
                            Steer: t < 25 ? 1f : -1f,
                            AimWorldX: c.X,
                            AimWorldZ: c.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: false));
                        session.Step();
                        maxAbsOmega = MathF.Max(maxAbsOmega, MathF.Abs(session.World.View.AngularVelocityY[lane]));
                    }

                    float yawDelta = MathF.Abs(MatchRules.NormalizeAngle(c.Yaw - startYaw));
                    _output.WriteLine($"[Ackermann Rest] {spec.Id,-8} maxOmega={maxAbsOmega:F4} rad/s yawDelta={yawDelta:F4} rad");
                    Assert.True(maxAbsOmega < 0.05f, $"{spec.Id}: wheeled must not pivot at rest (maxOmega={maxAbsOmega:F4})");
                    Assert.True(yawDelta < 0.03f, $"{spec.Id}: wheeled yaw drifted at rest (yawDelta={yawDelta:F4})");
                }

                // 2. Nonzero turning radius matching L / tan(deltaMax)
                float expectedRMin = MatchRules.GetWheeledMinTurningRadiusM(spec);
                float fwdOmegaAtSteerPos1;
                using (var session = CreateIsolatedSession(spec))
                {
                    var c = session.State.Contenders[0];
                    int lane = session.GetContenderBody(c.Id)!.Value.Lane;
                    float rSum = 0f;
                    int rSamples = 0;
                    float omegaSum = 0f;

                    for (int t = 0; t < 180; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: 0.22f,
                            Steer: 1f,
                            AimWorldX: c.X,
                            AimWorldZ: c.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: false));
                        session.Step();

                        if (t >= 120)
                        {
                            float spd = c.Speed;
                            float omega = session.World.View.AngularVelocityY[lane];
                            if (spd > 1.0f && MathF.Abs(omega) > 0.1f)
                            {
                                rSum += spd / MathF.Abs(omega);
                                omegaSum += omega;
                                rSamples++;
                            }
                        }
                    }

                    Assert.True(rSamples >= 30, $"{spec.Id}: insufficient steady turning samples ({rSamples})");
                    float measuredR = rSum / rSamples;
                    fwdOmegaAtSteerPos1 = omegaSum / rSamples;
                    measuredRadiusById[spec.Id] = measuredR;

                    _output.WriteLine(
                        $"[Ackermann Radius] {spec.Id,-8} R_measured={measuredR:F2}m vs R_min={expectedRMin:F2}m, omega={fwdOmegaAtSteerPos1:F3} rad/s");
                    Assert.True(fwdOmegaAtSteerPos1 < -0.35f, $"{spec.Id}: expected negative yaw rate for fwd Steer=+1, got {fwdOmegaAtSteerPos1:F3}");
                    Assert.InRange(measuredR, expectedRMin * 0.80f, expectedRMin * 1.35f);
                }

                // 3. Reverse steering inversion (Throttle = -0.35, Steer = +1 => positive angVel.Y)
                using (var session = CreateIsolatedSession(spec))
                {
                    var c = session.State.Contenders[0];
                    int lane = session.GetContenderBody(c.Id)!.Value.Lane;
                    float revOmegaSum = 0f;
                    int revSamples = 0;

                    for (int t = 0; t < 180; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: -0.35f,
                            Steer: 1f,
                            AimWorldX: c.X,
                            AimWorldZ: c.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: false));
                        session.Step();

                        if (t >= 120)
                        {
                            revOmegaSum += session.World.View.AngularVelocityY[lane];
                            revSamples++;
                        }
                    }

                    float revOmega = revOmegaSum / Math.Max(1, revSamples);
                    _output.WriteLine($"[Ackermann Reverse] {spec.Id,-8} fwdOmega={fwdOmegaAtSteerPos1:F3} revOmega={revOmega:F3}");
                    Assert.True(revOmega > 0.25f, $"{spec.Id}: expected positive yaw rate when reversing with Steer=+1, got {revOmega:F3}");
                }
            }

            Assert.True(
                measuredRadiusById["mammoth"] > measuredRadiusById["mule"] &&
                measuredRadiusById["mule"] > measuredRadiusById["jackal"],
                $"Expected turning radii ordered mammoth > mule > jackal, got mammoth={measuredRadiusById["mammoth"]:F2}m, mule={measuredRadiusById["mule"]:F2}m, jackal={measuredRadiusById["jackal"]:F2}m");
        }

        [Fact]
        public void WheeledJackal_EmpoweringHandbrakeDrift_PreservesMomentum_WhipsTighter_AndSnapsTractionOnRelease()
        {
            float RunStraightBrakeSpeedAfter24Ticks()
            {
                using var session = CreateIsolatedSession(Catalog.Jackal);
                var c = session.State.Contenders[0];
                for (int t = 0; t < 120; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false));
                    session.Step();
                }
                for (int t = 0; t < 24; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, c.X, c.Z + 100f, false, false, Brake: true));
                    session.Step();
                }
                return c.Speed;
            }

            (float yawDelta, float peakOmega) RunAckermannTurn24Ticks()
            {
                using var session = CreateIsolatedSession(Catalog.Jackal);
                var c = session.State.Contenders[0];
                int lane = session.GetContenderBody(c.Id)!.Value.Lane;
                for (int t = 0; t < 120; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false));
                    session.Step();
                }
                float startYaw = c.Yaw;
                float peak = 0f;
                for (int t = 0; t < 24; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(1f, 1f, c.X, c.Z + 100f, false, false, Brake: false));
                    session.Step();
                    peak = MathF.Max(peak, MathF.Abs(session.World.View.AngularVelocityY[lane]));
                }
                return (MathF.Abs(MatchRules.NormalizeAngle(c.Yaw - startYaw)), peak);
            }

            float straightBrakeSpeed = RunStraightBrakeSpeedAfter24Ticks();
            var (ackYawDelta, ackPeakOmega) = RunAckermannTurn24Ticks();

            using var driftSession = CreateIsolatedSession(Catalog.Jackal);
            var dc = driftSession.State.Contenders[0];
            int dLane = driftSession.GetContenderBody(dc.Id)!.Value.Lane;
            for (int t = 0; t < 120; t++)
            {
                PinEngineWarm(dc.Grid);
                driftSession.SetHumanInput(0, new PlayerInput(1f, 0f, dc.X, dc.Z + 100f, false, false, false));
                driftSession.Step();
            }

            float entrySpeed = dc.Speed;
            float driftStartYaw = dc.Yaw;
            float driftPeakOmega = 0f;
            float peakLateralSpeed = 0f;
            for (int t = 0; t < 24; t++)
            {
                PinEngineWarm(dc.Grid);
                driftSession.SetHumanInput(0, new PlayerInput(1f, 1f, dc.X, dc.Z + 100f, false, false, Brake: true));
                driftSession.Step();
                driftPeakOmega = MathF.Max(driftPeakOmega, MathF.Abs(driftSession.World.View.AngularVelocityY[dLane]));
                float fwdX = MathF.Sin(dc.Yaw);
                float fwdZ = MathF.Cos(dc.Yaw);
                float lat = MathF.Abs(dc.VelX * (-fwdZ) + dc.VelZ * fwdX);
                peakLateralSpeed = MathF.Max(peakLateralSpeed, lat);
            }

            float driftEndSpeed = dc.Speed;
            float driftYawDelta = MathF.Abs(MatchRules.NormalizeAngle(dc.Yaw - driftStartYaw));

            // Release Shift and steer straight -> forward traction snaps cleanly along new heading
            for (int t = 0; t < 20; t++)
            {
                PinEngineWarm(dc.Grid);
                driftSession.SetHumanInput(0, new PlayerInput(1f, 0f, dc.X, dc.Z + 100f, false, false, Brake: false));
                driftSession.Step();
            }
            float postFwdX = MathF.Sin(dc.Yaw);
            float postFwdZ = MathF.Cos(dc.Yaw);
            float postForwardSpeed = dc.VelX * postFwdX + dc.VelZ * postFwdZ;
            float postLateralSpeed = MathF.Abs(dc.VelX * (-postFwdZ) + dc.VelZ * postFwdX);

            _output.WriteLine(
                $"[Jackal Drift] entry={entrySpeed:F2}m/s driftEnd={driftEndSpeed:F2}m/s straightBrake={straightBrakeSpeed:F2}m/s | " +
                $"yawDelta={driftYawDelta:F2}rad vs ack={ackYawDelta:F2}rad | peakOmega={driftPeakOmega:F2} vs ack={ackPeakOmega:F2} | " +
                $"peakLat={peakLateralSpeed:F2}m/s -> postFwd={postForwardSpeed:F2}m/s postLat={postLateralSpeed:F2}m/s");

            Assert.True(entrySpeed > 20f);
            Assert.True(driftEndSpeed >= entrySpeed * 0.68f, $"Expected drift to preserve longitudinal momentum (got {driftEndSpeed:F2} vs entry {entrySpeed:F2})");
            Assert.True(driftEndSpeed > straightBrakeSpeed + 8.0f, $"Expected minimal drift bleed vs full straight brake ({driftEndSpeed:F2} vs {straightBrakeSpeed:F2})");
            Assert.True(peakLateralSpeed >= 5.0f, $"Expected real rear-end rally slide lateral speed >= 5 m/s, got {peakLateralSpeed:F2}");
            Assert.True(driftYawDelta > ackYawDelta * 1.35f, $"Expected sharper drift nose-whip yaw delta ({driftYawDelta:F2} vs Ackermann {ackYawDelta:F2})");
            Assert.True(driftPeakOmega > ackPeakOmega * 1.40f, $"Expected higher drift nose-whip omega ({driftPeakOmega:F2} vs Ackermann {ackPeakOmega:F2})");
            Assert.True(postForwardSpeed >= driftEndSpeed * 0.72f, $"Expected traction snap along new heading ({postForwardSpeed:F2} vs {driftEndSpeed:F2})");
            Assert.True(postLateralSpeed <= 2.5f, $"Expected lateral slide to arrest cleanly on release (postLat={postLateralSpeed:F2})");
        }

        [Fact]
        public void WheeledHandbrakeDrift_ExitsOnNeutralReverseRoll_AndOverRotatedHold_PreservingShortHairpin()
        {
            // 1. Neutral-gear reverse roll & over-rotated negative-forward-speed gate checks
            Assert.False(MatchRules.IsWheeledHandbrakeDrifting(
                Catalog.Jackal,
                brakeCmd: true,
                horizSpeed: 10.5f,
                forwardSpeed: -10.5f,
                driveGearSign: 0,
                throttleCmd: 0f,
                steerCmd: 1f,
                groundedCorners: 4,
                scrambleActive: false));
            Assert.False(MatchRules.IsWheeledHandbrakeDrifting(
                Catalog.Jackal,
                brakeCmd: true,
                horizSpeed: 10.5f,
                forwardSpeed: 0.9f,
                driveGearSign: 1,
                throttleCmd: 1f,
                steerCmd: 1f,
                groundedCorners: 4,
                scrambleActive: false));
            Assert.True(MatchRules.IsWheeledHandbrakeDrifting(
                Catalog.Jackal,
                brakeCmd: true,
                horizSpeed: 16.0f,
                forwardSpeed: 12.0f,
                driveGearSign: 1,
                throttleCmd: 1f,
                steerCmd: 1f,
                groundedCorners: 4,
                scrambleActive: false));

            // 2. Long 0.8s (48-tick) W+D+Shift hold exits drift cleanly into normal braking once forwardSpeed <= 1.0 m/s
            using (var longHoldSession = CreateIsolatedSession(Catalog.Jackal))
            {
                var c = longHoldSession.State.Contenders[0];
                for (int t = 0; t < 120; t++)
                {
                    PinEngineWarm(c.Grid);
                    longHoldSession.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false));
                    longHoldSession.Step();
                }

                float entrySpeed = c.Speed;
                float minFwdDuringHold = float.PositiveInfinity;
                bool sawDriftActive = false;
                bool exitedDriftIntoBraking = false;
                for (int t = 0; t < 48; t++)
                {
                    PinEngineWarm(c.Grid);
                    longHoldSession.SetHumanInput(0, new PlayerInput(1f, 1f, c.X, c.Z + 100f, false, false, Brake: true));
                    longHoldSession.Step();

                    float fwdX = MathF.Sin(c.Yaw);
                    float fwdZ = MathF.Cos(c.Yaw);
                    float fwdSpd = c.VelX * fwdX + c.VelZ * fwdZ;
                    minFwdDuringHold = MathF.Min(minFwdDuringHold, fwdSpd);

                    if (c.DriveDriftSnapTimer > 0f)
                    {
                        sawDriftActive = true;
                    }
                    else if (sawDriftActive && fwdSpd <= 1.0f)
                    {
                        exitedDriftIntoBraking = true;
                    }
                }

                _output.WriteLine(
                    $"[0.8s Drift Hold] entry={entrySpeed:F2}m/s endSpd={c.Speed:F2}m/s minFwd={minFwdDuringHold:F2}m/s " +
                    $"endSnapT={c.DriveDriftSnapTimer:F3} exited={exitedDriftIntoBraking}");

                Assert.True(sawDriftActive, "Expected 0.8s hold to enter handbrake drift initially.");
                Assert.True(exitedDriftIntoBraking, $"Expected 0.8s hold to exit drift cleanly once forwardSpeed <= 1.0f (minFwd={minFwdDuringHold:F2}, endSnapT={c.DriveDriftSnapTimer:F3}).");
                Assert.Equal(0f, c.DriveDriftSnapTimer);
                Assert.True(c.Speed < entrySpeed * 0.50f, $"Expected normal braking after drift exit to bleed speed below 50% entry ({c.Speed:F2} vs {entrySpeed:F2}).");
            }

            // 3. Short 0.4s (24-tick) whip & release preserves ~180-deg hairpin recovery
            using (var hairpinSession = CreateIsolatedSession(Catalog.Jackal))
            {
                var c = hairpinSession.State.Contenders[0];
                for (int t = 0; t < 120; t++)
                {
                    PinEngineWarm(c.Grid);
                    hairpinSession.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false));
                    hairpinSession.Step();
                }

                float startYaw = c.Yaw;
                for (int t = 0; t < 24; t++)
                {
                    PinEngineWarm(c.Grid);
                    hairpinSession.SetHumanInput(0, new PlayerInput(1f, 1f, c.X, c.Z + 100f, false, false, Brake: true));
                    hairpinSession.Step();
                }
                Assert.True(c.DriveDriftSnapTimer > 0f, "Expected DriveDriftSnapTimer armed at end of 0.4s whip.");

                for (int t = 0; t < 24; t++)
                {
                    PinEngineWarm(c.Grid);
                    hairpinSession.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, Brake: false));
                    hairpinSession.Step();
                }

                float yawDelta = MathF.Abs(MatchRules.NormalizeAngle(c.Yaw - startYaw));
                float fwdSpd = c.VelX * MathF.Sin(c.Yaw) + c.VelZ * MathF.Cos(c.Yaw);
                _output.WriteLine($"[0.4s Hairpin] yawDelta={yawDelta:F2}rad postFwd={fwdSpd:F2}m/s");
                Assert.True(yawDelta >= 1.25f, $"Expected sharp hairpin whip yawDelta >= 1.25 rad, got {yawDelta:F2}");
                Assert.True(fwdSpd >= 12.0f, $"Expected hairpin release forward speed >= 12.0 m/s, got {fwdSpd:F2}");
            }
        }

        [Fact]
        public void CornerPeekExposure_WeightTransfer_AndCleanLegs()
        {
            var specs = new[] { Catalog.Spectre, Catalog.Paladin, Catalog.Mule, Catalog.Anvil };
            var exposureById = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            foreach (var spec in specs)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                var ws = spec.IsWalker ? session.GetWalkerState(true, c.Id) : null;

                float startZ = c.Z;
                bool exposed = false;
                bool reversing = false;
                float exposeStartSec = 0f;
                float exposeEndSec = -1f;
                float minLeanPitch = float.PositiveInfinity;
                float maxLeanPitch = float.NegativeInfinity;
                float minCompY = float.PositiveInfinity;

                for (int t = 0; t < 360; t++)
                {
                    PinEngineWarm(c.Grid);
                    float disp = c.Z - startZ;
                    if (!reversing && disp >= 4.0f)
                    {
                        reversing = true;
                    }

                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: reversing ? -1f : 1f,
                        Steer: 0f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    float nowSec = (t + 1) * ArenaSession.FixedDt;
                    disp = c.Z - startZ;
                    if (!exposed && disp >= 0.5f)
                    {
                        exposed = true;
                        exposeStartSec = nowSec;
                    }

                    if (ws is not null)
                    {
                        if (ws.LeanPitch < minLeanPitch) minLeanPitch = ws.LeanPitch;
                        if (ws.LeanPitch > maxLeanPitch) maxLeanPitch = ws.LeanPitch;
                        if (ws.CompressionY < minCompY) minCompY = ws.CompressionY;
                    }

                    if (reversing && exposed && disp <= 0.5f)
                    {
                        exposeEndSec = nowSec;
                        break;
                    }
                }

                Assert.True(exposeEndSec > exposeStartSec, $"{spec.Id}: failed to complete 4m corner peek round-trip");
                float exposureSec = exposeEndSec - exposeStartSec;
                exposureById[spec.Id] = exposureSec;

                if (ws is not null)
                {
                    _output.WriteLine(
                        $"[4m Peek] {spec.Id,-10} exposure={exposureSec:F3}s maxFootSlip={ws.MaxFootSlipM:F4}m " +
                        $"leanPitch=[{minLeanPitch:F4}, {maxLeanPitch:F4}]rad minCompY={minCompY:F4}m");

                    Assert.True(ws.MaxFootSlipM < 0.08f,
                        $"{spec.Id}: corner peek MaxFootSlipM={ws.MaxFootSlipM:F4}m >= 0.08m");
                    Assert.True(minLeanPitch <= -0.025f || (maxLeanPitch - minLeanPitch) >= 0.05f,
                        $"{spec.Id}: insufficient weight-transfer LeanPitch (min={minLeanPitch:F4}, span={maxLeanPitch - minLeanPitch:F4})");
                    Assert.True(minCompY <= -0.020f,
                        $"{spec.Id}: insufficient braking/plant knee compression (minCompY={minCompY:F4}m > -0.020m)");
                }
                else
                {
                    _output.WriteLine($"[4m Peek] {spec.Id,-10} exposure={exposureSec:F3}s");
                }
            }

            Assert.True(exposureById["spectre"] >= 1.10f, $"Spectre 4m peek exposure {exposureById["spectre"]:F3}s < 1.10s");
            Assert.True(exposureById["paladin"] >= 1.60f, $"Paladin 4m peek exposure {exposureById["paladin"]:F3}s < 1.60s");
            Assert.True(exposureById["paladin"] > exposureById["spectre"],
                $"Paladin peek ({exposureById["paladin"]:F3}s) should exceed Spectre ({exposureById["spectre"]:F3}s)");
            Assert.True(exposureById["anvil"] > exposureById["mule"],
                $"Anvil peek ({exposureById["anvil"]:F3}s) should exceed Mule ({exposureById["mule"]:F3}s)");
        }

        [Fact]
        public void TurretAndWeaponAim_RemainIndependentOfHullYawInertia()
        {
            foreach (var spec in new[] { Catalog.Spectre, Catalog.Anvil })
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                float targetAimX = c.X + 60f;
                float targetAimZ = c.Z;

                var aimTracker = new PhysicalAimTracker();
                aimTracker.Reset(c.Yaw);
                bool sawAimedTracer = false;
                float bestDotX = -1f;
                float hullYawAtTracer = 0f;

                // Spin hull slowly under Steer = +1.0 (away from +X) for 15 ticks (0.25s) while aiming +90 deg (+X) and firing
                for (int t = 0; t < 15; t++)
                {
                    PinEngineWarm(c.Grid);
                    int prevTracerCount = session.State.Tracers.Count;
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 0f,
                        Steer: 1f,
                        AimWorldX: targetAimX,
                        AimWorldZ: targetAimZ,
                        Fire: true,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    int lane = session.GetContenderBody(c.Id)!.Value.Lane;
                    float hullYawRate = session.World.View.AngularVelocityY[lane];
                    Vector3 eyePos = new(c.X, MatchRules.GetObserverEyeY(c.Y, c.Grid.Spec), c.Z);
                    AimTrackerHelper.StepTrackedAim(
                        ref aimTracker,
                        c.Grid.Spec,
                        c.Grid.CoreHp,
                        c.Grid.MaxCoreHp,
                        eyePos,
                        c.Yaw,
                        c.Speed,
                        hullYawRate,
                        targetId: 99,
                        targetAimPos: new Vector3(targetAimX, eyePos.Y, targetAimZ),
                        targetVel: Vector3.Zero,
                        ArenaSession.FixedDt,
                        out _, out _, out _, out _);

                    for (int tr = prevTracerCount; tr < session.State.Tracers.Count; tr++)
                    {
                        var ev = session.State.Tracers[tr];
                        Vector3 dir = new(ev.EndX - ev.StartX, 0f, ev.EndZ - ev.StartZ);
                        if (dir.LengthSquared() > 1e-4f)
                        {
                            dir = Vector3.Normalize(dir);
                            float dotX = dir.X;
                            if (dotX > bestDotX)
                            {
                                bestDotX = dotX;
                                hullYawAtTracer = c.Yaw;
                            }
                            if (dotX > 0.90f)
                            {
                                sawAimedTracer = true;
                            }
                        }
                    }
                }

                float aimYaw = aimTracker.AimYawWorld;
                float hullYaw = c.Yaw;
                _output.WriteLine(
                    $"[Turret Independence] {spec.Id,-10} hullYaw={hullYaw:F3}rad aimYaw={aimYaw:F3}rad " +
                    $"bestTracerDotX={bestDotX:F4} (hullYaw@shot={hullYawAtTracer:F3}rad)");

                Assert.True(MathF.Abs(hullYawAtTracer) < 0.40f && MathF.Abs(hullYaw) < 0.65f,
                    $"{spec.Id}: hull should lag |yaw@shot| < 0.40 rad & |yaw| < 0.65 rad while weapon tracks +X (hullYaw={hullYaw:F3}, atShot={hullYawAtTracer:F3})");
                Assert.True(aimYaw > 0.25f && aimYaw > hullYaw + 0.45f,
                    $"{spec.Id}: AimTrackerHelper.StepTrackedAim must slew AimYawWorld cleanly ahead of hull toward +90 deg (+1.57 rad), got aim={aimYaw:F3} vs hull={hullYaw:F3}");
                Assert.True(sawAimedTracer && bestDotX > 0.90f,
                    $"{spec.Id}: tracers must fire in aimed +X direction (dot={bestDotX:F4}) while hull lags at {hullYawAtTracer:F3} rad");
            }
        }

        [Fact]
        public void StrictHumanBotParity_BitIdenticalMotion_AcrossCornerPeekAndTurn()
        {
            static (float Throttle, float Steer, bool Brake) ScriptAtTick(int t)
            {
                if (t < 35) return (1f, 0f, false);       // Forward launch past 4m
                if (t < 115) return (-1f, 0f, false);     // Full reversal through zero-cross dwell
                if (t < 165) return (0.4f, 1f, false);    // Heavy hull turn while rolling
                return (0f, -1f, false);                  // Counter-turn & settle
            }

            foreach (var spec in new[] { Catalog.Spectre, Catalog.Paladin, Catalog.Anvil })
            {
                using var humanSession = CreateIsolatedSession(spec, slot0Human: true);
                using var botSession = CreateIsolatedSession(spec, slot0Human: false);

                var botBrain = new ScriptedParityBotBrain((t, _) =>
                {
                    var (thr, str, brk) = ScriptAtTick(t);
                    return new BotDecision(
                        Throttle: thr,
                        Steer: str,
                        AimWorldX: 40f,
                        AimWorldZ: 20f,
                        Fire: false,
                        Brake: brk,
                        AimWorldY: float.NaN,
                        VerticalThrottle: 0f);
                });
                botSession.SetBotBrain(0, botBrain);

                var hc = humanSession.State.Contenders[0];
                var bc = botSession.State.Contenders[0];

                for (int t = 0; t < 200; t++)
                {
                    PinEngineWarm(hc.Grid);
                    PinEngineWarm(bc.Grid);

                    var (thr, str, brk) = ScriptAtTick(t);
                    humanSession.SetHumanInput(0, new PlayerInput(
                        Throttle: thr,
                        Steer: str,
                        AimWorldX: 40f,
                        AimWorldZ: 20f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: brk,
                        AimWorldY: float.NaN,
                        VerticalThrottle: 0f));

                    humanSession.Step();
                    botSession.Step();
                }

                _output.WriteLine(
                    $"[Human/Bot Parity] {spec.Id,-10} Human=({hc.X:F4},{hc.Y:F4},{hc.Z:F4},yaw={hc.Yaw:F4},v=({hc.VelX:F4},{hc.VelZ:F4})) " +
                    $"Bot=({bc.X:F4},{bc.Y:F4},{bc.Z:F4},yaw={bc.Yaw:F4},v=({bc.VelX:F4},{bc.VelZ:F4}))");

                Assert.Equal(BitConverter.SingleToInt32Bits(hc.X), BitConverter.SingleToInt32Bits(bc.X));
                Assert.Equal(BitConverter.SingleToInt32Bits(hc.Y), BitConverter.SingleToInt32Bits(bc.Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(hc.Z), BitConverter.SingleToInt32Bits(bc.Z));
                Assert.Equal(BitConverter.SingleToInt32Bits(hc.Yaw), BitConverter.SingleToInt32Bits(bc.Yaw));
                Assert.Equal(BitConverter.SingleToInt32Bits(hc.VelX), BitConverter.SingleToInt32Bits(bc.VelX));
                Assert.Equal(BitConverter.SingleToInt32Bits(hc.VelZ), BitConverter.SingleToInt32Bits(bc.VelZ));
            }
        }

        [Fact]
        public void NetPredictionParity_ReversalAndTurn_StaysUnder5cm_AndProtocolV5()
        {
            Assert.Equal(10, ServerMatchHost.ProtocolVersion);

            // 1. Verify CorePvs localFlags bits 6..7 pack/unpack all 4 LocalDriveGearState values with zero collision against bit 5 (LocalIsScrambling)
            using (var probeSession = CreateIsolatedSession(Catalog.Anvil))
            {
                var c = probeSession.State.Contenders[0];
                foreach (bool scrambling in new[] { false, true })
                {
                    foreach (var (gearSign, holdTimer, expectedCode) in new (sbyte, float, byte)[]
                    {
                        (0, 0f, 0),
                        (1, 0f, 1),
                        (-1, 0f, 2),
                        (0, 0.25f, 3)
                    })
                    {
                        c.IsScrambling = scrambling;
                        c.DriveGearSign = gearSign;
                        c.DriveReversalHoldTimer = holdTimer;
                        byte[] encoded = SnapshotCodec.EncodeCorePvs(
                            matchGeneration: 1,
                            snapshotSeq: 1,
                            simTick: 1,
                            simTime: 1f,
                            ackedInputSeq: 1,
                            echoSendMs: 1,
                            safeRadius: 200f,
                            phase: MatchPhase.Active,
                            winnerContenderId: null,
                            detectedByCount: 0,
                            contenderPvsMask: 0,
                            localContender: c,
                            localAngVel: Vector3.Zero,
                            pvsContenders: Array.Empty<NetContenderState>(),
                            pvsWalkers: Array.Empty<NetWalkerEntry>(),
                            combatSpectators: Array.Empty<NetSpectatorState>(),
                            out _);

                        Assert.True(encoded.Length <= SnapshotCodec.MaxLatestPayloadBytes,
                            $"CorePvs packet {encoded.Length} B > {SnapshotCodec.MaxLatestPayloadBytes} B");
                        Assert.True(SnapshotCodec.TryDecodeCorePvs(encoded, out var decoded));
                        Assert.Equal(scrambling, decoded.LocalIsScrambling);
                        Assert.Equal(expectedCode, decoded.LocalDriveGearState);
                    }
                }
            }

            // 2. Live loopback ServerMatchHost + RemoteArenaSession forward -> reverse -> turn parity (< 0.05 m)
            foreach (var spec in new[] { Catalog.Jackal, Catalog.Spectre, Catalog.Anvil })
            {
                using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
                var serverEp = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
                using var client = new RemoteArenaSession(serverEp, host.LocalPeerId, "WeightClient");

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert.True(PumpUntil(host, client, () => client.IsJoined, ref nowMs, 3000));

                int slot = client.LocalContenderId;
                for (int i = 0; i < host.Session.State.Contenders.Count; i++)
                {
                    if (i != slot)
                    {
                        host.Session.SetContenderPose(i, 520f + i * 16f, 520f, 0f);
                    }
                }

                host.Session.SetContenderPose(slot, 0f, -40f, 0f);
                host.Session.State.SpawnChassisDrop(0f, -40f, spec);
                Assert.True(host.Session.TrySwapNearbyChassis(slot), $"Failed swap to {spec.Id}");
                host.Session.SetContenderPose(slot, 0f, -40f, 0f);
                PinEngineWarm(host.Session.State.Contenders[slot].Grid);

                // Let swap & initial warm pose replicate cleanly
                Assert.True(PumpUntil(
                    host,
                    client,
                    () => string.Equals(client.LocalContender.Grid.Spec.Id, spec.Id, StringComparison.Ordinal) &&
                          client.LocalContender.IsGroundedActive &&
                          client.UnackedInputCount == 0,
                    ref nowMs,
                    3000));

                float maxPredErr = 0f;
                float maxDisp = 0f;
                int maxErrTick = -1;
                Vector3 maxErrVec = Vector3.Zero;
                Vector3 maxErrSrvPos = Vector3.Zero;
                Vector3 maxErrCliPos = Vector3.Zero;
                Vector3 maxErrSrvVel = Vector3.Zero;
                Vector3 maxErrCliVel = Vector3.Zero;
                int maxErrUnacked = 0;

                // Execute 135 ticks: 55 fwd (> 4m even on 4800kg Anvil) -> 50 rev (crossing zero-cross dwell!) -> 30 turn
                for (int t = 0; t < 135; t++)
                {
                    PinEngineWarm(host.Session.State.Contenders[slot].Grid);
                    float thr = t < 55 ? 1f : (t < 105 ? -1f : 0.3f);
                    float str = t >= 90 ? 1f : 0f;
                    client.SubmitLocalInput(new PlayerInput(
                        Throttle: thr,
                        Steer: str,
                        AimWorldX: 0f,
                        AimWorldZ: 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false), isPhysicsTick: true);

                    StepLockstepTick(host, client, ref nowMs, hasInput: true);

                    var scDisp = host.Session.State.Contenders[slot];
                    float dFromStart = Vector2.Distance(new Vector2(scDisp.X, scDisp.Z), new Vector2(0f, -40f));
                    if (dFromStart > maxDisp) maxDisp = dFromStart;

                    if (t >= 10)
                    {
                        float err = client.CurrentPredictionError.Length();
                        if (err > maxPredErr)
                        {
                            var sc = host.Session.State.Contenders[slot];
                            var cc = client.LocalContender;
                            maxPredErr = err;
                            maxErrTick = t;
                            maxErrVec = client.CurrentPredictionError;
                            maxErrSrvPos = new Vector3(sc.X, sc.Y, sc.Z);
                            maxErrCliPos = new Vector3(cc.X, cc.Y, cc.Z);
                            maxErrSrvVel = new Vector3(sc.VelX, sc.VelY, sc.VelZ);
                            maxErrCliVel = new Vector3(cc.VelX, cc.VelY, cc.VelZ);
                            maxErrUnacked = client.UnackedInputCount;
                        }
                    }
                }

                // Brake cleanly to a stop while submitting inputs so server & client finish synchronized at rest
                for (int t = 0; t < 45; t++)
                {
                    PinEngineWarm(host.Session.State.Contenders[slot].Grid);
                    client.SubmitLocalInput(new PlayerInput(
                        Throttle: 0f,
                        Steer: 0f,
                        AimWorldX: 0f,
                        AimWorldZ: 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: true), isPhysicsTick: true);
                    StepLockstepTick(host, client, ref nowMs, hasInput: true);

                    float err = client.CurrentPredictionError.Length();
                    if (err > maxPredErr)
                    {
                        var sc = host.Session.State.Contenders[slot];
                        var cc = client.LocalContender;
                        maxPredErr = err;
                        maxErrTick = 120 + t;
                        maxErrVec = client.CurrentPredictionError;
                        maxErrSrvPos = new Vector3(sc.X, sc.Y, sc.Z);
                        maxErrCliPos = new Vector3(cc.X, cc.Y, cc.Z);
                        maxErrSrvVel = new Vector3(sc.VelX, sc.VelY, sc.VelZ);
                        maxErrCliVel = new Vector3(cc.VelX, cc.VelY, cc.VelZ);
                        maxErrUnacked = client.UnackedInputCount;
                    }
                }

                // Drain final snapshot packets at rest so unacked queue empties
                for (int t = 0; t < 15; t++)
                {
                    StepLockstepTick(host, client, ref nowMs, hasInput: false);
                }

                var srvC = host.Session.State.Contenders[slot];
                var cliC = client.LocalContender;
                float finalPosErr = Vector3.Distance(
                    new Vector3(srvC.X, srvC.Y, srvC.Z),
                    new Vector3(cliC.X, cliC.Y, cliC.Z));

                _output.WriteLine(
                    $"[Net Parity] {spec.Id,-10} maxDisp={maxDisp:F2}m maxPredErr={maxPredErr:F4}m (tick={maxErrTick} vec={maxErrVec} unacked={maxErrUnacked}) " +
                    $"finalPosErr={finalPosErr:F4}m unacked={client.UnackedInputCount}");

                Assert.True(maxDisp > 3.0f, $"{spec.Id}: maneuver must displace > 3m (got {maxDisp:F2}m)");
                Assert.Equal(0, client.UnackedInputCount);
                Assert.True(maxPredErr < 0.05f, $"{spec.Id}: maxPredErr {maxPredErr:F4}m >= 0.05m during reversal+turn");
                Assert.True(finalPosErr < 0.05f, $"{spec.Id}: finalPosErr {finalPosErr:F4}m >= 0.05m");
            }
        }

        [Fact]
        public void NetPredictionParity_HandbrakeDriftRelease_StaysUnder5cm()
        {
            Assert.Equal((ushort)10, ServerMatchHost.ProtocolVersion);

            var modes = new[] { "Lockstep_0Queue", "Constant_3TickLag", "Intermittent_DrainMidSnap" };
            var specs = new[] { Catalog.Jackal, Catalog.Mule, Catalog.Mammoth };

            foreach (var spec in specs)
            {
                foreach (var mode in modes)
                {
                    using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
                    var serverEp = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
                    using var client = new RemoteArenaSession(serverEp, host.LocalPeerId, "DriftParityClient");

                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    Assert.True(PumpUntil(host, client, () => client.IsJoined, ref nowMs, 3000));

                    int slot = client.LocalContenderId;
                    for (int i = 0; i < host.Session.State.Contenders.Count; i++)
                    {
                        if (i != slot)
                        {
                            host.Session.SetContenderPose(i, 520f + i * 16f, 520f, 0f);
                        }
                    }

                    host.Session.SetContenderPose(slot, 0f, -40f, 0f);
                    host.Session.State.SpawnChassisDrop(0f, -40f, spec);
                    Assert.True(host.Session.TrySwapNearbyChassis(slot), $"Failed swap to {spec.Id}");
                    host.Session.SetContenderPose(slot, 0f, -40f, 0f);
                    PinEngineWarm(host.Session.State.Contenders[slot].Grid);

                    Assert.True(PumpUntil(
                        host,
                        client,
                        () => string.Equals(client.LocalContender.Grid.Spec.Id, spec.Id, StringComparison.Ordinal) &&
                              client.LocalContender.IsGroundedActive &&
                              client.UnackedInputCount == 0,
                        ref nowMs,
                        3000));

                    var delayedSnapshots = new Queue<(int DeliverTick, byte[] Payload)>();
                    var heldMidSnap = new List<byte[]>();
                    int tickCursor = 0;
                    uint latestSeenCoreSimTick = 0;
                    const int accelTicks = 120;
                    const int driftTicks = 15;
                    const int releaseTicks = 30;
                    int totalTicks = accelTicks + driftTicks + releaseTicks;
                    int releaseStart = accelTicks + driftTicks;

                    client.DebugInboundLatestDropFilter = payload =>
                    {
                        if (payload.Length == 0 || payload[0] != (byte)LatestPacketKind.CorePvs)
                        {
                            return false;
                        }
                        if (payload.Length >= 13)
                        {
                            uint simTick = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(9, 4));
                            if (simTick > latestSeenCoreSimTick) latestSeenCoreSimTick = simTick;
                        }
                        if (string.Equals(mode, "Constant_3TickLag", StringComparison.Ordinal))
                        {
                            delayedSnapshots.Enqueue((tickCursor + 3, payload));
                            return true;
                        }
                        if (string.Equals(mode, "Intermittent_DrainMidSnap", StringComparison.Ordinal) &&
                            tickCursor >= releaseStart &&
                            tickCursor < releaseStart + 4)
                        {
                            heldMidSnap.Add(payload);
                            return true;
                        }
                        return false;
                    };

                    float maxPredErr = 0f;
                    float maxPosErrDirect = 0f;
                    float maxSnapPhaseErr = 0f;
                    int maxErrTick = -1;
                    bool sawServerDriftSnap = false;
                    bool sawClientDriftSnapOnRelease = false;

                    for (int t = 0; t < totalTicks; t++)
                    {
                        tickCursor = t;
                        PinEngineWarm(host.Session.State.Contenders[slot].Grid);

                        bool inDrift = t >= accelTicks && t < releaseStart;
                        float thr = 1f;
                        float str = inDrift ? 1f : 0f;
                        bool brk = inDrift;

                        client.SubmitLocalInput(new PlayerInput(
                            Throttle: thr,
                            Steer: str,
                            AimWorldX: 0f,
                            AimWorldZ: 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: brk), isPhysicsTick: true);

                        StepLockstepTick(host, client, ref nowMs, hasInput: true, () => latestSeenCoreSimTick);

                        if (string.Equals(mode, "Constant_3TickLag", StringComparison.Ordinal))
                        {
                            while (delayedSnapshots.Count > 0 && delayedSnapshots.Peek().DeliverTick <= t)
                            {
                                client.DebugInjectInboundLatestPayload(delayedSnapshots.Dequeue().Payload);
                            }
                        }
                        else if (string.Equals(mode, "Intermittent_DrainMidSnap", StringComparison.Ordinal) &&
                                 t == releaseStart + 4 &&
                                 heldMidSnap.Count > 0)
                        {
                            for (int h = 0; h < heldMidSnap.Count; h++)
                            {
                                client.DebugInjectInboundLatestPayload(heldMidSnap[h]);
                            }
                            heldMidSnap.Clear();
                        }

                        var sc = host.Session.State.Contenders[slot];
                        var cc = client.LocalContender;
                        if (sc.DriveDriftSnapTimer > 0f)
                        {
                            sawServerDriftSnap = true;
                        }
                        if (t >= releaseStart && t < releaseStart + 10 && cc.DriveDriftSnapTimer > 0f)
                        {
                            sawClientDriftSnapOnRelease = true;
                        }

                        if (t >= 10)
                        {
                            float err = client.CurrentPredictionError.Length();
                            float directErr = Vector3.Distance(
                                new Vector3(sc.X, sc.Y, sc.Z),
                                new Vector3(cc.X, cc.Y, cc.Z));
                            if (err > maxPredErr)
                            {
                                maxPredErr = err;
                                maxErrTick = t;
                            }
                            if (directErr > maxPosErrDirect)
                            {
                                maxPosErrDirect = directErr;
                            }
                            if (t >= accelTicks && directErr > maxSnapPhaseErr)
                            {
                                maxSnapPhaseErr = directErr;
                            }
                        }
                    }

                    // Brake to rest so trailing snapshot drain checks settled final position
                    for (int t = 0; t < 45; t++)
                    {
                        tickCursor = totalTicks + t;
                        PinEngineWarm(host.Session.State.Contenders[slot].Grid);
                        client.SubmitLocalInput(new PlayerInput(
                            Throttle: 0f,
                            Steer: 0f,
                            AimWorldX: 0f,
                            AimWorldZ: 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: true), isPhysicsTick: true);
                        StepLockstepTick(host, client, ref nowMs, hasInput: true, () => latestSeenCoreSimTick);

                        if (string.Equals(mode, "Constant_3TickLag", StringComparison.Ordinal))
                        {
                            while (delayedSnapshots.Count > 0 && delayedSnapshots.Peek().DeliverTick <= tickCursor)
                            {
                                client.DebugInjectInboundLatestPayload(delayedSnapshots.Dequeue().Payload);
                            }
                        }

                        float err = client.CurrentPredictionError.Length();
                        if (err > maxPredErr)
                        {
                            maxPredErr = err;
                            maxErrTick = tickCursor;
                        }
                    }

                    client.DebugInboundLatestDropFilter = null;
                    while (delayedSnapshots.Count > 0)
                    {
                        client.DebugInjectInboundLatestPayload(delayedSnapshots.Dequeue().Payload);
                    }
                    for (int t = 0; t < 15; t++)
                    {
                        StepLockstepTick(host, client, ref nowMs, hasInput: false);
                    }

                    var finalSrv = host.Session.State.Contenders[slot];
                    var finalCli = client.LocalContender;
                    float finalPosErr = Vector3.Distance(
                        new Vector3(finalSrv.X, finalSrv.Y, finalSrv.Z),
                        new Vector3(finalCli.X, finalCli.Y, finalCli.Z));

                    _output.WriteLine(
                        $"[Drift Net Parity] {spec.Id,-8} {mode,-25} maxPredErr={maxPredErr:F4}m (@t={maxErrTick}) " +
                        $"maxDirect={maxPosErrDirect:F4}m maxSnapPhase={maxSnapPhaseErr:F4}m finalErr={finalPosErr:F4}m");

                    Assert.True(sawServerDriftSnap, $"{spec.Id}/{mode}: server never entered handbrake drift snap.");
                    Assert.True(sawClientDriftSnapOnRelease, $"{spec.Id}/{mode}: client lost DriveDriftSnapTimer during release.");
                    Assert.True(maxPredErr < 0.05f, $"{spec.Id}/{mode}: maxPredErr {maxPredErr:F4}m >= 0.05m (at tick {maxErrTick}).");
                    Assert.True(maxPosErrDirect < 0.05f, $"{spec.Id}/{mode}: maxPosErrDirect {maxPosErrDirect:F4}m >= 0.05m.");
                    Assert.True(finalPosErr < 0.05f, $"{spec.Id}/{mode}: finalPosErr {finalPosErr:F4}m >= 0.05m.");
                }
            }
        }

        [Fact]
        public void NetPredictionParity_HandbrakeDriftBrakeHitch_StaysUnder5cm()
        {
            Assert.Equal((ushort)10, ServerMatchHost.ProtocolVersion);

            var scenarios = new (int DriftTicks, int HitchTicks, int LagTicks, bool RealFrameHitch)[]
            {
                (25, 3, 3, false),
                (12, 16, 4, false),
                (25, 3, 3, true),
                (12, 16, 4, true),
                (25, 3, 0, true),
            };

            foreach (var (driftTicks, hitchTicks, lagTicks, realFrameHitch) in scenarios)
            {
                string label = $"{(realFrameHitch ? "RealFrameHitch" : "NoCheatFlush")}_{driftTicks}_{hitchTicks}_{lagTicks}";
                using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
                var serverEp = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
                using var client = new RemoteArenaSession(serverEp, host.LocalPeerId, $"DriftHitch_{label}");

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert.True(PumpUntil(host, client, () => client.IsJoined, ref nowMs, 3000));

                int slot = client.LocalContenderId;
                for (int i = 0; i < host.Session.State.Contenders.Count; i++)
                {
                    if (i != slot)
                    {
                        host.Session.SetContenderPose(i, 520f + i * 16f, 520f, 0f);
                    }
                }

                host.Session.SetContenderPose(slot, 0f, -40f, 0f);
                host.Session.State.SpawnChassisDrop(0f, -40f, Catalog.Jackal);
                Assert.True(host.Session.TrySwapNearbyChassis(slot), "Failed swap to jackal");
                host.Session.SetContenderPose(slot, 0f, -40f, 0f);
                PinEngineWarm(host.Session.State.Contenders[slot].Grid);

                Assert.True(PumpUntil(
                    host,
                    client,
                    () => string.Equals(client.LocalContender.Grid.Spec.Id, Catalog.Jackal.Id, StringComparison.Ordinal) &&
                          client.LocalContender.IsGroundedActive &&
                          client.UnackedInputCount == 0,
                    ref nowMs,
                    3000));

                var sc = host.Session.State.Contenders[slot];
                var cc = client.LocalContender;

                const int accelTicks = 120;
                for (int t = 0; t < accelTicks; t++)
                {
                    PinEngineWarm(sc.Grid);
                    client.SubmitLocalInput(new PlayerInput(
                        Throttle: 1f,
                        Steer: 0f,
                        AimWorldX: 0f,
                        AimWorldZ: 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false), isPhysicsTick: true);
                    StepLockstepTick(host, client, ref nowMs, hasInput: true);
                }

                var delayedSnapshots = new Queue<(int DeliverTick, byte[] Payload)>();
                int tickCursor = 0;
                uint latestSeenCoreSimTick = 0;
                client.DebugInboundLatestDropFilter = payload =>
                {
                    if (payload.Length == 0 || payload[0] != (byte)LatestPacketKind.CorePvs)
                    {
                        return false;
                    }
                    if (payload.Length >= 13)
                    {
                        uint simTick = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(9, 4));
                        if (simTick > latestSeenCoreSimTick) latestSeenCoreSimTick = simTick;
                    }
                    if (lagTicks <= 0)
                    {
                        return false;
                    }
                    delayedSnapshots.Enqueue((tickCursor + lagTicks, payload));
                    return true;
                };

                bool sawDrift = false;
                for (int t = 0; t < driftTicks; t++)
                {
                    tickCursor = t;
                    PinEngineWarm(sc.Grid);
                    client.SubmitLocalInput(new PlayerInput(
                        Throttle: 1f,
                        Steer: 1f,
                        AimWorldX: 0f,
                        AimWorldZ: 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: true), isPhysicsTick: true);
                    StepLockstepTick(host, client, ref nowMs, hasInput: true, () => latestSeenCoreSimTick);
                    while (delayedSnapshots.Count > 0 && delayedSnapshots.Peek().DeliverTick <= tickCursor)
                    {
                        client.DebugInjectInboundLatestPayload(delayedSnapshots.Dequeue().Payload);
                    }
                    if (sc.DriveDriftSnapTimer > 0f)
                    {
                        sawDrift = true;
                    }
                }
                Assert.True(sawDrift, $"{label}: server never entered handbrake drift.");

                // Hitch: client pauses inputs (and render/snapshot pump in RealFrameHitch) while server keeps stepping;
                // never flush future DeliverTick > tickCursor snapshots before releaseTicks.
                for (int t = 0; t < hitchTicks; t++)
                {
                    tickCursor = driftTicks + t;
                    PinEngineWarm(sc.Grid);
                    if (!realFrameHitch)
                    {
                        StepLockstepTick(host, client, ref nowMs, hasInput: false, () => latestSeenCoreSimTick);
                        while (delayedSnapshots.Count > 0 && delayedSnapshots.Peek().DeliverTick <= tickCursor)
                        {
                            client.DebugInjectInboundLatestPayload(delayedSnapshots.Dequeue().Payload);
                        }
                    }
                    else
                    {
                        nowMs += 16;
                        host.StepOnce(nowMs);
                    }
                }

                float postHitchSrvSnap = sc.DriveDriftSnapTimer;
                float postHitchSpeed = sc.Speed;

                float maxDirectPostLag = 0f;
                float maxVelPostLag = 0f;
                float maxPredPostLag = 0f;
                float finalPred = 0f;
                int maxDirectTick = -1;
                const int releaseTicks = 30;
                for (int t = 0; t < releaseTicks; t++)
                {
                    tickCursor = driftTicks + hitchTicks + t;
                    PinEngineWarm(sc.Grid);
                    client.SubmitLocalInput(new PlayerInput(
                        Throttle: 1f,
                        Steer: 0f,
                        AimWorldX: 0f,
                        AimWorldZ: 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false), isPhysicsTick: true);
                    StepLockstepTick(host, client, ref nowMs, hasInput: true, () => latestSeenCoreSimTick);
                    while (delayedSnapshots.Count > 0 && delayedSnapshots.Peek().DeliverTick <= tickCursor)
                    {
                        client.DebugInjectInboundLatestPayload(delayedSnapshots.Dequeue().Payload);
                    }

                    float direct = Vector3.Distance(
                        new Vector3(sc.X, sc.Y, sc.Z),
                        new Vector3(cc.X, cc.Y, cc.Z));
                    float velErr = Vector3.Distance(
                        new Vector3(sc.VelX, sc.VelY, sc.VelZ),
                        new Vector3(cc.VelX, cc.VelY, cc.VelZ));
                    float pred = client.CurrentPredictionError.Length();
                    if (t >= lagTicks)
                    {
                        if (direct > maxDirectPostLag)
                        {
                            maxDirectPostLag = direct;
                            maxDirectTick = t;
                        }
                        if (velErr > maxVelPostLag) maxVelPostLag = velErr;
                        if (pred > maxPredPostLag) maxPredPostLag = pred;
                    }
                    if (t == releaseTicks - 1) finalPred = pred;
                }

                client.DebugInboundLatestDropFilter = null;
                while (delayedSnapshots.Count > 0)
                {
                    client.DebugInjectInboundLatestPayload(delayedSnapshots.Dequeue().Payload);
                }

                float finalCliSnap = cc.DriveDriftSnapTimer;
                _output.WriteLine(
                    $"[BrakeHitch:{label}] postHitch(srv={postHitchSrvSnap:F4},spd={postHitchSpeed:F2}) " +
                    $"maxDirectPostLag={maxDirectPostLag:F4}m(@t={maxDirectTick}) maxPredPostLag={maxPredPostLag:F4}m " +
                    $"finalPred={finalPred:F4}m maxVelPostLag={maxVelPostLag:F3}m/s finalCliSnap={finalCliSnap:F4}");

                Assert.Equal(0f, postHitchSrvSnap);
                Assert.Equal(0f, finalCliSnap);
                Assert.True(maxDirectPostLag < 0.05f, $"{label}: maxDirectPostLag={maxDirectPostLag:F4}m >= 0.05m");
                Assert.True(maxVelPostLag < 0.5f, $"{label}: maxVelPostLag={maxVelPostLag:F3}m/s >= 0.5m/s");
                Assert.True(finalPred < 0.05f, $"{label}: finalPred={finalPred:F4}m >= 0.05m");
            }
        }

        [Fact]
        public void ScrambleTapAndHold_NeverCancelsDwellOrAirBrakes_AcrossWalkersAndGroundDrive()
        {
            var specs = new[] { Catalog.Kestrel, Catalog.Spectre, Catalog.Paladin, Catalog.Jackal, Catalog.Anvil };

            foreach (var spec in specs)
            {
                // A. 1-tick [Space] tap during reversal MUST NOT cancel DriveReversalHoldTimer (ground drive) or bypass physical turnaround (walkers)
                using (var session = CreateIsolatedSession(spec))
                {
                    var c = session.State.Contenders[0];
                    var ws = spec.IsWalker ? session.GetWalkerState(true, c.Id) : null;
                    for (int t = 0; t < 180; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false, 0f));
                        session.Step();
                    }

                    bool tappedSpaceOnDwell = false;
                    int dwellTicksObserved = 0;
                    float prevSpeed = c.Speed;
                    float maxDecel = 0f;
                    int groundedFloatTicks = 0;
                    for (int t = 0; t < 240; t++)
                    {
                        PinEngineWarm(c.Grid);
                        bool sendSpaceTap = ws is not null
                            ? (!tappedSpaceOnDwell && c.VelZ <= 1.0f && c.VelZ >= -0.25f)
                            : (!tappedSpaceOnDwell && c.DriveReversalHoldTimer > 0f);
                        if (sendSpaceTap) tappedSpaceOnDwell = true;

                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: -1f,
                            Steer: 0f,
                            AimWorldX: c.X,
                            AimWorldZ: c.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: sendSpaceTap,
                            VerticalThrottle: sendSpaceTap ? 1f : 0f));
                        session.Step();

                        float decel = (prevSpeed - c.Speed) / ArenaSession.FixedDt;
                        if (decel > maxDecel) maxDecel = decel;
                        prevSpeed = c.Speed;

                        if (ws is not null)
                        {
                            if (ws.Grounded)
                            {
                                int planted = 0;
                                for (int i = 0; i < ws.Geom.LegCount; i++)
                                    if (ws.Planted[i] && !ws.IsSwinging[i]) planted++;
                                if (planted < (ws.Geom.LegCount == 2 ? 1 : 2)) groundedFloatTicks++;
                            }
                        }
                        else if (c.DriveReversalHoldTimer > 0f)
                        {
                            dwellTicksObserved++;
                        }
                    }

                    Assert.True(tappedSpaceOnDwell, $"{spec.Id}: never reached zero-cross/dwell to test [Space] tap");
                    Assert.True(maxDecel <= 60.0f, $"{spec.Id}: 1-tick [Space] tap caused illegal {maxDecel:F1} m/s^2 air-brake");
                    if (ws is not null)
                    {
                        Assert.Equal(0, groundedFloatTicks);
                    }
                    else
                    {
                        Assert.True(dwellTicksObserved >= 8,
                            $"{spec.Id}: 1-tick [Space] tap cancelled reversal dwell (only {dwellTicksObserved} dwell ticks)");
                    }
                }

                // B. Hold [Space]+S from cruise MUST NOT cause > 60 m/s^2 air-braking or skip dwell
                using (var session = CreateIsolatedSession(spec))
                {
                    var c = session.State.Contenders[0];
                    var ws = spec.IsWalker ? session.GetWalkerState(true, c.Id) : null;
                    for (int t = 0; t < 180; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false, 0f));
                        session.Step();
                    }

                    float prevSpeed = c.Speed;
                    float maxDecel = 0f;
                    int dwellTicks = 0;
                    int groundedFloatTicks = 0;
                    for (int t = 0; t < 200; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: -1f,
                            Steer: 0f,
                            AimWorldX: c.X,
                            AimWorldZ: c.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: true,
                            VerticalThrottle: 1f));
                        session.Step();

                        float decel = (prevSpeed - c.Speed) / ArenaSession.FixedDt;
                        if (decel > maxDecel) maxDecel = decel;
                        prevSpeed = c.Speed;
                        if (ws is not null)
                        {
                            if (ws.Grounded)
                            {
                                int planted = 0;
                                for (int i = 0; i < ws.Geom.LegCount; i++)
                                    if (ws.Planted[i] && !ws.IsSwinging[i]) planted++;
                                if (planted < (ws.Geom.LegCount == 2 ? 1 : 2)) groundedFloatTicks++;
                            }
                        }
                        else if (c.DriveReversalHoldTimer > 0f)
                        {
                            dwellTicks++;
                        }
                    }

                    _output.WriteLine($"[Scramble Guard] {spec.Id,-10} holdSpaceS_maxDecel={maxDecel:F1}m/s^2 dwellTicks={dwellTicks}");
                    Assert.True(maxDecel <= 60.0f,
                        $"{spec.Id}: holding [Space]+S caused illegal {maxDecel:F1} m/s^2 air-brake spike (> 60 m/s^2)");
                    if (ws is not null)
                    {
                        Assert.Equal(0, groundedFloatTicks);
                    }
                    else
                    {
                        Assert.True(dwellTicks >= 8,
                            $"{spec.Id}: holding [Space]+S skipped zero-cross dwell (dwellTicks={dwellTicks})");
                    }
                }
            }

            // C. 4m corner-peek while attempting [Space]+S reversal MUST still pay full exposure >= 1.10s (Spectre) / 1.60s (Paladin)
            foreach (var (spec, minExpose) in new[] { (Catalog.Spectre, 1.10f), (Catalog.Paladin, 1.60f) })
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                float startZ = c.Z;
                bool exposed = false, reversing = false;
                float exposeStart = 0f, exposeEnd = -1f;

                for (int t = 0; t < 360; t++)
                {
                    PinEngineWarm(c.Grid);
                    float disp = c.Z - startZ;
                    if (!reversing && disp >= 4.0f) reversing = true;

                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: reversing ? -1f : 1f,
                        Steer: 0f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: reversing,
                        VerticalThrottle: reversing ? 1f : 0f));
                    session.Step();

                    float nowSec = (t + 1) * ArenaSession.FixedDt;
                    disp = c.Z - startZ;
                    if (!exposed && disp >= 0.5f) { exposed = true; exposeStart = nowSec; }
                    if (reversing && exposed && disp <= 0.5f) { exposeEnd = nowSec; break; }
                }

                float exposure = exposeEnd > exposeStart ? exposeEnd - exposeStart : -1f;
                _output.WriteLine($"[4m Peek Space+S] {spec.Id,-10} exposure={exposure:F3}s (min={minExpose:F2}s)");
                Assert.True(exposeEnd > exposeStart && exposure >= minExpose,
                    $"{spec.Id}: [Space]+S 4m peek failed to return or collapsed exposure to {exposure:F3}s < {minExpose:F2}s");
            }

            // D. 1-tick [Space]+Steer (Throttle=0, Steer=0.5, VerticalThrottle=1.0) loophole at low braking speed MUST NOT wipe dwell
            foreach (var spec in new[] { Catalog.Spectre, Catalog.Paladin, Catalog.Jackal, Catalog.Anvil })
            {
                float RunReversal(bool injectSpaceSteerTick, out int dwellTicks)
                {
                    using var session = CreateIsolatedSession(spec);
                    var c = session.State.Contenders[0];
                    var ws = spec.IsWalker ? session.GetWalkerState(true, c.Id) : null;
                    for (int t = 0; t < 180; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false, 0f));
                        session.Step();
                    }

                    float vSteady = MathF.Max(1f, c.VelZ);
                    bool injected = false;
                    dwellTicks = 0;
                    for (int t = 0; t < 360; t++)
                    {
                        PinEngineWarm(c.Grid);
                        bool fireLoophole = injectSpaceSteerTick && !injected && c.Speed <= 2.2f && c.Speed >= 0.10f;
                        if (fireLoophole)
                        {
                            injected = true;
                            session.SetHumanInput(0, new PlayerInput(0f, 0.5f, c.X, c.Z + 100f, false, false, Brake: false, VerticalThrottle: 1f));
                        }
                        else
                        {
                            session.SetHumanInput(0, new PlayerInput(-1f, 0f, c.X, c.Z + 100f, false, false, Brake: false, VerticalThrottle: 0f));
                        }
                        session.Step();

                        if (ws is null && c.DriveReversalHoldTimer > 0f) dwellTicks++;

                        if (c.VelZ <= -0.50f * vSteady)
                        {
                            return (t + 1) * ArenaSession.FixedDt;
                        }
                    }
                    return -1f;
                }

                float normalT50 = RunReversal(false, out int normalDwell);
                float exploitT50 = RunReversal(true, out int exploitDwell);
                _output.WriteLine(
                    $"[Space+Steer Loophole] {spec.Id,-10} normal={normalT50:F3}s (dwell={normalDwell}) " +
                    $"exploit={exploitT50:F3}s (dwell={exploitDwell}) delta={(exploitT50 - normalT50):+0.000;-0.000}s");
                Assert.True(normalT50 > 0f && exploitT50 > 0f, $"{spec.Id}: failed to reach -50% reverse speed");
                if (!spec.IsWalker)
                {
                    Assert.True(exploitDwell >= Math.Max(8, normalDwell - 2),
                        $"{spec.Id}: 1-tick [Space]+Steer wiped dwell ({exploitDwell} vs normal {normalDwell})");
                }
                Assert.True(exploitT50 >= normalT50 - ArenaSession.FixedDt,
                    $"{spec.Id}: 1-tick [Space]+Steer undercut reversal ({exploitT50:F3}s vs normal {normalT50:F3}s)");
            }
        }

        [Fact]
        public void BrakeTap_NeutralTap_AndMicroPeekOscillation_CannotBypassDwell()
        {
            // A. Walkers: [Shift] brake-to-stop + immediate S cannot undercut normal S reversal or break physical foot support
            foreach (var spec in new[] { Catalog.Spectre, Catalog.Paladin })
            {
                float MeasureReversal(bool useShiftBrakeTap, out int floatTicks)
                {
                    using var session = CreateIsolatedSession(spec);
                    var c = session.State.Contenders[0];
                    var ws = session.GetWalkerState(true, c.Id)!;
                    for (int t = 0; t < 210; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false));
                        session.Step();
                    }
                    float vSteady = c.VelZ;
                    float targetRev90 = -0.90f * vSteady;
                    bool brakeReleased = false;
                    floatTicks = 0;
                    for (int t = 0; t < 300; t++)
                    {
                        PinEngineWarm(c.Grid);
                        if (useShiftBrakeTap && !brakeReleased && c.VelZ < 0.30f)
                        {
                            brakeReleased = true;
                        }
                        bool brakingNow = useShiftBrakeTap && !brakeReleased;
                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: brakingNow ? 0f : -1f,
                            Steer: 0f,
                            AimWorldX: c.X,
                            AimWorldZ: c.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: brakingNow));
                        session.Step();
                        if (ws.Grounded)
                        {
                            int planted = 0;
                            for (int i = 0; i < ws.Geom.LegCount; i++)
                                if (ws.Planted[i] && !ws.IsSwinging[i]) planted++;
                            if (planted < (ws.Geom.LegCount == 2 ? 1 : 2)) floatTicks++;
                        }
                        if (c.VelZ <= targetRev90)
                        {
                            return (t + 1) * ArenaSession.FixedDt;
                        }
                    }
                    return -1f;
                }

                float normalT90 = MeasureReversal(false, out int normalFloats);
                float shiftTapT90 = MeasureReversal(true, out int shiftFloats);
                _output.WriteLine($"[Shift Tap] {spec.Id,-10} normal={normalT90:F3}s (floats={normalFloats}) shiftTap={shiftTapT90:F3}s (floats={shiftFloats})");
                Assert.Equal(0, normalFloats);
                Assert.Equal(0, shiftFloats);
                Assert.True(shiftTapT90 >= normalT90 - 0.05f,
                    $"{spec.Id}: [Shift] brake-tap undercut reversal time ({shiftTapT90:F3}s vs {normalT90:F3}s)");
            }

            // B. Wheeled/Tracked: 1-tick Neutral tap at < 0.60 m/s cannot skip clutch dwell, and 2m micro-peek oscillation pays real dwell
            foreach (var spec in new[] { Catalog.Jackal, Catalog.Anvil })
            {
                // 1-tick Neutral tap at v < 0.60 m/s
                using (var session = CreateIsolatedSession(spec))
                {
                    var c = session.State.Contenders[0];
                    for (int t = 0; t < 180; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false));
                        session.Step();
                    }

                    bool sentNeutralTick = false;
                    int dwellTicks = 0;
                    for (int t = 0; t < 240; t++)
                    {
                        PinEngineWarm(c.Grid);
                        bool doNeutral = !sentNeutralTick && c.VelZ <= 0.58f && c.VelZ >= -0.10f;
                        if (doNeutral) sentNeutralTick = true;

                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: doNeutral ? 0f : -1f,
                            Steer: 0f,
                            AimWorldX: c.X,
                            AimWorldZ: c.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: false));
                        session.Step();
                        if (c.DriveReversalHoldTimer > 0f) dwellTicks++;
                    }
                    _output.WriteLine($"[Neutral Tap] {spec.Id,-10} sentNeutral={sentNeutralTick} dwellTicks={dwellTicks}");
                    Assert.True(sentNeutralTick, $"{spec.Id}: failed to trigger 1-tick Neutral tap window");
                    Assert.True(dwellTicks >= 8, $"{spec.Id}: 1-tick Neutral tap bypassed clutch dwell (dwellTicks={dwellTicks})");
                }

                // 2m micro-peek oscillation (0 -> 2.0m -> 0 -> 2.0m -> 0) MUST latch gear and arm clutch dwell
                using (var session = CreateIsolatedSession(spec))
                {
                    var c = session.State.Contenders[0];
                    float startZ = c.Z;
                    int dir = 1;
                    int dwellTicks = 0;
                    int reversals = 0;
                    for (int t = 0; t < 360 && reversals < 3; t++)
                    {
                        PinEngineWarm(c.Grid);
                        float disp = c.Z - startZ;
                        if (dir == 1 && disp >= 2.0f) { dir = -1; reversals++; }
                        else if (dir == -1 && disp <= 0.1f) { dir = 1; reversals++; }

                        session.SetHumanInput(0, new PlayerInput(dir, 0f, c.X, c.Z + 100f, false, false, false));
                        session.Step();
                        if (c.DriveReversalHoldTimer > 0f) dwellTicks++;
                    }
                    _output.WriteLine($"[2m Micro-Peek] {spec.Id,-10} reversals={reversals} dwellTicks={dwellTicks}");
                    Assert.True(reversals >= 2, $"{spec.Id}: expected >= 2 reversals during 2m micro-peek");
                    Assert.True(dwellTicks >= 10, $"{spec.Id}: 2m micro-peek bypassed clutch dwell (dwellTicks={dwellTicks})");
                }
            }
        }

        [Fact]
        public void NetPredictionParity_PauseHitchAcrossDwellExit3To2_ResumesUnder5cm()
        {
            foreach (var spec in new[] { Catalog.Spectre, Catalog.Anvil })
            {
                using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
                var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
                using var client = new RemoteArenaSession(ep, host.LocalPeerId, $"Hitch_{spec.Id}");

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert.True(PumpUntil(host, client, () => client.IsJoined && client.LocalContenderId >= 0, ref nowMs, 4000));

                int slot = client.LocalContenderId;
                for (int i = 0; i < host.Session.State.Contenders.Count; i++)
                {
                    if (i == slot) continue;
                    host.Session.SetHumanSlot(i, isHuman: true);
                    host.Session.SetHumanInput(i, new PlayerInput(0f, 0f, 0f, 0f, false, false, true));
                    host.Session.SetContenderPose(i, 500f + i * 16f, 500f, 0f);
                }

                host.Session.SetContenderPose(slot, 0f, -40f, 0f);
                host.Session.State.SpawnChassisDrop(0f, -40f, spec);
                Assert.True(host.Session.TrySwapNearbyChassis(slot));
                host.Session.SetContenderPose(slot, 0f, -40f, 0f);
                PinEngineWarm(host.Session.State.Contenders[slot].Grid);

                Assert.True(PumpUntil(
                    host, client,
                    () => string.Equals(client.LocalContender.Grid.Spec.Id, spec.Id, StringComparison.Ordinal) &&
                          MathF.Abs(client.LocalContender.Z - (-40f)) < 0.5f,
                    ref nowMs,
                    3000));

                var srvC = host.Session.State.Contenders[slot];

                // 1. Accelerate forward to latch gear +1
                for (int t = 0; t < 45; t++)
                {
                    PinEngineWarm(srvC.Grid);
                    client.SubmitLocalInput(new PlayerInput(1f, 0f, 0f, 100f, false, false, false), isPhysicsTick: true);
                    StepLockstepTick(host, client, ref nowMs, hasInput: true);
                }

                // 2. Slam reverse until client & server enter synchronized reversal (dwell state 3 on ground drive; physical zero-cross on walkers)
                bool enteredDwell = false;
                for (int t = 0; t < 120; t++)
                {
                    PinEngineWarm(srvC.Grid);
                    client.SubmitLocalInput(new PlayerInput(-1f, 0f, 0f, 100f, false, false, false), isPhysicsTick: true);
                    StepLockstepTick(host, client, ref nowMs, hasInput: true);
                    if (spec.IsWalker)
                    {
                        if (srvC.VelZ <= 0.15f && client.LocalContender.VelZ <= 0.15f)
                        {
                            enteredDwell = true;
                            break;
                        }
                    }
                    else if (srvC.DriveReversalHoldTimer > 0f && client.LocalContender.DriveReversalHoldTimer > 0f)
                    {
                        enteredDwell = true;
                        break;
                    }
                }
                Assert.True(enteredDwell, $"{spec.Id}: failed to enter synchronized reversal/dwell window");

                // 3. Simulate ~320ms client pause/hitch (20 server ticks without client submitting inputs) so server exits dwell 3 -> 2 while _unackedInputs drains to 0
                for (int t = 0; t < 24; t++)
                {
                    PinEngineWarm(srvC.Grid);
                    StepLockstepTick(host, client, ref nowMs, hasInput: false);
                }
                Assert.Equal(0, client.UnackedInputCount);

                // 4. Resume full reverse input for 45 ticks and measure prediction error immediately after resume
                float maxResumeErr = 0f;
                float maxRawPosErr = 0f;
                int maxRawTick = -1;
                float errAt0 = 0f, errAt5 = 0f, errAt44 = 0f;
                for (int t = 0; t < 45; t++)
                {
                    PinEngineWarm(srvC.Grid);
                    client.SubmitLocalInput(new PlayerInput(-1f, 0f, 0f, 100f, false, false, false), isPhysicsTick: true);
                    StepLockstepTick(host, client, ref nowMs, hasInput: true);
                    float err = client.CurrentPredictionError.Length();
                    float rawPosErr = Vector3.Distance(
                        new Vector3(srvC.X, srvC.Y, srvC.Z),
                        new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z));
                    if (t == 0) errAt0 = err;
                    if (t == 5) errAt5 = err;
                    if (t == 44) errAt44 = err;
                    if (t >= 3 && err > maxResumeErr) maxResumeErr = err;
                    if (t >= 3 && rawPosErr > maxRawPosErr) { maxRawPosErr = rawPosErr; maxRawTick = t; }
                }

                _output.WriteLine(
                    $"[MP Hitch 3->2] {spec.Id,-10} err@0={errAt0:F4}m err@5={errAt5:F4}m err@44={errAt44:F4}m " +
                    $"maxPostResumeErr={maxResumeErr:F4}m maxRawPosErr={maxRawPosErr:F4}m(t={maxRawTick}) srvHold={srvC.DriveReversalHoldTimer:F3} cliHold={client.LocalContender.DriveReversalHoldTimer:F3}");
                Assert.True(maxRawPosErr < 0.05f, $"{spec.Id}: raw server-vs-client position error after 3->2 hitch was {maxRawPosErr:F4}m >= 0.05m");
                Assert.True(errAt44 < 0.05f, $"{spec.Id}: residual smoothed prediction error after resume was {errAt44:F4}m >= 0.05m");
            }
        }

        [Fact]
        public void SustainedReverse_AndCurvedQuadPeeks_KeepFootSlipUnder8cm_AndArachnidRadialClearance()
        {
            var failures = new List<string>();
            var allSpecs = new[] { Catalog.Kestrel, Catalog.Raptor, Catalog.Spectre, Catalog.Paladin, Catalog.Manticore, Catalog.Breaker, Catalog.Bastion };

            void RunWalkerFootCheck(
                string label,
                ChassisSpec spec,
                Func<int, ContenderState, float, float, PlayerInput> inputFn,
                int ticks = 300)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                var ws = session.GetWalkerState(true, c.Id)!;
                float startX = c.X, startZ = c.Z;
                float minArachnidPlantedRad = float.PositiveInfinity;
                int zeroPlantedTicks = 0;

                for (int t = 0; t < ticks; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, inputFn(t, c, startX, startZ));
                    session.Step();

                    if (ws.Grounded && !ws.IsAirborne)
                    {
                        int plantedCount = 0;
                        for (int i = 0; i < ws.Geom.LegCount; i++)
                        {
                            if (ws.Planted[i]) plantedCount++;
                        }
                        if (plantedCount == 0) zeroPlantedTicks++;
                    }

                    if (ws.Geom.IsArachnidUp)
                    {
                        var qYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, c.Yaw);
                        Vector3 comPos = new(c.X, c.Y, c.Z);
                        Vector3 pelvisShift = Vector3.Transform(ws.PelvisOffset, qYaw);
                        for (int i = 0; i < ws.Geom.LegCount; i++)
                        {
                            if (!ws.Planted[i]) continue;
                            Vector3 hipW = comPos + pelvisShift + Vector3.Transform(ws.Geom.Legs[i].HipInCom * ws.GeomScale, qYaw);
                            float rad = MathF.Sqrt((ws.FootSole[i].X - hipW.X) * (ws.FootSole[i].X - hipW.X) + (ws.FootSole[i].Z - hipW.Z) * (ws.FootSole[i].Z - hipW.Z));
                            float radNorm = rad / ws.GeomScale;
                            if (radNorm < minArachnidPlantedRad) minArachnidPlantedRad = radNorm;
                        }
                    }
                }

                _output.WriteLine(
                    $"[{label,-13}] {spec.Id,-10} endSpd={c.Speed:F1}m/s maxFootSlip={ws.MaxFootSlipM:F4}m zeroPlanted={zeroPlantedTicks}" +
                    (ws.Geom.IsArachnidUp ? $" minPlantedRad={minArachnidPlantedRad:F3}*scale" : ""));
                if (zeroPlantedTicks > 0)
                    failures.Add($"{spec.Id} [{label}]: grounded walker floated with 0 planted legs for {zeroPlantedTicks} ticks");
                if (ws.MaxFootSlipM >= 0.08f)
                    failures.Add($"{spec.Id} [{label}]: MaxFootSlipM={ws.MaxFootSlipM:F4}m >= 0.08m");
                if (ws.Geom.IsArachnidUp && minArachnidPlantedRad < 0.45f)
                    failures.Add($"{spec.Id} [{label}]: planted arachnid radial clearance collapsed to {minArachnidPlantedRad:F3}*scale < 0.45*scale");
            }

            foreach (var spec in allSpecs)
            {
                // A. Sustained forward cruise
                RunWalkerFootCheck("FwdCruise", spec,
                    (_, c, _, _) => new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false),
                    ticks: 240);

                // B. 4m forward then sustained full reverse
                bool revLatched = false;
                RunWalkerFootCheck("SustainedRev", spec,
                    (_, c, _, sz) =>
                    {
                        if (!revLatched && (c.Z - sz) >= 4.0f) revLatched = true;
                        return new PlayerInput(revLatched ? -1f : 1f, 0f, c.X, c.Z + 100f, false, false, false);
                    });

                // C. Curved 4m corner peek (Steer = 0.5)
                bool curvedRev = false;
                RunWalkerFootCheck("CurvedPeek0.5", spec,
                    (_, c, sx, sz) =>
                    {
                        float dist = MathF.Sqrt((c.X - sx) * (c.X - sx) + (c.Z - sz) * (c.Z - sz));
                        if (!curvedRev && dist >= 4.0f) curvedRev = true;
                        return new PlayerInput(curvedRev ? -1f : 1f, 0.5f, c.X, c.Z + 100f, false, false, false);
                    });

                // D. Reverse + Turn (Steer = 0.6)
                RunWalkerFootCheck("Rev+Turn0.6", spec,
                    (_, c, _, _) => new PlayerInput(-1f, 0.6f, c.X, c.Z + 100f, false, false, false),
                    ticks: 240);
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        [Fact]
        public void PartialSteer015_YawMassOrdering_AnvilHeavierThanFerret_CondorHeavierThanHornet_MammothHeavierThanJackal()
        {
            float MeasureStationaryPartialSteerT90(ChassisSpec spec)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                int lane = session.GetContenderBody(c.Id)!.Value.Lane;
                float targetOmega = -0.15f * c.Grid.ComputeTurnRate();
                float thresh = 0.90f * MathF.Abs(targetOmega);
                for (int t = 0; t < 120; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(0f, 0.15f, c.X, c.Z + 100f, false, false, false));
                    session.Step();
                    if (MathF.Abs(session.World.View.AngularVelocityY[lane]) >= thresh)
                    {
                        return (t + 1) * ArenaSession.FixedDt;
                    }
                }
                return -1f;
            }

            float MeasureMovingWheeledPartialSteerT90(ChassisSpec spec)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                int lane = session.GetContenderBody(c.Id)!.Value.Lane;
                for (int t = 0; t < 90; t++)
                {
                    PinEngineWarm(c.Grid);
                    session.SetHumanInput(0, new PlayerInput(0.6f, 0f, c.X, c.Z + 100f, false, false, false));
                    session.Step();
                }

                float turnRate = c.Grid.ComputeTurnRate();
                for (int t = 0; t < 120; t++)
                {
                    PinEngineWarm(c.Grid);
                    float fwdSpeed = c.VelX * MathF.Sin(c.Yaw) + c.VelZ * MathF.Cos(c.Yaw);
                    float targetOmega = MatchRules.ComputeWheeledTargetYawRate(spec, fwdSpeed, 0.15f, turnRate, 1f);
                    float thresh = 0.90f * MathF.Abs(targetOmega);
                    session.SetHumanInput(0, new PlayerInput(0.6f, 0.15f, c.X, c.Z + 100f, false, false, false));
                    session.Step();
                    if (thresh > 0.05f && MathF.Abs(session.World.View.AngularVelocityY[lane]) >= thresh)
                    {
                        return (t + 1) * ArenaSession.FixedDt;
                    }
                }
                return -1f;
            }

            float MeasureVtolPartialAimYawT90(ChassisSpec spec)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                const float targetAngle = 0.35f;
                float threshYaw = 0.90f * targetAngle;
                for (int t = 0; t < 180; t++)
                {
                    PinEngineWarm(c.Grid);
                    float aimX = c.X + MathF.Sin(targetAngle) * 100f;
                    float aimZ = c.Z + MathF.Cos(targetAngle) * 100f;
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, aimX, aimZ, false, false, false));
                    session.Step();
                    if (c.Yaw >= threshYaw)
                    {
                        return (t + 1) * ArenaSession.FixedDt;
                    }
                }
                return -1f;
            }

            float ferretT90 = MeasureStationaryPartialSteerT90(Catalog.Ferret);
            float anvilT90 = MeasureStationaryPartialSteerT90(Catalog.Anvil);
            float hornetT90 = MeasureVtolPartialAimYawT90(Catalog.Hornet);
            float condorT90 = MeasureVtolPartialAimYawT90(Catalog.Condor);
            float jackalT90 = MeasureMovingWheeledPartialSteerT90(Catalog.Jackal);
            float mammothT90 = MeasureMovingWheeledPartialSteerT90(Catalog.Mammoth);

            _output.WriteLine(
                $"[Partial Steer 0.15] ferret={ferretT90:F3}s anvil={anvilT90:F3}s (ratio={anvilT90 / ferretT90:F2}x) | " +
                $"hornet={hornetT90:F3}s condor={condorT90:F3}s (ratio={condorT90 / hornetT90:F2}x) | " +
                $"jackal={jackalT90:F3}s mammoth={mammothT90:F3}s (ratio={mammothT90 / jackalT90:F2}x)");

            Assert.True(ferretT90 > 0f && anvilT90 > 0f && anvilT90 / ferretT90 >= 1.40f,
                $"Expected Anvil/Ferret partial-steer t90 ratio >= 1.40x (got {anvilT90:F3}s / {ferretT90:F3}s = {anvilT90 / ferretT90:F2}x)");
            Assert.True(hornetT90 > 0f && condorT90 > 0f && condorT90 / hornetT90 >= 1.20f,
                $"Expected Condor/Hornet partial-steer t90 ratio >= 1.20x (got {condorT90:F3}s / {hornetT90:F3}s = {condorT90 / hornetT90:F2}x)");
            Assert.True(jackalT90 > 0f && mammothT90 > 0f && mammothT90 / jackalT90 >= 1.40f,
                $"Expected Mammoth/Jackal moving partial-steer t90 ratio >= 1.40x (got {mammothT90:F3}s / {jackalT90:F3}s = {mammothT90 / jackalT90:F2}x)");
        }

        private static (TerrainField Terrain, float[] Heights, int GridRes, float CellSize, float MinY, float MaxY) MakeSyntheticFlatTerrain()
        {
            const float sizeMeters = 400f;
            const int gridRes = 201;
            const float cellSize = sizeMeters / (gridRes - 1);
            var heights = new float[gridRes * gridRes];
            var terrain = TerrainField.LoadHeightmap(sizeMeters, gridRes, heights, -10f, 10f, seed: 1UL);
            return (terrain, heights, gridRes, cellSize, -10f, 10f);
        }

        private static (Box3DSoaWorld World, Box3DSoaBodyHandle Body, WalkerState Walker, ChassisGrid Grid) SpawnWalkerOnFlatTerrain(
            ChassisSpec spec,
            in (TerrainField Terrain, float[] Heights, int GridRes, float CellSize, float MinY, float MaxY) flat,
            float startX,
            float startZ)
        {
            var world = new Box3DSoaWorld(capacity: 8, gravityX: 0f, gravityY: -20f, gravityZ: 0f);
            float half = flat.Terrain.MapHalfExtent;
            world.AddStaticHeightField(
                1UL,
                (-half, 0f, -half),
                flat.Heights,
                flat.GridRes,
                flat.GridRes,
                (flat.CellSize, 1.0f, flat.CellSize),
                flat.MinY,
                flat.MaxY,
                friction: 0.15f,
                restitution: 0.0f);

            WalkerLocomotion.GetWalkerCapsuleParams(spec, out float capR, out float capHalfL);
            float density = WalkerLocomotion.GetWalkerCapsuleDensity(spec, capR, capHalfL);
            Quaternion q0 = Quaternion.Identity;
            float spawnY = flat.Terrain.SampleHeight(startX, startZ) + capR + capHalfL + 0.02f;
            var body = world.AddCapsule(
                1000UL,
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

            var grid = new ChassisGrid(spec);
            PinEngineWarm(grid);
            var ws = new WalkerState(spec);
            ws.InitializePose(new Vector3(startX, spawnY, startZ), q0, world.View.Mass[body.Lane], flat.Terrain, world, body.Lane);
            return (world, body, ws, grid);
        }

        [Fact]
        public void All7Walkers_PelvisOffsetWireRoundTrip_NeverSaturatesOrHovers()
        {
            var allWalkers = new[]
            {
                Catalog.Kestrel, Catalog.Raptor, Catalog.Spectre,
                Catalog.Manticore, Catalog.Breaker, Catalog.Paladin, Catalog.Bastion
            };
            var failures = new List<string>();
            var pvsWalkers = new NetWalkerEntry[1];

            foreach (var spec in allWalkers)
            {
                foreach (var mode in new[] { "FwdCruise", "ZigZagSprint" })
                {
                    using var session = CreateIsolatedSession(spec);
                    var c = session.State.Contenders[0];
                    var ws = session.GetWalkerState(true, c.Id)!;

                    float maxAbsPelvisY = 0f;
                    float minPelvisY = float.PositiveInfinity;
                    float maxWireErr = 0f;
                    int saturatedTicks = 0;

                    for (int t = 0; t < 240; t++)
                    {
                        PinEngineWarm(c.Grid);
                        float steer = mode == "ZigZagSprint" ? MathF.Sin(t * 0.14f) * 0.9f : 0f;
                        session.SetHumanInput(0, new PlayerInput(
                            Throttle: 1f,
                            Steer: steer,
                            AimWorldX: c.X,
                            AimWorldZ: c.Z + 100f,
                            Fire: false,
                            InteractPickup: false,
                            Brake: false));
                        session.Step();

                        float py = ws.PelvisOffset.Y;
                        if (MathF.Abs(py) > maxAbsPelvisY) maxAbsPelvisY = MathF.Abs(py);
                        if (py < minPelvisY) minPelvisY = py;

                        pvsWalkers[0] = new NetWalkerEntry
                        {
                            IsContender = true,
                            EntityId = (byte)c.Id,
                            Snapshot = ws.CurrSnap
                        };
                        byte[] encoded = SnapshotCodec.EncodeCorePvs(
                            matchGeneration: 1,
                            snapshotSeq: (uint)(t + 1),
                            simTick: (uint)(t + 1),
                            simTime: (t + 1) * ArenaSession.FixedDt,
                            ackedInputSeq: (uint)(t + 1),
                            echoSendMs: 1,
                            safeRadius: 200f,
                            phase: MatchPhase.Active,
                            winnerContenderId: null,
                            detectedByCount: 0,
                            contenderPvsMask: 0,
                            localContender: c,
                            localAngVel: Vector3.Zero,
                            pvsContenders: Array.Empty<NetContenderState>(),
                            pvsWalkers: pvsWalkers,
                            combatSpectators: Array.Empty<NetSpectatorState>(),
                            out _);

                        Assert.True(SnapshotCodec.TryDecodeCorePvs(encoded, out var decoded));
                        Assert.Single(decoded.Walkers);
                        Vector3 decPelvis = decoded.Walkers[0].Snapshot.PelvisOffset;
                        float err = Vector3.Distance(ws.CurrSnap.PelvisOffset, decPelvis);
                        if (err > maxWireErr) maxWireErr = err;
                        if (MathF.Abs(decPelvis.Y) >= 1.265f) saturatedTicks++;
                    }

                    float rideH = ws.Geom.ModelRideHeight * ws.GeomScale;
                    float maxR0 = ws.Geom.Legs[0].MaxLegReach * ws.GeomScale;
                    _output.WriteLine(
                        $"[WirePelvis {mode,-12}] {spec.Id,-10} scale={ws.GeomScale:F3} rideH={rideH:F2}m maxR0={maxR0:F2}m maxSpd={spec.MaxSpeed:F0} " +
                        $"minPelvisY={minPelvisY:F3}m maxAbsY={maxAbsPelvisY:F3}m maxWireErr={maxWireErr:F4}m satTicks={saturatedTicks}");

                    if (maxAbsPelvisY > 1.20f)
                        failures.Add($"{spec.Id} [{mode}]: maxAbsPelvisY={maxAbsPelvisY:F3}m > 1.20m");
                    if (maxAbsPelvisY > rideH * 0.185f)
                        failures.Add($"{spec.Id} [{mode}]: maxAbsPelvisY={maxAbsPelvisY:F3}m > 0.185*rideH ({rideH * 0.185f:F3}m)");
                    if (maxWireErr >= 0.03f)
                        failures.Add($"{spec.Id} [{mode}]: wire PelvisOffset error {maxWireErr:F4}m >= 0.03m");
                    if (saturatedTicks > 0)
                        failures.Add($"{spec.Id} [{mode}]: PelvisOffset.Y saturated at +-1.27m for {saturatedTicks} ticks");
                }
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        [Fact]
        public void All7Walkers_PureFlatAndDesert_TurnAndZigZag_KeepSlipUnder8cm_ZeroPlantedZero_PelvisBounded()
        {
            var allWalkers = new[]
            {
                Catalog.Kestrel, Catalog.Raptor, Catalog.Spectre,
                Catalog.Manticore, Catalog.Breaker, Catalog.Paladin, Catalog.Bastion
            };
            var flat = MakeSyntheticFlatTerrain();
            var failures = new List<string>();

            void RunFlatCase(string label, ChassisSpec spec, Func<int, Vector3, float, float, (float Throttle, float Steer)> inputFn, int ticks)
            {
                var (world, body, ws, grid) = SpawnWalkerOnFlatTerrain(spec, flat, 0f, -60f);
                using (world)
                {
                    int lane = body.Lane;
                    var view = world.View;
                    float startX = 0f, startZ = -60f;
                    int zeroPlanted = 0;
                    float maxAbsPelvisY = 0f;

                    for (int t = 0; t < ticks; t++)
                    {
                        PinEngineWarm(grid);
                        var pos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
                        var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                        var fwd = Vector3.Transform(Vector3.UnitZ, q);
                        fwd.Y = 0f;
                        fwd = fwd.LengthSquared() < 1e-4f ? Vector3.UnitZ : Vector3.Normalize(fwd);

                        var (thr, str) = inputFn(t, pos, startX, startZ);
                        float maxSpd = MathF.Max(4f, grid.Spec.MaxSpeed) * grid.LegIntegrity;
                        WalkerLocomotion.PreStepWalker(
                            ws, grid, flat.Terrain, world, body, view.Mass[lane],
                            fwd * (thr * maxSpd), -str * grid.ComputeTurnRate(), false, ArenaSession.FixedDt);
                        world.Step(ArenaSession.FixedDt, ArenaSession.SubStepCount);
                        WalkerLocomotion.PostStepWalker(
                            ws, grid, flat.Terrain, world, body, view.Mass[lane], ArenaSession.FixedDt);

                        if (ws.Grounded && !ws.IsAirborne)
                        {
                            int pl = 0;
                            for (int i = 0; i < ws.Geom.LegCount; i++) if (ws.Planted[i]) pl++;
                            if (pl == 0) zeroPlanted++;
                        }
                        if (MathF.Abs(ws.PelvisOffset.Y) > maxAbsPelvisY) maxAbsPelvisY = MathF.Abs(ws.PelvisOffset.Y);
                    }

                    _output.WriteLine(
                        $"[Flat0 {label,-14}] {spec.Id,-10} slip={ws.MaxFootSlipM:F4}m 0pl={zeroPlanted} maxAbsPelvisY={maxAbsPelvisY:F3}m");
                    if (ws.MaxFootSlipM >= 0.08f)
                        failures.Add($"Flat0 {spec.Id} [{label}]: MaxFootSlipM={ws.MaxFootSlipM:F4}m >= 0.08m");
                    if (zeroPlanted > 0)
                        failures.Add($"Flat0 {spec.Id} [{label}]: zeroPlantedTicks={zeroPlanted}");
                    if (maxAbsPelvisY > 1.20f)
                        failures.Add($"Flat0 {spec.Id} [{label}]: maxAbsPelvisY={maxAbsPelvisY:F3}m > 1.20m");
                }
            }

            void RunDesertCase(string label, ChassisSpec spec, Func<int, ContenderState, float, float, (float Throttle, float Steer)> inputFn, int ticks)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                var ws = session.GetWalkerState(true, c.Id)!;
                float startX = c.X, startZ = c.Z;
                int zeroPlanted = 0;
                float maxAbsPelvisY = 0f;

                for (int t = 0; t < ticks; t++)
                {
                    PinEngineWarm(c.Grid);
                    var (thr, str) = inputFn(t, c, startX, startZ);
                    session.SetHumanInput(0, new PlayerInput(thr, str, c.X, c.Z + 100f, false, false, false));
                    session.Step();

                    if (ws.Grounded && !ws.IsAirborne)
                    {
                        int pl = 0;
                        for (int i = 0; i < ws.Geom.LegCount; i++) if (ws.Planted[i]) pl++;
                        if (pl == 0) zeroPlanted++;
                    }
                    if (MathF.Abs(ws.PelvisOffset.Y) > maxAbsPelvisY) maxAbsPelvisY = MathF.Abs(ws.PelvisOffset.Y);
                }

                _output.WriteLine(
                    $"[Desert {label,-13}] {spec.Id,-10} slip={ws.MaxFootSlipM:F4}m 0pl={zeroPlanted} maxAbsPelvisY={maxAbsPelvisY:F3}m");
                if (ws.MaxFootSlipM >= 0.08f)
                    failures.Add($"Desert {spec.Id} [{label}]: MaxFootSlipM={ws.MaxFootSlipM:F4}m >= 0.08m");
                if (zeroPlanted > 0)
                    failures.Add($"Desert {spec.Id} [{label}]: zeroPlantedTicks={zeroPlanted}");
                if (maxAbsPelvisY > 1.20f)
                    failures.Add($"Desert {spec.Id} [{label}]: maxAbsPelvisY={maxAbsPelvisY:F3}m > 1.20m");
            }

            foreach (var spec in allWalkers)
            {
                RunFlatCase("FwdCruise", spec, (_, _, _, _) => (1f, 0f), ticks: 240);

                bool revOnlyFlat = false;
                RunFlatCase("SustainedRev", spec, (_, pos, _, sz) =>
                {
                    if (!revOnlyFlat && (pos.Z - sz) >= 4.0f) revOnlyFlat = true;
                    return (revOnlyFlat ? -1f : 1f, 0f);
                }, ticks: 300);

                bool revFlat = false;
                RunFlatCase("4m->Rev->T0.6", spec, (t, pos, _, sz) =>
                {
                    if (!revFlat && (pos.Z - sz) >= 4.0f) revFlat = true;
                    return (revFlat ? -1f : 1f, t > 180 ? 0.6f : 0f);
                }, ticks: 300);

                RunFlatCase("ZigZagSprint", spec, (t, _, _, _) =>
                    (1f, MathF.Sin(t * 0.14f) * 0.9f), ticks: 240);

                bool revDesert = false;
                RunDesertCase("4m->Rev->T0.6", spec, (t, c, _, sz) =>
                {
                    if (!revDesert && (c.Z - sz) >= 4.0f) revDesert = true;
                    return (revDesert ? -1f : 1f, t > 180 ? 0.6f : 0f);
                }, ticks: 300);

                RunDesertCase("ZigZagSprint", spec, (t, _, _, _) =>
                    (1f, MathF.Sin(t * 0.14f) * 0.9f), ticks: 240);
            }

            // Confirm Breaker & Kestrel retain heavy >= 0.21s step cadence at normal walk/peek speed (<= 16 m/s)
            foreach (var spec in new[] { Catalog.Breaker, Catalog.Kestrel })
            {
                var (world, body, ws, grid) = SpawnWalkerOnFlatTerrain(spec, flat, 0f, -60f);
                using (world)
                {
                    int lane = body.Lane;
                    var view = world.View;
                    bool prevP0 = ws.Planted[0];
                    float lastT = -1f;
                    double durSum = 0.0;
                    int durCount = 0;
                    for (int t = 0; t < 240; t++)
                    {
                        WalkerLocomotion.PreStepWalker(
                            ws, grid, flat.Terrain, world, body, view.Mass[lane],
                            new Vector3(0f, 0f, 14.0f), 0f, false, ArenaSession.FixedDt);
                        world.Step(ArenaSession.FixedDt, ArenaSession.SubStepCount);
                        WalkerLocomotion.PostStepWalker(
                            ws, grid, flat.Terrain, world, body, view.Mass[lane], ArenaSession.FixedDt);

                        if (t >= 60)
                        {
                            bool curP0 = ws.Planted[0];
                            if (!prevP0 && curP0)
                            {
                                if (lastT >= 0f)
                                {
                                    durSum += (ws.SimTime - lastT) * 0.5f;
                                    durCount++;
                                }
                                lastT = ws.SimTime;
                            }
                            prevP0 = curP0;
                        }
                        else
                        {
                            prevP0 = ws.Planted[0];
                        }
                    }
                    float avgWalkDur = durCount > 0 ? (float)(durSum / durCount) : 0f;
                    _output.WriteLine($"[Walk14m/s Cadence] {spec.Id,-10} avgStepDur={avgWalkDur:F3}s slip={ws.MaxFootSlipM:F4}m");
                    if (avgWalkDur < 0.21f)
                        failures.Add($"{spec.Id}: walk/peek 14m/s stepDur={avgWalkDur:F3}s < 0.21s");
                    if (ws.MaxFootSlipM >= 0.08f)
                        failures.Add($"{spec.Id}: walk/peek 14m/s MaxFootSlipM={ws.MaxFootSlipM:F4}m >= 0.08m");
                }
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        [Fact]
        public void FlatGround_SpaceSteerChain_AndContinuousSpaceJiggle_AlwaysArmReversalDwell()
        {
            var specs = new[] { Catalog.Spectre, Catalog.Paladin, Catalog.Jackal, Catalog.Anvil };
            var failures = new List<string>();

            // A. 1-tick [Space]+Steer=0.5 -> Hold [Space]+S chain must arm dwell and never undercut 1.0 m backout
            foreach (var spec in specs)
            {
                float RunBackout1m(bool useSpaceSteerChain, out int dwellTicks, out float peakHoldSec)
                {
                    using var session = CreateIsolatedSession(spec);
                    var c = session.State.Contenders[0];
                    var ws = spec.IsWalker ? session.GetWalkerState(true, c.Id) : null;

                    // Roll forward > 4 m to establish committed forward drive
                    for (int t = 0; t < 180; t++)
                    {
                        PinEngineWarm(c.Grid);
                        session.SetHumanInput(0, new PlayerInput(1f, 0f, c.X, c.Z + 100f, false, false, false, 0f));
                        session.Step();
                    }

                    // Brake down to low speed (<= 2.2 m/s), then optionally fire 1-tick [Space]+Steer=0.5 and hold [Space]+S
                    bool chainTriggered = false;
                    bool chainHoldingSpaceS = false;
                    float peakZ = c.Z;
                    dwellTicks = 0;
                    peakHoldSec = 0f;

                    for (int t = 0; t < 360; t++)
                    {
                        PinEngineWarm(c.Grid);
                        if (c.Z > peakZ) peakZ = c.Z;

                        PlayerInput input;
                        if (useSpaceSteerChain && !chainTriggered && c.Speed <= 2.2f && c.Speed >= 0.10f)
                        {
                            chainTriggered = true;
                            chainHoldingSpaceS = true;
                            input = new PlayerInput(0f, 0.5f, c.X, c.Z + 100f, false, false, Brake: false, VerticalThrottle: 1f);
                        }
                        else if (chainHoldingSpaceS)
                        {
                            input = new PlayerInput(-1f, 0f, c.X, c.Z + 100f, false, false, Brake: false, VerticalThrottle: 1f);
                        }
                        else
                        {
                            input = new PlayerInput(-1f, 0f, c.X, c.Z + 100f, false, false, Brake: false, VerticalThrottle: 0f);
                        }

                        session.SetHumanInput(0, input);
                        session.Step();

                        if (ws is null)
                        {
                            float hold = c.DriveReversalHoldTimer;
                            if (hold > 0f)
                            {
                                dwellTicks++;
                                if (hold > peakHoldSec) peakHoldSec = hold;
                            }
                        }
                        else if (ws.Grounded)
                        {
                            int planted = 0;
                            for (int i = 0; i < ws.Geom.LegCount; i++)
                                if (ws.Planted[i] && !ws.IsSwinging[i]) planted++;
                            if (planted < (ws.Geom.LegCount == 2 ? 1 : 2)) dwellTicks++;
                        }
                        if (c.Z > peakZ) peakZ = c.Z;
                        if (peakZ - c.Z >= 1.0f)
                        {
                            return (t + 1) * ArenaSession.FixedDt;
                        }
                    }
                    return -1f;
                }

                float normalBackout = RunBackout1m(false, out int normalDwell, out float normalPeakHold);
                float chainBackout = RunBackout1m(true, out int chainDwell, out float chainPeakHold);
                _output.WriteLine(
                    $"[SpaceSteer->SpaceS] {spec.Id,-10} normal={normalBackout:F3}s (dwell/floats={normalDwell}, peakHold={normalPeakHold:F3}s) " +
                    $"chain={chainBackout:F3}s (dwell/floats={chainDwell}, peakHold={chainPeakHold:F3}s) delta={(chainBackout - normalBackout):+0.000;-0.000}s");

                if (normalBackout <= 0f || chainBackout <= 0f)
                    failures.Add($"{spec.Id}: failed 1.0m backout (normal={normalBackout:F3}s, chain={chainBackout:F3}s)");
                if (spec.IsWalker)
                {
                    if (normalDwell > 0 || chainDwell > 0)
                        failures.Add($"{spec.Id}: walker grounded float ticks detected (normal={normalDwell}, chain={chainDwell})");
                }
                else
                {
                    if (chainDwell < 8 || chainPeakHold <= 0.10f)
                        failures.Add($"{spec.Id}: [Space]+Steer->[Space]+S skipped dwell (dwell={chainDwell}, peakHold={chainPeakHold:F3}s)");
                }
                if (chainBackout < normalBackout - ArenaSession.FixedDt)
                    failures.Add($"{spec.Id}: [Space]+Steer->[Space]+S undercut 1.0m backout ({chainBackout:F3}s < normal {normalBackout:F3}s)");
            }

            // B. Continuous [Space] held while alternating W <-> S (2m jiggle) on flat ground MUST preserve foot anchoring (walkers) / arm dwell (ground drive)
            foreach (var spec in specs)
            {
                using var session = CreateIsolatedSession(spec);
                var c = session.State.Contenders[0];
                var ws = spec.IsWalker ? session.GetWalkerState(true, c.Id) : null;
                float startZ = c.Z;
                int dir = 1;
                int reversals = 0;
                int dwellTicks = 0;
                int walkerFloatTicks = 0;
                float peakHoldSec = 0f;
                float prevSpeed = c.Speed;
                float maxDecel = 0f;

                for (int t = 0; t < 720 && reversals < 4; t++)
                {
                    PinEngineWarm(c.Grid);
                    float disp = c.Z - startZ;
                    if (dir == 1 && disp >= 2.0f) { dir = -1; reversals++; }
                    else if (dir == -1 && disp <= 0.1f) { dir = 1; reversals++; }

                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: dir,
                        Steer: 0f,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false,
                        VerticalThrottle: 1f));
                    session.Step();

                    float decel = (prevSpeed - c.Speed) / ArenaSession.FixedDt;
                    if (decel > maxDecel) maxDecel = decel;
                    prevSpeed = c.Speed;

                    if (ws is null)
                    {
                        float hold = c.DriveReversalHoldTimer;
                        if (hold > 0f)
                        {
                            dwellTicks++;
                            if (hold > peakHoldSec) peakHoldSec = hold;
                        }
                    }
                    else if (ws.Grounded)
                    {
                        int planted = 0;
                        for (int i = 0; i < ws.Geom.LegCount; i++)
                            if (ws.Planted[i] && !ws.IsSwinging[i]) planted++;
                        if (planted < (ws.Geom.LegCount == 2 ? 1 : 2)) walkerFloatTicks++;
                    }
                }

                _output.WriteLine(
                    $"[ContinuousSpace Jiggle] {spec.Id,-10} reversals={reversals} dwellTicks={dwellTicks} walkerFloats={walkerFloatTicks} maxDecel={maxDecel:F1}m/s^2");

                if (reversals < 2)
                    failures.Add($"{spec.Id}: continuous [Space] 2m jiggle only achieved {reversals} reversals");
                if (maxDecel > 60.0f)
                    failures.Add($"{spec.Id}: continuous [Space] jiggle caused air-brake {maxDecel:F1} m/s^2 > 60 m/s^2");
                if (ws is not null)
                {
                    if (walkerFloatTicks > 0)
                        failures.Add($"{spec.Id}: continuous [Space] jiggle had {walkerFloatTicks} grounded float ticks");
                }
                else
                {
                    if (dwellTicks < 10 || peakHoldSec <= 0.10f)
                        failures.Add($"{spec.Id}: continuous [Space] W<->S jiggle bypassed dwell (dwellTicks={dwellTicks}, peakHold={peakHoldSec:F3}s)");
                }
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        [Fact]
        public void SionCurbAndPlinthTraversal_ZeroGroundedFloatTicks_AndBastionSlipUnder8cm()
        {
            var specs = new[] { Catalog.Kestrel, Catalog.Breaker, Catalog.Bastion };
            var failures = new List<string>();

            foreach (var spec in specs)
            {
                using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
                for (int i = 1; i < session.State.Contenders.Count; i++)
                {
                    session.SetContenderPose(i, 500f + i * 18f, 500f, 0f);
                }
                session.SetContenderPose(0, 0f, -40f, 0f);
                var c = session.State.Contenders[0];
                if (!string.Equals(c.Grid.Spec.Id, spec.Id, StringComparison.Ordinal))
                {
                    session.State.SpawnChassisDrop(0f, -40f, spec);
                    Assert.True(session.TrySwapNearbyChassis(0), $"Failed swap to {spec.Id} on Sion");
                }
                session.SetContenderPose(0, 0f, -40f, 0f);
                PinEngineWarm(c.Grid);

                var ws = session.GetWalkerState(true, c.Id)!;
                int nLegs = ws.Geom.LegCount;
                var prevFoot = new Vector3[nLegs];
                var prevPlanted = new bool[nLegs];
                var unplSec = new float[nLegs];
                for (int i = 0; i < nLegs; i++)
                {
                    prevFoot[i] = ws.FootSole[i];
                    prevPlanted[i] = ws.Planted[i];
                }
                int zeroPlantedGroundedTicks = 0;
                int zombieHangTicks = 0;
                float maxUnplantedSec = 0f;
                float maxTruePlantedSlipXZ = 0f;
                float minPlantedLoadG = float.PositiveInfinity;
                int falseFootstepArmTicks = 0;
                var footTracker = new RustToDust.Client.WalkerFootstepTracker();
                var footPulses = new List<RustToDust.Client.FootstepPulse>(4);
                int spuriousFootstepPulses = 0;
                int steadyAllPlantedTicks = 0;

                for (int t = 0; t < 480; t++)
                {
                    PinEngineWarm(c.Grid);
                    float throttle = t < 240 ? 1f : -1f;
                    float steer = MathF.Sin(t * 0.08f) * 0.65f;
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: throttle,
                        Steer: steer,
                        AimWorldX: c.X,
                        AimWorldZ: c.Z + 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    bool allStayPlanted = ws.Grounded && !ws.IsAirborne;
                    for (int i = 0; i < nLegs; i++)
                    {
                        if (!prevPlanted[i] || !ws.Planted[i]) allStayPlanted = false;
                    }
                    steadyAllPlantedTicks = allStayPlanted ? steadyAllPlantedTicks + 1 : 0;
                    footPulses.Clear();
                    footTracker.StepActor(
                        isContender: true,
                        entityId: c.Id,
                        chassisId: spec.Id,
                        massKg: spec.MassKg,
                        in ws.CurrSnap,
                        session.State.Terrain,
                        ArenaSession.FixedDt,
                        footPulses);
                    if (steadyAllPlantedTicks >= 12 && footPulses.Count > 0)
                    {
                        spuriousFootstepPulses += footPulses.Count;
                    }

                    if (ws.Grounded && !ws.IsAirborne)
                    {
                        int plantedCount = 0;
                        for (int i = 0; i < nLegs; i++)
                        {
                            if (ws.Planted[i])
                            {
                                plantedCount++;
                                if (ws.LoadG[i] < minPlantedLoadG) minPlantedLoadG = ws.LoadG[i];
                                if (ws.LoadG[i] < RustToDust.Client.WalkerFootstepTracker.ArmLoadGThreshold) falseFootstepArmTicks++;
                            }
                            if (!ws.Planted[i] && !ws.IsSwinging[i]) zombieHangTicks++;
                            if (!ws.Planted[i])
                            {
                                unplSec[i] += ArenaSession.FixedDt;
                                if (unplSec[i] > maxUnplantedSec) maxUnplantedSec = unplSec[i];
                            }
                            else unplSec[i] = 0f;
                            if (prevPlanted[i] && ws.Planted[i])
                            {
                                float slipXZ = Vector2.Distance(
                                    new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z),
                                    new Vector2(prevFoot[i].X, prevFoot[i].Z));
                                if (slipXZ > maxTruePlantedSlipXZ) maxTruePlantedSlipXZ = slipXZ;
                            }
                        }
                        if (plantedCount == 0) zeroPlantedGroundedTicks++;
                    }
                    else
                    {
                        Array.Clear(unplSec, 0, nLegs);
                    }
                    for (int i = 0; i < nLegs; i++)
                    {
                        prevFoot[i] = ws.FootSole[i];
                        prevPlanted[i] = ws.Planted[i];
                    }
                }

                _output.WriteLine(
                    $"[Sion Curb/Plinth] {spec.Id,-10} endPos=({c.X:F1},{c.Y:F1},{c.Z:F1}) maxFootSlip={ws.MaxFootSlipM:F4}m trueSlip={maxTruePlantedSlipXZ:F4}m maxUnpl={maxUnplantedSec:F3}s minLoadG={minPlantedLoadG:F3} falseArm={falseFootstepArmTicks} spurious={spuriousFootstepPulses} zombie={zombieHangTicks} zeroPlantedGrounded={zeroPlantedGroundedTicks}");

                if (zeroPlantedGroundedTicks > 0)
                    failures.Add($"Sion {spec.Id}: grounded walker had 0 planted legs for {zeroPlantedGroundedTicks} ticks");
                if (zombieHangTicks > 0)
                    failures.Add($"Sion {spec.Id}: zombie !Planted && !IsSwinging hang for {zombieHangTicks} leg-ticks");
                if (maxUnplantedSec > 0.36f)
                    failures.Add($"Sion {spec.Id}: real unplanted duration {maxUnplantedSec:F3}s > 0.36s");
                if (minPlantedLoadG < 0.20f || falseFootstepArmTicks > 0 || spuriousFootstepPulses > 0)
                    failures.Add($"Sion {spec.Id}: planted LoadG false-armed FootstepTracker (minLoadG={minPlantedLoadG:F3}, falseArm={falseFootstepArmTicks}, spurious={spuriousFootstepPulses})");
                if (ws.MaxFootSlipM >= 0.08f || maxTruePlantedSlipXZ >= 0.08f)
                    failures.Add($"Sion {spec.Id}: foot slip >= 0.08m (ws={ws.MaxFootSlipM:F4}m, true={maxTruePlantedSlipXZ:F4}m)");
            }

            // Turret-aim independence under centripetal sprint-turn cap
            {
                using var sprintAimSession = CreateIsolatedSession(Catalog.Spectre);
                var sc = sprintAimSession.State.Contenders[0];
                var tracker = new PhysicalAimTracker();
                tracker.Reset(sc.Yaw);
                for (int t = 0; t < 120; t++)
                {
                    PinEngineWarm(sc.Grid);
                    float steer = t >= 60 ? 1.0f : 0f;
                    float aimX = sc.X + 80f;
                    float aimZ = sc.Z;
                    sprintAimSession.SetHumanInput(0, new PlayerInput(1.0f, steer, aimX, aimZ, false, false, false));
                    sprintAimSession.Step();
                    int lane = sprintAimSession.GetContenderBody(sc.Id)!.Value.Lane;
                    float hullYawRate = sprintAimSession.World.View.AngularVelocityY[lane];
                    var eye = new Vector3(sc.X, MatchRules.GetObserverEyeY(sc.Y, sc.Grid.Spec), sc.Z);
                    AimTrackerHelper.StepTrackedAim(
                        ref tracker, sc.Grid.Spec, sc.Grid.CoreHp, sc.Grid.MaxCoreHp,
                        eye, sc.Yaw, sc.Speed, hullYawRate, 99, new Vector3(aimX, eye.Y, aimZ), Vector3.Zero,
                        ArenaSession.FixedDt, out _, out _, out _, out _);
                }
                float aimErr = MathF.Abs(MatchRules.NormalizeAngle(tracker.AimYawWorld - MathF.PI * 0.5f));
                if (aimErr >= 0.25f)
                    failures.Add($"Spectre turret aim failed under centripetal sprint-turn cap: err={aimErr:F3}rad");
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }
    }
}
