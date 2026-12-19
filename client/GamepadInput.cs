using System;
using RustToDust.Core;

namespace RustToDust.Client;

[Flags]
public enum GamepadButton : uint
{
    None = 0,
    A = 1u << 0,
    B = 1u << 1,
    X = 1u << 2,
    Y = 1u << 3,
    LeftBumper = 1u << 4,
    RightBumper = 1u << 5,
    LeftStick = 1u << 6,
    RightStick = 1u << 7,
    Back = 1u << 8,
    Start = 1u << 9,
    DpadUp = 1u << 10,
    DpadDown = 1u << 11,
    DpadLeft = 1u << 12,
    DpadRight = 1u << 13,
}

public readonly record struct GamepadRawSnapshot(
    bool Connected,
    float LeftX,
    float LeftY,
    float RightX,
    float RightY,
    float LeftTrigger,
    float RightTrigger,
    GamepadButton Buttons)
{
    public static readonly GamepadRawSnapshot Disconnected = default;
}

public readonly record struct GamepadDeviceCandidate(
    int DeviceId,
    bool IsKnown,
    GamepadRawSnapshot Snapshot);

public struct GamepadWarpEchoFilter
{
    public const float WindowSec = 0.12f;
    public const float MaxDistancePx = 3.0f;

    private float _timeRemaining;
    private float _lastWarpX;
    private float _lastWarpY;

    public readonly bool IsActive => _timeRemaining > 0f;
    public readonly float TimeRemaining => _timeRemaining;

    public void Arm(float x, float y)
    {
        _lastWarpX = float.IsFinite(x) ? x : 0f;
        _lastWarpY = float.IsFinite(y) ? y : 0f;
        _timeRemaining = WindowSec;
    }

    public void Tick(float realDt)
    {
        if (_timeRemaining <= 0f)
        {
            return;
        }
        if (float.IsFinite(realDt) && realDt > 0f)
        {
            _timeRemaining = MathF.Max(0f, _timeRemaining - realDt);
            if (_timeRemaining <= 0f)
            {
                Clear();
            }
        }
    }

    public void Clear()
    {
        _timeRemaining = 0f;
        _lastWarpX = 0f;
        _lastWarpY = 0f;
    }

    public readonly bool Matches(float x, float y)
    {
        if (_timeRemaining <= 0f || !float.IsFinite(x) || !float.IsFinite(y))
        {
            return false;
        }
        float dx = x - _lastWarpX;
        float dy = y - _lastWarpY;
        return dx * dx + dy * dy <= MaxDistancePx * MaxDistancePx;
    }
}

public readonly record struct GamepadCombatEdgeActions(
    bool Interact,
    bool OpticalZoom,
    TargetSelectionOp TargetOp,
    bool TargetLockPreferReticle,
    bool CameraZoomCycle,
    bool ToggleGarage,
    bool Pause,
    bool CancelKillCam,
    bool UseRepairPatch = false,
    bool UseNanokit = false)
{
    public bool HasAny =>
        Interact || OpticalZoom || TargetOp != TargetSelectionOp.None ||
        CameraZoomCycle || ToggleGarage || Pause || CancelKillCam || UseRepairPatch || UseNanokit;
}

public readonly record struct GamepadCombatSnapshot(
    bool HasActiveStickOrTrigger,
    float MoveThrottle,
    float MoveSteer,
    float AimDeltaYawRad,
    float AimDeltaPitchRad,
    bool RightTriggerPressed,
    bool LeftTriggerPressed,
    byte FireGroupMask,
    bool AscendHeld,
    bool DescendHeld,
    bool BrakeButtonHeld,
    GamepadCombatEdgeActions Edges);

public readonly record struct GamepadUiCursorStep(
    bool CursorMoved,
    float CursorX,
    float CursorY,
    bool VirtualCursorVisible,
    bool LeftButtonPressed,
    bool LeftButtonHeld,
    bool LeftButtonReleased,
    bool RightButtonPressed,
    bool RightButtonHeld,
    bool RightButtonReleased,
    int ScrollWheelDelta,
    bool EscapeOrBlurPressed,
    bool ToggleGaragePressed,
    bool PausePressed);

/// <summary>
/// Pure .NET gamepad deadzone, curve, trigger hysteresis, mode-transition suppression,
/// combat input merge, and UI virtual-cursor state shared between Godot and xUnit tests.
/// </summary>
public sealed class GamepadControllerState
{
    public const float MoveDeadzone = 0.15f;
    public const float MoveExponent = 1.35f;
    public const float AimDeadzone = 0.14f;
    public const float AimExponent = 2.0f;
    public const float UiCursorSpeedPxPerSec = 760f;
    public const float UiCursorExponent = 1.75f;
    public const float UiDpadNudgePx = 14f;
    public const float UiScrollLinesPerSec = 14.0f;
    public const float TriggerPressThreshold = 0.30f;
    public const float TriggerReleaseThreshold = 0.18f;
    public const float AimYawRateRadPerSec = 2.65f;
    public const float AimPitchRateRadPerSec = 1.85f;

