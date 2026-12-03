// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Runtime.InteropServices;

using Prowl.Runtime.Diagnostics;
using Prowl.Vector;

using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.Windowing;

using SilkWindowBorder = Silk.NET.Windowing.WindowBorder;
using SilkWindowState = Silk.NET.Windowing.WindowState;

namespace Prowl.Runtime;

/// <summary>
/// The application's main window. It owns the main loop, raising <see cref="Update"/> and <see cref="Render"/>
/// once per frame until the window closes.
/// </summary>
public static class Window
{
    private static IWindow InternalWindow { get; set; }
    private static IInputContext InternalInput { get; set; }

    /// <summary>
    /// Gets whether <see cref="InitWindow"/> has created the window. This is <c>false</c> when running headless,
    /// and stays <c>true</c> after the window closes.
    /// </summary>
    public static bool IsCreated => InternalWindow != null;

    /// <summary>Desktop app identifier (Wayland app_id, X11 class). Set before the window is created.</summary>
    public static string? AppId { get; set; }

    /// <summary>Gets or sets the text shown in the window's title bar.</summary>
    public static string Title
    {
        get => InternalWindow.Title;
        set => InternalWindow.Title = value;
    }

    /// <summary>
    /// Raised once by <see cref="Start"/>, after the graphics device and input have been initialized and before the
    /// window is first shown.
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

    private static nint s_contentScaleProc;
    private static bool s_contentScaleResolved;

