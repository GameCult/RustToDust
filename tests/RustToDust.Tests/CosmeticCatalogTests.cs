using System;
using System.Collections.Generic;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests;

public sealed class CosmeticCatalogTests
{
    [Fact]
    public void Catalog_HasExpectedLaunchSkusWithNoCollisionsOrInvalidColors()
    {
        Assert.Equal(8, CosmeticCatalog.Liveries.Count);
        Assert.Equal(4, CosmeticCatalog.DorsalBoltOns.Count);
        Assert.Equal(3, CosmeticCatalog.ShoulderBoltOns.Count);
        Assert.Equal(5, CosmeticCatalog.PodAccents.Count);
        Assert.Equal(20, CosmeticCatalog.All.Count);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var shortIds = new HashSet<ushort>();
        var lutRows = new HashSet<byte>();

        foreach (CosmeticDef def in CosmeticCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(def.Id));
            Assert.False(string.IsNullOrWhiteSpace(def.DisplayName));
            Assert.True(def.ShortId > 0, $"ShortId must be non-zero for '{def.Id}'.");
            Assert.True(ids.Add(def.Id), $"Duplicate cosmetic Id '{def.Id}'.");
            Assert.True(shortIds.Add(def.ShortId), $"Duplicate cosmetic ShortId {def.ShortId}.");
            Assert.Same(def, CosmeticCatalog.ById[def.Id]);
            Assert.Same(def, CosmeticCatalog.ByShortId[def.ShortId]);

            if (def.Category == CosmeticCategory.HullBoltOn || def.Id == CosmeticCatalog.PodMatchLiveryId)
            {
                Assert.Equal((byte)0, def.LutRow);
                Assert.Null(def.Palette);
            }
            else
            {
                Assert.True(
                    def.LutRow >= CosmeticCatalog.MinCustomLutRow,
                    $"Custom LUT row {def.LutRow} for '{def.Id}' collides with reserved legacy rows 0..{CosmeticCatalog.MaxReservedLegacyLutRow}.");
                Assert.True(lutRows.Add(def.LutRow), $"Duplicate LUT row {def.LutRow}.");
                Assert.NotNull(def.Palette);

                CosmeticPaletteSpec p = def.Palette!.Value;
                AssertValidRgb(p.ArmorSrgb);
                AssertValidRgb(p.ArmorLinear);
                AssertValidRgb(p.AccentSrgb);
                AssertValidRgb(p.AccentLinear);
                AssertValidRgb(p.GlowSrgb);
                AssertValidRgb(p.GlowLinear);
                Assert.InRange(p.ArmorMetallic, 0f, 1f);
                Assert.InRange(p.ArmorRoughness, 0f, 1f);
                Assert.InRange(p.AccentMetallic, 0f, 1f);
                Assert.InRange(p.AccentRoughness, 0f, 1f);
                Assert.InRange(p.AccentEmit, 0f, 2f);
            }
        }
    }

    [Fact]
    public void Sanitize_StripsInvalidAndCrossSlotIds()
    {
        Assert.Equal(CosmeticLoadout.Default, CosmeticCatalog.Sanitize(null));
        Assert.True(CosmeticCatalog.Sanitize(null).IsEmpty);

        var forged = new CosmeticLoadout
        {
            LiveryId = "bolton.imperial_halo", // wrong slot
            DorsalBoltOnId = "bolton.pauldron_vanes", // wrong slot (shoulder in dorsal)
            ShoulderBoltOnId = "nonexistent.sku", // unknown
            PodAccentId = "livery.valere_brass" // wrong slot
        };
        CosmeticLoadout sanitizedForged = CosmeticCatalog.Sanitize(forged);
        Assert.Equal(CosmeticLoadout.Default, sanitizedForged);
        Assert.True(sanitizedForged.IsEmpty);

        var valid = new CosmeticLoadout
        {
            LiveryId = "livery.valere_brass",
            DorsalBoltOnId = "bolton.imperial_halo",
            ShoulderBoltOnId = "bolton.pauldron_vanes",
            PodAccentId = "pod.imperial_gold"
        };
        CosmeticLoadout sanitizedValid = CosmeticCatalog.Sanitize(valid);
        Assert.Equal(valid, sanitizedValid);
        Assert.False(sanitizedValid.IsEmpty);
    }

    [Fact]
    public void ResolveRoleIndices_PreservesStockParityAndSupportsPodMatchLivery()
    {
        Assert.Equal(0f, CosmeticCatalog.ResolveHullRoleIndex(CosmeticLoadout.Default, 0f));
        Assert.Equal(1f, CosmeticCatalog.ResolveHullRoleIndex(CosmeticLoadout.Default, 1f));
        Assert.Equal(0f, CosmeticCatalog.ResolvePodRoleIndex(CosmeticLoadout.Default, 0f));
        Assert.Equal(1f, CosmeticCatalog.ResolvePodRoleIndex(CosmeticLoadout.Default, 1f));

        var liveryOnly = new CosmeticLoadout { LiveryId = "livery.valere_brass" };
        Assert.Equal(21f, CosmeticCatalog.ResolveHullRoleIndex(liveryOnly, 0f));
        // Stock pod accent preserves stock pod fallback when pod slot is empty
        Assert.Equal(0f, CosmeticCatalog.ResolvePodRoleIndex(liveryOnly, 0f));

        var matchLivery = liveryOnly with { PodAccentId = CosmeticCatalog.PodMatchLiveryId };
        Assert.Equal(21f, CosmeticCatalog.ResolvePodRoleIndex(matchLivery, 0f));

        var explicitPod = liveryOnly with { PodAccentId = "pod.hellfire_ember" };
        Assert.Equal(31f, CosmeticCatalog.ResolvePodRoleIndex(explicitPod, 0f));

        // Match-livery with stock livery falls back to role index
        var matchStock = new CosmeticLoadout { PodAccentId = CosmeticCatalog.PodMatchLiveryId };
        Assert.Equal(0f, CosmeticCatalog.ResolvePodRoleIndex(matchStock, 0f));
    }

    [Fact]
    public void Cosmetics_HaveBitIdenticalZeroImpactOnBox3DPhysicsMassHitCellsAndRadar()
    {
        var fullCosmetics = new CosmeticLoadout
        {
            LiveryId = "livery.obsidian_crimson",
            DorsalBoltOnId = "bolton.twin_stacks",
            ShoulderBoltOnId = "bolton.flank_trophy_plates",
            PodAccentId = "pod.hellfire_ember"
        };

        using var stockSession = new LocalArenaSession(seed: 1337, mapKind: ArenaMapKind.Desert, callsign: "Stock", skipInitialDrop: true, squadSize: 1, localCosmetics: CosmeticLoadout.Default);
        using var deckedSession = new LocalArenaSession(seed: 1337, mapKind: ArenaMapKind.Desert, callsign: "Decked", skipInitialDrop: true, squadSize: 1, localCosmetics: fullCosmetics);

        Assert.Equal(CosmeticLoadout.Default, stockSession.LocalContender.Cosmetics);
        Assert.Equal(fullCosmetics, deckedSession.LocalContender.Cosmetics);
        // Bots remain stock for unambiguous Rival/Ally IFF
        for (int i = 1; i < deckedSession.ViewState.Contenders.Count; i++)
        {
            Assert.Equal(CosmeticLoadout.Default, deckedSession.ViewState.Contenders[i].Cosmetics);
        }

        Assert.Equal(stockSession.LocalContender.Grid.Spec.HalfWidth, deckedSession.LocalContender.Grid.Spec.HalfWidth);
        Assert.Equal(stockSession.LocalContender.Grid.Spec.HalfHeight, deckedSession.LocalContender.Grid.Spec.HalfHeight);
        Assert.Equal(stockSession.LocalContender.Grid.Spec.HalfLength, deckedSession.LocalContender.Grid.Spec.HalfLength);
        Assert.Equal(stockSession.LocalContender.Grid.Spec.MassKg, deckedSession.LocalContender.Grid.Spec.MassKg);
        Assert.Equal(stockSession.LocalContender.Grid.TotalArmorRatio(), deckedSession.LocalContender.Grid.TotalArmorRatio());

        var driveInput = new PlayerInput(
            Throttle: 0.85f,
            Steer: 0.25f,
            AimWorldX: stockSession.LocalContender.X + 20f,
            AimWorldZ: stockSession.LocalContender.Z + 15f,
            Fire: false,
            InteractPickup: false,
            Brake: false);

        for (int tick = 0; tick < 60; tick++)
        {
            stockSession.SubmitLocalInput(in driveInput, isPhysicsTick: true);
            deckedSession.SubmitLocalInput(in driveInput, isPhysicsTick: true);
        }

        ContenderState s = stockSession.LocalContender;
        ContenderState d = deckedSession.LocalContender;
        Assert.Equal(s.X, d.X);
        Assert.Equal(s.Y, d.Y);
        Assert.Equal(s.Z, d.Z);
        Assert.Equal(s.VelX, d.VelX);
        Assert.Equal(s.VelY, d.VelY);
        Assert.Equal(s.VelZ, d.VelZ);
        Assert.Equal(s.CurrRotX, d.CurrRotX);
        Assert.Equal(s.CurrRotY, d.CurrRotY);
        Assert.Equal(s.CurrRotZ, d.CurrRotZ);
        Assert.Equal(s.CurrRotW, d.CurrRotW);
        Assert.Equal(stockSession.LocalDetectedByCount, deckedSession.LocalDetectedByCount);
    }

    [Fact]
    public void SwapChassis_PreservesContenderCosmeticsWhileDiscardedWreckIsPlainSalvage()
    {
        var cosmetics = new CosmeticLoadout
        {
            LiveryId = "livery.thalassan_cobalt",
            DorsalBoltOnId = "bolton.imperial_halo",
            ShoulderBoltOnId = "bolton.side_antennas",
            PodAccentId = "pod.glacier_cyan"
        };

        using var session = new LocalArenaSession(seed: 77, mapKind: ArenaMapKind.Desert, callsign: "Pilot", skipInitialDrop: true, squadSize: 1, localCosmetics: cosmetics);
        ContenderState player = session.LocalContender;
        string originalChassisId = player.Grid.Spec.Id;
        ChassisSpec targetChassis = string.Equals(originalChassisId, Catalog.Paladin.Id, StringComparison.Ordinal)
            ? Catalog.Anvil
            : Catalog.Paladin;

        int dropsBefore = session.ViewState.GroundDrops.Count;
        var drop = session.ViewState.SpawnChassisDrop(player.X + 0.5f, player.Z + 0.5f, targetChassis, isContested: false);
        bool swapped = session.ViewState.TryInteractDropById(player.Id, drop.Id);

        Assert.True(swapped);
        Assert.Equal(targetChassis.Id, player.Grid.Spec.Id);
        Assert.Equal(cosmetics, player.Cosmetics);

        // Find the discarded salvage wreck drop spawned during ExecuteChassisDropSwap
        GroundDrop? wreckDrop = null;
        for (int i = dropsBefore; i < session.ViewState.GroundDrops.Count; i++)
        {
            GroundDrop candidate = session.ViewState.GroundDrops[i];
            if (!candidate.PickedUp && candidate.IsSalvagedWreck && candidate.Chassis is { } ch && ch.Id == originalChassisId)
            {
                wreckDrop = candidate;
                break;
            }
        }
        Assert.NotNull(wreckDrop);
        Assert.True(wreckDrop!.IsSalvagedWreck);

        // RequestNewMatch must preserve local cosmetics on contender 0
        session.RequestNewMatch(seed: 78, ArenaMapKind.Desert);
        Assert.Equal(cosmetics, session.LocalContender.Cosmetics);
    }

    private static void AssertValidRgb(CosmeticColorRgb c)
    {
        Assert.True(float.IsFinite(c.R) && c.R is >= 0f and <= 1f);
        Assert.True(float.IsFinite(c.G) && c.G is >= 0f and <= 1f);
        Assert.True(float.IsFinite(c.B) && c.B is >= 0f and <= 1f);
    }
}
