// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

using Prowl.Ember;
using Prowl.PaperUI;
using Prowl.Runtime.Diagnostics;
using Prowl.Vector;

using Silk.NET.Input;
using Silk.NET.SDL;

using SdlWindowHandle = Silk.NET.SDL.Window;

namespace Prowl.Runtime;

/// <summary>The input handler for the application window, reading the keyboard, mouse and gamepads through SDL.</summary>
internal sealed unsafe class DefaultInputHandler : IInputHandler, IDisposable
{
    public IInputContext Context { get; internal set; }

    public IReadOnlyList<IKeyboard> Keyboards => Context.Keyboards;
    public IReadOnlyList<IMouse> Mice => Context.Mice;

    // Enum.GetValues builds a new array on every call, and these are walked every frame.
    // Distinct drops aliases like D0, which would otherwise update the same key twice a frame and hide its press.
    // Keys with no SDL scancode (World1, World2, F25) are left out, as they can never be pressed.
    private static readonly KeyScancodes[] s_keys =
    [
        .. Enum.GetValues<KeyCode>().Distinct()
            .Select(k => new KeyScancodes(k, ToScancodes(k)))
            .Where(k => k.Primary != Scancode.ScancodeUnknown)
    ];
    private static readonly Dictionary<Scancode, KeyCode> s_keyByScancode = s_keys
        .SelectMany(k => new[] { (Scancode: k.Primary, k.Key), (Scancode: k.Alternate, k.Key) })
        .Where(p => p.Scancode != Scancode.ScancodeUnknown)
        .ToDictionary(p => p.Scancode, p => p.Key);
    private static readonly MouseButton[] s_mouseButtons = [.. Enum.GetValues<MouseButton>().Where(b => b != MouseButton.Unknown)];

    // A key and the physical keys that press it. Most keys have one; the alternate is ScancodeUnknown when unused.
    private readonly record struct KeyScancodes(KeyCode Key, Scancode Primary, Scancode Alternate)
    {
        public KeyScancodes(KeyCode key, (Scancode Primary, Scancode Alternate) scancodes)
            : this(key, scancodes.Primary, scancodes.Alternate) { }
    }

    private readonly Sdl _sdl;
    [ReloadIgnore] private readonly SdlWindowHandle* _window;
    private readonly uint _windowId;
    private readonly SdlGamepads _gamepads;

    // Whether SDL can report the desktop-wide cursor, which SampleCursorPosition reads while the cursor is outside
    // the window.
    private readonly bool _useGlobalCursor;

    /// <summary>
    /// The system clipboard as text. Empty when the clipboard holds content that cannot be converted
    /// to text, such as an image, a file list or a shell object, or when it cannot be read.
    /// </summary>
    public string Clipboard
    {
        get
        {
            byte* text = _sdl.GetClipboardText();
            if (text == null) return "";
            try { return Marshal.PtrToStringUTF8((nint)text) ?? ""; }
            finally { _sdl.Free(text); }
        }
        // A failed write is reported through SDL's error string, not thrown, so it is simply ignored.
        set => _sdl.SetClipboardText(value ?? "");
    }

    private Int2 _currentMousePos;
    private Int2 _prevMousePos;
    // Whether the cursor is in SDL's relative mode, where movement comes from raw deltas rather than positions.
    private bool _relative;

    public Int2 PrevMousePosition => _prevMousePos;
    public Int2 MousePosition
    {
        get => _currentMousePos;
        set
        {
            _prevMousePos = value;
            _currentMousePos = value;
            _sdl.WarpMouseInWindow(_window, value.X, value.Y);
            DrainRelativeMotion();
        }
    }
    public Float2 MouseDelta => (Float2)(_currentMousePos - _prevMousePos);
    public float MouseWheelDelta => _wheel.Y;
    public float MouseWheelDeltaX => _wheel.X;

    // Wheel movement this frame, accumulated by HandleEvent as events are pumped.
    private Float2 _wheel;

