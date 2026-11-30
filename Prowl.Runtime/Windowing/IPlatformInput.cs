// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Runtime.Windowing;

/// <summary>
/// The keyboard, mouse and gamepads of an <see cref="IPlatformWindow"/>. Its state is updated by
/// <see cref="IPlatformWindow.DoEvents"/>.
/// </summary>
public interface IPlatformInput : IDisposable
{
    /// <summary>
    /// The system clipboard as text. Reading it gives an empty string when the clipboard holds no text or can not
    /// be opened, and writing it does nothing when the clipboard can not be opened.
    /// </summary>
    string ClipboardText { get; set; }

    /// <summary>
    /// The cursor position relative to the top left of the content area. While the cursor is
    /// <see cref="CursorMode.Disabled"/> this is an unbounded virtual position.
    /// </summary>
    Float2 MousePosition { get; set; }

    /// <summary>The total scroll wheel movement reported in the last <see cref="IPlatformWindow.DoEvents"/>, in notches.</summary>
    Float2 ScrollWheel { get; }

    /// <summary>Whether the cursor is shown, hidden over the window, or hidden and locked to it.</summary>
    CursorMode CursorMode { get; set; }

    /// <summary>The cursor shape shown over the content area.</summary>
    StandardCursor StandardCursor { get; set; }

    /// <summary>The gamepad slots, connected or not.</summary>
    IReadOnlyList<IPlatformGamepad> Gamepads { get; }

    /// <summary>Raised for each character typed while the window has focus.</summary>
    event Action<char>? KeyChar;

    /// <summary>Gets whether a key is held down.</summary>
    /// <param name="key">The key to check.</param>
    /// <returns><c>true</c> if the key is down; otherwise <c>false</c>.</returns>
    bool IsKeyPressed(KeyCode key);

    /// <summary>Gets whether a mouse button is held down.</summary>
    /// <param name="button">The button to check.</param>
    /// <returns><c>true</c> if the button is down; otherwise <c>false</c>.</returns>
    bool IsButtonPressed(MouseButton button);
}

/// <summary>One gamepad slot of an <see cref="IPlatformInput"/>.</summary>
public interface IPlatformGamepad
{
    /// <summary>Whether a gamepad is connected to this slot.</summary>
    bool IsConnected { get; }

    /// <summary>The number of thumbsticks the gamepad has.</summary>
    int ThumbstickCount { get; }

    /// <summary>The number of triggers the gamepad has.</summary>
    int TriggerCount { get; }

    /// <summary>The number of vibration motors the gamepad has.</summary>
    int VibrationMotorCount { get; }

    /// <summary>Gets whether a button is held down, as of the last <see cref="IPlatformWindow.DoEvents"/>.</summary>
    /// <param name="button">The button to check.</param>
    /// <returns><c>true</c> if the button is down; otherwise <c>false</c>.</returns>
    bool IsButtonPressed(GamepadButton button);

    /// <summary>
    /// Gets a thumbstick's position, as of the last <see cref="IPlatformWindow.DoEvents"/>. Each axis runs from -1
    /// to 1, with positive Y pointing down.
    /// </summary>
    /// <param name="index">0 for the left thumbstick, 1 for the right.</param>
    /// <returns>The thumbstick position.</returns>
    Float2 GetThumbstick(int index);

    /// <summary>Gets a trigger's position, as of the last <see cref="IPlatformWindow.DoEvents"/>.</summary>
    /// <param name="index">0 for the left trigger, 1 for the right.</param>
    /// <returns>The trigger position, from 0 when released to 1 when fully pressed.</returns>
    float GetTrigger(int index);

    /// <summary>Sets the speed of the gamepad's vibration motors.</summary>
    /// <param name="left">The speed of the low-frequency left motor, from 0 to 1.</param>
    /// <param name="right">The speed of the high-frequency right motor, from 0 to 1.</param>
    void SetVibration(float left, float right);
}

/// <summary>Whether the cursor is shown, hidden over the window, or hidden and locked to it.</summary>
public enum CursorMode
{
    /// <summary>The cursor is visible and moves freely.</summary>
    Normal,

    /// <summary>The cursor is hidden while over the content area, but moves freely.</summary>
    Hidden,

    /// <summary>
    /// The cursor is hidden and held in the window, and <see cref="IPlatformInput.MousePosition"/> moves without
    /// limit. For mouse-look.
    /// </summary>
    Disabled,
}

/// <summary>A cursor shape the platform provides.</summary>
public enum StandardCursor
{
    /// <summary>The platform's default arrow.</summary>
    Default,

    /// <summary>The text input I-beam.</summary>
    IBeam,

    /// <summary>A crosshair.</summary>
    Crosshair,

    /// <summary>A pointing hand, for links and buttons.</summary>
    Hand,

    /// <summary>A horizontal resize arrow.</summary>
    HResize,

    /// <summary>A vertical resize arrow.</summary>
    VResize,

    /// <summary>A diagonal resize arrow, top left to bottom right.</summary>
    NwseResize,

    /// <summary>A diagonal resize arrow, top right to bottom left.</summary>
    NeswResize,

    /// <summary>A four-way move arrow.</summary>
    ResizeAll,

    /// <summary>A "not allowed" sign.</summary>
    NotAllowed,

    /// <summary>A busy indicator.</summary>
    Wait,
}
