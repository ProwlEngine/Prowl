// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.PaperUI;
using Prowl.Runtime.Diagnostics;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Central input management system for Prowl Engine. Provides both low-level direct input queries and high-level
/// action-based input.
/// </summary>
/// <remarks>
/// <para>
/// Every query is forwarded to <see cref="Current"/>, the topmost handler on <see cref="Handlers"/>. When no
/// handler has been pushed (for example before the window opens, or in tests) a built-in null handler is used
/// instead, so every query returns a safe default (<c>false</c>, zero or an empty string) rather than throwing.
/// </para>
/// <para>
/// The window's handler samples keyboard, mouse and gamepad state once per frame, so polled values such as
/// <see cref="GetKeyDown"/> and <see cref="MousePosition"/> are stable for the whole frame and can be read any
/// number of times. A "down" or "up" query is <c>true</c> for exactly one frame per transition, and a press and
/// release that both happen between two samples is not seen at all.
/// </para>
/// <para>
/// Gamepad buttons, sticks and triggers are only read while the window has focus, so a game in the background
/// doesn't react to a pad being used for something else.
/// </para>
/// </remarks>
public static class Input
{
    private static Stack<IInputHandler> s_handlers = [];
    [HeldStatic] private static List<InputActionMap> s_actionMaps = [];
    private static double s_currentTime = 0;

    /// <summary>
    /// The stack of input handlers. The topmost handler is <see cref="Current"/> and receives every query;
    /// handlers lower down are only reached if the topmost one forwards to them (as the editor's Game View
    /// handler does). Prefer <see cref="PushHandler"/> and <see cref="PopHandler"/> over changing it directly.
    /// </summary>
    public static Stack<IInputHandler> Handlers => s_handlers;
    private static readonly NullInputHandler s_nullHandler = new();

    /// <summary>
    /// The handler that answers every query: the topmost entry of <see cref="Handlers"/>, or a no-op handler
    /// that reports nothing pressed, zero positions and an empty clipboard when the stack is empty. Never
    /// <c>null</c>.
    /// </summary>
    public static IInputHandler Current => s_handlers.Count > 0 ? s_handlers.Peek() : s_nullHandler;

    /// <summary>
    /// Pushes <paramref name="handler"/> onto the handler stack, making it <see cref="Current"/>. Event
    /// subscriptions made through <see cref="OnKeyEvent"/> or <see cref="OnMouseEvent"/> before the push stay
    /// on the previous handler.
    /// </summary>
    /// <param name="handler">The handler that should answer input queries from now on.</param>
    public static void PushHandler(IInputHandler handler) => s_handlers.Push(handler);

    /// <summary>
    /// Removes the topmost handler from the handler stack, so the one below it (or the no-op handler, if the
    /// stack is now empty) becomes <see cref="Current"/>. The removed handler is not disposed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handler stack is empty.</exception>
    public static void PopHandler() => s_handlers.Pop();

    /// <summary>
    /// The system clipboard as text. Reads return an empty string, never <c>null</c>, when the clipboard is
    /// empty, holds something that cannot be converted to text (an image, a file list), or cannot be read.
    /// Writing <c>null</c> stores an empty string. A write that fails, for example because another application
    /// has the clipboard open, is silently ignored. With no handler pushed, reads return an empty string and
    /// writes do nothing.
    /// </summary>
    public static string Clipboard
    {
        get => Current.Clipboard;
        set => Current.Clipboard = value;
    }

    /// <summary>
    /// Raised when a keyboard key changes state. The arguments are the key and <c>true</c> if it went down or
    /// <c>false</c> if it went up.
    /// </summary>
    /// <remarks>
    /// Raised while the frame's input is sampled, not the moment the OS reports the key, and at most once per
    /// key per frame: a key pressed and released between two samples raises nothing, and key repeat does not
    /// raise further events. The handler is added to <see cref="Current"/> at the time of subscribing, so
    /// unsubscribe while the same handler is current; pushing or popping a handler in between leaves the
    /// subscription on the old one. Subscriptions made while no handler is pushed are discarded.
    /// </remarks>
    public static event Action<KeyCode, bool> OnKeyEvent
    {
        add => Current.OnKeyEvent += value;
        remove => Current.OnKeyEvent -= value;
    }

