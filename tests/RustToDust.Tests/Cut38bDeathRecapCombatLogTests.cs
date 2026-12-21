using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using MessagePack;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.DirectoryService;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut38bDeathRecapCombatLogTests
    {
        [Fact]
        public void IncomingDamageLedger_RecordsMultiSource_Filters15sWindow_Evicts24Ring_AggregatesAndSortsKillingBlowFirst()
        {
            var ledger = new IncomingDamageLedger();

            // 1. Old entries beyond 15s lookback window must be filtered out
            ledger.Record(10.0f, DamageSourceKind.Contender, 1, "OldBot", "ironclad", "Ironclad", "autocannon", "20mm Autocannon", 90f, 10f, 120f);
            ledger.Record(14.5f, DamageSourceKind.PatronSpectator, 101, "Tourist Spectator", "patrol", "Patrol", "flak", "Flak Cannon", 50f, 0f, 200f);

            // 2. Recent entries within 15s window (at deathTime = 35.0f, cutoff = 20.0f)
            // Contender 2 hits 3 times with autocannon (high total damage)
            ledger.Record(21.0f, DamageSourceKind.Contender, 2, "Viper-02", "jackal", "Jackal", "autocannon", "20mm Autocannon", 60f, 10f, 80f);
            ledger.Record(23.0f, DamageSourceKind.Contender, 2, "Viper-02", "jackal", "Jackal", "autocannon", "20mm Autocannon", 50f, 20f, 75f);
            ledger.Record(25.0f, DamageSourceKind.Contender, 2, "Viper-02", "jackal", "Jackal", "autocannon", "20mm Autocannon", 40f, 15f, 70f);

            // Patron spectator hit + ring enforcement hit + self-splash
            ledger.Record(26.0f, DamageSourceKind.PatronSpectator, 102, "Elite Spectator", "exemplar", "Exemplar", "gilded_lance", "Gilded Lance", 35f, 5f, 140f);
            ledger.Record(27.0f, DamageSourceKind.RingEnforcement, 103, "Tourist Spectator", "patrol", "Patrol", "autocannon", "20mm Autocannon", 25f, 5f, 110f);
            ledger.Record(28.0f, DamageSourceKind.SelfSplash, 0, "Player", "paladin", "Paladin", "recoilless", "Recoilless Rifle", 12f, 3f, 2f);

            // 4 more distinct sources so total distinct groups in window = 8 (> 6 cap) -> overflow = 2 rows
            ledger.Record(29.0f, DamageSourceKind.Contender, 3, "Brute-03", "ironclad", "Ironclad", "flak", "Flak Cannon", 30f, 0f, 65f);
            ledger.Record(30.0f, DamageSourceKind.Contender, 4, "Scout-04", "jackal", "Jackal", "autocannon", "20mm Autocannon", 18f, 0f, 95f);
            ledger.Record(31.0f, DamageSourceKind.Contender, 5, "Mule-05", "mule", "Mule", "flak", "Flak Cannon", 9f, 0f, 50f);

            // Killing blow has lower damage than Viper-02, MUST still sort first!
            ledger.Record(35.0f, DamageSourceKind.Contender, 6, "Finisher-06", "paladin", "Paladin", "gilded_lance", "Gilded Lance", 0f, 22f, 44f, wasKillingBlow: true);

            var stats = new PlayerMatchStats(420f, 300f, 120f, 2, 5, 1, 1, 1, 0, 7, 12, 35.0f);
            var report = ledger.BuildReport(
                currentTime: 35.0f,
                cause: DeathCauseKind.CoreBreach,
                killerName: "Finisher-06",
                killerChassisName: "Paladin",
                killingWeaponName: "Gilded Lance",
                killingDistanceMeters: 44f,
                killerEntityId: 6,
                isSpectatorKiller: false,
                matchStats: stats,
                isFinalElimination: true);

            Assert.Equal(IncomingDamageLedger.MaxReportRows, report.Rows.Count);
            Assert.Equal(2, report.OverflowHitCount); // Mule-05 (1) + Ring/Self? Wait: 8 groups -> 6 kept, 2 overflow (1+1 hits)

            // Row 0 MUST be killing blow
            Assert.True(report.Rows[0].IsKillingBlow);
            Assert.Equal("Finisher-06", report.Rows[0].SourceName);
            Assert.Equal("Gilded Lance", report.Rows[0].WeaponName);
            Assert.Equal(22f, report.Rows[0].CoreDamage);
            Assert.Equal(44f, report.Rows[0].DistanceMeters);

            // Row 1 MUST be Viper-02 aggregated across 3 hits (150 armor + 45 core = 195 total)
            Assert.False(report.Rows[1].IsKillingBlow);
            Assert.Equal("Viper-02", report.Rows[1].SourceName);
            Assert.Equal(3, report.Rows[1].HitCount);
            Assert.Equal(150f, report.Rows[1].ArmorDamage, precision: 3);
            Assert.Equal(45f, report.Rows[1].CoreDamage, precision: 3);

            // Old entries (10.0s, 14.5s) MUST NOT appear anywhere
            Assert.DoesNotContain(report.Rows, r => r.SourceName == "OldBot");
            Assert.DoesNotContain(report.Rows, r => r.SourceEntityId == 101);

            // 3. Ring capacity eviction check: recording 30 more entries keeps Count == 24 and drops oldest
            ledger.Clear();
            Assert.Equal(0, ledger.Count);
            for (int i = 0; i < 30; i++)
            {
                ledger.Record(100f + i * 0.1f, DamageSourceKind.Contender, 10 + i, $"Attacker-{i}", "jackal", "Jackal", "autocannon", "20mm Autocannon", 10f, 0f, 50f);
            }
            Assert.Equal(IncomingDamageLedger.Capacity, ledger.Count);
            Assert.True(ledger.TryGetLatestKillingBlow(out _) == false);
        }

        [Fact]
        public void ChassisGrid_ApplyHit_CountsComponentsDestroyedOncePerStrippedHardpoint_AndArenaSessionTracksMatchStats()
        {
            // 1. Direct ChassisGrid transition test (0 double-counting on already-dead cell)
            var grid = new ChassisGrid(Catalog.Paladin);
            var hps = grid.Spec.Hardpoints;
            var wepHp = hps.First(h => ChassisGrid.CanFit(h, Catalog.Autocannon));
            Assert.True(grid.TryMount(Catalog.Autocannon, wepHp.Id, grantNewArmorDelta: false));
            Assert.True(grid.IsHardpointOperational(wepHp));

            // Strip all cells covered by wepHp except the first active cell
            int targetX = -1, targetY = -1;
            for (int dy = 0; dy < wepHp.Height; dy++)
            {
                for (int dx = 0; dx < wepHp.Width; dx++)
                {
                    int cx = wepHp.X + dx;
                    int cy = wepHp.Y + dy;
                    if (!grid.Spec.IsActive(cx, cy)) continue;
                    if (targetX < 0)
                    {
                        targetX = cx;
                        targetY = cy;
                    }
                    else
                    {
                        grid.Armor[cx, cy] = 0f;
                    }
                }
            }
            Assert.True(targetX >= 0);

            float localRight = ((float)targetX / Math.Max(1, grid.Spec.Width - 1)) * 2f - 1f;
            float localForward = 1f - ((float)targetY / Math.Max(1, grid.Spec.Height - 1)) * 2f;
            float localHeightNorm = 1f - ((float)targetY / Math.Max(1, grid.Spec.Height - 1));

            // Hit 1: partial armor damage, still operational (> 0.01f) -> 0 components destroyed
            float initArmor = grid.Armor[targetX, targetY];
            var r1 = grid.ApplyHit(localRight, localForward, localHeightNorm, initArmor * 0.4f, 0f);
            Assert.Equal(targetX, r1.CellX);
            Assert.Equal(targetY, r1.CellY);
            Assert.Equal(0, r1.ComponentsDestroyed);
            Assert.True(grid.IsHardpointOperational(wepHp));

            // Hit 2: strips remaining armor to 0 -> 1 component destroyed!
            var r2 = grid.ApplyHit(localRight, localForward, localHeightNorm, initArmor * 2.0f, 0f);
            Assert.Equal(1, r2.ComponentsDestroyed);
            Assert.False(grid.IsHardpointOperational(wepHp));

            // Hit 3: another hit to the SAME already-stripped cell -> MUST NOT double-count!
            var r3 = grid.ApplyHit(localRight, localForward, localHeightNorm, 50f, 0f);
            Assert.Equal(0, r3.ComponentsDestroyed);

            // 2. ArenaSession full damage funnel + victim DeathRecap + attacker stats
            using var session = new ArenaSession(seed: 3820, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var attacker = state.Contenders[0];
            var victim = state.Contenders[1];
            session.SetContenderPose(0, 0f, 0f, 0f);
            session.SetContenderPose(1, 0f, 35f, MathF.PI);

            // Guarantee victim has a mounted weapon and known low armor/core
            var vHp = victim.Grid.Spec.Hardpoints.First(h => h.Kind == HardpointKind.Weapon);
            if (victim.Grid.GetMountedOn(vHp.Id) is null)
            {
                victim.Grid.TryMount(Catalog.Autocannon, vHp.Id, grantNewArmorDelta: false);
            }
            for (int y = 0; y < victim.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < victim.Grid.Spec.Width; x++)
                {
                    if (victim.Grid.Spec.IsActive(x, y))
                    {
                        victim.Grid.Armor[x, y] = 15f;
                    }
                }
            }
            victim.Grid.ApplyReplicatedCoreHp(40f);
            victim.RespawnsRemaining = 0; // final elimination on death

            var sink = (IOrdnanceTargetSink)session;
            ulong victimStable = ArenaSession.ContenderStableIdBase + (ulong)victim.Id;

            // Hit 1: 25 dmg on a 15-armor cell -> 15 armor + 10 core + 1 component destroyed (if single-cell hardpoint)
            sink.ApplyDirectHit(
                victimStable,
                (victim.X, victim.Y, victim.Z),
                new Vector3(0f, 0f, 1f),
                new Vector3(attacker.X, attacker.Y, attacker.Z),
                WeaponVisualClass.Autocannon,
                Catalog.Autocannon.Id,
                isAirburst: false,
                damage: 25f,
                heatTransfer: 0f,
                shooterContender: attacker,
                shooterLabel: attacker.Name,
                isSpectatorShooter: false,
                shooterEntityId: attacker.Id);

            Assert.Equal(attacker.ArmorDamageDealt + attacker.CoreDamageDealt, attacker.DamageDealt, precision: 3);
            Assert.True(attacker.ArmorDamageDealt > 0f);
            Assert.True(attacker.CoreDamageDealt > 0f);
            Assert.Equal(1, attacker.CoreHits);
            Assert.Equal(0, attacker.CoreBreaches);
            Assert.True(attacker.CombatStatsVersion >= 1);

            // Hit 2: lethal 60 dmg -> CoreBreach, Kills = 1, victim LastDeathRecap populated
            sink.ApplyDirectHit(
                victimStable,
                (victim.X, victim.Y, victim.Z),
                new Vector3(0f, 0f, 1f),
                new Vector3(attacker.X, attacker.Y, attacker.Z),
                WeaponVisualClass.GaussRail,
                Catalog.GildedLance.Id,
                isAirburst: false,
                damage: 60f,
                heatTransfer: 0f,
                shooterContender: attacker,
                shooterLabel: attacker.Name,
                isSpectatorShooter: false,
                shooterEntityId: attacker.Id);

            Assert.Equal(1, attacker.CoreBreaches);
            Assert.Equal(2, attacker.CoreHits);
            Assert.Equal(1, attacker.Kills);
            Assert.Equal(1, attacker.ContenderKills);
            Assert.Equal(attacker.ArmorDamageDealt + attacker.CoreDamageDealt, attacker.DamageDealt, precision: 3);

            Assert.NotNull(victim.LastDeathRecap);
            Assert.Equal(1, victim.DeathRecapVersion);
            Assert.True(victim.LastDeathRecap!.IsFinalElimination);
            Assert.Equal(DeathCauseKind.CoreBreach, victim.LastDeathRecap.Cause);
            Assert.Equal(attacker.Name, victim.LastDeathRecap.KillerName);
            Assert.Equal(Catalog.GildedLance.Name, victim.LastDeathRecap.KillingWeaponName);
            Assert.InRange(victim.LastDeathRecap.KillingDistanceMeters, 30f, 40f);
            Assert.Equal(2, victim.LastDeathRecap.Rows.Count);
            Assert.True(victim.LastDeathRecap.Rows[0].IsKillingBlow);
        }

        [Fact]
        public void ApplySplashDamage_RecordsTrueLiveShooterDistance_NotBlastOffset()
        {
            using var session = new ArenaSession(seed: 3825, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var shooter = state.Contenders[0];
            var victim = state.Contenders[1];
            session.SetContenderPose(0, 0f, 0f, 0f);
            session.SetContenderPose(1, 0f, 95f, MathF.PI);
            for (int y = 0; y < victim.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < victim.Grid.Spec.Width; x++)
                {
                    if (victim.Grid.Spec.IsActive(x, y))
                    {
                        victim.Grid.Armor[x, y] = 10f;
                    }
                }
            }
            victim.Grid.ApplyReplicatedCoreHp(20f);
            victim.RespawnsRemaining = 0;

            var sink = (IOrdnanceTargetSink)session;
            // Blast center is ~1.5 m from victim while shooter is ~95 m away
            Vector3 blastCenter = new(victim.X + 1.5f, victim.Y, victim.Z);
            sink.ApplySplashDamage(
                blastCenter,
                radius: 8f,
                splashDamage: 120f,
                heatTransfer: 0f,
                WeaponVisualClass.Explosive,
                Catalog.Recoilless.Id,
                shooterContender: shooter,
                shooterLabel: shooter.Name,
                isSpectatorShooter: false,
                shooterEntityId: shooter.Id,
                ignoreStableId: 0);

            Assert.NotNull(victim.LastDeathRecap);
            Assert.InRange(victim.LastDeathRecap!.KillingDistanceMeters, 85f, 105f);
            Assert.Single(victim.LastDeathRecap.Rows);
            Assert.InRange(victim.LastDeathRecap.Rows[0].DistanceMeters, 85f, 105f);

            // Also verify Patron Spectator splash records spectator distance (~75 m), not blast offset
            var victim2 = state.Contenders[2];
            var spec = state.Spectators.Spectators[0];
            session.SetContenderPose(2, 120f, 0f, 0f);
            spec.X = 120f;
            spec.Z = 75f;
            for (int y = 0; y < victim2.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < victim2.Grid.Spec.Width; x++)
                {
                    if (victim2.Grid.Spec.IsActive(x, y))
                    {
                        victim2.Grid.Armor[x, y] = 10f;
                    }
                }
            }
            victim2.Grid.ApplyReplicatedCoreHp(20f);
            victim2.RespawnsRemaining = 0;

            sink.ApplySplashDamage(
                new Vector3(victim2.X, victim2.Y, victim2.Z + 1.8f),
                radius: 8f,
                splashDamage: 120f,
                heatTransfer: 0f,
                WeaponVisualClass.Explosive,
                "flak",
                shooterContender: null,
                shooterLabel: "Tourist Spectator",
                isSpectatorShooter: true,
                shooterEntityId: spec.Id,
                ignoreStableId: 0);

            Assert.NotNull(victim2.LastDeathRecap);
            Assert.InRange(victim2.LastDeathRecap!.KillingDistanceMeters, 70f, 90f);
            Assert.Single(victim2.LastDeathRecap.Rows);
            Assert.InRange(victim2.LastDeathRecap.Rows[0].DistanceMeters, 70f, 90f);
        }

        [Fact]
        public void ResetForRedrop_ClearsIncomingDamageAndRecap_WhilePreservingMatchStatsAcrossRespawns()
        {
            using var session = new ArenaSession(seed: 3821, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var p = state.Contenders[0];
            var enemy = state.Contenders[1];
            session.SetContenderPose(0, 0f, 0f, 0f);
            session.SetContenderPose(1, 20f, 0f, 0f);

            // Credit p with combat stats before p dies and respawns
            p.DamageDealt = 320f;
            p.ArmorDamageDealt = 240f;
            p.CoreDamageDealt = 80f;
            p.ComponentsDestroyed = 3;
            p.CoreHits = 4;
            p.CoreBreaches = 1;
            p.Kills = 1;
            p.ContenderKills = 1;
            p.SpectatorKills = 0;
            p.CombatStatsVersion = 7;
            p.RespawnsRemaining = 1;

            // Kill p -> WaitingForRespawnWave with populated IncomingDamage & LastDeathRecap
            session.ForceEliminateContender(p.Id, killer: enemy);
            Assert.Equal(ContenderLifecycle.WaitingForRespawnWave, p.Lifecycle);
            Assert.NotNull(p.LastDeathRecap);
            Assert.False(p.LastDeathRecap!.IsFinalElimination);
            Assert.True(p.IncomingDamage.Count > 0);

            // Respawn p
            p.ResetForRedrop(Catalog.CreateStarterBuggy(), 10f, 0f, 10f, 0f, state.Time);

            Assert.Equal(0, p.IncomingDamage.Count);
            Assert.Null(p.LastDeathRecap);

            // Match-long combat stats MUST survive ResetForRedrop intact
            Assert.Equal(320f, p.DamageDealt);
            Assert.Equal(240f, p.ArmorDamageDealt);
            Assert.Equal(80f, p.CoreDamageDealt);
            Assert.Equal(3, p.ComponentsDestroyed);
            Assert.Equal(4, p.CoreHits);
            Assert.Equal(1, p.CoreBreaches);
            Assert.Equal(1, p.Kills);
            Assert.Equal(1, p.ContenderKills);
            Assert.Equal(7, p.CombatStatsVersion);

            // Subsequent death in new life records ONLY the new life's hits (not enemy from life 1)
            var enemy2 = state.Contenders[2];
            p.Lifecycle = ContenderLifecycle.Active;
            p.RespawnsRemaining = 0;
            session.ForceEliminateContender(p.Id, killer: enemy2);
            Assert.NotNull(p.LastDeathRecap);
            Assert.Equal(enemy2.Name, p.LastDeathRecap!.KillerName);
            Assert.DoesNotContain(p.LastDeathRecap.Rows, r => r.SourceEntityId == enemy.Id);
            Assert.Equal(320f, p.LastDeathRecap.MatchStats.DamageDealt);
        }

        [Fact]
        public void EvictWaitingContenders_PromotesRespawnWaitRecapToFinalPlacementAndBumpsVersion()
        {
            using var session = new ArenaSession(seed: 3822, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var p = state.Contenders[0];
            var killer = state.Contenders[1];
            p.RespawnsRemaining = 1;

            session.ForceEliminateContender(p.Id, killer: killer);
            Assert.Equal(ContenderLifecycle.WaitingForRespawnWave, p.Lifecycle);
            Assert.NotNull(p.LastDeathRecap);
            Assert.False(p.LastDeathRecap!.IsFinalElimination);
            int verBeforeEvict = p.DeathRecapVersion;

            // Shrink safe radius to cutoff so CheckFinalRingCutoff triggers EvictWaitingContenders
            state.Spectators.SetReplicatedSafeRadius(DropWaveConfig.GetCutoffRadius(state.MapKind));
            state.OrbitalDrop.CheckFinalRingCutoff();

            Assert.Equal(ContenderLifecycle.Eliminated, p.Lifecycle);
            Assert.True(p.DeathRecapVersion > verBeforeEvict);
            Assert.True(p.LastDeathRecap.IsFinalElimination);
            Assert.Equal(state.Contenders.Count, p.LastDeathRecap.MatchStats.Placement);
            Assert.Equal(state.Contenders.Count, p.LastDeathRecap.MatchStats.TotalContenders);
        }

        [Fact]
        public void WireProtocolV12_MessagePackRoundTripsEvents_ZeroCorePvsBloat_AndPeerOnlyDelivery()
        {
            Assert.Equal((ushort)14, ServerMatchHost.ProtocolVersion);
            Assert.Equal(14, new DirectoryHeartbeatRequest().ProtocolVersion);

            // 1. CorePvs zero-byte invariance
            var cleanState = new MatchState(seed: 3823, ArenaMapKind.Desert, skipInitialDrop: true);
            var populatedState = new MatchState(seed: 3823, ArenaMapKind.Desert, skipInitialDrop: true);
            var cPop = populatedState.Contenders[0];
            cPop.ArmorDamageDealt = 500f;
            cPop.CoreDamageDealt = 180f;
            cPop.DamageDealt = 680f;
            cPop.ComponentsDestroyed = 4;
            cPop.CoreHits = 9;
            cPop.CoreBreaches = 2;
            cPop.IncomingDamage.Record(5f, DamageSourceKind.Contender, 1, "Bot-1", "jackal", "Jackal", "autocannon", "20mm Autocannon", 40f, 10f, 60f, true);
            cPop.LastDeathRecap = cPop.IncomingDamage.BuildReport(
                5f, DeathCauseKind.CoreBreach, "Bot-1", "Jackal", "20mm Autocannon", 60f, 1, false,
                cPop.GetMatchStats(populatedState), isFinalElimination: true);

            byte[] coreClean = SnapshotCodec.EncodeCorePvs(
                1, 10, 20, 1.5f, 5, 50, 450f, MatchPhase.Active, null, 0, 0xFFF,
                cleanState.Contenders[0], Vector3.Zero, Array.Empty<NetContenderState>(), Array.Empty<NetWalkerEntry>(), Array.Empty<NetSpectatorState>());
            byte[] corePop = SnapshotCodec.EncodeCorePvs(
                1, 10, 20, 1.5f, 5, 50, 450f, MatchPhase.Active, null, 0, 0xFFF,
                cPop, Vector3.Zero, Array.Empty<NetContenderState>(), Array.Empty<NetWalkerEntry>(), Array.Empty<NetSpectatorState>());
            Assert.Equal(coreClean.Length, corePop.Length);
            Assert.Equal(coreClean, corePop);

            // 2. MessagePack ISimEvent round-trip (Union 25 & Union 26)
            ISimEvent recapEv = DeathRecapEvent.FromReport(0, 3, cPop.LastDeathRecap!);
            byte[] recapBytes = MessagePackSerializer.Serialize(recapEv);
            var recapBack = Assert.IsType<DeathRecapEvent>(MessagePackSerializer.Deserialize<ISimEvent>(recapBytes));
            Assert.Equal(0, recapBack.VictimContenderId);
            Assert.Equal(3, recapBack.RecapVersion);
            Assert.Equal("Bot-1", recapBack.KillerName);
            Assert.Single(recapBack.Rows);
            Assert.Equal(4, recapBack.ComponentsDestroyed);
            Assert.Equal(2, recapBack.CoreBreaches);

            ISimEvent statsEv = new PlayerCombatStatsEvent
            {
                ContenderId = 0,
                StatsVersion = 12,
                DamageDealt = 680f,
                ArmorDamageDealt = 500f,
                CoreDamageDealt = 180f,
                ComponentsDestroyed = 4,
                CoreHits = 9,
                CoreBreaches = 2,
                Kills = 2,
                ContenderKills = 2,
                SpectatorKills = 0
            };
            byte[] statsBytes = MessagePackSerializer.Serialize(statsEv);
            var statsBack = Assert.IsType<PlayerCombatStatsEvent>(MessagePackSerializer.Deserialize<ISimEvent>(statsBytes));
            Assert.Equal(12, statsBack.StatsVersion);
            Assert.Equal(680f, statsBack.DamageDealt);
            Assert.Equal(4, statsBack.ComponentsDestroyed);
            Assert.Equal(2, statsBack.CoreBreaches);

            // 3. ServerMatchHost -> RemoteArenaSession peer-only delivery (2 clients)
            using var host = new ServerMatchHost(
                IPAddress.Loopback, 0, seed: 3824, ArenaMapKind.Desert,
                autoRestartSec: 0, maxHumans: 4);
            long nowMs = Environment.TickCount64;
            using var clientA = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "Alpha");
            using var clientB = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "Bravo");

            for (int t = 0; t < 200 && (!clientA.IsJoined || !clientB.IsJoined); t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                clientA.BeginRenderFrame(1f / 60f, 0f);
                clientB.BeginRenderFrame(1f / 60f, 0f);
                Thread.Sleep(10);
            }
            Assert.True(clientA.IsJoined && clientB.IsJoined);

            int idA = clientA.LocalContenderId;
            int idB = clientB.LocalContenderId;
            Assert.NotEqual(idA, idB);

            // Isolate contenders away from combat bots so only our scripted hits occur
            for (int i = 0; i < host.Session.State.Contenders.Count; i++)
            {
                host.Session.SetContenderPose(i, -620f + i * 18f, -620f);
                host.Session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }
            int botVictimId = Enumerable.Range(0, host.Session.State.Contenders.Count)
                .First(i => i != idA && i != idB);
            var hostA = host.Session.State.Contenders[idA];
            var hostB = host.Session.State.Contenders[idB];
            var hostVictim = host.Session.State.Contenders[botVictimId];
            host.Session.State.OrbitalDrop.CancelContenderPod(idA, emitEvent: false);
            host.Session.State.OrbitalDrop.CancelContenderPod(idB, emitEvent: false);
            host.Session.State.OrbitalDrop.CancelContenderPod(botVictimId, emitEvent: false);
            hostA.Lifecycle = ContenderLifecycle.Active;
            hostB.Lifecycle = ContenderLifecycle.Active;
            hostVictim.Lifecycle = ContenderLifecycle.Active;
            host.Session.SetContenderPose(idA, 0f, 0f, 0f);
            host.Session.SetContenderPose(botVictimId, 0f, 25f, MathF.PI);
            hostVictim.Grid.ApplyReplicatedCoreHp(20f);
            hostVictim.RespawnsRemaining = 0;

            var sink = (IOrdnanceTargetSink)host.Session;
            sink.ApplyDirectHit(
                ArenaSession.ContenderStableIdBase + (ulong)botVictimId,
                (hostVictim.X, hostVictim.Y, hostVictim.Z),
                new Vector3(0f, 0f, 1f),
                new Vector3(hostA.X, hostA.Y, hostA.Z),
                WeaponVisualClass.Autocannon,
                Catalog.Autocannon.Id,
                isAirburst: false,
                damage: 80f,
                heatTransfer: 0f,
                shooterContender: hostA,
                shooterLabel: hostA.Name,
                isSpectatorShooter: false,
                shooterEntityId: idA);

            // Step past 0.5s throttle so PlayerCombatStatsEvent emits reliably
            var eventsA = new List<ISimEvent>();
            var eventsB = new List<ISimEvent>();
            bool sawStatsA = false;
            bool sawStatsBForA = false;
            for (int t = 0; t < 45; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                clientA.BeginRenderFrame(1f / 60f, 0f);
                clientB.BeginRenderFrame(1f / 60f, 0f);
                clientA.DrainSimEvents(eventsA);
                clientB.DrainSimEvents(eventsB);
                if (eventsA.OfType<PlayerCombatStatsEvent>().Any(e => e.ContenderId == idA)) sawStatsA = true;
                if (eventsB.OfType<PlayerCombatStatsEvent>().Any(e => e.ContenderId == idA)) sawStatsBForA = true;
                eventsA.Clear();
                eventsB.Clear();
                Thread.Sleep(3);
            }
            Assert.True(sawStatsA, "Expected Client A to receive its own PlayerCombatStatsEvent.");
            Assert.False(sawStatsBForA, "ServerMatchHost must NEVER send Client A's PlayerCombatStatsEvent to Client B.");
            Assert.Equal(1, clientA.LocalMatchStats.Kills);
            Assert.Equal(1, clientA.LocalMatchStats.CoreBreaches);

            // Now kill Client A (with respawns remaining) -> ONLY Client A receives DeathRecapEvent
            hostA.RespawnsRemaining = 1;
            host.Session.ForceEliminateContender(idA, killer: host.Session.State.Contenders[idB]);
            bool sawRecapA = false;
            bool sawRecapBForA = false;
            for (int t = 0; t < 35; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                clientA.BeginRenderFrame(1f / 60f, 0f);
                clientB.BeginRenderFrame(1f / 60f, 0f);
                clientA.DrainSimEvents(eventsA);
                clientB.DrainSimEvents(eventsB);
                if (eventsA.OfType<DeathRecapEvent>().Any(e => e.VictimContenderId == idA)) sawRecapA = true;
                if (eventsB.OfType<DeathRecapEvent>().Any(e => e.VictimContenderId == idA)) sawRecapBForA = true;
                eventsA.Clear();
                eventsB.Clear();
                Thread.Sleep(3);
            }
            Assert.True(sawRecapA, "Expected Client A to receive its own DeathRecapEvent.");
            Assert.False(sawRecapBForA, "ServerMatchHost must NEVER send Client A's DeathRecapEvent to Client B.");
            Assert.NotNull(clientA.LocalDeathRecap);
            Assert.Null(clientB.LocalDeathRecap);
            Assert.Equal(host.Session.State.Contenders[idB].Name, clientA.LocalDeathRecap!.KillerName);
            Assert.Equal(1, clientA.LocalDeathRecap.MatchStats.Kills);
        }
    }
}
