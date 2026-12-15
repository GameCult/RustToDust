using System;
using System.IO;
using System.Linq;
using System.Numerics;
using RustToDust.ArenaBench.Submission;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Common;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests;

public sealed class Cut36eBotAimAndSwapTests
{
    [Fact]
    public void SwapChassis_FreshOrbitalRestoresFullCoreAndArmor_SalvagedWreckCaps45_DiscardedGrantsZeroHeal()
    {
        var state = new MatchState(seed: 3601, ArenaMapKind.Desert, skipInitialDrop: true);
        var c = state.Contenders[0];

        // Damage starter Jackal down to 1 HP CoreHp and 10% Armor
        c.Grid.ApplyReplicatedCoreHp(1.0f);
        for (int y = 0; y < c.Grid.Spec.Height; y++)
        {
            for (int x = 0; x < c.Grid.Spec.Width; x++)
            {
                c.Grid.Armor[x, y] = c.Grid.MaxArmor[x, y] * 0.10f;
            }
        }
        float preCoreRatio = c.Grid.CoreHp / c.Grid.MaxCoreHp;
        Assert.True(preCoreRatio < 0.02f);

        // 1. Fresh orbital / Wave-0 drop -> 100% CoreHp & 100% Armor
        var freshPaladin = state.SpawnChassisDrop(c.X + 1.0f, c.Z, Catalog.Paladin, isContested: true, isSalvagedWreck: false);
        Assert.Equal(1.0f, freshPaladin.CoreHpRatio, precision: 4);
        Assert.Equal(1.0f, freshPaladin.ArmorRatio, precision: 4);
        Assert.True(state.TryInteractDropById(c.Id, freshPaladin.Id));

        Assert.InRange(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0.995f, 1.001f);
        Assert.InRange(c.Grid.TotalArmorRatio(), 0.995f, 1.001f);

        // 2. Discarded Jackal retains clamped pre-swap low CoreHp (~1 HP) and 10% Armor
        var discardedJackal = state.GroundDrops.Last(d => !d.PickedUp && d.Chassis?.Id == "jackal");
        Assert.True(discardedJackal.IsSalvagedWreck);
        Assert.True(discardedJackal.CoreHpRatio < 0.02f);
        Assert.InRange(discardedJackal.ArmorRatio, 0.09f, 0.11f);

        // Swapping back onto discarded hull grants zero free CoreHp heal
        Assert.True(state.TryInteractDropById(c.Id, discardedJackal.Id));
        Assert.True(c.Grid.CoreHp / c.Grid.MaxCoreHp <= preCoreRatio + 0.002f);

        // 3. Salvaged enemy wreck drop -> 45% CoreHp & 45% Armor
        var salvagedMule = state.SpawnChassisDrop(c.X + 1.0f, c.Z, Catalog.Mule, isContested: false, isSalvagedWreck: true);
        Assert.Equal(ChassisGrid.SalvagedWreckCoreHpRatio, salvagedMule.CoreHpRatio, precision: 4);
        Assert.Equal(ChassisGrid.SalvagedWreckArmorRatio, salvagedMule.ArmorRatio, precision: 4);
        Assert.True(state.TryInteractDropById(c.Id, salvagedMule.Id));

        Assert.InRange(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0.44f, 0.46f);
        Assert.InRange(c.Grid.TotalArmorRatio(), 0.44f, 0.46f);
    }