    // The confine rect last handed to SDL, or null when none is set.
    private IntRect? _appliedConfineRect;

    private readonly PressStates<KeyCode> _keys = new();
    private readonly PressStates<MouseButton> _buttons = new();
    private readonly TouchStates _touches = new();

    // The id SDL gives mouse events it makes from a finger, and the touch device it gives finger events made from a mouse.
    private const uint TouchMouseId = uint.MaxValue;
    private const long MouseTouchId = -1;

    // Whether the last mouse event came from a finger, and the same as of the last sample.
    private bool _mouseEventsFromTouch, _mouseFromTouch;

    private Queue<char> _pressedChars = new();

    // Characters typed this frame, accumulated as KeyChar events arrive (during DoEvents) and cleared at
    // the frame boundary (BeginFrame). Unlike the pressedChars queue this is read non-destructively, so
    // any number of consumers - Paper, GameObject UI, user UI - can all see the same input each frame.
    private string _inputString = string.Empty;

    public event Action<KeyCode, bool> OnKeyEvent;
    public event Action<MouseButton, float, float, bool, bool> OnMouseEvent;

    public bool IsAnyKeyDown => _keys.AnyHeld;

    /// <summary>Creates the handler for the window that <paramref name="context"/> belongs to.</summary>
    /// <param name="context">The window's Silk input context, which supplies the keyboard and the cursor.</param>
    public DefaultInputHandler(IInputContext context)
    {
        Context = context;
        _sdl = Window.Sdl;
        _window = (SdlWindowHandle*)context.Handle;
        _windowId = _sdl.GetWindowID(_window);
        _gamepads = new SdlGamepads(_sdl);

        string driver = _sdl.GetCurrentVideoDriverS() ?? "";
        _useGlobalCursor = driver is "windows" or "x11" or "cocoa";

        _prevMousePos = _currentMousePos = SampleCursorPosition();
        DrainRelativeMotion();

        foreach (IKeyboard keyboard in Keyboards)
            keyboard.KeyChar += (keyboard, c) => { _pressedChars.Enqueue(c); _inputString += c; };

        UpdateKeyStates();
    }

    /// <summary>
    /// Takes the input SDL reports only through events, as they are pumped: precise wheel movement, which Silk rounds
    /// to whole notches, fingers on a touch screen, and each key, mouse and gamepad button press, which may be released again before the next sample.
    /// </summary>
    /// <param name="sdlEvent">The event SDL is pushing.</param>
    internal void HandleEvent(Event* sdlEvent)
    {
        NoteMouseSource(sdlEvent);

        if (sdlEvent->Type == (uint)EventType.Mousewheel && sdlEvent->Wheel.WindowID == _windowId)
        {
            // SDL's X is positive to the right, but ours is positive to the left. That's GLFW's convention, which the
            // engine used before SDL and callers still expect.
            _wheel += new Float2(-sdlEvent->Wheel.PreciseX, sdlEvent->Wheel.PreciseY);
        }
        else if (sdlEvent->Type == (uint)EventType.Keydown && sdlEvent->Key.WindowID == _windowId && sdlEvent->Key.Repeat == 0)
        {
            if (s_keyByScancode.TryGetValue(sdlEvent->Key.Keysym.Scancode, out KeyCode key))
                _keys.AddPress(key);
        }
        else if (sdlEvent->Type == (uint)EventType.Mousebuttondown && sdlEvent->Button.WindowID == _windowId)
        {
            foreach (MouseButton button in s_mouseButtons)
                if (ToSdlButton(button) == sdlEvent->Button.Button)
                    _buttons.AddPress(button);
        }
        else if (sdlEvent->Type is (uint)EventType.Fingerdown or (uint)EventType.Fingermotion or (uint)EventType.Fingerup)
        {
            HandleFinger((EventType)sdlEvent->Type, sdlEvent->Tfinger);
        }
        else if (sdlEvent->Type == (uint)EventType.Controllerbuttondown)
        {
            _gamepads.AddPress(sdlEvent->Cbutton.Which, (GameControllerButton)sdlEvent->Cbutton.Button);
        }
    }

