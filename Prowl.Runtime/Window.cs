// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;

using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Windowing;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>How the game window occupies the screen, see <see cref="Window.Mode"/>.</summary>
public enum WindowMode { Windowed, Fullscreen, Borderless }

public static class Window
{

    /// <summary>The platform window, or null when headless.</summary>
    public static IPlatformWindow InternalWindow { get; internal set; }

    /// <summary>The platform window's keyboard, mouse and gamepads, or null when headless.</summary>
    public static IPlatformInput InternalInput { get; internal set; }

    /// <summary>Desktop app identifier (Wayland app_id, X11 class). Set before the window is created.</summary>
    public static string? AppId { get; set; }

    // --- Per-monitor DPI awareness on Windows ----------------------------------------------
    // [DllImport("user32.dll")]
    // private static extern bool SetProcessDpiAwarenessContext(nint dpiContext);

    // [DllImport("shcore.dll")]
    // private static extern int SetProcessDpiAwareness(int level);

    // [DllImport("user32.dll")]
    // private static extern bool SetProcessDPIAware();

    // private static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;

    // private static void EnsureDpiAwareOnWindows()
    // {
    //     if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
    //     try { if (SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)) return; } catch { }
    //     try { if (SetProcessDpiAwareness(2) == 0) return; } catch { }
    //     try { SetProcessDPIAware(); } catch { }
    // }

    public static event Action? Load;
    public static event Action<float>? Update;
    public static event Action<float>? Render;
    public static event Action<float>? PostRender;
    public static event Action<bool>? FocusChanged;
    public static event Action<Int2>? Resize;
    public static event Action<Int2>? FramebufferResize;
    public static event Action? Closing;

    /// <summary>Asked when the window is about to close. Returning false keeps it open.</summary>
    public static Func<bool>? CloseRequested { get; set; }

    private static bool s_closeConfirmed;

    public static event Action<Int2>? Move;
    public static event Action<WindowState>? StateChanged;
    public static event Action<string[]>? FileDrop;

    /// <summary>Physical-to-logical pixel ratio for the window's current display, e.g. 1.25 at 125%.</summary>
    public static float ContentScale => InternalWindow?.ContentScale ?? 1f;

    public static Int2 Position
    {
        get { return InternalWindow.Position; }
        set { InternalWindow.Position = value; }
    }

    public static Int2 Size
    {
        get { return InternalWindow.Size; }
        set { InternalWindow.Size = value; }
    }

    private static WindowMode s_mode = WindowMode.Windowed;
    private static Int2 s_windowedPosition;
    private static Int2 s_windowedSize;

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
            if (InternalWindow == null || s_mode == value) return;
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
                    InternalWindow.WindowBorder = WindowBorder.Resizable;
                    InternalWindow.WindowState = WindowState.Fullscreen;
                    break;

                case WindowMode.Borderless:
                    InternalWindow.WindowState = WindowState.Normal;
                    InternalWindow.WindowBorder = WindowBorder.Hidden;
                    if (InternalWindow.Monitor is { } monitor)
                    {
                        InternalWindow.Position = monitor.Origin;
                        InternalWindow.Size = monitor.Resolution;
                    }
                    break;

                default:
                    InternalWindow.WindowState = WindowState.Normal;
                    InternalWindow.WindowBorder = WindowBorder.Resizable;
                    InternalWindow.Size = s_windowedSize;
                    InternalWindow.Position = s_windowedPosition;
                    break;
            }
        }
    }

    public static bool IsVisible
    {
        get { return InternalWindow.IsVisible; }
        set { InternalWindow.IsVisible = value; }
    }

    public static nint Handle
    {
        get { return InternalWindow.Win32Handle; }
    }

    private static bool isFocused = true;
    private static DefaultInputHandler WindowInputHandler;

    public static bool IsFocused
    {
        get { return isFocused; }
    }

    public static void InitWindow(string title, int width, int height, WindowState startState = WindowState.Normal)
    {
        var options = new PlatformWindowOptions
        {
            Title = title,
            Size = new Int2(width, height),
            WindowState = startState,
            AppId = AppId,
        };
        s_mode = startState == WindowState.Fullscreen ? WindowMode.Fullscreen : WindowMode.Windowed;
        s_windowedPosition = options.Position;
        s_windowedSize = options.Size;
        InternalWindow = PlatformWindowFactory.Create(options);
        HookEvents();
    }

    private static void HookEvents()
    {
        InternalWindow.Resize += OnResize;
        InternalWindow.FramebufferResize += OnFramebufferResize;
        InternalWindow.Move += OnMove;
        InternalWindow.StateChanged += (state) => StateChanged?.Invoke(state);
        InternalWindow.FileDrop += (files) => FileDrop?.Invoke(files);
        InternalWindow.FocusChanged += (focused) =>
        {
            isFocused = focused;
            FocusChanged?.Invoke(focused);
        };
    }

    private static void OnMove(Int2 d) => Move?.Invoke(d);

    public static void Start()
    {
        InternalWindow.Initialize();
        OnLoad();
        Load?.Invoke();

        try { MainLoop(); }
        finally
        {
            OnClose();
            InternalWindow.Reset();
        }
    }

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

    /// <summary>Closes the window. A forced stop skips <see cref="CloseRequested"/>.</summary>
    public static void Stop(bool force = false)
    {
        s_closeConfirmed |= force;
        InternalWindow.Close();
    }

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

    public static void OnLoad()
    {
        InternalInput = InternalWindow.Input;
        WindowInputHandler = new DefaultInputHandler(InternalInput);
        Graphics.Initialize(InternalWindow, Application.VSync);
        Input.PushHandler(WindowInputHandler);
        TrySetWindowIcon();
    }


    // Sets the window icon from a raw-RGBA resource embedded in the entry assembly whose name is "prowl-icon.rgba".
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
            var icons = new WindowIcon[count];
            for (int i = 0; i < count; i++)
            {
                int w = br.ReadInt32();
                int h = br.ReadInt32();
                byte[] pixels = br.ReadBytes(w * h * 4);
                icons[i] = new WindowIcon(w, h, pixels);
            }
            InternalWindow.SetWindowIcon(icons);
            if (OperatingSystem.IsWindows() && InternalWindow.Win32Handle != 0)
                Win32WindowIcon.CopyToClass(InternalWindow.Win32Handle);
        }
        catch { /* no icon shipped, or the platform doesn't support it - keep the default */ }
    }

    public static void OnResize(Int2 size) => Resize?.Invoke(size);
    public static void OnFramebufferResize(Int2 size)
    {
        Graphics.Resize(size.X, size.Y);
        FramebufferResize?.Invoke(size);
    }

    public static void OnClose()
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