    /// <summary>
    /// Raised when a mouse button changes state or the mouse moves. The arguments are, in order: the button,
    /// the cursor's X and Y position in pixels, whether the button is now pressed, and whether this is a move
    /// event rather than a button event.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a button event the fourth argument is <c>true</c> on press and <c>false</c> on release, and the
    /// fifth is <c>false</c>. For a move event the fourth argument is always <c>false</c>, the fifth is
    /// <c>true</c>, and the button is the held button (left first, then right, then middle) or
    /// <see cref="MouseButton.Unknown"/> when none of those is held.
    /// </para>
    /// <para>
    /// The position is the handler's own <see cref="IInputHandler.MousePosition"/>, which for the window
    /// handler is window pixels and ignores the cursor lock (unlike <see cref="MousePosition"/>). Events are
    /// raised at most once per button (and once for movement) per frame, while input is sampled. Subscriptions
    /// attach to the handler that is <see cref="Current"/> when subscribing; see <see cref="OnKeyEvent"/>.
    /// </para>
    /// </remarks>
    public static event Action<MouseButton, float, float, bool, bool> OnMouseEvent
    {
        add => Current.OnMouseEvent += value;
        remove => Current.OnMouseEvent -= value;
    }

    /// <summary>
    /// The cursor position in pixels as of the previous frame's sample, in the same space as
    /// <see cref="MousePosition"/>. While <see cref="CursorLocked"/> it is <see cref="CursorLockCenter"/>, the
    /// same as <see cref="MousePosition"/>.
    /// </summary>
    public static Int2 PrevMousePosition => CursorLocked ? LockedMousePosition : Current.PrevMousePosition;

    /// <summary>
    /// The cursor position in pixels as of this frame's sample, with the origin at the top-left and Y
    /// increasing downward. It is not clamped to the window, so it can be negative or past the window's size
    /// when the cursor is outside it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Normally reported in window pixels. In the editor, while gameplay code is running, it is reported in
    /// the Game View's render-target pixels instead, to match <c>Camera.PixelWidth</c> and
    /// <c>Camera.PixelHeight</c>.
    /// </para>
    /// <para>
    /// While <see cref="CursorLocked"/>, reading it returns <see cref="CursorLockCenter"/> (mapped into the
    /// same space) rather than the real position; use <see cref="MouseDelta"/> to read movement.
    /// </para>
    /// <para>
    /// Setting it moves the OS cursor to the given position, in the same space it is read in, and also sets
    /// <see cref="PrevMousePosition"/> so the jump does not show up in <see cref="MouseDelta"/>. Setting it with
    /// no handler pushed does nothing.
    /// </para>
    /// </remarks>
    public static Int2 MousePosition
    {
        get => CursorLocked ? LockedMousePosition : Current.MousePosition;
        set => Current.MousePosition = value;
    }

    // CursorLockCenter is window-space; the handler maps it into whatever space it reports positions
    // in, so a locked cursor stays consistent with an unlocked one (render-target pixels in the editor's
    // Game View, window pixels everywhere else).
    private static Int2 LockedMousePosition => Current.MapWindowPosition(CursorLockCenter);

    /// <summary>
    /// How far the cursor moved since the previous frame, in pixels, with positive Y meaning downward. Unbounded:
    /// it is not limited by the window or screen edges while the cursor is locked, which makes it the value to
    /// use for mouse-look. It is zero on the frame <see cref="MousePosition"/> is set, and zero at the edge of
    /// <see cref="CursorConfineBounds"/> while the cursor is confined and held against it.
    /// </summary>
    public static Float2 MouseDelta => Current.MouseDelta;

    /// <summary>
    /// The vertical scroll wheel movement this frame, in wheel notches (fractional on trackpads and
    /// high-resolution wheels). Positive scrolls up, away from the user; zero when the wheel did not move.
    /// </summary>
    public static float MouseWheelDelta => Current.MouseWheelDelta;

    /// <summary>
    /// The horizontal scroll (tilting wheel or trackpad swipe) this frame, in the same units as
    /// <see cref="MouseWheelDelta"/>. Positive scrolls left; zero when there was no horizontal scroll or the
    /// handler does not support it.
    /// </summary>
    public static float MouseWheelDeltaX => Current.MouseWheelDeltaX;

    /// <summary>
    /// The number of fingers on the screen, including any that lifted this frame. The first finger also moves the
    /// mouse and holds its left button, so single touch works without reading touches. See <see cref="IsMouseFromTouch"/>.
    /// </summary>
    public static int TouchCount => Current.TouchCount;

    /// <summary>Returns a finger on the screen, as of this frame.</summary>
    /// <param name="index">From 0 to <see cref="TouchCount"/> - 1. A finger's index can change, its <see cref="Touch.Id"/> does not.</param>
    /// <returns>The touch, or a default one when the index is out of range.</returns>
    public static Touch GetTouch(int index) => Current.GetTouch(index);

    /// <summary>
    /// Whether the mouse is following the first finger on a touch screen rather than a real mouse. Stays <c>true</c>
    /// after the finger lifts, until a mouse is used.
    /// </summary>
    public static bool IsMouseFromTouch => Current.IsMouseFromTouch;