    private void NoteMouseSource(Event* sdlEvent)
    {
        uint? source = (EventType)sdlEvent->Type switch
        {
            EventType.Mousemotion => sdlEvent->Motion.Which,
            EventType.Mousebuttondown or EventType.Mousebuttonup => sdlEvent->Button.Which,
            _ => null,
        };
        if (source is { } which) _mouseEventsFromTouch = which == TouchMouseId;
    }

    private void HandleFinger(EventType type, TouchFingerEvent finger)
    {
        // Trackpads report fingers too, but by where they are on the pad rather than the screen.
        if (finger.WindowID != _windowId || finger.TouchId == MouseTouchId
            || _sdl.GetTouchDeviceType(finger.TouchId) != TouchDeviceType.Direct) return;

        int width = 0, height = 0;
        _sdl.GetWindowSize(_window, &width, &height);
        var position = new Float2(finger.X * width, finger.Y * height);

        if (type == EventType.Fingerdown) _touches.Down(finger.FingerId, position);
        else if (type == EventType.Fingerup) _touches.Up(finger.FingerId, position);
        else _touches.Move(finger.FingerId, position);
    }

    /// <summary>
    /// Drops the previous frame's typed characters and wheel movement, before DoEvents adds this frame's. Clearing
    /// here rather than in LateUpdate is what lets them survive the whole frame - the editor pumps the Game View's
    /// Paper during Render, which is after LateUpdate, so a clear there dropped every character before that Paper
    /// could see one.
    /// </summary>
    internal void BeginFrame()
    {
        _inputString = string.Empty;
        _pressedChars.Clear();
        _wheel = Float2.Zero;
    }

    /// <summary>Samples the cursor, keys, buttons and gamepads for the next frame.</summary>
    internal void LateUpdate()
    {
        using FrameStatScope stats = FrameStats.Input.Scope();

        ConfineCursor();

        int dx = 0, dy = 0;
        _sdl.GetRelativeMouseState(&dx, &dy);

        _prevMousePos = _currentMousePos;
        // A locked cursor's position is a virtual one moved by raw deltas, so it isn't stopped by any edge.
        _currentMousePos = _relative ? _currentMousePos + new Int2(dx, dy) : SampleCursorPosition();
        if (!_prevMousePos.Equals(_currentMousePos))
        {
            MouseButton held = _buttons.IsHeld(MouseButton.Left) ? MouseButton.Left
                : _buttons.IsHeld(MouseButton.Right) ? MouseButton.Right
                : _buttons.IsHeld(MouseButton.Middle) ? MouseButton.Middle
                : MouseButton.Unknown;
            OnMouseEvent?.Invoke(held, MousePosition.X, MousePosition.Y, false, true);
        }
        UpdateKeyStates();
    }

    /// <summary>Reads the cursor position in window coordinates, unclamped where the platform allows.</summary>
    private Int2 SampleCursorPosition()
    {
        int x = 0, y = 0;

        // SDL's own position is right while the window has the mouse, including while a held button has captured it
        // outside the window. Once the cursor leaves otherwise, SDL's position stops at the window edge, so the
        // desktop-wide cursor, which costs more to read, is used instead.
        if (_useGlobalCursor && _sdl.GetMouseFocus() != _window)
        {
            int windowX = 0, windowY = 0;
            _sdl.GetGlobalMouseState(&x, &y);
            _sdl.GetWindowPosition(_window, &windowX, &windowY);
            return new Int2(x - windowX, y - windowY);
        }

        _sdl.GetMouseState(&x, &y);
        return new Int2(x, y);
    }

    /// <summary>Discards the relative motion SDL has accumulated, so it isn't counted as movement later.</summary>
    private void DrainRelativeMotion()
    {
        int dx, dy;
        _sdl.GetRelativeMouseState(&dx, &dy);
    }

