using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.ArenaBench.Submission;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests;

public sealed class Cut37c2ContenderRosterTests
{
    private sealed class StubWorldQuery : IBotWorldQuery
    {
        public float MinX => -750f;
        public float MaxX => 750f;
        public float MinZ => -750f;
        public float MaxZ => 750f;
        public float MaxSensorRangeMeters => 450f;
        public float SampleTerrainHeight(float x, float z) => 0f;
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

    private static BotObservation CreateTestObservation(
        ChassisSpec chassis,
        bool inDropPod,
        float speed,
        BotMountedSlot[] mounted,
        ModuleSpec[] cargo,
        BotVisibleDrop[] drops,
        BotVisibleContender[]? visibleContenders = null,
        BotVisibleOrdnance[]? visibleOrdnance = null,
        float yaw = 0f)
    {
        var self = new BotSelfState(
            SlotId: 1,
            SquadId: 1,
            SquadSize: 1,
            SquadRank: 0,
            Lifecycle: inDropPod ? ContenderLifecycle.Deploying : ContenderLifecycle.Active,
            RespawnsRemaining: 1,
            Kills: 0,
            Position: new Vector3(0f, inDropPod ? 220f : 0f, 0f),
            Velocity: inDropPod ? new Vector3(0f, -20f, 0f) : Vector3.Zero,
            Rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw),
            Yaw: yaw,
            Speed: speed,
            Chassis: chassis,
            CoreHp: chassis.BaseCellArmor * 4f,
            MaxCoreHp: chassis.BaseCellArmor * 4f,
            TotalArmorRatio: 1f,
            MaxThermalRatio: 0f,
            LegIntegrity: 1f,
            LoadoutVersion: 1,
            DamageVersion: 1,
            AimX: 0f,
            AimY: 1.5f,
            AimZ: 50f,
            DetectedByCount: 0,
            AllWeaponsOutOfArc: false,
            InArcWeaponCount: mounted.Length,
            OutOfArcWeaponCount: 0,
            DisabledWeaponCount: 0,
            TargetHoverAltY: 0f,
            InDropPod: inDropPod,
            PodPhase: inDropPod ? OrbitalPodPhase.Freefall : OrbitalPodPhase.Popped,
            PodWaveIndex: 0,
            PodPosition: new Vector3(0f, inDropPod ? 220f : 0f, 0f),
            PodVelocity: inDropPod ? new Vector3(0f, -20f, 0f) : Vector3.Zero,
            PodYaw: 0f,
            PodLookForward: new Vector2(0f, 1f),
            PodLastAgl: inDropPod ? 220f : 0f,
            PodTargetX: 0f,
            PodTargetZ: 0f,
            AllowFlatRoofLanding: false);

        var match = new BotMatchContext(
            MatchTime: 1f,
            Dt: 1f / 60f,
            MaxSimTime: 600f,
            MapKind: ArenaMapKind.Desert,
            ArenaHalfExtent: 750f,
            SquadSize: 1,
            SafeRingCenterX: 0f,
            SafeRingCenterZ: 0f,
            SafeRingRadius: 650f,
            SafeRingStartRadius: 650f,
            SafeRingEndRadius: 120f,
            SafeRingShrinkRateMps: 1.0f,
            GraceRemainingSec: 0f,
            DropWave: default);

        return new BotObservation
        {
            Self = self,
            Match = match,
            World = new StubWorldQuery(),
            Mounted = mounted,
            Cargo = cargo,
            VisibleContenders = visibleContenders ?? Array.Empty<BotVisibleContender>(),
            VisibleSpectators = Array.Empty<BotVisibleSpectator>(),
            Allies = Array.Empty<BotAllyState>(),
            RadarGhosts = Array.Empty<BotRadarGhost>(),
            GunfirePings = Array.Empty<BotGunfirePing>(),
            VisibleDrops = drops,
            VisibleOrdnance = visibleOrdnance ?? Array.Empty<BotVisibleOrdnance>(),
            VisiblePods = Array.Empty<BotVisiblePod>()
        };
    }

