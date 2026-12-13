using System;
using System.Collections.Generic;
using System.Diagnostics;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;

namespace RustToDust.ArenaBench
{
    public sealed record SlotMatchResult(
        int SlotId,
        byte SquadId,
        string BotId,
        int Place,
        bool Survived,
        int ContenderKills,
        int SpectatorKills,
        float DamageDealt,
        int UpgradesCompleted,
        float SurvivalSec,
        long DecisionStopwatchTicks,
        int DecisionCalls,
        double MaxDecisionMs,
        int EliminationOrder,
        float DamageTaken = 0f,
        int HeatStalls = 0,
        int SalvagePickups = 0,
        int RingDeaths = 0,
        string EliminationCause = "none",
        double MeanEngagementRangeM = 0.0,
        int EngagementHitCount = 0,
        float HealingDone = 0f,
        int RepairPickups = 0,
        int ContestedPickups = 0);

    public enum MatchEndReason
    {
        LastStanding,
        Timeout
    }

    public sealed record MatchFixtureResult(
        MatchFixture Fixture,
        float DurationSec,
        MatchEndReason EndReason,
        SlotMatchResult[] SlotResults,
        IReadOnlyList<Rating.TeamPerformance> TeamPerformances,
        IReadOnlyDictionary<byte, int> SquadRanks,
        MatchBalanceRecord? BalanceRecord = null)
    {
        public bool TimedOut => EndReason == MatchEndReason.Timeout;
    }

    public sealed record InspectTimelineEvent(
        float TimeSec,
        string Kind,
        string Summary);

    public sealed record InspectMatchReport(
        MatchFixtureResult Result,
        IReadOnlyList<string> SpawnLines,
        IReadOnlyList<InspectTimelineEvent> Upgrades,
        IReadOnlyList<InspectTimelineEvent> KillFeed,
        IReadOnlyList<string> EliminationCauses);

    public static class MatchRunner
    {
        public static MatchFixtureResult RunFixture(
            MatchFixture fixture,
            Func<string, IBotBrain> brainFactory,
            float maxSimSeconds = BenchClock.MaxSeconds,
            bool enableParallelAi = true) =>
            RunFixture(fixture, brainFactory, maxSimSeconds, enableParallelAi, onSessionCreated: null);

        internal static MatchFixtureResult RunFixture(
            MatchFixture fixture,
            Func<string, IBotBrain> brainFactory,
            float maxSimSeconds,
            bool enableParallelAi,
            Action<ArenaSession>? onSessionCreated)
        {
            ArgumentNullException.ThrowIfNull(fixture);
            ArgumentNullException.ThrowIfNull(brainFactory);

            using var session = new ArenaSession(
                seed: fixture.Seed,
                mapKind: fixture.MapKind,
                slot0Human: false,
                skipInitialDrop: !fixture.WithDrop,
                startInLobby: false,
                squadSize: fixture.SquadSize,
                initialScars: null,
                botBrainFactory: slot => brainFactory(fixture.SlotBotIds[slot]),
                recordStepEvents: true,
                enableParallelAi: enableParallelAi,
                spectatorBrainFactory: s => LiveBotRoster.CreateBrainForSpectator(fixture.Seed, s.Tier, s.Id));

            onSessionCreated?.Invoke(session);

            if (!fixture.WithDrop)
            {
                for (int i = 0; i < session.State.Contenders.Count; i++)
                {
                    session.State.Contenders[i].RespawnsRemaining = 0;
                }
            }

            var telemetry = new StepTelemetryAccumulator(session.State.Contenders.Count);
            var balanceAcc = new BalanceTelemetryAccumulator(session.State.Contenders, fixture.SquadSize);
            var stepEvents = new List<ISimEvent>(64);
            session.DrainStepEvents(stepEvents);

            int maxTicks = Math.Max(1, (int)MathF.Ceiling(maxSimSeconds / ArenaSession.FixedDt));
            for (int tick = 0; tick < maxTicks && session.State.Phase != MatchPhase.Completed; tick++)
            {
                session.Step();
                stepEvents.Clear();
                session.DrainStepEvents(stepEvents);
                telemetry.Consume(stepEvents);
                balanceAcc.RecordTickAndEvents(session.State, stepEvents);
            }

            MatchEndReason endReason = session.State.Phase == MatchPhase.Completed
                ? MatchEndReason.LastStanding
                : MatchEndReason.Timeout;
            return BuildFixtureResult(fixture, session, endReason, telemetry, balanceAcc);
        }

