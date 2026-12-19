using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustToDust.Client;

public enum ControlsInputMode
{
    KeyboardMouse = 0,
    Gamepad = 1
}

public enum InputActionCategory
{
    Movement = 0,
    Weapons = 1,
    Targeting = 2,
    System = 3
}

[Flags]
public enum InputConflictScope
{
    None = 0,
    VtolAirborne = 1 << 0,
    GroundBrake = 1 << 1,
    Global = VtolAirborne | GroundBrake
}

public enum InputDeviceKind
{
    None = 0,
    Key = 1,
    MouseButton = 2,
    MouseWheel = 3,
    GamepadButton = 4,
    GamepadAxis = 5
}

[Flags]
public enum InputModifiers
{
    None = 0,
    Shift = 1 << 0,
    Ctrl = 1 << 1,
    Alt = 1 << 2
}

public enum CanonicalKey
{
    None = 0,
    A, B, C, D, E, F, G, H, I, J, K, L, M,
    N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    Escape,
    Tab,
    CapsLock,
    Enter,
    Space,
    Backspace,
    Insert,
    Delete,
    Home,
    End,
    PageUp,
    PageDown,
    Up,
    Down,
    Left,
    Right,
    Grave,
    Minus,
    Equal,
    LeftBracket,
    RightBracket,
    Backslash,
    Semicolon,
    Apostrophe,
    Comma,
    Period,
    Slash,
    Shift,
    Ctrl,
    Alt,
    Kp0, Kp1, Kp2, Kp3, Kp4, Kp5, Kp6, Kp7, Kp8, Kp9,
    KpDivide,
    KpMultiply,
    KpMinus,
    KpAdd,
    KpEnter,
    KpPeriod
}

public enum CanonicalMouseButton
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 3,
    Forward = 4,
    Back = 5
}

public enum CanonicalMouseWheel
{
    None = 0,
    Up = 1,
    Down = 2
}

public enum CanonicalGamepadButton
{
    None = 0,
    A = 1,
    B = 2,
    X = 3,
    Y = 4,
    LeftBumper = 5,
    RightBumper = 6,
    Back = 7,
    Start = 8,
    LeftStick = 9,
    RightStick = 10,
    DpadUp = 11,
    DpadDown = 12,
    DpadLeft = 13,
    DpadRight = 14
}

public enum CanonicalGamepadAxis
{
    None = 0,
    TriggerLeft = 1,
    TriggerRight = 2,
    LeftStickUp = 3,
    LeftStickDown = 4,
    LeftStickLeft = 5,
    LeftStickRight = 6,
    RightStickUp = 7,
    RightStickDown = 8,
    RightStickLeft = 9,
    RightStickRight = 10
}

public enum InputActionId
{
    MoveForward = 0,
    MoveBack = 1,
    SteerLeft = 2,
    SteerRight = 3,
    VtolAscend = 4,
    VtolDescend = 5,
    Brake = 6,

    FireGroup1 = 7,
    FireGroup2 = 8,
    FireGroup3 = 9,
    FireGroup4 = 10,
    FireGroup5 = 11,
    FireGroup6 = 12,
    AlphaStrike = 13,
    Interact = 14,

    TargetReticle = 15,
    TargetNearest = 16,
    TargetNext = 17,
    TargetPrev = 18,
    ClearTarget = 19,

    ToggleGarage = 20,
    ToggleMap = 21,
    NetworkOverlay = 22,
    CameraZoomIn = 23,
    CameraZoomOut = 24,
    FullscreenToggle = 25,
    NewMatch = 26,
    ToggleSettings = 27,
    OpticalZoom = 28,
    UseRepairPatch = 29,
    UseNanokit = 30
}

