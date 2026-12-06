using System;
using System.Collections.Generic;

namespace RustToDust.Client;

public enum KeyCluster
{
    Keyboard = 0,
    Mouse = 1
}

public readonly record struct KeyCapDef(
    string KeyId,
    string MainLabel,
    string AltLabel,
    float X,
    float Y,
    float Width,
    float Height,
    InputBindingCode BindingCode,
    KeyCluster Cluster,
    bool IsBindable = true,
    bool IsPrimaryVisualForCode = true);

/// <summary>
/// Pure C# ANSI-104 keyboard + 5-button mouse (plus scroll wheel) topology ported from Aetheria's
/// <c>ansi104.json</c> and <c>InputLayout.cs</c> in <c>1u</c> normalized keycap units.
/// Zero Godot dependency so unit tests and future UI backends share exact keycap geometry.
/// </summary>
public static class Ansi104KeyboardLayout
{
    public const float KeyboardWidthUnits = 22.5f;
    public const float KeyboardHeightUnits = 6.5f;
    public const float MouseClusterStartX = 23.6f;
    public const float MouseBodyX = 24.35f;
    public const float MouseBodyY = 1.5f;
    public const float MouseBodyWidth = 3.0f;
    public const float MouseBodyHeight = 4.3f;
    public const float TotalWidthUnits = 27.35f;
    public const float TotalHeightUnits = 6.5f;

    public static IReadOnlyList<KeyCapDef> KeyboardKeys { get; } = BuildKeyboardKeys();
    public static IReadOnlyList<KeyCapDef> MouseButtons { get; } = BuildMouseButtons();
    public static IReadOnlyList<KeyCapDef> MouseWheelButtons { get; } = BuildMouseWheelButtons();
    public static IReadOnlyList<KeyCapDef> AllButtons { get; } = BuildAllButtons();

    public static KeyCapDef? FindPrimaryKeyForCode(InputBindingCode code)
    {
        if (code.IsEmpty)
        {
            return null;
        }

        var baseCode = code.BaseCode;
        KeyCapDef? fallback = null;
        for (int i = 0; i < AllButtons.Count; i++)
        {
            var cap = AllButtons[i];
            if (!cap.IsBindable || cap.BindingCode != baseCode)
            {
                continue;
            }
            if (cap.IsPrimaryVisualForCode)
            {
                return cap;
            }
            fallback ??= cap;
        }
        return fallback;
    }

