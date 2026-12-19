using System;
using System.Collections.Generic;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Thin Godot 4 adapter translating <see cref="InputEvent"/> and live <see cref="Input"/> state
/// to and from engine-agnostic <see cref="InputBindingCode"/> / <see cref="InputBindings"/>.
/// </summary>
public static class GodotInputMapper
{
    private static readonly (CanonicalKey Canonical, Key GodotKey)[] KeyTable =
    {
        (CanonicalKey.A, Key.A), (CanonicalKey.B, Key.B), (CanonicalKey.C, Key.C), (CanonicalKey.D, Key.D),
        (CanonicalKey.E, Key.E), (CanonicalKey.F, Key.F), (CanonicalKey.G, Key.G), (CanonicalKey.H, Key.H),
        (CanonicalKey.I, Key.I), (CanonicalKey.J, Key.J), (CanonicalKey.K, Key.K), (CanonicalKey.L, Key.L),
        (CanonicalKey.M, Key.M), (CanonicalKey.N, Key.N), (CanonicalKey.O, Key.O), (CanonicalKey.P, Key.P),
        (CanonicalKey.Q, Key.Q), (CanonicalKey.R, Key.R), (CanonicalKey.S, Key.S), (CanonicalKey.T, Key.T),
        (CanonicalKey.U, Key.U), (CanonicalKey.V, Key.V), (CanonicalKey.W, Key.W), (CanonicalKey.X, Key.X),
        (CanonicalKey.Y, Key.Y), (CanonicalKey.Z, Key.Z),

        (CanonicalKey.D0, Key.Key0), (CanonicalKey.D1, Key.Key1), (CanonicalKey.D2, Key.Key2),
        (CanonicalKey.D3, Key.Key3), (CanonicalKey.D4, Key.Key4), (CanonicalKey.D5, Key.Key5),
        (CanonicalKey.D6, Key.Key6), (CanonicalKey.D7, Key.Key7), (CanonicalKey.D8, Key.Key8),
        (CanonicalKey.D9, Key.Key9),

        (CanonicalKey.F1, Key.F1), (CanonicalKey.F2, Key.F2), (CanonicalKey.F3, Key.F3), (CanonicalKey.F4, Key.F4),
        (CanonicalKey.F5, Key.F5), (CanonicalKey.F6, Key.F6), (CanonicalKey.F7, Key.F7), (CanonicalKey.F8, Key.F8),
        (CanonicalKey.F9, Key.F9), (CanonicalKey.F10, Key.F10), (CanonicalKey.F11, Key.F11), (CanonicalKey.F12, Key.F12),

        (CanonicalKey.Escape, Key.Escape),
        (CanonicalKey.Tab, Key.Tab),
        (CanonicalKey.CapsLock, Key.Capslock),
        (CanonicalKey.Enter, Key.Enter),
        (CanonicalKey.Space, Key.Space),
        (CanonicalKey.Backspace, Key.Backspace),
        (CanonicalKey.Insert, Key.Insert),
        (CanonicalKey.Delete, Key.Delete),
        (CanonicalKey.Home, Key.Home),
        (CanonicalKey.End, Key.End),
        (CanonicalKey.PageUp, Key.Pageup),
        (CanonicalKey.PageDown, Key.Pagedown),
        (CanonicalKey.Up, Key.Up),
        (CanonicalKey.Down, Key.Down),
        (CanonicalKey.Left, Key.Left),
        (CanonicalKey.Right, Key.Right),

        (CanonicalKey.Grave, Key.Quoteleft),
        (CanonicalKey.Minus, Key.Minus),
        (CanonicalKey.Equal, Key.Equal),
        (CanonicalKey.LeftBracket, Key.Bracketleft),
        (CanonicalKey.RightBracket, Key.Bracketright),
        (CanonicalKey.Backslash, Key.Backslash),
        (CanonicalKey.Semicolon, Key.Semicolon),
        (CanonicalKey.Apostrophe, Key.Apostrophe),
        (CanonicalKey.Comma, Key.Comma),
        (CanonicalKey.Period, Key.Period),
        (CanonicalKey.Slash, Key.Slash),

        (CanonicalKey.Shift, Key.Shift),
        (CanonicalKey.Ctrl, Key.Ctrl),
        (CanonicalKey.Alt, Key.Alt),

        (CanonicalKey.Kp0, Key.Kp0), (CanonicalKey.Kp1, Key.Kp1), (CanonicalKey.Kp2, Key.Kp2),
        (CanonicalKey.Kp3, Key.Kp3), (CanonicalKey.Kp4, Key.Kp4), (CanonicalKey.Kp5, Key.Kp5),
        (CanonicalKey.Kp6, Key.Kp6), (CanonicalKey.Kp7, Key.Kp7), (CanonicalKey.Kp8, Key.Kp8),
        (CanonicalKey.Kp9, Key.Kp9),
        (CanonicalKey.KpDivide, Key.KpDivide),
        (CanonicalKey.KpMultiply, Key.KpMultiply),
        (CanonicalKey.KpMinus, Key.KpSubtract),
        (CanonicalKey.KpAdd, Key.KpAdd),
        (CanonicalKey.KpEnter, Key.KpEnter),
        (CanonicalKey.KpPeriod, Key.KpPeriod)
    };