    /// <summary>
    /// Removes and returns the next character typed this frame, or <c>null</c> once none are left. Each
    /// character is returned only once, so if more than one consumer reads this they will each miss
    /// characters; prefer <see cref="InputString"/> for text input. Characters not read by the end of the frame
    /// are discarded.
    /// </summary>
    /// <returns>The next unread typed character this frame, or <c>null</c> if there are none.</returns>
    public static char? GetPressedChar() => Current.GetPressedChar();

    /// <summary>
    /// The characters typed this frame, in order, read non-destructively so any number of consumers can read
    /// it in the same frame. Includes characters produced by key repeat and follows the user's keyboard layout.
    /// Empty when nothing was typed. Prefer this over <see cref="GetPressedChar"/> for text input.
    /// </summary>
    public static string InputString => Current.InputString;

    /// <summary>
    /// Returns whether <paramref name="key"/> is held down. Stays <c>true</c> for every frame the key is held,
    /// including the frame it went down. If more than one keyboard is attached, the key counts as held while it
    /// is held on any of them.
    /// </summary>
    /// <param name="key">
    /// The key to check. Keys are identified by physical position on a US layout, not by the character they
    /// produce, so <see cref="KeyCode.W"/> is the key above <see cref="KeyCode.S"/> on any layout.
    /// <see cref="KeyCode.Unknown"/> always returns <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if the key is held this frame; otherwise <c>false</c>.</returns>
    public static bool GetKey(KeyCode key) => Current.GetKey(key);

    /// <summary>
    /// Returns whether <paramref name="key"/> went down this frame. <c>true</c> for only the one frame the key
    /// changes from released to held; key repeat does not make it <c>true</c> again.
    /// </summary>
    /// <param name="key">The key to check. <see cref="KeyCode.Unknown"/> always returns <c>false</c>.</param>
    /// <returns><c>true</c> if the key was pressed this frame; otherwise <c>false</c>.</returns>
    public static bool GetKeyDown(KeyCode key) => Current.GetKeyDown(key);

    /// <summary>
    /// Returns whether <paramref name="key"/> was released this frame. <c>true</c> for only the one frame the key
    /// changes from held to released.
    /// </summary>
    /// <param name="key">The key to check. <see cref="KeyCode.Unknown"/> always returns <c>false</c>.</param>
    /// <returns><c>true</c> if the key was released this frame; otherwise <c>false</c>.</returns>
    public static bool GetKeyUp(KeyCode key) => Current.GetKeyUp(key);

    /// <summary>
    /// Returns whether a mouse button is held down. Stays <c>true</c> for every frame the button is held,
    /// including the frame it went down.
    /// </summary>
    /// <param name="button">
    /// The button, as a <see cref="MouseButton"/> value cast to <c>int</c>: 0 is left, 1 is right, 2 is middle and
    /// 3 to 11 are the extra buttons. Any other value returns <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if the button is held this frame; otherwise <c>false</c>.</returns>
    public static bool GetMouseButton(int button) => Current.GetMouseButton(button);

    /// <summary>
    /// Returns whether a mouse button went down this frame. <c>true</c> for only the one frame the button changes
    /// from released to held.
    /// </summary>
    /// <param name="button">The button, as for <see cref="GetMouseButton"/>. Any other value returns <c>false</c>.</param>
    /// <returns><c>true</c> if the button was pressed this frame; otherwise <c>false</c>.</returns>
    public static bool GetMouseButtonDown(int button) => Current.GetMouseButtonDown(button);

    /// <summary>
    /// Returns whether a mouse button was released this frame. <c>true</c> for only the one frame the button
    /// changes from held to released.
    /// </summary>
    /// <param name="button">The button, as for <see cref="GetMouseButton"/>. Any other value returns <c>false</c>.</param>
    /// <returns><c>true</c> if the button was released this frame; otherwise <c>false</c>.</returns>
    public static bool GetMouseButtonUp(int button) => Current.GetMouseButtonUp(button);

    /// <summary>
    /// Shows or hides the hardware cursor. The setting is remembered, so a cursor hidden here stays hidden after
    /// an unlock through <see cref="CursorLockState"/>. While the cursor is <see cref="CursorLockMode.Locked"/>
    /// it is hidden regardless of this setting. Same as setting <see cref="CursorVisible"/>.
    /// </summary>
    /// <param name="visible"><c>true</c> to show the cursor; <c>false</c> to hide it.</param>
    public static void SetCursorVisible(bool visible)
    {
        s_cursorVisible = visible;
        Current.ApplyCursorState(s_cursorVisible, s_lockMode);
    }

    /// <summary>
    /// Sets the hardware cursor shape. Hook this to <c>Paper.OnCursorChange</c> so hovered elements can request a
    /// shape (pointer, resize, text, ...). Ignored while the cursor is hidden or locked. Shapes the backend has no
    /// cursor for fall back to a close match: <see cref="PaperCursor.Grab"/> and
    /// <see cref="PaperCursor.Grabbing"/> show the hand, and unsupported shapes show the default arrow.
    /// </summary>
    /// <param name="shape">The shape to show.</param>
    /// <param name="miceIndex">The index of the mouse whose cursor to change. 0 is the system cursor.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="miceIndex"/> is not the index of an attached mouse.
    /// </exception>
    public static void SetCursorShape(PaperCursor shape, int miceIndex = 0) => Current.SetCursorShape(shape, miceIndex);

