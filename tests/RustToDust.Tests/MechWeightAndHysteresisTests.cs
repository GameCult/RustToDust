using System;
using System.Collections.Generic;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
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
                c0.TargetHoverAltAgl = 14f;
                session.SetContenderPose(0, 0f, 0f, 0f);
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

                // Phase 2: Slam full reverse Throttle = -1.0 and measure t0_rev, t90_rev, and plant dwell
                float t0Rev = -1f;
                float t90Rev = -1f;
                bool sawReversalHold = false;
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

                    if (ws.ReversalHoldTimer > 0f)
                    {
                        sawReversalHold = true;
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

                Assert.True(sawReversalHold, $"{spec.Id}: expected zero-cross plant dwell ReversalHoldTimer > 0");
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
                Assert.True(t90Rev >= 3.0f || t90Rev < 0f, $"{spec.Id}: reversal {t90Rev:F3}s < 3.0s");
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
                (Catalog.Jackal,  0.65f, 0.35f),
                (Catalog.Anvil,   0.22f, 0.70f),
                (Catalog.Hornet,  0.65f, 0.25f),
                (Catalog.Condor,  0.40f, 0.42f),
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

            Assert.True(yawRevSecById["paladin"] > yawRevSecById["spectre"] && yawRevSecById["spectre"] > yawRevSecById["kestrel"],
                $"Walkers must be mass-ordered: Paladin={yawRevSecById["paladin"]:F3}s > Spectre={yawRevSecById["spectre"]:F3}s > Kestrel={yawRevSecById["kestrel"]:F3}s");
            Assert.True(yawRevSecById["anvil"] > yawRevSecById["jackal"],
                $"Ground must be mass-ordered: Anvil={yawRevSecById["anvil"]:F3}s > Jackal={yawRevSecById["jackal"]:F3}s");
            Assert.True(yawRevSecById["condor"] > yawRevSecById["hornet"],
                $"VTOL must be mass-ordered: Condor={yawRevSecById["condor"]:F3}s > Hornet={yawRevSecById["hornet"]:F3}s");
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

                Assert.True(hullYaw < 0.40f && MathF.Abs(hullYawAtTracer) < 0.40f,
                    $"{spec.Id}: hull should lag < 0.40 rad while weapon tracks +X (hullYaw={hullYaw:F3}, atShot={hullYawAtTracer:F3})");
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
            Assert.Equal(5, ServerMatchHost.ProtocolVersion);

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
            foreach (var spec in new[] { Catalog.Spectre, Catalog.Anvil })
            {
                using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
                var serverEp = new IPEndPoint(IPAddress.Loopback, host.BoundPort);
                using var client = new RemoteArenaSession(serverEp, "WeightClient");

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

                    Thread.Sleep(1);
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    Thread.Sleep(1);
                    client.BeginRenderFrame(1.0 / 60.0, 1f);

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
                    Thread.Sleep(1);
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    Thread.Sleep(1);
                    client.BeginRenderFrame(1.0 / 60.0, 1f);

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
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    Thread.Sleep(1);
                    client.BeginRenderFrame(1.0 / 60.0, 1f);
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
    }
}
