// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Prowl.Runtime.Diagnostics;
using Prowl.Vector;

using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.SDL;
using Silk.NET.Windowing;

using SdlDisplayMode = Silk.NET.SDL.DisplayMode;
using SdlWindowHandle = Silk.NET.SDL.Window;
using SilkWindowState = Silk.NET.Windowing.WindowState;

namespace Prowl.Runtime;

/// <summary>
/// The application's main window. It owns the main loop, raising <see cref="Update"/> and <see cref="Render"/>
/// once per frame until the window closes.
/// </summary>
public static partial class Window
{
    internal static IWindow InternalWindow { get; private set; }
    private static IInputContext InternalInput { get; set; }

    /// <summary>
    /// The SDL API. Getting it starts SDL if it hasn't started, after setting the hints SDL reads as it starts.
    /// Throws <see cref="SdlException"/> if SDL can't start, such as when there is no display server.
    /// </summary>
    internal static Sdl Sdl => s_sdl.Value;

    // Lazy caches a failure to start, so a missing display server is only tried once.
    private static readonly Lazy<Sdl> s_sdl = new(StartSdl);

    /// <summary>Sets SDL's hints, then starts SDL.</summary>
    private static Sdl StartSdl()
    {
        SetSdlHints();
        return SdlProvider.SDL.Value;
    }

    /// <summary>
    /// Starts SDL if it hasn't started, for features such as <see cref="Display"/> that work without the window.
    /// Returns null when running headless or if SDL can't start.
    /// </summary>
    internal static Sdl? TryGetSdl()
    {
        if (Application.IsHeadless) return null;
        try { return Sdl; }
        catch (SdlException) { return null; }
    }

    /// <summary>The native SDL window. Null unless <see cref="IsCreated"/>.</summary>
    internal static unsafe SdlWindowHandle* SdlHandle => (SdlWindowHandle*)InternalWindow.Handle;

    /// <summary>
    /// Gets the platform's own handle for the window, for passing to native APIs: the <c>HWND</c> on Windows, the
    /// <c>NSWindow*</c> on macOS, the <c>wl_surface*</c> on Wayland, or the X11 <c>Window</c> ID on X11 (including
    /// XWayland, which SDL uses on Wayland desktops unless told otherwise). Zero unless <see cref="IsCreated"/>.
    /// </summary>
    public static nint Handle
    {
        get
        {
            if (!IsCreated || InternalWindow.Native is not { } native) return 0;
            if (native.Win32 is { } win32) return win32.Hwnd;
            if (native.Cocoa is { } cocoa) return cocoa;
            if (native.Wayland is { } wayland) return wayland.Surface;
            if (native.X11 is { } x11) return (nint)x11.Window;
            return 0;
        }
    }

    /// <summary>
    /// Gets whether the window exists: <c>true</c> from when <see cref="Start"/> creates it, through
    /// <see cref="Load"/> and <see cref="Closing"/>, until <see cref="Start"/> destroys it and returns. This is
    /// always <c>false</c> when running headless.
    /// </summary>
    public static bool IsCreated { get; private set; }

    /// <summary>
    /// Desktop app identifier on Linux, used as the window's X11 class or Wayland app ID so the desktop can match the
    /// window to its <c>.desktop</c> entry, and as the app's name when it keeps the screensaver off. Set before
    /// <see cref="InitWindow"/> and before using <see cref="Display"/>, which both start SDL.
    /// </summary>
    public static string? AppId { get; set; }

    /// <summary>Gets or sets the text shown in the window's title bar.</summary>
    public static string Title
    {
        get => InternalWindow.Title;
        set => InternalWindow.Title = value;
    }

    /// <summary>
    /// Raised once by <see cref="Start"/>, after the window has been shown (unless <see cref="IsVisible"/> was set to
    /// <c>false</c> first) and the graphics device and input have been initialized.
    /// </summary>
    public static event Action? Load;

    /// <summary>Raised once per frame, after window and input events have been processed. The argument is the frame's delta time in seconds.</summary>
    public static event Action<float>? Update;

    /// <summary>Raised once per frame after <see cref="Update"/>, to draw the frame. The argument is the frame's delta time in seconds.</summary>
    public static event Action<float>? Render;

    /// <summary>Raised once per frame after <see cref="Render"/>, before the frame is submitted. The argument is the frame's delta time in seconds.</summary>
    public static event Action<float>? PostRender;

    /// <summary>Raised when the window gains or loses input focus. The argument is <c>true</c> if the window now has focus.</summary>
    public static event Action<bool>? FocusChanged;

    /// <summary>Raised when the window's client area is resized. The argument is the new <see cref="Size"/>, in screen coordinates.</summary>
    public static event Action<Int2>? Resize;

