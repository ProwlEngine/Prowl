using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

using Prowl.Vector;

namespace Prowl.PaperUI;

public partial class Paper
{
    #region Fields & Properties

    private bool _capturedKeyboard = false; // Whether keyboard input is captured by an element
    /// <summary> Gets whether a UI element is currently requesting keyboard capture. </summary>
    public bool WantsCaptureKeyboard { get; private set; }

    private bool _wrapPointer = false;      // Whether an element is mid-drag and wants unbounded motion
    private Float2 _pointerWrap = Float2.Zero;

    /// <summary>
    /// Gets whether a UI element is mid-drag and wants unbounded pointer motion. Hosts honour this
    /// by wrapping the pointer to the opposite edge when it leaves the window, and reporting the
    /// jump through <see cref="NotifyPointerWrapped"/>.
    /// <para>Unrelated to <c>WantsCapturePointer</c> (which merely says the UI is under the
    /// cursor) and to cursor locking (which pins the pointer and discards its position). Wrapping
    /// keeps the pointer real and on-screen; only its travel becomes unbounded.</para>
    /// </summary>
    public bool WantsPointerWrap { get; private set; }

    // Enums
    public readonly PaperKey[] KeyValues = Enum.GetValues<PaperKey>();
    /// <summary> All defined PaperMouseBtn values, cached for iteration. </summary>
    public readonly PaperMouseBtn[] MouseValues = Enum.GetValues<PaperMouseBtn>();

    private static readonly int s_keyCount = Enum.GetValues<PaperKey>().Length;
    private static readonly int s_mouseCount = Enum.GetValues<PaperMouseBtn>().Length;

    // Events
    /// <summary> Raised when the pointer position is set. The Float2 parameter contains the new pointer coordinates. </summary>
    public event Action<Float2>? OnPointerPosSet;
    /// <summary> Raised when the cursor visibility changes. The boolean parameter is true when the cursor becomes visible and false when it becomes hidden. </summary>
    public event Action<bool>? OnCursorVisibilitySet;

    #region Keyboard State

    // Keyboard state tracking
    private bool[] _keyCurState = new bool[s_keyCount];
    private bool[] _keyPrevState = new bool[s_keyCount];
    private int[] _keyPendingChanges = new int[s_keyCount]; // Changes that arrived before a frame saw the last one
    private float[] _keyPressedTime = new float[s_keyCount];
    /// <summary> Gets the most recently pressed key, or PaperKey.Unknown if no key has been pressed since the last reset. </summary>
    public PaperKey LastKeyPressed { get; private set; } = PaperKey.Unknown;

    #region Auto-Repeat Settings

    // Auto-repeat configuration
    private bool _keyAutoRepeatEnabled = true;
    private float _autoRepeatDelay = SystemInformation.KeyRepeatDelay;   // Initial delay in seconds before repeating starts
    private float _autoRepeatRate = SystemInformation.KeyRepeatInterval; // Time between repeats once started

    // Auto-repeat state tracking
    private float[] _keyRepeatTimer = new float[s_keyCount];
    private bool[] _keyRepeating = new bool[s_keyCount];

    // Public properties for configuration

    /// <summary> Gets or sets whether holding a key down automatically repeats key-press events. Defaults to true. </summary>
    public bool KeyAutoRepeatEnabled
    {
        get => _keyAutoRepeatEnabled;
        set => _keyAutoRepeatEnabled = value;
    }

    /// <summary> Gets or sets the initial delay in seconds before a held key begins repeating. The minimum value is 0.1. </summary>
    public float AutoRepeatDelay
    {
        get => _autoRepeatDelay;
        set => _autoRepeatDelay = Maths.Max(0.1f, value); // Minimum safe delay
    }

    /// <summary> Gets or sets the time in seconds between auto-repeated key events after the initial delay. Clamped to a minimum of 0.01 (max 100 repeats per second). </summary>
    public float AutoRepeatRate
    {
        get => _autoRepeatRate;
        set => _autoRepeatRate = Maths.Max(0.01f, value); // Maximum rate of 100 per second
    }

    #endregion

    #endregion

    #region Mouse State