    /// <summary>
    /// Whether <see cref="CursorLockState"/> is <see cref="CursorLockMode.Locked"/> (hidden and pinned to
    /// <see cref="CursorLockCenter"/>). <c>false</c> while merely <see cref="CursorLockMode.Confined"/>.
    /// </summary>
    public static bool CursorLocked => s_lockMode == CursorLockMode.Locked;

    /// <summary>
    /// How the cursor is constrained, independently of <see cref="CursorVisible"/>. Defaults to
    /// <see cref="CursorLockMode.None"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Setting the current value does nothing and raises no event. Setting <see cref="CursorLockMode.Locked"/>
    /// or <see cref="CursorLockMode.Confined"/> while the topmost lock context has
    /// <see cref="CursorLockContext.AllowLock"/> turned off is rejected: <see cref="OnCursorLockFailed"/> is
    /// raised and the mode is unchanged. Setting <see cref="CursorLockMode.None"/> always succeeds.
    /// </para>
    /// <para>
    /// A successful change to <see cref="CursorLockMode.Locked"/> or <see cref="CursorLockMode.Confined"/>
    /// raises <see cref="OnCursorLocked"/>, including a switch from one to the other. Unlike
    /// <see cref="UnlockCursor"/>, setting <see cref="CursorLockMode.None"/> here does not show a cursor that
    /// <see cref="LockCursor"/> hid.
    /// </para>
    /// </remarks>
    public static CursorLockMode CursorLockState
    {
        get => s_lockMode;
        set
        {
            if (value == s_lockMode) return;

            if (value != CursorLockMode.None && !TopLockContext.AllowLock)
            {
                OnCursorLockFailed?.Invoke();
                return;
            }

            s_lockMode = value;
            Current.ApplyCursorState(s_cursorVisible, s_lockMode);

            // Confined traps the pointer as effectively as Locked, so it needs the same escape prompt.
            if (value != CursorLockMode.None)
                OnCursorLocked?.Invoke();
        }
    }

    /// <summary>
    /// Whether the hardware cursor is drawn. Defaults to <c>true</c>. Reads back the last value set here,
    /// through <see cref="SetCursorVisible"/>, or by <see cref="LockCursor"/> and <see cref="UnlockCursor"/>;
    /// it does not become <c>false</c> just because <see cref="CursorLockMode.Locked"/> is hiding the cursor.
    /// </summary>
    public static bool CursorVisible
    {
        get => s_cursorVisible;
        set => SetCursorVisible(value);
    }

    /// <summary>
    /// The window-space point, in pixels, that the cursor is locked to, as defined by the topmost lock context.
    /// With no context pushed this is the center of the window. <see cref="MousePosition"/> reports this point
    /// (mapped into its own space) while <see cref="CursorLocked"/>.
    /// </summary>
    public static Int2 CursorLockCenter => TopLockContext.GetLockCenter();

    /// <summary>
    /// The inclusive window-space rect, in pixels, that <see cref="CursorLockMode.Confined"/> holds the cursor
    /// inside, as defined by the topmost lock context. With no context pushed this is the whole window, from
    /// (0, 0) to (width - 1, height - 1).
    /// </summary>
    /// <remarks>
    /// The cursor is only held inside while the window has focus.
    /// </remarks>
    public static IntRect CursorConfineBounds => TopLockContext.GetConfineBounds();

    private static CursorLockMode s_lockMode = CursorLockMode.None;
    private static bool s_cursorVisible = true;

    private static readonly Stack<CursorLockContext> s_lockContextStack = new();
    private static readonly CursorLockContext s_defaultLockContext = new();

    private static CursorLockContext TopLockContext => s_lockContextStack.Count > 0
        ? s_lockContextStack.Peek()
        : s_defaultLockContext;

    /// <summary>
    /// Raised after the cursor becomes <see cref="CursorLockMode.Locked"/> or <see cref="CursorLockMode.Confined"/>,
    /// including a switch between the two. Not raised by a request for the mode the cursor is already in. The
    /// editor hooks this to show a toast explaining how to release the cursor.
    /// </summary>
    public static event Action? OnCursorLocked;

    /// <summary>
    /// Raised when a request to lock or confine the cursor is rejected because the topmost lock context has
    /// <see cref="CursorLockContext.AllowLock"/> turned off. Not raised for a request for the mode the cursor is
    /// already in. The editor hooks this to show a toast.
    /// </summary>
    public static event Action? OnCursorLockFailed;