    /// <summary>
    /// Raised when the window's framebuffer is resized, after the graphics device has been resized to match. The
    /// argument is the new <see cref="FramebufferSize"/>, in pixels.
    /// </summary>
    public static event Action<Int2>? FramebufferResize;

    /// <summary>
    /// Raised once when the window closes, after the main loop has exited and before the graphics device is disposed.
    /// It is not raised when <see cref="CloseRequested"/> keeps the window open.
    /// </summary>
    public static event Action? Closing;

    /// <summary>Asked when the window is about to close. Returning false keeps it open.</summary>
    public static Func<bool>? CloseRequested { get; set; }

    private static bool s_closeConfirmed;

    /// <summary>Raised when the window is moved. The argument is the new <see cref="Position"/>, in screen coordinates.</summary>
    public static event Action<Int2>? Move;

    /// <summary>Raised when the window is minimized, maximized, restored or made fullscreen. The argument is the new <see cref="State"/>.</summary>
    public static event Action<WindowState>? StateChanged;

    /// <summary>Raised when files are dragged from the desktop and dropped onto the window. The argument holds their paths.</summary>
    public static event Action<string[]>? FileDrop;

    /// <summary>
    /// Physical-to-logical pixel ratio for the window's current display.
    /// <para>
    /// On Windows, window coordinates are physical pixels, so <c>FramebufferSize / Size</c> is always 1 and the
    /// ratio comes from the display's DPI instead (e.g. 1.25 at 125% scaling).
    /// </para>
    /// <para>
    /// On macOS and Linux it is <c>FramebufferSize / Size</c>, which reflects the backing scale where the platform
    /// uses one (Retina: 3024 fb / 1512 points = 2; 1× monitor: 1).
    /// </para>
    /// </summary>
    public static float ContentScale
    {
        get
        {
            if (!IsCreated) return 1f;

            if (OperatingSystem.IsWindows() && TryGetDisplayScale(out float scale))
                return scale;

            Int2 fb = FramebufferSize;
            Int2 win = Size;
            return win.X > 0 ? (float)fb.X / win.X : 1f;
        }
    }

    /// <summary>Reads the DPI scale of the display the window is on, relative to the 96 DPI baseline.</summary>
    private static unsafe bool TryGetDisplayScale(out float scale)
    {
        scale = 1f;
        int display = Sdl.GetWindowDisplayIndex(SdlHandle);
        if (display < 0) return false;

        float hdpi;
        if (Sdl.GetDisplayDPI(display, null, &hdpi, null) != 0 || hdpi <= 0) return false;
        scale = hdpi / 96f;
        return true;
    }

    /// <summary>Gets or sets the position of the window's client area on the desktop, in screen coordinates.</summary>
    public static Int2 Position
    {
        get => ToInt2(InternalWindow.Position);
        set => InternalWindow.Position = ToVector2D(value);
    }

    /// <summary>
    /// Gets or sets the size of the window's client area, in screen coordinates. In exclusive fullscreen
    /// (<see cref="WindowMode.Fullscreen"/>) this is the display's resolution: setting it switches the display to the
    /// closest mode it supports and resizes the window and swapchain to match, and that resolution is used again
    /// whenever the window goes fullscreen. The windowed size is kept for when the window leaves fullscreen.
    /// </summary>
    public static unsafe Int2 Size
    {
        get => ToInt2(InternalWindow.Size);
        set
        {
            if (value.X <= 0 || value.Y <= 0) return;

            WindowFlags flags = IsCreated ? (WindowFlags)Sdl.GetWindowFlags(SdlHandle) : 0;
            bool fullscreen = IsCreated
                ? IsExclusiveFullscreen(flags)
                : (s_modeOnShow ? s_mode == WindowMode.Fullscreen : s_startState == WindowState.Fullscreen);
            if (!fullscreen)
            {
                // In borderless this is the size the window returns to, also after switching on to exclusive fullscreen.
                s_windowedSize = value;
                s_windowedMaximized = false;
                InternalWindow.Size = ToVector2D(value);
                return;
            }

            s_fullscreenSize = value;
            if (IsCreated)
                SetFullscreenDisplayMode(SdlHandle, resizeWindow: (flags & WindowFlags.Minimized) == 0);
        }
    }

    /// <summary>The smallest size the user can give the window in screen coordinates, zero for no limit.</summary>
    public static unsafe Int2 MinimumSize
    {
        get => s_minimumSize;
        set
        {
            s_minimumSize = new Int2(Math.Max(value.X, 0), Math.Max(value.Y, 0));
            if (IsCreated)
                Sdl.SetWindowMinimumSize(SdlHandle, Math.Max(s_minimumSize.X, 1), Math.Max(s_minimumSize.Y, 1));
        }
    }

    private static Int2 s_minimumSize;

    // The resolution chosen for exclusive fullscreen by setting Size before showing or while fullscreen, or null for the desktop's.
    private static Int2? s_fullscreenSize;
    // The windowed size and maximized state when the window last left windowed mode.
    private static Int2 s_windowedSize;
    private static bool s_windowedMaximized;

