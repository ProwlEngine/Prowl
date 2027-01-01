// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Runtime;

/// <summary>Whether a window is normal, minimized, maximized or fullscreen.</summary>
public enum WindowState
{
    /// <summary>A normal, windowed window.</summary>
    Normal = Silk.NET.Windowing.WindowState.Normal,

    /// <summary>Minimized to the taskbar.</summary>
    Minimized = Silk.NET.Windowing.WindowState.Minimized,

    /// <summary>Maximized to fill the monitor's work area.</summary>
    Maximized = Silk.NET.Windowing.WindowState.Maximized,

    /// <summary>Covering the whole of the primary monitor.</summary>
    Fullscreen = Silk.NET.Windowing.WindowState.Fullscreen,
}