        public static InspectMatchReport RunInspect(
            MatchFixture fixture,
            Func<string, IBotBrain> brainFactory,
            float maxSimSeconds = BenchClock.MaxSeconds)
        {
            ArgumentNullException.ThrowIfNull(fixture);
            ArgumentNullException.ThrowIfNull(brainFactory);

            using var session = new ArenaSession(
                seed: fixture.Seed,
                mapKind: fixture.MapKind,
                slot0Human: false,
                skipInitialDrop: !fixture.WithDrop,
                startInLobby: false,
                squadSize: fixture.SquadSize,
                initialScars: null,
                botBrainFactory: slot => brainFactory(fixture.SlotBotIds[slot]),
                recordStepEvents: true,
                spectatorBrainFactory: s => LiveBotRoster.CreateBrainForSpectator(fixture.Seed, s.Tier, s.Id));

            if (!fixture.WithDrop)
            {
                for (int i = 0; i < session.State.Contenders.Count; i++)
                {
                    session.State.Contenders[i].RespawnsRemaining = 0;
                }
            }

            var state = session.State;
            var spawnLines = new List<string>(state.Contenders.Count);
            var prevChassis = new string[state.Contenders.Count];
            var prevMounted = new string[state.Contenders.Count];
            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                prevChassis[i] = c.Grid.Spec.Id;
                prevMounted[i] = FormatMounted(c.Grid);
                spawnLines.Add(
                    $"Slot {c.Id,2} | Squad {c.SquadId} | {fixture.SlotBotIds[c.Id],-16} | {c.Grid.Spec.Id,-10} | ({c.X,7:F1}, {c.Y,6:F1}, {c.Z,7:F1}) | yaw={c.Yaw:F2}");
            }

            var upgrades = new List<InspectTimelineEvent>();
            var killFeed = new List<InspectTimelineEvent>();
            var elimCauses = new string[state.Contenders.Count];
            var lastFatalHitByTarget = new Dictionary<int, HitImpactEvent>();
            var telemetry = new StepTelemetryAccumulator(state.Contenders.Count);
            var stepEvents = new List<ISimEvent>(64);

            // Drain initial events from constructor
            session.DrainStepEvents(stepEvents);