    private static readonly Dictionary<CanonicalKey, Key> CanonicalToGodot = BuildCanonicalToGodot();
    private static readonly Dictionary<Key, CanonicalKey> GodotToCanonical = BuildGodotToCanonical();

    public static bool TryToGodotKey(CanonicalKey key, out Key godotKey) =>
        CanonicalToGodot.TryGetValue(key, out godotKey);

    public static bool TryToCanonicalKey(Key godotKey, out CanonicalKey canonical) =>
        GodotToCanonical.TryGetValue(godotKey, out canonical);

    public static bool TryToGodotMouseButton(CanonicalMouseButton btn, out MouseButton godotBtn)
    {
        switch (btn)
        {
            case CanonicalMouseButton.Left: godotBtn = MouseButton.Left; return true;
            case CanonicalMouseButton.Right: godotBtn = MouseButton.Right; return true;
            case CanonicalMouseButton.Middle: godotBtn = MouseButton.Middle; return true;
            case CanonicalMouseButton.Forward: godotBtn = MouseButton.Xbutton2; return true;
            case CanonicalMouseButton.Back: godotBtn = MouseButton.Xbutton1; return true;
            default: godotBtn = MouseButton.None; return false;
        }
    }

    public const float JoyAxisCaptureDeadzone = 0.55f;
    public const float JoyStickPollDeadzone = 0.18f;
    public const float JoyTriggerPollDeadzone = 0.30f;

    public static bool TryToGodotJoyButton(CanonicalGamepadButton btn, out JoyButton godotBtn)
    {
        switch (btn)
        {
            case CanonicalGamepadButton.A: godotBtn = JoyButton.A; return true;
            case CanonicalGamepadButton.B: godotBtn = JoyButton.B; return true;
            case CanonicalGamepadButton.X: godotBtn = JoyButton.X; return true;
            case CanonicalGamepadButton.Y: godotBtn = JoyButton.Y; return true;
            case CanonicalGamepadButton.LeftBumper: godotBtn = JoyButton.LeftShoulder; return true;
            case CanonicalGamepadButton.RightBumper: godotBtn = JoyButton.RightShoulder; return true;
            case CanonicalGamepadButton.Back: godotBtn = JoyButton.Back; return true;
            case CanonicalGamepadButton.Start: godotBtn = JoyButton.Start; return true;
            case CanonicalGamepadButton.LeftStick: godotBtn = JoyButton.LeftStick; return true;
            case CanonicalGamepadButton.RightStick: godotBtn = JoyButton.RightStick; return true;
            case CanonicalGamepadButton.DpadUp: godotBtn = JoyButton.DpadUp; return true;
            case CanonicalGamepadButton.DpadDown: godotBtn = JoyButton.DpadDown; return true;
            case CanonicalGamepadButton.DpadLeft: godotBtn = JoyButton.DpadLeft; return true;
            case CanonicalGamepadButton.DpadRight: godotBtn = JoyButton.DpadRight; return true;
            default: godotBtn = JoyButton.Invalid; return false;
        }
    }

