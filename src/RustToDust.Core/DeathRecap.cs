using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public enum DamageSourceKind : byte
    {
        Contender = 0,
        PatronSpectator = 1,
        SelfSplash = 2,
        RingEnforcement = 3,
        ThermalMeltdown = 4,
        TerrainImpact = 5,
        System = 6
    }

    public enum DeathCauseKind : byte
    {
        CoreBreach = 0,
        RingEnforcement = 1,
        PatronExecution = 2,
        SelfDestruct = 3,
        ThermalMeltdown = 4,
        TerrainImpact = 5,
        SystemElimination = 6
    }

    public struct IncomingDamageEntry
    {
        public float Timestamp;
        public DamageSourceKind SourceKind;
        public int SourceEntityId;
        public string SourceName;
        public string SourceChassisId;
        public string SourceChassisName;
        public string WeaponId;
        public string WeaponName;
        public float ArmorDamage;
        public float CoreDamage;
        public float DistanceMeters;
        public bool WasKillingBlow;
    }

    public sealed class DeathRecapRow
    {
        public DamageSourceKind SourceKind { get; init; }
        public int SourceEntityId { get; init; }
        public string SourceName { get; init; } = string.Empty;
        public string SourceChassisName { get; init; } = string.Empty;
        public string WeaponId { get; init; } = string.Empty;
        public string WeaponName { get; init; } = string.Empty;
        public int HitCount { get; set; }
        public float ArmorDamage { get; set; }
        public float CoreDamage { get; set; }
        public float DistanceMeters { get; set; }
        public bool IsKillingBlow { get; set; }
        public float LastTimestamp { get; set; }

        public float TotalDamage => ArmorDamage + CoreDamage;
    }

    public readonly record struct PlayerMatchStats(
        float DamageDealt,
        float ArmorDamageDealt,
        float CoreDamageDealt,
        int ComponentsDestroyed,
        int CoreHits,
        int CoreBreaches,
        int Kills,
        int ContenderKills,
        int SpectatorKills,
        int Placement,
        int TotalContenders,
        float SurvivalTimeSec);

    public sealed class DeathRecapReport
    {
        public float DeathTime { get; init; }
        public DeathCauseKind Cause { get; init; }
        public int KillerEntityId { get; init; } = -1;
        public bool IsSpectatorKiller { get; init; }
        public string KillerName { get; init; } = string.Empty;
        public string KillerChassisName { get; init; } = string.Empty;
        public string KillingWeaponName { get; init; } = string.Empty;
        public float KillingDistanceMeters { get; init; }
        public bool IsFinalElimination { get; set; }
        public IReadOnlyList<DeathRecapRow> Rows { get; init; } = Array.Empty<DeathRecapRow>();
        public int OverflowHitCount { get; init; }
        public PlayerMatchStats MatchStats { get; set; }
        public float LookbackWindowSec { get; init; } = IncomingDamageLedger.LookbackWindowSec;
    }

    public sealed class IncomingDamageLedger
    {
        public const int Capacity = 24;
        public const float LookbackWindowSec = 15.0f;
        public const int MaxReportRows = 6;

        private readonly IncomingDamageEntry[] _entries = new IncomingDamageEntry[Capacity];
        private int _head;
        private int _count;

        public int Count => _count;

        public void Clear()
        {
            _head = 0;
            _count = 0;
            Array.Clear(_entries);
        }

        public bool TryGetLatestTimestamp(out float timestamp)
        {
            if (_count <= 0)
            {
                timestamp = float.NegativeInfinity;
                return false;
            }
            int idx = (_head - 1 + Capacity) % Capacity;
            timestamp = _entries[idx].Timestamp;
            return true;
        }

        public void Record(
            float timestamp,
            DamageSourceKind sourceKind,
            int sourceEntityId,
            string sourceName,
            string sourceChassisId,
            string sourceChassisName,
            string weaponId,
            string weaponName,
            float armorDamage,
            float coreDamage,
            float distanceMeters,
            bool wasKillingBlow = false)
        {
            float safeArmor = MathF.Max(0f, armorDamage);
            float safeCore = MathF.Max(0f, coreDamage);
            if (safeArmor <= 0f && safeCore <= 0f && !wasKillingBlow)
            {
                return;
            }

            _entries[_head] = new IncomingDamageEntry
            {
                Timestamp = timestamp,
                SourceKind = sourceKind,
                SourceEntityId = sourceEntityId,
                SourceName = sourceName ?? string.Empty,
                SourceChassisId = sourceChassisId ?? string.Empty,
                SourceChassisName = sourceChassisName ?? string.Empty,
                WeaponId = weaponId ?? string.Empty,
                WeaponName = weaponName ?? string.Empty,
                ArmorDamage = safeArmor,
                CoreDamage = safeCore,
                DistanceMeters = float.IsFinite(distanceMeters) ? MathF.Max(0f, distanceMeters) : 0f,
                WasKillingBlow = wasKillingBlow
            };

            _head = (_head + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }
        }

        public bool TryGetLatestKillingBlow(out IncomingDamageEntry entry)
        {
            for (int offset = 0; offset < _count; offset++)
            {
                int idx = (_head - 1 - offset + Capacity) % Capacity;
                if (_entries[idx].WasKillingBlow)
                {
                    entry = _entries[idx];
                    return true;
                }
            }
            entry = default;
            return false;
        }

        public DeathRecapReport BuildReport(
            float currentTime,
            DeathCauseKind cause,
            string killerName,
            string killerChassisName,
            string killingWeaponName,
            float killingDistanceMeters,
            int killerEntityId,
            bool isSpectatorKiller,
            PlayerMatchStats matchStats,
            bool isFinalElimination)
        {
            var aggregated = new List<DeathRecapRow>(Capacity);
            float cutoff = currentTime - LookbackWindowSec;

            for (int offset = 0; offset < _count; offset++)
            {
                int idx = (_head - 1 - offset + Capacity) % Capacity;
                ref readonly var e = ref _entries[idx];
                if (!e.WasKillingBlow && e.Timestamp < cutoff - 1e-4f)
                {
                    continue;
                }

                DeathRecapRow? existing = null;
                for (int r = 0; r < aggregated.Count; r++)
                {
                    var cand = aggregated[r];
                    if (cand.SourceKind == e.SourceKind &&
                        cand.SourceEntityId == e.SourceEntityId &&
                        string.Equals(cand.WeaponId, e.WeaponId, StringComparison.Ordinal))
                    {
                        existing = cand;
                        break;
                    }
                }

                if (existing is not null)
                {
                    existing.HitCount++;
                    existing.ArmorDamage += e.ArmorDamage;
                    existing.CoreDamage += e.CoreDamage;
                    if (e.WasKillingBlow)
                    {
                        existing.IsKillingBlow = true;
                        existing.DistanceMeters = e.DistanceMeters;
                    }
                    if (e.Timestamp > existing.LastTimestamp)
                    {
                        existing.LastTimestamp = e.Timestamp;
                        if (!existing.IsKillingBlow)
                        {
                            existing.DistanceMeters = e.DistanceMeters;
                        }
                    }
                }
                else
                {
                    aggregated.Add(new DeathRecapRow
                    {
                        SourceKind = e.SourceKind,
                        SourceEntityId = e.SourceEntityId,
                        SourceName = e.SourceName,
                        SourceChassisName = e.SourceChassisName,
                        WeaponId = e.WeaponId,
                        WeaponName = e.WeaponName,
                        HitCount = 1,
                        ArmorDamage = e.ArmorDamage,
                        CoreDamage = e.CoreDamage,
                        DistanceMeters = e.DistanceMeters,
                        IsKillingBlow = e.WasKillingBlow,
                        LastTimestamp = e.Timestamp
                    });
                }
            }

            aggregated.Sort(static (a, b) =>
            {
                int kb = b.IsKillingBlow.CompareTo(a.IsKillingBlow);
                if (kb != 0) return kb;
                int dmg = b.TotalDamage.CompareTo(a.TotalDamage);
                if (dmg != 0) return dmg;
                return b.LastTimestamp.CompareTo(a.LastTimestamp);
            });

            int keep = Math.Min(MaxReportRows, aggregated.Count);
            var rows = new DeathRecapRow[keep];
            for (int i = 0; i < keep; i++)
            {
                rows[i] = aggregated[i];
            }

            int overflowHits = 0;
            for (int i = keep; i < aggregated.Count; i++)
            {
                overflowHits += aggregated[i].HitCount;
            }

            return new DeathRecapReport
            {
                DeathTime = currentTime,
                Cause = cause,
                KillerEntityId = killerEntityId,
                IsSpectatorKiller = isSpectatorKiller,
                KillerName = killerName ?? string.Empty,
                KillerChassisName = killerChassisName ?? string.Empty,
                KillingWeaponName = killingWeaponName ?? string.Empty,
                KillingDistanceMeters = float.IsFinite(killingDistanceMeters) ? MathF.Max(0f, killingDistanceMeters) : 0f,
                IsFinalElimination = isFinalElimination,
                Rows = rows,
                OverflowHitCount = overflowHits,
                MatchStats = matchStats,
                LookbackWindowSec = LookbackWindowSec
            };
        }
    }
}