public readonly record struct InputBindingCode(
    InputDeviceKind Kind,
    int Code,
    InputModifiers Modifiers = InputModifiers.None)
{
    public static readonly InputBindingCode None = default;

    public bool IsEmpty => Kind == InputDeviceKind.None || Code == 0;
    public bool IsGamepad => Kind is InputDeviceKind.GamepadButton or InputDeviceKind.GamepadAxis;

    public static InputBindingCode FromKey(CanonicalKey key, InputModifiers modifiers = InputModifiers.None) =>
        key == CanonicalKey.None ? None : new InputBindingCode(InputDeviceKind.Key, (int)key, modifiers);

    public static InputBindingCode FromMouse(CanonicalMouseButton button, InputModifiers modifiers = InputModifiers.None) =>
        button == CanonicalMouseButton.None ? None : new InputBindingCode(InputDeviceKind.MouseButton, (int)button, modifiers);

    public static InputBindingCode FromWheel(CanonicalMouseWheel wheel, InputModifiers modifiers = InputModifiers.None) =>
        wheel == CanonicalMouseWheel.None ? None : new InputBindingCode(InputDeviceKind.MouseWheel, (int)wheel, modifiers);

    public static InputBindingCode FromGamepadButton(CanonicalGamepadButton button) =>
        button == CanonicalGamepadButton.None ? None : new InputBindingCode(InputDeviceKind.GamepadButton, (int)button, InputModifiers.None);

    public static InputBindingCode FromGamepadAxis(CanonicalGamepadAxis axis) =>
        axis == CanonicalGamepadAxis.None ? None : new InputBindingCode(InputDeviceKind.GamepadAxis, (int)axis, InputModifiers.None);

    /// <summary>
    /// Base binding ignoring modifier chords, used to highlight physical keys on the ANSI-104 diagram.
    /// </summary>
    public InputBindingCode BaseCode => IsEmpty ? None : new InputBindingCode(Kind, Code, InputModifiers.None);

    public string Serialize()
    {
        if (IsEmpty)
        {
            return string.Empty;
        }

        string core = Kind switch
        {
            InputDeviceKind.Key when Enum.IsDefined((CanonicalKey)Code) => $"Key:{FormatSerializedKey((CanonicalKey)Code)}",
            InputDeviceKind.MouseButton when Enum.IsDefined((CanonicalMouseButton)Code) => $"Mouse:{(CanonicalMouseButton)Code}",
            InputDeviceKind.MouseWheel when Enum.IsDefined((CanonicalMouseWheel)Code) => $"Mouse:Wheel{(CanonicalMouseWheel)Code}",
            InputDeviceKind.GamepadButton when Enum.IsDefined((CanonicalGamepadButton)Code) => $"Gamepad:{(CanonicalGamepadButton)Code}",
            InputDeviceKind.GamepadAxis when Enum.IsDefined((CanonicalGamepadAxis)Code) => $"GamepadAxis:{(CanonicalGamepadAxis)Code}",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(core))
        {
            return string.Empty;
        }

        string prefix = string.Empty;
        if ((Modifiers & InputModifiers.Ctrl) != 0) prefix += "Ctrl+";
        if ((Modifiers & InputModifiers.Alt) != 0) prefix += "Alt+";
        if ((Modifiers & InputModifiers.Shift) != 0) prefix += "Shift+";
        return prefix + core;
    }

    public static bool TryParse(string? raw, out InputBindingCode result)
    {
        result = None;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        string s = raw.Trim();
        InputModifiers mods = InputModifiers.None;
        while (true)
        {
            int plusIdx = s.IndexOf('+');
            if (plusIdx <= 0) break;
            string modToken = s.Substring(0, plusIdx).Trim();
            if (modToken.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                modToken.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                mods |= InputModifiers.Ctrl;
                s = s[(plusIdx + 1)..];
            }
            else if (modToken.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                mods |= InputModifiers.Alt;
                s = s[(plusIdx + 1)..];
            }
            else if (modToken.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                mods |= InputModifiers.Shift;
                s = s[(plusIdx + 1)..];
            }
            else
            {
                return false;
            }
        }

        int colonIdx = s.IndexOf(':');
        if (colonIdx <= 0 || colonIdx >= s.Length - 1)
        {
            return false;
        }

        string kindToken = s.Substring(0, colonIdx).Trim();
        string valToken = s[(colonIdx + 1)..].Trim();

        if (kindToken.Equals("Key", StringComparison.OrdinalIgnoreCase))
        {
            if (valToken.Length == 1 && valToken[0] is >= '0' and <= '9')
            {
                valToken = "D" + valToken;
            }
            if (Enum.TryParse<CanonicalKey>(valToken, ignoreCase: true, out var key) && key != CanonicalKey.None)
            {
                result = FromKey(key, mods);
                return true;
            }
            return false;
        }

        if (kindToken.Equals("Mouse", StringComparison.OrdinalIgnoreCase))
        {
            if (valToken.Equals("WheelUp", StringComparison.OrdinalIgnoreCase))
            {
                result = FromWheel(CanonicalMouseWheel.Up, mods);
                return true;
            }
            if (valToken.Equals("WheelDown", StringComparison.OrdinalIgnoreCase))
            {
                result = FromWheel(CanonicalMouseWheel.Down, mods);
                return true;
            }
            if (Enum.TryParse<CanonicalMouseButton>(valToken, ignoreCase: true, out var btn) && btn != CanonicalMouseButton.None)
            {
                result = FromMouse(btn, mods);
                return true;
            }
            return false;
        }

        if (kindToken.Equals("Gamepad", StringComparison.OrdinalIgnoreCase) ||
            kindToken.Equals("JoyButton", StringComparison.OrdinalIgnoreCase))
        {
            if (Enum.TryParse<CanonicalGamepadButton>(valToken, ignoreCase: true, out var gbtn) && gbtn != CanonicalGamepadButton.None)
            {
                result = FromGamepadButton(gbtn);
                return true;
            }
            return false;
        }

        if (kindToken.Equals("GamepadAxis", StringComparison.OrdinalIgnoreCase) ||
            kindToken.Equals("JoyAxis", StringComparison.OrdinalIgnoreCase))
        {
            if (Enum.TryParse<CanonicalGamepadAxis>(valToken, ignoreCase: true, out var gaxis) && gaxis != CanonicalGamepadAxis.None)
            {
                result = FromGamepadAxis(gaxis);
                return true;
            }
            return false;
        }

        return false;
    }

    public string ToShortDisplayString()
    {
        if (IsEmpty)
        {
            return "---";
        }

        string core = Kind switch
        {
            InputDeviceKind.MouseButton => (CanonicalMouseButton)Code switch
            {
                CanonicalMouseButton.Left => "LMB",
                CanonicalMouseButton.Right => "RMB",
                CanonicalMouseButton.Middle => "MMB",
                CanonicalMouseButton.Forward => "MB4",
                CanonicalMouseButton.Back => "MB5",
                _ => "MB?"
            },
            InputDeviceKind.MouseWheel => (CanonicalMouseWheel)Code switch
            {
                CanonicalMouseWheel.Up => "WHL+",
                CanonicalMouseWheel.Down => "WHL-",
                _ => "WHL"
            },
            InputDeviceKind.Key => FormatShortKey((CanonicalKey)Code),
            InputDeviceKind.GamepadButton => FormatShortGamepadButton((CanonicalGamepadButton)Code),
            InputDeviceKind.GamepadAxis => FormatShortGamepadAxis((CanonicalGamepadAxis)Code),
            _ => "---"
        };

        if (Modifiers == InputModifiers.None)
        {
            return core;
        }

        string prefix = string.Empty;
        if ((Modifiers & InputModifiers.Ctrl) != 0) prefix += "CTRL+";
        if ((Modifiers & InputModifiers.Alt) != 0) prefix += "ALT+";
        if ((Modifiers & InputModifiers.Shift) != 0) prefix += "SHF+";
        return prefix + core;
    }

    private static string FormatSerializedKey(CanonicalKey key) => key switch
    {
        >= CanonicalKey.D0 and <= CanonicalKey.D9 => ((int)(key - CanonicalKey.D0)).ToString(CultureInfo.InvariantCulture),
        _ => key.ToString()
    };

    private static string FormatShortKey(CanonicalKey key) => key switch
    {
        >= CanonicalKey.A and <= CanonicalKey.Z => key.ToString(),
        >= CanonicalKey.D0 and <= CanonicalKey.D9 => ((int)(key - CanonicalKey.D0)).ToString(CultureInfo.InvariantCulture),
        >= CanonicalKey.F1 and <= CanonicalKey.F12 => key.ToString(),
        CanonicalKey.Escape => "ESC",
        CanonicalKey.Tab => "TAB",
        CanonicalKey.CapsLock => "CAPS",
        CanonicalKey.Enter => "RET",
        CanonicalKey.Space => "SPC",
        CanonicalKey.Backspace => "BKSP",
        CanonicalKey.Insert => "INS",
        CanonicalKey.Delete => "DEL",
        CanonicalKey.Home => "HOME",
        CanonicalKey.End => "END",
        CanonicalKey.PageUp => "PGUP",
        CanonicalKey.PageDown => "PGDN",
        CanonicalKey.Up => "UP",
        CanonicalKey.Down => "DOWN",
        CanonicalKey.Left => "LEFT",
        CanonicalKey.Right => "RIGHT",
        CanonicalKey.Grave => "`",
        CanonicalKey.Minus => "-",
        CanonicalKey.Equal => "=",
        CanonicalKey.LeftBracket => "[",
        CanonicalKey.RightBracket => "]",
        CanonicalKey.Backslash => "\\",
        CanonicalKey.Semicolon => ";",
        CanonicalKey.Apostrophe => "'",
        CanonicalKey.Comma => ",",
        CanonicalKey.Period => ".",
        CanonicalKey.Slash => "/",
        CanonicalKey.Shift => "SHIFT",
        CanonicalKey.Ctrl => "CTRL",
        CanonicalKey.Alt => "ALT",
        >= CanonicalKey.Kp0 and <= CanonicalKey.Kp9 => "KP" + (int)(key - CanonicalKey.Kp0),
        CanonicalKey.KpDivide => "KP/",
        CanonicalKey.KpMultiply => "KP*",
        CanonicalKey.KpMinus => "KP-",
        CanonicalKey.KpAdd => "KP+",
        CanonicalKey.KpEnter => "KPRET",
        CanonicalKey.KpPeriod => "KP.",
        _ => "?"
    };

    private static string FormatShortGamepadButton(CanonicalGamepadButton btn) => btn switch
    {
        CanonicalGamepadButton.A => "GP A",
        CanonicalGamepadButton.B => "GP B",
        CanonicalGamepadButton.X => "GP X",
        CanonicalGamepadButton.Y => "GP Y",
        CanonicalGamepadButton.LeftBumper => "GP LB",
        CanonicalGamepadButton.RightBumper => "GP RB",
        CanonicalGamepadButton.Back => "GP BACK",
        CanonicalGamepadButton.Start => "GP START",
        CanonicalGamepadButton.LeftStick => "GP L3",
        CanonicalGamepadButton.RightStick => "GP R3",
        CanonicalGamepadButton.DpadUp => "GP D-UP",
        CanonicalGamepadButton.DpadDown => "GP D-DN",
        CanonicalGamepadButton.DpadLeft => "GP D-LT",
        CanonicalGamepadButton.DpadRight => "GP D-RT",
        _ => "GP ?"
    };

    private static string FormatShortGamepadAxis(CanonicalGamepadAxis axis) => axis switch
    {
        CanonicalGamepadAxis.TriggerLeft => "GP LT",
        CanonicalGamepadAxis.TriggerRight => "GP RT",
        CanonicalGamepadAxis.LeftStickUp => "GP LS-U",
        CanonicalGamepadAxis.LeftStickDown => "GP LS-D",
        CanonicalGamepadAxis.LeftStickLeft => "GP LS-L",
        CanonicalGamepadAxis.LeftStickRight => "GP LS-R",
        CanonicalGamepadAxis.RightStickUp => "GP RS-U",
        CanonicalGamepadAxis.RightStickDown => "GP RS-D",
        CanonicalGamepadAxis.RightStickLeft => "GP RS-L",
        CanonicalGamepadAxis.RightStickRight => "GP RS-R",
        _ => "GP AX"
    };

    public override string ToString() => ToShortDisplayString();
}

