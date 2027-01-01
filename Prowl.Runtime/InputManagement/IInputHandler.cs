// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.PaperUI;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// A source of keyboard, mouse and gamepad input. <see cref="Input"/> forwards every query to the topmost
/// handler on its stack (see <see cref="Input.PushHandler"/>), so a handler can be a real platform backend, a
/// wrapper that filters or remaps another handler, or a fake for tests.
/// </summary>
/// <remarks>
/// <para>
/// Polled state (key and button states, mouse position and delta, scroll, typed characters) should be sampled
/// once per frame and stay the same for the rest of that frame, so callers can read it any number of times and
/// get consistent answers. "Down" and "up" queries are edge-triggered: each is <c>true</c> for exactly one frame
/// per transition.
/// </para>
/// <para>
/// Queries should never throw for out-of-range or unknown arguments (an unknown key, a mouse button or gamepad
/// slot that does not exist, a disconnected gamepad); they return <c>false</c>, zero or an empty value instead,
/// and commands with such arguments do nothing.
/// </para>
/// <para>
/// Positions are in pixels with the origin at the top-left and Y increasing downward. A handler chooses the
/// space it reports them in (normally window pixels) and must report <see cref="MousePosition"/>,
/// <see cref="PrevMousePosition"/>, <see cref="MouseDelta"/> and <see cref="MapWindowPosition"/> in that same
/// space.
/// </para>
/// </remarks>
public interface IInputHandler
{
    /// <summary>
    /// The system clipboard as text. Reading returns an empty string, never <c>null</c>, when the clipboard is
    /// empty, holds content that cannot be represented as text, or cannot be read. Writing <c>null</c> stores
    /// an empty string. A write that fails is ignored rather than thrown.
    /// </summary>
    string Clipboard { get; set; }

    /// <summary>
    /// Whether any keyboard key is held this frame.
    /// </summary>
    bool IsAnyKeyDown { get; }

    /// <summary>
    /// How far the cursor moved since the previous frame, in pixels in the handler's position space, with
    /// positive Y meaning downward. While the cursor is <see cref="CursorLockMode.Locked"/> this must still
    /// report the physical movement and must not be limited by the window or screen edges. Zero on the frame
    /// <see cref="MousePosition"/> is set, so repositioning the cursor is not reported as movement.
    /// </summary>
    Float2 MouseDelta { get; }

    /// <summary>
    /// The cursor position as of this frame's sample, in pixels in the handler's position space. Not clamped to
    /// the window, so it can be negative or past the window's size when the cursor is outside it. Its value
    /// while the cursor is <see cref="CursorLockMode.Locked"/> is unspecified.
    /// </summary>
    /// <remarks>
    /// Setting it moves the OS cursor to the given position, in the same space it is read in, and also sets
    /// <see cref="PrevMousePosition"/> to that position so the move does not appear in <see cref="MouseDelta"/>.
    /// </remarks>
    Int2 MousePosition { get; set; }

    /// <summary>
    /// The vertical scroll this frame, in wheel notches (fractional for trackpads and high-resolution wheels).
    /// Positive scrolls up, away from the user. Zero when there was no vertical scroll this frame.
    /// </summary>
    float MouseWheelDelta { get; }

    /// <summary>
    /// The horizontal scroll (tilting wheel or trackpad swipe) this frame, in the same units as
    /// <see cref="MouseWheelDelta"/>. Positive scrolls left. Zero when there was no horizontal scroll this frame.
    /// The default implementation always returns zero, for handlers that do not support horizontal scrolling.
    /// </summary>
    float MouseWheelDeltaX => 0f;

    /// <summary>
    /// The cursor position as of the previous frame's sample, in the same space as <see cref="MousePosition"/>.
    /// </summary>
    Int2 PrevMousePosition { get; }

    /// <summary>
    /// Raised when a keyboard key changes state. The arguments are the key and <c>true</c> if it went down or
    /// <c>false</c> if it went up. Raised at most once per key per frame, when the frame's input is sampled;
    /// key repeat does not raise it.
    /// </summary>
    event Action<KeyCode, bool> OnKeyEvent;

