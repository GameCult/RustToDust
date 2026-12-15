using System;
using System.Collections.Generic;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Godot 4 joypad adapter and Layer=30 hollow virtual-cursor reticle.
/// Single hardware joypad poll owner in client/; translates gamepad UI cursor actions into
/// tracked synthetic Godot InputEvents + Viewport.WarpMouse calls.
/// </summary>
public partial class GamepadGodotDriver : CanvasLayer
{
    private const int SyntheticIdRingCapacity = 64;
    private const float WarpEchoWindowSec = 0.12f;
    private const float WarpEchoMaxDistancePx = 3.0f;

    private static readonly Color ReticleCyan = Color.FromHtml("#44d9e8");
    private static readonly Color ReticleDragAmber = Color.FromHtml("#f0b840");
    private static readonly Color ReticleShadow = new(0.04f, 0.05f, 0.04f, 0.88f);

    private readonly List<int> _connectedDevices = new(4);
    private readonly ulong[] _syntheticEventIds = new ulong[SyntheticIdRingCapacity];
    private int _syntheticIdWriteIdx;
    private int _activeDeviceId = -1;

    private HbGpuCanvas _reticleCanvas = null!;
    private bool _reticleDrawn;
    private float _lastReticleX = float.NaN;
    private float _lastReticleY = float.NaN;
    private bool _lastReticleLmbHeld;

    private Vector2 _lastWarpPos;
    private float _warpEchoTimeRemaining;
    private Vector2 _prevDispatchedCursorPos;
    private bool _hasPrevDispatchedCursorPos;

    public GamepadGodotDriver()
    {
        Layer = 30;
    }

    public override void _Ready()
    {
        _reticleCanvas = new HbGpuCanvas
        {
            Name = "GamepadReticleCanvas",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false
        };
        _reticleCanvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_reticleCanvas);