    /// <summary>
    /// Sets the display mode the window uses in exclusive fullscreen: the closest to <see cref="s_fullscreenSize"/>,
    /// or the desktop's. SDL switches the display straight away if the window is fullscreen and showing; pass
    /// <paramref name="resizeWindow"/> to also resize an already-fullscreen window to the new mode.
    /// </summary>
    private static unsafe void SetFullscreenDisplayMode(SdlWindowHandle* handle, bool resizeWindow)
    {
        int display = Sdl.GetWindowDisplayIndex(handle);
        if (display < 0 || !TryGetFullscreenMode(display, s_fullscreenSize, out SdlDisplayMode mode))
            return;

        Sdl.SetWindowDisplayMode(handle, &mode);
        if (!resizeWindow) return;

        // SDL_SetWindowDisplayMode switches the display but leaves an already-fullscreen window at its old size.
        // SDL_SetWindowSize applies fullscreen again, sizing the window to the mode, and keeps its arguments as the
        // size to restore on leaving fullscreen, so it is given the windowed size.
        Sdl.SetWindowSize(handle, s_windowedSize.X, s_windowedSize.Y);
    }

    /// <summary>
    /// Finds the display mode exclusive fullscreen uses on a display: the closest to <paramref name="size"/>, keeping the
    /// desktop's format and refresh rate where the display has them at that resolution, or the desktop's mode when
    /// <paramref name="size"/> is null. <see cref="Display.GetModes"/> uses this so the modes it lists are the ones
    /// fullscreen switches to.
    /// </summary>
    internal static unsafe bool TryGetFullscreenMode(int display, Int2? size, out SdlDisplayMode mode)
    {
        SdlDisplayMode desktop;
        if (Sdl.GetDesktopDisplayMode(display, &desktop) != 0)
        {
            mode = default;
            return false;
        }

        mode = desktop;
        if (size is Int2 s)
        {
            SdlDisplayMode desired = desktop;
            desired.W = s.X;
            desired.H = s.Y;
            SdlDisplayMode closest;
            if (Sdl.GetClosestDisplayMode(display, &desired, &closest) != null)
                mode = closest;
        }
        return true;
    }

    /// <summary>Gets the size of the window's framebuffer, in pixels. This differs from <see cref="Size"/> on high-DPI displays.</summary>
    public static unsafe Int2 FramebufferSize
    {
        get
        {
            // Silk reports the window size here for Vulkan windows, which is wrong wherever points aren't pixels.
            int width = 0, height = 0;
            Sdl.VulkanGetDrawableSize(SdlHandle, &width, &height);
            return new Int2(width, height);
        }
    }

    /// <summary>
    /// Gets or sets whether the window is normal, minimized, maximized or fullscreen. A borderless window
    /// (<see cref="WindowMode.Borderless"/>) is normal. Set before <see cref="Start"/>, it replaces the state passed
    /// to <see cref="InitWindow"/>.
    /// </summary>
    public static WindowState State
    {
        get => IsCreated ? ReadState() : s_startState ?? WindowState.Normal;
        set
        {
            if (IsCreated) ApplyState(value);
            else s_startState = value;
        }
    }

    /// <summary>Reads the window's state from SDL's window flags.</summary>
    private static unsafe WindowState ReadState()
    {
        WindowFlags flags = (WindowFlags)Sdl.GetWindowFlags(SdlHandle);
        if ((flags & WindowFlags.Minimized) != 0) return WindowState.Minimized;
        if (IsExclusiveFullscreen(flags)) return WindowState.Fullscreen;
        if ((flags & WindowFlags.Maximized) != 0) return WindowState.Maximized;
        return WindowState.Normal;
    }

    // SDL's desktop fullscreen flag includes its fullscreen flag, so exclusive fullscreen is the one without the rest.
    private static bool IsExclusiveFullscreen(WindowFlags flags) => (flags & WindowFlags.FullscreenDesktop) == WindowFlags.Fullscreen;

    private static Int2 ToInt2(Vector2D<int> v) => new(v.X, v.Y);
    private static Vector2D<int> ToVector2D(Int2 v) => new(v.X, v.Y);

    // The mode set before the window is created, applied when it is first shown. Once the window exists Mode is read
    // from SDL instead, so it can't claim a mode SDL failed to switch to; this keeps the last one after it closes.
    private static WindowMode s_mode = WindowMode.Windowed;

    // Whether Mode was set before Start, so Show applies it when the window is first shown.
    private static bool s_modeOnShow;

