// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

using Prowl.PaperUI;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Windowing;
using Prowl.Vector;

namespace Prowl.Runtime;

public sealed class DefaultInputHandler : IInputHandler, IDisposable
{
    /// <summary>The platform window's keyboard, mouse and gamepads.</summary>
    public IPlatformInput Context { get; internal set; }

    // Enum.GetValues builds a new array on every call, and these are walked every frame.
    // Distinct drops aliases like D0, which would otherwise update the same key twice a frame and hide its press.
    private static readonly KeyCode[] s_keyCodes = [.. Enum.GetValues<KeyCode>().Distinct().Where(k => k != KeyCode.Unknown)];
    private static readonly MouseButton[] s_mouseButtons = [.. Enum.GetValues<MouseButton>().Where(b => b != MouseButton.Unknown)];
    private static readonly GamepadButton[] s_gamepadButtons = [.. Enum.GetValues<GamepadButton>().Where(b => b != GamepadButton.Unknown)];

    /// <summary>
    /// The system clipboard as text. Empty when the clipboard holds content that cannot be converted
    /// to text, such as an image, a file list or a shell object.
    /// </summary>
    public string Clipboard
    {
        get => Context.ClipboardText;
        set => Context.ClipboardText = value ?? "";
    }

    private Int2 _currentMousePos;
    private Int2 _prevMousePos;

    public Int2 PrevMousePosition => _prevMousePos;
    public Int2 MousePosition
    {
        get => _currentMousePos;
        set
        {
            _prevMousePos = value;
            _currentMousePos = value;
            Context.MousePosition = (Float2)value;
        }
    }
    public Float2 MouseDelta => (Float2)(_currentMousePos - _prevMousePos);
    public float MouseWheelDelta => Context.ScrollWheel.Y;
    public float MouseWheelDeltaX => Context.ScrollWheel.X;

    private Dictionary<KeyCode, bool> wasKeyPressed = [];
    private Dictionary<KeyCode, bool> isKeyPressed = [];
    private Dictionary<MouseButton, bool> wasMousePressed = [];
    private Dictionary<MouseButton, bool> isMousePressed = [];

    // Gamepad state tracking (per device)
    private Dictionary<int, Dictionary<GamepadButton, bool>> wasGamepadButtonPressed = [];
    private Dictionary<int, Dictionary<GamepadButton, bool>> isGamepadButtonPressed = [];

    private Queue<char> pressedChars { get; set; } = new();

    // Characters typed this frame, accumulated as KeyChar events arrive (during DoEvents) and cleared at
    // the frame boundary (BeginFrame). Unlike the pressedChars queue this is read non-destructively, so
    // any number of consumers - Paper, GameObject UI, user UI - can all see the same input each frame.
    private string _inputString = string.Empty;

    public event Action<KeyCode, bool> OnKeyEvent;
    public event Action<MouseButton, float, float, bool, bool> OnMouseEvent;

    public bool IsAnyKeyDown => isKeyPressed.ContainsValue(true);

    /// <summary>Creates the handler over a platform window's input.</summary>
    /// <param name="context">The window's keyboard, mouse and gamepads.</param>
    public DefaultInputHandler(IPlatformInput context)
    {
        Context = context;
        _prevMousePos = (Int2)context.MousePosition;
        _currentMousePos = (Int2)context.MousePosition;

        context.KeyChar += c => { pressedChars.Enqueue(c); _inputString += c; };

        UpdateKeyStates();
    }

    /// <summary>
    /// Drops the previous frame's typed characters, before DoEvents appends this frame's. Clearing here
    /// rather than in LateUpdate is what lets them survive the whole frame - the editor pumps the Game
    /// View's Paper during Render, which is after LateUpdate, so a clear there dropped every character
    /// before that Paper could see one.
    /// </summary>
    internal void BeginFrame()
    {
        _inputString = string.Empty;
        pressedChars.Clear();
    }

    internal void LateUpdate()
    {
        using FrameStatScope stats = FrameStats.Input.Scope();

        // Before sampling, so this frame reports the clamped position and the delta at the wall is zero
        ConfineCursor();

        _prevMousePos = _currentMousePos;
        _currentMousePos = (Int2)Context.MousePosition;
        if (!_prevMousePos.Equals(_currentMousePos))
        {
            MouseButton held = Down(isMousePressed, MouseButton.Left) ? MouseButton.Left
                : Down(isMousePressed, MouseButton.Right) ? MouseButton.Right
                : Down(isMousePressed, MouseButton.Middle) ? MouseButton.Middle
                : MouseButton.Unknown;
            OnMouseEvent?.Invoke(held, MousePosition.X, MousePosition.Y, false, true);
        }
        UpdateKeyStates();
    }