    /// <summary>
    /// Pushes a lock context that defines where the cursor centers, the bounds it is confined to, and whether
    /// locking is allowed. The topmost context controls behavior. Does not lock the cursor by itself, and does
    /// not release a cursor that is already locked even if <paramref name="context"/> disallows locking; only
    /// later lock requests are refused.
    /// </summary>
    /// <param name="context">The context to make topmost.</param>
    public static void PushLockContext(CursorLockContext context) => s_lockContextStack.Push(context);

    /// <summary>Returns whether <paramref name="context"/> is the topmost pushed lock context.</summary>
    /// <param name="context">The context to check.</param>
    /// <returns>
    /// <c>true</c> if <paramref name="context"/> is the same instance as the topmost pushed context;
    /// <c>false</c> otherwise, including when no context has been pushed.
    /// </returns>
    public static bool IsTopLockContext(CursorLockContext context) => s_lockContextStack.Count > 0 && ReferenceEquals(s_lockContextStack.Peek(), context);

    /// <summary>
    /// Pops the topmost lock context. Does nothing if no context has been pushed. If the cursor is locked or
    /// confined and the stack becomes empty, or the new top disallows locking, the cursor is released and shown
    /// as if by <see cref="UnlockCursor"/>. This happens even though locking is allowed with no context pushed.
    /// </summary>
    public static void PopLockContext()
    {
        if (s_lockContextStack.Count == 0) return;
        s_lockContextStack.Pop();

        // If constrained but no context remains, or new top disallows it, release the cursor
        if (s_lockMode != CursorLockMode.None && (s_lockContextStack.Count == 0 || !TopLockContext.AllowLock))
            UnlockCursor();
    }

    /// <summary>
    /// Locks the cursor: hides it, pins it to <see cref="CursorLockCenter"/> and makes
    /// <see cref="MousePosition"/> report that point. Uses the topmost lock context to determine the center.
    /// If the topmost context disallows locking, <see cref="OnCursorLockFailed"/> is raised and the cursor's
    /// lock mode and visibility are left unchanged. Also sets <see cref="CursorVisible"/> to <c>false</c>.
    /// </summary>
    public static void LockCursor()
    {
        CursorLockState = CursorLockMode.Locked;
        if (CursorLocked) // the context can refuse; don't hide a cursor that never locked
            SetCursorVisible(false);
    }

    /// <summary>
    /// Releases any cursor constraint and shows the cursor again, setting <see cref="CursorVisible"/> to
    /// <c>true</c> even if it had been hidden through <see cref="SetCursorVisible"/>. Setting
    /// <see cref="CursorLockState"/> to <see cref="CursorLockMode.None"/> directly releases the cursor without
    /// changing its visibility. Safe to call when the cursor is not locked.
    /// </summary>
    public static void UnlockCursor()
    {
        CursorLockState = CursorLockMode.None;
        SetCursorVisible(true);
    }

    /// <summary>
    /// Returns the number of gamepads currently connected. Connected pads are not necessarily in slots
    /// 0 to count - 1, so scan up to <see cref="GetGamepadSlotCount"/> and check
    /// <see cref="IsGamepadConnected"/> to find them.
    /// </summary>
    /// <returns>The number of connected gamepads, or 0 if there are none or no handler is pushed.</returns>
    public static int GetGamepadCount() => Current.GetGamepadCount();

    /// <summary>
    /// Returns the number of gamepad slots, connected or not. A gamepad takes the lowest free slot when it connects
    /// and keeps it until it disconnects, which frees the slot for the next one, so slots can be empty. This is the
    /// index range to scan when looking for a device - <see cref="GetGamepadCount"/> is how many are actually attached.
    /// </summary>
    /// <returns>The number of gamepad slots, or 0 if no handler is pushed.</returns>
    public static int GetGamepadSlotCount() => Current.GetGamepadSlotCount();

    /// <summary>Returns whether a gamepad is connected in the given slot.</summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. Out-of-range values, including negative
    /// ones, return <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if a gamepad is connected in that slot; otherwise <c>false</c>.</returns>
    public static bool IsGamepadConnected(int gamepadIndex = 0) => Current.IsGamepadConnected(gamepadIndex);

    /// <summary>
    /// Returns whether a gamepad button is held down. Stays <c>true</c> for every frame the button is held,
    /// including the frame it went down. Buttons use the standard Xbox-style layout regardless of the pad's own
    /// labels, so <see cref="GamepadButton.A"/> is the bottom face button.
    /// </summary>
    /// <param name="button">The button to check. <see cref="GamepadButton.Unknown"/> always returns <c>false</c>.</param>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if the button is held this frame; otherwise <c>false</c>.</returns>
    public static bool GetGamepadButton(GamepadButton button, int gamepadIndex = 0) => Current.GetGamepadButton(gamepadIndex, button);

