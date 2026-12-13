using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using RustToDust.Core;
using RustToDust.Ymir;

namespace RustToDust.ArenaBench
{
    public sealed record SlotWeaponTelemetry(
        string WeaponId,
        int Kills,
        float Damage,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Tier = null);

    public sealed record SlotBalanceTelemetry(
        int SlotId,
        string BotId,
        string StartingChassis,
        string FinalChassis,
        IReadOnlyDictionary<string, float> ChassisPilotedSec,
        IReadOnlyDictionary<string, int> ChassisSwapsTo,
        int Placement,
        bool Won,
        bool Top3,
        int Kills,
        float DamageDealt,
        float SurvivalSec,
        IReadOnlyList<string> FinalWeapons,
        IReadOnlyList<SlotWeaponTelemetry> WeaponCombat,
        float? TimeOutsideRingSec = null,
        float? StalledOutsideSec = null,
        float? RingEntrySec = null,
        float StalledUnderThrottleSec = 0f);

    public sealed record MatchBalanceRecord(
        int SchemaVersion,
        string TimestampUtc,
        string RunId,
        string Suite,
        string Mode,
        string MapKind,
        int Seed,
        byte SquadSize,
        bool WithDrop,
        float DurationSec,
        bool TimedOut,
        IReadOnlyList<SlotBalanceTelemetry> Contenders,
        string? EndReason = null,
        int? AliveAtEnd = null,
        int Reinforcements = 0,
        int SpectatorKillsOutsideRing = 0);

    public sealed record CompletionRow(
        string MapScope,
        int Matches,
        int Completed,
        double CompletionPct,
        double MedianAliveAtEnd,
        double MeanTimeOutsideRingSec,
        double P95StalledOutsideSec,
        double P95StalledUnderThrottleSec = 0.0)
    {
        public static CompletionRow Empty(string mapScope) =>
            new(mapScope, 0, 0, 0.0, 0.0, 0.0, 0.0, 0.0);
    }

    public sealed record ChassisBalanceRow(
        string Id,
        int FinalPicks,
        double PickPct,
        int SwapsTo,
        double WinPct,
        double Top3Pct,
        double AvgPlace,
        double KillsPerMatch,
        double AvgDamageDealt,
        double AvgSurvivalSec,
        double PilotedSec);

    public sealed record WeaponBalanceRow(
        string Id,
        int Kills,
        double KillSharePct,
        double Damage,
        double DamageSharePct,
        int FinalMounts);

    public sealed record MapBalanceReport(
        string MapScope,
        int Matches,
        int SlotSamples,
        CompletionRow Completion,
        IReadOnlyList<ChassisBalanceRow> Chassis,
        IReadOnlyList<WeaponBalanceRow> Weapons);

    public sealed record BalanceSummary(
        MapBalanceReport All,
        MapBalanceReport? Desert,
        MapBalanceReport? Sion);

    public static class BalanceTelemetryNormalizer
    {
        private static readonly string[] ProceduralArchetypeCanonicalIds = BuildArchetypeLookup();

        private static string[] BuildArchetypeLookup()
        {
            var names = Enum.GetNames<WeaponArchetypeKind>();
            var values = Enum.GetValues<WeaponArchetypeKind>();
            int max = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if ((int)values[i] > max) max = (int)values[i];
            }

            var table = new string[max + 1];
            for (int i = 0; i < values.Length; i++)
            {
                table[(int)values[i]] = "proc:" + ToSnakeCase(names[i]);
            }
            return table;
        }