    // Update the state of each key
    private void UpdateKeyStates()
    {
        foreach (KeyCode key in s_keyCodes)
        {
            bool was = isKeyPressed.GetValueOrDefault(key);
            bool now = Context.IsKeyPressed(key);

            wasKeyPressed[key] = was;
            isKeyPressed[key] = now;
            if (was != now)
                OnKeyEvent?.Invoke(key, now);
        }

        foreach (MouseButton button in s_mouseButtons)
        {
            bool was = isMousePressed.GetValueOrDefault(button);
            bool now = Context.IsButtonPressed(button);

            wasMousePressed[button] = was;
            isMousePressed[button] = now;
            if (was != now)
                OnMouseEvent?.Invoke(button, MousePosition.X, MousePosition.Y, now, false);
        }

        // Update gamepad button states
        for (int gamepadIndex = 0; gamepadIndex < Context.Gamepads.Count; gamepadIndex++)
        {
            if (!Context.Gamepads[gamepadIndex].IsConnected)
                continue;

            if (!isGamepadButtonPressed.TryGetValue(gamepadIndex, out Dictionary<GamepadButton, bool>? now))
            {
                isGamepadButtonPressed[gamepadIndex] = now = [];
                wasGamepadButtonPressed[gamepadIndex] = [];
            }
            Dictionary<GamepadButton, bool> was = wasGamepadButtonPressed[gamepadIndex];

            IPlatformGamepad gamepad = Context.Gamepads[gamepadIndex];
            foreach (GamepadButton button in s_gamepadButtons)
            {
                was[button] = now.GetValueOrDefault(button);
                now[button] = gamepad.IsButtonPressed(button);
            }
        }
    }

    public char? GetPressedChar() => pressedChars.TryDequeue(out char c) ? c : null;

    public string InputString => _inputString;

    // TryGetValue (not the indexer) so an unmapped key/button - e.g. KeyCode.Unknown, which isn't in
    // the dictionaries - returns false instead of throwing KeyNotFoundException.
    private static bool Down(Dictionary<KeyCode, bool> map, KeyCode key) => map.TryGetValue(key, out bool v) && v;
    private static bool Down(Dictionary<MouseButton, bool> map, MouseButton btn) => map.TryGetValue(btn, out bool v) && v;

    public bool GetKey(KeyCode key) => Down(isKeyPressed, key);

    public bool GetKeyDown(KeyCode key) => Down(isKeyPressed, key) && !Down(wasKeyPressed, key);

    public bool GetKeyUp(KeyCode key) => !Down(isKeyPressed, key) && Down(wasKeyPressed, key);

    public bool GetMouseButton(int button) => Down(isMousePressed, (MouseButton)button);

    public bool GetMouseButtonDown(int button) => Down(isMousePressed, (MouseButton)button) && !Down(wasMousePressed, (MouseButton)button);

    public bool GetMouseButtonUp(int button) => !Down(isMousePressed, (MouseButton)button) && Down(wasMousePressed, (MouseButton)button);

    public void ApplyCursorState(bool visible, CursorLockMode mode)
    {
        CursorMode previous = Context.CursorMode;
        CursorMode next = mode == CursorLockMode.Locked
            ? CursorMode.Disabled
            : visible ? CursorMode.Normal : CursorMode.Hidden;

        if (previous == next)
            return;

        Context.CursorMode = next;

        // Leaving Disabled restores the real position, but the cached ones still hold the unbounded
        // virtual coordinate from while it was locked - without this the next MouseDelta is that jump.
        if (previous == CursorMode.Disabled)
            _prevMousePos = _currentMousePos = (Int2)Context.MousePosition;
    }

    // The platform cursor modes have no hidden-and-confined option, so hold the cursor inside the
    // bounds ourselves. Skip this while unfocused so alt-tabbing away doesn't fight for the pointer.
    private void ConfineCursor()
    {
        if (Input.CursorLockState != CursorLockMode.Confined || !Window.IsFocused)
            return;

        Int2 pos = (Int2)Context.MousePosition;
        Int2 clamped = Input.CursorConfineBounds.ClosestPointTo(pos);
        if (!clamped.Equals(pos))
            Context.MousePosition = (Float2)clamped;
    }