    /// <summary>Updates the held state of each key and mouse button, and samples the gamepads.</summary>
    private void UpdateKeyStates()
    {
        // SDL's own key state, rather than Silk's. Silk's IsKeyPressed allocates on every call, and its list of held
        // keys can leave a key stuck down if it misses a release, while SDL clears its state when focus is lost.
        int numKeys = 0;
        byte* keyState = _sdl.GetKeyboardState(&numKeys);
        foreach (KeyScancodes entry in s_keys)
        {
            KeyCode key = entry.Key;
            bool held = IsScancodeDown(keyState, numKeys, entry.Primary) || IsScancodeDown(keyState, numKeys, entry.Alternate);

            if (_keys.Update(key, held))
                OnKeyEvent?.Invoke(key, _keys.IsHeld(key));
        }

        // SDL's own button state, rather than Silk's, which can leave a button stuck down if it misses a release.
        uint buttons = _sdl.GetMouseState(null, null);
        foreach (MouseButton button in s_mouseButtons)
        {
            bool held = (buttons & (1u << (ToSdlButton(button) - 1))) != 0;

            if (_buttons.Update(button, held))
                OnMouseEvent?.Invoke(button, MousePosition.X, MousePosition.Y, _buttons.IsHeld(button), false);
        }

        _touches.Update();
        _mouseFromTouch = _mouseEventsFromTouch;
        _gamepads.Update();
    }

    /// <summary>Reads whether a physical key is held in the state array SDL_GetKeyboardState returned.</summary>
    private static bool IsScancodeDown(byte* keyState, int numKeys, Scancode scancode)
    {
        int index = (int)scancode;
        return scancode != Scancode.ScancodeUnknown && keyState != null && index < numKeys && keyState[index] != 0;
    }