    public static bool TryToCanonicalJoyButton(JoyButton godotBtn, out CanonicalGamepadButton canonical)
    {
        switch (godotBtn)
        {
            case JoyButton.A: canonical = CanonicalGamepadButton.A; return true;
            case JoyButton.B: canonical = CanonicalGamepadButton.B; return true;
            case JoyButton.X: canonical = CanonicalGamepadButton.X; return true;
            case JoyButton.Y: canonical = CanonicalGamepadButton.Y; return true;
            case JoyButton.LeftShoulder: canonical = CanonicalGamepadButton.LeftBumper; return true;
            case JoyButton.RightShoulder: canonical = CanonicalGamepadButton.RightBumper; return true;
            case JoyButton.Back: canonical = CanonicalGamepadButton.Back; return true;
            case JoyButton.Start: canonical = CanonicalGamepadButton.Start; return true;
            case JoyButton.LeftStick: canonical = CanonicalGamepadButton.LeftStick; return true;
            case JoyButton.RightStick: canonical = CanonicalGamepadButton.RightStick; return true;
            case JoyButton.DpadUp: canonical = CanonicalGamepadButton.DpadUp; return true;
            case JoyButton.DpadDown: canonical = CanonicalGamepadButton.DpadDown; return true;
            case JoyButton.DpadLeft: canonical = CanonicalGamepadButton.DpadLeft; return true;
            case JoyButton.DpadRight: canonical = CanonicalGamepadButton.DpadRight; return true;
            default: canonical = CanonicalGamepadButton.None; return false;
        }
    }

    public static bool TryToGodotJoyAxis(CanonicalGamepadAxis axis, out JoyAxis godotAxis, out float sign, out bool isTrigger)
    {
        isTrigger = false;
        switch (axis)
        {
            case CanonicalGamepadAxis.TriggerLeft: godotAxis = JoyAxis.TriggerLeft; sign = 1f; isTrigger = true; return true;
            case CanonicalGamepadAxis.TriggerRight: godotAxis = JoyAxis.TriggerRight; sign = 1f; isTrigger = true; return true;
            case CanonicalGamepadAxis.LeftStickUp: godotAxis = JoyAxis.LeftY; sign = -1f; return true;
            case CanonicalGamepadAxis.LeftStickDown: godotAxis = JoyAxis.LeftY; sign = 1f; return true;
            case CanonicalGamepadAxis.LeftStickLeft: godotAxis = JoyAxis.LeftX; sign = -1f; return true;
            case CanonicalGamepadAxis.LeftStickRight: godotAxis = JoyAxis.LeftX; sign = 1f; return true;
            case CanonicalGamepadAxis.RightStickUp: godotAxis = JoyAxis.RightY; sign = -1f; return true;
            case CanonicalGamepadAxis.RightStickDown: godotAxis = JoyAxis.RightY; sign = 1f; return true;
            case CanonicalGamepadAxis.RightStickLeft: godotAxis = JoyAxis.RightX; sign = -1f; return true;
            case CanonicalGamepadAxis.RightStickRight: godotAxis = JoyAxis.RightX; sign = 1f; return true;
            default: godotAxis = JoyAxis.Invalid; sign = 0f; return false;
        }
    }