    // Mouse state tracking
    private bool[] _pointerCurState = new bool[s_mouseCount];
    private bool[] _pointerPrevState = new bool[s_mouseCount];
    private int[] _pointerPendingChanges = new int[s_mouseCount]; // Changes that arrived before a frame saw the last one
    private float[] _pointerPressedTime = new float[s_mouseCount];
    private Float2[] _pointerClickPos = new Float2[s_mouseCount];
    public PaperMouseBtn LastButtonPressed { get; private set; } = PaperMouseBtn.Unknown;
    public Float2 PreviousPointerPos { get; private set; } = Float2.Zero;

    // Current pointer position
    private Float2 _pointerPos;
    /// <summary> Gets or sets the current pointer position. Setting the value raises OnPointerPosSet. </summary>
    public Float2 PointerPos {
        get => _pointerPos;
        set {
            _pointerPos = value;
            _pointerPresent = true;
            OnPointerPosSet?.Invoke(_pointerPos);
        }
    }

    private bool _pointerPresent = true;
    /// <summary> False after <see cref="SetPointerAbsent"/> until the pointer is given a position again. An absent pointer hovers nothing. </summary>
    public bool IsPointerPresent => _pointerPresent;

    /// <summary> What is driving the pointer. Set by the host, kept until changed. </summary>
    public PaperPointerKind PointerKind { get; set; } = PaperPointerKind.Mouse;

    private Float2? _dragThreshold;
    /// <summary>
    /// How far, in canvas units per axis, a press has to move before it becomes a drag. Defaults to the
    /// system value. Hosts raise it for pointers that jitter, so a press stays a click.
    /// </summary>
    public Float2 DragThreshold
    {
        get
        {
            if (_dragThreshold is { } set) return set;
            Int2 system = SystemInformation.DragThreshold;
            return new Float2(system.X, system.Y);
        }
        set => _dragThreshold = value;
    }

    /// <summary>
    /// The pointer in an element's layout space, the space its rectangle is in. The same as
    /// <see cref="PointerPos"/> unless the element or an ancestor is transformed.
    /// </summary>
    public Float2 PointerPosIn(LayoutEngine.ElementHandle handle)
    {
        if (!handle.IsValid) return _pointerPos;

        ref LayoutEngine.ElementData data = ref handle.Data;
        return data._isIdentityWorldTransform ? _pointerPos : data._worldInverse.TransformPoint(_pointerPos);
    }

    // Mouse wheel
    /// <summary> Cumulative mouse wheel scroll value since the last reset. Positive values indicate forward/up scrolling, negative indicates backward/down. </summary>
    public float PointerWheel { get; private set; } = 0;

    /// <summary> Horizontal wheel or trackpad scroll this frame. Positive scrolls toward the start (left), matching <see cref="PointerWheel"/> where positive scrolls up. </summary>
    public float PointerWheelX { get; private set; } = 0;

    // Derived properties
    /// <summary>
    /// The change in pointer position since the last update. Continuous across any wrap the host
    /// performed for <see cref="WrapPointer"/>, so a wrapping drag keeps reporting real motion
    /// instead of a full-screen jump when the pointer crosses an edge.
    /// <para>Identical to <see cref="PointerDeltaRaw"/> whenever nothing is wrapping, which is the
    /// normal case.</para>
    /// </summary>
    public Float2 PointerDelta => (PointerPos - PreviousPointerPos) - _pointerWrap;

    /// <summary> The literal difference between this frame's and last frame's pointer position,
    /// including any wrap. Use only when you specifically want the un-corrected value. </summary>
    public Float2 PointerDeltaRaw => PointerPos - PreviousPointerPos;

    public bool IsPointerMoving => Float2.LengthSquared(PointerDelta) > 0;

    // Double-click tracking
    private double[] _pointerLastClickTime = new double[s_mouseCount];
    private Float2[] _pointerLastClickPos = new Float2[s_mouseCount];
    // Set when a press completes a double-click, so the release that follows does not re-arm the
    // window; without this a third click keeps chaining into further double-clicks.
    private bool[] _pointerDoubleClickConsumed = new bool[s_mouseCount];

    #endregion

    #region Text Input

    // Text input
    /// <summary> Queue of characters buffered for text input processing. Characters are enqueued from keyboard events and cleared after each frame's input handling. </summary>
    public readonly Queue<char> InputString = new Queue<char>();

    #endregion

    #region Timing & Scaling