        private static string ToSnakeCase(string pascalName)
        {
            if (string.IsNullOrEmpty(pascalName)) return "unknown";
            var sb = new StringBuilder(pascalName.Length + 6);
            for (int i = 0; i < pascalName.Length; i++)
            {
                char ch = pascalName[i];
                if (char.IsUpper(ch))
                {
                    if (i > 0) sb.Append('_');
                    sb.Append(char.ToLowerInvariant(ch));
                }
                else
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        public static string CanonicalizeWeaponId(string? weaponId) =>
            CanonicalizeWeaponId(weaponId, out _);

        public static string CanonicalizeWeaponId(string? weaponId, out int? tier)
        {
            if (string.IsNullOrWhiteSpace(weaponId))
            {
                tier = null;
                return "unknown";
            }

            if (ProceduralWeaponGenerator.TryParseId(weaponId, out ProceduralWeaponKey key))
            {
                tier = key.Tier;
                int arch = key.Archetype;
                if ((uint)arch < (uint)ProceduralArchetypeCanonicalIds.Length &&
                    ProceduralArchetypeCanonicalIds[arch] is { } canonical)
                {
                    return canonical;
                }
                return $"proc:arch_{arch}";
            }

            string trimmed = weaponId.Trim().ToLowerInvariant();
            if (trimmed.StartsWith("proc:", StringComparison.Ordinal))
            {
                int atIdx = trimmed.LastIndexOf("@t", StringComparison.Ordinal);
                if (atIdx > 5 && int.TryParse(trimmed.AsSpan(atIdx + 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTier))
                {
                    tier = parsedTier;
                    return trimmed.Substring(0, atIdx);
                }
            }

            tier = null;
            return trimmed;
        }
    }

    internal sealed class BalanceTelemetryAccumulator
    {
        private static readonly string[] ChassisIds;
        private static readonly Dictionary<string, int> ChassisIndexById;

        static BalanceTelemetryAccumulator()
        {
            var all = Catalog.AllChassis;
            ChassisIds = new string[all.Count];
            ChassisIndexById = new Dictionary<string, int>(all.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < all.Count; i++)
            {
                ChassisIds[i] = all[i].Id;
                ChassisIndexById[all[i].Id] = i;
            }
        }

        private readonly int _count;
        private readonly byte _squadSize;
        private readonly byte[] _squadIds;
        private readonly string[] _startingChassis;
        private readonly int[] _curChassisIdx;
        private readonly double[,] _chassisSec;
        private readonly int[,] _swapsTo;
        private readonly double[] _timeOutsideRingSec;
        private readonly double[] _stalledOutsideSec;
        private readonly double[] _stalledUnderThrottleSec;
        private readonly float?[] _ringEntrySec;
        private readonly Dictionary<(int Slot, string WeaponId, int Tier), (int Kills, double Damage)> _weaponStats = new(24);
        private int _reinforcements;
        private int _spectatorKillsOutsideRing;

        public BalanceTelemetryAccumulator(IReadOnlyList<ContenderState> contenders, byte squadSize)
        {
            _count = contenders.Count;
            _squadSize = squadSize;
            _squadIds = new byte[_count];
            _startingChassis = new string[_count];
            _curChassisIdx = new int[_count];
            _chassisSec = new double[_count, ChassisIds.Length];
            _swapsTo = new int[_count, ChassisIds.Length];
            _timeOutsideRingSec = new double[_count];
            _stalledOutsideSec = new double[_count];
            _stalledUnderThrottleSec = new double[_count];
            _ringEntrySec = new float?[_count];

            for (int i = 0; i < _count; i++)
            {
                var c = contenders[i];
                _squadIds[i] = c.SquadId;
                _startingChassis[i] = c.Grid.Spec.Id;
                _curChassisIdx[i] = ChassisIndexById.TryGetValue(c.Grid.Spec.Id, out int idx) ? idx : 0;
            }
        }

        public void RecordTickAndEvents(MatchState state, List<ISimEvent> events)
        {
            var contenders = state.Contenders;
            float time = state.Time;
            const float stalledSpeedSq = 1.35f * 1.35f;

            for (int i = 0; i < _count; i++)
            {
                var c = contenders[i];
                if (c.IsGroundedActive)
                {
                    _chassisSec[i, _curChassisIdx[i]] += ArenaSession.FixedDt;
                    float planarSpeedSq = c.VelX * c.VelX + c.VelZ * c.VelZ;
                    if (c.ThrottleCmd >= 0.5f && planarSpeedSq < 1.0f)
                    {
                        _stalledUnderThrottleSec[i] += ArenaSession.FixedDt;
                    }
                    if (state.Spectators.OutsideDistance(c.X, c.Z) > 0f)
                    {
                        _timeOutsideRingSec[i] += ArenaSession.FixedDt;
                        if (planarSpeedSq < stalledSpeedSq)
                        {
                            _stalledOutsideSec[i] += ArenaSession.FixedDt;
                        }
                    }
                    else if (!_ringEntrySec[i].HasValue && time > SpectatorRing.GraceDuration)
                    {
                        _ringEntrySec[i] = time;
                    }
                }
            }

            for (int i = 0; i < events.Count; i++)
            {
                switch (events[i])
                {
                    case ContenderLoadoutEvent ev:
                    {
                        int cid = ev.ContenderId;
                        if (cid >= 0 && cid < _count &&
                            ChassisIndexById.TryGetValue(ev.ChassisId, out int nextIdx) &&
                            nextIdx != _curChassisIdx[cid])
                        {
                            if (contenders[cid].Lifecycle == ContenderLifecycle.Active)
                            {
                                _swapsTo[cid, nextIdx]++;
                            }
                            _curChassisIdx[cid] = nextIdx;
                        }
                        break;
                    }

                    case HitImpactEvent hit:
                    {
                        if (hit.TargetKind == (byte)HitTargetKind.Contender &&
                            hit.IsContenderShooter &&
                            hit.ShooterId >= 0 && hit.ShooterId < _count &&
                            hit.TargetId >= 0 && hit.TargetId < _count &&
                            hit.ShooterId != hit.TargetId &&
                            (_squadSize <= 1 || _squadIds[hit.ShooterId] != _squadIds[hit.TargetId]))
                        {
                            string canon = BalanceTelemetryNormalizer.CanonicalizeWeaponId(hit.WeaponId, out int? tier);
                            var key = (hit.ShooterId, canon, tier ?? -1);
                            float dmg = MathF.Max(0f, hit.ArmorDamage) + MathF.Max(0f, hit.CoreDamage);
                            _weaponStats.TryGetValue(key, out var prev);
                            _weaponStats[key] = (prev.Kills + (hit.Killed ? 1 : 0), prev.Damage + dmg);
                        }
                        break;
                    }

                    case SpectatorReinforcedEvent:
                        _reinforcements++;
                        break;

                    case ContenderEliminatedEvent elim:
                    {
                        if (elim.IsSpectatorKiller &&
                            (uint)elim.VictimId < (uint)contenders.Count &&
                            state.Spectators.OutsideDistance(contenders[elim.VictimId].X, contenders[elim.VictimId].Z) > 0f)
                        {
                            _spectatorKillsOutsideRing++;
                        }
                        break;
                    }
                }
            }
        }

        public MatchBalanceRecord BuildMatchRecord(
            MatchFixture fixture,
            float durationSec,
            MatchEndReason endReason,
            SlotMatchResult[] slotResults,
            IReadOnlyList<ContenderState> contenders,
            string runId,
            string suite,
            string mode,
            string timestampUtc)
        {
            bool timedOut = endReason == MatchEndReason.Timeout;
            var weaponBucketsBySlot = new List<SlotWeaponTelemetry>[_count];
            for (int i = 0; i < _count; i++)
            {
                weaponBucketsBySlot[i] = new List<SlotWeaponTelemetry>(4);
            }

            foreach (var kv in _weaponStats)
            {
                if (kv.Value.Kills == 0 && kv.Value.Damage <= 0.0) continue;
                int? tier = kv.Key.Tier >= 0 ? kv.Key.Tier : null;
                weaponBucketsBySlot[kv.Key.Slot].Add(new SlotWeaponTelemetry(
                    WeaponId: kv.Key.WeaponId,
                    Kills: kv.Value.Kills,
                    Damage: (float)kv.Value.Damage,
                    Tier: tier));
            }

            var slotRows = new SlotBalanceTelemetry[_count];
            for (int i = 0; i < _count; i++)
            {
                var c = contenders[i];
                var sr = slotResults[i];

                var pilotedSec = new SortedDictionary<string, float>(StringComparer.Ordinal);
                var swaps = new SortedDictionary<string, int>(StringComparer.Ordinal);
                for (int ch = 0; ch < ChassisIds.Length; ch++)
                {
                    double sec = _chassisSec[i, ch];
                    if (sec > 0.0)
                    {
                        pilotedSec[ChassisIds[ch]] = (float)Math.Round(sec, 3);
                    }
                    int sw = _swapsTo[i, ch];
                    if (sw > 0)
                    {
                        swaps[ChassisIds[ch]] = sw;
                    }
                }

                var finalWeapons = new List<string>(c.Grid.Mounted.Count);
                for (int m = 0; m < c.Grid.Mounted.Count; m++)
                {
                    var spec = c.Grid.Mounted[m].Spec;
                    if (spec.Kind == HardpointKind.Weapon)
                    {
                        string canon = BalanceTelemetryNormalizer.CanonicalizeWeaponId(spec.Id, out int? tier);
                        finalWeapons.Add(tier.HasValue ? $"{canon}@t{tier.Value}" : canon);
                    }
                }
                finalWeapons.Sort(StringComparer.Ordinal);

                var weapons = weaponBucketsBySlot[i];
                weapons.Sort(static (a, b) =>
                {
                    int cmp = string.CompareOrdinal(a.WeaponId, b.WeaponId);
                    if (cmp != 0) return cmp;
                    return (a.Tier ?? -1).CompareTo(b.Tier ?? -1);
                });

                slotRows[i] = new SlotBalanceTelemetry(
                    SlotId: sr.SlotId,
                    BotId: sr.BotId,
                    StartingChassis: _startingChassis[i],
                    FinalChassis: c.Grid.Spec.Id,
                    ChassisPilotedSec: pilotedSec,
                    ChassisSwapsTo: swaps,
                    Placement: sr.Place,
                    Won: sr.Place == 1,
                    Top3: sr.Place <= 3,
                    Kills: sr.ContenderKills,
                    DamageDealt: sr.DamageDealt,
                    SurvivalSec: sr.SurvivalSec,
                    FinalWeapons: finalWeapons,
                    WeaponCombat: weapons,
                    TimeOutsideRingSec: (float)Math.Round(_timeOutsideRingSec[i], 3),
                    StalledOutsideSec: (float)Math.Round(_stalledOutsideSec[i], 3),
                    RingEntrySec: _ringEntrySec[i].HasValue ? (float)Math.Round(_ringEntrySec[i]!.Value, 3) : null,
                    StalledUnderThrottleSec: (float)Math.Round(_stalledUnderThrottleSec[i], 3));
            }

            int aliveAtEnd = 0;
            for (int i = 0; i < contenders.Count; i++)
            {
                if (contenders[i].Alive)
                {
                    aliveAtEnd++;
                }
            }

            return new MatchBalanceRecord(
                SchemaVersion: 2,
                TimestampUtc: timestampUtc,
                RunId: runId,
                Suite: suite,
                Mode: mode,
                MapKind: fixture.MapKind.ToString(),
                Seed: fixture.Seed,
                SquadSize: fixture.SquadSize,
                WithDrop: fixture.WithDrop,
                DurationSec: durationSec,
                TimedOut: timedOut,
                Contenders: slotRows,
                EndReason: endReason.ToString(),
                AliveAtEnd: aliveAtEnd,
                Reinforcements: _reinforcements,
                SpectatorKillsOutsideRing: _spectatorKillsOutsideRing);
        }
    }

    public static class BalanceTelemetryAggregator
    {
        private sealed class ChassisAcc
        {
            public int FinalPicks;
            public int SwapsTo;
            public int Wins;
            public int Top3s;
            public long PlaceSum;
            public int Kills;
            public double DamageSum;
            public double SurvivalSecSum;
            public double PilotedSec;
        }

        private sealed class WeaponAcc
        {
            public int Kills;
            public double Damage;
            public int FinalMounts;
        }

        public static BalanceSummary Summarize(IEnumerable<MatchBalanceRecord> records, bool byTier = false)
        {
            ArgumentNullException.ThrowIfNull(records);

            var all = new List<MatchBalanceRecord>();
            var desert = new List<MatchBalanceRecord>();
            var sion = new List<MatchBalanceRecord>();

            foreach (var r in records)
            {
                all.Add(r);
                if (string.Equals(r.MapKind, "Desert", StringComparison.OrdinalIgnoreCase))
                {
                    desert.Add(r);
                }
                else if (string.Equals(r.MapKind, "Sion", StringComparison.OrdinalIgnoreCase))
                {
                    sion.Add(r);
                }
            }

            return new BalanceSummary(
                All: AggregateScope("All", all, byTier),
                Desert: desert.Count > 0 ? AggregateScope("Desert", desert, byTier) : null,
                Sion: sion.Count > 0 ? AggregateScope("Sion", sion, byTier) : null);
        }

        public static MapBalanceReport AggregateScope(string mapScope, IReadOnlyList<MatchBalanceRecord> records, bool byTier = false)
        {
            ArgumentNullException.ThrowIfNull(records);

            var chassisMap = new Dictionary<string, ChassisAcc>(StringComparer.Ordinal);
            var weaponMap = new Dictionary<string, WeaponAcc>(StringComparer.Ordinal);
            int totalSlots = 0;
            int totalWeaponKills = 0;
            double totalWeaponDamage = 0.0;
            int completedCount = 0;
            var aliveAtEndList = new List<int>(records.Count);
            double outsideRingSum = 0.0;
            int outsideRingCount = 0;
            var stalledList = new List<double>(records.Count * 12);
            var stalledUnderThrottleList = new List<double>(records.Count * 12);

            static ChassisAcc GetChassis(Dictionary<string, ChassisAcc> map, string id)
            {
                if (!map.TryGetValue(id, out var acc))
                {
                    acc = new ChassisAcc();
                    map[id] = acc;
                }
                return acc;
            }

            static WeaponAcc GetWeapon(Dictionary<string, WeaponAcc> map, string id)
            {
                if (!map.TryGetValue(id, out var acc))
                {
                    acc = new WeaponAcc();
                    map[id] = acc;
                }
                return acc;
            }

            for (int r = 0; r < records.Count; r++)
            {
                var match = records[r];
                bool isCompleted = !string.IsNullOrWhiteSpace(match.EndReason)
                    ? string.Equals(match.EndReason, nameof(MatchEndReason.LastStanding), StringComparison.OrdinalIgnoreCase)
                    : !match.TimedOut;
                if (isCompleted)
                {
                    completedCount++;
                }
                if (match.AliveAtEnd.HasValue)
                {
                    aliveAtEndList.Add(match.AliveAtEnd.Value);
                }

                for (int c = 0; c < match.Contenders.Count; c++)
                {
                    var slot = match.Contenders[c];
                    totalSlots++;
                    if (slot.TimeOutsideRingSec.HasValue)
                    {
                        outsideRingSum += slot.TimeOutsideRingSec.Value;
                        outsideRingCount++;
                    }
                    if (slot.StalledOutsideSec.HasValue)
                    {
                        stalledList.Add(slot.StalledOutsideSec.Value);
                    }
                    stalledUnderThrottleList.Add(slot.StalledUnderThrottleSec);

                    var finalCh = GetChassis(chassisMap, slot.FinalChassis);
                    finalCh.FinalPicks++;
                    if (slot.Won) finalCh.Wins++;
                    if (slot.Top3) finalCh.Top3s++;
                    finalCh.PlaceSum += slot.Placement;
                    finalCh.Kills += slot.Kills;
                    finalCh.DamageSum += slot.DamageDealt;
                    finalCh.SurvivalSecSum += slot.SurvivalSec;

                    foreach (var kv in slot.ChassisPilotedSec)
                    {
                        GetChassis(chassisMap, kv.Key).PilotedSec += kv.Value;
                    }
                    foreach (var kv in slot.ChassisSwapsTo)
                    {
                        GetChassis(chassisMap, kv.Key).SwapsTo += kv.Value;
                    }

                    for (int w = 0; w < slot.FinalWeapons.Count; w++)
                    {
                        string baseId = BalanceTelemetryNormalizer.CanonicalizeWeaponId(slot.FinalWeapons[w], out int? wTier);
                        string wKey = byTier && wTier.HasValue && baseId.StartsWith("proc:", StringComparison.Ordinal)
                            ? $"{baseId}@t{wTier.Value}"
                            : baseId;
                        GetWeapon(weaponMap, wKey).FinalMounts++;
                    }

                    for (int w = 0; w < slot.WeaponCombat.Count; w++)
                    {
                        var wc = slot.WeaponCombat[w];
                        string baseId = BalanceTelemetryNormalizer.CanonicalizeWeaponId(wc.WeaponId, out int? parsedTier);
                        int? effectiveTier = wc.Tier ?? parsedTier;
                        string wKey = byTier && effectiveTier.HasValue && baseId.StartsWith("proc:", StringComparison.Ordinal)
                            ? $"{baseId}@t{effectiveTier.Value}"
                            : baseId;

                        var wa = GetWeapon(weaponMap, wKey);
                        wa.Kills += wc.Kills;
                        wa.Damage += wc.Damage;
                        totalWeaponKills += wc.Kills;
                        totalWeaponDamage += wc.Damage;
                    }
                }
            }

            var chassisRows = new List<ChassisBalanceRow>(chassisMap.Count);
            foreach (var kv in chassisMap)
            {
                var acc = kv.Value;
                int denom = Math.Max(1, acc.FinalPicks);
                chassisRows.Add(new ChassisBalanceRow(
                    Id: kv.Key,
                    FinalPicks: acc.FinalPicks,
                    PickPct: totalSlots > 0 ? 100.0 * acc.FinalPicks / totalSlots : 0.0,
                    SwapsTo: acc.SwapsTo,
                    WinPct: acc.FinalPicks > 0 ? 100.0 * acc.Wins / denom : 0.0,
                    Top3Pct: acc.FinalPicks > 0 ? 100.0 * acc.Top3s / denom : 0.0,
                    AvgPlace: acc.FinalPicks > 0 ? (double)acc.PlaceSum / denom : 0.0,
                    KillsPerMatch: acc.FinalPicks > 0 ? (double)acc.Kills / denom : 0.0,
                    AvgDamageDealt: acc.FinalPicks > 0 ? acc.DamageSum / denom : 0.0,
                    AvgSurvivalSec: acc.FinalPicks > 0 ? acc.SurvivalSecSum / denom : 0.0,
                    PilotedSec: acc.PilotedSec));
            }
            chassisRows.Sort(static (a, b) =>
            {
                int winCmp = b.WinPct.CompareTo(a.WinPct);
                if (winCmp != 0) return winCmp;
                int pickCmp = b.FinalPicks.CompareTo(a.FinalPicks);
                if (pickCmp != 0) return pickCmp;
                return string.CompareOrdinal(a.Id, b.Id);
            });

            var weaponRows = new List<WeaponBalanceRow>(weaponMap.Count);
            foreach (var kv in weaponMap)
            {
                var acc = kv.Value;
                weaponRows.Add(new WeaponBalanceRow(
                    Id: kv.Key,
                    Kills: acc.Kills,
                    KillSharePct: totalWeaponKills > 0 ? 100.0 * acc.Kills / totalWeaponKills : 0.0,
                    Damage: acc.Damage,
                    DamageSharePct: totalWeaponDamage > 0.0 ? 100.0 * acc.Damage / totalWeaponDamage : 0.0,
                    FinalMounts: acc.FinalMounts));
            }
            weaponRows.Sort(static (a, b) =>
            {
                int killCmp = b.Kills.CompareTo(a.Kills);
                if (killCmp != 0) return killCmp;
                int dmgCmp = b.Damage.CompareTo(a.Damage);
                if (dmgCmp != 0) return dmgCmp;
                return string.CompareOrdinal(a.Id, b.Id);
            });

            double completionPct = records.Count > 0 ? 100.0 * completedCount / records.Count : 0.0;
            double medianAliveAtEnd = ComputeMedian(aliveAtEndList);
            double meanTimeOutsideRing = outsideRingCount > 0 ? outsideRingSum / outsideRingCount : 0.0;
            double p95StalledOutside = ComputePercentile(stalledList, 0.95);
            double p95StalledUnderThrottle = ComputePercentile(stalledUnderThrottleList, 0.95);
            var completion = new CompletionRow(
                MapScope: mapScope,
                Matches: records.Count,
                Completed: completedCount,
                CompletionPct: completionPct,
                MedianAliveAtEnd: medianAliveAtEnd,
                MeanTimeOutsideRingSec: meanTimeOutsideRing,
                P95StalledOutsideSec: p95StalledOutside,
                P95StalledUnderThrottleSec: p95StalledUnderThrottle);

            return new MapBalanceReport(mapScope, records.Count, totalSlots, completion, chassisRows, weaponRows);
        }

        private static double ComputeMedian(List<int> values)
        {
            if (values.Count == 0) return 0.0;
            values.Sort();
            int mid = values.Count / 2;
            return (values.Count & 1) == 1
                ? values[mid]
                : (values[mid - 1] + values[mid]) / 2.0;
        }

        private static double ComputePercentile(List<double> values, double percentile)
        {
            if (values.Count == 0) return 0.0;
            values.Sort();
            double pos = percentile * (values.Count - 1);
            int lo = (int)Math.Floor(pos);
            int hi = (int)Math.Ceiling(pos);
            double frac = pos - lo;
            return values[lo] + (values[hi] - values[lo]) * frac;
        }
    }

    public static class BalanceTelemetryStore
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerOptions CompactJson = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static string AppendRecords(
            string ndjsonPath,
            IReadOnlyList<MatchBalanceRecord> records,
            string? lockPath = null)
        {
            ArgumentNullException.ThrowIfNull(records);
            string fullPath = Path.GetFullPath(ndjsonPath);
            string dir = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory;
            Directory.CreateDirectory(dir);
            if (records.Count == 0)
            {
                return fullPath;
            }

            string resolvedLock = string.IsNullOrWhiteSpace(lockPath)
                ? Path.Combine(dir, ".balance.lock")
                : Path.GetFullPath(lockPath);

            const int maxAttempts = 200;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    using var lockStream = new FileStream(resolvedLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    using var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read);
                    using var writer = new StreamWriter(stream, Utf8NoBom);
                    for (int i = 0; i < records.Count; i++)
                    {
                        writer.WriteLine(JsonSerializer.Serialize(records[i], CompactJson));
                    }
                    writer.Flush();
                    return fullPath;
                }
                catch (IOException) when (attempt + 1 < maxAttempts)
                {
                    Thread.Sleep(25);
                }
            }

            throw new TimeoutException($"Timed out acquiring balance telemetry lock '{resolvedLock}'.");
        }