        RefreshConnectedDevices();
        Input.JoyConnectionChanged += OnJoyConnectionChanged;
    }

    public override void _ExitTree()
    {
        Input.JoyConnectionChanged -= OnJoyConnectionChanged;
    }

    public GamepadRawSnapshot PollRawSnapshot()
    {
        if (_connectedDevices.Count == 0)
        {
            _activeDeviceId = -1;
            return GamepadRawSnapshot.Disconnected;
        }

        if (_activeDeviceId >= 0 && _connectedDevices.Contains(_activeDeviceId))
        {
            GamepadRawSnapshot currentSnap = ReadDeviceSnapshot(_activeDeviceId);
            if (GamepadControllerState.HasRawActivity(in currentSnap))
            {
                return currentSnap;
            }

            if (_connectedDevices.Count > 1)
            {
                for (int i = 0; i < _connectedDevices.Count; i++)
                {
                    int candidateId = _connectedDevices[i];
                    if (candidateId == _activeDeviceId)
                    {
                        continue;
                    }
                    GamepadRawSnapshot candidateSnap = ReadDeviceSnapshot(candidateId);
                    if (GamepadControllerState.HasRawActivity(in candidateSnap))
                    {
                        _activeDeviceId = candidateId;
                        return candidateSnap;
                    }
                }
            }

            return currentSnap;
        }

        int fallbackId = _connectedDevices[0];
        for (int i = 0; i < _connectedDevices.Count; i++)
        {
            int candidateId = _connectedDevices[i];
            GamepadRawSnapshot candidateSnap = ReadDeviceSnapshot(candidateId);
            if (GamepadControllerState.HasRawActivity(in candidateSnap))
            {
                _activeDeviceId = candidateId;
                return candidateSnap;
            }
            if (!Input.IsJoyKnown(fallbackId) && Input.IsJoyKnown(candidateId))
            {
                fallbackId = candidateId;
            }
        }

        _activeDeviceId = fallbackId;
        return ReadDeviceSnapshot(_activeDeviceId);
    }

    public bool IsSyntheticOrWarpEvent(InputEvent @event)
    {
        ulong id = @event.GetInstanceId();
        if (id != 0)
        {
            for (int i = 0; i < SyntheticIdRingCapacity; i++)
            {
                if (_syntheticEventIds[i] == id)
                {
                    return true;
                }
            }
        }

        if (_warpEchoTimeRemaining > 0f && @event is InputEventMouseMotion mm)
        {
            if (mm.Position.DistanceTo(_lastWarpPos) <= WarpEchoMaxDistancePx)
            {
                return true;
            }
        }

        return false;
    }

    public void DispatchUiStep(
        Viewport viewport,
        in GamepadUiCursorStep step,
        GamepadControllerState state,
        float realDt)
    {
        if (float.IsFinite(realDt) && realDt > 0f)
        {
            _warpEchoTimeRemaining = MathF.Max(0f, _warpEchoTimeRemaining - realDt);
        }

        Vector2 pos = new(step.CursorX, step.CursorY);
        MouseButtonMask mask = BuildButtonMask(state);

        if (step.CursorMoved)
        {
            Vector2 rel = _hasPrevDispatchedCursorPos ? pos - _prevDispatchedCursorPos : Vector2.Zero;
            _prevDispatchedCursorPos = pos;
            _hasPrevDispatchedCursorPos = true;

            _lastWarpPos = pos;
            _warpEchoTimeRemaining = WarpEchoWindowSec;
            viewport.WarpMouse(pos);

            var mm = new InputEventMouseMotion
            {
                Position = pos,
                GlobalPosition = pos,
                Relative = rel,
                ButtonMask = mask
            };
            DispatchSynthetic(mm);
        }

        if (step.LeftButtonPressed)
        {
            DispatchSyntheticMouseButton(MouseButton.Left, pressed: true, pos, mask);
        }
        if (step.LeftButtonReleased)
        {
            DispatchSyntheticMouseButton(MouseButton.Left, pressed: false, pos, mask);
        }
        if (step.RightButtonPressed)
        {
            DispatchSyntheticMouseButton(MouseButton.Right, pressed: true, pos, mask);
        }
        if (step.RightButtonReleased)
        {
            DispatchSyntheticMouseButton(MouseButton.Right, pressed: false, pos, mask);
        }

        if (step.ScrollWheelDelta != 0)
        {
            MouseButton wheelBtn = step.ScrollWheelDelta < 0 ? MouseButton.WheelUp : MouseButton.WheelDown;
            int steps = Math.Clamp(Math.Abs(step.ScrollWheelDelta), 1, 8);
            for (int i = 0; i < steps; i++)
            {
                DispatchSyntheticMouseButton(wheelBtn, pressed: true, pos, mask, factor: 1f);
                DispatchSyntheticMouseButton(wheelBtn, pressed: false, pos, mask, factor: 1f);
            }
        }
    }

    public void DispatchSyntheticEscape()
    {
        var press = new InputEventKey
        {
            Keycode = Key.Escape,
            PhysicalKeycode = Key.Escape,
            Pressed = true,
            Echo = false
        };
        DispatchSynthetic(press);

        var release = new InputEventKey
        {
            Keycode = Key.Escape,
            PhysicalKeycode = Key.Escape,
            Pressed = false,
            Echo = false
        };
        DispatchSynthetic(release);
    }

    public void ReleaseSyntheticMouseButtons(GamepadControllerState state)
    {
        state.ReleaseHeldSyntheticMouseButtons(out bool releaseLeft, out bool releaseRight);
        if (!releaseLeft && !releaseRight)
        {
            return;
        }

        Vector2 pos = new(state.CursorX, state.CursorY);
        if (releaseLeft)
        {
            DispatchSyntheticMouseButton(MouseButton.Left, pressed: false, pos, BuildButtonMask(state));
        }
        if (releaseRight)
        {
            DispatchSyntheticMouseButton(MouseButton.Right, pressed: false, pos, BuildButtonMask(state));
        }
    }

    public void UpdateReticleVisual(bool visible, float x, float y, bool lmbHeld)
    {
        if (_reticleCanvas is null || !IsInsideTree())
        {
            return;
        }

        if (!visible)
        {
            if (_reticleDrawn)
            {
                _reticleCanvas.BeginFrame();
                _reticleCanvas.EndFrameAndSubmit();
                _reticleCanvas.Visible = false;
                _reticleDrawn = false;
                _lastReticleX = float.NaN;
                _lastReticleY = float.NaN;
            }
            return;
        }

        if (_reticleDrawn &&
            MathF.Abs(x - _lastReticleX) <= 0.05f &&
            MathF.Abs(y - _lastReticleY) <= 0.05f &&
            lmbHeld == _lastReticleLmbHeld)
        {
            return;
        }

        _reticleCanvas.Visible = true;
        _reticleCanvas.BeginFrame();

        float r = lmbHeld ? 10.5f : 12.0f;
        Color accent = lmbHeld ? ReticleDragAmber : ReticleCyan;

        _reticleCanvas.DrawCircleRing(x, y, r + 1.5f, 2.2f, ReticleShadow);
        _reticleCanvas.DrawCircleRing(x, y, r, 1.8f, accent);

        const float tickLen = 4.5f;
        const float tickThick = 1.6f;
        float tickOffset = r + 3.0f;
        _reticleCanvas.DrawRectFilled(x - tickThick * 0.5f, y - tickOffset - tickLen, tickThick, tickLen, accent);
        _reticleCanvas.DrawRectFilled(x - tickThick * 0.5f, y + tickOffset, tickThick, tickLen, accent);
        _reticleCanvas.DrawRectFilled(x - tickOffset - tickLen, y - tickThick * 0.5f, tickLen, tickThick, accent);
        _reticleCanvas.DrawRectFilled(x + tickOffset, y - tickThick * 0.5f, tickLen, tickThick, accent);

        _reticleCanvas.EndFrameAndSubmit();
        _reticleDrawn = true;
        _lastReticleX = x;
        _lastReticleY = y;
        _lastReticleLmbHeld = lmbHeld;
    }

    private void OnJoyConnectionChanged(long device, bool connected)
    {
        RefreshConnectedDevices();
        if (!connected && _activeDeviceId == (int)device)
        {
            _activeDeviceId = -1;
        }
    }

    private void RefreshConnectedDevices()
    {
        _connectedDevices.Clear();
        Godot.Collections.Array<int> pads = Input.GetConnectedJoypads();
        for (int i = 0; i < pads.Count; i++)
        {
            _connectedDevices.Add(pads[i]);
        }
    }

    private static GamepadRawSnapshot ReadDeviceSnapshot(int deviceId)
    {
        float lx = Input.GetJoyAxis(deviceId, JoyAxis.LeftX);
        float ly = Input.GetJoyAxis(deviceId, JoyAxis.LeftY);
        float rx = Input.GetJoyAxis(deviceId, JoyAxis.RightX);
        float ry = Input.GetJoyAxis(deviceId, JoyAxis.RightY);
        float lt = Input.GetJoyAxis(deviceId, JoyAxis.TriggerLeft);
        float rt = Input.GetJoyAxis(deviceId, JoyAxis.TriggerRight);

        GamepadButton buttons = GamepadButton.None;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.A)) buttons |= GamepadButton.A;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.B)) buttons |= GamepadButton.B;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.X)) buttons |= GamepadButton.X;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.Y)) buttons |= GamepadButton.Y;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.LeftShoulder)) buttons |= GamepadButton.LeftBumper;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.RightShoulder)) buttons |= GamepadButton.RightBumper;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.LeftStick)) buttons |= GamepadButton.LeftStick;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.RightStick)) buttons |= GamepadButton.RightStick;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.Back)) buttons |= GamepadButton.Back;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.Start)) buttons |= GamepadButton.Start;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.DpadUp)) buttons |= GamepadButton.DpadUp;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.DpadDown)) buttons |= GamepadButton.DpadDown;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.DpadLeft)) buttons |= GamepadButton.DpadLeft;
        if (Input.IsJoyButtonPressed(deviceId, JoyButton.DpadRight)) buttons |= GamepadButton.DpadRight;

        return new GamepadRawSnapshot(
            Connected: true,
            LeftX: lx,
            LeftY: ly,
            RightX: rx,
            RightY: ry,
            LeftTrigger: lt,
            RightTrigger: rt,
            Buttons: buttons);
    }

    private void DispatchSyntheticMouseButton(
        MouseButton button,
        bool pressed,
        Vector2 pos,
        MouseButtonMask mask,
        float factor = 0f)
    {
        var mb = new InputEventMouseButton
        {
            ButtonIndex = button,
            Pressed = pressed,
            Position = pos,
            GlobalPosition = pos,
            ButtonMask = mask,
            Factor = factor
        };
        DispatchSynthetic(mb);
    }

    private void DispatchSynthetic(InputEvent ev)
    {
        _syntheticEventIds[_syntheticIdWriteIdx] = ev.GetInstanceId();
        _syntheticIdWriteIdx = (_syntheticIdWriteIdx + 1) % SyntheticIdRingCapacity;
        Input.ParseInputEvent(ev);
    }

    private static MouseButtonMask BuildButtonMask(GamepadControllerState state)
    {
        MouseButtonMask mask = 0;
        if (state.IsSyntheticLeftButtonHeld) mask |= MouseButtonMask.Left;
        if (state.IsSyntheticRightButtonHeld) mask |= MouseButtonMask.Right;
        return mask;
    }
}