    /// <summary>
    /// Maps a key to the physical keys that press it, by their position on a US layout. This is the same mapping Silk
    /// used, and GLFW's before it, so a key such as W stays in the same place whatever the keyboard layout.
    /// </summary>
    private static (Scancode Primary, Scancode Alternate) ToScancodes(KeyCode key) => key switch
    {
        >= KeyCode.A and <= KeyCode.Z => (Scancode.ScancodeA + (key - KeyCode.A), Scancode.ScancodeUnknown),
        // SDL puts 0 after 9, as on the keyboard.
        KeyCode.Number0 => (Scancode.Scancode0, Scancode.ScancodeUnknown),
        >= KeyCode.Number1 and <= KeyCode.Number9 => (Scancode.Scancode1 + (key - KeyCode.Number1), Scancode.ScancodeUnknown),
        >= KeyCode.F1 and <= KeyCode.F12 => (Scancode.ScancodeF1 + (key - KeyCode.F1), Scancode.ScancodeUnknown),
        >= KeyCode.F13 and <= KeyCode.F24 => (Scancode.ScancodeF13 + (key - KeyCode.F13), Scancode.ScancodeUnknown),
        KeyCode.Keypad0 => (Scancode.ScancodeKP0, Scancode.ScancodeUnknown),
        >= KeyCode.Keypad1 and <= KeyCode.Keypad9 => (Scancode.ScancodeKP1 + (key - KeyCode.Keypad1), Scancode.ScancodeUnknown),

        KeyCode.Space => (Scancode.ScancodeSpace, Scancode.ScancodeUnknown),
        KeyCode.Apostrophe => (Scancode.ScancodeApostrophe, Scancode.ScancodeUnknown),
        KeyCode.Comma => (Scancode.ScancodeComma, Scancode.ScancodeUnknown),
        KeyCode.Minus => (Scancode.ScancodeMinus, Scancode.ScancodeUnknown),
        KeyCode.Period => (Scancode.ScancodePeriod, Scancode.ScancodeUnknown),
        KeyCode.Slash => (Scancode.ScancodeSlash, Scancode.ScancodeUnknown),
        KeyCode.Semicolon => (Scancode.ScancodeSemicolon, Scancode.ScancodeUnknown),
        KeyCode.Equal => (Scancode.ScancodeEquals, Scancode.ScancodeUnknown),
        KeyCode.LeftBracket => (Scancode.ScancodeLeftbracket, Scancode.ScancodeUnknown),
        KeyCode.BackSlash => (Scancode.ScancodeBackslash, Scancode.ScancodeNonusbackslash),
        KeyCode.RightBracket => (Scancode.ScancodeRightbracket, Scancode.ScancodeUnknown),
        KeyCode.GraveAccent => (Scancode.ScancodeGrave, Scancode.ScancodeUnknown),

        KeyCode.Escape => (Scancode.ScancodeEscape, Scancode.ScancodeUnknown),
        KeyCode.Enter => (Scancode.ScancodeReturn, Scancode.ScancodeReturn2),
        KeyCode.Tab => (Scancode.ScancodeTab, Scancode.ScancodeUnknown),
        KeyCode.Backspace => (Scancode.ScancodeBackspace, Scancode.ScancodeUnknown),
        KeyCode.Insert => (Scancode.ScancodeInsert, Scancode.ScancodeUnknown),
        KeyCode.Delete => (Scancode.ScancodeDelete, Scancode.ScancodeUnknown),
        KeyCode.Right => (Scancode.ScancodeRight, Scancode.ScancodeUnknown),
        KeyCode.Left => (Scancode.ScancodeLeft, Scancode.ScancodeUnknown),
        KeyCode.Down => (Scancode.ScancodeDown, Scancode.ScancodeUnknown),
        KeyCode.Up => (Scancode.ScancodeUp, Scancode.ScancodeUnknown),
        KeyCode.PageUp => (Scancode.ScancodePageup, Scancode.ScancodeUnknown),
        KeyCode.PageDown => (Scancode.ScancodePagedown, Scancode.ScancodeUnknown),
        KeyCode.Home => (Scancode.ScancodeHome, Scancode.ScancodeUnknown),
        KeyCode.End => (Scancode.ScancodeEnd, Scancode.ScancodeUnknown),
        KeyCode.CapsLock => (Scancode.ScancodeCapslock, Scancode.ScancodeUnknown),
        KeyCode.ScrollLock => (Scancode.ScancodeScrolllock, Scancode.ScancodeUnknown),
        KeyCode.NumLock => (Scancode.ScancodeNumlockclear, Scancode.ScancodeUnknown),
        KeyCode.PrintScreen => (Scancode.ScancodePrintscreen, Scancode.ScancodeUnknown),
        KeyCode.Pause => (Scancode.ScancodePause, Scancode.ScancodeUnknown),

        KeyCode.KeypadDecimal => (Scancode.ScancodeKPPeriod, Scancode.ScancodeUnknown),
        KeyCode.KeypadDivide => (Scancode.ScancodeKPDivide, Scancode.ScancodeUnknown),
        KeyCode.KeypadMultiply => (Scancode.ScancodeKPMultiply, Scancode.ScancodeUnknown),
        KeyCode.KeypadSubtract => (Scancode.ScancodeKPMinus, Scancode.ScancodeUnknown),
        KeyCode.KeypadAdd => (Scancode.ScancodeKPPlus, Scancode.ScancodeUnknown),
        KeyCode.KeypadEnter => (Scancode.ScancodeKPEnter, Scancode.ScancodeUnknown),
        KeyCode.KeypadEqual => (Scancode.ScancodeKPEquals, Scancode.ScancodeUnknown),

        KeyCode.ShiftLeft => (Scancode.ScancodeLshift, Scancode.ScancodeUnknown),
        KeyCode.ControlLeft => (Scancode.ScancodeLctrl, Scancode.ScancodeUnknown),
        KeyCode.AltLeft => (Scancode.ScancodeLalt, Scancode.ScancodeUnknown),
        KeyCode.SuperLeft => (Scancode.ScancodeLgui, Scancode.ScancodeUnknown),
        KeyCode.ShiftRight => (Scancode.ScancodeRshift, Scancode.ScancodeUnknown),
        KeyCode.ControlRight => (Scancode.ScancodeRctrl, Scancode.ScancodeUnknown),
        KeyCode.AltRight => (Scancode.ScancodeRalt, Scancode.ScancodeUnknown),
        KeyCode.SuperRight => (Scancode.ScancodeRgui, Scancode.ScancodeUnknown),
        KeyCode.Menu => (Scancode.ScancodeApplication, Scancode.ScancodeMenu),

        // World1, World2 and F25 have no SDL scancode, and Unknown is no key at all.
        _ => (Scancode.ScancodeUnknown, Scancode.ScancodeUnknown),
    };

