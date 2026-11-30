// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector;

using Silk.NET.Core.Contexts;

namespace Prowl.Runtime.Windowing;

/// <summary>
/// The operating system window the engine draws into and takes input from. Each back-end (Win32, GLFW) implements
/// it, and <see cref="Window"/> is the engine-facing wrapper around it.
/// </summary>
/// <remarks>
/// Sizes and positions are in screen coordinates, which on Windows are physical pixels. Properties may be set
/// before <see cref="Initialize"/>, in which case they configure the window when it is created.
/// All members must be called on the thread that called <see cref="Initialize"/>.
/// </remarks>
public interface IPlatformWindow : IDisposable
{
    /// <summary>Whether <see cref="Initialize"/> has created the native window.</summary>
    bool IsInitialized { get; }

    /// <summary>The title bar text.</summary>
    string Title { get; set; }

    /// <summary>The screen position of the top left corner of the content area.</summary>
    Int2 Position { get; set; }

    /// <summary>The size of the content area, in screen coordinates.</summary>
    Int2 Size { get; set; }

    /// <summary>The size of the content area, in pixels. Zero while the window is minimized.</summary>
    Int2 FramebufferSize { get; }

    /// <summary>The ratio between the display's DPI and the platform's default DPI, e.g. 1.25 at 125%.</summary>
    float ContentScale { get; }

    /// <summary>Whether the window is normal, minimized, maximized or fullscreen.</summary>
    WindowState WindowState { get; set; }

    /// <summary>Whether the window has a border, and whether the user can resize it.</summary>
    WindowBorder WindowBorder { get; set; }

    /// <summary>Whether the window is shown.</summary>
    bool IsVisible { get; set; }

    /// <summary>
    /// Whether the window has been asked to close, by the user or by <see cref="Close"/>. Setting it back to
    /// <c>false</c> cancels the close.
    /// </summary>
    bool IsClosing { get; set; }

    /// <summary>The monitor the window is on, or <c>null</c> before initialization when none was chosen.</summary>
    PlatformMonitor? Monitor { get; }

    /// <summary>The Win32 window handle, or zero when the window is not a Win32 window.</summary>
    nint Win32Handle { get; }

    /// <summary>The Vulkan surface source for the window. Only valid after <see cref="Initialize"/>.</summary>
    internal IVkSurface VkSurface { get; }

    /// <summary>The window's keyboard, mouse and gamepads. Only valid after <see cref="Initialize"/>.</summary>
    IPlatformInput Input { get; }

    /// <summary>Raised when the content area is resized, with its new size in screen coordinates.</summary>
    event Action<Int2>? Resize;

    /// <summary>Raised when the framebuffer is resized, with its new size in pixels.</summary>
    event Action<Int2>? FramebufferResize;

    /// <summary>Raised when the window moves, with the new screen position of the content area.</summary>
    event Action<Int2>? Move;

    /// <summary>Raised when the window is minimized, maximized or restored.</summary>
    event Action<WindowState>? StateChanged;

    /// <summary>Raised when the window gains (<c>true</c>) or loses (<c>false</c>) the input focus.</summary>
    event Action<bool>? FocusChanged;

    /// <summary>Raised when files are dropped onto the window, with their full paths.</summary>
    event Action<string[]>? FileDrop;

    /// <summary>Raised when the window is asked to close, before <see cref="IsClosing"/> can be reset.</summary>
    event Action? Closing;

    /// <summary>Creates and shows the native window, using the properties set so far.</summary>
    /// <exception cref="InvalidOperationException">The native window could not be created.</exception>
    void Initialize();

    /// <summary>
    /// Processes all pending window messages, raising the window's events and updating its input state, without
    /// waiting for new ones.
    /// </summary>
    void DoEvents();

    /// <summary>Asks the window to close: raises <see cref="Closing"/> and sets <see cref="IsClosing"/>.</summary>
    void Close();

    /// <summary>
    /// Sets the title bar and taskbar icons. The images are straight-alpha RGBA, and the platform picks the
    /// sizes it needs.
    /// </summary>
    /// <param name="icons">One or more images of the icon, at different sizes.</param>
    void SetWindowIcon(ReadOnlySpan<WindowIcon> icons);

    /// <summary>Destroys the native window. The object can not be initialized again.</summary>
    void Reset();
}

/// <summary>A monitor, as seen from a window on it.</summary>
/// <param name="Origin">The screen position of the monitor's top left corner.</param>
/// <param name="Resolution">The monitor's current resolution, in pixels.</param>
public readonly record struct PlatformMonitor(Int2 Origin, Int2 Resolution);

/// <summary>One image of a window icon.</summary>
/// <param name="Width">The image width, in pixels.</param>
/// <param name="Height">The image height, in pixels.</param>
/// <param name="Pixels">Straight-alpha RGBA pixels, four bytes each, in rows from the top.</param>
public readonly record struct WindowIcon(int Width, int Height, ReadOnlyMemory<byte> Pixels);