    /// <summary>
    /// Raised when a mouse button changes state or the cursor moves. The arguments are, in order: the button,
    /// the cursor's X and Y position in pixels, whether the button is now pressed, and whether this is a move
    /// event rather than a button event.
    /// </summary>
    /// <remarks>
    /// For a button event the fourth argument is <c>true</c> on press and <c>false</c> on release, and the fifth
    /// is <c>false</c>. For a move event the fourth argument is <c>false</c>, the fifth is <c>true</c>, and the
    /// button is the held button (left first, then right, then middle) or <see cref="MouseButton.Unknown"/> when
    /// none of those is held. Raised at most once per button, and once for movement, per frame.
    /// </remarks>
    event Action<MouseButton, float, float, bool, bool> OnMouseEvent;

    /// <summary>
    /// Removes and returns the next character typed this frame. Destructive: each character is returned only
    /// once, so multiple consumers will each miss characters; prefer <see cref="InputString"/>. Characters not
    /// read by the end of the frame are discarded.
    /// </summary>
    /// <returns>The next unread character typed this frame, or <c>null</c> if there are none left.</returns>
    char? GetPressedChar();

    /// <summary>
    /// The characters typed this frame, in order, as produced by the user's keyboard layout and including key
    /// repeat. Read non-destructively, so any number of consumers can read it in the same frame. Empty, never
    /// <c>null</c>, when nothing was typed. Cleared at the frame boundary. Prefer this over
    /// <see cref="GetPressedChar"/> for text input.
    /// </summary>
    string InputString { get; }

    /// <summary>
    /// Returns whether <paramref name="key"/> is held this frame, including the frame it went down. If more than
    /// one keyboard is attached, a key held on any of them counts.
    /// </summary>
    /// <param name="key">
    /// The key to check, identified by physical position on a US layout rather than by the character it types.
    /// <see cref="KeyCode.Unknown"/> and keys the handler does not support return <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if the key is held this frame; otherwise <c>false</c>.</returns>
    bool GetKey(KeyCode key);

    /// <summary>
    /// Returns whether <paramref name="key"/> went down this frame. <c>true</c> for only the one frame the key
    /// changes from released to held; key repeat does not make it <c>true</c> again.
    /// </summary>
    /// <param name="key">The key to check. <see cref="KeyCode.Unknown"/> returns <c>false</c>.</param>
    /// <returns><c>true</c> if the key was pressed this frame; otherwise <c>false</c>.</returns>
    bool GetKeyDown(KeyCode key);

    /// <summary>
    /// Returns whether <paramref name="key"/> was released this frame. <c>true</c> for only the one frame the key
    /// changes from held to released.
    /// </summary>
    /// <param name="key">The key to check. <see cref="KeyCode.Unknown"/> returns <c>false</c>.</param>
    /// <returns><c>true</c> if the key was released this frame; otherwise <c>false</c>.</returns>
    bool GetKeyUp(KeyCode key);

    /// <summary>
    /// Maps a window-space cursor position into the space this handler reports mouse positions in.
    /// <see cref="Input.MousePosition"/> routes the cursor lock center through this so a locked cursor reads in
    /// the same space as an unlocked one. The default implementation returns <paramref name="windowPos"/>
    /// unchanged, which is correct for handlers that report window pixels.
    /// </summary>
    /// <param name="windowPos">A position in window pixels.</param>
    /// <returns>The same position in the handler's position space.</returns>
    Int2 MapWindowPosition(Int2 windowPos) => windowPos;

    /// <summary>
    /// Returns whether a mouse button is held this frame, including the frame it went down. If more than one
    /// mouse is attached, a button held on any of them counts.
    /// </summary>
    /// <param name="button">
    /// The button, as a <see cref="MouseButton"/> value cast to <c>int</c>. Values that are not a known button,
    /// or that the handler does not support, return <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if the button is held this frame; otherwise <c>false</c>.</returns>
    bool GetMouseButton(int button);