            int maxTicks = Math.Max(1, (int)MathF.Ceiling(maxSimSeconds / ArenaSession.FixedDt));
            for (int tick = 0; tick < maxTicks && state.Phase != MatchPhase.Completed; tick++)
            {
                session.Step();
                stepEvents.Clear();
                session.DrainStepEvents(stepEvents);
                telemetry.Consume(stepEvents);

                float t = state.Time;
                for (int e = 0; e < stepEvents.Count; e++)
                {
                    switch (stepEvents[e])
                    {
                        case HitImpactEvent hit when hit.TargetKind == (byte)HitTargetKind.Contender && hit.Killed:
                            lastFatalHitByTarget[hit.TargetId] = hit;
                            break;

                        case ContenderLoadoutEvent loadout:
                        {
                            int cid = loadout.ContenderId;
                            if (cid >= 0 && cid < state.Contenders.Count)
                            {
                                var c = state.Contenders[cid];
                                string botId = fixture.SlotBotIds[cid];
                                if (!string.Equals(prevChassis[cid], loadout.ChassisId, StringComparison.Ordinal))
                                {
                                    upgrades.Add(new InspectTimelineEvent(
                                        t,
                                        "CHASSIS_SWAP",
                                        $"Slot {cid} ({botId}) swapped chassis {prevChassis[cid]} -> {loadout.ChassisId} at ({c.X:F1}, {c.Z:F1})"));
                                    prevChassis[cid] = loadout.ChassisId;
                                    prevMounted[cid] = FormatMounted(c.Grid);
                                }
                                else
                                {
                                    string nowMounted = FormatMounted(c.Grid);
                                    if (!string.Equals(prevMounted[cid], nowMounted, StringComparison.Ordinal))
                                    {
                                        upgrades.Add(new InspectTimelineEvent(
                                            t,
                                            "EQUIP",
                                            $"Slot {cid} ({botId}) equipped module -> [{nowMounted}]"));
                                        prevMounted[cid] = nowMounted;
                                    }
                                }
                            }
                            break;
                        }

                        case ContenderEliminatedEvent elim:
                        {
                            int vid = elim.VictimId;
                            string victimBot = vid >= 0 && vid < fixture.SlotBotIds.Length ? fixture.SlotBotIds[vid] : "?";
                            string killerLabel;
                            string weaponId = "unknown";
                            float kx = 0f, kz = 0f;

                            if (elim.IsSpectatorKiller)
                            {
                                killerLabel = $"Spectator#{elim.KillerId}";
                            }
                            else if (elim.KillerId >= 0 && elim.KillerId < fixture.SlotBotIds.Length)
                            {
                                killerLabel = $"Slot {elim.KillerId} ({fixture.SlotBotIds[elim.KillerId]})";
                            }
                            else
                            {
                                killerLabel = "Environment/Ring";
                            }

                            if (lastFatalHitByTarget.TryGetValue(vid, out var fatalHit))
                            {
                                if (!string.IsNullOrEmpty(fatalHit.WeaponId))
                                {
                                    weaponId = fatalHit.WeaponId;
                                }
                                kx = fatalHit.HitX;
                                kz = fatalHit.HitZ;
                            }
                            else if (vid >= 0 && vid < state.Contenders.Count)
                            {
                                kx = state.Contenders[vid].X;
                                kz = state.Contenders[vid].Z;
                            }

                            var vState = vid >= 0 && vid < state.Contenders.Count ? state.Contenders[vid] : null;
                            bool permanent = (ContenderLifecycle)elim.VictimLifecycleByte == ContenderLifecycle.Eliminated;
                            string statusTag = permanent ? "ELIMINATED" : "DOWNED(respawn)";
                            string summary = $"{killerLabel} -> Slot {vid} ({victimBot}) via [{weaponId}] at ({kx:F1}, {kz:F1}) [{statusTag}]";
                            killFeed.Add(new InspectTimelineEvent(t, "KILL", summary));

                            if (permanent && vState is not null)
                            {
                                elimCauses[vid] = $"{t:F1}s: {killerLabel} ({weaponId})";
                            }
                            break;
                        }
                    }
                }
            }

            MatchEndReason endReason = state.Phase == MatchPhase.Completed
                ? MatchEndReason.LastStanding
                : MatchEndReason.Timeout;
            var result = BuildFixtureResult(fixture, session, endReason, telemetry);

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                if (string.IsNullOrEmpty(elimCauses[i]))
                {
                    var c = state.Contenders[i];
                    elimCauses[i] = c.Alive
                        ? $"SURVIVED ({c.Grid.CoreHp:F0}/{c.Grid.MaxCoreHp:F0} core, {c.Grid.TotalArmorRatio() * 100f:F0}% armor)"
                        : $"Eliminated at {c.EliminatedAtTime ?? state.Time:F1}s (ring/respawn cutoff)";
                }
            }