    private static KeyCapDef[] BuildKeyboardKeys()
    {
        var list = new List<KeyCapDef>(104);

        static KeyCapDef Key(
            string id,
            string main,
            string alt,
            float x,
            float y,
            float w,
            float h,
            CanonicalKey code,
            bool bindable = true,
            bool primaryVisual = true) =>
            new(
                id,
                main,
                alt,
                x,
                y,
                w,
                h,
                code == CanonicalKey.None ? InputBindingCode.None : InputBindingCode.FromKey(code),
                KeyCluster.Keyboard,
                bindable,
                primaryVisual);

        // Row 0: Function row (Y = 0.0)
        float x = 0f;
        float y = 0f;
        list.Add(Key("Esc", "Esc", "", x, y, 1f, 1f, CanonicalKey.Escape));
        x += 2f; // 1u key + 1u gap
        CanonicalKey[] fKeys =
        {
            CanonicalKey.F1, CanonicalKey.F2, CanonicalKey.F3, CanonicalKey.F4,
            CanonicalKey.F5, CanonicalKey.F6, CanonicalKey.F7, CanonicalKey.F8,
            CanonicalKey.F9, CanonicalKey.F10, CanonicalKey.F11, CanonicalKey.F12
        };
        for (int i = 0; i < 4; i++) { list.Add(Key($"F{i + 1}", $"F{i + 1}", "", x, y, 1f, 1f, fKeys[i])); x += 1f; }
        x += 0.5f;
        for (int i = 4; i < 8; i++) { list.Add(Key($"F{i + 1}", $"F{i + 1}", "", x, y, 1f, 1f, fKeys[i])); x += 1f; }
        x += 0.5f;
        for (int i = 8; i < 12; i++) { list.Add(Key($"F{i + 1}", $"F{i + 1}", "", x, y, 1f, 1f, fKeys[i])); x += 1f; }
        x += 0.25f;
        list.Add(Key("PrtSc", "", "", x, y, 1f, 1f, CanonicalKey.None, bindable: false)); x += 1f;
        list.Add(Key("ScrLk", "", "", x, y, 1f, 1f, CanonicalKey.None, bindable: false)); x += 1f;
        list.Add(Key("Pause", "", "", x, y, 1f, 1f, CanonicalKey.None, bindable: false));

        // Row 1: Number row (Y = 1.5, after 0.5u spacer)
        y = 1.5f;
        x = 0f;
        (string Id, string Main, string Alt, CanonicalKey KeyCode)[] row1 =
        {
            ("Grave", "`", "~", CanonicalKey.Grave),
            ("D1", "1", "!", CanonicalKey.D1),
            ("D2", "2", "@", CanonicalKey.D2),
            ("D3", "3", "#", CanonicalKey.D3),
            ("D4", "4", "$", CanonicalKey.D4),
            ("D5", "5", "%", CanonicalKey.D5),
            ("D6", "6", "^", CanonicalKey.D6),
            ("D7", "7", "&", CanonicalKey.D7),
            ("D8", "8", "*", CanonicalKey.D8),
            ("D9", "9", "(", CanonicalKey.D9),
            ("D0", "0", ")", CanonicalKey.D0),
            ("Minus", "-", "_", CanonicalKey.Minus),
            ("Equal", "=", "+", CanonicalKey.Equal)
        };
        foreach (var k in row1)
        {
            list.Add(Key(k.Id, k.Main, k.Alt, x, y, 1f, 1f, k.KeyCode));
            x += 1f;
        }
        list.Add(Key("Backspace", "Backspace", "", x, y, 2f, 1f, CanonicalKey.Backspace)); x += 2f;
        x += 0.25f;
        list.Add(Key("Insert", "Insert", "", x, y, 1f, 1f, CanonicalKey.Insert)); x += 1f;
        list.Add(Key("Home", "Home", "", x, y, 1f, 1f, CanonicalKey.Home)); x += 1f;
        list.Add(Key("PgUp", "PgUp", "", x, y, 1f, 1f, CanonicalKey.PageUp)); x += 1f;
        x += 0.25f;
        list.Add(Key("NumLock", "", "", x, y, 1f, 1f, CanonicalKey.None, bindable: false)); x += 1f;
        list.Add(Key("KpDivide", "/", "", x, y, 1f, 1f, CanonicalKey.KpDivide)); x += 1f;
        list.Add(Key("KpMultiply", "*", "", x, y, 1f, 1f, CanonicalKey.KpMultiply)); x += 1f;
        list.Add(Key("KpMinus", "-", "", x, y, 1f, 1f, CanonicalKey.KpMinus));

        // Row 2: QWERTY row (Y = 2.5)
        y = 2.5f;
        x = 0f;
        list.Add(Key("Tab", "Tab", "", x, y, 1.5f, 1f, CanonicalKey.Tab)); x += 1.5f;
        (string Id, string Main, string Alt, CanonicalKey KeyCode)[] row2 =
        {
            ("Q", "Q", "", CanonicalKey.Q),
            ("W", "W", "", CanonicalKey.W),
            ("E", "E", "", CanonicalKey.E),
            ("R", "R", "", CanonicalKey.R),
            ("T", "T", "", CanonicalKey.T),
            ("Y", "Y", "", CanonicalKey.Y),
            ("U", "U", "", CanonicalKey.U),
            ("I", "I", "", CanonicalKey.I),
            ("O", "O", "", CanonicalKey.O),
            ("P", "P", "", CanonicalKey.P),
            ("LBracket", "[", "{", CanonicalKey.LeftBracket),
            ("RBracket", "]", "}", CanonicalKey.RightBracket)
        };
        foreach (var k in row2)
        {
            list.Add(Key(k.Id, k.Main, k.Alt, x, y, 1f, 1f, k.KeyCode));
            x += 1f;
        }
        list.Add(Key("Backslash", "\\", "|", x, y, 1.5f, 1f, CanonicalKey.Backslash)); x += 1.5f;
        x += 0.25f;
        list.Add(Key("Delete", "Delete", "", x, y, 1f, 1f, CanonicalKey.Delete)); x += 1f;
        list.Add(Key("End", "End", "", x, y, 1f, 1f, CanonicalKey.End)); x += 1f;
        list.Add(Key("PgDn", "PgDn", "", x, y, 1f, 1f, CanonicalKey.PageDown)); x += 1f;
        x += 0.25f;
        list.Add(Key("Kp7", "7", "Home", x, y, 1f, 1f, CanonicalKey.Kp7)); x += 1f;
        list.Add(Key("Kp8", "8", "↑", x, y, 1f, 1f, CanonicalKey.Kp8)); x += 1f;
        list.Add(Key("Kp9", "9", "PgUp", x, y, 1f, 1f, CanonicalKey.Kp9)); x += 1f;
        list.Add(Key("KpAdd", "+", "", x, y, 1f, 2f, CanonicalKey.KpAdd));

        // Row 3: Home row (Y = 3.5)
        y = 3.5f;
        x = 0f;
        list.Add(Key("CapsLock", "Caps", "", x, y, 1.75f, 1f, CanonicalKey.CapsLock)); x += 1.75f;
        (string Id, string Main, string Alt, CanonicalKey KeyCode)[] row3 =
        {
            ("A", "A", "", CanonicalKey.A),
            ("S", "S", "", CanonicalKey.S),
            ("D", "D", "", CanonicalKey.D),
            ("F", "F", "", CanonicalKey.F),
            ("G", "G", "", CanonicalKey.G),
            ("H", "H", "", CanonicalKey.H),
            ("J", "J", "", CanonicalKey.J),
            ("K", "K", "", CanonicalKey.K),
            ("L", "L", "", CanonicalKey.L),
            ("Semicolon", ";", ":", CanonicalKey.Semicolon),
            ("Apostrophe", "'", "\"", CanonicalKey.Apostrophe)
        };
        foreach (var k in row3)
        {
            list.Add(Key(k.Id, k.Main, k.Alt, x, y, 1f, 1f, k.KeyCode));
            x += 1f;
        }
        list.Add(Key("Enter", "Enter", "", x, y, 2.25f, 1f, CanonicalKey.Enter)); x += 2.25f;
        x += 3.5f;
        list.Add(Key("Kp4", "4", "←", x, y, 1f, 1f, CanonicalKey.Kp4)); x += 1f;
        list.Add(Key("Kp5", "5", "", x, y, 1f, 1f, CanonicalKey.Kp5)); x += 1f;
        list.Add(Key("Kp6", "6", "→", x, y, 1f, 1f, CanonicalKey.Kp6));

        // Row 4: Shift row (Y = 4.5)
        y = 4.5f;
        x = 0f;
        list.Add(Key("LShift", "Shift", "", x, y, 2.25f, 1f, CanonicalKey.Shift, primaryVisual: true)); x += 2.25f;
        (string Id, string Main, string Alt, CanonicalKey KeyCode)[] row4 =
        {
            ("Z", "Z", "", CanonicalKey.Z),
            ("X", "X", "", CanonicalKey.X),
            ("C", "C", "", CanonicalKey.C),
            ("V", "V", "", CanonicalKey.V),
            ("B", "B", "", CanonicalKey.B),
            ("N", "N", "", CanonicalKey.N),
            ("M", "M", "", CanonicalKey.M),
            ("Comma", ",", "<", CanonicalKey.Comma),
            ("Period", ".", ">", CanonicalKey.Period),
            ("Slash", "/", "?", CanonicalKey.Slash)
        };
        foreach (var k in row4)
        {
            list.Add(Key(k.Id, k.Main, k.Alt, x, y, 1f, 1f, k.KeyCode));
            x += 1f;
        }
        list.Add(Key("RShift", "Shift", "", x, y, 2.75f, 1f, CanonicalKey.Shift, primaryVisual: false)); x += 2.75f;
        x += 1.25f;
        list.Add(Key("Up", "↑", "", x, y, 1f, 1f, CanonicalKey.Up)); x += 1f;
        x += 1.25f;
        list.Add(Key("Kp1", "1", "End", x, y, 1f, 1f, CanonicalKey.Kp1)); x += 1f;
        list.Add(Key("Kp2", "2", "↓", x, y, 1f, 1f, CanonicalKey.Kp2)); x += 1f;
        list.Add(Key("Kp3", "3", "PgDn", x, y, 1f, 1f, CanonicalKey.Kp3)); x += 1f;
        list.Add(Key("KpEnter", "Ent", "", x, y, 1f, 2f, CanonicalKey.KpEnter));

        // Row 5: Bottom row (Y = 5.5)
        y = 5.5f;
        x = 0f;
        list.Add(Key("LCtrl", "Ctrl", "", x, y, 1.25f, 1f, CanonicalKey.Ctrl, primaryVisual: true)); x += 1.25f;
        list.Add(Key("LWin", "", "", x, y, 1.25f, 1f, CanonicalKey.None, bindable: false)); x += 1.25f;
        list.Add(Key("LAlt", "Alt", "", x, y, 1.25f, 1f, CanonicalKey.Alt, primaryVisual: true)); x += 1.25f;
        list.Add(Key("Space", "Spacebar", "", x, y, 6.25f, 1f, CanonicalKey.Space)); x += 6.25f;
        list.Add(Key("RAlt", "Alt", "", x, y, 1.25f, 1f, CanonicalKey.Alt, primaryVisual: false)); x += 1.25f;
        list.Add(Key("RWin", "", "", x, y, 1.25f, 1f, CanonicalKey.None, bindable: false)); x += 1.25f;
        list.Add(Key("Menu", "", "", x, y, 1.25f, 1f, CanonicalKey.None, bindable: false)); x += 1.25f;
        list.Add(Key("RCtrl", "Ctrl", "", x, y, 1.25f, 1f, CanonicalKey.Ctrl, primaryVisual: false)); x += 1.25f;
        x += 0.25f;
        list.Add(Key("Left", "←", "", x, y, 1f, 1f, CanonicalKey.Left)); x += 1f;
        list.Add(Key("Down", "↓", "", x, y, 1f, 1f, CanonicalKey.Down)); x += 1f;
        list.Add(Key("Right", "→", "", x, y, 1f, 1f, CanonicalKey.Right)); x += 1f;
        x += 0.25f;
        list.Add(Key("Kp0", "0", "Ins", x, y, 2f, 1f, CanonicalKey.Kp0)); x += 2f;
        list.Add(Key("KpPeriod", ".", "Del", x, y, 1f, 1f, CanonicalKey.KpPeriod));

        return list.ToArray();
    }

