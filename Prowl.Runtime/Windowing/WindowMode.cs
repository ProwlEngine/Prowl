// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Runtime;

/// <summary>How the game window occupies the screen, see <see cref="Window.Mode"/>.</summary>
public enum WindowMode
{
    /// <summary>A normal window with a border and title bar.</summary>
    Windowed,

    /// <summary>Exclusive fullscreen on the window's monitor.</summary>
    Fullscreen,

    /// <summary>A window with no border or title bar that covers its whole monitor.</summary>
    Borderless
}