    /// <summary>
    /// Windowed, exclusive fullscreen, or a borderless window covering its monitor. Leaving fullscreen or
    /// borderless restores the last windowed position and size, and setting it restores a minimized window. Set before
    /// <see cref="Start"/>, it takes effect when the window is first shown, in place of a fullscreen state passed to
    /// <see cref="InitWindow"/>. Ignored without a window (headless), and ignored with a warning during editor play
    /// mode, where the window belongs to the editor.
    /// </summary>
    public static WindowMode Mode
    {
        get => IsCreated ? ReadMode() : s_mode;
        set
        {
            if (InternalWindow == null || Mode == value) return;
            if (Application.IsEditor && Application.IsPlaying)
            {
                Debug.LogWarningOnce("Window.Mode.Editor", "Window.Mode is ignored in editor play mode, the window belongs to the editor.");
                return;
            }

            if (IsCreated)
            {
                ApplyMode(value);
            }
            else
            {
                s_mode = value;
                s_modeOnShow = true;
            }
        }
    }

    /// <summary>Reads the window's mode from SDL's window flags.</summary>
    private static unsafe WindowMode ReadMode()
    {
        WindowFlags flags = (WindowFlags)Sdl.GetWindowFlags(SdlHandle);
        if ((flags & WindowFlags.FullscreenDesktop) == WindowFlags.FullscreenDesktop) return WindowMode.Borderless;
        return IsExclusiveFullscreen(flags) ? WindowMode.Fullscreen : WindowMode.Windowed;
    }

    /// <summary>Moves the existing window into the given mode.</summary>
    // SDL remembers the windowed position and size, and restores them when the window leaves either fullscreen.
    private static unsafe void ApplyMode(WindowMode mode)
    {
        SdlWindowHandle* handle = SdlHandle;
        // Win32 restores a minimized window to where it was before minimizing, ignoring a mode change made since.
        if (((WindowFlags)Sdl.GetWindowFlags(handle) & WindowFlags.Minimized) != 0)
            Sdl.RestoreWindow(handle);

        switch (mode)
        {
            case WindowMode.Fullscreen:
                ApplyState(WindowState.Fullscreen);
                break;
            case WindowMode.Borderless:
                EnterFullscreen(handle, WindowFlags.FullscreenDesktop);
                break;
            default:
                // Read first, as leaving fullscreen raises Resize and StateChanged, whose handlers can set Size.
                bool maximize = s_windowedMaximized;
                // Maximizing a hidden window would show it, so it comes back unmaximized.
                if (SetFullscreen(handle, 0) && maximize && ((WindowFlags)Sdl.GetWindowFlags(handle) & WindowFlags.Shown) != 0)
                    Sdl.MaximizeWindow(handle);
                break;
        }
    }

    /// <summary>
    /// Moves the window into exclusive fullscreen or borderless, first noting its windowed size and maximized state if
    /// it is windowed. A maximized window is restored first, and maximized again if SDL can't make the switch.
    /// </summary>
    private static unsafe void EnterFullscreen(SdlWindowHandle* handle, WindowFlags targetFlags)
    {
        WindowFlags flags = (WindowFlags)Sdl.GetWindowFlags(handle);
        bool fromWindowed = (flags & WindowFlags.Fullscreen) == 0;
        // A hidden window is left maximized, since restoring it would show it.
        bool maximized = fromWindowed && (flags & (WindowFlags.Maximized | WindowFlags.Shown)) == (WindowFlags.Maximized | WindowFlags.Shown);
        if (fromWindowed)
        {
            // Win32 keeps WS_MAXIMIZE through fullscreen, which SDL leaves out of step once fullscreen resizes the window.
            if (maximized)
                Sdl.RestoreWindow(handle);
            // Noted after restoring, which raises Resize and StateChanged, so a handler setting Size can't overwrite them.
            s_windowedMaximized = maximized;
            s_windowedSize = Size;
        }

        if (!SetFullscreen(handle, targetFlags) && maximized)
            Sdl.MaximizeWindow(handle);
    }

    /// <summary>Moves the window into or out of fullscreen, warning if SDL can't. SDL leaves the window as it was then.</summary>
    private static unsafe bool SetFullscreen(SdlWindowHandle* handle, WindowFlags flags)
    {
        if (Sdl.SetWindowFullscreen(handle, (uint)flags) == 0) return true;
        Debug.LogWarning($"Couldn't change the window's fullscreen mode: {Sdl.GetErrorS()}");
        return false;
    }