    private bool _wasInUiMode;
    private bool _hasSyncedUiCursorPos;
    private bool _gamepadCursorActive;
    private bool _usingGamepadPrompts;
    private float _cursorX;
    private float _cursorY;
    private float _uiScrollAccum;
    private bool _rtRawPressed;
    private bool _ltRawPressed;
    private bool _prevRtEffective;
    private bool _prevLtEffective;
    private GamepadButton _prevRawButtons;
    private GamepadButton _suppressedCombatButtons;
    private bool _suppressCombatRtUntilRelease;
    private bool _suppressCombatLtUntilRelease;
    private GamepadButton _suppressedUiButtons;
    private bool _syntheticLmbDown;
    private bool _syntheticRmbDown;

    public bool GamepadCursorActive => _gamepadCursorActive;
    public bool VirtualCursorVisible => _gamepadCursorActive && _wasInUiMode;
    public bool UsingGamepadPrompts => _usingGamepadPrompts;
    public float CursorX => _cursorX;
    public float CursorY => _cursorY;
    public bool IsSyntheticLeftButtonHeld => _syntheticLmbDown;
    public bool IsSyntheticRightButtonHeld => _syntheticRmbDown;

    public static void ShapeRadialStick(
        float rawX,
        float rawY,
        float deadzone,
        float exponent,
        out float outX,
        out float outY)
    {
        if (!float.IsFinite(rawX)) rawX = 0f;
        if (!float.IsFinite(rawY)) rawY = 0f;

        float mag = MathF.Sqrt(rawX * rawX + rawY * rawY);
        if (mag <= deadzone || mag <= 1e-6f)
        {
            outX = 0f;
            outY = 0f;
            return;
        }

        float dirX = rawX / mag;
        float dirY = rawY / mag;
        float clampedMag = MathF.Min(mag, 1f);
        float denom = MathF.Max(1f - deadzone, 1e-4f);
        float normalized = Math.Clamp((clampedMag - deadzone) / denom, 0f, 1f);
        float curved = MathF.Pow(normalized, exponent);
        outX = dirX * curved;
        outY = dirY * curved;
    }

    public static bool HasRawActivity(in GamepadRawSnapshot raw)
    {
        if (!raw.Connected)
        {
            return false;
        }
        if (raw.Buttons != GamepadButton.None)
        {
            return true;
        }
        if (SanitizeFinite(raw.LeftTrigger) >= TriggerPressThreshold ||
            SanitizeFinite(raw.RightTrigger) >= TriggerPressThreshold)
        {
            return true;
        }
        float lx = SanitizeFinite(raw.LeftX);
        float ly = SanitizeFinite(raw.LeftY);
        if (lx * lx + ly * ly > MoveDeadzone * MoveDeadzone)
        {
            return true;
        }
        float rx = SanitizeFinite(raw.RightX);
        float ry = SanitizeFinite(raw.RightY);
        return rx * rx + ry * ry > AimDeadzone * AimDeadzone;
    }

    /// <summary>
    /// Selects the active gamepad strictly from SDL/Godot-known devices (<c>IsKnown == true</c>),
    /// skipping unmapped HID/HOTAS/vJoy devices whose idle axes can rest nonzero.
    /// </summary>
    public static GamepadRawSnapshot SelectActiveDevice(
        ReadOnlySpan<GamepadDeviceCandidate> candidates,
        ref int activeDeviceId)
    {
        int currentIdx = -1;
        int firstKnownIdx = -1;

        for (int i = 0; i < candidates.Length; i++)
        {
            if (!candidates[i].IsKnown)
            {
                continue;
            }
            if (firstKnownIdx < 0)
            {
                firstKnownIdx = i;
            }
            if (candidates[i].DeviceId == activeDeviceId)
            {
                currentIdx = i;
            }
        }

        if (firstKnownIdx < 0)
        {
            activeDeviceId = -1;
            return GamepadRawSnapshot.Disconnected;
        }

        if (currentIdx >= 0)
        {
            GamepadRawSnapshot currentSnap = candidates[currentIdx].Snapshot;
            if (HasRawActivity(in currentSnap))
            {
                return currentSnap;
            }

            for (int i = 0; i < candidates.Length; i++)
            {
                if (i == currentIdx || !candidates[i].IsKnown)
                {
                    continue;
                }
                GamepadRawSnapshot candidateSnap = candidates[i].Snapshot;
                if (HasRawActivity(in candidateSnap))
                {
                    activeDeviceId = candidates[i].DeviceId;
                    return candidateSnap;
                }
            }

            return currentSnap;
        }

        for (int i = 0; i < candidates.Length; i++)
        {
            if (!candidates[i].IsKnown)
            {
                continue;
            }
            GamepadRawSnapshot candidateSnap = candidates[i].Snapshot;
            if (HasRawActivity(in candidateSnap))
            {
                activeDeviceId = candidates[i].DeviceId;
                return candidateSnap;
            }
        }

        activeDeviceId = candidates[firstKnownIdx].DeviceId;
        return candidates[firstKnownIdx].Snapshot;
    }