    /// <summary>
    /// Returns whether a gamepad button went down this frame. <c>true</c> for only the one frame the button
    /// changes from released to held.
    /// </summary>
    /// <param name="button">The button to check. <see cref="GamepadButton.Unknown"/> always returns <c>false</c>.</param>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if the button was pressed this frame; otherwise <c>false</c>.</returns>
    public static bool GetGamepadButtonDown(GamepadButton button, int gamepadIndex = 0) => Current.GetGamepadButtonDown(gamepadIndex, button);

    /// <summary>
    /// Returns whether a gamepad button was released this frame. <c>true</c> for only the one frame the button
    /// changes from held to released. A button held while its gamepad disconnects does not report a release.
    /// </summary>
    /// <param name="button">The button to check. <see cref="GamepadButton.Unknown"/> always returns <c>false</c>.</param>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if the button was released this frame; otherwise <c>false</c>.</returns>
    public static bool GetGamepadButtonUp(GamepadButton button, int gamepadIndex = 0) => Current.GetGamepadButtonUp(gamepadIndex, button);

    /// <summary>
    /// Returns the position of a gamepad's left stick. No dead zone is applied, so a stick at rest may report
    /// small non-zero values.
    /// </summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns <see cref="Float2.Zero"/>.
    /// </param>
    /// <returns>
    /// The stick position, each axis from -1 to 1, with positive X to the right and positive Y up. The length can
    /// exceed 1 on the diagonals for pads with a square stick range. <see cref="Float2.Zero"/> if the pad has no
    /// such stick.
    /// </returns>
    public static Float2 GetGamepadLeftStick(int gamepadIndex = 0) => Current.GetGamepadAxis(gamepadIndex, 0);

    /// <summary>
    /// Returns the position of a gamepad's right stick. No dead zone is applied, so a stick at rest may report
    /// small non-zero values.
    /// </summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns <see cref="Float2.Zero"/>.
    /// </param>
    /// <returns>
    /// The stick position, each axis from -1 to 1, with positive X to the right and positive Y up. The length can
    /// exceed 1 on the diagonals for pads with a square stick range. <see cref="Float2.Zero"/> if the pad has no
    /// such stick.
    /// </returns>
    public static Float2 GetGamepadRightStick(int gamepadIndex = 0) => Current.GetGamepadAxis(gamepadIndex, 1);

    /// <summary>
    /// Returns how far a gamepad's left trigger is pulled. No dead zone is applied. Pads with digital triggers
    /// report only 0 or 1.
    /// </summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns 0.
    /// </param>
    /// <returns>
    /// From 0 (released) to 1 (fully pulled), clamped to that range. 0 if the pad has no such trigger.
    /// </returns>
    public static float GetGamepadLeftTrigger(int gamepadIndex = 0) => Current.GetGamepadTrigger(gamepadIndex, 0);

    /// <summary>
    /// Returns how far a gamepad's right trigger is pulled. No dead zone is applied. Pads with digital triggers
    /// report only 0 or 1.
    /// </summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns 0.
    /// </param>
    /// <returns>
    /// From 0 (released) to 1 (fully pulled), clamped to that range. 0 if the pad has no such trigger.
    /// </returns>
    public static float GetGamepadRightTrigger(int gamepadIndex = 0) => Current.GetGamepadTrigger(gamepadIndex, 1);

    /// <summary>
    /// Sets a gamepad's vibration motor speeds until changed again. Pass 0 for both motors to stop it. Cancels
    /// the timed stop of an earlier <see cref="VibrateGamepad"/> call on the same pad, so the new speeds last
    /// until changed. Does nothing if the slot has no connected gamepad or the pad has fewer than two vibration
    /// motors.
    /// </summary>
    /// <param name="leftMotor">The left (low-frequency) motor speed, from 0 (off) to 1 (full).</param>
    /// <param name="rightMotor">The right (high-frequency) motor speed, from 0 (off) to 1 (full).</param>
    /// <param name="gamepadIndex">The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1.</param>
    public static void SetGamepadVibration(float leftMotor, float rightMotor, int gamepadIndex = 0)
    {
        s_vibrationEnds.Remove(gamepadIndex);
        Current.SetGamepadVibration(gamepadIndex, leftMotor, rightMotor);
    }

    private static readonly Dictionary<int, double> s_vibrationEnds = [];
    private static readonly List<int> s_expiredVibrations = [];