    // Frame timing
    private float _deltaTime = 0.016f; // Default to 60 FPS
    private double _time = 0; // Double so small frame times still add up in a long session
    /// <summary> Time in seconds since the last frame update, used for frame-rate-independent logic. </summary>
    public float DeltaTime => _deltaTime;
    /// <summary> Gets the accumulated time in seconds since the paper instance was initialized. </summary>
    public float Time => (float)_time;

    #endregion

    // Clipboard handling
    private IClipboardHandler? _clipboardHandler;

    #endregion

    #region Clipboard Handling

    /// <summary> Sets the clipboard handler for text operations. Throws ArgumentNullException if handler is null. </summary>
    public void SetClipboardHandler(IClipboardHandler handler)
    {
        _clipboardHandler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    /// <summary> Returns the current clipboard text, or an empty string if no clipboard handler is set. </summary>
    public string GetClipboard()
    {
        if (_clipboardHandler == null)
        {
            Console.WriteLine("Warning: Clipboard handler not initialized.");
            return "";
        }

        return _clipboardHandler.GetClipboardText();
    }

    /// <summary>
    /// Sets the clipboard text.
    /// </summary>
    /// <param name="text">The text to set</param>
    public void SetClipboard(string text)
    {
        if (_clipboardHandler == null)
        {
            Console.WriteLine("Warning: Clipboard handler not initialized.");
            return;
        }

        _clipboardHandler.SetClipboardText(text);
    }

    #endregion

    #region Text Input Handling

    /// <summary> Marks the currently active element as the exclusive receiver of keyboard input until the next frame begins. </summary>
    public void CaptureKeyboard()
    {
        _capturedKeyboard = true;
    }

    /// <summary>
    /// Marks the currently active element as wanting unbounded pointer motion for this frame - a
    /// drag that must not stop at the screen edge. Call it every frame the drag continues.
    /// <para>The host wraps the pointer to the opposite edge when it leaves the window and reports
    /// the jump via <see cref="NotifyPointerWrapped"/>, so <see cref="PointerDelta"/> stays
    /// continuous. A widget does nothing beyond calling this and reading the delta as usual.</para>
    /// </summary>
    public void WrapPointer()
    {
        _wrapPointer = true;
    }

    /// <summary>
    /// Told by the host that it teleported the pointer by <paramref name="warpDelta"/> this frame
    /// to wrap it back into the window. <see cref="PointerDelta"/> subtracts it so the motion reads
    /// as continuous; <see cref="PointerDeltaRaw"/> keeps the jump.
    /// </summary>
    public void NotifyPointerWrapped(Float2 warpDelta) => _pointerWrap += warpDelta;

    /// <summary>
    /// Work out where the pointer should be teleported to keep a <see cref="WrapPointer"/> drag
    /// going, and record the jump. Hosts call this each frame and, when it returns true, move the
    /// real cursor to <paramref name="wrapped"/>.
    /// <para>Centralised here so every backend wraps identically; a host only has to know how to
    /// set the OS cursor position.</para>
    /// </summary>
    /// <param name="pos">Current pointer position, in the same space fed to Paper.</param>
    /// <param name="width">Window width in that space.</param>
    /// <param name="height">Window height in that space.</param>
    /// <param name="wrapped">Position to teleport to; equals <paramref name="pos"/> when false.</param>
    /// <param name="margin">How far inside the edge to land, so the pointer does not immediately
    /// re-wrap on the following frame.</param>
    public bool TryWrapPointer(Float2 pos, float width, float height, out Float2 wrapped, float margin = 4f)
    {
        wrapped = pos;
        if (!WantsPointerWrap || width <= margin * 4 || height <= margin * 4)
            return false;

        if (pos.X <= margin) wrapped.X = width - margin * 2;
        else if (pos.X >= width - margin) wrapped.X = margin * 2;

        if (pos.Y <= margin) wrapped.Y = height - margin * 2;
        else if (pos.Y >= height - margin) wrapped.Y = margin * 2;

        if (wrapped.X == pos.X && wrapped.Y == pos.Y)
            return false;

        NotifyPointerWrapped(wrapped - pos);
        return true;
    }

    /// <summary>
    /// Adds a character to the input queue.
    /// </summary>
    /// <param name="character">The character to add</param>
    public void PushInputText(char character) => InputString.Enqueue(character);

    #endregion

    #region Frame Management

    /// <summary>
    /// Updates the timing information.
    /// </summary>
    /// <param name="deltaTime">Time elapsed since last frame</param>
    public void SetTime(float deltaTime)
    {
        _time += deltaTime;
        _deltaTime = deltaTime;
    }

    /// <summary>
    /// Begins the input processing for a new frame.
    /// </summary>
    private void StartInputFrame()
    {
        // Update key pressed times
        for (int i = 0; i < _keyPressedTime.Length; ++i)
            if (_keyCurState[i])
            {
                _keyPressedTime[i] += _deltaTime;

                // Handle auto-repeat for keys
                if (_keyAutoRepeatEnabled)
                {
                    if (_keyRepeating[i])
                    {
                        _keyRepeatTimer[i] += _deltaTime;
                        if (_keyRepeatTimer[i] >= _autoRepeatRate)
                        {
                            // Trigger a key press event
                            _keyPrevState[i] = false;
                            _keyRepeatTimer[i] %= _autoRepeatRate;
                        }
                    }
                    else if (_keyPressedTime[i] >= _autoRepeatDelay)
                    {
                        _keyRepeating[i] = true;
                        _keyRepeatTimer[i] = 0;
                    }
                }
            }

        // Update pointer pressed times
        for (int i = 0; i < _pointerPressedTime.Length; ++i)
            if (_pointerCurState[i])
                _pointerPressedTime[i] += _deltaTime;

        foreach (Touch touch in _touches)
            touch.Duration += _deltaTime;

        _capturedKeyboard = false;
        _wrapPointer = false;

    }

    /// <summary>
    /// Finalizes the input processing for the current frame.
    /// </summary>
    private void EndInputFrame()
    {
        // Update keyboard state
        for (int i = 0; i < _keyCurState.Length; ++i)
        {
            AdvanceState(ref _keyPrevState[i], ref _keyCurState[i], ref _keyPendingChanges[i]);

            if (!_keyCurState[i])
            {
                _keyPressedTime[i] = 0.0f;

                if (!_keyCurState[i])
                {
                    _keyPressedTime[i] = 0.0f;
                    _keyRepeatTimer[i] = 0.0f;
                    _keyRepeating[i] = false;
                }
            }
        }

        // Update mouse state
        for (int i = 0; i < _pointerCurState.Length; ++i)
        {
            bool justPressed = !_pointerPrevState[i] && _pointerCurState[i];
            bool justReleased = _pointerPrevState[i] && !_pointerCurState[i];

            // If this press falls inside the armed window near the last click, it completes a
            // double-click. Flag it and disarm now so the matching release does not re-arm.
            if (justPressed && IsInDoubleClickWindow(i))
            {
                _pointerDoubleClickConsumed[i] = true;
                _pointerLastClickTime[i] = 0.0f;
            }

            if (justReleased)
            {
                if (_pointerDoubleClickConsumed[i])
                    // Second click of a pair: reset so the next click starts a fresh single click.
                    _pointerDoubleClickConsumed[i] = false;
                else
                {
                    _pointerLastClickTime[i] = _time + SystemInformation.DoubleClickTime;
                    _pointerLastClickPos[i] = PointerPos;
                }
            }

            AdvanceState(ref _pointerPrevState[i], ref _pointerCurState[i], ref _pointerPendingChanges[i]);

            if (!_pointerCurState[i])
                _pointerPressedTime[i] = 0.0f;
        }

        AdvanceTouches();

        // Reset transient values
        PointerWheel = 0;
        PointerWheelX = 0;
        PreviousPointerPos = PointerPos;
        _pointerWrap = Float2.Zero;
        InputString.Clear();

        WantsCaptureKeyboard = _capturedKeyboard;
        WantsPointerWrap = _wrapPointer;
    }

    /// <summary>
    /// Clears all input state.
    /// </summary>
    public void ClearInput()
    {
        // Clear keyboard state
        for (int i = 0; i < _keyCurState.Length; ++i)
        {
            _keyCurState[i] = false;
            _keyPrevState[i] = false;
            _keyPendingChanges[i] = 0;
            _keyPressedTime[i] = 0;
        }

        LastKeyPressed = PaperKey.Unknown;

        // Clear mouse state
        for (int i = 0; i < _pointerCurState.Length; ++i)
        {
            _pointerCurState[i] = false;
            _pointerPrevState[i] = false;
            _pointerPendingChanges[i] = 0;
            _pointerPressedTime[i] = 0;
            _pointerClickPos[i] = Float2.Zero;
            _pointerLastClickTime[i] = 0;
            _pointerDoubleClickConsumed[i] = false;
        }

        ClearTouches();
        _activeElementId = 0;
        _activeIsDragging = false;
        LastButtonPressed = PaperMouseBtn.Unknown;
        PreviousPointerPos = _pointerPos;
        _pointerPos = Float2.Zero;
        PointerWheel = 0;
        PointerWheelX = 0;
    }

    #endregion

    #region Input State Management

    // Takes a reported state, holding it back when the change before it has not been through a frame yet.
    private static void ReportState(bool previous, ref bool current, ref int pendingChanges, bool state)
    {
        bool latest = current ^ (pendingChanges & 1) != 0;
        if (state == latest) return;

        if (current != previous) pendingChanges++;
        else current = state;
    }

    // Ends a frame for one key or button, moving on to the next held back change if there is one.
    private static void AdvanceState(ref bool previous, ref bool current, ref int pendingChanges)
    {
        previous = current;
        if (pendingChanges == 0) return;

        current = !current;
        pendingChanges--;
    }

    /// <summary>
    /// Sets the state of a keyboard key.
    /// </summary>
    /// <param name="key">The key to update</param>
    /// <param name="isKeyDown">Whether the key is pressed</param>
    public void SetKeyState(PaperKey key, bool isKeyDown)
    {
        int index = (int)key;

        // If the key is being released, we need to reset the auto-repeat state
        if (!isKeyDown)
        {
            _keyRepeating[index] = false;
            _keyRepeatTimer[index] = 0;
        }

        ReportState(_keyPrevState[index], ref _keyCurState[index], ref _keyPendingChanges[index], isKeyDown);

        if (isKeyDown)
            LastKeyPressed = key;
    }

    /// <summary>
    /// Sets the position of the pointer (mouse cursor).
    /// </summary>
    /// <param name="x">X coordinate</param>
    /// <param name="y">Y coordinate</param>
    public void SetPointerPosition(float x, float y)
    {
        _pointerPos = new Float2(x, y);
        _pointerPresent = true;
    }

    /// <summary>
    /// Marks the pointer as off the canvas, for a ray or finger that is aiming somewhere else. Nothing is
    /// hovered until the next position arrives. The last position is kept, so no motion is reported.
    /// </summary>
    public void SetPointerAbsent()
    {
        _pointerPresent = false;
    }

    /// <summary>
    /// Sets the state of a mouse button or updates pointer position.
    /// </summary>
    /// <param name="btn">The mouse button</param>
    /// <param name="x">X coordinate</param>
    /// <param name="y">Y coordinate</param>
    /// <param name="isPointerBtnDown">Whether the button is pressed</param>
    /// <param name="isPointerMove">Whether this is a movement event</param>
    public void SetPointerState(PaperMouseBtn btn, float x, float y, bool isPointerBtnDown, bool isPointerMove)
    {
        int index = (int)btn;
        LastButtonPressed = btn;

        if (!isPointerMove)
        {
            ReportState(_pointerPrevState[index], ref _pointerCurState[index], ref _pointerPendingChanges[index], isPointerBtnDown);
            _pointerClickPos[index] = new Float2(x, y);
        }
        else
        {
            _pointerPos = new Float2(x, y);
            _pointerPresent = true;
        }
    }

    /// <summary> Sets the mouse wheel scroll delta for the current frame. </summary>
    public void SetPointerWheel(float wheel)
    {
        PointerWheel = wheel;
    }

    /// <summary> Sets the horizontal wheel scroll delta for the current frame, from a tilting wheel or a trackpad. Positive scrolls toward the start (left). </summary>
    public void SetPointerWheelX(float wheel)
    {
        PointerWheelX = wheel;
    }

    /// <summary> Adds each character of the text to the input queue, converting carriage returns to newlines. </summary>
    public void AddInputCharacter(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        if (text.Length == 1)
        {
            char c = text[0];
            if (c == '\r')
                c = '\n';

            InputString.Enqueue(c);
        }
        else
        {
            foreach (char c in text)
            {
                if (c == '\r')
                    InputString.Enqueue('\n');
                else
                    InputString.Enqueue(c);
            }
        }
    }

    #endregion

    #region Input State Queries

    #region Keyboard Queries

    /// <summary>Whether the platform's command key is down: Cmd on macOS, Ctrl everywhere else.</summary>
    public bool IsCommandDown() => RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
        ? IsKeyDown(PaperKey.LeftSuper) || IsKeyDown(PaperKey.RightSuper)
        : IsKeyDown(PaperKey.LeftControl) || IsKeyDown(PaperKey.RightControl);

    /// <summary>
    /// Checks if a key is currently down.
    /// </summary>
    /// <param name="key">The key to query.</param>
    public bool IsKeyDown(PaperKey key) => _keyCurState[(int)key];

    /// <summary>
    /// Checks if a key is currently up.
    /// </summary>
    /// <param name="key">The key to query.</param>
    public bool IsKeyUp(PaperKey key) => !_keyCurState[(int)key];

    /// <summary>
    /// Checks if a key was just pressed this frame.
    /// </summary>
    /// <param name="key">The key to query.</param>
    public bool IsKeyPressed(PaperKey key) => !_keyPrevState[(int)key] && _keyCurState[(int)key];

    /// <summary>
    /// Checks if a key was just released this frame.
    /// </summary>
    /// <param name="key">The key to query.</param>
    public bool IsKeyReleased(PaperKey key) => _keyPrevState[(int)key] && !_keyCurState[(int)key];

    /// <summary>
    /// Checks if a key has been held down for the specified duration.
    /// </summary>
    /// <param name="key">The key to query.</param>
    /// <param name="holdDuration">Minimum time in seconds the key must be held.</param>
    /// <returns><c>true</c> if the key has been held for at least <paramref name="holdDuration"/> seconds.</returns>
    public bool IsKeyHeld(PaperKey key, float holdDuration = 0.5f) => IsKeyDown(key) && _keyPressedTime[(int)key] >= holdDuration;

    /// <summary>
    /// Checks if a key is auto-repeating this frame.
    /// </summary>
    /// <param name="key">The key to query.</param>
    public bool IsKeyRepeating(PaperKey key) =>
        _keyAutoRepeatEnabled && _keyCurState[(int)key] && _keyRepeating[(int)key];

    /// <summary>
    /// Checks if a key was just pressed or is auto-repeating this frame.
    /// </summary>
    /// <param name="key">The key to query.</param>
    public bool IsKeyPressedOrRepeating(PaperKey key) =>
        IsKeyPressed(key); // A repeat is reported as a new press

    #endregion

    #region Mouse Queries

    /// <summary>
    /// Checks if a mouse button is currently down.
    /// </summary>
    /// <param name="btn">The mouse button to query.</param>
    public bool IsPointerDown(PaperMouseBtn btn) => _pointerCurState[(int)btn];

    /// <summary>
    /// Checks if a mouse button is currently up.
    /// </summary>
    /// <param name="btn">The mouse button to query.</param>
    public bool IsPointerUp(PaperMouseBtn btn) => !_pointerCurState[(int)btn];

    /// <summary>
    /// Checks if a mouse button was just pressed this frame.
    /// </summary>
    /// <param name="btn">The mouse button to query.</param>
    public bool IsPointerPressed(PaperMouseBtn btn) => !_pointerPrevState[(int)btn] && _pointerCurState[(int)btn];

    /// <summary>
    /// Checks if a mouse button was just released this frame.
    /// </summary>
    /// <param name="btn">The mouse button to query.</param>
    public bool IsPointerReleased(PaperMouseBtn btn) => _pointerPrevState[(int)btn] && !_pointerCurState[(int)btn];

    /// <summary>
    /// Checks if a mouse button has been held down for the specified duration.
    /// </summary>
    /// <param name="btn">The mouse button to query.</param>
    /// <param name="holdDuration">Minimum time in seconds the button must be held.</param>
    /// <returns><c>true</c> if the button has been held for at least <paramref name="holdDuration"/> seconds.</returns>
    public bool IsPointerHeld(PaperMouseBtn btn, float holdDuration = 0.5f) => IsPointerDown(btn) && _pointerPressedTime[(int)btn] >= holdDuration;

    /// <summary> Checks whether the specified mouse button was double-clicked within the time and distance thresholds. </summary>
    public bool IsPointerDoubleClick(PaperMouseBtn btn) =>
        IsPointerPressed(btn) && IsInDoubleClickWindow((int)btn);

    // Whether the pointer is close enough to the last click, in time and distance, for a press to pair with it.
    private bool IsInDoubleClickWindow(int button)
    {
        Float2 moved = PointerPos - _pointerLastClickPos[button];
        Int2 system = SystemInformation.DoubleClickDistance;
        Float2 allowed = PointerKind == PaperPointerKind.Touch ? new Float2(DoubleTapDistance, DoubleTapDistance) : new Float2(system.X, system.Y);
        return _time < _pointerLastClickTime[button] && Math.Abs(moved.X) <= allowed.X && Math.Abs(moved.Y) <= allowed.Y;
    }

    /// <summary>
    /// Gets the position where a mouse button was clicked.
    /// </summary>
    /// <param name="btn">The mouse button to query.</param>
    public Float2 GetPointerClickPos(PaperMouseBtn btn) => _pointerClickPos[(int)btn];

    /// <summary> Returns whether the pointer position lies within the axis-aligned rectangle (x, y, width, height), inclusive of its edges. </summary>
    public bool IsPointerOverRect(float x, float y, float width, float height)
    {
        return _pointerPos.X >= x && _pointerPos.X <= x + width &&
               _pointerPos.Y >= y && _pointerPos.Y <= y + height;
    }

    #endregion

    #endregion

    #region UI Control

    /// <summary>
    /// Sets the visibility of the cursor.
    /// </summary>
    /// <param name="visible">Whether the cursor should be visible</param>
    public void SetCursorVisibility(bool visible) => OnCursorVisibilitySet?.Invoke(visible);

    #endregion
}

/// <summary>
/// Interface for clipboard handling operations.
/// </summary>
public interface IClipboardHandler
{
    /// <summary>
    /// Gets text from the clipboard.
    /// </summary>
    string GetClipboardText();