    public static float NextCameraZoom(float currentZoom)
    {
        if (!float.IsFinite(currentZoom) || currentZoom < 0.9f)
        {
            return 1.0f;
        }
        return currentZoom < 1.15f ? 1.3f : 0.8f;
    }

    public void NotifyKeyboardOrMouseActivity()
    {
        _gamepadCursorActive = false;
        _usingGamepadPrompts = false;
        _uiScrollAccum = 0f;
    }

    public void ReleaseHeldSyntheticMouseButtons(out bool releaseLeft, out bool releaseRight)
    {
        releaseLeft = _syntheticLmbDown;
        releaseRight = _syntheticRmbDown;
        _syntheticLmbDown = false;
        _syntheticRmbDown = false;
        _gamepadCursorActive = false;
    }

    public GamepadCombatSnapshot StepCombat(
        in GamepadRawSnapshot raw,
        float dt,
        float opticalZoomSensitivityScale,
        InputBindings? bindings = null)
    {
        bool transitioningFromUi = _wasInUiMode;
        if (transitioningFromUi)
        {
            _wasInUiMode = false;
            _gamepadCursorActive = false;
            _uiScrollAccum = 0f;
            _syntheticLmbDown = false;
            _syntheticRmbDown = false;
            _suppressedUiButtons = GamepadButton.None;
        }

        if (!raw.Connected)
        {
            _rtRawPressed = false;
            _ltRawPressed = false;
            _prevRtEffective = false;
            _prevLtEffective = false;
            _prevRawButtons = GamepadButton.None;
            _suppressedCombatButtons = GamepadButton.None;
            _suppressCombatRtUntilRelease = false;
            _suppressCombatLtUntilRelease = false;
            return default;
        }

        UpdateTriggerHysteresis(SanitizeFinite(raw.RightTrigger), ref _rtRawPressed);
        UpdateTriggerHysteresis(SanitizeFinite(raw.LeftTrigger), ref _ltRawPressed);

        if (transitioningFromUi)
        {
            _suppressedCombatButtons = raw.Buttons;
            _suppressCombatRtUntilRelease = _rtRawPressed;
            _suppressCombatLtUntilRelease = _ltRawPressed;
            _prevRawButtons = raw.Buttons;
            _prevRtEffective = false;
            _prevLtEffective = false;
        }
        else
        {
            _suppressedCombatButtons &= raw.Buttons;
            if (!_rtRawPressed) _suppressCombatRtUntilRelease = false;
            if (!_ltRawPressed) _suppressCombatLtUntilRelease = false;
        }

        GamepadButton effectiveButtons = raw.Buttons & ~_suppressedCombatButtons;
        GamepadButton prevEffectiveButtons = _prevRawButtons & ~_suppressedCombatButtons;
        GamepadButton justPressed = effectiveButtons & ~prevEffectiveButtons;
        _prevRawButtons = raw.Buttons;

        bool rtActive = _rtRawPressed && !_suppressCombatRtUntilRelease;
        bool ltActive = _ltRawPressed && !_suppressCombatLtUntilRelease;
        bool rtJustPressed = rtActive && !_prevRtEffective;
        bool ltJustPressed = ltActive && !_prevLtEffective;
        _prevRtEffective = rtActive;
        _prevLtEffective = ltActive;

        ShapeRadialStick(raw.LeftX, raw.LeftY, MoveDeadzone, MoveExponent, out float lsX, out float lsY);
        float moveThrottle = -lsY;
        float moveSteer = lsX;

        ShapeRadialStick(raw.RightX, raw.RightY, AimDeadzone, AimExponent, out float rsX, out float rsY);
        float sensScale = float.IsFinite(opticalZoomSensitivityScale) && opticalZoomSensitivityScale > 0f
            ? opticalZoomSensitivityScale
            : 1f;
        float clampedDt = float.IsFinite(dt) && dt > 0f ? dt : 0f;
        float aimDeltaYaw = -rsX * AimYawRateRadPerSec * sensScale * clampedDt;
        float aimDeltaPitch = rsY * AimPitchRateRadPerSec * sensScale * clampedDt;

        byte fireMask = 0;
        bool ascendHeld;
        bool descendHeld;
        bool brakeHeld;
        bool interact;
        bool useRepairPatch = false;
        bool useNanokit = false;
        bool opticalZoom;
        bool cameraZoomCycle;
        bool toggleGarage;
        bool pause;
        TargetSelectionOp targetOp = TargetSelectionOp.None;
        bool preferReticle = false;

        if (bindings is not null)
        {
            // Allow digital button/axis overrides for movement in addition to analog Left Stick
            float fwdVal = EvaluateGamepadAxisOrButton(bindings.GetGamepad(InputActionId.MoveForward), effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY, out bool fwdIsLs);
            float backVal = EvaluateGamepadAxisOrButton(bindings.GetGamepad(InputActionId.MoveBack), effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY, out bool backIsLs);
            float leftVal = EvaluateGamepadAxisOrButton(bindings.GetGamepad(InputActionId.SteerLeft), effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY, out bool leftIsLs);
            float rightVal = EvaluateGamepadAxisOrButton(bindings.GetGamepad(InputActionId.SteerRight), effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY, out bool rightIsLs);
            if (!fwdIsLs && fwdVal > 0f) moveThrottle = Math.Clamp(moveThrottle + fwdVal, -1f, 1f);
            if (!backIsLs && backVal > 0f) moveThrottle = Math.Clamp(moveThrottle - backVal, -1f, 1f);
            if (!leftIsLs && leftVal > 0f) moveSteer = Math.Clamp(moveSteer - leftVal, -1f, 1f);
            if (!rightIsLs && rightVal > 0f) moveSteer = Math.Clamp(moveSteer + rightVal, -1f, 1f);

            if (IsGamepadActionHeld(bindings, InputActionId.FireGroup1, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY)) fireMask |= 1 << 0;
            if (IsGamepadActionHeld(bindings, InputActionId.FireGroup2, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY)) fireMask |= 1 << 1;
            if (IsGamepadActionHeld(bindings, InputActionId.FireGroup3, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY)) fireMask |= 1 << 2;
            if (IsGamepadActionHeld(bindings, InputActionId.FireGroup4, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY)) fireMask |= 1 << 3;
            if (IsGamepadActionHeld(bindings, InputActionId.FireGroup5, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY)) fireMask |= 1 << 4;
            if (IsGamepadActionHeld(bindings, InputActionId.FireGroup6, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY)) fireMask |= 1 << 5;
            if (IsGamepadActionHeld(bindings, InputActionId.AlphaStrike, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY)) fireMask |= WeaponGroupRules.AlphaStrikeBit;

            ascendHeld = IsGamepadActionHeld(bindings, InputActionId.VtolAscend, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY);
            descendHeld = IsGamepadActionHeld(bindings, InputActionId.VtolDescend, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY);
            brakeHeld = IsGamepadActionHeld(bindings, InputActionId.Brake, effectiveButtons, rtActive, ltActive, lsX, lsY, rsX, rsY);

            interact = IsGamepadActionJustPressed(bindings, InputActionId.Interact, justPressed, rtJustPressed, ltJustPressed);
            useRepairPatch = IsGamepadActionJustPressed(bindings, InputActionId.UseRepairPatch, justPressed, rtJustPressed, ltJustPressed);
            useNanokit = IsGamepadActionJustPressed(bindings, InputActionId.UseNanokit, justPressed, rtJustPressed, ltJustPressed);
            opticalZoom = IsGamepadActionJustPressed(bindings, InputActionId.OpticalZoom, justPressed, rtJustPressed, ltJustPressed);
            cameraZoomCycle = IsGamepadActionJustPressed(bindings, InputActionId.CameraZoomIn, justPressed, rtJustPressed, ltJustPressed)
                || IsGamepadActionJustPressed(bindings, InputActionId.CameraZoomOut, justPressed, rtJustPressed, ltJustPressed);
            toggleGarage = IsGamepadActionJustPressed(bindings, InputActionId.ToggleGarage, justPressed, rtJustPressed, ltJustPressed);
            pause = IsGamepadActionJustPressed(bindings, InputActionId.ToggleSettings, justPressed, rtJustPressed, ltJustPressed);

            if (IsGamepadActionJustPressed(bindings, InputActionId.TargetReticle, justPressed, rtJustPressed, ltJustPressed))
            {
                targetOp = TargetSelectionOp.SelectUnderReticle;
                preferReticle = true;
            }
            else if (IsGamepadActionJustPressed(bindings, InputActionId.TargetNearest, justPressed, rtJustPressed, ltJustPressed))
            {
                targetOp = TargetSelectionOp.SelectNearest;
            }
            else if (IsGamepadActionJustPressed(bindings, InputActionId.ClearTarget, justPressed, rtJustPressed, ltJustPressed))
            {
                targetOp = TargetSelectionOp.Clear;
            }
            else if (IsGamepadActionJustPressed(bindings, InputActionId.TargetNext, justPressed, rtJustPressed, ltJustPressed))
            {
                targetOp = TargetSelectionOp.CycleNext;
            }
            else if (IsGamepadActionJustPressed(bindings, InputActionId.TargetPrev, justPressed, rtJustPressed, ltJustPressed))
            {
                targetOp = TargetSelectionOp.CyclePrev;
            }
        }
        else
        {
            if (rtActive) fireMask |= 1 << 0;
            if (ltActive) fireMask |= 1 << 1;
            if ((effectiveButtons & GamepadButton.RightBumper) != 0) fireMask |= 1 << 2;
            if ((effectiveButtons & GamepadButton.DpadUp) != 0) fireMask |= 1 << 3;
            if ((effectiveButtons & GamepadButton.LeftBumper) != 0) fireMask |= WeaponGroupRules.AlphaStrikeBit;

            ascendHeld = (effectiveButtons & GamepadButton.A) != 0;
            descendHeld = (effectiveButtons & GamepadButton.B) != 0;
            brakeHeld = (effectiveButtons & GamepadButton.B) != 0;

            interact = (justPressed & GamepadButton.X) != 0;
            opticalZoom = (justPressed & GamepadButton.Y) != 0;
            cameraZoomCycle = (justPressed & GamepadButton.LeftStick) != 0;
            toggleGarage = (justPressed & GamepadButton.Back) != 0;
            pause = (justPressed & GamepadButton.Start) != 0;

            if ((justPressed & GamepadButton.RightStick) != 0)
            {
                targetOp = TargetSelectionOp.SelectUnderReticle;
                preferReticle = true;
            }
            else if ((justPressed & GamepadButton.DpadDown) != 0)
            {
                targetOp = TargetSelectionOp.Clear;
            }
            else if ((justPressed & GamepadButton.DpadRight) != 0)
            {
                targetOp = TargetSelectionOp.CycleNext;
            }
            else if ((justPressed & GamepadButton.DpadLeft) != 0)
            {
                targetOp = TargetSelectionOp.CyclePrev;
            }
        }

        bool hasActive =
            lsX != 0f || lsY != 0f ||
            rsX != 0f || rsY != 0f ||
            fireMask != 0 ||
            ascendHeld || descendHeld || brakeHeld ||
            justPressed != GamepadButton.None ||
            rtJustPressed || ltJustPressed;

        if (hasActive)
        {
            _usingGamepadPrompts = true;
        }

        return new GamepadCombatSnapshot(
            HasActiveStickOrTrigger: hasActive,
            MoveThrottle: moveThrottle,
            MoveSteer: moveSteer,
            AimDeltaYawRad: aimDeltaYaw,
            AimDeltaPitchRad: aimDeltaPitch,
            RightTriggerPressed: rtActive,
            LeftTriggerPressed: ltActive,
            FireGroupMask: fireMask,
            AscendHeld: ascendHeld,
            DescendHeld: descendHeld,
            BrakeButtonHeld: brakeHeld,
            Edges: new GamepadCombatEdgeActions(
                Interact: interact,
                OpticalZoom: opticalZoom,
                TargetOp: targetOp,
                TargetLockPreferReticle: preferReticle,
                CameraZoomCycle: cameraZoomCycle,
                ToggleGarage: toggleGarage,
                Pause: pause,
                CancelKillCam: hasActive,
                UseRepairPatch: useRepairPatch,
                UseNanokit: useNanokit));
    }