    private static KeyCapDef[] BuildMouseButtons() =>
        new[]
        {
            new KeyCapDef("MouseLeft", "LMB", "", 24.35f, 1.5f, 1.15f, 2.0f,
                InputBindingCode.FromMouse(CanonicalMouseButton.Left), KeyCluster.Mouse),
            new KeyCapDef("MouseMiddle", "M3", "", 25.55f, 2.15f, 0.60f, 0.80f,
                InputBindingCode.FromMouse(CanonicalMouseButton.Middle), KeyCluster.Mouse),
            new KeyCapDef("MouseRight", "RMB", "", 26.20f, 1.5f, 1.15f, 2.0f,
                InputBindingCode.FromMouse(CanonicalMouseButton.Right), KeyCluster.Mouse),
            new KeyCapDef("MouseForward", "M4", "", 23.60f, 2.85f, 0.68f, 0.95f,
                InputBindingCode.FromMouse(CanonicalMouseButton.Forward), KeyCluster.Mouse),
            new KeyCapDef("MouseBack", "M5", "", 23.60f, 3.90f, 0.68f, 0.95f,
                InputBindingCode.FromMouse(CanonicalMouseButton.Back), KeyCluster.Mouse)
        };

    private static KeyCapDef[] BuildMouseWheelButtons() =>
        new[]
        {
            new KeyCapDef("MouseWheelUp", "W+", "", 25.55f, 1.50f, 0.60f, 0.58f,
                InputBindingCode.FromWheel(CanonicalMouseWheel.Up), KeyCluster.Mouse),
            new KeyCapDef("MouseWheelDown", "W-", "", 25.55f, 3.02f, 0.60f, 0.58f,
                InputBindingCode.FromWheel(CanonicalMouseWheel.Down), KeyCluster.Mouse)
        };

    private static KeyCapDef[] BuildAllButtons()
    {
        var all = new KeyCapDef[KeyboardKeys.Count + MouseButtons.Count + MouseWheelButtons.Count];
        int idx = 0;
        for (int i = 0; i < KeyboardKeys.Count; i++) all[idx++] = KeyboardKeys[i];
        for (int i = 0; i < MouseButtons.Count; i++) all[idx++] = MouseButtons[i];
        for (int i = 0; i < MouseWheelButtons.Count; i++) all[idx++] = MouseWheelButtons[i];
        return all;
    }
}
