using System;
using System.Collections.Generic;
using System.IO;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class InputBindingsTests
{
    [Fact]
    public void Defaults_MatchOptionAAndHaveZeroUnexpectedConflicts()
    {
        var bindings = new InputBindings();

        // Fork #1 Option A multi-trigger defaults
        Assert.Equal(InputBindingCode.FromMouse(CanonicalMouseButton.Left), bindings.GetPrimary(InputActionId.FireGroup1));
        Assert.Equal(InputBindingCode.FromMouse(CanonicalMouseButton.Right), bindings.GetPrimary(InputActionId.FireGroup2));
        Assert.Equal(InputBindingCode.FromMouse(CanonicalMouseButton.Middle), bindings.GetPrimary(InputActionId.FireGroup3));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.D4), bindings.GetPrimary(InputActionId.FireGroup4));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.D5), bindings.GetPrimary(InputActionId.FireGroup5));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.D6), bindings.GetPrimary(InputActionId.FireGroup6));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.G), bindings.GetPrimary(InputActionId.AlphaStrike));

        // Zoom, Target Nearest, NewMatch, Garage, Interact, Map, Net Debug
        Assert.Equal(InputBindingCode.FromWheel(CanonicalMouseWheel.Up), bindings.GetPrimary(InputActionId.CameraZoomIn));
        Assert.Equal(InputBindingCode.FromWheel(CanonicalMouseWheel.Down), bindings.GetPrimary(InputActionId.CameraZoomOut));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.V), bindings.GetPrimary(InputActionId.OpticalZoom));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.R), bindings.GetPrimary(InputActionId.TargetNearest));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.F5), bindings.GetPrimary(InputActionId.NewMatch));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Tab), bindings.GetPrimary(InputActionId.ToggleGarage));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.E), bindings.GetPrimary(InputActionId.Interact));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Q), bindings.GetPrimary(InputActionId.UseRepairPatch));
        Assert.Equal(InputBindingCode.None, bindings.GetSecondary(InputActionId.UseRepairPatch));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.H), bindings.GetPrimary(InputActionId.UseNanokit));
        Assert.Equal(InputBindingCode.None, bindings.GetSecondary(InputActionId.UseNanokit));
        Assert.Equal(InputBindingCode.None, bindings.GetPrimary(InputActionId.ToggleMap));
        Assert.Equal(InputBindingCode.None, bindings.GetSecondary(InputActionId.ToggleMap));
        Assert.Null(bindings.FindConflict(InputBindingCode.FromKey(CanonicalKey.M), excludeAction: null, scope: InputConflictScope.Global));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.F9), bindings.GetPrimary(InputActionId.NetworkOverlay));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Escape), bindings.GetPrimary(InputActionId.ToggleSettings));

        // Every active action (except intentionally unbound ToggleMap) has a primary binding and zero conflicts
        foreach (var desc in InputActionCatalog.All)
        {
            var p = bindings.GetPrimary(desc.Id);
            if (desc.Id == InputActionId.ToggleMap)
            {
                Assert.True(p.IsEmpty, "ToggleMap must stay unbound by default");
                continue;
            }
            Assert.False(p.IsEmpty, $"Action {desc.Id} missing primary default");
            Assert.Null(bindings.FindConflict(p, excludeAction: desc.Id, scope: desc.ConflictScope));

            var s = bindings.GetSecondary(desc.Id);
            if (!s.IsEmpty)
            {
                Assert.Null(bindings.FindConflict(s, excludeAction: desc.Id, scope: desc.ConflictScope));
            }
        }

        // Space is intentionally shared across VtolAirborne and GroundBrake without conflict
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Space), bindings.GetPrimary(InputActionId.VtolAscend));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Space), bindings.GetPrimary(InputActionId.Brake));
    }

    [Fact]
    public void TryRebind_DisplacesConflictingHolder_AndSupportsSwap()
    {
        var bindings = new InputBindings();
        int changedCount = 0;
        bindings.Changed += _ => changedCount++;

        // Rebind FireGroup2 to LMB -> must displace FireGroup1's primary LMB
        bool ok = bindings.TryRebind(
            InputActionId.FireGroup2,
            InputBindings.SlotPrimary,
            InputBindingCode.FromMouse(CanonicalMouseButton.Left),
            out var res,
            swapOnConflict: false,
            persist: false);

        Assert.True(ok);
        Assert.True(res.Applied);
        Assert.False(res.RejectedReserved);
        Assert.NotNull(res.Displaced);
        Assert.Equal(InputActionId.FireGroup1, res.Displaced!.Value.DisplacedAction);
        Assert.Equal(InputBindings.SlotPrimary, res.Displaced.Value.DisplacedSlot);
        Assert.Equal(InputBindingCode.FromMouse(CanonicalMouseButton.Left), bindings.GetPrimary(InputActionId.FireGroup2));
        Assert.True(bindings.GetPrimary(InputActionId.FireGroup1).IsEmpty);
        Assert.Equal(1, changedCount);

        // Now reset and test swapOnConflict: true
        bindings.ResetAllToDefaults(persist: false);
        Assert.Equal(2, changedCount);

        bool swapped = bindings.TryRebind(
            InputActionId.FireGroup2,
            InputBindings.SlotPrimary,
            InputBindingCode.FromMouse(CanonicalMouseButton.Left),
            out var swapRes,
            swapOnConflict: true,
            persist: false);

        Assert.True(swapped);
        Assert.True(swapRes.Applied);
        Assert.Equal(InputBindingCode.FromMouse(CanonicalMouseButton.Left), bindings.GetPrimary(InputActionId.FireGroup2));
        Assert.Equal(InputBindingCode.FromMouse(CanonicalMouseButton.Right), bindings.GetPrimary(InputActionId.FireGroup1));
    }

    [Fact]
    public void ReservedEscape_CannotBeReboundOrOverwritten()
    {
        var bindings = new InputBindings();
        int changedCount = 0;
        bindings.Changed += _ => changedCount++;

        bool ok1 = bindings.TryRebind(
            InputActionId.ToggleSettings,
            InputBindings.SlotPrimary,
            InputBindingCode.FromKey(CanonicalKey.F10),
            out var res1,
            persist: false);
        Assert.False(ok1);
        Assert.False(res1.Applied);
        Assert.True(res1.RejectedReserved);
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Escape), bindings.GetPrimary(InputActionId.ToggleSettings));

        bool ok2 = bindings.TryRebind(
            InputActionId.Interact,
            InputBindings.SlotPrimary,
            InputBindingCode.FromKey(CanonicalKey.Escape),
            out var res2,
            persist: false);
        Assert.False(ok2);
        Assert.False(res2.Applied);
        Assert.True(res2.RejectedReserved);
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.E), bindings.GetPrimary(InputActionId.Interact));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Q), bindings.GetPrimary(InputActionId.UseRepairPatch));
        Assert.Equal(InputBindingCode.None, bindings.GetSecondary(InputActionId.UseRepairPatch));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.H), bindings.GetPrimary(InputActionId.UseNanokit));
        Assert.Equal(InputBindingCode.None, bindings.GetSecondary(InputActionId.UseNanokit));

        Assert.False(bindings.Unbind(InputActionId.ToggleSettings, InputBindings.SlotPrimary, persist: false));
        Assert.Equal(0, changedCount);
    }

    [Fact]
    public void Persistence_RoundTripsAndRecoversFromCorruptJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "rtd-input-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string missingPath = Path.Combine(tempDir, "missing.json");
            var missing = InputBindings.Load(missingPath);
            Assert.Equal(InputBindingCode.FromMouse(CanonicalMouseButton.Left), missing.GetPrimary(InputActionId.FireGroup1));

            string corruptPath = Path.Combine(tempDir, "corrupt.json");
            File.WriteAllText(corruptPath, "{ bad json !!!");
            var corrupt = InputBindings.Load(corruptPath);
            Assert.Equal(InputBindingCode.FromKey(CanonicalKey.W), corrupt.GetPrimary(InputActionId.MoveForward));

            corrupt.ResetAllToDefaults(persist: true);
            string repairedJson = File.ReadAllText(corruptPath);
            Assert.DoesNotContain("bad json", repairedJson, StringComparison.Ordinal);

            string livePath = Path.Combine(tempDir, "input_bindings.json");
            var live = InputBindings.Load(livePath);
            Assert.True(live.TryRebind(
                InputActionId.Interact,
                InputBindings.SlotPrimary,
                InputBindingCode.FromKey(CanonicalKey.F),
                out _,
                persist: true));
            Assert.True(live.TryRebind(
                InputActionId.FullscreenToggle,
                InputBindings.SlotSecondary,
                InputBindingCode.FromKey(CanonicalKey.Enter, InputModifiers.Alt | InputModifiers.Shift),
                out _,
                persist: true));
            Assert.True(live.Unbind(InputActionId.TargetPrev, InputBindings.SlotSecondary, persist: true));

            var reloaded = InputBindings.Load(livePath);
            Assert.Equal(InputBindingCode.FromKey(CanonicalKey.F), reloaded.GetPrimary(InputActionId.Interact));
            Assert.Equal(
                InputBindingCode.FromKey(CanonicalKey.Enter, InputModifiers.Alt | InputModifiers.Shift),
                reloaded.GetSecondary(InputActionId.FullscreenToggle));
            Assert.True(reloaded.GetSecondary(InputActionId.TargetPrev).IsEmpty);
            Assert.Equal("F", reloaded.FormatShortLabel(InputActionId.Interact));

            // Corrupt slot tokens inside valid JSON object must recover cleanly
            var partialBad = new InputBindings();
            Assert.True(partialBad.LoadFromJson("""
            {
              "schemaVersion": 1,
              "actions": {
                "Interact": ["Garbage:NotAKey", ""],
                "ToggleSettings": ["Key:F1", ""]
              }
            }
            """));
            Assert.Equal(InputBindingCode.FromKey(CanonicalKey.E), partialBad.GetPrimary(InputActionId.Interact));
            Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Escape), partialBad.GetPrimary(InputActionId.ToggleSettings));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Ansi104Layout_Has104Keys5MouseButtonsAndZeroOverlap()
    {
        var keys = Ansi104KeyboardLayout.KeyboardKeys;
        var mouse = Ansi104KeyboardLayout.MouseButtons;
        var wheel = Ansi104KeyboardLayout.MouseWheelButtons;
        var all = Ansi104KeyboardLayout.AllButtons;

        Assert.Equal(104, keys.Count);
        Assert.Equal(5, mouse.Count);
        Assert.Equal(2, wheel.Count);
        Assert.Equal(111, all.Count);

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < all.Count; i++)
        {
            var a = all[i];
            Assert.True(seenIds.Add(a.KeyId), $"Duplicate KeyId {a.KeyId}");
            Assert.True(a.Width > 0f && a.Height > 0f, $"Key {a.KeyId} must have positive dimensions");

            if (a.Cluster == KeyCluster.Keyboard)
            {
                Assert.InRange(a.X, 0f, Ansi104KeyboardLayout.KeyboardWidthUnits);
                Assert.InRange(a.X + a.Width, 0f, Ansi104KeyboardLayout.KeyboardWidthUnits);
                Assert.InRange(a.Y, 0f, Ansi104KeyboardLayout.KeyboardHeightUnits);
                Assert.InRange(a.Y + a.Height, 0f, Ansi104KeyboardLayout.KeyboardHeightUnits);
            }

            var ra = new LayoutRect(a.X, a.Y, a.Width, a.Height);
            for (int j = i + 1; j < all.Count; j++)
            {
                var b = all[j];
                var rb = new LayoutRect(b.X, b.Y, b.Width, b.Height);
                Assert.False(ra.Overlaps(rb), $"Keycaps {a.KeyId} and {b.KeyId} overlap");
            }
        }
    }

    [Fact]
    public void InputLabelPlacer_PlacesAllBoundLabelsWithoutOverlap_AndTracksUnassigned()
    {
        var bindings = new InputBindings();
        var layout = InputLabelPlacer.ComputeLayout(bindings);

        var unassigned = Assert.Single(layout.UnassignedActions);
        Assert.Equal(InputActionId.ToggleMap, unassigned.ActionId);
        Assert.Equal(InputActionCatalog.All.Count - 1, layout.PlacedLabels.Count);

        // No two placed labels may overlap, and leader lines must not cross placed badges
        var crossings = new List<string>();
        for (int i = 0; i < layout.PlacedLabels.Count; i++)
        {
            var la = layout.PlacedLabels[i];
            Assert.InRange(la.Hue, 0f, 1f);
            for (int j = i + 1; j < layout.PlacedLabels.Count; j++)
            {
                var lb = layout.PlacedLabels[j];
                Assert.False(la.LabelRect.Overlaps(lb.LabelRect),
                    $"Placed labels {la.ActionId} and {lb.ActionId} overlap: {la.LabelRect} vs {lb.LabelRect}");
            }
            for (int j = 0; j < layout.PlacedLabels.Count; j++)
            {
                if (i == j) continue;
                if (InputLabelPlacer.SegmentIntersectsRect(
                        la.LineStartX, la.LineStartY, la.LineEndX, la.LineEndY,
                        layout.PlacedLabels[j].LabelRect))
                {
                    crossings.Add($"{la.ActionId}->{layout.PlacedLabels[j].ActionId}");
                }
            }
        }
        Assert.True(crossings.Count == 0, $"Leader-badge crossings: {string.Join(", ", crossings)}");

        // Unbinding an action must move it cleanly into UnassignedActions
        Assert.True(bindings.UnbindAllSlots(InputActionId.AlphaStrike, persist: false));
        var afterUnbind = InputLabelPlacer.ComputeLayout(bindings);
        Assert.Equal(2, afterUnbind.UnassignedActions.Count);
        Assert.Contains(afterUnbind.UnassignedActions, u => u.ActionId == InputActionId.AlphaStrike);
        Assert.Contains(afterUnbind.UnassignedActions, u => u.ActionId == InputActionId.ToggleMap);
        Assert.Equal(InputActionCatalog.All.Count - 2, afterUnbind.PlacedLabels.Count);
    }

    [Fact]
    public void TryRebind_MultiScopeConflict_ClearsAllHoldersAndRejectsModEscape()
    {
        // Rebinding a Global action onto Space (shared by VtolAscend & Brake) must clear BOTH holders
        var b1 = new InputBindings();
        Assert.True(b1.TryRebind(
            InputActionId.MoveForward,
            InputBindings.SlotPrimary,
            InputBindingCode.FromKey(CanonicalKey.Space),
            out var res1,
            swapOnConflict: false,
            persist: false));
        Assert.True(res1.Applied);
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Space), b1.GetPrimary(InputActionId.MoveForward));
        Assert.True(b1.GetPrimary(InputActionId.VtolAscend).IsEmpty);
        Assert.True(b1.GetPrimary(InputActionId.Brake).IsEmpty);
        Assert.Null(b1.FindConflict(InputBindingCode.FromKey(CanonicalKey.Space), InputActionId.MoveForward, InputConflictScope.Global));

        // With swapOnConflict: true, first holder swaps with W and remaining holders are cleared
        var b2 = new InputBindings();
        Assert.True(b2.TryRebind(
            InputActionId.MoveForward,
            InputBindings.SlotPrimary,
            InputBindingCode.FromKey(CanonicalKey.Space),
            out var res2,
            swapOnConflict: true,
            persist: false));
        Assert.True(res2.Applied);
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.Space), b2.GetPrimary(InputActionId.MoveForward));
        Assert.Null(b2.FindConflict(InputBindingCode.FromKey(CanonicalKey.Space), InputActionId.MoveForward, InputConflictScope.Global));
        Assert.True(b2.GetPrimary(InputActionId.Brake).IsEmpty);

        // Shift+Escape, Ctrl+Escape, Alt+Escape must all be rejected as reserved
        foreach (var mods in new[] { InputModifiers.Shift, InputModifiers.Ctrl, InputModifiers.Alt })
        {
            Assert.False(b2.TryRebind(
                InputActionId.Interact,
                InputBindings.SlotPrimary,
                InputBindingCode.FromKey(CanonicalKey.Escape, mods),
                out var escRes,
                persist: false));
            Assert.True(escRes.RejectedReserved);
            Assert.False(escRes.Applied);
            Assert.Equal(InputBindingCode.FromKey(CanonicalKey.E), b2.GetPrimary(InputActionId.Interact));
        }
    }

    [Fact]
    public void LoadFromJson_DeduplicatesSameActionAndClearsFallbackConflicts()
    {
        // Soul Repro 1: duplicate within same action + invalid fallback colliding with valid loaded binding
        var b1 = new InputBindings();
        Assert.True(b1.LoadFromJson("""
        {
          "schemaVersion": 1,
          "actions": {
            "MoveForward": ["Key:R", "Key:R"],
            "TargetNearest": ["Garbage:NotAKey", ""]
          }
        }
        """));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.R), b1.GetPrimary(InputActionId.MoveForward));
        Assert.True(b1.GetSecondary(InputActionId.MoveForward).IsEmpty);
        AssertZeroConflictsAndDuplicates(b1);

        // Soul Repro 2: reserved Escape fallback colliding with valid loaded binding on MoveForward
        var b2 = new InputBindings();
        Assert.True(b2.LoadFromJson("""
        {
          "schemaVersion": 1,
          "actions": {
            "MoveForward": ["Key:E", ""],
            "Interact": ["Key:Escape", ""]
          }
        }
        """));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.E), b2.GetPrimary(InputActionId.MoveForward));
        AssertZeroConflictsAndDuplicates(b2);
    }

    [Fact]
    public void GamepadBindings_DefaultsAndSerializationRoundTrip_AndLegacyJsonBackwardCompat()
    {
        var bindings = new InputBindings();

        Assert.Equal(InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.TriggerRight), bindings.GetGamepad(InputActionId.FireGroup1));
        Assert.Equal(InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.TriggerLeft), bindings.GetGamepad(InputActionId.FireGroup2));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.RightBumper), bindings.GetGamepad(InputActionId.FireGroup3));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.LeftBumper), bindings.GetGamepad(InputActionId.Brake));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.A), bindings.GetGamepad(InputActionId.VtolAscend));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.B), bindings.GetGamepad(InputActionId.VtolDescend));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.X), bindings.GetGamepad(InputActionId.Interact));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Y), bindings.GetGamepad(InputActionId.ToggleGarage));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadUp), bindings.GetGamepad(InputActionId.UseRepairPatch));
        Assert.Equal(InputBindingCode.None, bindings.GetGamepad(InputActionId.UseNanokit));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Start), bindings.GetGamepad(InputActionId.ToggleSettings));
        Assert.Equal(InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.LeftStickUp), bindings.GetGamepad(InputActionId.MoveForward));

        Assert.Equal("GP RT", bindings.FormatGamepadLabel(InputActionId.FireGroup1));
        Assert.Equal("GP LT", bindings.FormatGamepadLabel(InputActionId.FireGroup2));
        Assert.Equal("GP RB", bindings.FormatGamepadLabel(InputActionId.FireGroup3));
        Assert.Equal("GP LB", bindings.FormatGamepadLabel(InputActionId.Brake));
        Assert.Equal("GP A", bindings.FormatGamepadLabel(InputActionId.VtolAscend));
        Assert.Equal("GP D-UP", bindings.FormatGamepadLabel(InputActionId.UseRepairPatch));
        Assert.Equal("---", bindings.FormatGamepadLabel(InputActionId.UseNanokit));
        Assert.Equal("GP START", bindings.FormatGamepadLabel(InputActionId.ToggleSettings));

        AssertZeroConflictsAndDuplicates(bindings);

        // Rebind gamepad button & axis and round-trip through JSON
        Assert.True(bindings.TryRebind(
            InputActionId.UseRepairPatch,
            InputBindings.SlotGamepad,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Back),
            out _,
            persist: false));
        Assert.True(bindings.TryRebind(
            InputActionId.FireGroup3,
            InputBindings.SlotGamepad,
            InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.RightStickUp),
            out _,
            persist: false));

        string json = bindings.ToJson();
        var reloaded = new InputBindings();
        Assert.True(reloaded.LoadFromJson(json));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Back), reloaded.GetGamepad(InputActionId.UseRepairPatch));
        Assert.Equal(InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.RightStickUp), reloaded.GetGamepad(InputActionId.FireGroup3));
        AssertZeroConflictsAndDuplicates(reloaded);

        // Legacy 2-slot keyboard-only JSON must preserve default gamepad bindings
        var legacy = new InputBindings();
        Assert.True(legacy.LoadFromJson("""
        {
          "schemaVersion": 1,
          "actions": {
            "Interact": ["Key:F", ""],
            "FireGroup1": ["Mouse:Left", ""]
          }
        }
        """));
        Assert.Equal(InputBindingCode.FromKey(CanonicalKey.F), legacy.GetPrimary(InputActionId.Interact));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.X), legacy.GetGamepad(InputActionId.Interact));
        Assert.Equal(InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.TriggerRight), legacy.GetGamepad(InputActionId.FireGroup1));
        AssertZeroConflictsAndDuplicates(legacy);
    }

    [Fact]
    public void GamepadRebind_ConflictDisplacement_Swap_ReservedStart_AndResetDefaults()
    {
        var bindings = new InputBindings();

        // Rebind Interact gamepad slot to Y -> displaces ToggleGarage's Y
        bool ok = bindings.TryRebind(
            InputActionId.Interact,
            InputBindings.SlotGamepad,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Y),
            out var res,
            swapOnConflict: false,
            persist: false);
        Assert.True(ok);
        Assert.True(res.Applied);
        Assert.NotNull(res.Displaced);
        Assert.Equal(InputActionId.ToggleGarage, res.Displaced!.Value.DisplacedAction);
        Assert.Equal(InputBindings.SlotGamepad, res.Displaced.Value.DisplacedSlot);
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Y), bindings.GetGamepad(InputActionId.Interact));
        Assert.True(bindings.GetGamepad(InputActionId.ToggleGarage).IsEmpty);

        // Reserved GP START cannot be stolen by another action
        bool stealStart = bindings.TryRebind(
            InputActionId.Interact,
            InputBindings.SlotGamepad,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Start),
            out var startRes,
            persist: false);
        Assert.False(stealStart);
        Assert.True(startRes.RejectedReserved);
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Start), bindings.GetGamepad(InputActionId.ToggleSettings));

        // ResetAllToDefaults restores gamepad defaults cleanly
        bindings.ResetAllToDefaults(persist: false);
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.X), bindings.GetGamepad(InputActionId.Interact));
        Assert.Equal(InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Y), bindings.GetGamepad(InputActionId.ToggleGarage));
        AssertZeroConflictsAndDuplicates(bindings);
    }

    private static void AssertZeroConflictsAndDuplicates(InputBindings bindings)
    {
        foreach (var desc in InputActionCatalog.All)
        {
            var p = bindings.GetPrimary(desc.Id);
            var s = bindings.GetSecondary(desc.Id);
            var g = bindings.GetGamepad(desc.Id);
            if (!p.IsEmpty && !s.IsEmpty)
            {
                Assert.NotEqual(p, s);
            }
            if (!p.IsEmpty)
            {
                Assert.Null(bindings.FindConflict(p, excludeAction: desc.Id, scope: desc.ConflictScope));
            }
            if (!s.IsEmpty)
            {
                Assert.Null(bindings.FindConflict(s, excludeAction: desc.Id, scope: desc.ConflictScope));
            }
            if (!g.IsEmpty)
            {
                Assert.Null(bindings.FindConflict(g, excludeAction: desc.Id, scope: desc.ConflictScope));
            }
        }
    }
}