    private static GamepadButton ToButtonFlag(CanonicalGamepadButton btn) => btn switch
    {
        CanonicalGamepadButton.A => GamepadButton.A,
        CanonicalGamepadButton.B => GamepadButton.B,
        CanonicalGamepadButton.X => GamepadButton.X,
        CanonicalGamepadButton.Y => GamepadButton.Y,
        CanonicalGamepadButton.LeftBumper => GamepadButton.LeftBumper,
        CanonicalGamepadButton.RightBumper => GamepadButton.RightBumper,
        CanonicalGamepadButton.Back => GamepadButton.Back,
        CanonicalGamepadButton.Start => GamepadButton.Start,
        CanonicalGamepadButton.LeftStick => GamepadButton.LeftStick,
        CanonicalGamepadButton.RightStick => GamepadButton.RightStick,
        CanonicalGamepadButton.DpadUp => GamepadButton.DpadUp,
        CanonicalGamepadButton.DpadDown => GamepadButton.DpadDown,
        CanonicalGamepadButton.DpadLeft => GamepadButton.DpadLeft,
        CanonicalGamepadButton.DpadRight => GamepadButton.DpadRight,
        _ => GamepadButton.None
    };

    private static float EvaluateGamepadAxisOrButton(
        InputBindingCode code,
        GamepadButton effectiveButtons,
        bool rtActive,
        bool ltActive,
        float lsX,
        float lsY,
        float rsX,
        float rsY,
        out bool isLeftStickAxis)
    {
        isLeftStickAxis = false;
        if (code.IsEmpty) return 0f;

        if (code.Kind == InputDeviceKind.GamepadButton)
        {
            return (effectiveButtons & ToButtonFlag((CanonicalGamepadButton)code.Code)) != 0 ? 1f : 0f;
        }

        if (code.Kind == InputDeviceKind.GamepadAxis)
        {
            switch ((CanonicalGamepadAxis)code.Code)
            {
                case CanonicalGamepadAxis.TriggerRight: return rtActive ? 1f : 0f;
                case CanonicalGamepadAxis.TriggerLeft: return ltActive ? 1f : 0f;
                case CanonicalGamepadAxis.LeftStickUp: isLeftStickAxis = true; return MathF.Max(0f, -lsY);
                case CanonicalGamepadAxis.LeftStickDown: isLeftStickAxis = true; return MathF.Max(0f, lsY);
                case CanonicalGamepadAxis.LeftStickLeft: isLeftStickAxis = true; return MathF.Max(0f, -lsX);
                case CanonicalGamepadAxis.LeftStickRight: isLeftStickAxis = true; return MathF.Max(0f, lsX);
                case CanonicalGamepadAxis.RightStickUp: return MathF.Max(0f, -rsY);
                case CanonicalGamepadAxis.RightStickDown: return MathF.Max(0f, rsY);
                case CanonicalGamepadAxis.RightStickLeft: return MathF.Max(0f, -rsX);
                case CanonicalGamepadAxis.RightStickRight: return MathF.Max(0f, rsX);
            }
        }
        return 0f;
    }