public sealed record InputActionDescriptor(
    InputActionId Id,
    string DisplayName,
    string ShortName,
    InputActionCategory Category,
    InputConflictScope ConflictScope,
    bool IsRebindable,
    InputBindingCode DefaultPrimary,
    InputBindingCode DefaultSecondary,
    InputBindingCode DefaultGamepad = default);

public static class InputActionCatalog
{
    private static readonly InputActionDescriptor[] Descriptors =
    {
        // Movement
        new(InputActionId.MoveForward, "Move Forward", "FORWARD", InputActionCategory.Movement, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.W), InputBindingCode.FromKey(CanonicalKey.Up),
            InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.LeftStickUp)),
        new(InputActionId.MoveBack, "Move Back", "BACK", InputActionCategory.Movement, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.S), InputBindingCode.FromKey(CanonicalKey.Down),
            InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.LeftStickDown)),
        new(InputActionId.SteerLeft, "Steer Left", "LEFT", InputActionCategory.Movement, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.A), InputBindingCode.FromKey(CanonicalKey.Left),
            InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.LeftStickLeft)),
        new(InputActionId.SteerRight, "Steer Right", "RIGHT", InputActionCategory.Movement, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.D), InputBindingCode.FromKey(CanonicalKey.Right),
            InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.LeftStickRight)),
        new(InputActionId.VtolAscend, "Climb / VTOL Ascend", "SCRAMBLE / UP", InputActionCategory.Movement, InputConflictScope.VtolAirborne, true,
            InputBindingCode.FromKey(CanonicalKey.Space), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.A)),
        new(InputActionId.VtolDescend, "VTOL Descend", "VTOL DN", InputActionCategory.Movement, InputConflictScope.VtolAirborne, true,
            InputBindingCode.FromKey(CanonicalKey.C), InputBindingCode.FromKey(CanonicalKey.Ctrl),
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.B)),
        new(InputActionId.Brake, "Brake", "BRAKE", InputActionCategory.Movement, InputConflictScope.GroundBrake, true,
            InputBindingCode.FromKey(CanonicalKey.Space), InputBindingCode.FromKey(CanonicalKey.Shift),
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.LeftBumper)),

        // Weapons (Fork #1 Option A: Aetheria / MWO multi-trigger)
        new(InputActionId.FireGroup1, "Fire Group 1", "FIRE G1", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromMouse(CanonicalMouseButton.Left), InputBindingCode.None,
            InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.TriggerRight)),
        new(InputActionId.FireGroup2, "Fire Group 2", "FIRE G2", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromMouse(CanonicalMouseButton.Right), InputBindingCode.None,
            InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.TriggerLeft)),
        new(InputActionId.FireGroup3, "Fire Group 3", "FIRE G3", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromMouse(CanonicalMouseButton.Middle), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.RightBumper)),
        new(InputActionId.FireGroup4, "Fire Group 4", "FIRE G4", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.D4), InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.FireGroup5, "Fire Group 5", "FIRE G5", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.D5), InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.FireGroup6, "Fire Group 6", "FIRE G6", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.D6), InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.AlphaStrike, "Alpha Fire", "ALPHA", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.G), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Back)),
        new(InputActionId.Interact, "Bolt / Loot / Swap", "INTERACT", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.E), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.X)),

        // Targeting
        new(InputActionId.TargetReticle, "Target Reticle", "TGT AIM", InputActionCategory.Targeting, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.T), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.RightStick)),
        new(InputActionId.TargetNearest, "Target Nearest", "TGT NEAR", InputActionCategory.Targeting, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.R), InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.TargetNext, "Target Next", "TGT NEXT", InputActionCategory.Targeting, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.X), InputBindingCode.FromMouse(CanonicalMouseButton.Forward),
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadRight)),
        new(InputActionId.TargetPrev, "Target Previous", "TGT PREV", InputActionCategory.Targeting, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.Z), InputBindingCode.FromMouse(CanonicalMouseButton.Back),
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadLeft)),
        new(InputActionId.ClearTarget, "Clear Target", "CLR TGT", InputActionCategory.Targeting, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.Backspace), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadDown)),

        // System
        new(InputActionId.ToggleGarage, "Garage / Inventory", "GARAGE", InputActionCategory.System, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.Tab), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Y)),
        new(InputActionId.ToggleMap, "Switch Map", "MAP", InputActionCategory.System, InputConflictScope.Global, true,
            InputBindingCode.None, InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.NetworkOverlay, "Network Overlay", "NET", InputActionCategory.System, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.F9), InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.CameraZoomIn, "Zoom In", "ZOOM IN", InputActionCategory.System, InputConflictScope.Global, true,
            InputBindingCode.FromWheel(CanonicalMouseWheel.Up), InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.CameraZoomOut, "Zoom Out", "ZOOM OUT", InputActionCategory.System, InputConflictScope.Global, true,
            InputBindingCode.FromWheel(CanonicalMouseWheel.Down), InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.FullscreenToggle, "Fullscreen", "FULLSCR", InputActionCategory.System, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.F11), InputBindingCode.FromKey(CanonicalKey.Enter, InputModifiers.Alt),
            InputBindingCode.None),
        new(InputActionId.NewMatch, "New Match", "NEW MATCH", InputActionCategory.System, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.F5), InputBindingCode.None,
            InputBindingCode.None),
        new(InputActionId.ToggleSettings, "Menu / Back", "MENU", InputActionCategory.System, InputConflictScope.Global, false,
            InputBindingCode.FromKey(CanonicalKey.Escape), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Start)),
        new(InputActionId.OpticalZoom, "Optical Zoom", "OPT ZOOM", InputActionCategory.System, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.V), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.LeftStick)),
        new(InputActionId.UseRepairPatch, "Quick Heal (Patch)", "PATCH", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.Q), InputBindingCode.None,
            InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadUp)),
        new(InputActionId.UseNanokit, "Long Heal (Nanokit)", "NANOKIT", InputActionCategory.Weapons, InputConflictScope.Global, true,
            InputBindingCode.FromKey(CanonicalKey.H), InputBindingCode.None,
            InputBindingCode.None)
    };

    private static readonly Dictionary<InputActionId, InputActionDescriptor> ById = BuildLookup();

    public static IReadOnlyList<InputActionDescriptor> All => Descriptors;

    public static InputActionDescriptor Get(InputActionId id)
    {
        if (ById.TryGetValue(id, out var desc))
        {
            return desc;
        }
        throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown InputActionId");
    }

    public static bool TryGet(InputActionId id, out InputActionDescriptor desc) =>
        ById.TryGetValue(id, out desc!);

    private static Dictionary<InputActionId, InputActionDescriptor> BuildLookup()
    {
        var map = new Dictionary<InputActionId, InputActionDescriptor>(Descriptors.Length);
        for (int i = 0; i < Descriptors.Length; i++)
        {
            map[Descriptors[i].Id] = Descriptors[i];
        }
        return map;
    }
}