    /// <summary>
    /// Moves the window into the given state, keeping <see cref="Mode"/> in step. Fullscreen is exclusive, on the
    /// window's current display, at the resolution last set through <see cref="Size"/> while fullscreen or before a
    /// fullscreen window is first shown, or the display's desktop resolution if none has been. Normal and maximized
    /// leave fullscreen or borderless; minimized keeps the mode, so the window comes back in it. Applied to a hidden
    /// window, it takes effect when the window is shown.
    /// </summary>
    private static unsafe void ApplyState(WindowState state)
    {
        // A state set before the window is first shown replaces the start state.
        s_startState = null;

        SdlWindowHandle* handle = SdlHandle;
        WindowFlags flags = (WindowFlags)Sdl.GetWindowFlags(handle);

        if (state == WindowState.Fullscreen)
        {
            // A minimized fullscreen window comes back fullscreen, at the mode last set through Size.
            if ((flags & WindowFlags.Minimized) != 0)
                Sdl.RestoreWindow(handle);
            if (IsExclusiveFullscreen(flags)) return;
            // Without this SDL switches the display to the mode closest to the window's windowed size.
            SetFullscreenDisplayMode(handle, resizeWindow: false);
            EnterFullscreen(handle, WindowFlags.Fullscreen);
            return;
        }

        // Restoring or maximizing a window doesn't take it out of fullscreen in SDL. A minimized window stays
        // fullscreen, so it comes back that way; SDL gives the display back its desktop mode in the meantime.
        if (state != WindowState.Minimized && (flags & WindowFlags.Fullscreen) != 0)
            SetFullscreen(handle, 0);

        switch (state)
        {
            case WindowState.Minimized: Sdl.MinimizeWindow(handle); break;
            case WindowState.Maximized: Sdl.MaximizeWindow(handle); break;
            default: Sdl.RestoreWindow(handle); break;
        }
    }

    /// <summary>
    /// Gets or sets whether the window is shown. <see cref="Start"/> shows the window as soon as it creates it,
    /// unless this is set to <c>false</c> first.
    /// </summary>
    public static bool IsVisible
    {
        get => s_visibleOnStart ?? InternalWindow.IsVisible;
        set
        {
            if (s_visibleOnStart.HasValue) s_visibleOnStart = value;
            else if (value) Show();
            else InternalWindow.IsVisible = false;
        }
    }

    // Whether Start shows the window, or null once Start has created it.
    private static bool? s_visibleOnStart;
    // The state InitWindow asked for, applied when the window is first shown, or null once it has been.
    private static WindowState? s_startState;
    private static DefaultInputHandler s_windowInputHandler;

    // Last values seen by RaiseWindowChanges, to raise the change events.
    private static Int2 s_lastSize;
    private static Int2 s_lastFramebufferSize;
    private static WindowState s_lastState;

    /// <summary>Gets whether the window currently has input focus.</summary>
    public static bool IsFocused { get; private set; } = true;

    /// <summary>
    /// Configures the window. Call <see cref="Start"/> afterwards to create and show it and run the main loop.
    /// </summary>
    /// <param name="title">The text shown in the window's title bar.</param>
    /// <param name="width">The width of the window's client area, in screen coordinates.</param>
    /// <param name="height">The height of the window's client area, in screen coordinates.</param>
    /// <param name="startState">The state the window opens in. Fullscreen also sets <see cref="Mode"/> to <see cref="WindowMode.Fullscreen"/>.</param>
    public static void InitWindow(string title, int width, int height, WindowState startState = WindowState.Normal)
    {
        WindowOptions options = WindowOptions.Default;
        options.Title = title;
        options.Size = new Vector2D<int>(width, height);
        // Created hidden and windowed; OnLoad styles the title bar, then applies the start state and shows the window.
        // Maximizing would show the window on Windows before the title bar could be styled.
        options.WindowState = SilkWindowState.Normal;
        options.IsVisible = false;
        s_visibleOnStart = true;
        s_startState = startState;
        s_mode = startState == WindowState.Fullscreen ? WindowMode.Fullscreen : WindowMode.Windowed;
        s_modeOnShow = false;
        s_fullscreenSize = null;
        // Update and Render are driven by MainLoop, and frames present through Graphite's swapchain.
        options.ShouldSwapAutomatically = false;
        options.API = new GraphicsAPI(ContextAPI.Vulkan, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(1, 3));
        if (!string.IsNullOrEmpty(AppId))
            options.WindowClass = AppId;

        // Again, as SDL may have started before AppId was set. The hints read as SDL starts keep their first values,
        // but the rest are read when the window is created.
        SetSdlHints();

        // Silk finds platforms by reflection, which NativeAOT cannot do, so name them up front.
        Silk.NET.Windowing.Sdl.SdlWindowing.RegisterPlatform();
        Silk.NET.Input.Sdl.SdlInput.RegisterPlatform();
        InternalWindow = Silk.NET.Windowing.Window.Create(options);
        HookEvents();
    }