    [Fact]
    public void Roster_30UniqueCharacters_ShufflesDeterministicallyWithHumanProtection()
    {
        Assert.Equal(30, ContenderRoster.Profiles.Count);
        Assert.All(ContenderRoster.Profiles, p =>
        {
            Assert.False(string.IsNullOrWhiteSpace(p.Callsign));
            Assert.True(p.Callsign.Length <= 18, $"Callsign '{p.Callsign}' exceeds 18 chars.");
            Assert.Contains(PromotedPresets.All, pr => pr.SlotKey == p.SlotKey);
        });

        var distinctNames = ContenderRoster.Profiles.Select(p => p.Callsign).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.Equal(30, distinctNames.Length);

        // Balanced 3-4 per SlotKey across all 9 PromotedPresets
        foreach (var preset in PromotedPresets.All)
        {
            int count = ContenderRoster.Profiles.Count(p => p.SlotKey == preset.SlotKey);
            Assert.InRange(count, 3, 4);
        }

        // Five required anchors
        Assert.True(ContenderRoster.TryGetByCallsign("Frags McGee", out var frags));
        Assert.True(ContenderRoster.TryGetByCallsign("Deadeye Vex", out var vex));
        Assert.True(ContenderRoster.TryGetByCallsign("Scrapper Jinx", out var jinx));
        Assert.True(ContenderRoster.TryGetByCallsign("Thermal Otto", out var otto));
        Assert.True(ContenderRoster.TryGetByCallsign("Baroness Clank", out var clank));
        Assert.Equal(BotWeaponAffinity.Explosives, frags.Tuning.WeaponAffinity);
        Assert.Equal(BotWeaponAffinity.Precision, vex.Tuning.WeaponAffinity);
        Assert.Equal(BotWeaponAffinity.Scattergun, jinx.Tuning.WeaponAffinity);
        Assert.Equal(0.92f, otto.Tuning.ThermalHoldTarget);
        Assert.Equal(ContenderChassisPreference.HeavySiege, clank.Tuning.ChassisPref);

        // Deterministic shuffling & rotation across seeds with 0 duplicates
        var slotsA = new ContenderProfile[12];
        var slotsB = new ContenderProfile[12];
        var slotsC = new ContenderProfile[12];
        ContenderRoster.AssignMatchRoster(101, 3, ReadOnlySpan<string?>.Empty, slotsA);
        ContenderRoster.AssignMatchRoster(101, 3, ReadOnlySpan<string?>.Empty, slotsB);
        ContenderRoster.AssignMatchRoster(202, 3, ReadOnlySpan<string?>.Empty, slotsC);

        Assert.Equal(slotsA.Select(s => s.Callsign), slotsB.Select(s => s.Callsign));
        Assert.Equal(12, slotsA.Select(s => s.Callsign).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(12, slotsC.Select(s => s.Callsign).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.NotEqual(slotsA.Select(s => s.Callsign), slotsC.Select(s => s.Callsign));

        // Intentional "Frags McGee" human collision guard in LocalArenaSession & SetHumanSlot
        using var local = new LocalArenaSession(seed: 101, ArenaMapKind.Desert, callsign: "Frags McGee", skipInitialDrop: true, squadSize: 3);
        Assert.True(local.LocalContender.IsHuman);
        Assert.Equal("Frags McGee", local.LocalContender.Name);

        var allNames = local.ViewState.Contenders.Select(c => c.Name).ToArray();
        Assert.Equal(12, allNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(local.ViewState.Contenders.Where(c => !c.IsHuman), c => string.Equals(c.Name, "Frags McGee", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(local.ViewState.Contenders.Where(c => !c.IsHuman), c => c.Name.StartsWith("Contender ", StringComparison.OrdinalIgnoreCase));

        // Dynamic SetHumanSlot collision + AI revert
        local.Inner.SetHumanSlot(3, true, "Deadeye Vex");
        Assert.Equal("Deadeye Vex", local.ViewState.Contenders[3].Name);
        Assert.DoesNotContain(local.ViewState.Contenders.Where(c => !c.IsHuman), c => string.Equals(c.Name, "Deadeye Vex", StringComparison.OrdinalIgnoreCase));

        local.Inner.SetHumanSlot(3, false);
        Assert.False(local.ViewState.Contenders[3].IsHuman);
        Assert.False(local.ViewState.Contenders[3].Name.StartsWith("Contender ", StringComparison.OrdinalIgnoreCase));
        Assert.True(ContenderRoster.TryGetByCallsign(local.ViewState.Contenders[3].Name, out _));
        Assert.Equal(12, local.ViewState.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void RpgStatProjection_Maps1To1FromTuningKnobs_AndDrivesLiveAiBehavior()
    {
        Assert.True(ContenderRoster.TryGetByCallsign("Frags McGee", out var frags));
        Assert.True(ContenderRoster.TryGetByCallsign("Deadeye Vex", out var vex));
        Assert.True(ContenderRoster.TryGetByCallsign("Thermal Otto", out var otto));
        Assert.True(ContenderRoster.TryGetByCallsign("Baroness Clank", out var clank));

        // Archetype projections
        Assert.True(frags.Stats.Aim < vex.Stats.Aim, $"Expected Frags Aim ({frags.Stats.Aim}) < Vex Aim ({vex.Stats.Aim})");
        Assert.True(frags.Stats.Greed > vex.Stats.Greed, $"Expected Frags Greed ({frags.Stats.Greed}) > Vex Greed ({vex.Stats.Greed})");
        Assert.True(otto.Stats.Cool < clank.Stats.Cool, $"Expected Otto Cool ({otto.Stats.Cool}) < Clank Cool ({clank.Stats.Cool})");

        // Monotonicity across every ContenderTuning knob
        var neutral = ContenderTuning.Neutral with { ThermalHoldTarget = 0.80f };
        var baseStats = ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { AimSpreadBiasRad = -0.01f }).Aim >= baseStats.Aim);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { AimSpreadBiasRad = +0.02f }).Aim < baseStats.Aim);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { DynamicSpreadMult = 0.65f }).Aim > baseStats.Aim);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { ReactionDelaySec = 0.35f }).Aim < baseStats.Aim);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { Aggression = 1.45f }).Aggro > baseStats.Aggro);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { PreferredRangeBias = +0.20f }).Aggro < baseStats.Aggro);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { ThermalHoldTarget = 0.94f }).Cool < baseStats.Cool);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { CoolingWeight = 1.45f }).Cool > baseStats.Cool);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { LootGreed = 1.70f }).Greed > baseStats.Greed);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { ChassisUpgradeBias = 1.70f }).Greed > baseStats.Greed);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { PodChassisBias = 0.80f }).Greed > baseStats.Greed);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { DodgeSkill = 1.45f }).Craft > baseStats.Craft);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { FlankSkill = 1.45f }).Craft > baseStats.Craft);
        Assert.True(ContenderRpgStats.ProjectFrom(ContenderRole.ZoneAnchor, neutral with { FocusSkill = 1.45f }).Craft > baseStats.Craft);

        // Live Gunnery spread & reaction delay difference (Frags vs Vex)
        var gunFrags = new BotGunneryController();
        gunFrags.ConfigureTuning(frags.Tuning);
        gunFrags.Reset(0f);

        var gunVex = new BotGunneryController();
        gunVex.ConfigureTuning(vex.Tuning);
        gunVex.Reset(0f);

        var obs = CreateTestObservation(
            Catalog.Jackal,
            inDropPod: false,
            speed: 12f,
            mounted: new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Autocannon, 0f, 45f, 1f, true, -15f, 45f, WeaponGroupRules.AlphaStrikeBit)
            },
            cargo: Array.Empty<ModuleSpec>(),
            drops: Array.Empty<BotVisibleDrop>());

        bool fragsFiredEarly = false;
        bool vexFiredEarly = false;
        for (int t = 0; t < 8; t++)
        {
            bool fCleared = gunFrags.StepTargetAim(in obs, 5, new Vector3(0f, 1.5f, 110f), Vector3.Zero, 110f, WeaponGroupRules.AllGroupsMask, 0f, out _, out _, out _, out _, out _, out _);
            bool vCleared = gunVex.StepTargetAim(in obs, 5, new Vector3(0f, 1.5f, 110f), Vector3.Zero, 110f, WeaponGroupRules.AllGroupsMask, 0f, out _, out _, out _, out _, out _, out _);
            if (t == 4)
            {
                fragsFiredEarly = fCleared;
                vexFiredEarly = vCleared;
            }
        }
        Assert.False(fragsFiredEarly, "Frags McGee (0.36s reaction delay) must still hold snap-fire at ~0.07s");
        Assert.True(vexFiredEarly, "Deadeye Vex (0.02s reaction delay) should clear to fire by ~0.07s");
        Assert.True(gunFrags.DynamicSpreadRad > gunVex.DynamicSpreadRad * 1.8f,
            $"Expected Frags DynamicSpreadRad ({gunFrags.DynamicSpreadRad:F4}) >> Vex ({gunVex.DynamicSpreadRad:F4})");

        // Live Cargo Equip & Drop Utility & DropPod steering (Frags prefers Explosives over Mg762; Vex prefers Precision)
        var manticore = Catalog.Manticore;
        var cargoObs = CreateTestObservation(
            manticore,
            inDropPod: false,
            speed: 0f,
            mounted: Array.Empty<BotMountedSlot>(),
            cargo: new[] { Catalog.Mg762, Catalog.Recoilless },
            drops: Array.Empty<BotVisibleDrop>());
        var fragsPref = new LoadoutPreference(WeaponAffinity: frags.Tuning.WeaponAffinity, LootGreed: frags.Tuning.LootGreed);
        var clankPref = new LoadoutPreference(WeaponAffinity: clank.Tuning.WeaponAffinity, LootGreed: clank.Tuning.LootGreed);
        var vexPref = new LoadoutPreference(WeaponAffinity: vex.Tuning.WeaponAffinity, LootGreed: vex.Tuning.LootGreed);
        var (fragsCargoIdx, _) = BotLoadoutHelpers.SelectCargoEquip(in cargoObs, fragsPref);
        Assert.Equal(1, fragsCargoIdx); // Recoilless (Explosives) over Mg762

        var vexCargoObs = CreateTestObservation(
            manticore,
            inDropPod: false,
            speed: 0f,
            mounted: Array.Empty<BotMountedSlot>(),
            cargo: new[] { Catalog.Mg762, Catalog.GildedLance },
            drops: Array.Empty<BotVisibleDrop>());
        var (vexCargoIdx, _) = BotLoadoutHelpers.SelectCargoEquip(in vexCargoObs, vexPref);
        Assert.Equal(1, vexCargoIdx);   // GildedLance (Precision)

        // With Recoilless vs Autocannon in cargo, Frags picks Recoilless while Clank picks Autocannon
        var duelCargoObs = CreateTestObservation(
            manticore,
            inDropPod: false,
            speed: 0f,
            mounted: Array.Empty<BotMountedSlot>(),
            cargo: new[] { Catalog.Autocannon, Catalog.Recoilless },
            drops: Array.Empty<BotVisibleDrop>());
        Assert.Equal(1, BotLoadoutHelpers.SelectCargoEquip(in duelCargoObs, fragsPref).CargoIndex);
        Assert.Equal(0, BotLoadoutHelpers.SelectCargoEquip(in duelCargoObs, clankPref).CargoIndex);

        var podDrops = new[]
        {
            new BotVisibleDrop(1, -60f, 0f, 80f, null, Catalog.Recoilless, 0),
            new BotVisibleDrop(2, +60f, 0f, 80f, null, Catalog.Autocannon, 0)
        };
        var podObs = CreateTestObservation(
            Catalog.Jackal,
            inDropPod: true,
            speed: 0f,
            mounted: Array.Empty<BotMountedSlot>(),
            cargo: Array.Empty<ModuleSpec>(),
            drops: podDrops);
        var fragsPodDec = BotNavigationController.DecideDropPod(in podObs, tuning: frags.Tuning);
        var clankPodDec = BotNavigationController.DecideDropPod(in podObs, tuning: clank.Tuning);
        Assert.True(fragsPodDec.AimWorldX < 0f, $"Expected Frags drop pod to steer toward Explosives (-60), got X={fragsPodDec.AimWorldX}");
        Assert.True(clankPodDec.AimWorldX > 0f, $"Expected Clank drop pod to steer toward AutoBallistic (+60), got X={clankPodDec.AimWorldX}");

        // Parameterless SimpleTunedBotBrain stays frozen neutral while tuned brains accept ContenderTuning
        var frozenSimple = new SimpleTunedBotBrain();
        var tunedSimple = new SimpleTunedBotBrain(frags.Tuning);
        Assert.Equal("simple_tuned", frozenSimple.Id);
        Assert.Equal("simple_tuned", tunedSimple.Id);
        frozenSimple.Reset(42, 1, 1, ArenaMapKind.Desert);
        tunedSimple.Reset(42, 1, 1, ArenaMapKind.Desert);
        _ = frozenSimple.Decide(in obs);
        _ = tunedSimple.Decide(in obs);

        foreach (var profile in new[] { frags, vex, otto, clank })
        {
            var brain = LiveBotRoster.CreateBrainForProfile(profile, useSimpleTuned: false);
            brain.Reset(42, 1, 1, ArenaMapKind.Desert);
            _ = brain.Decide(in obs);
        }
    }

    [Fact]
    public void BroadcastAndSync_UseCharacterNamesWithoutBreakingProtocolVersion10()
    {
        Assert.Equal((ushort)11, ServerMatchHost.ProtocolVersion);

        var state = new MatchState(seed: 3702, ArenaMapKind.Desert, skipInitialDrop: true, startInLobby: true, squadSize: 3);
        Assert.NotNull(state.Lobby);
        for (int i = 0; i < MatchState.ContenderCount; i++)
        {
            Assert.False(state.Lobby!.Slots[i].Callsign.StartsWith("Contender ", StringComparison.OrdinalIgnoreCase));
            Assert.False(state.Contenders[i].Name.StartsWith("Contender ", StringComparison.OrdinalIgnoreCase));
        }

        string c2Name = state.Contenders[2].Name;
        state.Broadcast.EmitChassisSwap(12f, 2, "Paladin");
        state.Broadcast.EmitVictory(95f, 2, ArenaMapKind.Desert);
        Assert.Contains(state.Broadcast.Lines, l => l.Kind == BroadcastKind.ChassisSwap && l.Text.Contains(c2Name, StringComparison.Ordinal));
        Assert.Contains(state.Broadcast.Lines, l => l.Kind == BroadcastKind.Victory && l.Text.Contains(c2Name, StringComparison.Ordinal));

        using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 3702, ArenaMapKind.Desert, maxHumans: 12, hostContenderId: 0, startInLobby: true, squadSize: 3);
        var snap = host.BuildLobbySnapshotDto();
        Assert.NotNull(snap);
        Assert.Equal(12, snap!.Slots.Count);
        Assert.Equal(11, snap.Slots.Count(s => !s.IsHuman && ContenderRoster.TryGetByCallsign(s.Callsign, out _)));
        Assert.Equal(1, snap.Slots.Count(s => s.IsHuman && s.Callsign == "Host"));
        Assert.Equal(12, snap.Slots.Select(s => s.Callsign).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void SetHumanSlot_MultiSeedJoinCollisionAndRevert_AlwaysKeeps12DistinctCallsigns()
    {
        // Exact Soul Probe 1A repros + multi-seed sweep across squad sizes 1..4
        using (var probeLocal = new LocalArenaSession(seed: 1, ArenaMapKind.Desert, callsign: "Anvil Kors", skipInitialDrop: true, squadSize: 1))
        {
            Assert.Equal(12, probeLocal.ViewState.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal("Anvil Kors", probeLocal.ViewState.Contenders[0].Name);
            Assert.DoesNotContain(probeLocal.ViewState.Contenders.Where(c => !c.IsHuman), c => string.Equals(c.Name, "Anvil Kors", StringComparison.OrdinalIgnoreCase));
        }

        using (var dynSession = new ArenaSession(seed: 2, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, squadSize: 2))
        {
            string slot4Name = dynSession.State.Contenders[4].Name;
            string slot8Name = dynSession.State.Contenders[8].Name;
            dynSession.SetHumanSlot(0, true, slot4Name);
            Assert.Equal(12, dynSession.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            dynSession.SetHumanSlot(3, true, slot8Name);
            Assert.Equal(12, dynSession.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            dynSession.SetHumanSlot(0, false);
            Assert.Equal(12, dynSession.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            dynSession.SetHumanSlot(3, false);
            Assert.Equal(12, dynSession.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        for (int seed = 1; seed <= 20; seed++)
        {
            int sq = ((seed - 1) % 4) + 1;
            using var session = new ArenaSession(seed: seed, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, squadSize: (byte)sq);
            Assert.Equal(12, session.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            string collideA = session.State.Contenders[4].Name;
            string collideB = session.State.Contenders[11].Name;

            session.SetHumanSlot(0, true, collideA);
            Assert.Equal(12, session.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.DoesNotContain(session.State.Contenders.Where(c => !c.IsHuman), c => string.Equals(c.Name, collideA, StringComparison.OrdinalIgnoreCase));

            session.SetHumanSlot(1, true, collideB);
            Assert.Equal(12, session.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.DoesNotContain(session.State.Contenders.Where(c => !c.IsHuman), c => string.Equals(c.Name, collideB, StringComparison.OrdinalIgnoreCase));

            session.SetHumanSlot(0, false);
            Assert.Equal(12, session.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.True(ContenderRoster.TryGetByCallsign(session.State.Contenders[0].Name, out _));

            session.SetHumanSlot(1, false);
            Assert.Equal(12, session.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.True(ContenderRoster.TryGetByCallsign(session.State.Contenders[1].Name, out _));
        }
    }

    [Fact]
    public void NetHumanCollision_TwoClientQuic_ReplicatesRenamedAiSlotsOnJoinAndLeave()
    {
        using var host = new ServerMatchHost(
            IPAddress.Loopback,
            0,
            seed: 101,
            ArenaMapKind.Desert,
            maxHumans: 12,
            autoRestartSec: 0,
            startInLobby: false,
            squadSize: 3);
        var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

        using var client1 = new RemoteArenaSession(ep, host.LocalPeerId, "AlphaObserver");
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.True(PumpUntil(host, new[] { client1 }, () => client1.IsJoined, ref nowMs, 3000),
            "client1 should join active ServerMatchHost");

        // Pick an AI slot's current callsign so client2 forces a mid-match collision rename
        int aiTargetSlot = -1;
        string collidingAiName = string.Empty;
        for (int i = 0; i < MatchState.ContenderCount; i++)
        {
            if (i != client1.LocalContenderId && !host.Session.State.Contenders[i].IsHuman)
            {
                // Prefer slot >= 4 so client2 gets an earlier slot (e.g. slot 1/2) and collides with aiTargetSlot
                aiTargetSlot = i;
                collidingAiName = host.Session.State.Contenders[i].Name;
                if (i >= 4) break;
            }
        }
        Assert.True(aiTargetSlot >= 0);
        Assert.Equal(collidingAiName, client1.ViewState.Contenders[aiTargetSlot].Name);

        using var client2 = new RemoteArenaSession(ep, host.LocalPeerId, collidingAiName);
        Assert.True(PumpUntil(host, new[] { client1, client2 }, () => client2.IsJoined, ref nowMs, 3000),
            "client2 should join using existing AI bot callsign");

        int slot2 = client2.LocalContenderId;
        Assert.NotEqual(aiTargetSlot, slot2);
        Assert.True(PumpUntil(
                host,
                new[] { client1, client2 },
                () => client1.ViewState.Contenders[slot2].IsHuman &&
                      string.Equals(client1.ViewState.Contenders[slot2].Name, collidingAiName, StringComparison.Ordinal) &&
                      string.Equals(client1.ViewState.Contenders[aiTargetSlot].Name, host.Session.State.Contenders[aiTargetSlot].Name, StringComparison.Ordinal),
                ref nowMs,
                3000),
            "client1 must receive both client2's human takeover and the renamed AI slot without stale duplicate callsign");

        Assert.Equal(12, host.Session.State.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(12, client1.ViewState.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(12, client2.ViewState.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Disconnect client2 gracefully and verify client1 receives the AI revert and stays 12/12 synced with host
        client2.DisconnectGracefully("CollisionTestDone");
        Assert.True(PumpUntil(
                host,
                new[] { client1 },
                () => !host.Session.State.Contenders[slot2].IsHuman &&
                      !client1.ViewState.Contenders[slot2].IsHuman &&
                      string.Equals(client1.ViewState.Contenders[slot2].Name, host.Session.State.Contenders[slot2].Name, StringComparison.Ordinal) &&
                      string.Equals(client1.ViewState.Contenders[aiTargetSlot].Name, host.Session.State.Contenders[aiTargetSlot].Name, StringComparison.Ordinal),
                ref nowMs,
                3000),
            "client1 must stay synced with host after client2 leaves");
        Assert.Equal(12, client1.ViewState.Contenders.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void SimpleTunedBotBrain_CraftKnobsAndWeaponAffinity_DriveDistinctDecisions()
    {
        var baseMounted = new[]
        {
            new BotMountedSlot("hp.weapon.roof", Catalog.Autocannon, 0f, 45f, 1f, true, -15f, 45f, WeaponGroupRules.AlphaStrikeBit)
        };

        // 1. DodgeSkill 0.4f vs 1.8f: incoming ordnance at 45m triggers dodge at 1.8f (radius ~85m), ignored at 0.4f (radius ~30m)
        var ordnance = new[]
        {
            new BotVisibleOrdnance(
                OrdnanceId: 7,
                Motion: OrdnanceMotion.Ballistic,
                VisualShape: OrdnanceVisualShape.Rocket,
                Position: new Vector3(0f, 1.5f, 45f),
                Velocity: new Vector3(0f, 0f, -120f),
                ThreatRadius: 4f,
                IsHostile: true,
                IsTargetingSelf: true)
        };
        var foeForDodge = new[]
        {
            new BotVisibleContender(
                SlotId: 2,
                SquadId: 2,
                Position: new Vector3(0f, 0f, 95f),
                AimPosition: new Vector3(0f, 1.5f, 95f),
                Velocity: Vector3.Zero,
                Yaw: MathF.PI,
                Chassis: Catalog.Jackal,
                CoreHpRatio: 1f,
                TotalArmorRatio: 1f,
                MaxThermalRatio: 0f)
        };
        var dodgeObs = CreateTestObservation(Catalog.Jackal, false, 0f, baseMounted, Array.Empty<ModuleSpec>(), Array.Empty<BotVisibleDrop>(), foeForDodge, ordnance);

        var lowDodge = new SimpleTunedBotBrain(ContenderTuning.Neutral with { DodgeSkill = 0.4f });
        var highDodge = new SimpleTunedBotBrain(ContenderTuning.Neutral with { DodgeSkill = 1.8f });
        lowDodge.Reset(10, 1, 1, ArenaMapKind.Desert);
        highDodge.Reset(10, 1, 1, ArenaMapKind.Desert);
        var decLowDodge = lowDodge.Decide(in dodgeObs);
        var decHighDodge = highDodge.Decide(in dodgeObs);
        Assert.True(MathF.Abs(decLowDodge.Steer - decHighDodge.Steer) > 0.1f || MathF.Abs(decLowDodge.Throttle - decHighDodge.Throttle) > 0.1f,
            $"DodgeSkill 0.4f vs 1.8f must change evasion steering (low Steer={decLowDodge.Steer:F3}, high Steer={decHighDodge.Steer:F3})");

        // 2. FlankSkill 0.4f vs 1.8f: lateral orbit angle around foe visibly alters Steer
        var foeForFlank = new[]
        {
            new BotVisibleContender(
                SlotId: 2,
                SquadId: 2,
                Position: new Vector3(0f, 0f, 112f),
                AimPosition: new Vector3(0f, 1.5f, 112f),
                Velocity: Vector3.Zero,
                Yaw: MathF.PI,
                Chassis: Catalog.Jackal,
                CoreHpRatio: 1f,
                TotalArmorRatio: 1f,
                MaxThermalRatio: 0f)
        };
        var flankObs = CreateTestObservation(Catalog.Jackal, false, 0f, baseMounted, Array.Empty<ModuleSpec>(), Array.Empty<BotVisibleDrop>(), foeForFlank, yaw: -1.44f);
        var lowFlank = new SimpleTunedBotBrain(ContenderTuning.Neutral with { FlankSkill = 0.4f });
        var highFlank = new SimpleTunedBotBrain(ContenderTuning.Neutral with { FlankSkill = 1.8f });
        lowFlank.Reset(10, 1, 1, ArenaMapKind.Desert);
        highFlank.Reset(10, 1, 1, ArenaMapKind.Desert);
        var decLowFlank = lowFlank.Decide(in flankObs);
        var decHighFlank = highFlank.Decide(in flankObs);
        Assert.True(MathF.Abs(decLowFlank.Steer - decHighFlank.Steer) > 0.25f,
            $"FlankSkill 0.4f vs 1.8f must alter lateral flank steering (low={decLowFlank.Steer:F3}, high={decHighFlank.Steer:F3})");

        // 3. FocusSkill 0.4f vs 1.8f: target-lock hysteresis holds slot 2 against closer slot 3 at 1.8f, switches at 0.4f
        var focusTick1 = CreateTestObservation(
            Catalog.Jackal, false, 0f, baseMounted, Array.Empty<ModuleSpec>(), Array.Empty<BotVisibleDrop>(),
            new[]
            {
                new BotVisibleContender(2, 2, new Vector3(0f, 0f, 80f), new Vector3(0f, 1.5f, 80f), Vector3.Zero, MathF.PI, Catalog.Jackal, 1f, 1f, 0f)
            });
        var focusTick2 = CreateTestObservation(
            Catalog.Jackal, false, 0f, baseMounted, Array.Empty<ModuleSpec>(), Array.Empty<BotVisibleDrop>(),
            new[]
            {
                new BotVisibleContender(2, 2, new Vector3(0f, 0f, 80f), new Vector3(0f, 1.5f, 80f), Vector3.Zero, MathF.PI, Catalog.Jackal, 1f, 1f, 0f),
                new BotVisibleContender(3, 3, new Vector3(15f, 0f, 68f), new Vector3(15f, 1.5f, 68f), Vector3.Zero, MathF.PI, Catalog.Jackal, 1f, 1f, 0f)
            });
        var lowFocus = new SimpleTunedBotBrain(ContenderTuning.Neutral with { FocusSkill = 0.4f });
        var highFocus = new SimpleTunedBotBrain(ContenderTuning.Neutral with { FocusSkill = 1.8f });
        lowFocus.Reset(10, 1, 1, ArenaMapKind.Desert);
        highFocus.Reset(10, 1, 1, ArenaMapKind.Desert);
        Assert.Equal(2, lowFocus.Decide(in focusTick1).DiagnosticTargetContenderId);
        Assert.Equal(2, highFocus.Decide(in focusTick1).DiagnosticTargetContenderId);
        Assert.Equal(3, lowFocus.Decide(in focusTick2).DiagnosticTargetContenderId);
        Assert.Equal(2, highFocus.Decide(in focusTick2).DiagnosticTargetContenderId);

        // 4. WeaponAffinity on full-hardpoint Manticore (2x2 tail holds Autocannon): Frags McGee seeks Recoilless; frozen SimpleTuned ignores it
        Assert.True(ContenderRoster.TryGetByCallsign("Frags McGee", out var frags));
        var fullManticoreMounted = Catalog.Manticore.Hardpoints.Select(hp => hp.Kind switch
        {
            HardpointKind.Weapon => new BotMountedSlot(
                hp.Id,
                hp.Width >= 1 && hp.Height >= 2 ? Catalog.Autocannon : Catalog.Mg762,
                0f, 45f, 1f, true, -15f, 45f, WeaponGroupRules.AlphaStrikeBit),
            HardpointKind.Engine => new BotMountedSlot(hp.Id, Catalog.DieselCore, 0f, 0f, 1f, true, 0f, 0f, 0),
            HardpointKind.Armor => new BotMountedSlot(hp.Id, Catalog.WeldedPlate, 0f, 0f, 1f, true, 0f, 0f, 0),
            HardpointKind.Radiator => new BotMountedSlot(hp.Id, Catalog.CopperRad, 0f, 0f, 1f, true, 0f, 0f, 0),
            _ => throw new InvalidOperationException($"Unexpected hardpoint kind {hp.Kind}")
        }).ToArray();

        var noDropObs = CreateTestObservation(Catalog.Manticore, false, 0f, fullManticoreMounted, Array.Empty<ModuleSpec>(), Array.Empty<BotVisibleDrop>());
        var recoillessDropObs = CreateTestObservation(
            Catalog.Manticore, false, 0f, fullManticoreMounted, Array.Empty<ModuleSpec>(),
            new[] { new BotVisibleDrop(99, 45f, 0f, 45f, null, Catalog.Recoilless, 0) });

        var frozenSimple = new SimpleTunedBotBrain();
        frozenSimple.Reset(42, 1, 1, ArenaMapKind.Desert);
        var frozenNoDrop = frozenSimple.Decide(in noDropObs);
        frozenSimple.Reset(42, 1, 1, ArenaMapKind.Desert);
        var frozenWithDrop = frozenSimple.Decide(in recoillessDropObs);
        Assert.Equal(frozenNoDrop.AimWorldX, frozenWithDrop.AimWorldX, 3);
        Assert.Equal(frozenNoDrop.AimWorldZ, frozenWithDrop.AimWorldZ, 3);

        var fragsSimple = new SimpleTunedBotBrain(frags.Tuning);
        fragsSimple.Reset(42, 1, 1, ArenaMapKind.Desert);
        var fragsNoDrop = fragsSimple.Decide(in noDropObs);
        fragsSimple.Reset(42, 1, 1, ArenaMapKind.Desert);
        var fragsWithDrop = fragsSimple.Decide(in recoillessDropObs);
        Assert.True(
            MathF.Abs(fragsWithDrop.AimWorldX - fragsNoDrop.AimWorldX) > 10f &&
            fragsWithDrop.AimWorldX > 20f &&
            fragsWithDrop.AimWorldZ > 20f,
            $"Frags McGee SimpleTunedBotBrain must seek Recoilless drop at (45,45) even with full Manticore hardpoints (got Aim=({fragsWithDrop.AimWorldX:F1},{fragsWithDrop.AimWorldZ:F1}))");
    }

    private static bool PumpUntil(
        ServerMatchHost host,
        RemoteArenaSession[] clients,
        Func<bool> condition,
        ref long nowMs,
        int timeoutMs)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            nowMs += 16;
            host.StepOnce(nowMs);
            for (int i = 0; i < clients.Length; i++)
            {
                clients[i].PumpNetwork();
            }
            if (condition()) return true;
            Thread.Sleep(2);
        }
        return condition();
    }
}