    /// <summary>
    /// Returns whether a mouse button went down this frame. <c>true</c> for only the one frame the button changes
    /// from released to held.
    /// </summary>
    /// <param name="button">The button, as for <see cref="GetMouseButton"/>.</param>
    /// <returns><c>true</c> if the button was pressed this frame; otherwise <c>false</c>.</returns>
    bool GetMouseButtonDown(int button);

    /// <summary>
    /// Returns whether a mouse button was released this frame. <c>true</c> for only the one frame the button
    /// changes from held to released.
    /// </summary>
    /// <param name="button">The button, as for <see cref="GetMouseButton"/>.</param>
    /// <returns><c>true</c> if the button was released this frame; otherwise <c>false</c>.</returns>
    bool GetMouseButtonUp(int button);

    /// <summary>
    /// The number of fingers on the screen, including any that lifted this frame. Zero for a handler without touch input.
    /// </summary>
    int TouchCount => 0;

    /// <summary>Returns a finger on the screen, as of this frame, in the same space as <see cref="MousePosition"/>.</summary>
    /// <param name="index">From 0 to <see cref="TouchCount"/> - 1.</param>
    /// <returns>The touch, or a default one when the index is out of range.</returns>
    Touch GetTouch(int index) => default;

    /// <summary>
    /// Whether the mouse is following the first finger on a touch screen rather than a real mouse. Stays <c>true</c>
    /// after the finger lifts, until a mouse is used.
    /// </summary>
    bool IsMouseFromTouch => false;

    /// <summary>
    /// Applies the cursor visibility and lock mode that <see cref="Input"/> has decided on. Called by
    /// <see cref="Input"/> whenever either changes; <see cref="Input"/> owns the state and has already checked
    /// the lock context, so the handler only makes the platform match it. Calling it with the current state
    /// should do nothing.
    /// </summary>
    /// <param name="visible">
    /// Whether the cursor should be drawn. Ignored while <paramref name="mode"/> is
    /// <see cref="CursorLockMode.Locked"/>, which always hides the cursor.
    /// </param>
    /// <param name="mode">
    /// How the cursor is constrained. For <see cref="CursorLockMode.Confined"/> the handler keeps the cursor
    /// inside <see cref="Input.CursorConfineBounds"/>. For <see cref="CursorLockMode.Locked"/> it hides the
    /// cursor and keeps reporting movement through <see cref="MouseDelta"/>. Leaving a mode must not report
    /// the change as cursor movement.
    /// </param>
    void ApplyCursorState(bool visible, CursorLockMode mode);

    /// <summary>
    /// Sets the hardware cursor shape (e.g. from Paper's <see cref="PaperCursor"/> hover state). Ignored while
    /// the cursor is hidden or locked. Shapes the platform has no cursor for fall back to the closest available
    /// one, or the default arrow.
    /// </summary>
    /// <param name="shape">The shape to show.</param>
    /// <param name="miceIndex">The index of the mouse whose cursor to change. 0 is the system cursor.</param>
    void SetCursorShape(PaperCursor shape, int miceIndex = 0);

    /// <summary>
    /// Returns the number of gamepads currently connected. Connected gamepads are not necessarily in slots 0 to
    /// count - 1; use <see cref="GetGamepadSlotCount"/> and <see cref="IsGamepadConnected"/> to find them.
    /// </summary>
    /// <returns>The number of connected gamepads, or 0 if there are none.</returns>
    int GetGamepadCount();

    /// <summary>
    /// Returns the number of gamepad slots the handler exposes, connected or not. This is the valid index range
    /// for the other gamepad methods, so use it to scan for a device and <see cref="GetGamepadCount"/> to ask how
    /// many are attached.
    /// </summary>
    /// <returns>The number of gamepad slots, which may be 0.</returns>
    int GetGamepadSlotCount();