    /// <summary>
    /// Sets SDL's hints. Some, such as DPI awareness and signal handling, are only read as SDL starts, so this runs
    /// before SDL starts; the window's hints are read when it is created.
    /// </summary>
    private static void SetSdlHints()
    {
        // SDL's haptic subsystem searches for force-feedback devices through DirectInput, which takes about a
        // quarter of a second as SDL starts. Nothing uses it: gamepad rumble goes through the game controller API.
        SdlProvider.InitFlags &= ~Sdl.InitHaptic;

        Sdl sdl = SdlProvider.UninitializedSDL.Value;

        // SDL leaves the process DPI-unaware on Windows, so the OS would stretch a low-resolution window on scaled displays.
        sdl.SetHint("SDL_WINDOWS_DPI_AWARENESS", "permonitorv2");

        // SDL's defaults suit a game: the screensaver stays off, the X11 compositor is bypassed, and on macOS the click
        // that focuses the window isn't passed on, so it can't fire a shot. The editor is a desktop app instead.
        if (Application.IsEditor)
        {
            sdl.SetHint("SDL_VIDEO_ALLOW_SCREENSAVER", "1");
            sdl.SetHint("SDL_VIDEO_X11_NET_WM_BYPASS_COMPOSITOR", "0");
            sdl.SetHint("SDL_MOUSE_FOCUS_CLICKTHROUGH", "1");
        }

        if (!string.IsNullOrEmpty(AppId))
        {
            // Linux shows this as the program keeping the screensaver off.
            sdl.SetHint("SDL_APP_NAME", AppId);
            // SDL uses X11 unless SDL_VIDEODRIVER=wayland is set. On Wayland, the app ID is what matches the window to
            // its .desktop entry, as the window class does on X11.
            sdl.SetHint("SDL_VIDEO_WAYLAND_WMCLASS", AppId);
        }

        // Leave SIGINT and SIGTERM to .NET.
        sdl.SetHint("SDL_NO_SIGNAL_HANDLERS", "1");

        // macOS has no system Vulkan loader, so SDL is pointed at the bundled MoltenVK.
        if (OperatingSystem.IsMacOS())
        {
            // Builds made for one platform have their native libraries beside the executable.
            string moltenVK = Path.Join(AppContext.BaseDirectory, "libMoltenVK.dylib");
            if (!File.Exists(moltenVK))
                moltenVK = Path.Join(AppContext.BaseDirectory, "runtimes/osx/native/libMoltenVK.dylib");
            if (File.Exists(moltenVK))
                sdl.SetHint("SDL_VULKAN_LIBRARY", moltenVK);
        }
    }

    /// <summary>Forwards the Silk window's events to this class's events.</summary>
    // Resize, framebuffer resize and state changes are raised by RaiseWindowChanges instead: Silk's SDL backend
    // reports the wrong framebuffer size for Vulkan and doesn't report every state change.
    private static void HookEvents()
    {
        InternalWindow.Load += OnLoad;
        InternalWindow.Move += (position) => Move?.Invoke(ToInt2(position));
        InternalWindow.FileDrop += (files) => FileDrop?.Invoke(files);
        InternalWindow.FocusChanged += (focused) =>
        {
            IsFocused = focused;
            FocusChanged?.Invoke(focused);
        };
    }

    /// <summary>
    /// Creates and shows the window, raises <see cref="Load"/> and runs the main loop. Blocks until the window
    /// closes, then raises <see cref="Closing"/> and destroys the window. Call <see cref="InitWindow"/> first.
    /// </summary>
    public static void Start()
    {
        InternalWindow.Initialize();
        Load?.Invoke();

        try { MainLoop(); }
        finally
        {
            OnClose();
            if (IsCreated) s_mode = ReadMode();
            InternalWindow.Reset();
            IsCreated = false;
        }
    }

    // When the last frame started, to time the next one.
    private static long s_lastFrameTicks;
    // Whether a frame is being run from inside a live resize, so another resize doesn't start one within it.
    private static bool s_inLiveResizeFrame;

    /// <summary>Processes events and raises the per-frame events until the window closes.</summary>
    private static unsafe void MainLoop()
    {
        s_lastFrameTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        FrameStats.Start();

        // Window changes and input events are taken from SDL's events as they are pumped. Anything that changed
        // before the watch was added is caught by the first check.
        PfnEventFilter watch = (PfnEventFilter)(delegate* unmanaged[Cdecl]<void*, Event*, int>)&OnSdlEvent;
        Sdl.AddEventWatch(watch, null);
        RaiseWindowChanges();

        try
        {
            while (!ShouldExit())
            {
                s_windowInputHandler?.BeginFrame();
                InternalWindow.DoEvents();
                // Raised after the events are processed, so several display events in one frame raise it once.
                Display.RaisePendingConfigurationChanged();
                RunFrame();
                Application.WaitForNextFrame();
                FrameStats.EndFrame();
            }
        }
        finally
        {
            Sdl.DelEventWatch(watch, null);
        }
    }

    /// <summary>Raises the per-frame events and submits the frame, timing it from the start of the last one.</summary>
    private static void RunFrame()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float delta = (float)((now - s_lastFrameTicks) / (double)System.Diagnostics.Stopwatch.Frequency);
        s_lastFrameTicks = now;

