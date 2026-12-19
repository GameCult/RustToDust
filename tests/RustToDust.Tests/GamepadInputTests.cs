using System;
using RustToDust.Client;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class GamepadInputTests
{
    private static GamepadRawSnapshot MakePad(
        float lx = 0f,
        float ly = 0f,
        float rx = 0f,
        float ry = 0f,
        float lt = 0f,
        float rt = 0f,
        GamepadButton buttons = GamepadButton.None,
        bool connected = true) =>
        new(connected, lx, ly, rx, ry, lt, rt, buttons);

    [Fact]
    public void RadialDeadzone_AndDiagonalUnitCircleClamp_AreRespected()
    {
        // Inside 0.15 move deadzone (diagonal magnitude ~0.1414 < 0.15) -> exactly zero
        GamepadControllerState.ShapeRadialStick(
            0.10f, 0.10f,
            GamepadControllerState.MoveDeadzone,
            GamepadControllerState.MoveExponent,
            out float dzX, out float dzY);
        Assert.Equal(0f, dzX);
        Assert.Equal(0f, dzY);

        // Inside 0.14 aim deadzone (0.098, 0.098 -> mag ~0.1386 < 0.14) -> exactly zero
        GamepadControllerState.ShapeRadialStick(
            0.098f, 0.098f,
            GamepadControllerState.AimDeadzone,
            GamepadControllerState.AimExponent,
            out float aimDzX, out float aimDzY);
        Assert.Equal(0f, aimDzX);
        Assert.Equal(0f, aimDzY);

        // Square-gate full diagonal (1, 1) clamps radially to unit circle (length == 1)
        GamepadControllerState.ShapeRadialStick(
            1.0f, 1.0f,
            GamepadControllerState.MoveDeadzone,
            GamepadControllerState.MoveExponent,
            out float sqMoveX, out float sqMoveY);
        float moveMag = MathF.Sqrt(sqMoveX * sqMoveX + sqMoveY * sqMoveY);
        Assert.InRange(moveMag, 0.9999f, 1.0001f);
        Assert.InRange(sqMoveX, 0.706f, 0.708f);
        Assert.InRange(sqMoveY, 0.706f, 0.708f);

        GamepadControllerState.ShapeRadialStick(
            1.0f, -1.0f,
            GamepadControllerState.AimDeadzone,
            GamepadControllerState.AimExponent,
            out float sqAimX, out float sqAimY);
        float aimMag = MathF.Sqrt(sqAimX * sqAimX + sqAimY * sqAimY);
        Assert.InRange(aimMag, 0.9999f, 1.0001f);
    }

    [Fact]
    public void AimCurve_FollowsQuadraticExponent_AndScalesWithOpticalZoom()
    {
        var pad = new GamepadControllerState();
        float rawX = 0.57f; // (0.57 - 0.14) / 0.86 = 0.50 -> 0.50^2 = 0.25
        float dt = 0.02f;

        OpticalZoomState zoom = default;
        zoom.Reset(); // 1x
        float scale1x = zoom.SensitivityScale;
        var snap1x = pad.StepCombat(MakePad(rx: rawX), dt, scale1x);

        zoom.CycleNext(); // 2x
        zoom.Step(5f, true);
        float scale2x = zoom.SensitivityScale;
        var snap2x = pad.StepCombat(MakePad(rx: rawX), dt, scale2x);

        zoom.CycleNext(); // 4x
        zoom.Step(5f, true);
        float scale4x = zoom.SensitivityScale;
        var snap4x = pad.StepCombat(MakePad(rx: rawX), dt, scale4x);

        float expected1x = -0.25f * GamepadControllerState.AimYawRateRadPerSec * scale1x * dt;
        Assert.InRange(snap1x.AimDeltaYawRad, expected1x - 1e-4f, expected1x + 1e-4f);
        Assert.Equal(0f, snap1x.AimDeltaPitchRad);

        Assert.True(scale2x < scale1x);
        Assert.True(scale4x < scale2x);
        Assert.InRange(snap2x.AimDeltaYawRad / snap1x.AimDeltaYawRad, (scale2x / scale1x) - 1e-3f, (scale2x / scale1x) + 1e-3f);
        Assert.InRange(snap4x.AimDeltaYawRad / snap1x.AimDeltaYawRad, (scale4x / scale1x) - 1e-3f, (scale4x / scale1x) + 1e-3f);

        // Up on right stick (negative RightY) decreases pitch (looks upward, matching mouse Up)
        var pitchUp = pad.StepCombat(MakePad(ry: -1.0f), dt, 1f);
        Assert.True(pitchUp.AimDeltaPitchRad < 0f);
    }

    [Fact]
    public void TriggerSchmittHysteresis_PressesAt030_AndReleasesAt018()
    {
        var pad = new GamepadControllerState();

        // Below 0.30 -> not pressed
        var s0 = pad.StepCombat(MakePad(rt: 0.25f, lt: 0.29f), 0.016f, 1f);
        Assert.False(s0.RightTriggerPressed);
        Assert.False(s0.LeftTriggerPressed);
        Assert.Equal(0, s0.FireGroupMask);

        // At 0.30 -> pressed
        var s1 = pad.StepCombat(MakePad(rt: 0.30f, lt: 0.35f), 0.016f, 1f);
        Assert.True(s1.RightTriggerPressed);
        Assert.True(s1.LeftTriggerPressed);
        Assert.Equal((1 << 0) | (1 << 1), s1.FireGroupMask);

        // Drops to 0.22 (between 0.18 and 0.30) -> remains held
        var s2 = pad.StepCombat(MakePad(rt: 0.22f, lt: 0.19f), 0.016f, 1f);
        Assert.True(s2.RightTriggerPressed);
        Assert.True(s2.LeftTriggerPressed);

        // Drops to 0.18 -> releases cleanly
        var s3 = pad.StepCombat(MakePad(rt: 0.18f, lt: 0.18f), 0.016f, 1f);
        Assert.False(s3.RightTriggerPressed);
        Assert.False(s3.LeftTriggerPressed);
        Assert.Equal(0, s3.FireGroupMask);
    }

    [Fact]
    public void ZeroKeyboardMouseInterference_WhenGamepadAtRest()
    {
        var pad = new GamepadControllerState();
        var restSnap = pad.StepCombat(
            MakePad(lx: 0.08f, ly: -0.09f, rx: 0.05f, ry: -0.06f, lt: 0.10f, rt: 0.12f),
            0.016f,
            1f);

        Assert.False(restSnap.HasActiveStickOrTrigger);
        Assert.False(pad.UsingGamepadPrompts);

        var kbInput = new PlayerInput(
            Throttle: 1.0f,
            Steer: -0.65f,
            AimWorldX: 120f,
            AimWorldZ: -45f,
            Fire: true,
            InteractPickup: true,
            Brake: false,
            AimWorldY: 14f,
            VerticalThrottle: 0.5f,
            FireGroupMask: 1 << 2,
            TargetOp: TargetSelectionOp.SelectNearest,
            TargetOpSeq: 7,
            ExplicitTargetStableId: 42);

        var merged = GamepadControllerState.ComputeMergedCombatInput(in kbInput, in restSnap, Catalog.Jackal, inPod: false);
        Assert.Equal(kbInput, merged);
    }

    [Fact]
    public void GroundScramble_Brake_VtolAscendDescend_AndDropPod_MatchInvariants()
    {
        var pad = new GamepadControllerState();
        ChassisSpec groundSpec = Catalog.Jackal;
        ChassisSpec vtolSpec = Catalog.Jackal with { Mobility = MobilityKind.Vtol };
        var emptyKb = new PlayerInput(0f, 0f, 10f, 20f, Fire: false, InteractPickup: false, Brake: false);

        // 1. Ground A with neutral stick -> Brake == true (no scramble)
        var aNeutral = pad.StepCombat(MakePad(buttons: GamepadButton.A), 0.016f, 1f);
        var mergedNeutral = GamepadControllerState.ComputeMergedCombatInput(in emptyKb, in aNeutral, groundSpec, inPod: false);
        Assert.True(mergedNeutral.Brake);
        Assert.Equal(1f, mergedNeutral.VerticalThrottle);

        // 2. Ground A + LeftStick forward -> ContenderScramble clears Brake
        var aScramble = pad.StepCombat(MakePad(ly: -0.9f, buttons: GamepadButton.A), 0.016f, 1f);
        var mergedScramble = GamepadControllerState.ComputeMergedCombatInput(in emptyKb, in aScramble, groundSpec, inPod: false);
        Assert.True(mergedScramble.Throttle > 0.5f);
        Assert.Equal(1f, mergedScramble.VerticalThrottle);
        Assert.True(ContenderScramble.IsScrambleCommanded(groundSpec, mergedScramble.VerticalThrottle, mergedScramble.Throttle, mergedScramble.Steer));
        Assert.False(mergedScramble.Brake);

        // 3. Ground B + LeftStick -> Handbrake stays true
        var bBrake = pad.StepCombat(MakePad(lx: 0.8f, ly: -0.7f, buttons: GamepadButton.B), 0.016f, 1f);
        var mergedHandbrake = GamepadControllerState.ComputeMergedCombatInput(in emptyKb, in bBrake, groundSpec, inPod: false);
        Assert.True(mergedHandbrake.Brake);
        Assert.Equal(0f, mergedHandbrake.VerticalThrottle);

        // 4. VTOL A ascends (+1, no brake) and B descends (-1, no brake)
        var vtolUp = GamepadControllerState.ComputeMergedCombatInput(in emptyKb, in aNeutral, vtolSpec, inPod: false);
        Assert.Equal(1f, vtolUp.VerticalThrottle);
        Assert.False(vtolUp.Brake);

        var vtolDown = GamepadControllerState.ComputeMergedCombatInput(in emptyKb, in bBrake, vtolSpec, inPod: false);
        Assert.Equal(-1f, vtolDown.VerticalThrottle);
        Assert.False(vtolDown.Brake);

        // 5. Drop Pod steers via LS while suppressing fire/brake/vertical
        var podInputs = pad.StepCombat(MakePad(lx: 0.6f, ly: -0.8f, rt: 1f, buttons: GamepadButton.A | GamepadButton.LeftBumper), 0.016f, 1f);
        var mergedPod = GamepadControllerState.ComputeMergedCombatInput(in emptyKb, in podInputs, groundSpec, inPod: true);
        Assert.True(mergedPod.Throttle > 0f);
        Assert.True(mergedPod.Steer > 0f);
        Assert.Equal(0f, mergedPod.VerticalThrottle);
        Assert.False(mergedPod.Brake);
        Assert.False(mergedPod.Fire);
        Assert.Equal(0, mergedPod.FireGroupMask);
    }

    [Fact]
    public void UiToCombatTransition_SuppressesHeldButtonsAndTriggersUntilReleased()
    {
        var pad = new GamepadControllerState();

        // Enter UI mode and press A + RT (e.g. clicking Resume while resting finger on RT)
        _ = pad.StepUiCursor(MakePad(), 0.016f, 1280f, 720f, 640f, 360f);
        var uiClick = pad.StepUiCursor(MakePad(rt: 0.9f, buttons: GamepadButton.A), 0.016f, 1280f, 720f, 640f, 360f);
        Assert.True(uiClick.LeftButtonPressed);
        Assert.True(uiClick.LeftButtonHeld);

        // Transition immediately to Combat while A and RT are STILL held -> suppressed!
        var combatFrame1 = pad.StepCombat(MakePad(rt: 0.9f, buttons: GamepadButton.A), 0.016f, 1f);
        Assert.False(combatFrame1.AscendHeld);
        Assert.False(combatFrame1.RightTriggerPressed);
        Assert.Equal(0, combatFrame1.FireGroupMask);

        // Release A while RT stays held -> RT remains suppressed, A suppression clears
        var combatFrame2 = pad.StepCombat(MakePad(rt: 0.9f, buttons: GamepadButton.None), 0.016f, 1f);
        Assert.False(combatFrame2.AscendHeld);
        Assert.False(combatFrame2.RightTriggerPressed);

        // Release RT -> both clear
        var combatFrame3 = pad.StepCombat(MakePad(rt: 0.0f, buttons: GamepadButton.None), 0.016f, 1f);
        Assert.False(combatFrame3.RightTriggerPressed);

        // Next press of A and RT works normally in Combat
        var combatFrame4 = pad.StepCombat(MakePad(rt: 0.8f, buttons: GamepadButton.A), 0.016f, 1f);
        Assert.True(combatFrame4.AscendHeld);
        Assert.True(combatFrame4.RightTriggerPressed);
        Assert.Equal(1 << 0, combatFrame4.FireGroupMask);
    }

    [Fact]
    public void VirtualCursor_SupportsDragDrop_RightClick_DpadNudge_Scroll_AndCleanRelease()
    {
        var pad = new GamepadControllerState();

        // Idle in UI -> virtual cursor stays hidden
        var idle = pad.StepUiCursor(MakePad(), 0.016f, 1280f, 720f, 500f, 300f);
        Assert.False(idle.VirtualCursorVisible);
        Assert.False(idle.CursorMoved);

        // Press A to start drag, then move LS right + down while holding A
        var pressA = pad.StepUiCursor(MakePad(buttons: GamepadButton.A), 0.016f, 1280f, 720f, 500f, 300f);
        Assert.True(pressA.VirtualCursorVisible);
        Assert.True(pressA.LeftButtonPressed);
        Assert.True(pressA.LeftButtonHeld);
        Assert.False(pressA.LeftButtonReleased);

        var dragStep = pad.StepUiCursor(MakePad(lx: 1.0f, ly: 0.0f, buttons: GamepadButton.A), 0.1f, 1280f, 720f, 500f, 300f);
        Assert.True(dragStep.CursorMoved);
        Assert.True(dragStep.LeftButtonHeld);
        Assert.False(dragStep.LeftButtonPressed);
        Assert.InRange(dragStep.CursorX, 575f, 577f); // 500 + 760 * 0.1 = 576
        Assert.Equal(300f, dragStep.CursorY);

        // Release A -> drop
        var dropStep = pad.StepUiCursor(MakePad(buttons: GamepadButton.None), 0.016f, 1280f, 720f, 576f, 300f);
        Assert.True(dropStep.LeftButtonReleased);
        Assert.False(dropStep.LeftButtonHeld);

        // D-pad 14px precision nudge
        var nudge = pad.StepUiCursor(MakePad(buttons: GamepadButton.DpadLeft | GamepadButton.DpadUp), 0.016f, 1280f, 720f, 576f, 300f);
        Assert.True(nudge.CursorMoved);
        Assert.Equal(562f, nudge.CursorX);
        Assert.Equal(286f, nudge.CursorY);

        // Right-stick Y scroll wheel
        var scrollDown = pad.StepUiCursor(MakePad(ry: 1.0f), 0.25f, 1280f, 720f, 562f, 286f);
        Assert.True(scrollDown.ScrollWheelDelta > 0);
        var scrollUp = pad.StepUiCursor(MakePad(ry: -1.0f), 0.25f, 1280f, 720f, 562f, 286f);
        Assert.True(scrollUp.ScrollWheelDelta < 0);

        // Hold X (RMB) and trigger KB+M takeover -> releases held synthetic button cleanly
        var pressX = pad.StepUiCursor(MakePad(buttons: GamepadButton.X), 0.016f, 1280f, 720f, 562f, 286f);
        Assert.True(pressX.RightButtonPressed);
        Assert.True(pad.IsSyntheticRightButtonHeld);

        pad.ReleaseHeldSyntheticMouseButtons(out bool relL, out bool relR);
        pad.NotifyKeyboardOrMouseActivity();
        Assert.False(relL);
        Assert.True(relR);
        Assert.False(pad.VirtualCursorVisible);
        Assert.False(pad.UsingGamepadPrompts);
        Assert.False(pad.IsSyntheticRightButtonHeld);
    }

    [Fact]
    public void CombatFireGroups_AndEdgeActions_MapCorrectly()
    {
        var pad = new GamepadControllerState();
        var s = pad.StepCombat(
            MakePad(
                rt: 0.9f,
                lt: 0.9f,
                buttons: GamepadButton.RightBumper | GamepadButton.LeftBumper | GamepadButton.DpadUp |
                         GamepadButton.X | GamepadButton.Y | GamepadButton.RightStick |
                         GamepadButton.LeftStick | GamepadButton.Back | GamepadButton.Start),
            0.016f,
            1f);

        byte expectedMask = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | WeaponGroupRules.AlphaStrikeBit;
        Assert.Equal(expectedMask, s.FireGroupMask);
        Assert.True(s.Edges.Interact);
        Assert.True(s.Edges.OpticalZoom);
        Assert.Equal(TargetSelectionOp.SelectUnderReticle, s.Edges.TargetOp);
        Assert.True(s.Edges.TargetLockPreferReticle);
        Assert.True(s.Edges.CameraZoomCycle);
        Assert.True(s.Edges.ToggleGarage);
        Assert.True(s.Edges.Pause);
        Assert.True(s.Edges.CancelKillCam);

        // Holding same buttons on next frame does NOT re-trigger edge actions
        var held = pad.StepCombat(
            MakePad(
                rt: 0.9f,
                lt: 0.9f,
                buttons: GamepadButton.RightBumper | GamepadButton.LeftBumper | GamepadButton.DpadUp |
                         GamepadButton.X | GamepadButton.Y | GamepadButton.RightStick |
                         GamepadButton.LeftStick | GamepadButton.Back | GamepadButton.Start),
            0.016f,
            1f);
        Assert.False(held.Edges.Interact);
        Assert.False(held.Edges.OpticalZoom);
        Assert.Equal(TargetSelectionOp.None, held.Edges.TargetOp);
        Assert.False(held.Edges.CameraZoomCycle);
        Assert.False(held.Edges.ToggleGarage);
        Assert.False(held.Edges.Pause);
    }

    [Fact]
    public void KnownGamepadFilter_SkipsUnknownDevicesWithNonzeroAxes_AndAllowsRealGamepadClaim()
    {
        var noisyUnknown = MakePad(ly: -1.0f, rt: 1.0f, buttons: GamepadButton.A);
        var idleKnown = MakePad();
        var activeKnown = MakePad(lx: 0.75f, buttons: GamepadButton.A);

        // 1. Unknown device at index 0 with resting nonzero axes + idle known device at index 1 -> picks 1, zero phantom activity
        int activeId = -1;
        GamepadDeviceCandidate[] onlyNoisyPlusIdle =
        [
            new(0, IsKnown: false, noisyUnknown),
            new(1, IsKnown: true, idleKnown)
        ];
        var snap1 = GamepadControllerState.SelectActiveDevice(onlyNoisyPlusIdle, ref activeId);
        Assert.Equal(1, activeId);
        Assert.False(GamepadControllerState.HasRawActivity(in snap1));

        // 2. Active known device idle + active known device 2 -> switches to 2 despite noisy unknown device 0
        GamepadDeviceCandidate[] withSecondKnown =
        [
            new(0, IsKnown: false, noisyUnknown),
            new(1, IsKnown: true, idleKnown),
            new(2, IsKnown: true, activeKnown)
        ];
        var snap2 = GamepadControllerState.SelectActiveDevice(withSecondKnown, ref activeId);
        Assert.Equal(2, activeId);
        Assert.Equal(activeKnown, snap2);

        // 3. Previously active device becomes unknown -> evicted cleanly to known device 1
        activeId = 0;
        var snap3 = GamepadControllerState.SelectActiveDevice(onlyNoisyPlusIdle, ref activeId);
        Assert.Equal(1, activeId);
        Assert.Equal(idleKnown, snap3);

        // 4. Only unknown device(s) connected -> Disconnected, activeDeviceId == -1
        GamepadDeviceCandidate[] unknownOnly = [new(0, IsKnown: false, noisyUnknown)];
        var snap4 = GamepadControllerState.SelectActiveDevice(unknownOnly, ref activeId);
        Assert.Equal(-1, activeId);
        Assert.Equal(GamepadRawSnapshot.Disconnected, snap4);
    }

    [Fact]
    public void WarpEchoFilter_TicksDownAcrossFrames_AndClearsCleanlyOnExpiry()
    {
        var filter = default(GamepadWarpEchoFilter);
        filter.Arm(640f, 360f);

        Assert.True(filter.IsActive);
        Assert.Equal(GamepadWarpEchoFilter.WindowSec, filter.TimeRemaining);

        // Immediately after UI->Combat exit (within 0.12s window), deferred WarpMouse echo at center is filtered
        filter.Tick(0.016f);
        Assert.True(filter.IsActive);
        Assert.True(filter.Matches(640f, 360f));
        Assert.True(filter.Matches(641.5f, 361.5f));
        Assert.False(filter.Matches(644f, 360f));

        // Additional combat ticks drive timer past 0.12s and clear cleanly
        filter.Tick(0.05f);
        Assert.True(filter.IsActive);
        filter.Tick(0.06f);
        Assert.False(filter.IsActive);
        Assert.Equal(0f, filter.TimeRemaining);
        Assert.False(filter.Matches(640f, 360f));
    }

    [Fact]
    public void SyntheticDragRelease_RemainsHeldOnBackOrStart_UntilExplicitRelease()
    {
        var pad = new GamepadControllerState();
        _ = pad.StepUiCursor(MakePad(), 0.016f, 1280f, 720f, 400f, 500f);

        var startDrag = pad.StepUiCursor(MakePad(buttons: GamepadButton.A), 0.016f, 1280f, 720f, 400f, 500f);
        Assert.True(startDrag.LeftButtonPressed);
        Assert.True(pad.IsSyntheticLeftButtonHeld);

        var closeWithBackMidDrag = pad.StepUiCursor(
            MakePad(lx: 0.8f, buttons: GamepadButton.A | GamepadButton.Back),
            0.05f, 1280f, 720f, 400f, 500f);
        Assert.True(closeWithBackMidDrag.ToggleGaragePressed);
        Assert.True(closeWithBackMidDrag.LeftButtonHeld);
        Assert.False(closeWithBackMidDrag.LeftButtonReleased);
        Assert.True(pad.IsSyntheticLeftButtonHeld);

        // Caller cancels active drag first, then releases synthetic mouse buttons
        pad.ReleaseHeldSyntheticMouseButtons(out bool relL, out bool relR);
        Assert.True(relL);
        Assert.False(relR);
        Assert.False(pad.IsSyntheticLeftButtonHeld);

        // Second release is a no-op
        pad.ReleaseHeldSyntheticMouseButtons(out bool relL2, out bool relR2);
        Assert.False(relL2);
        Assert.False(relR2);
    }

    [Fact]
    public void StepCombat_WithInputBindings_HonorsReboundButtonsTriggersAndHeal()
    {
        var bindings = new InputBindings();
        // Rebind FireGroup1 -> RightBumper, UseRepairPatch -> X, Interact -> Y
        Assert.True(bindings.TryRebind(InputActionId.FireGroup1, InputBindings.SlotGamepad, InputBindingCode.FromGamepadButton(CanonicalGamepadButton.RightBumper), out _, persist: false));
        Assert.True(bindings.TryRebind(InputActionId.UseRepairPatch, InputBindings.SlotGamepad, InputBindingCode.FromGamepadButton(CanonicalGamepadButton.X), out _, persist: false));
        Assert.True(bindings.TryRebind(InputActionId.Interact, InputBindings.SlotGamepad, InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Y), out _, persist: false));

        var pad = new GamepadControllerState();
        var snap = pad.StepCombat(
            MakePad(
                lx: 0.5f,
                ly: -0.8f,
                rx: 0.6f,
                lt: 0.9f,
                buttons: GamepadButton.RightBumper | GamepadButton.X | GamepadButton.Y | GamepadButton.A),
            0.016f,
            1f,
            bindings);

        Assert.True(snap.MoveThrottle > 0.3f);
        Assert.True(snap.MoveSteer > 0.1f);
        Assert.True(snap.AimDeltaYawRad < 0f);
        // FireGroup1 (rebound to RB) + FireGroup2 (default LT) both fire
        Assert.Equal((1 << 0) | (1 << 1), snap.FireGroupMask);
        Assert.True(snap.AscendHeld);
        Assert.True(snap.Edges.UseRepairPatch);
        Assert.False(snap.Edges.UseNanokit);
        Assert.True(snap.Edges.Interact);
        Assert.False(snap.Edges.ToggleGarage);
    }

    [Fact]
    public void StepUiCursor_HonorsReboundToggleGarage_AndSyncRawButtonsPreventsCaptureLeak()
    {
        var bindings = new InputBindings();
        var pad = new GamepadControllerState();

        // Enter UI mode cleanly
        _ = pad.StepUiCursor(MakePad(), 0.016f, 1280f, 720f, 640f, 360f, bindings);

        // Default ToggleGarage is GP Y (not hardcoded Back)
        var backStep = pad.StepUiCursor(MakePad(buttons: GamepadButton.Back), 0.016f, 1280f, 720f, 640f, 360f, bindings);
        Assert.False(backStep.ToggleGaragePressed);

        var yStep = pad.StepUiCursor(MakePad(buttons: GamepadButton.Y), 0.016f, 1280f, 720f, 640f, 360f, bindings);
        Assert.True(yStep.ToggleGaragePressed);

        // Rebind ToggleGarage -> LeftBumper, verify LB toggles garage in UI mode
        Assert.True(bindings.TryRebind(InputActionId.ToggleGarage, InputBindings.SlotGamepad, InputBindingCode.FromGamepadButton(CanonicalGamepadButton.LeftBumper), out _, persist: false));
        _ = pad.StepUiCursor(MakePad(), 0.016f, 1280f, 720f, 640f, 360f, bindings);
        var lbStep = pad.StepUiCursor(MakePad(buttons: GamepadButton.LeftBumper), 0.016f, 1280f, 720f, 640f, 360f, bindings);
        Assert.True(lbStep.ToggleGaragePressed);

        // Simulate capture ending on GP START / GP B / GP A -> SyncRawButtonsWithoutEdges prevents leaked UI edges
        _ = pad.StepUiCursor(MakePad(), 0.016f, 1280f, 720f, 640f, 360f, bindings);
        var captureFinishRaw = MakePad(buttons: GamepadButton.Start | GamepadButton.B | GamepadButton.A);
        pad.SyncRawButtonsWithoutEdges(in captureFinishRaw);

        var afterCapture = pad.StepUiCursor(in captureFinishRaw, 0.016f, 1280f, 720f, 640f, 360f, bindings);
        Assert.False(afterCapture.PausePressed);
        Assert.False(afterCapture.EscapeOrBlurPressed);
        Assert.False(afterCapture.LeftButtonPressed);

        // Release all, then pressing START works normally again
        _ = pad.StepUiCursor(MakePad(), 0.016f, 1280f, 720f, 640f, 360f, bindings);
        var nextStart = pad.StepUiCursor(MakePad(buttons: GamepadButton.Start), 0.016f, 1280f, 720f, 640f, 360f, bindings);
        Assert.True(nextStart.PausePressed);
    }
}
