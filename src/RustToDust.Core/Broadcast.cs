using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public enum BroadcastKind
    {
        MatchStart,
        TouristPull,
        ExemplarWakeup,
        PatronClearance,
        ChassisSwap,
        QuickBolt,
        Overheat,
        Elimination,
        Victory,
        DropWave,
        FieldRepair,
        CameraDroneSwat,
        StadiumGoal
    }

    public readonly record struct BroadcastLine(float Timestamp, BroadcastKind Kind, string Text);

    public sealed class BroadcastFeed
    {
        private const int MaxLines = 32;
        public const float OverheatCooldownSec = 15.0f;
        private readonly List<BroadcastLine> _lines = new();
        private readonly Dictionary<int, float> _lastOverheatByContender = new();
        private Func<int, string>? _nameLookup;

        public IReadOnlyList<BroadcastLine> Lines => _lines;
        public BroadcastLine? Latest => _lines.Count > 0 ? _lines[_lines.Count - 1] : null;
        public long Version { get; private set; }
        public event Action<BroadcastLine>? LineEmitted;

        public void BindContenderNameLookup(Func<int, string>? lookup) => _nameLookup = lookup;

        private string FormatContender(int id)
        {
            string? resolved = _nameLookup?.Invoke(id);
            return string.IsNullOrWhiteSpace(resolved) ? $"Contender {id + 1:00}" : resolved;
        }

        public static string HumanizeHardpointId(string? hardpointId)
        {
            if (string.IsNullOrWhiteSpace(hardpointId))
            {
                return "hardpoint";
            }

            return hardpointId switch
            {
                "hp.weapon.turret" => "turret",
                "hp.weapon.turret_l" => "left turret",
                "hp.weapon.turret_r" => "right turret",
                "hp.weapon.turret_main" => "main turret",
                "hp.weapon.turret_pd" => "point-defense turret",
                "hp.weapon.main" => "main mount",
                "hp.weapon.coax" => "coaxial mount",
                "hp.weapon.roof" => "roof mount",
                "hp.weapon.cab" => "cab mount",
                "hp.weapon.bed_main" => "bed mount",
                "hp.weapon.pod" => "pod mount",
                "hp.weapon.bow" => "bow mount",
                "hp.weapon.chin" => "chin mount",
                "hp.weapon.nose" => "nose mount",
                "hp.weapon.dorsal" => "dorsal mount",
                "hp.weapon.tail" => "tail mount",
                "hp.weapon.l" => "left mount",
                "hp.weapon.r" => "right mount",
                "hp.weapon.wing_l" => "left wing",
                "hp.weapon.wing_r" => "right wing",
                "hp.weapon.arm_l" => "left arm",
                "hp.weapon.arm_r" => "right arm",
                "hp.weapon.sh_l" or "hp.weapon.shoulder_l" => "left shoulder",
                "hp.weapon.sh_r" or "hp.weapon.shoulder_r" => "right shoulder",
                "hp.weapon.sponson_l" => "left sponson",
                "hp.weapon.sponson_r" => "right sponson",
                "hp.weapon.siege_l" => "left siege mount",
                "hp.weapon.siege_r" => "right siege mount",
                "hp.weapon.flank_l" => "left flank",
                "hp.weapon.flank_r" => "right flank",
                "hp.engine.rear" => "rear engine bay",
                "hp.engine.front" => "front engine bay",
                "hp.engine.core" => "core engine bay",
                "hp.engine.chest" => "chest engine bay",
                "hp.radiator.rear" => "rear radiator bay",
                "hp.radiator.left" or "hp.radiator.l" => "left radiator bay",
                "hp.radiator.right" or "hp.radiator.r" => "right radiator bay",
                "hp.radiator.deck" => "deck radiator bay",
                "hp.radiator.back" => "rear radiator bay",
                "hp.radiator.back_l" => "left rear radiator",
                "hp.radiator.back_r" => "right rear radiator",
                "hp.radiator.sh_l" => "left shoulder radiator",
                "hp.radiator.sh_r" => "right shoulder radiator",
                "hp.radiator.nacelle_l" => "left nacelle radiator",
                "hp.radiator.nacelle_r" => "right nacelle radiator",
                "hp.radiator.spine_l" => "left spine radiator",
                "hp.radiator.spine_r" => "right spine radiator",
                "hp.radiator.flank_l" => "left flank radiator",
                "hp.radiator.flank_r" => "right flank radiator",
                "hp.radiator.rear_l" => "left rear radiator",
                "hp.radiator.rear_r" => "right rear radiator",
                "hp.armor.front" => "front armor",
                "hp.armor.glacis" => "glacis armor",
                "hp.armor.skirts" => "side skirts",
                "hp.armor.flanks" => "flank armor",
                "hp.armor.sides" => "side armor",
                "hp.armor.hull" => "hull armor",
                "hp.armor.prow" => "prow armor",
                "hp.armor.chest" => "chest armor",
                "hp.armor.torso" => "torso armor",
                "hp.armor.legs" => "leg armor",
                _ => HumanizeFallbackHardpointId(hardpointId)
            };
        }

        private static string HumanizeFallbackHardpointId(string hardpointId)
        {
            string trimmed = hardpointId;
            if (trimmed.StartsWith("hp.", StringComparison.Ordinal))
            {
                int secondDot = trimmed.IndexOf('.', 3);
                trimmed = secondDot >= 0 && secondDot + 1 < trimmed.Length
                    ? trimmed[(secondDot + 1)..]
                    : trimmed[3..];
            }

            string sidePrefix = string.Empty;
            if (trimmed.EndsWith("_l", StringComparison.Ordinal))
            {
                sidePrefix = "left ";
                trimmed = trimmed[..^2];
            }
            else if (trimmed.EndsWith("_r", StringComparison.Ordinal))
            {
                sidePrefix = "right ";
                trimmed = trimmed[..^2];
            }

            trimmed = trimmed.Replace('_', ' ').Replace('.', ' ').Trim();
            if (trimmed.Length == 0)
            {
                return sidePrefix.Length > 0 ? $"{sidePrefix}mount" : "hardpoint";
            }
            return $"{sidePrefix}{trimmed} mount";
        }

        public void Emit(float timestamp, BroadcastKind kind, string text)
        {
            if (_lines.Count >= MaxLines)
            {
                _lines.RemoveAt(0);
            }
            var line = new BroadcastLine(timestamp, kind, text);
            _lines.Add(line);
            Version++;
            LineEmitted?.Invoke(line);
        }

        public void EmitMatchStart(float timestamp, ArenaMapKind mapKind = ArenaMapKind.Desert) =>
            Emit(timestamp, BroadcastKind.MatchStart,
                mapKind == ArenaMapKind.Sion
                    ? "Imperial Broadcast opens the alpine ring over Sion. Twelve unvarnished rigs enter for the gallery's amusement."
                    : "Imperial Broadcast opens the desert ring. Twelve unvarnished rigs enter for the gallery's amusement.");

        public void EmitTouristPull(float timestamp, int contenderId) =>
            Emit(timestamp, BroadcastKind.TouristPull,
                $"{FormatContender(contenderId)} fires on a gilded tourist — crude, lucrative, and deeply impolite.");

        public void EmitExemplarWakeup(float timestamp, int contenderId) =>
            Emit(timestamp, BroadcastKind.ExemplarWakeup,
                $"An exemplar accepts the provocation of {FormatContender(contenderId)}. The gallery hushes.");

        public void EmitPatronClearance(float timestamp, int contenderId) =>
            Emit(timestamp, BroadcastKind.PatronClearance,
                $"{FormatContender(contenderId)} breaches the perimeter line; ring patrons take clearance to correct their posture.");

        public void EmitChassisSwap(float timestamp, int contenderId, string chassisName) =>
            Emit(timestamp, BroadcastKind.ChassisSwap,
                $"{FormatContender(contenderId)} sheds a ruin and mounts a {chassisName}. Vulgar improvisation, yet watchable.");

        public void EmitQuickBolt(float timestamp, int contenderId, string moduleName, string hardpointId) =>
            Emit(timestamp, BroadcastKind.QuickBolt,
                $"{FormatContender(contenderId)} quick-bolts {moduleName} onto {HumanizeHardpointId(hardpointId)} mid-run. Crude fieldcraft, live fire ready.");

        public void EmitOverheat(float timestamp, int contenderId)
        {
            if (_lastOverheatByContender.TryGetValue(contenderId, out float lastTime) &&
                timestamp >= lastTime &&
                (timestamp - lastTime) < OverheatCooldownSec)
            {
                return;
            }
            _lastOverheatByContender[contenderId] = timestamp;
            Emit(timestamp, BroadcastKind.Overheat,
                $"{FormatContender(contenderId)} glows past the thermal plateau — the crowd admires the smoke.");
        }

        public void EmitElimination(float timestamp, string killerLabel, string victimLabel, bool bySpectator)
        {
            string line = bySpectator
                ? $"{killerLabel} restores boundary decorum over {victimLabel}. Order keeps its shine."
                : $"{killerLabel} performs a decisive eviction on {victimLabel}. The gallery notes the sincerity.";
            Emit(timestamp, BroadcastKind.Elimination, line);
        }

        public void EmitVictory(float timestamp, int winnerId, ArenaMapKind mapKind = ArenaMapKind.Desert) =>
            Emit(timestamp, BroadcastKind.Victory,
                $"{FormatContender(winnerId)} {(mapKind == ArenaMapKind.Sion ? "outlasts the alpine ring" : "outlasts the dust")} and the gallery's patience. Broadcast closes with reluctant applause.");

        public void EmitDropWave(float timestamp, int waveIndex, int gearCount, int respawnCount, bool respawnsClosed, int repairCount = 0)
        {
            string line = waveIndex == 0
                ? $"Orbital insertion underway: {gearCount} Imperial salvage pods and 12 contender drop capsules inbound."
                : respawnsClosed
                    ? $"CONTESTED DROP — Wave {waveIndex}: {gearCount} Heavy/Imperial pods ({repairCount} repair kits) inbound at the center ring. Final-ring cutoff reached — redeployments closed."
                    : $"CONTESTED DROP — Wave {waveIndex}: {gearCount} Heavy/Imperial pods ({repairCount} repair kits) and {respawnCount} redeployed contender(s) inbound at the center ring!";
            Emit(timestamp, BroadcastKind.DropWave, line);
        }

        public void EmitFieldRepair(float timestamp, int contenderId, FieldRepairKind kind) =>
            Emit(timestamp, BroadcastKind.FieldRepair,
                kind == FieldRepairKind.InstantCoreKit
                    ? $"{FormatContender(contenderId)} activates an Apex Nanokit (12s full restore, -25C cooling flush; pauses under fire)."
                    : $"{FormatContender(contenderId)} applies a Field Repair Patch (4s fast restore under fire).");

        public void EmitCameraDroneSwat(float timestamp, int contenderId, int swatCount, bool crossedClearance)
        {
            string who = FormatContender(contenderId);
            string line = crossedClearance
                ? $"{who} downs Imperial broadcast optics ({swatCount} lenses shattered) — gallery clearance authorized over their sector!"
                : swatCount >= 3
                    ? $"{who} continues swatting Imperial camera drones ({swatCount} downed). Replacement orbital feeds diving."
                    : $"{who} shoots down an Imperial Broadcast camera drone — orbital replacement inbound to that sector.";
            Emit(timestamp, BroadcastKind.CameraDroneSwat, line);
        }

        public void EmitStadiumGoal(float timestamp, int? scorerContenderId, int goalSign)
        {
            string who = scorerContenderId.HasValue ? FormatContender(scorerContenderId.Value) : "A stray shot";
            string goalEnd = SionStadiumFootball.DescribeGoalEnd(goalSign);
            Emit(timestamp, BroadcastKind.StadiumGoal,
                $"GOOOAL AT STADE DE TOURBILLON! {who} buries the ball in the {goalEnd} net — Imperial Broadcast drops the Tourbillon Vuvuzela onto the pitch!");
        }
    }
}
