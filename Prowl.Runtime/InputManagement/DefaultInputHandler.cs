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
    private static readonly KeyCode[] s_keyCodes = [.. Enum.GetValues<KeyCode>().Distinct().Where(k => k != KeyCode.Unknown)];
    private static readonly MouseButton[] s_mouseButtons = [.. Enum.GetValues<MouseButton>().Where(b => b != MouseButton.Unknown)];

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

    private Dictionary<KeyCode, bool> _wasKeyPressed = [];
    private Dictionary<KeyCode, bool> _isKeyPressed = [];
    private Dictionary<MouseButton, bool> _wasMousePressed = [];
    private Dictionary<MouseButton, bool> _isMousePressed = [];

    private Queue<char> _pressedChars = new();

    // Characters typed this frame, accumulated as KeyChar events arrive (during DoEvents) and cleared at
    // the frame boundary (BeginFrame). Unlike the pressedChars queue this is read non-destructively, so
    // any number of consumers - Paper, GameObject UI, user UI - can all see the same input each frame.
    private string _inputString = string.Empty;

    public event Action<KeyCode, bool> OnKeyEvent;
    public event Action<MouseButton, float, float, bool, bool> OnMouseEvent;

    public bool IsAnyKeyDown => _isKeyPressed.ContainsValue(true);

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
    /// to whole notches, and gamepads connecting and disconnecting.
    /// </summary>
    /// <param name="sdlEvent">The event SDL is pushing.</param>
    internal void HandleEvent(Event* sdlEvent)
    {
        if (sdlEvent->Type == (uint)EventType.Mousewheel && sdlEvent->Wheel.WindowID == _windowId)
        {
            // SDL's X is positive to the right, but ours is positive to the left. That's GLFW's convention, which the
            // engine used before SDL and callers still expect.
            _wheel += new Float2(-sdlEvent->Wheel.PreciseX, sdlEvent->Wheel.PreciseY);
        }
        else
        {
            _gamepads.HandleEvent(sdlEvent);
        }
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
            MouseButton held = Down(_isMousePressed, MouseButton.Left) ? MouseButton.Left
                : Down(_isMousePressed, MouseButton.Right) ? MouseButton.Right
                : Down(_isMousePressed, MouseButton.Middle) ? MouseButton.Middle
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
        IReadOnlyList<IKeyboard> keyboards = Keyboards;
        foreach (KeyCode key in s_keyCodes)
        {
            bool was = _isKeyPressed.GetValueOrDefault(key);
            bool now = false;
            for (int k = 0; k < keyboards.Count && !now; k++)
                now = keyboards[k].IsKeyPressed((Silk.NET.Input.Key)key);

            _wasKeyPressed[key] = was;
            _isKeyPressed[key] = now;
            if (was != now)
                OnKeyEvent?.Invoke(key, now);
        }

        // SDL's own button state, rather than Silk's, which can leave a button stuck down if it misses a release.
        uint buttons = _sdl.GetMouseState(null, null);
        foreach (MouseButton button in s_mouseButtons)
        {
            bool was = _isMousePressed.GetValueOrDefault(button);
            bool now = (buttons & (1u << (ToSdlButton(button) - 1))) != 0;

            _wasMousePressed[button] = was;
            _isMousePressed[button] = now;
            if (was != now)
                OnMouseEvent?.Invoke(button, MousePosition.X, MousePosition.Y, now, false);
        }

        _gamepads.Update();
    }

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

    // TryGetValue (not the indexer) so an unmapped key/button - e.g. KeyCode.Unknown, which isn't in
    // the dictionaries - returns false instead of throwing KeyNotFoundException.
    private static bool Down(Dictionary<KeyCode, bool> map, KeyCode key) => map.TryGetValue(key, out bool v) && v;
    private static bool Down(Dictionary<MouseButton, bool> map, MouseButton btn) => map.TryGetValue(btn, out bool v) && v;

    public bool GetKey(KeyCode key) => Down(_isKeyPressed, key);

    public bool GetKeyDown(KeyCode key) => Down(_isKeyPressed, key) && !Down(_wasKeyPressed, key);

    public bool GetKeyUp(KeyCode key) => !Down(_isKeyPressed, key) && Down(_wasKeyPressed, key);

    public bool GetMouseButton(int button) => Down(_isMousePressed, (MouseButton)button);

    public bool GetMouseButtonDown(int button) => Down(_isMousePressed, (MouseButton)button) && !Down(_wasMousePressed, (MouseButton)button);

    public bool GetMouseButtonUp(int button) => !Down(_isMousePressed, (MouseButton)button) && Down(_wasMousePressed, (MouseButton)button);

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
