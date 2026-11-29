// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Runtime;

/// <summary>Whether a window is normal, minimized, maximized or fullscreen.</summary>
public enum WindowState
{
    /// <summary>A normal, windowed window.</summary>
    Normal,

    /// <summary>Minimized to the taskbar.</summary>
    Minimized,

    /// <summary>Maximized to fill the monitor's work area.</summary>
    Maximized,

    /// <summary>Covering the whole of the primary monitor.</summary>
    Fullscreen,
}

/// <summary>Whether a window has a border, and whether the user can resize it.</summary>
public enum WindowBorder
{
    /// <summary>A border the user can drag to resize the window.</summary>
    Resizable,

    /// <summary>A border that can not be used to resize the window.</summary>
    Fixed,

    /// <summary>No border or title bar.</summary>
    Hidden,
}