    private static bool IsGamepadActionHeld(
        InputBindings bindings,
        InputActionId action,
        GamepadButton effectiveButtons,
        bool rtActive,
        bool ltActive,
        float lsX,
        float lsY,
        float rsX,
        float rsY)
    {
        var code = bindings.GetGamepad(action);
        if (code.IsEmpty) return false;
        return code.Kind switch
        {
            InputDeviceKind.GamepadButton => (effectiveButtons & ToButtonFlag((CanonicalGamepadButton)code.Code)) != 0,
            InputDeviceKind.GamepadAxis => (CanonicalGamepadAxis)code.Code switch
            {
                CanonicalGamepadAxis.TriggerRight => rtActive,
                CanonicalGamepadAxis.TriggerLeft => ltActive,
                CanonicalGamepadAxis.LeftStickUp => -lsY > 0.25f,
                CanonicalGamepadAxis.LeftStickDown => lsY > 0.25f,
                CanonicalGamepadAxis.LeftStickLeft => -lsX > 0.25f,
                CanonicalGamepadAxis.LeftStickRight => lsX > 0.25f,
                CanonicalGamepadAxis.RightStickUp => -rsY > 0.25f,
                CanonicalGamepadAxis.RightStickDown => rsY > 0.25f,
                CanonicalGamepadAxis.RightStickLeft => -rsX > 0.25f,
                CanonicalGamepadAxis.RightStickRight => rsX > 0.25f,
                _ => false
            },
            _ => false
        };
    }

