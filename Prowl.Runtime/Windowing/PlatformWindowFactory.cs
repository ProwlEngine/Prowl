// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Runtime.Windowing.Glfw;
using Prowl.Runtime.Windowing.Win32;
using Prowl.Vector;

namespace Prowl.Runtime.Windowing;

/// <summary>Picks the window back-end for the current platform.</summary>
internal static class PlatformWindowFactory
{
    // Set to "glfw" to use the GLFW back-end on Windows too, to compare the two.
    private const string BackendVariable = "PROWL_WINDOW_BACKEND";

    /// <summary>Creates an uninitialized window: native Win32 on Windows, GLFW elsewhere.</summary>
    public static IPlatformWindow Create(PlatformWindowOptions options)
    {
        if (OperatingSystem.IsWindows() && !string.Equals(Environment.GetEnvironmentVariable(BackendVariable), "glfw", StringComparison.OrdinalIgnoreCase))
            return new Win32Window(options);

        return new GlfwPlatformWindow(options);
    }
}

/// <summary>How a new <see cref="IPlatformWindow"/> starts out.</summary>
internal sealed class PlatformWindowOptions
{
    public string Title = "Prowl";
    /// <inheritdoc />
    public Int2 Position = new(50, 50); // Silk.NET's default
    /// <inheritdoc />
    public Int2 Size = new(1280, 720);
    public WindowState WindowState = WindowState.Normal;
    public WindowBorder WindowBorder = WindowBorder.Resizable;

    // Desktop app identifier (Wayland app_id, X11 class), or null for the default
    public string? AppId;
}