    public static bool TryToCanonicalJoyAxis(JoyAxis godotAxis, float axisValue, out CanonicalGamepadAxis canonical, float deadzone = JoyAxisCaptureDeadzone)
    {
        canonical = CanonicalGamepadAxis.None;
        if (!float.IsFinite(axisValue))
        {
            return false;
        }

        switch (godotAxis)
        {
            case JoyAxis.TriggerLeft when axisValue >= deadzone:
                canonical = CanonicalGamepadAxis.TriggerLeft; return true;
            case JoyAxis.TriggerRight when axisValue >= deadzone:
                canonical = CanonicalGamepadAxis.TriggerRight; return true;
            case JoyAxis.LeftY when axisValue <= -deadzone:
                canonical = CanonicalGamepadAxis.LeftStickUp; return true;
            case JoyAxis.LeftY when axisValue >= deadzone:
                canonical = CanonicalGamepadAxis.LeftStickDown; return true;
            case JoyAxis.LeftX when axisValue <= -deadzone:
                canonical = CanonicalGamepadAxis.LeftStickLeft; return true;
            case JoyAxis.LeftX when axisValue >= deadzone:
                canonical = CanonicalGamepadAxis.LeftStickRight; return true;
            case JoyAxis.RightY when axisValue <= -deadzone:
                canonical = CanonicalGamepadAxis.RightStickUp; return true;
            case JoyAxis.RightY when axisValue >= deadzone:
                canonical = CanonicalGamepadAxis.RightStickDown; return true;
            case JoyAxis.RightX when axisValue <= -deadzone:
                canonical = CanonicalGamepadAxis.RightStickLeft; return true;
            case JoyAxis.RightX when axisValue >= deadzone:
                canonical = CanonicalGamepadAxis.RightStickRight; return true;
            default:
                return false;
        }
    }

    public static InputBindingCode ToBindingCode(InputEvent @event)
    {
        if (@event is InputEventKey key)
        {
            Key resolvedKey = key.Keycode != Key.None ? key.Keycode : key.PhysicalKeycode;
            if (!TryToCanonicalKey(resolvedKey, out var canonical) && key.PhysicalKeycode != Key.None)
            {
                TryToCanonicalKey(key.PhysicalKeycode, out canonical);
            }
            if (canonical == CanonicalKey.None)
            {
                return InputBindingCode.None;
            }

            // Do not attach Shift+ to Shift itself, Ctrl+ to Ctrl itself, or Alt+ to Alt itself
            InputModifiers mods = InputModifiers.None;
            if (canonical is not (CanonicalKey.Shift or CanonicalKey.Ctrl or CanonicalKey.Alt))
            {
                if (key.ShiftPressed) mods |= InputModifiers.Shift;
                if (key.CtrlPressed) mods |= InputModifiers.Ctrl;
                if (key.AltPressed) mods |= InputModifiers.Alt;
            }
            return InputBindingCode.FromKey(canonical, mods);
        }

        if (@event is InputEventMouseButton mb)
        {
            InputModifiers mods = InputModifiers.None;
            if (mb.ShiftPressed) mods |= InputModifiers.Shift;
            if (mb.CtrlPressed) mods |= InputModifiers.Ctrl;
            if (mb.AltPressed) mods |= InputModifiers.Alt;

            return mb.ButtonIndex switch
            {
                MouseButton.Left => InputBindingCode.FromMouse(CanonicalMouseButton.Left, mods),
                MouseButton.Right => InputBindingCode.FromMouse(CanonicalMouseButton.Right, mods),
                MouseButton.Middle => InputBindingCode.FromMouse(CanonicalMouseButton.Middle, mods),
                MouseButton.Xbutton2 => InputBindingCode.FromMouse(CanonicalMouseButton.Forward, mods),
                MouseButton.Xbutton1 => InputBindingCode.FromMouse(CanonicalMouseButton.Back, mods),
                MouseButton.WheelUp => InputBindingCode.FromWheel(CanonicalMouseWheel.Up, mods),
                MouseButton.WheelDown => InputBindingCode.FromWheel(CanonicalMouseWheel.Down, mods),
                _ => InputBindingCode.None
            };
        }

        if (@event is InputEventJoypadButton jb)
        {
            return TryToCanonicalJoyButton(jb.ButtonIndex, out var gbtn)
                ? InputBindingCode.FromGamepadButton(gbtn)
                : InputBindingCode.None;
        }

        if (@event is InputEventJoypadMotion jm)
        {
            return TryToCanonicalJoyAxis(jm.Axis, jm.AxisValue, out var gaxis, JoyAxisCaptureDeadzone)
                ? InputBindingCode.FromGamepadAxis(gaxis)
                : InputBindingCode.None;
        }

        return InputBindingCode.None;
    }