    private static bool IsGamepadActionJustPressed(
        InputBindings bindings,
        InputActionId action,
        GamepadButton justPressed,
        bool rtJustPressed,
        bool ltJustPressed)
    {
        var code = bindings.GetGamepad(action);
        if (code.IsEmpty) return false;
        return code.Kind switch
        {
            InputDeviceKind.GamepadButton => (justPressed & ToButtonFlag((CanonicalGamepadButton)code.Code)) != 0,
            InputDeviceKind.GamepadAxis => (CanonicalGamepadAxis)code.Code switch
            {
                CanonicalGamepadAxis.TriggerRight => rtJustPressed,
                CanonicalGamepadAxis.TriggerLeft => ltJustPressed,
                _ => false
            },
            _ => false
        };
    }

    public static PlayerInput ComputeMergedCombatInput(
        in PlayerInput kbInput,
        in GamepadCombatSnapshot pad,
        ChassisSpec spec,
        bool inPod)
    {
        if (!pad.HasActiveStickOrTrigger &&
            pad.FireGroupMask == 0 &&
            !pad.AscendHeld &&
            !pad.DescendHeld &&
            !pad.BrakeButtonHeld &&
            pad.MoveThrottle == 0f &&
            pad.MoveSteer == 0f)
        {
            return kbInput;
        }

        float throttle = Math.Clamp(kbInput.Throttle + pad.MoveThrottle, -1f, 1f);
        float steer = Math.Clamp(kbInput.Steer + pad.MoveSteer, -1f, 1f);

        if (inPod)
        {
            return kbInput with
            {
                Throttle = throttle,
                Steer = steer,
                VerticalThrottle = 0f,
                Brake = false,
                Fire = false,
                FireGroupMask = 0,
                InteractPickup = false,
                InteractHold = false,
                UseRepairPatch = false,
                UseNanokit = false,
                ExplicitDropId = 0,
                UseRepairSeq = 0,
                TargetOp = TargetSelectionOp.None,
                TargetOpSeq = 0,
                ExplicitTargetStableId = 0
            };
        }

        bool isVtol = spec.IsVtol;
        float padVertical = 0f;
        if (isVtol)
        {
            if (pad.AscendHeld) padVertical += 1f;
            if (pad.DescendHeld) padVertical -= 1f;
        }
        else if (pad.AscendHeld)
        {
            padVertical += 1f;
        }

        float verticalThrottle = Math.Clamp(kbInput.VerticalThrottle + padVertical, -1f, 1f);
        bool padBrake = !isVtol && (pad.AscendHeld || pad.BrakeButtonHeld);
        bool brake = kbInput.Brake || padBrake;
        if (ContenderScramble.IsScrambleCommanded(spec, verticalThrottle, throttle, steer))
        {
            brake = false;
        }

        byte fireGroupMask = (byte)(kbInput.FireGroupMask | pad.FireGroupMask);
        bool fire = kbInput.Fire || fireGroupMask != 0;

        return kbInput with
        {
            Throttle = throttle,
            Steer = steer,
            VerticalThrottle = verticalThrottle,
            Brake = brake,
            Fire = fire,
            FireGroupMask = fireGroupMask
        };
    }