        public static List<MatchBalanceRecord> ReadRecords(string ndjsonPath, string? mapFilter = null)
        {
            string fullPath = Path.GetFullPath(ndjsonPath);
            if (!File.Exists(fullPath))
            {
                return new List<MatchBalanceRecord>();
            }

            bool filterMap = !string.IsNullOrWhiteSpace(mapFilter) &&
                             !string.Equals(mapFilter, "all", StringComparison.OrdinalIgnoreCase);

            var list = new List<MatchBalanceRecord>();
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Utf8NoBom);

            int lineNo = 0;
            while (reader.ReadLine() is { } line)
            {
                lineNo++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                MatchBalanceRecord? rec;
                try
                {
                    rec = JsonSerializer.Deserialize<MatchBalanceRecord>(line, CompactJson);
                }
                catch (JsonException ex)
                {
                    // Tolerate a crash-truncated final line; fail loudly on mid-file corruption.
                    if (reader.Peek() == -1)
                    {
                        break;
                    }
                    throw new InvalidDataException(
                        $"Malformed balance telemetry JSON at '{fullPath}:{lineNo}': {ex.Message}",
                        ex);
                }

                if (rec is null) continue;
                if (rec.SchemaVersion is not (1 or 2))
                {
                    throw new InvalidDataException(
                        $"Unsupported balance telemetry schemaVersion {rec.SchemaVersion} at '{fullPath}:{lineNo}'.");
                }
                if (filterMap && !string.Equals(rec.MapKind, mapFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                list.Add(rec);
            }

            return list;
        }
    }