    /// <summary>
    /// Sets text to the clipboard.
    /// </summary>
    void SetClipboardText(string text);
}

/// <summary> Identifies a key on the Paper input device. </summary>
public enum PaperKey
{
    Unknown = 0,

    // Alphanumeric keys
    A, B, C, D, E, F, G, H, I, J, K, L, M,
    N, O, P, Q, R, S, T, U, V, W, X, Y, Z,

    Num1, Num2, Num3, Num4, Num5, Num6, Num7, Num8, Num9, Num0,

    // Function keys
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,

    // Special keys
    Enter, Escape, Backspace, Tab, Space,
    Minus, Equals, LeftBracket, RightBracket, Backslash,
    Semicolon, Apostrophe, Grave, Comma, Period, Slash,

    CapsLock, PrintScreen, ScrollLock, Pause,
    Insert, Home, PageUp, Delete, End, PageDown,
    Right, Left, Down, Up,

    // Keypad
    NumLock, KeypadDivide, KeypadMultiply, KeypadMinus, KeypadPlus, KeypadEnter, KeypadEquals,
    Keypad1, Keypad2, Keypad3, Keypad4, Keypad5, Keypad6, Keypad7, Keypad8, Keypad9, Keypad0,
    KeypadDecimal,

    // Modifier keys
    LeftControl, LeftShift, LeftAlt, LeftSuper,
    RightControl, RightShift, RightAlt, RightSuper,

    // Media keys
    AudioNext, AudioPrevious, AudioStop, AudioPlay, AudioMute,

    // Application control keys
    Application, Menu, Select, Help
}

/// <summary>
/// Enumeration of mouse buttons.
/// </summary>
public enum PaperMouseBtn
{
    Unknown = 0,
    Left,
    Middle,
    Right,
    Button4,
    Button5,
    Button6,
    Button7,
    Button8
}

/// <summary>What is driving the pointer, so widgets can adapt, for example scrolling by dragging content under touch.</summary>
public enum PaperPointerKind
{
    Mouse,
    /// <summary>A ray cast into the canvas, a laser or a mouse aimed at a canvas placed in a 3D scene.</summary>
    Ray,
    /// <summary>A finger or stylus pressing the canvas directly.</summary>
    Touch,
}