    /// <summary>
    /// Synchronizes raw button/trigger state and suppresses any currently held UI buttons until release,
    /// preventing buttons used to complete or cancel keybinding capture (e.g. A, B, START) from leaking
    /// into <see cref="StepUiCursor"/> on the following frame.
    /// </summary>
    public void SyncRawButtonsWithoutEdges(in GamepadRawSnapshot raw)
    {
        if (!raw.Connected)
        {
            _prevRawButtons = GamepadButton.None;
            _suppressedUiButtons = GamepadButton.None;
            _rtRawPressed = false;
            _ltRawPressed = false;
            _prevRtEffective = false;
            _prevLtEffective = false;
            return;
        }

        UpdateTriggerHysteresis(SanitizeFinite(raw.RightTrigger), ref _rtRawPressed);
        UpdateTriggerHysteresis(SanitizeFinite(raw.LeftTrigger), ref _ltRawPressed);
        _prevRtEffective = _rtRawPressed;
        _prevLtEffective = _ltRawPressed;
        _prevRawButtons = raw.Buttons;
        _suppressedUiButtons |= raw.Buttons;
    }

    public GamepadUiCursorStep StepUiCursor(
        in GamepadRawSnapshot raw,
        float dt,
        float viewportWidth,
        float viewportHeight,
        float currentMouseX,
        float currentMouseY,
        InputBindings? bindings = null)
    {
        bool transitioningFromCombat = !_wasInUiMode;
        if (transitioningFromCombat)
        {
            _wasInUiMode = true;
            _uiScrollAccum = 0f;
            _syntheticLmbDown = false;
            _syntheticRmbDown = false;
            _suppressedCombatButtons = GamepadButton.None;
            _suppressCombatRtUntilRelease = false;
            _suppressCombatLtUntilRelease = false;
            SetCursorPositionClamped(currentMouseX, currentMouseY, viewportWidth, viewportHeight);
            _hasSyncedUiCursorPos = true;
            _suppressedUiButtons = raw.Connected ? raw.Buttons : GamepadButton.None;
            _prevRawButtons = raw.Connected ? raw.Buttons : GamepadButton.None;
        }
        else if (!_hasSyncedUiCursorPos)
        {
            SetCursorPositionClamped(currentMouseX, currentMouseY, viewportWidth, viewportHeight);
            _hasSyncedUiCursorPos = true;
        }
        else
        {
            SetCursorPositionClamped(_cursorX, _cursorY, viewportWidth, viewportHeight);
        }

        if (!raw.Connected)
        {
            bool relL = _syntheticLmbDown;
            bool relR = _syntheticRmbDown;
            _syntheticLmbDown = false;
            _syntheticRmbDown = false;
            _prevRawButtons = GamepadButton.None;
            _suppressedUiButtons = GamepadButton.None;
            _rtRawPressed = false;
            _ltRawPressed = false;
            _uiScrollAccum = 0f;
            _gamepadCursorActive = false;
            return new GamepadUiCursorStep(
                CursorMoved: false,
                CursorX: _cursorX,
                CursorY: _cursorY,
                VirtualCursorVisible: false,
                LeftButtonPressed: false,
                LeftButtonHeld: false,
                LeftButtonReleased: relL,
                RightButtonPressed: false,
                RightButtonHeld: false,
                RightButtonReleased: relR,
                ScrollWheelDelta: 0,
                EscapeOrBlurPressed: false,
                ToggleGaragePressed: false,
                PausePressed: false);
        }

        UpdateTriggerHysteresis(SanitizeFinite(raw.RightTrigger), ref _rtRawPressed);
        UpdateTriggerHysteresis(SanitizeFinite(raw.LeftTrigger), ref _ltRawPressed);
        bool rtJustPressed = _rtRawPressed && !_prevRtEffective;
        bool ltJustPressed = _ltRawPressed && !_prevLtEffective;
        _prevRtEffective = _rtRawPressed;
        _prevLtEffective = _ltRawPressed;
        _suppressedUiButtons &= raw.Buttons;

        GamepadButton effectiveButtons = raw.Buttons & ~_suppressedUiButtons;
        GamepadButton prevEffectiveButtons = _prevRawButtons & ~_suppressedUiButtons;
        GamepadButton justPressed = effectiveButtons & ~prevEffectiveButtons;
        GamepadButton justReleased = prevEffectiveButtons & ~effectiveButtons;
        _prevRawButtons = raw.Buttons;

        float clampedDt = float.IsFinite(dt) && dt > 0f ? dt : 0f;
        ShapeRadialStick(raw.LeftX, raw.LeftY, MoveDeadzone, UiCursorExponent, out float lsX, out float lsY);
        float dx = lsX * UiCursorSpeedPxPerSec * clampedDt;
        float dy = lsY * UiCursorSpeedPxPerSec * clampedDt;

        if ((justPressed & GamepadButton.DpadLeft) != 0) dx -= UiDpadNudgePx;
        if ((justPressed & GamepadButton.DpadRight) != 0) dx += UiDpadNudgePx;
        if ((justPressed & GamepadButton.DpadUp) != 0) dy -= UiDpadNudgePx;
        if ((justPressed & GamepadButton.DpadDown) != 0) dy += UiDpadNudgePx;

        ShapeRadialStick(0f, raw.RightY, AimDeadzone, AimExponent, out _, out float rsY);
        int scrollDelta = 0;
        if (rsY != 0f)
        {
            _uiScrollAccum += rsY * UiScrollLinesPerSec * clampedDt;
            scrollDelta = (int)_uiScrollAccum;
            _uiScrollAccum -= scrollDelta;
        }
        else
        {
            _uiScrollAccum = 0f;
        }

        bool lmbPress = (justPressed & GamepadButton.A) != 0;
        bool lmbRelease = (justReleased & GamepadButton.A) != 0 && _syntheticLmbDown;
        if (lmbPress) _syntheticLmbDown = true;
        if (lmbRelease) _syntheticLmbDown = false;

        bool rmbPress = (justPressed & GamepadButton.X) != 0;
        bool rmbRelease = (justReleased & GamepadButton.X) != 0 && _syntheticRmbDown;
        if (rmbPress) _syntheticRmbDown = true;
        if (rmbRelease) _syntheticRmbDown = false;

        bool escOrBlur = (justPressed & GamepadButton.B) != 0;
        bool toggleGarage = bindings is not null
            ? IsGamepadActionJustPressed(bindings, InputActionId.ToggleGarage, justPressed, rtJustPressed, ltJustPressed)
            : (justPressed & GamepadButton.Back) != 0;
        bool pause = bindings is not null
            ? IsGamepadActionJustPressed(bindings, InputActionId.ToggleSettings, justPressed, rtJustPressed, ltJustPressed)
            : (justPressed & GamepadButton.Start) != 0;

        bool hasUiActivity =
            dx != 0f || dy != 0f ||
            scrollDelta != 0 ||
            lmbPress || lmbRelease ||
            rmbPress || rmbRelease ||
            escOrBlur || toggleGarage || pause;

        bool justActivated = false;
        if (hasUiActivity)
        {
            if (!_gamepadCursorActive)
            {
                SetCursorPositionClamped(currentMouseX, currentMouseY, viewportWidth, viewportHeight);
                justActivated = true;
            }
            _gamepadCursorActive = true;
            _usingGamepadPrompts = true;
        }

        bool cursorMoved = false;
        if (dx != 0f || dy != 0f)
        {
            float prevX = _cursorX;
            float prevY = _cursorY;
            SetCursorPositionClamped(_cursorX + dx, _cursorY + dy, viewportWidth, viewportHeight);
            cursorMoved = MathF.Abs(_cursorX - prevX) > 1e-4f || MathF.Abs(_cursorY - prevY) > 1e-4f;
        }
        cursorMoved |= justActivated;

        return new GamepadUiCursorStep(
            CursorMoved: cursorMoved,
            CursorX: _cursorX,
            CursorY: _cursorY,
            VirtualCursorVisible: VirtualCursorVisible,
            LeftButtonPressed: lmbPress,
            LeftButtonHeld: _syntheticLmbDown,
            LeftButtonReleased: lmbRelease,
            RightButtonPressed: rmbPress,
            RightButtonHeld: _syntheticRmbDown,
            RightButtonReleased: rmbRelease,
            ScrollWheelDelta: scrollDelta,
            EscapeOrBlurPressed: escOrBlur,
            ToggleGaragePressed: toggleGarage,
            PausePressed: pause);
    }

    private void SetCursorPositionClamped(float x, float y, float viewportWidth, float viewportHeight)
    {
        float maxW = float.IsFinite(viewportWidth) && viewportWidth > 1f ? viewportWidth - 1f : 1279f;
        float maxH = float.IsFinite(viewportHeight) && viewportHeight > 1f ? viewportHeight - 1f : 719f;
        if (!float.IsFinite(x)) x = maxW * 0.5f;
        if (!float.IsFinite(y)) y = maxH * 0.5f;
        _cursorX = Math.Clamp(x, 0f, maxW);
        _cursorY = Math.Clamp(y, 0f, maxH);
    }

    private static void UpdateTriggerHysteresis(float value, ref bool pressed)
    {
        if (pressed)
        {
            if (value <= TriggerReleaseThreshold)
            {
                pressed = false;
            }
        }
        else if (value >= TriggerPressThreshold)
        {
            pressed = true;
        }
    }

    private static float SanitizeFinite(float v) => float.IsFinite(v) ? v : 0f;
}