    /// <summary>
    /// Vibrates a gamepad for <paramref name="seconds"/> of real time, then stops it. The stop happens even if
    /// whatever started it is gone and even while the game is paused or time-scaled. A later call on the same
    /// pad replaces the earlier one, and <see cref="SetGamepadVibration"/> cancels it. Does nothing if the slot
    /// has no connected gamepad or the pad has fewer than two vibration motors.
    /// </summary>
    /// <remarks>
    /// The stop is checked once per frame, so the vibration lasts until the first frame at or after the end
    /// time and can run up to a frame longer than requested. A duration of zero or less stops it on the next
    /// frame.
    /// </remarks>
    /// <param name="leftMotor">The left (low-frequency) motor speed, from 0 (off) to 1 (full).</param>
    /// <param name="rightMotor">The right (high-frequency) motor speed, from 0 (off) to 1 (full).</param>
    /// <param name="seconds">How long to vibrate, in unscaled seconds.</param>
    /// <param name="gamepadIndex">The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1.</param>
    public static void VibrateGamepad(float leftMotor, float rightMotor, float seconds, int gamepadIndex = 0)
    {
        Current.SetGamepadVibration(gamepadIndex, leftMotor, rightMotor);
        s_vibrationEnds[gamepadIndex] = s_currentTime + seconds;
    }

    /// <summary>Stops every timed vibration whose end time has passed.</summary>
    private static void StopExpiredVibrations()
    {
        foreach ((int pad, double end) in s_vibrationEnds)
            if (s_currentTime >= end) s_expiredVibrations.Add(pad);

        foreach (int pad in s_expiredVibrations)
        {
            s_vibrationEnds.Remove(pad);
            Current.SetGamepadVibration(pad, 0f, 0f);
        }
        s_expiredVibrations.Clear();
    }

    /// <summary>
    /// Registers an input action map with the input system, so its actions are updated each frame while the
    /// map is enabled. Registering a map that is already registered does nothing. Maps are updated, and
    /// searched by <see cref="FindAction(string)"/>, in registration order.
    /// </summary>
    /// <param name="map">The map to register.</param>
    public static void RegisterActionMap(InputActionMap map)
    {
        if (!s_actionMaps.Contains(map))
            s_actionMaps.Add(map);
    }

    /// <summary>
    /// Unregisters an input action map, so its actions stop being updated. Does nothing if the map is not
    /// registered.
    /// </summary>
    /// <param name="map">The map to unregister.</param>
    public static void UnregisterActionMap(InputActionMap map) => s_actionMaps.Remove(map);

    /// <summary>
    /// The registered action maps, in registration order. This is a live read-only view, so it reflects later
    /// calls to <see cref="RegisterActionMap"/> and <see cref="UnregisterActionMap"/>.
    /// </summary>
    public static IReadOnlyList<InputActionMap> ActionMaps => s_actionMaps.AsReadOnly();

    /// <summary>
    /// Finds an action by name across all registered maps, enabled or not. If more than one map has an action
    /// with that name, the one in the earliest registered map is returned.
    /// </summary>
    /// <param name="actionName">The action's name. The match is case-sensitive.</param>
    /// <returns>The first matching action, or <c>null</c> if no registered map has one.</returns>
    public static InputAction? FindAction(string actionName)
    {
        foreach (InputActionMap map in s_actionMaps)
        {
            InputAction? action = map.FindAction(actionName);
            if (action != null)
                return action;
        }
        return null;
    }

    /// <summary>
    /// Finds an action in the registered map named <paramref name="mapName"/>. If more than one registered map
    /// has that name, only the earliest registered one is searched.
    /// </summary>
    /// <param name="mapName">The map's name. The match is case-sensitive.</param>
    /// <param name="actionName">The action's name. The match is case-sensitive.</param>
    /// <returns>
    /// The matching action, or <c>null</c> if no registered map has that name, the map has been disposed, or the
    /// map has no action with that name.
    /// </returns>
    public static InputAction? FindAction(string mapName, string actionName)
    {
        InputActionMap? map = s_actionMaps.FirstOrDefault(m => m.Name == mapName);
        return map.IsValid() ? map.FindAction(actionName) : null;
    }

    /// <summary>Updates all registered action maps. Should be called once per frame.</summary>
    internal static void UpdateActions(float deltaTime)
    {
        using FrameStatScope stats = FrameStats.Input.Scope();

        s_currentTime += deltaTime;

        if (s_vibrationEnds.Count > 0) StopExpiredVibrations();

        if (s_handlers.Count == 0)
            return;

        // Indexed, since a callback can register or unregister maps.
        for (int i = 0; i < s_actionMaps.Count; i++)
        {
            InputActionMap map = s_actionMaps[i];
            if (map.Enabled)
                map.UpdateActions(Current, (float)s_currentTime);
        }
    }

    /// <summary>
    /// Whether any keyboard key is held down. Stays <c>true</c> for every frame a key is held. Mouse and gamepad
    /// buttons do not count; see <see cref="AnyButtonDown"/>.
    /// </summary>
    public static bool AnyKey => Current.IsAnyKeyDown;