    public void SetCursorShape(PaperCursor shape, int miceIndex = 0)
    {
        // Only relevant while the cursor is visible; don't fight a locked/hidden cursor (FPS mode).
        if (Context.CursorMode != CursorMode.Normal)
            return;

        // There are no grab/help shapes, so those fall back to the hand or the arrow.
        Context.StandardCursor = shape switch
        {
            PaperCursor.Pointer or PaperCursor.Grab or PaperCursor.Grabbing => StandardCursor.Hand,
            PaperCursor.Text => StandardCursor.IBeam,
            PaperCursor.Crosshair => StandardCursor.Crosshair,
            PaperCursor.ResizeHorizontal => StandardCursor.HResize,
            PaperCursor.ResizeVertical => StandardCursor.VResize,
            PaperCursor.ResizeNWSE => StandardCursor.NwseResize,
            PaperCursor.ResizeNESW => StandardCursor.NeswResize,
            PaperCursor.ResizeAll => StandardCursor.ResizeAll,
            PaperCursor.NotAllowed => StandardCursor.NotAllowed,
            PaperCursor.Wait => StandardCursor.Wait,
            _ => StandardCursor.Default,
        };
    }

    // Gamepad methods implementation

    // Backends expose a fixed block of slots (16 under GLFW) whether or not anything is plugged into
    // them, so Context.Gamepads.Count is a capacity rather than a device count. Every other method here
    // already gates on IsGamepadConnected; this one now agrees with them.
    public int GetGamepadCount() => Context.Gamepads.Count(g => g.IsConnected);

    public int GetGamepadSlotCount() => Context.Gamepads.Count;

    public bool IsGamepadConnected(int gamepadIndex)
        => gamepadIndex >= 0 && gamepadIndex < Context.Gamepads.Count && Context.Gamepads[gamepadIndex].IsConnected;

    public bool GetGamepadButton(int gamepadIndex, GamepadButton button)
        => PadStates(gamepadIndex, out var now, out _) && now.GetValueOrDefault(button);

    public bool GetGamepadButtonDown(int gamepadIndex, GamepadButton button)
        => PadStates(gamepadIndex, out var now, out var was) && now.GetValueOrDefault(button) && !was.GetValueOrDefault(button);

    public bool GetGamepadButtonUp(int gamepadIndex, GamepadButton button)
        => PadStates(gamepadIndex, out var now, out var was) && !now.GetValueOrDefault(button) && was.GetValueOrDefault(button);

    private bool PadStates(int gamepadIndex, [NotNullWhen(true)] out Dictionary<GamepadButton, bool>? now, [NotNullWhen(true)] out Dictionary<GamepadButton, bool>? was)
    {
        now = was = null;
        return IsGamepadConnected(gamepadIndex)
            && isGamepadButtonPressed.TryGetValue(gamepadIndex, out now)
            && wasGamepadButtonPressed.TryGetValue(gamepadIndex, out was);
    }

    public Float2 GetGamepadAxis(int gamepadIndex, int axisIndex)
    {
        if (!IsGamepadConnected(gamepadIndex))
            return Float2.Zero;

        IPlatformGamepad gamepad = Context.Gamepads[gamepadIndex];
        if (axisIndex < 0 || axisIndex >= gamepad.ThumbstickCount)
            return Float2.Zero;

        Float2 thumbstick = gamepad.GetThumbstick(axisIndex);
        return new Float2(thumbstick.X, -thumbstick.Y); // We flip y to make UP on the stick positive
    }

    public float GetGamepadTrigger(int gamepadIndex, int triggerIndex)
    {
        if (!IsGamepadConnected(gamepadIndex))
            return 0.0f;

        IPlatformGamepad gamepad = Context.Gamepads[gamepadIndex];
        if (triggerIndex < 0 || triggerIndex >= gamepad.TriggerCount)
            return 0.0f;

        return gamepad.GetTrigger(triggerIndex);
    }

    public void SetGamepadVibration(int gamepadIndex, float leftMotor, float rightMotor)
    {
        if (!IsGamepadConnected(gamepadIndex))
            return;

        IPlatformGamepad gamepad = Context.Gamepads[gamepadIndex];
        if (gamepad.VibrationMotorCount >= 2)
            gamepad.SetVibration(leftMotor, rightMotor);
    }

    public void Dispose() => Context.Dispose();
}