    /// <summary>Returns whether a gamepad is connected in the given slot.</summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. Out-of-range values, including negative
    /// ones, return <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if a gamepad is connected in that slot; otherwise <c>false</c>.</returns>
    bool IsGamepadConnected(int gamepadIndex);

    /// <summary>
    /// Returns whether a gamepad button is held this frame, including the frame it went down. Buttons use the
    /// standard Xbox-style layout regardless of the pad's own labels, so <see cref="GamepadButton.A"/> is the
    /// bottom face button.
    /// </summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns <c>false</c>.
    /// </param>
    /// <param name="button">
    /// The button to check. <see cref="GamepadButton.Unknown"/> and buttons the pad does not have return
    /// <c>false</c>.
    /// </param>
    /// <returns><c>true</c> if the button is held this frame; otherwise <c>false</c>.</returns>
    bool GetGamepadButton(int gamepadIndex, GamepadButton button);

    /// <summary>
    /// Returns whether a gamepad button went down this frame. <c>true</c> for only the one frame the button
    /// changes from released to held.
    /// </summary>
    /// <param name="gamepadIndex">The gamepad slot, as for <see cref="GetGamepadButton"/>.</param>
    /// <param name="button">The button to check, as for <see cref="GetGamepadButton"/>.</param>
    /// <returns><c>true</c> if the button was pressed this frame; otherwise <c>false</c>.</returns>
    bool GetGamepadButtonDown(int gamepadIndex, GamepadButton button);

    /// <summary>
    /// Returns whether a gamepad button was released this frame. <c>true</c> for only the one frame the button
    /// changes from held to released.
    /// </summary>
    /// <param name="gamepadIndex">The gamepad slot, as for <see cref="GetGamepadButton"/>.</param>
    /// <param name="button">The button to check, as for <see cref="GetGamepadButton"/>.</param>
    /// <returns><c>true</c> if the button was released this frame; otherwise <c>false</c>.</returns>
    bool GetGamepadButtonUp(int gamepadIndex, GamepadButton button);

    /// <summary>
    /// Returns the position of one of a gamepad's analog sticks. No dead zone is applied, so a stick at rest may
    /// report small non-zero values.
    /// </summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns <see cref="Float2.Zero"/>.
    /// </param>
    /// <param name="axisIndex">
    /// 0 for the left stick or 1 for the right stick. Any other value, or a stick the pad does not have, returns
    /// <see cref="Float2.Zero"/>.
    /// </param>
    /// <returns>
    /// The stick position, each axis from -1 to 1, with positive X to the right and positive Y up.
    /// </returns>
    Float2 GetGamepadAxis(int gamepadIndex, int axisIndex);

    /// <summary>
    /// Returns how far one of a gamepad's triggers is pulled. No dead zone is applied.
    /// </summary>
    /// <param name="gamepadIndex">
    /// The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1. A disconnected or out-of-range slot
    /// returns 0.
    /// </param>
    /// <param name="triggerIndex">
    /// 0 for the left trigger or 1 for the right trigger. Any other value, or a trigger the pad does not have,
    /// returns 0.
    /// </param>
    /// <returns>From 0 (released) to 1 (fully pulled). Pads with digital triggers report only 0 or 1.</returns>
    float GetGamepadTrigger(int gamepadIndex, int triggerIndex);

    /// <summary>
    /// Sets a gamepad's vibration motor speeds, which last until this is called again. Pass 0 for both motors to
    /// stop vibration. Does nothing if the slot has no connected gamepad or the pad cannot vibrate. Timed
    /// vibration is handled by <see cref="Input.VibrateGamepad"/>, not by the handler.
    /// </summary>
    /// <param name="gamepadIndex">The gamepad slot, from 0 to <see cref="GetGamepadSlotCount"/> - 1.</param>
    /// <param name="leftMotor">The left (low-frequency) motor speed, from 0 (off) to 1 (full).</param>
    /// <param name="rightMotor">The right (high-frequency) motor speed, from 0 (off) to 1 (full).</param>
    void SetGamepadVibration(int gamepadIndex, float leftMotor, float rightMotor);
}