    /// <summary>Maps a button to SDL's 1-based button number, which puts middle before right.</summary>
    private static int ToSdlButton(MouseButton button) => button switch
    {
        MouseButton.Left => 1,
        MouseButton.Middle => 2,
        MouseButton.Right => 3,
        _ => (int)button + 1,
    };

    public char? GetPressedChar() => _pressedChars.TryDequeue(out char c) ? c : null;

    public string InputString => _inputString;

    public bool GetKey(KeyCode key) => _keys.IsHeld(key);

    public bool GetKeyDown(KeyCode key) => _keys.IsDown(key);

    public bool GetKeyUp(KeyCode key) => _keys.IsUp(key);

    public bool GetMouseButton(int button) => _buttons.IsHeld((MouseButton)button);

    public bool GetMouseButtonDown(int button) => _buttons.IsDown((MouseButton)button);

    public bool GetMouseButtonUp(int button) => _buttons.IsUp((MouseButton)button);

    public int TouchCount => _touches.Count;

    public Touch GetTouch(int index) => _touches[index];

    public bool IsMouseFromTouch => _mouseFromTouch;

    public void ApplyCursorState(bool visible, CursorLockMode mode)
    {
        bool relative = mode == CursorLockMode.Locked;
        ICursor cursor = Mice[0].Cursor;
        CursorMode next = relative ? CursorMode.Raw : visible ? CursorMode.Normal : CursorMode.Hidden;
        if (cursor.CursorMode != next)
            cursor.CursorMode = next;

        if (mode != CursorLockMode.Confined)
            ClearConfineRect();

        if (relative == _relative)
            return;
        _relative = relative;

        // Movement made before the switch must not show up as this frame's delta. Leaving relative mode also
        // swaps the virtual position for the real one, which must not show up as a jump either.
        DrainRelativeMotion();
        if (!relative)
            _prevMousePos = _currentMousePos = SampleCursorPosition();
    }

    /// <summary>
    /// Hands a confined cursor's bounds to SDL when they change. SDL holds the cursor inside them while the window has
    /// focus, and lets it go while unfocused so alt-tabbing away doesn't fight the user for the pointer.
    /// </summary>
    private void ConfineCursor()
    {
        if (Input.CursorLockState != CursorLockMode.Confined)
            return;

        IntRect bounds = Input.CursorConfineBounds;
        if (_appliedConfineRect.Equals(bounds))
            return;

        // The bounds are inclusive, SDL's rect is a size.
        Silk.NET.Maths.Rectangle<int> rect = new(bounds.Min.X, bounds.Min.Y, bounds.Max.X - bounds.Min.X + 1, bounds.Max.Y - bounds.Min.Y + 1);
        _sdl.SetWindowMouseRect(_window, &rect);
        _appliedConfineRect = bounds;
    }

    /// <summary>Releases the cursor from the confine rect, if one is set.</summary>
    private void ClearConfineRect()
    {
        if (_appliedConfineRect == null) return;
        _sdl.SetWindowMouseRect(_window, (Silk.NET.Maths.Rectangle<int>*)null);
        _appliedConfineRect = null;
    }