    public static class BalanceReportFormatter
    {
        public static string FormatMarkdown(BalanceSummary summary, bool includePilotedSec = false)
        {
            var sb = new StringBuilder(2048);
            bool hasBothMaps = summary.Desert is not null && summary.Sion is not null;

            sb.AppendLine("## Completion");
            sb.AppendLine();
            sb.AppendLine("| Scope | Matches | Completed | Completion% | MedianAliveAtEnd | MeanTimeOutsideRingSec | P95StalledOutsideSec | P95StalledUnderThrottleSec |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
            if (hasBothMaps)
            {
                AppendCompletionRow(sb, summary.All.Completion);
                AppendCompletionRow(sb, summary.Desert!.Completion);
                AppendCompletionRow(sb, summary.Sion!.Completion);
            }
            else if (summary.Desert is not null)
            {
                AppendCompletionRow(sb, summary.Desert.Completion);
            }
            else if (summary.Sion is not null)
            {
                AppendCompletionRow(sb, summary.Sion.Completion);
            }
            else
            {
                AppendCompletionRow(sb, summary.All.Completion);
            }

            sb.AppendLine();
            sb.AppendLine("## Chassis & Weapon Balance");

            if (hasBothMaps)
            {
                AppendMapSection(sb, summary.All, includePilotedSec);
                AppendMapSection(sb, summary.Desert!, includePilotedSec);
                AppendMapSection(sb, summary.Sion!, includePilotedSec);
            }
            else if (summary.Desert is not null)
            {
                AppendMapSection(sb, summary.Desert, includePilotedSec);
            }
            else if (summary.Sion is not null)
            {
                AppendMapSection(sb, summary.Sion, includePilotedSec);
            }
            else
            {
                AppendMapSection(sb, summary.All, includePilotedSec);
            }

            return sb.ToString().TrimEnd();
        }

        private static void AppendCompletionRow(StringBuilder sb, CompletionRow row)
        {
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3:F1}% | {4:F1} | {5:F2} | {6:F2} | {7:F2} |",
                row.MapScope,
                row.Matches,
                row.Completed,
                row.CompletionPct,
                row.MedianAliveAtEnd,
                row.MeanTimeOutsideRingSec,
                row.P95StalledOutsideSec,
                row.P95StalledUnderThrottleSec));
        }

        public static void AppendMapSection(StringBuilder sb, MapBalanceReport report, bool includePilotedSec = false)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"### {report.MapScope} ({report.Matches} matches, {report.SlotSamples} contender slots)");
            if (report.Matches == 0)
            {
                sb.AppendLine("(no telemetry records)");
                return;
            }

            sb.AppendLine();
            if (includePilotedSec)
            {
                sb.AppendLine("| Id | FinalPicks | Pick% | SwapsTo | Win% | Top3% | AvgPlace | Kills/M | Dmg/M | AvgSurvSec | PilotedSec |");
                sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            }
            else
            {
                sb.AppendLine("| Id | FinalPicks | Pick% | SwapsTo | Win% | Top3% | AvgPlace | Kills/M | Dmg/M | AvgSurvSec |");
                sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            }

            foreach (var c in report.Chassis)
            {
                if (includePilotedSec)
                {
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "| {0} | {1} | {2:F1}% | {3} | {4:F1}% | {5:F1}% | {6:F2} | {7:F2} | {8:F1} | {9:F1} | {10:F1} |",
                        c.Id, c.FinalPicks, c.PickPct, c.SwapsTo, c.WinPct, c.Top3Pct, c.AvgPlace, c.KillsPerMatch, c.AvgDamageDealt, c.AvgSurvivalSec, c.PilotedSec));
                }
                else
                {
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "| {0} | {1} | {2:F1}% | {3} | {4:F1}% | {5:F1}% | {6:F2} | {7:F2} | {8:F1} | {9:F1} |",
                        c.Id, c.FinalPicks, c.PickPct, c.SwapsTo, c.WinPct, c.Top3Pct, c.AvgPlace, c.KillsPerMatch, c.AvgDamageDealt, c.AvgSurvivalSec));
                }
            }

            sb.AppendLine();
            sb.AppendLine("| Id | Kills | KillShare% | Dmg | DmgShare% | FinalMounts |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            foreach (var w in report.Weapons)
            {
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2:F1}% | {3:F1} | {4:F1}% | {5} |",
                    w.Id, w.Kills, w.KillSharePct, w.Damage, w.DamageSharePct, w.FinalMounts));
            }
        }
    }
}