    public static bool MatchesEvent(InputBindings bindings, InputActionId action, InputEvent @event)
    {
        var evCode = ToBindingCode(@event);
        if (evCode.IsEmpty)
        {
            return false;
        }

        return MatchesSlot(bindings.GetPrimary(action), evCode)
            || MatchesSlot(bindings.GetSecondary(action), evCode)
            || MatchesSlot(bindings.GetGamepad(action), evCode);
    }

    /// <summary>
    /// Polls live Keyboard + Mouse bindings only (slots 0 &amp; 1).
    /// Gamepad combat polling is owned exclusively by <see cref="GamepadControllerState.StepCombat"/>
    /// so UI-to-combat suppression and trigger hysteresis remain single-owner.
    /// </summary>
    public static bool IsActionPressed(InputBindings bindings, InputActionId action) =>
        IsCodePressed(bindings.GetPrimary(action))
        || IsCodePressed(bindings.GetSecondary(action));

    public static bool IsCodePressed(InputBindingCode code)
    {
        if (code.IsEmpty)
        {
            return false;
        }

        if (!code.IsGamepad)
        {
            if ((code.Modifiers & InputModifiers.Shift) != 0 && !Input.IsKeyPressed(Key.Shift)) return false;
            if ((code.Modifiers & InputModifiers.Ctrl) != 0 && !Input.IsKeyPressed(Key.Ctrl)) return false;
            if ((code.Modifiers & InputModifiers.Alt) != 0 && !Input.IsKeyPressed(Key.Alt)) return false;
        }

        return code.Kind switch
        {
            InputDeviceKind.Key when TryToGodotKey((CanonicalKey)code.Code, out var gk) => Input.IsKeyPressed(gk),
            InputDeviceKind.MouseButton when TryToGodotMouseButton((CanonicalMouseButton)code.Code, out var mb) => Input.IsMouseButtonPressed(mb),
            InputDeviceKind.GamepadButton when TryToGodotJoyButton((CanonicalGamepadButton)code.Code, out var jb) => IsAnyKnownJoyButtonPressed(jb),
            InputDeviceKind.GamepadAxis when TryToGodotJoyAxis((CanonicalGamepadAxis)code.Code, out var ja, out float sign, out bool isTrig) => IsAnyKnownJoyAxisPressed(ja, sign, isTrig ? JoyTriggerPollDeadzone : JoyStickPollDeadzone),
            _ => false
        };
    }

    private static bool IsAnyKnownJoyButtonPressed(JoyButton button)
    {
        var pads = Input.GetConnectedJoypads();
        for (int i = 0; i < pads.Count; i++)
        {
            int id = pads[i];
            if (Input.IsJoyKnown(id) && Input.IsJoyButtonPressed(id, button))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsAnyKnownJoyAxisPressed(JoyAxis axis, float sign, float deadzone)
    {
        var pads = Input.GetConnectedJoypads();
        for (int i = 0; i < pads.Count; i++)
        {
            int id = pads[i];
            if (!Input.IsJoyKnown(id)) continue;
            float val = Input.GetJoyAxis(id, axis);
            if (float.IsFinite(val) && val * sign >= deadzone)
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesSlot(InputBindingCode slotCode, InputBindingCode evCode)
    {
        if (slotCode.IsEmpty)
        {
            return false;
        }

        if (slotCode.Modifiers != InputModifiers.None)
        {
            return slotCode == evCode;
        }

        return slotCode.Kind == evCode.Kind && slotCode.Code == evCode.Code;
    }

    private static Dictionary<CanonicalKey, Key> BuildCanonicalToGodot()
    {
        var map = new Dictionary<CanonicalKey, Key>(KeyTable.Length);
        for (int i = 0; i < KeyTable.Length; i++)
        {
            map[KeyTable[i].Canonical] = KeyTable[i].GodotKey;
        }
        return map;
    }

    private static Dictionary<Key, CanonicalKey> BuildGodotToCanonical()
    {
        var map = new Dictionary<Key, CanonicalKey>(KeyTable.Length);
        for (int i = 0; i < KeyTable.Length; i++)
        {
            map[KeyTable[i].GodotKey] = KeyTable[i].Canonical;
        }
        return map;
    }
}