public readonly record struct InputConflictDisplacement(
    InputActionId DisplacedAction,
    int DisplacedSlot,
    InputBindingCode DisplacedCode);

public readonly record struct InputConflictResolution(
    bool Applied,
    bool RejectedReserved,
    string StatusMessage,
    InputConflictDisplacement? Displaced);

public sealed record InputBindingsData
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; } = InputBindings.CurrentSchemaVersion;

    [JsonPropertyName("actions")]
    public Dictionary<string, string[]> Actions { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Single persisted authority for player input bindings (<c>user://input_bindings.json</c>).
/// Pure .NET so unit tests and future UI backends share the exact same schema, conflict resolution, and defaults.
/// </summary>
public sealed class InputBindings
{
    public const string DefaultFileName = "input_bindings.json";
    public const int CurrentSchemaVersion = 1;
    public const int SlotPrimary = 0;
    public const int SlotSecondary = 1;
    public const int SlotGamepad = 2;
    public const int SlotCount = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string? _storagePath;
    private readonly InputBindingCode[,] _slots;

    public InputBindings(string? storagePath = null)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : storagePath;
        _slots = new InputBindingCode[InputActionCatalog.All.Count, SlotCount];
        ResetFieldsToDefaults();
    }

    public string? StoragePath => _storagePath;

    public event Action<InputBindings>? Changed;

    public InputBindingCode GetSlot(InputActionId action, int slot)
    {
        if (slot is < 0 or >= SlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "Slot must be 0 (Primary), 1 (Secondary), or 2 (Gamepad).");
        }
        return _slots[(int)action, slot];
    }

    public InputBindingCode GetPrimary(InputActionId action) => GetSlot(action, SlotPrimary);
    public InputBindingCode GetSecondary(InputActionId action) => GetSlot(action, SlotSecondary);
    public InputBindingCode GetGamepad(InputActionId action) => GetSlot(action, SlotGamepad);

    public bool HasAnyBinding(InputActionId action) =>
        !GetPrimary(action).IsEmpty || !GetSecondary(action).IsEmpty;

    public bool HasGamepadBinding(InputActionId action) =>
        !GetGamepad(action).IsEmpty;

    public string FormatGamepadLabel(InputActionId action)
    {
        var g = GetGamepad(action);
        return g.IsEmpty ? "---" : g.ToShortDisplayString();
    }

    public string FormatShortLabel(InputActionId action)
    {
        var p = GetPrimary(action);
        if (!p.IsEmpty) return p.ToShortDisplayString();
        var s = GetSecondary(action);
        if (!s.IsEmpty) return s.ToShortDisplayString();
        return "---";
    }

    public string FormatDualLabel(InputActionId action)
    {
        var p = GetPrimary(action);
        var s = GetSecondary(action);
        if (!p.IsEmpty && !s.IsEmpty)
        {
            return $"{p.ToShortDisplayString()}/{s.ToShortDisplayString()}";
        }
        return FormatShortLabel(action);
    }

    public static bool IsReservedSystemCode(InputBindingCode code) =>
        (code.Kind == InputDeviceKind.Key && (CanonicalKey)code.Code == CanonicalKey.Escape) ||
        (code.Kind == InputDeviceKind.GamepadButton && (CanonicalGamepadButton)code.Code == CanonicalGamepadButton.Start);

    public void FindAllConflicts(
        InputBindingCode code,
        InputActionId? excludeAction,
        InputConflictScope scope,
        List<(InputActionId Action, int Slot)> dest)
    {
        dest.Clear();
        if (code.IsEmpty)
        {
            return;
        }

        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            var desc = all[i];
            if (excludeAction.HasValue && desc.Id == excludeAction.Value)
            {
                continue;
            }
            if ((desc.ConflictScope & scope) == 0)
            {
                continue;
            }
            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (_slots[i, slot] == code)
                {
                    dest.Add((desc.Id, slot));
                }
            }
        }
    }

    public (InputActionId Action, int Slot)? FindConflict(
        InputBindingCode code,
        InputActionId? excludeAction = null,
        InputConflictScope scope = InputConflictScope.Global,
        InputActionId? excludeAction2 = null)
    {
        if (code.IsEmpty)
        {
            return null;
        }

        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            var desc = all[i];
            if ((excludeAction.HasValue && desc.Id == excludeAction.Value) ||
                (excludeAction2.HasValue && desc.Id == excludeAction2.Value))
            {
                continue;
            }
            if ((desc.ConflictScope & scope) == 0)
            {
                continue;
            }
            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (_slots[i, slot] == code)
                {
                    return (desc.Id, slot);
                }
            }
        }
        return null;
    }

    public void FindMatchesForBaseCode(InputBindingCode baseCode, List<(InputActionId Action, int Slot, InputBindingCode FullCode)> results)
    {
        results.Clear();
        if (baseCode.IsEmpty)
        {
            return;
        }

        var targetBase = baseCode.BaseCode;
        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            for (int slot = 0; slot < 2; slot++)
            {
                var cur = _slots[i, slot];
                if (!cur.IsEmpty && cur.BaseCode == targetBase)
                {
                    results.Add((all[i].Id, slot, cur));
                }
            }
        }
    }

    public bool TryRebind(
        InputActionId action,
        int slot,
        InputBindingCode code,
        out InputConflictResolution resolution,
        bool swapOnConflict = false,
        bool persist = true)
    {
        if (slot is < 0 or >= SlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "Slot must be 0 (Primary), 1 (Secondary), or 2 (Gamepad).");
        }

        var desc = InputActionCatalog.Get(action);
        if (!desc.IsRebindable)
        {
            resolution = new InputConflictResolution(
                Applied: false,
                RejectedReserved: true,
                StatusMessage: $"{desc.DisplayName} is reserved and cannot be rebound.",
                Displaced: null);
            return false;
        }

        if (code.IsEmpty)
        {
            bool unbound = Unbind(action, slot, persist);
            resolution = new InputConflictResolution(
                Applied: unbound,
                RejectedReserved: false,
                StatusMessage: unbound ? $"Unbound {desc.DisplayName} ({SlotName(slot)})" : $"{desc.DisplayName} ({SlotName(slot)}) already unbound",
                Displaced: null);
            return unbound;
        }

        if (IsReservedSystemCode(code))
        {
            resolution = new InputConflictResolution(
                Applied: false,
                RejectedReserved: true,
                StatusMessage: $"{code.ToShortDisplayString()} is reserved for system navigation.",
                Displaced: null);
            return false;
        }

        int actionIdx = (int)action;
        int otherSlot = slot == SlotPrimary ? SlotSecondary : SlotPrimary;
        var previousCode = _slots[actionIdx, slot];

        if (previousCode == code)
        {
            resolution = new InputConflictResolution(
                Applied: true,
                RejectedReserved: false,
                StatusMessage: $"{desc.DisplayName} already bound to {code.ToShortDisplayString()}.",
                Displaced: null);
            return true;
        }

        // Check ALL conflicting actions across overlapping scopes (e.g. Global vs both VtolAirborne & GroundBrake)
        InputConflictDisplacement? displaced = null;
        int extraCleared = 0;
        var conflicts = new List<(InputActionId Action, int Slot)>(4);
        FindAllConflicts(code, excludeAction: action, scope: desc.ConflictScope, conflicts);

        for (int c = 0; c < conflicts.Count; c++)
        {
            var otherDesc = InputActionCatalog.Get(conflicts[c].Action);
            if (!otherDesc.IsRebindable)
            {
                resolution = new InputConflictResolution(
                    Applied: false,
                    RejectedReserved: true,
                    StatusMessage: $"{code.ToShortDisplayString()} is reserved by {otherDesc.DisplayName}.",
                    Displaced: null);
                return false;
            }
        }

        bool swapped = false;
        if (conflicts.Count > 0)
        {
            var (firstId, firstSlot) = conflicts[0];
            var firstDesc = InputActionCatalog.Get(firstId);
            if (swapOnConflict && !previousCode.IsEmpty &&
                FindConflict(previousCode, excludeAction: firstId, scope: firstDesc.ConflictScope, excludeAction2: action) is null)
            {
                _slots[(int)firstId, firstSlot] = previousCode;
                swapped = true;
            }
            else
            {
                _slots[(int)firstId, firstSlot] = InputBindingCode.None;
            }
            displaced = new InputConflictDisplacement(firstId, firstSlot, code);

            for (int c = 1; c < conflicts.Count; c++)
            {
                var (extraId, extraSlot) = conflicts[c];
                _slots[(int)extraId, extraSlot] = InputBindingCode.None;
                extraCleared++;
            }
        }

        // Deduplicate within the same action (moving between Primary/Secondary)
        if (slot is SlotPrimary or SlotSecondary && _slots[actionIdx, otherSlot] == code)
        {
            _slots[actionIdx, otherSlot] = InputBindingCode.None;
        }

        _slots[actionIdx, slot] = code;

        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);

        string msg;
        if (displaced is { } d)
        {
            string extraNote = extraCleared > 0 ? $" (+{extraCleared} cleared)" : string.Empty;
            msg = swapped
                ? $"{code.ToShortDisplayString()} swapped between {InputActionCatalog.Get(d.DisplacedAction).DisplayName} and {desc.DisplayName}{extraNote}"
                : $"{code.ToShortDisplayString()} moved from {InputActionCatalog.Get(d.DisplacedAction).DisplayName} -> {desc.DisplayName}{extraNote}";
        }
        else
        {
            msg = $"{desc.DisplayName} bound to {code.ToShortDisplayString()}";
        }

        resolution = new InputConflictResolution(
            Applied: true,
            RejectedReserved: false,
            StatusMessage: msg,
            Displaced: displaced);
        return true;
    }

    public bool Unbind(InputActionId action, int slot, bool persist = true)
    {
        if (slot is < 0 or >= SlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "Slot must be 0, 1, or 2.");
        }

        var desc = InputActionCatalog.Get(action);
        if (!desc.IsRebindable)
        {
            return false;
        }

        int idx = (int)action;
        if (_slots[idx, slot].IsEmpty)
        {
            return false;
        }

        _slots[idx, slot] = InputBindingCode.None;
        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);
        return true;
    }

    public bool UnbindAllSlots(InputActionId action, bool persist = true)
    {
        var desc = InputActionCatalog.Get(action);
        if (!desc.IsRebindable)
        {
            return false;
        }

        int idx = (int)action;
        if (_slots[idx, 0].IsEmpty && _slots[idx, 1].IsEmpty && _slots[idx, SlotGamepad].IsEmpty)
        {
            return false;
        }

        _slots[idx, 0] = InputBindingCode.None;
        _slots[idx, 1] = InputBindingCode.None;
        _slots[idx, SlotGamepad] = InputBindingCode.None;
        if (persist)
        {
            Save();
        }
        Changed?.Invoke(this);
        return true;
    }

    public void ResetAction(InputActionId action, bool persist = true)
    {
        var desc = InputActionCatalog.Get(action);
        if (!desc.IsRebindable)
        {
            return;
        }

        int idx = (int)action;
        bool anyChange = _slots[idx, 0] != desc.DefaultPrimary
            || _slots[idx, 1] != desc.DefaultSecondary
            || _slots[idx, SlotGamepad] != desc.DefaultGamepad;

        // Displace any conflicting holders of the default codes
        ClearConflictingHolders(action, desc.ConflictScope, desc.DefaultPrimary);
        ClearConflictingHolders(action, desc.ConflictScope, desc.DefaultSecondary);
        ClearConflictingHolders(action, desc.ConflictScope, desc.DefaultGamepad);

        _slots[idx, 0] = desc.DefaultPrimary;
        _slots[idx, 1] = desc.DefaultSecondary;
        _slots[idx, SlotGamepad] = desc.DefaultGamepad;

        if (persist)
        {
            Save();
        }
        if (anyChange)
        {
            Changed?.Invoke(this);
        }
    }

    public void ResetAllToDefaults(bool persist = true)
    {
        bool changed = SnapshotEqualsDefaults() == false;
        ResetFieldsToDefaults();
        if (persist)
        {
            Save();
        }
        if (changed)
        {
            Changed?.Invoke(this);
        }
    }

    public InputBindingsData ToData()
    {
        var map = new Dictionary<string, string[]>(InputActionCatalog.All.Count, StringComparer.OrdinalIgnoreCase);
        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            var id = all[i].Id;
            map[id.ToString()] = new[]
            {
                _slots[i, 0].Serialize(),
                _slots[i, 1].Serialize(),
                _slots[i, SlotGamepad].Serialize()
            };
        }

        return new InputBindingsData
        {
            SchemaVersion = CurrentSchemaVersion,
            Actions = map
        };
    }

    public string ToJson() => JsonSerializer.Serialize(ToData(), JsonOptions);

    public static InputBindings Load(string? storagePath)
    {
        var bindings = new InputBindings(storagePath);
        if (string.IsNullOrWhiteSpace(storagePath))
        {
            return bindings;
        }

        try
        {
            if (File.Exists(storagePath))
            {
                string json = File.ReadAllText(storagePath);
                bindings.LoadFromJson(json);
            }
        }
        catch
        {
            bindings.ResetFieldsToDefaults();
        }

        return bindings;
    }

    public bool LoadFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            ResetFieldsToDefaults();
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<InputBindingsData>(json, JsonOptions);
            if (parsed is null || parsed.Actions is null)
            {
                ResetFieldsToDefaults();
                return false;
            }

            ResetFieldsToDefaults();

            var all = InputActionCatalog.All;
            var needsFallback = new bool[all.Count, SlotCount];

            // Pass 1: apply all valid, non-reserved JSON bindings and clear conflicts
            for (int i = 0; i < all.Count; i++)
            {
                var desc = all[i];
                if (!desc.IsRebindable)
                {
                    continue;
                }

                if (!parsed.Actions.TryGetValue(desc.Id.ToString(), out var rawSlots) || rawSlots is null)
                {
                    continue;
                }

                for (int slot = 0; slot < SlotCount; slot++)
                {
                    if (slot >= rawSlots.Length)
                    {
                        // Backward compatibility: legacy 2-slot keyboard-only JSON keeps default gamepad bindings.
                        if (slot != SlotGamepad)
                        {
                            _slots[i, slot] = InputBindingCode.None;
                        }
                        continue;
                    }

                    string raw = rawSlots[slot];
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        _slots[i, slot] = InputBindingCode.None;
                        continue;
                    }

                    if (InputBindingCode.TryParse(raw, out var parsedCode) && !IsReservedSystemCode(parsedCode))
                    {
                        ClearConflictingHolders(desc.Id, desc.ConflictScope, parsedCode);
                        _slots[i, slot] = parsedCode;
                    }
                    else
                    {
                        _slots[i, slot] = InputBindingCode.None;
                        needsFallback[i, slot] = true;
                    }
                }
            }

            // Pass 2: restore defaults on invalid/reserved slots only if unconflicted with valid loaded bindings
            for (int i = 0; i < all.Count; i++)
            {
                var desc = all[i];
                for (int slot = 0; slot < SlotCount; slot++)
                {
                    if (!needsFallback[i, slot])
                    {
                        continue;
                    }
                    var fallback = slot switch
                    {
                        SlotPrimary => desc.DefaultPrimary,
                        SlotSecondary => desc.DefaultSecondary,
                        _ => desc.DefaultGamepad
                    };
                    if (!fallback.IsEmpty &&
                        !IsReservedSystemCode(fallback) &&
                        FindConflict(fallback, excludeAction: desc.Id, scope: desc.ConflictScope) is null)
                    {
                        _slots[i, slot] = fallback;
                    }
                }
            }

            SanitizeAllSlots();
            return true;
        }
        catch
        {
            ResetFieldsToDefaults();
            return false;
        }
    }

    public bool Save()
    {
        if (string.IsNullOrWhiteSpace(_storagePath))
        {
            return false;
        }

        try
        {
            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = ToJson();
            string tempPath = _storagePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _storagePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SanitizeAllSlots()
    {
        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            var desc = all[i];
            if (!desc.IsRebindable)
            {
                _slots[i, 0] = desc.DefaultPrimary;
                _slots[i, 1] = desc.DefaultSecondary;
                _slots[i, SlotGamepad] = desc.DefaultGamepad;
                continue;
            }

            if (IsReservedSystemCode(_slots[i, 0])) _slots[i, 0] = InputBindingCode.None;
            if (IsReservedSystemCode(_slots[i, 1])) _slots[i, 1] = InputBindingCode.None;
            if (IsReservedSystemCode(_slots[i, SlotGamepad])) _slots[i, SlotGamepad] = InputBindingCode.None;

            if (!_slots[i, 0].IsEmpty && _slots[i, 0] == _slots[i, 1])
            {
                _slots[i, 1] = InputBindingCode.None;
            }

            for (int slot = 0; slot < SlotCount; slot++)
            {
                var cur = _slots[i, slot];
                if (cur.IsEmpty) continue;
                ClearConflictingHolders(desc.Id, desc.ConflictScope, cur);
            }
        }
    }

    private void ClearConflictingHolders(InputActionId owner, InputConflictScope ownerScope, InputBindingCode code)
    {
        if (code.IsEmpty)
        {
            return;
        }

        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            var other = all[i];
            if (other.Id == owner || !other.IsRebindable)
            {
                continue;
            }
            if ((other.ConflictScope & ownerScope) == 0)
            {
                continue;
            }
            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (_slots[i, slot] == code)
                {
                    _slots[i, slot] = InputBindingCode.None;
                }
            }
        }
    }

    private void ResetFieldsToDefaults()
    {
        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            _slots[i, 0] = all[i].DefaultPrimary;
            _slots[i, 1] = all[i].DefaultSecondary;
            _slots[i, SlotGamepad] = all[i].DefaultGamepad;
        }
    }

    private bool SnapshotEqualsDefaults()
    {
        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            if (_slots[i, 0] != all[i].DefaultPrimary ||
                _slots[i, 1] != all[i].DefaultSecondary ||
                _slots[i, SlotGamepad] != all[i].DefaultGamepad)
            {
                return false;
            }
        }
        return true;
    }

    private static string SlotName(int slot) => slot switch
    {
        SlotPrimary => "Primary",
        SlotSecondary => "Secondary",
        SlotGamepad => "Gamepad",
        _ => "Slot"
    };
}