    /// <summary>
    /// Physical-to-logical pixel ratio for the window's current display.
    /// <para>
    /// On Windows, resolves <c>glfwGetWindowContentScale</c> via the native GLFW context
    /// to capture the system DPI factor (e.g. 1.25 at 125%). This is needed because
    /// <c>FramebufferSize / Size</c> only reflects the ratio when the process is
    /// per-monitor DPI-aware; if DPI awareness failed at startup the OS virtualises
    /// the framebuffer (fb == win) and the ratio collapses to 1.
    /// </para>
    /// <para>
    /// On macOS and Linux the GLFW proc address is not reachable via this path, so we
    /// fall back to <c>FramebufferSize / Size</c> which is always correct on those
    /// platforms (Retina: 3024 fb / 1512 points = 2; 1× monitor: 1).
    /// </para>
    /// </summary>
    public static float ContentScale
    {
        get
        {
            if (!IsCreated) return 1f;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                nint? nativeGlfw = InternalWindow.Native?.Glfw;
                if (nativeGlfw.HasValue && nativeGlfw.Value != 0 && TryGetContentScaleViaProc(nativeGlfw.Value, out float scale))
                    return scale;
            }

            Vector2D<int> fb = InternalWindow.FramebufferSize;
            Vector2D<int> win = InternalWindow.Size;
            return win.X > 0 ? (float)fb.X / win.X : 1f;
        }
    }

    /// <summary>Reads the window's content scale through <c>glfwGetWindowContentScale</c>, which Silk doesn't expose.</summary>
    private static unsafe bool TryGetContentScaleViaProc(nint glfwWindow, out float scale)
    {
        scale = 1f;

        if (!s_contentScaleResolved)
        {
            s_contentScaleResolved = true;
            try
            {
                s_contentScaleProc = Silk.NET.GLFW.GlfwProvider.GLFW.Value.Context.GetProcAddress("glfwGetWindowContentScale");
            }
            catch { }
        }

        if (s_contentScaleProc == 0) return false;

        float x, y;
        ((delegate* unmanaged[Cdecl]<nint, float*, float*, void>)s_contentScaleProc)(glfwWindow, &x, &y);
        if (x <= 0) return false;
        scale = x;
        return true;
    }

    /// <summary>Gets or sets the position of the window's client area on the desktop, in screen coordinates.</summary>
    public static Int2 Position
    {
        get => ToInt2(InternalWindow.Position);
        set => InternalWindow.Position = ToVector2D(value);
    }

    /// <summary>Gets or sets the size of the window's client area, in screen coordinates.</summary>
    public static Int2 Size
    {
        get => ToInt2(InternalWindow.Size);
        set => InternalWindow.Size = ToVector2D(value);
    }

    /// <summary>Gets the size of the window's framebuffer, in pixels. This differs from <see cref="Size"/> on high-DPI displays.</summary>
    public static Int2 FramebufferSize => ToInt2(InternalWindow.FramebufferSize);

    /// <summary>Gets or sets whether the window is normal, minimized, maximized or fullscreen.</summary>
    public static WindowState State
    {
        get => (WindowState)InternalWindow.WindowState;
        set => InternalWindow.WindowState = (SilkWindowState)value;
    }

    private static Int2 ToInt2(Vector2D<int> v) => new(v.X, v.Y);
    private static Vector2D<int> ToVector2D(Int2 v) => new(v.X, v.Y);

    private static WindowMode s_mode = WindowMode.Windowed;
    private static Vector2D<int> s_windowedPosition;
    private static Vector2D<int> s_windowedSize;

    /// <summary>
    /// Windowed, exclusive fullscreen, or a borderless window covering its monitor. Leaving fullscreen or
    /// borderless restores the last windowed position and size. Ignored without a window (headless), and
    /// ignored with a warning during editor play mode, where the window belongs to the editor.
    /// </summary>
    public static WindowMode Mode
    {
        get => s_mode;
        set
        {
            if (!IsCreated || s_mode == value) return;
            if (Application.IsEditor && Application.IsPlaying)
            {
                Debug.LogWarningOnce("Window.Mode.Editor", "Window.Mode is ignored in editor play mode, the window belongs to the editor.");
                return;
            }

            if (s_mode == WindowMode.Windowed)
            {
                s_windowedPosition = InternalWindow.Position;
                s_windowedSize = InternalWindow.Size;
            }
            s_mode = value;

            switch (value)
            {
                case WindowMode.Fullscreen:
                    InternalWindow.WindowBorder = SilkWindowBorder.Resizable;
                    InternalWindow.WindowState = SilkWindowState.Fullscreen;
                    break;

                case WindowMode.Borderless:
                    InternalWindow.WindowState = SilkWindowState.Normal;
                    InternalWindow.WindowBorder = SilkWindowBorder.Hidden;
                    if (InternalWindow.Monitor is { } monitor)
                    {
                        // Silk's GLFW monitor bounds are the work area, taskbar excluded, so the corner and size come from the monitor itself
                        InternalWindow.Position = GetMonitorOrigin(monitor);
                        InternalWindow.Size = monitor.VideoMode.Resolution ?? monitor.Bounds.Size;
                    }
                    break;

                default:
                    InternalWindow.WindowState = SilkWindowState.Normal;
                    InternalWindow.WindowBorder = SilkWindowBorder.Resizable;
                    InternalWindow.Size = s_windowedSize;
                    InternalWindow.Position = s_windowedPosition;
                    break;
            }
        }
    }

    /// <summary>Gets the top-left corner of a monitor on the desktop, including any taskbar.</summary>
    // Silk's IMonitor hides its GLFW handle, but its Index is the monitor's slot in GLFW's monitor list
    private static unsafe Vector2D<int> GetMonitorOrigin(IMonitor monitor)
    {
        Silk.NET.GLFW.Glfw glfw = Silk.NET.GLFW.GlfwProvider.GLFW.Value;
        Silk.NET.GLFW.Monitor** monitors = glfw.GetMonitors(out int count);
        if (monitor.Index < 0 || monitor.Index >= count) return monitor.Bounds.Origin;

        glfw.GetMonitorPos(monitors[monitor.Index], out int x, out int y);
        return new Vector2D<int>(x, y);
    }

    /// <summary>
    /// Gets or sets whether the window is shown. Unless it opens fullscreen, the window starts hidden and
    /// <see cref="Start"/> shows it once it has loaded; setting this first leaves the choice to you.
    /// </summary>
    public static bool IsVisible
    {
        get => InternalWindow.IsVisible;
        set
        {
            s_showOnStart = false;
            InternalWindow.IsVisible = value;
        }
    }

    private static bool s_showOnStart;
    private static DefaultInputHandler WindowInputHandler;

    /// <summary>Gets whether the window currently has input focus.</summary>
    public static bool IsFocused { get; private set; } = true;

    /// <summary>
    /// Creates the window, without showing it or starting the main loop. Call <see cref="Start"/> afterwards to run it.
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
        options.WindowState = (SilkWindowState)startState;
        // Start hidden during initialization so the OS never shows an unpainted window while graphics and assets load.
        // Exclusive fullscreen claims the monitor at creation in GLFW, so only windowed states start hidden.
        s_showOnStart = startState != WindowState.Fullscreen;
        options.IsVisible = !s_showOnStart;
        s_mode = startState == WindowState.Fullscreen ? WindowMode.Fullscreen : WindowMode.Windowed;
        s_windowedPosition = options.Position;
        s_windowedSize = options.Size;
        // Update and Render are driven by MainLoop, and frames present through Graphite's swapchain.
        options.ShouldSwapAutomatically = false;
        options.API = new GraphicsAPI(ContextAPI.Vulkan, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(1, 3));
        InitializeVulkanLoader();

        // Silk finds platforms by reflection, which NativeAOT cannot do, so name them up front.
        Silk.NET.Windowing.Glfw.GlfwWindowing.RegisterPlatform();
        Silk.NET.Input.Glfw.GlfwInput.RegisterPlatform();
        if (!string.IsNullOrEmpty(AppId))
        {
            options.WindowClass = AppId;
            // GLFW_WAYLAND_APP_ID, which Silk has no option for
            Silk.NET.GLFW.GlfwProvider.GLFW.Value.WindowHintString(0x26001, AppId);
        }
        InternalWindow = Silk.NET.Windowing.Window.Create(options);
        HookEvents();
    }

    private delegate void GlfwInitVulkanLoader(nint vkGetInstanceProcAddr);

    /// <summary>On macOS, points GLFW at the bundled MoltenVK Vulkan loader.</summary>
    // GLFW on macOS only looks for the Vulkan SDK's loader, so it is handed MoltenVK's entry point before it starts.
    private static void InitializeVulkanLoader()
    {
        if (!OperatingSystem.IsMacOS()) return;
        string path = Path.Join(AppContext.BaseDirectory, "runtimes/osx/native/libMoltenVK.dylib");
        if (!File.Exists(path)) return;
        nint moltenVK = NativeLibrary.Load(path);
        nint getInstanceProcAddr = NativeLibrary.GetExport(moltenVK, "vkGetInstanceProcAddr");
        Silk.NET.GLFW.Glfw glfw = Silk.NET.GLFW.Glfw.GetApi();
        nint initVulkanLoader = glfw.Context.GetProcAddress("glfwInitVulkanLoader");
        if (initVulkanLoader != 0)
            Marshal.GetDelegateForFunctionPointer<GlfwInitVulkanLoader>(initVulkanLoader)(getInstanceProcAddr);
    }

    /// <summary>Forwards the Silk window's events to this class's events.</summary>
    private static void HookEvents()
    {
        InternalWindow.Load += OnLoad;
        InternalWindow.Resize += OnResize;
        InternalWindow.FramebufferResize += OnFramebufferResize;
        InternalWindow.Move += (position) => Move?.Invoke(ToInt2(position));
        InternalWindow.StateChanged += (state) => StateChanged?.Invoke((WindowState)state);
        InternalWindow.FileDrop += (files) => FileDrop?.Invoke(files);
        InternalWindow.FocusChanged += (focused) =>
        {
            IsFocused = focused;
            FocusChanged?.Invoke(focused);
        };
    }

    /// <summary>
    /// Initializes the window, raises <see cref="Load"/>, shows the window and runs the main loop. Blocks until the
    /// window closes, then raises <see cref="Closing"/> and destroys the window. Call <see cref="InitWindow"/> first.
    /// </summary>
    public static void Start()
    {
        InternalWindow.Initialize();
        Load?.Invoke();

        if (s_showOnStart && !InternalWindow.IsClosing)
        {
            s_showOnStart = false;
            InternalWindow.IsVisible = true;
            Graphics.PresentInitialClear();
        }

        try { MainLoop(); }
        finally
        {
            OnClose();
            InternalWindow.Reset();
        }
    }

    /// <summary>Processes events and raises the per-frame events until the window closes.</summary>
    private static void MainLoop()
    {
        long lastTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        long freq = System.Diagnostics.Stopwatch.Frequency;

        FrameStats.Start();

        while (!ShouldExit())
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            float delta = (float)((now - lastTicks) / (double)freq);
            lastTicks = now;

            WindowInputHandler?.BeginFrame();
            InternalWindow.DoEvents();
            Update?.Invoke(delta);
            WindowInputHandler?.LateUpdate();
            Render?.Invoke(delta);
            PostRender?.Invoke(delta);

            Graphics.SubmitFrame(delta);

            Application.WaitForNextFrame();

            FrameStats.EndFrame();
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
        if (OperatingSystem.IsWindows() && InternalWindow.Native?.Win32 is { Hwnd: not 0 } win32)
            Win32WindowIcon.ApplyDarkChrome(win32.Hwnd);

        InternalInput = InternalWindow.CreateInput();
        WindowInputHandler = new DefaultInputHandler(InternalInput);
        Graphics.Initialize(InternalWindow, Application.VSync);
        Input.PushHandler(WindowInputHandler);
        TrySetWindowIcon();
    }


    /// <summary>Sets the window icon from the entry assembly's embedded "prowl-icon.rgba" resource, if it has one.</summary>
    // Format: int32 count, then per image: int32 width, int32 height, width*height*4 straight-alpha RGBA.
    private static void TrySetWindowIcon()
    {
        // Note: GLFW for Windows initially creates windows with an icon that is sourced from a specific named
        // resource ("GLFW_ICON"). In a .rc file the needed resource would look like this:
        //
        // GLFW_ICON ICON DISCARDABLE "<path to .ico file>"
        try
        {
            var asm = System.Reflection.Assembly.GetEntryAssembly();
            string name = System.Array.Find(asm?.GetManifestResourceNames() ?? System.Array.Empty<string>(),
                n => n.EndsWith(".prowl-icon.rgba", StringComparison.Ordinal));
            if (name == null) return;

            using Stream? stream = asm!.GetManifestResourceStream(name);
            if (stream == null) return;
            using var br = new System.IO.BinaryReader(stream);

            int count = br.ReadInt32();
            var icons = new Silk.NET.Core.RawImage[count];
            for (int i = 0; i < count; i++)
            {
                int w = br.ReadInt32();
                int h = br.ReadInt32();
                byte[] pixels = br.ReadBytes(w * h * 4);
                icons[i] = new Silk.NET.Core.RawImage(w, h, pixels);
            }
            InternalWindow.SetWindowIcon(icons);
            if (OperatingSystem.IsWindows() && InternalWindow.Native?.Win32 is { } win32)
                Win32WindowIcon.CopyToClass(win32.Hwnd);
        }
        catch { /* no icon shipped, or the platform doesn't support it - keep the default */ }
    }

    private static void OnResize(Vector2D<int> size) => Resize?.Invoke(ToInt2(size));

    /// <summary>Resizes the graphics device to the new framebuffer size, then raises <see cref="FramebufferResize"/>.</summary>
    private static void OnFramebufferResize(Vector2D<int> size)
    {
        Graphics.Resize(size.X, size.Y);
        FramebufferResize?.Invoke(ToInt2(size));
    }

    /// <summary>Stops asset loading, raises <see cref="Closing"/>, then disposes input and the graphics device.</summary>
    private static void OnClose()
    {
        // Stop background asset loading first so no load runs during teardown (it would
        // otherwise race scene unload and try to submit GPU work after the render thread exits).
        AssetLoader.Stop();
        Application.TargetFrameRate = 0; // and with it the finer system timer a limit holds

        Closing?.Invoke();
        WindowInputHandler.Dispose();
        Graphics.Dispose();
    }
}