            return new InspectMatchReport(result, spawnLines, upgrades, killFeed, elimCauses);
        }

        private static string FormatMounted(ChassisGrid grid)
        {
            if (grid.Mounted.Count == 0)
            {
                return "none";
            }
            var names = new string[grid.Mounted.Count];
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                names[i] = grid.Mounted[i].Spec.Id;
            }
            return string.Join(",", names);
        }

        private static MatchFixtureResult BuildFixtureResult(
            MatchFixture fixture,
            ArenaSession session,
            MatchEndReason endReason,
            StepTelemetryAccumulator? telemetry = null,
            BalanceTelemetryAccumulator? balanceAcc = null)
        {
            bool timedOut = endReason == MatchEndReason.Timeout;
            var state = session.State;
            bool canRespawn = state.OrbitalDrop.CanAnyWaitingContenderRespawn();
            int n = state.Contenders.Count;

            var slotOrder = new List<ContenderSortKey>(n);
            for (int i = 0; i < n; i++)
            {
                var c = state.Contenders[i];
                int lifeTier = c.Alive ? 2 : (c.WaitingForRespawn && canRespawn ? 1 : 0);
                float coreRatio = c.Grid.MaxCoreHp > 0f ? Math.Clamp(c.Grid.CoreHp / c.Grid.MaxCoreHp, 0f, 1f) : 0f;
                float armorRatio = c.Grid.TotalArmorRatio();
                float rdx = c.X - state.Spectators.SafeCenterX;
                float rdz = c.Z - state.Spectators.SafeCenterZ;
                float distSq = rdx * rdx + rdz * rdz;
                float elimTime = c.EliminatedAtTime ?? 0f;

                slotOrder.Add(new ContenderSortKey(
                    SlotId: c.Id,
                    SquadId: c.SquadId,
                    LifeTier: lifeTier,
                    CoreRatio: coreRatio,
                    ArmorRatio: armorRatio,
                    DamageDealt: c.DamageDealt,
                    NegDistSq: -distSq,
                    EliminatedAtTime: elimTime,
                    EliminationOrder: c.EliminationOrder));
            }

            slotOrder.Sort(CompareContenders);

            var slotRanks = new int[n];
            for (int i = 0; i < slotOrder.Count; i++)
            {
                if (i == 0)
                {
                    slotRanks[slotOrder[i].SlotId] = 1;
                }
                else
                {
                    slotRanks[slotOrder[i].SlotId] = AreContenderKeysTied(slotOrder[i - 1], slotOrder[i])
                        ? slotRanks[slotOrder[i - 1].SlotId]
                        : i + 1;
                }
            }

            var squadRanksDict = new Dictionary<byte, int>();
            var teamPerformances = new List<Rating.TeamPerformance>();

            if (fixture.SquadSize > 1)
            {
                var squads = new Dictionary<byte, List<ContenderState>>();
                for (int i = 0; i < n; i++)
                {
                    var c = state.Contenders[i];
                    if (!squads.TryGetValue(c.SquadId, out var members))
                    {
                        members = new List<ContenderState>(fixture.SquadSize);
                        squads[c.SquadId] = members;
                    }
                    members.Add(c);
                }

                var squadKeys = new List<SquadSortKey>(squads.Count);
                foreach (var kv in squads)
                {
                    int aliveCount = 0;
                    int waitingCount = 0;
                    float healthSum = 0f;
                    float dmgSum = 0f;
                    float minDistSq = float.PositiveInfinity;
                    float lastElimTime = 0f;
                    int lastElimOrder = 0;

                    foreach (var m in kv.Value)
                    {
                        dmgSum += m.DamageDealt;
                        if (m.Alive)
                        {
                            aliveCount++;
                            float core = m.Grid.MaxCoreHp > 0f ? Math.Clamp(m.Grid.CoreHp / m.Grid.MaxCoreHp, 0f, 1f) : 0f;
                            healthSum += core + m.Grid.TotalArmorRatio();
                            float rdx = m.X - state.Spectators.SafeCenterX;
                            float rdz = m.Z - state.Spectators.SafeCenterZ;
                            float d2 = rdx * rdx + rdz * rdz;
                            if (d2 < minDistSq) minDistSq = d2;
                        }
                        else if (m.WaitingForRespawn && canRespawn)
                        {
                            waitingCount++;
                            float core = m.Grid.MaxCoreHp > 0f ? Math.Clamp(m.Grid.CoreHp / m.Grid.MaxCoreHp, 0f, 1f) : 0f;
                            healthSum += core + m.Grid.TotalArmorRatio();
                            float rdx = m.X - state.Spectators.SafeCenterX;
                            float rdz = m.Z - state.Spectators.SafeCenterZ;
                            float d2 = rdx * rdx + rdz * rdz;
                            if (d2 < minDistSq) minDistSq = d2;
                        }
                        else
                        {
                            float et = m.EliminatedAtTime ?? 0f;
                            if (et > lastElimTime) lastElimTime = et;
                            if (m.EliminationOrder > lastElimOrder) lastElimOrder = m.EliminationOrder;
                        }
                    }

                    bool isSquadAlive = aliveCount + waitingCount > 0;
                    if (!float.IsFinite(minDistSq))
                    {
                        minDistSq = 0f;
                    }

                    squadKeys.Add(new SquadSortKey(
                        SquadId: kv.Key,
                        IsAlive: isSquadAlive,
                        AliveMemberCount: aliveCount,
                        WaitingMemberCount: waitingCount,
                        HealthSum: healthSum,
                        DamageSum: dmgSum,
                        NegMinDistSq: -minDistSq,
                        LastElimTime: lastElimTime,
                        LastElimOrder: lastElimOrder));
                }

                squadKeys.Sort(CompareSquads);

                for (int i = 0; i < squadKeys.Count; i++)
                {
                    int rank = i == 0
                        ? 1
                        : (AreSquadKeysTied(squadKeys[i - 1], squadKeys[i]) ? squadRanksDict[squadKeys[i - 1].SquadId] : i + 1);
                    byte sqId = squadKeys[i].SquadId;
                    squadRanksDict[sqId] = rank;
                    if (!timedOut)
                    {
                        string botId = sqId < fixture.SquadBotIds.Length ? fixture.SquadBotIds[sqId] : fixture.SlotBotIds[0];
                        teamPerformances.Add(new Rating.TeamPerformance(rank, new[] { botId }));
                    }
                }
            }
            else if (!timedOut)
            {
                for (int i = 0; i < slotOrder.Count; i++)
                {
                    int sid = slotOrder[i].SlotId;
                    teamPerformances.Add(new Rating.TeamPerformance(slotRanks[sid], new[] { fixture.SlotBotIds[sid] }));
                }
            }

            var slotResults = new SlotMatchResult[n];
            for (int i = 0; i < n; i++)
            {
                var c = state.Contenders[i];
                var tel = session.GetBotTelemetry(i);
                int place = fixture.SquadSize > 1
                    ? squadRanksDict[c.SquadId]
                    : slotRanks[c.Id];
                float surv = c.EliminatedAtTime ?? state.Time;
                float dmgTaken = telemetry is not null ? telemetry.DamageTaken[i] : 0f;
                int heatStalls = telemetry is not null ? telemetry.HeatStalls[i] : 0;
                int salvagePickups = telemetry is not null ? telemetry.SalvagePickups[i] : 0;
                int ringDeaths = telemetry is not null ? telemetry.RingDeaths[i] : 0;
                string elimCause = telemetry is not null ? telemetry.EliminationCause[i] : "none";
                if (!c.Alive && string.Equals(elimCause, "none", StringComparison.Ordinal))
                {
                    if (timedOut)
                    {
                        elimCause = "timeout";
                    }
                    else
                    {
                        elimCause = "ring_cutoff";
                        ringDeaths++;
                    }
                }
                int engHits = telemetry is not null ? telemetry.EngagementHitCount[i] : 0;
                double meanEngRange = telemetry is not null && engHits > 0
                    ? telemetry.EngagementDistSum[i] / engHits
                    : 0.0;

                slotResults[i] = new SlotMatchResult(
                    SlotId: c.Id,
                    SquadId: c.SquadId,
                    BotId: fixture.SlotBotIds[c.Id],
                    Place: place,
                    Survived: c.Alive,
                    ContenderKills: c.ContenderKills,
                    SpectatorKills: c.SpectatorKills,
                    DamageDealt: c.DamageDealt,
                    UpgradesCompleted: c.UpgradesCompleted,
                    SurvivalSec: surv,
                    DecisionStopwatchTicks: tel.TotalDecisionStopwatchTicks,
                    DecisionCalls: tel.DecisionCalls,
                    MaxDecisionMs: tel.MaxDecisionMs,
                    EliminationOrder: c.EliminationOrder,
                    DamageTaken: dmgTaken,
                    HeatStalls: heatStalls,
                    SalvagePickups: salvagePickups,
                    RingDeaths: ringDeaths,
                    EliminationCause: elimCause,
                    MeanEngagementRangeM: meanEngRange,
                    EngagementHitCount: engHits,
                    HealingDone: telemetry is not null ? MathF.Max(c.HealingDone, telemetry.HealingDone[i]) : c.HealingDone,
                    RepairPickups: telemetry is not null ? Math.Max(c.RepairPickups, telemetry.RepairPickups[i]) : c.RepairPickups,
                    ContestedPickups: telemetry is not null ? Math.Max(c.ContestedPickups, telemetry.ContestedPickups[i]) : c.ContestedPickups);
            }

            MatchBalanceRecord? balanceRecord = balanceAcc?.BuildMatchRecord(
                fixture,
                state.Time,
                endReason,
                slotResults,
                state.Contenders,
                runId: string.Empty,
                suite: string.Empty,
                mode: fixture.SquadSize > 1 ? "trios" : "ffa",
                timestampUtc: string.Empty);

            return new MatchFixtureResult(
                Fixture: fixture,
                DurationSec: state.Time,
                EndReason: endReason,
                SlotResults: slotResults,
                TeamPerformances: teamPerformances,
                SquadRanks: squadRanksDict,
                BalanceRecord: balanceRecord);
        }

        private static int CompareContenders(ContenderSortKey a, ContenderSortKey b)
        {
            int cmp = b.LifeTier.CompareTo(a.LifeTier);
            if (cmp != 0) return cmp;

            if (a.LifeTier > 0)
            {
                cmp = b.CoreRatio.CompareTo(a.CoreRatio);
                if (cmp != 0) return cmp;
                cmp = b.ArmorRatio.CompareTo(a.ArmorRatio);
                if (cmp != 0) return cmp;
                cmp = b.DamageDealt.CompareTo(a.DamageDealt);
                if (cmp != 0) return cmp;
                cmp = b.NegDistSq.CompareTo(a.NegDistSq);
                if (cmp != 0) return cmp;
                return a.SlotId.CompareTo(b.SlotId);
            }

            cmp = b.EliminatedAtTime.CompareTo(a.EliminatedAtTime);
            if (cmp != 0) return cmp;
            cmp = b.EliminationOrder.CompareTo(a.EliminationOrder);
            if (cmp != 0) return cmp;
            return a.SlotId.CompareTo(b.SlotId);
        }

        private static bool AreContenderKeysTied(ContenderSortKey a, ContenderSortKey b)
        {
            if (a.LifeTier != b.LifeTier) return false;
            if (a.LifeTier > 0)
            {
                return MathF.Abs(a.CoreRatio - b.CoreRatio) < 1e-5f &&
                       MathF.Abs(a.ArmorRatio - b.ArmorRatio) < 1e-5f &&
                       MathF.Abs(a.DamageDealt - b.DamageDealt) < 1e-3f &&
                       MathF.Abs(a.NegDistSq - b.NegDistSq) < 1e-2f;
            }
            return MathF.Abs(a.EliminatedAtTime - b.EliminatedAtTime) < 1e-5f &&
                   a.EliminationOrder == b.EliminationOrder;
        }

        private static int CompareSquads(SquadSortKey a, SquadSortKey b)
        {
            int cmp = b.IsAlive.CompareTo(a.IsAlive);
            if (cmp != 0) return cmp;

            if (a.IsAlive)
            {
                cmp = b.AliveMemberCount.CompareTo(a.AliveMemberCount);
                if (cmp != 0) return cmp;
                cmp = b.WaitingMemberCount.CompareTo(a.WaitingMemberCount);
                if (cmp != 0) return cmp;
                cmp = b.HealthSum.CompareTo(a.HealthSum);
                if (cmp != 0) return cmp;
                cmp = b.DamageSum.CompareTo(a.DamageSum);
                if (cmp != 0) return cmp;
                cmp = b.NegMinDistSq.CompareTo(a.NegMinDistSq);
                if (cmp != 0) return cmp;
                return a.SquadId.CompareTo(b.SquadId);
            }

            cmp = b.LastElimTime.CompareTo(a.LastElimTime);
            if (cmp != 0) return cmp;
            cmp = b.LastElimOrder.CompareTo(a.LastElimOrder);
            if (cmp != 0) return cmp;
            return a.SquadId.CompareTo(b.SquadId);
        }

        private static bool AreSquadKeysTied(SquadSortKey a, SquadSortKey b)
        {
            if (a.IsAlive != b.IsAlive) return false;
            if (a.IsAlive)
            {
                return a.AliveMemberCount == b.AliveMemberCount &&
                       a.WaitingMemberCount == b.WaitingMemberCount &&
                       MathF.Abs(a.HealthSum - b.HealthSum) < 1e-5f &&
                       MathF.Abs(a.DamageSum - b.DamageSum) < 1e-3f &&
                       MathF.Abs(a.NegMinDistSq - b.NegMinDistSq) < 1e-2f;
            }
            return MathF.Abs(a.LastElimTime - b.LastElimTime) < 1e-5f &&
                   a.LastElimOrder == b.LastElimOrder;
        }

        private readonly record struct ContenderSortKey(
            int SlotId,
            byte SquadId,
            int LifeTier,
            float CoreRatio,
            float ArmorRatio,
            float DamageDealt,
            float NegDistSq,
            float EliminatedAtTime,
            int EliminationOrder);

        private sealed class StepTelemetryAccumulator
        {
            private readonly int _count;
            public readonly float[] DamageTaken;
            public readonly int[] HeatStalls;
            public readonly int[] SalvagePickups;
            public readonly int[] RepairPickups;
            public readonly int[] ContestedPickups;
            public readonly float[] HealingDone;
            public readonly int[] RingDeaths;
            public readonly string[] EliminationCause;
            public readonly double[] EngagementDistSum;
            public readonly int[] EngagementHitCount;

            public StepTelemetryAccumulator(int contenderCount)
            {
                _count = contenderCount;
                DamageTaken = new float[contenderCount];
                HeatStalls = new int[contenderCount];
                SalvagePickups = new int[contenderCount];
                RepairPickups = new int[contenderCount];
                ContestedPickups = new int[contenderCount];
                HealingDone = new float[contenderCount];
                RingDeaths = new int[contenderCount];
                EliminationCause = new string[contenderCount];
                EngagementDistSum = new double[contenderCount];
                EngagementHitCount = new int[contenderCount];
                for (int i = 0; i < contenderCount; i++)
                {
                    EliminationCause[i] = "none";
                }
            }

            public void Consume(List<ISimEvent> events)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    switch (events[i])
                    {
                        case HitImpactEvent hit:
                        {
                            if (hit.TargetKind == (byte)HitTargetKind.Contender &&
                                hit.TargetId >= 0 && hit.TargetId < _count)
                            {
                                float dmg = MathF.Max(0f, hit.ArmorDamage) + MathF.Max(0f, hit.CoreDamage);
                                DamageTaken[hit.TargetId] += dmg;

                                if (hit.IsContenderShooter &&
                                    hit.ShooterId >= 0 && hit.ShooterId < _count &&
                                    hit.ShooterId != hit.TargetId)
                                {
                                    double dx = hit.HitX - hit.SourceX;
                                    double dy = hit.HitY - hit.SourceY;
                                    double dz = hit.HitZ - hit.SourceZ;
                                    double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                                    if (double.IsFinite(dist))
                                    {
                                        EngagementDistSum[hit.ShooterId] += dist;
                                        EngagementHitCount[hit.ShooterId]++;
                                    }
                                }
                            }
                            break;
                        }

                        case OverheatAlertEvent heat:
                            if (heat.IsOverheating && heat.ContenderId >= 0 && heat.ContenderId < _count)
                            {
                                HeatStalls[heat.ContenderId]++;
                            }
                            break;

                        case DropPickedUpEvent pickup:
                            if (pickup.ContenderId >= 0 && pickup.ContenderId < _count)
                            {
                                SalvagePickups[pickup.ContenderId]++;
                                if (pickup.RepairKind != (byte)FieldRepairKind.None)
                                {
                                    RepairPickups[pickup.ContenderId]++;
                                }
                                if (pickup.IsContested)
                                {
                                    ContestedPickups[pickup.ContenderId]++;
                                }
                            }
                            break;

                        case ContenderRepairEvent rep:
                            if (rep.ContenderId >= 0 && rep.ContenderId < _count)
                            {
                                HealingDone[rep.ContenderId] += MathF.Max(0f, rep.CoreDelta) + MathF.Max(0f, rep.ArmorDelta);
                            }
                            break;

                        case ContenderEliminatedEvent elim:
                        {
                            int vid = elim.VictimId;
                            if (vid >= 0 && vid < _count)
                            {
                                bool permanent = (ContenderLifecycle)elim.VictimLifecycleByte == ContenderLifecycle.Eliminated;
                                if (permanent)
                                {
                                    if (elim.IsSpectatorKiller)
                                    {
                                        EliminationCause[vid] = "spectator_ring";
                                        RingDeaths[vid]++;
                                    }
                                    else if (elim.KillerId >= 0 && elim.KillerId < _count)
                                    {
                                        EliminationCause[vid] = "contender";
                                    }
                                    else
                                    {
                                        EliminationCause[vid] = "environment";
                                        RingDeaths[vid]++;
                                    }
                                }
                            }
                            break;
                        }
                    }
                }
            }
        }

        private readonly record struct SquadSortKey(
            byte SquadId,
            bool IsAlive,
            int AliveMemberCount,
            int WaitingMemberCount,
            float HealthSum,
            float DamageSum,
            float NegMinDistSq,
            float LastElimTime,
            int LastElimOrder);
    }
}