    public void SetCursorShape(PaperCursor shape, int miceIndex = 0)
    {
        ICursor cursor = Mice[miceIndex].Cursor;
        // Only relevant while the cursor is visible; don't fight a locked/hidden cursor (FPS mode).
        if (cursor.CursorMode != CursorMode.Normal)
            return;

        // SDL has no grab/help shapes, so those fall back to the hand or the arrow.
        cursor.StandardCursor = shape switch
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

    public int GetGamepadCount() => _gamepads.ConnectedCount;

    public int GetGamepadSlotCount() => _gamepads.SlotCount;

    public bool IsGamepadConnected(int gamepadIndex) => _gamepads.IsConnected(gamepadIndex);

    public bool GetGamepadButton(int gamepadIndex, GamepadButton button) => _gamepads.GetButton(gamepadIndex, button);

    public bool GetGamepadButtonDown(int gamepadIndex, GamepadButton button) => _gamepads.GetButtonDown(gamepadIndex, button);

    public bool GetGamepadButtonUp(int gamepadIndex, GamepadButton button) => _gamepads.GetButtonUp(gamepadIndex, button);

    public Float2 GetGamepadAxis(int gamepadIndex, int axisIndex)
    {
        Float2 stick = _gamepads.GetStick(gamepadIndex, axisIndex);
        return new Float2(stick.X, -stick.Y); // We flip y to make UP on the stick positive
    }

    public float GetGamepadTrigger(int gamepadIndex, int triggerIndex) => _gamepads.GetTrigger(gamepadIndex, triggerIndex);

    public void SetGamepadVibration(int gamepadIndex, float leftMotor, float rightMotor)
        => _gamepads.SetVibration(gamepadIndex, leftMotor, rightMotor);

    public void Dispose()
    {
        ClearConfineRect();
        _gamepads.Dispose();
        Context.Dispose();
    }
}

/// <summary>
/// The pressed state of a set of keys or buttons, sampled once per frame. Presses reported between samples are kept,
/// so one that was already released still reads as down for a frame. Unknown inputs read as released.
/// </summary>
internal sealed class PressStates<T> where T : notnull
{
    // Enough for a double click, without playing out a long backlog after a slow frame.
    private const int MaxPendingPresses = 2;

    private struct State
    {
        public bool Was, Is;
        public int PendingPresses;
    }

    private readonly Dictionary<T, State> _states = [];

    /// <summary>Gets whether anything is held.</summary>
    public bool AnyHeld
    {
        get
        {
            foreach (State state in _states.Values)
                if (state.Is) return true;
            return false;
        }
    }

    /// <summary>Notes a press that happened since the last <see cref="Update"/>.</summary>
    public void AddPress(T input)
    {
        ref State state = ref CollectionsMarshal.GetValueRefOrAddDefault(_states, input, out _);
        state.PendingPresses = Math.Min(state.PendingPresses + 1, MaxPendingPresses);
    }

    /// <summary>Forgets presses that have not been through an <see cref="Update"/>.</summary>
    public void DropPresses(T input)
    {
        if (_states.ContainsKey(input))
            CollectionsMarshal.GetValueRefOrAddDefault(_states, input, out _).PendingPresses = 0;
    }

    /// <summary>Moves an input on to the next frame.</summary>
    /// <param name="input">The key or button.</param>
    /// <param name="held">Whether it is physically held right now.</param>
    /// <returns><c>true</c> if the input was pressed or released; otherwise <c>false</c>.</returns>
    public bool Update(T input, bool held)
    {
        ref State state = ref CollectionsMarshal.GetValueRefOrAddDefault(_states, input, out _);
        state.Was = state.Is;

        if (state.PendingPresses == 0)
        {
            state.Is = held;
        }
        else
        {
            // A press while already down has to be released first, so it waits for the frame after.
            state.Is = !state.Was;
            if (state.Is) state.PendingPresses--;
        }

        return state.Is != state.Was;
    }

    public bool IsHeld(T input) => _states.TryGetValue(input, out State state) && state.Is;

    public bool IsDown(T input) => _states.TryGetValue(input, out State state) && state.Is && !state.Was;

    public bool IsUp(T input) => _states.TryGetValue(input, out State state) && !state.Is && state.Was;
}