    private static readonly KeyCode[] s_anyKeys = [.. Enum.GetValues<KeyCode>().Distinct().Where(k => k != KeyCode.Unknown)];
    private static readonly MouseButton[] s_anyMouseButtons = [.. Enum.GetValues<MouseButton>().Where(b => b != MouseButton.Unknown)];
    private static readonly GamepadButton[] s_anyGamepadButtons = Enum.GetValues<GamepadButton>();

    /// <summary>
    /// <c>true</c> only on the frame a keyboard key goes down. Unlike <see cref="AnyKey"/> it does not stay
    /// <c>true</c> while the key is held, so a key held from before does not count. Mouse and gamepad buttons do
    /// not count; see <see cref="AnyButtonDown"/>.
    /// </summary>
    public static bool AnyKeyDown
    {
        get
        {
            IInputHandler handler = Current;
            foreach (KeyCode key in s_anyKeys)
                if (handler.GetKeyDown(key)) return true;
            return false;
        }
    }

    /// <summary>
    /// <c>true</c> only on the frame a keyboard key, mouse button, or button on any connected gamepad goes down.
    /// Moving a stick, pulling a trigger, moving the mouse or scrolling does not count.
    /// </summary>
    public static bool AnyButtonDown
    {
        get
        {
            if (AnyKeyDown) return true;

            IInputHandler handler = Current;
            foreach (MouseButton button in s_anyMouseButtons)
                if (handler.GetMouseButtonDown((int)button)) return true;

            for (int pad = 0; pad < handler.GetGamepadSlotCount(); pad++)
            {
                if (!handler.IsGamepadConnected(pad)) continue;
                foreach (GamepadButton button in s_anyGamepadButtons)
                    if (handler.GetGamepadButtonDown(pad, button)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Returns whether <paramref name="key"/> went down this frame while <paramref name="modifier"/> is held
    /// (e.g., Ctrl+S). Other held keys are not checked, so Ctrl+Shift+S also matches Ctrl+S, and the modifier
    /// must already be held when the key goes down: pressing the key first and then the modifier does not count.
    /// </summary>
    /// <param name="modifier">
    /// The key that must be held. Left and right modifiers are distinct keys, so passing
    /// <see cref="KeyCode.ControlLeft"/> does not match the right Ctrl key.
    /// </param>
    /// <param name="key">The key that must go down this frame.</param>
    /// <returns><c>true</c> on the one frame the combination is completed; otherwise <c>false</c>.</returns>
    public static bool GetKeyCombo(KeyCode modifier, KeyCode key) => GetKey(modifier) && GetKeyDown(key);

    /// <summary>Whether either the left or right Ctrl key is held.</summary>
    public static bool IsCtrlPressed => GetKey(KeyCode.ControlLeft) || GetKey(KeyCode.ControlRight);

    /// <summary>Whether either the left or right Shift key is held.</summary>
    public static bool IsShiftPressed => GetKey(KeyCode.ShiftLeft) || GetKey(KeyCode.ShiftRight);

    /// <summary>Whether either the left or right Alt key is held.</summary>
    public static bool IsAltPressed => GetKey(KeyCode.AltLeft) || GetKey(KeyCode.AltRight);

    /// <summary>
    /// Returns a direction from the held W, A, S and D keys. Keys are read by physical position, so on a
    /// non-US layout these are the keys in the US W, A, S and D positions (Z, Q, S and D on AZERTY).
    /// </summary>
    /// <returns>
    /// The direction with positive X to the right (D) and positive Y up (W), and a length of at most 1. A single
    /// key gives a unit axis, two adjacent keys give a diagonal of about (±0.707, ±0.707), opposite keys cancel
    /// out, and no keys give <see cref="Float2.Zero"/>.
    /// </returns>
    public static Float2 GetWASD() => GetDirection(KeyCode.W, KeyCode.S, KeyCode.A, KeyCode.D);

    /// <summary>Returns a direction from the held arrow keys.</summary>
    /// <returns>
    /// The direction with positive X to the right and positive Y up, and a length of at most 1. A single key gives
    /// a unit axis, two adjacent keys give a diagonal of about (±0.707, ±0.707), opposite keys cancel out, and no
    /// keys give <see cref="Float2.Zero"/>.
    /// </returns>
    public static Float2 GetArrowKeys() => GetDirection(KeyCode.Up, KeyCode.Down, KeyCode.Left, KeyCode.Right);

    /// <summary>Builds a direction from four held keys, clamped to a length of at most 1.</summary>
    private static Float2 GetDirection(KeyCode up, KeyCode down, KeyCode left, KeyCode right)
    {
        var input = new Float2((GetKey(right) ? 1 : 0) - (GetKey(left) ? 1 : 0), (GetKey(up) ? 1 : 0) - (GetKey(down) ? 1 : 0));
        return NormalizeProcessor.ClampLength(input);
    }
}