        // Before Update, so everything in the frame sees the input from the events just processed.
        s_windowInputHandler?.Sample();
        Raise(Update, delta, nameof(Update));
        Raise(Render, delta, nameof(Render));
        Raise(PostRender, delta, nameof(PostRender));

        Graphics.SubmitFrame(delta);
    }

    /// <summary>Calls each handler on its own, so one that throws is logged once and the rest still run.</summary>
    internal static void Raise(Action<float>? handlers, float delta, string eventName)
    {
        foreach (Action<float> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(delta); }
            catch (Exception ex)
            {
                string source = $"{handler.Method.DeclaringType?.FullName}.{handler.Method.Name}";
                Debug.LogExceptionOnce($"Window.{eventName}:{source}", $"Window.{eventName} handler {source} threw", ex);
            }
        }
    }

    /// <summary>
    /// Receives SDL's events as they are pushed: window events raise the window's change events, display events are
    /// noted for <see cref="Display.ConfigurationChanged"/>, and the rest go to the input handler.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe int OnSdlEvent(void* userData, Event* sdlEvent)
    {
        // An exception can't unwind into SDL, so it is logged here instead.
        try
        {
        if (sdlEvent->Type == (uint)EventType.Windowevent)
        {
            if (sdlEvent->Window.WindowID == Sdl.GetWindowID(SdlHandle))
                OnWindowEvent((WindowEventID)sdlEvent->Window.Event);
        }
        else if (sdlEvent->Type == (uint)EventType.Displayevent)
        {
            Display.OnSdlDisplayEvent();
        }
        else
        {
            s_windowInputHandler?.HandleEvent(sdlEvent);
        }
        }
        catch (Exception ex)
        {
            // An exception that escapes this method ends the process immediately, without running finally blocks or
            // shutdown code.
            Debug.LogException("Handling a window event", ex);
        }
        return 1;
    }

    /// <summary>
    /// Raises the window's change events, then, if the user is resizing the window, runs a frame so its contents
    /// follow the new size.
    /// </summary>
    private static void OnWindowEvent(WindowEventID windowEvent)
    {
        RaiseWindowChanges();

        // Windows runs its own message loop while a window is dragged to a new size, so the main loop is stuck inside
        // DoEvents until the drag ends. SDL still raises events from that loop, so frames are run from here.
        if (windowEvent == WindowEventID.SizeChanged && !s_inLiveResizeFrame && IsInLiveResize())
        {
            s_inLiveResizeFrame = true;
            try
            {
                RunFrame();
                FrameStats.EndFrame();
                // Input taken by this frame mustn't be counted again by the main loop's frame.
                s_windowInputHandler?.BeginFrame();
            }
            finally { s_inLiveResizeFrame = false; }
        }
    }

    /// <summary>Returns whether the user is dragging the window to a new size or position.</summary>
    private static unsafe bool IsInLiveResize()
    {
        if (!OperatingSystem.IsWindows()) return false;
        GuiThreadInfo info = new() { Size = sizeof(GuiThreadInfo) };
        return GetGUIThreadInfo(0, ref info) && (info.Flags & GUI_INMOVESIZE) != 0;
    }

    /// <summary>
    /// Raises <see cref="Resize"/>, <see cref="FramebufferResize"/> and <see cref="StateChanged"/> for whatever
    /// changed since the last call, resizing the graphics device first when the framebuffer changed.
    /// </summary>
    private static void RaiseWindowChanges()
    {
        Int2 size = Size;
        if (!size.Equals(s_lastSize))
        {
            s_lastSize = size;
            Resize?.Invoke(size);
        }

        Int2 framebufferSize = FramebufferSize;
        if (!framebufferSize.Equals(s_lastFramebufferSize))
        {
            s_lastFramebufferSize = framebufferSize;
            Graphics.Resize(framebufferSize.X, framebufferSize.Y);
            FramebufferResize?.Invoke(framebufferSize);
        }

        WindowState state = State;
        if (state != s_lastState)
        {
            s_lastState = state;
            StateChanged?.Invoke(state);
        }
    }

    /// <summary>Asks the window to close. The main loop exits at the start of the next frame.</summary>
    /// <param name="force"><c>true</c> to close without asking <see cref="CloseRequested"/>; otherwise <c>false</c>.</param>
    public static void Stop(bool force = false)
    {
        s_closeConfirmed |= force;
        InternalWindow.Close();
    }

    /// <summary>Decides whether the main loop should exit, asking <see cref="CloseRequested"/> if a close is pending.</summary>
    private static bool ShouldExit()
    {
        if (!InternalWindow.IsClosing) return false;
        if (s_closeConfirmed || CloseRequested == null) return true;

        bool close;
        try { close = CloseRequested(); }
        catch (Exception ex)
        {
            Debug.LogError($"A close handler threw, so the window closes anyway: {ex}");
            close = true;
        }

        if (!close) InternalWindow.IsClosing = false;
        return close;
    }

    /// <summary>Sets up the graphics device, input and window icon once the window exists.</summary>
    private static void OnLoad()
    {
        IsCreated = true;
        if (s_minimumSize != default)
            MinimumSize = s_minimumSize;

        // Matches the editor's dark UI. Games keep the title bar Windows gives them.
        if (Application.IsEditor && OperatingSystem.IsWindows() && InternalWindow.Native?.Win32 is { Hwnd: not 0 } win32)
            ApplyDarkTitleBar(win32.Hwnd);

        // Shown before anything loads, and before the sizes are read so the swapchain starts at the shown size.
        bool show = s_visibleOnStart ?? true;
        s_visibleOnStart = null;
        if (show)
            Show();

        s_lastSize = Size;
        s_lastFramebufferSize = FramebufferSize;
        s_lastState = State;

        InternalInput = InternalWindow.CreateInput();
        s_windowInputHandler = new DefaultInputHandler(InternalInput);
        Graphics.Initialize(InternalWindow, s_lastFramebufferSize, Application.VSync);
        Input.PushHandler(s_windowInputHandler);
        TrySetWindowIcon();
    }

    /// <summary>Shows the window, first moving it into the start state if this is the first time it is shown.</summary>
    private static void Show()
    {
        // Applied here rather than at creation, since SDL would show a window created maximized before the title bar
        // could be styled, and switch the display to the mode closest to the window's size for one created fullscreen.
        // A mode set before Start replaces a fullscreen start state. Windowed needs nothing more, since the window is
        // created windowed; the other modes replace any start state, which would otherwise take the window out of them.
        if (s_modeOnShow)
        {
            s_modeOnShow = false;
            if (s_mode != WindowMode.Windowed || s_startState == WindowState.Fullscreen) s_startState = null;
            if (s_mode != WindowMode.Windowed) ApplyMode(s_mode);
        }

        // Normal is skipped because restoring a hidden window shows it.
        if (s_startState is { } state && state != WindowState.Normal)
            ApplyState(state);
        s_startState = null;
        InternalWindow.IsVisible = true;
    }

    /// <summary>Sets the window icon from the entry assembly's embedded "prowl-icon.rgba" resource, if it has one.</summary>
    // Format: int32 count, then per image: int32 width, int32 height, width*height*4 straight-alpha RGBA.
    private static void TrySetWindowIcon()
    {
        // On Windows, SDL gives the window the executable's first icon resource, at each size Windows asks for.
        // Replacing it with SDL's single image would leave Windows to shrink that for the title bar.
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            var asm = System.Reflection.Assembly.GetEntryAssembly();
            string name = System.Array.Find(asm?.GetManifestResourceNames() ?? System.Array.Empty<string>(),
                n => n.EndsWith(".prowl-icon.rgba", StringComparison.Ordinal));
            if (name == null) return;

            using Stream? stream = asm!.GetManifestResourceStream(name);
            if (stream == null) return;
            using var br = new System.IO.BinaryReader(stream);

            // SDL takes a single image and scales it for each use, so keep the largest.
            int count = br.ReadInt32();
            Silk.NET.Core.RawImage? largest = null;
            for (int i = 0; i < count; i++)
            {
                int w = br.ReadInt32();
                int h = br.ReadInt32();
                byte[] pixels = br.ReadBytes(w * h * 4);
                if (largest == null || w * h > largest.Value.Width * largest.Value.Height)
                    largest = new Silk.NET.Core.RawImage(w, h, pixels);
            }
            if (largest == null) return;

            InternalWindow.SetWindowIcon([largest.Value]);
        }
        catch { /* no icon shipped, or the platform doesn't support it - keep the default */ }
    }

    /// <summary>Stops asset loading, raises <see cref="Closing"/>, then disposes input and the graphics device.</summary>
    private static void OnClose()
    {
        // Stop background asset loading first so no load runs during teardown (it would
        // otherwise race scene unload and try to submit GPU work after the render thread exits).
        AssetLoader.Stop();
        Application.TargetFrameRate = 0; // and with it the finer system timer a limit holds

        Closing?.Invoke();
        s_windowInputHandler.Dispose();
        Graphics.Dispose();
    }

    /// <summary>Gives the window a dark title bar, which Windows otherwise draws light whatever the system theme.</summary>
    [SupportedOSPlatform("windows")]
    private static void ApplyDarkTitleBar(IntPtr hwnd)
    {
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        int darkMode = 1;
        // Fails harmlessly on Windows versions without the attribute.
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private const uint GUI_INMOVESIZE = 0x2;

    // GUITHREADINFO, with the caret rect flattened.
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int CaretLeft, CaretTop, CaretRight, CaretBottom;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
}