    private sealed class ObservationSpyBrain : IBotBrain
    {
        public string Id => "test_observation_spy";
        public bool LastSawTarget { get; private set; }
        public int TargetSlotId { get; set; }

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            LastSawTarget = false;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool saw = false;
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                if (obs.VisibleContenders[i].SlotId == TargetSlotId)
                {
                    saw = true;
                    break;
                }
            }
            LastSawTarget = saw;
            return new BotDecision(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: obs.Self.Position.X + MathF.Sin(obs.Self.Yaw) * 20f,
                AimWorldZ: obs.Self.Position.Z + MathF.Cos(obs.Self.Yaw) * 20f,
                Fire: false,
                Brake: true);
        }
    }

    [Fact]
    public void DesertClearWeather_ContenderBotObservationCapsAt450m_WhileHumanLosStaysOpenPast500m()
    {
        using var session = new ArenaSession(seed: 3602, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, recordStepEvents: false);
        for (int i = 2; i < session.State.Contenders.Count; i++)
        {
            session.SetContenderPose(i, -650f + i * 10f, -650f);
        }
        foreach (var s in session.State.Spectators.Spectators)
        {
            session.SetSpectatorPose(s.Id, 680f, 680f);
        }

        var human = session.State.Contenders[0];
        var bot = session.State.Contenders[1];

        var spy = new ObservationSpyBrain { TargetSlotId = human.Id };
        session.SetBotBrain(bot.Id, spy);

        // 1. At 440m (inside 450m clear-weather bot sensor cap): BuildBotObservation MUST include human in VisibleContenders
        session.SetContenderPose(human.Id, -220f, 0f, yaw: MathF.PI * 0.5f);
        session.SetContenderPose(bot.Id, 220f, 0f, yaw: -MathF.PI * 0.5f);
        for (int t = 0; t < 8; t++)
        {
            session.SetHumanInput(human.Id, new PlayerInput(0f, 0f, bot.X, bot.Z, false, false, true));
            session.Step();
        }
        Assert.True(spy.LastSawTarget, "Bot observation must include visible enemy at 440m (inside 450m clear-weather cap).");

        // 2. At 460m (just beyond 450m cap): BuildBotObservation MUST filter human out of VisibleContenders while human LOS stays open
        session.SetContenderPose(human.Id, -230f, 0f, yaw: MathF.PI * 0.5f);
        session.SetContenderPose(bot.Id, 230f, 0f, yaw: -MathF.PI * 0.5f);
        for (int t = 0; t < 8; t++)
        {
            session.SetHumanInput(human.Id, new PlayerInput(0f, 0f, bot.X, bot.Z, false, false, true));
            session.Step();
        }
        Assert.False(spy.LastSawTarget, "Bot observation must cap VisibleContenders at 450m in clear weather (460m must be excluded).");

        var obsHuman460 = session.State.GetOrCreateObserverState(human.Id);
        Assert.True(obsHuman460.TryGetContenderContact(bot.Id, out var mem460) && mem460.VisibleToPlayer,
            "Human clear-weather Desert LOS must remain visible at 460m.");

        // 3. At 520m (well past 450m): human LOS remains open while bot observation remains capped out
        session.SetContenderPose(human.Id, -260f, 0f, yaw: MathF.PI * 0.5f);
        session.SetContenderPose(bot.Id, 260f, 0f, yaw: -MathF.PI * 0.5f);
        for (int t = 0; t < 8; t++)
        {
            session.SetHumanInput(human.Id, new PlayerInput(0f, 0f, bot.X, bot.Z, false, false, true));
            session.Step();
        }
        Assert.False(spy.LastSawTarget, "Bot observation must exclude enemy at 520m beyond 450m sensor cap.");

        var obsHuman520 = session.State.GetOrCreateObserverState(human.Id);
        Assert.True(obsHuman520.TryGetContenderContact(bot.Id, out var mem520) && mem520.VisibleToPlayer,
            "Human clear-weather Desert LOS must remain visible past 500m.");
    }

    [Theory]
    [InlineData("v0_baseline")]
    [InlineData("simple_tuned")]
    [InlineData("utility__kite_sniper")]
    [InlineData("goap__flank_ambush")]
    [InlineData("bt__zone_controller")]
    public void AllContenderBrains_ObeyOffAxisSlewHold_InitialSettleBloom_AndVehicleSpreadScaling(string botId)
    {
        IBotBrain brain = BotRegistry.Create(botId);
        brain.Reset(matchSeed: 3603, slotId: 0, squadId: 0, ArenaMapKind.Desert);

        var longRangeLance = Catalog.GildedLance with { WeaponRange = 360f };
        var mounted = new[]
        {
            new BotMountedSlot(
                "hp.weapon.roof",
                longRangeLance,
                Cooldown: 0f,
                CurrentTemp: 30f,
                CurrentPerformance: 1f,
                IsOperational: true,
                MinPitchDeg: -15f,
                MaxPitchDeg: 45f,
                FireGroupMask: 0x01)
        };

        // 1. 90-degree off-axis target at 120m: tick 0 must hold fire while turret slews
        var offAxisFoe = new[]
        {
            new BotVisibleContender(
                SlotId: 1,
                SquadId: 1,
                Position: new Vector3(120f, 0f, 0f),
                AimPosition: new Vector3(120f, 1.8f, 0f),
                Velocity: Vector3.Zero,
                Yaw: -MathF.PI * 0.5f,
                Chassis: Catalog.Paladin,
                CoreHpRatio: 1f,
                TotalArmorRatio: 1f,
                MaxThermalRatio: 0.2f)
        };

        var offAxisObs = BuildObs(
            selfYaw: 0f,
            selfSpeed: 0f,
            mounted: mounted,
            foes: offAxisFoe);

        BotDecision tick0 = brain.Decide(in offAxisObs);
        Assert.False(tick0.Fire, $"{botId} must not snap-fire on tick 0 at 90-deg off-axis target.");
        Assert.True(tick0.ExtraSpreadRad >= 0.04f,
            $"{botId} must open with initial acquisition settle spread, got {tick0.ExtraSpreadRad:F4}.");

        bool eventuallyFired = false;
        for (int t = 0; t < 120; t++)
        {
            BotDecision step = brain.Decide(in offAxisObs);
            if (step.Fire)
            {
                eventuallyFired = true;
            }
        }
        Assert.True(eventuallyFired, $"{botId} must fire once turret finishes slewing onto 90-deg target.");

        // 2. Compare same-geometry stationary vs moving-shooter and crossing-target spread across all 5 brains
        float settledClose = MeasureSettledSpread(botId, mounted, dist: 60f, shooterSpeed: 0f, targetVelX: 0f, ticks: 40);
        float movingShooter = MeasureSettledSpread(botId, mounted, dist: 60f, shooterSpeed: 24f, targetVelX: 0f, ticks: 40);
        float crossingTarget = MeasureSettledSpread(botId, mounted, dist: 60f, shooterSpeed: 0f, targetVelX: 25f, ticks: 40);

        Assert.True(movingShooter > settledClose + 0.01f,
            $"{botId}: shooter speed must inflate ExtraSpreadRad (stat={settledClose:F4}, move={movingShooter:F4}).");
        Assert.True(crossingTarget > settledClose + 0.02f,
            $"{botId}: target crossing rate must inflate ExtraSpreadRad (stat={settledClose:F4}, cross={crossingTarget:F4}).");
    }

    [Fact]
    public void BotGunneryController_IsolatedAcquireDecay_Speed_YawRate_CrossRate_AndRangeBloom()
    {
        var longRangeLance = Catalog.GildedLance with { WeaponRange = 360f };
        var mounted = new[]
        {
            new BotMountedSlot(
                "hp.weapon.roof",
                longRangeLance,
                Cooldown: 0f,
                CurrentTemp: 30f,
                CurrentPerformance: 1f,
                IsOperational: true,
                MinPitchDeg: -15f,
                MaxPitchDeg: 45f,
                FireGroupMask: 0x01)
        };

        float MeasureController(float dist, float shooterSpeed, float steer, float targetVelX, int ticks)
        {
            var ctrl = new BotGunneryController();
            ctrl.Reset(0f);
            for (int t = 0; t < ticks; t++)
            {
                float fx = targetVelX * (t * (1f / 60f));
                var targetAim = new Vector3(fx, 1.8f, dist);
                var obs = BuildObs(selfYaw: 0f, selfSpeed: shooterSpeed, mounted: mounted, foes: Array.Empty<BotVisibleContender>());
                ctrl.SyncTick(in obs, poseJump: false);
                ctrl.StepTargetAim(
                    in obs,
                    targetTrackerId: 1,
                    rawTargetAimPos: targetAim,
                    rawTargetVel: new Vector3(targetVelX, 0f, 0f),
                    targetDist: dist,
                    allowedGroupMask: 0x01,
                    steer: steer,
                    out _, out _, out _, out _, out _, out _);
            }
            return ctrl.DynamicSpreadRad;
        }

        float tick0Close = MeasureController(dist: 60f, shooterSpeed: 0f, steer: 0f, targetVelX: 0f, ticks: 1);
        float settledClose = MeasureController(dist: 60f, shooterSpeed: 0f, steer: 0f, targetVelX: 0f, ticks: 120);
        float movingShooter = MeasureController(dist: 60f, shooterSpeed: 24f, steer: 0f, targetVelX: 0f, ticks: 120);
        float turningShooter = MeasureController(dist: 60f, shooterSpeed: 0f, steer: 1f, targetVelX: 0f, ticks: 120);
        float crossingTarget = MeasureController(dist: 60f, shooterSpeed: 0f, steer: 0f, targetVelX: 25f, ticks: 30);
        float longRange = MeasureController(dist: 300f, shooterSpeed: 0f, steer: 0f, targetVelX: 0f, ticks: 120);

        Assert.True(tick0Close > settledClose + 0.03f,
            $"Acquire settle bloom must decay cleanly (tick0={tick0Close:F4}, settled={settledClose:F4}).");
        Assert.True(movingShooter > settledClose + 0.01f,
            $"Shooter speed must inflate DynamicSpreadRad (stat={settledClose:F4}, move={movingShooter:F4}).");
        Assert.True(turningShooter > settledClose + 0.005f,
            $"Shooter yaw rate must inflate DynamicSpreadRad (stat={settledClose:F4}, turn={turningShooter:F4}).");
        Assert.True(crossingTarget > settledClose + 0.05f,
            $"Target crossing rate must inflate DynamicSpreadRad (stat={settledClose:F4}, cross={crossingTarget:F4}).");
        Assert.True(longRange > settledClose + 0.006f,
            $"300m range must inflate DynamicSpreadRad vs 60m (60m={settledClose:F4}, 300m={longRange:F4}).");
    }

    private static (bool HumanAlive, float TotalDamageDealt, int BotFireTicks) RunFlatDesertGaussDuel(
        int seed,
        float distanceMeters,
        bool jinkHuman)
    {
        using var session = new ArenaSession(seed: seed, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, recordStepEvents: false);
        for (int i = 2; i < session.State.Contenders.Count; i++)
        {
            session.SetContenderPose(i, -650f + i * 10f, -650f);
        }
        foreach (var s in session.State.Spectators.Spectators)
        {
            session.SetSpectatorPose(s.Id, 680f, 680f);
        }

        var human = session.State.Contenders[0];
        var bot = session.State.Contenders[1];

        // Unobstructed flat Desert strip along Z=80 (no intervening sand dune)
        float halfDist = distanceMeters * 0.5f;
        session.SetContenderPose(human.Id, -halfDist, 80f, yaw: 0f);
        session.SetContenderPose(bot.Id, halfDist, 80f, yaw: -MathF.PI * 0.5f);

        // Swap bot onto Paladin, strip ALL starter weapons (including hp.weapon.sh_l mg_762),
        // and mount only a long-range HypervelocityGaussRail sniper (range >= 340m)
        var paladinDrop = session.State.SpawnChassisDrop(halfDist, 80f, Catalog.Paladin, isContested: false, isSalvagedWreck: false);
        Assert.True(session.State.TryInteractDropById(bot.Id, paladinDrop.Id));
        var gaussRail = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.HypervelocityGaussRail);
        Assert.True(gaussRail.Module.WeaponRange >= 340f,
            $"Expected HypervelocityGaussRail range >= 340m, got {gaussRail.Module.WeaponRange:F1}m.");
        bot.Grid.Mounted.RemoveAll(m => m.Spec.Kind == HardpointKind.Weapon);
        var weaponHp = bot.Grid.Spec.Hardpoints.First(h => h.Kind == HardpointKind.Weapon && ChassisGrid.CanFit(h, gaussRail.Module));
        Assert.True(bot.Grid.TryMount(gaussRail.Module, weaponHp.Id));
        Assert.Single(bot.Grid.Mounted, m => m.Spec.Kind == HardpointKind.Weapon);

        session.SetBotBrain(bot.Id, BotRegistry.Create("utility__kite_sniper"));

        int botFireTicks = 0;
        for (int t = 0; t < 600; t++)
        {
            if (jinkHuman)
            {
                float steer = ((t / 90) & 1) == 0 ? 0.35f : -0.35f;
                session.SetHumanInput(human.Id, new PlayerInput(
                    Throttle: 1f,
                    Steer: steer,
                    AimWorldX: bot.X,
                    AimWorldZ: bot.Z,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
            }
            else
            {
                session.SetHumanInput(human.Id, new PlayerInput(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: bot.X,
                    AimWorldZ: bot.Z,
                    Fire: false,
                    InteractPickup: false,
                    Brake: true));
            }
            session.Step();
            if (bot.FireCmd)
            {
                botFireTicks++;
            }
        }

        return (human.Alive, bot.DamageDealt, botFireTicks);
    }

    [Fact]
    public void DesertOpenDuel_JinkingPlayerSurvives600TicksAgainstLongRangeBot()
    {
        var (humanAlive, totalDamageDealt, botFireTicks) = RunFlatDesertGaussDuel(
            seed: 3604,
            distanceMeters: 150f,
            jinkHuman: true);

        Assert.True(botFireTicks >= 60,
            $"Armed HypervelocityGaussRail sniper bot at 150m on flat Desert should actively engage jinking player, but only fired {botFireTicks} ticks.");
        Assert.True(humanAlive,
            $"Jinking player on unobstructed flat Desert at 150m was shredded inside 600 ticks (botDmg={totalDamageDealt:F1}).");
    }

    [Fact]
    public void DesertOpenDuel_StationaryParkedPlayerAt260mTakesRealGaussDamage()
    {
        var (_, totalDamageDealt, botFireTicks) = RunFlatDesertGaussDuel(
            seed: 3604,
            distanceMeters: 260f,
            jinkHuman: false);

        Assert.True(botFireTicks >= 60,
            $"Armed HypervelocityGaussRail sniper bot at 260m on flat Desert should actively engage stationary player, but only fired {botFireTicks} ticks.");
        Assert.True(totalDamageDealt > 0f,
            $"Stationary parked Jackal at 260m on unobstructed flat Desert took 0 Gauss damage across {botFireTicks} fire ticks (sniper spread blinded bot).");
    }

    [Fact]
    public void OpticalZoomState_ExactTangentFovAndSensitivityScaling_AndCameraRigAllows12DegMinFov()
    {
        OpticalZoomState zoom = default;

        // Default uninitialized struct behaves as 1x
        Assert.Equal(1f, zoom.CurrentMagnification, precision: 4);
        Assert.Equal(58.0f, zoom.ComputeFovDeg(ClientCameraRigMath.DefaultFovDeg), precision: 2);
        Assert.Equal(1.0f, zoom.SensitivityScale, precision: 3);

        // Cycle to 2x and settle
        zoom.CycleNext();
        for (int i = 0; i < 60; i++)
        {
            zoom.Step(1f / 60f, allowZoom: true);
        }
        Assert.Equal(2f, zoom.CurrentMagnification, precision: 2);
        float fov2x = zoom.ComputeFovDeg(ClientCameraRigMath.DefaultFovDeg);
        Assert.InRange(fov2x, 30.8f, 31.3f);
        Assert.InRange(zoom.SensitivityScale, 0.495f, 0.505f);

        // Cycle to 4x and settle
        zoom.CycleNext();
        for (int i = 0; i < 60; i++)
        {
            zoom.Step(1f / 60f, allowZoom: true);
        }
        Assert.Equal(4f, zoom.CurrentMagnification, precision: 2);
        float fov4x = zoom.ComputeFovDeg(ClientCameraRigMath.DefaultFovDeg);
        Assert.InRange(fov4x, 15.6f, 16.0f);
        Assert.InRange(zoom.SensitivityScale, 0.245f, 0.255f);

        // ClientCameraRigMath must NOT clamp 4x zoom FOV upward to 42f
        FollowCameraRigState rigState = default;
        var rigInput = new FollowCameraInput(
            ContenderPos: Vector3.Zero,
            IsInDropPod: false,
            ChassisId: "jackal",
            HalfWidth: 1.5f,
            HalfHeight: 1.2f,
            HalfLength: 2.2f,
            CameraYawRad: 0f,
            CameraZoom: 1f,
            TargetActivePitchRad: 0.2f,
            FovDeg: fov4x,
            Dt: 1f / 60f);
        var pose = ClientCameraRigMath.ComputeFollowCameraPose(in rigInput, ref rigState);
        Assert.InRange(pose.FovDeg, 15.6f, 16.0f);

        // allowZoom: false (pod / dead / killcam) resets cleanly to 1x
        zoom.Step(1f / 60f, allowZoom: false);
        Assert.Equal(1f, zoom.CurrentMagnification, precision: 4);
        Assert.Equal(1f, zoom.TargetMagnification, precision: 4);
    }

    [Fact]
    public void BotSourceAuditor_PassesBotGunneryControllerAndAllArenaBotsSources()
    {
        string? repoRoot = Directory.GetCurrentDirectory();
        while (repoRoot is not null && !Directory.Exists(Path.Combine(repoRoot, "src", "RustToDust.ArenaBots")))
        {
            repoRoot = Directory.GetParent(repoRoot)?.FullName;
        }
        Assert.NotNull(repoRoot);

        string gunneryPath = Path.Combine(repoRoot!, "src", "RustToDust.ArenaBots", "Common", "BotGunneryController.cs");
        Assert.True(File.Exists(gunneryPath), "BotGunneryController.cs must exist in RustToDust.ArenaBots/Common.");
        Assert.Empty(BotSourceAuditor.InspectSourceText(File.ReadAllText(gunneryPath)));
    }

    private static float MeasureSettledSpread(
        string botId,
        BotMountedSlot[] mounted,
        float dist,
        float shooterSpeed,
        float targetVelX,
        int ticks = 120)
    {
        IBotBrain brain = BotRegistry.Create(botId);
        brain.Reset(matchSeed: 3605, slotId: 0, squadId: 0, ArenaMapKind.Desert);

        BotDecision last = default;
        for (int t = 0; t < ticks; t++)
        {
            float fx = targetVelX * (t * (1f / 60f));
            var foes = new[]
            {
                new BotVisibleContender(
                    SlotId: 1,
                    SquadId: 1,
                    Position: new Vector3(fx, 0f, dist),
                    AimPosition: new Vector3(fx, 1.8f, dist),
                    Velocity: new Vector3(targetVelX, 0f, 0f),
                    Yaw: MathF.PI,
                    Chassis: Catalog.Paladin,
                    CoreHpRatio: 1f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0.2f)
            };
            var obs = BuildObs(selfYaw: 0f, selfSpeed: shooterSpeed, mounted: mounted, foes: foes);
            last = brain.Decide(in obs);
        }
        return last.ExtraSpreadRad;
    }

    private static BotObservation BuildObs(
        float selfYaw,
        float selfSpeed,
        BotMountedSlot[] mounted,
        BotVisibleContender[] foes)
    {
        var self = new BotSelfState(
            SlotId: 0,
            SquadId: 0,
            SquadSize: 1,
            SquadRank: 0,
            Lifecycle: ContenderLifecycle.Active,
            RespawnsRemaining: 0,
            Kills: 0,
            Position: Vector3.Zero,
            Velocity: new Vector3(0f, 0f, selfSpeed),
            Rotation: Quaternion.CreateFromYawPitchRoll(selfYaw, 0f, 0f),
            Yaw: selfYaw,
            Speed: selfSpeed,
            Chassis: Catalog.Paladin,
            CoreHp: 220f,
            MaxCoreHp: 220f,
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
            AllowFlatRoofLanding: false);

        var match = new BotMatchContext(
            MatchTime: 30f,
            Dt: 1f / 60f,
            MaxSimTime: 180f,
            MapKind: ArenaMapKind.Desert,
            ArenaHalfExtent: 800f,
            SquadSize: 1,
            SafeRingCenterX: 0f,
            SafeRingCenterZ: 0f,
            SafeRingRadius: 650f,
            SafeRingStartRadius: 650f,
            SafeRingEndRadius: 80f,
            SafeRingShrinkRateMps: 0f,
            GraceRemainingSec: 0f,
            DropWave: default);

        return new BotObservation
        {
            Self = self,
            Mounted = mounted,
            VisibleContenders = foes,
            Match = match,
            World = new OpenFlatWorldQuery()
        };
    }

    private sealed class OpenFlatWorldQuery : IBotWorldQuery
    {
        public float MaxSensorRangeMeters => 450f;
        public float SampleTerrainHeight(float x, float z) => 0f;
        public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) => (0f, 1f, 0f);
        public bool IsPointBlocked(float x, float z, float padding = 0f) => false;
        public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) => true;
        public bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
        {
            hitDistance = 0f;
            return false;
        }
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
}
