// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Runtime.InteropServices;

using Prowl.Vector;

using Silk.NET.Core.Contexts;
using Silk.NET.Maths;
using Silk.NET.Windowing;

using SilkWindowBorder = Silk.NET.Windowing.WindowBorder;
using SilkWindowState = Silk.NET.Windowing.WindowState;

namespace Prowl.Runtime.Windowing.Glfw;

/// <summary>An <see cref="IPlatformWindow"/> on Silk.NET's GLFW back-end, used everywhere but Windows.</summary>
internal sealed class GlfwPlatformWindow : IPlatformWindow
{
    private readonly IWindow _window;
    private GlfwPlatformInput? _input;

    private static nint s_contentScaleProc;
    private static bool s_contentScaleResolved;

    /// <summary>Creates an uninitialized Silk.NET GLFW window from the given options.</summary>
    /// <param name="options">How the window starts out.</param>
    public GlfwPlatformWindow(PlatformWindowOptions options)
    {
        WindowOptions silkOptions = WindowOptions.Default;
        silkOptions.Title = options.Title;
        silkOptions.Position = new Vector2D<int>(options.Position.X, options.Position.Y);
        silkOptions.Size = new Vector2D<int>(options.Size.X, options.Size.Y);
        silkOptions.WindowState = ToSilk(options.WindowState);
        silkOptions.WindowBorder = ToSilk(options.WindowBorder);
        // Update and Render are driven by Window's own loop, and frames present through Graphite's swapchain.
        silkOptions.ShouldSwapAutomatically = false;
        silkOptions.API = new GraphicsAPI(ContextAPI.Vulkan, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(1, 3));
        InitializeVulkanLoader();

        // Silk finds platforms by reflection, which NativeAOT cannot do, so name them up front.
        Silk.NET.Windowing.Glfw.GlfwWindowing.RegisterPlatform();
        Silk.NET.Input.Glfw.GlfwInput.RegisterPlatform();
        if (!string.IsNullOrEmpty(options.AppId))
        {
            silkOptions.WindowClass = options.AppId;
            // GLFW_WAYLAND_APP_ID, which Silk has no option for
            Silk.NET.GLFW.GlfwProvider.GLFW.Value.WindowHintString(0x26001, options.AppId);
        }

        _window = Silk.NET.Windowing.Window.Create(silkOptions);
        _window.Resize += size => Resize?.Invoke(new Int2(size.X, size.Y));
        _window.FramebufferResize += size => FramebufferResize?.Invoke(new Int2(size.X, size.Y));
        _window.Move += position => Move?.Invoke(new Int2(position.X, position.Y));
        _window.StateChanged += state => StateChanged?.Invoke(FromSilk(state));
        _window.FocusChanged += focused => FocusChanged?.Invoke(focused);
        _window.FileDrop += files => FileDrop?.Invoke(files);
        _window.Closing += () => Closing?.Invoke();
    }

    /// <inheritdoc />
    public bool IsInitialized { get; private set; }

    /// <inheritdoc />
    public string Title
    {
        get => _window.Title;
        set => _window.Title = value;
    }

    /// <inheritdoc />
    public Int2 Position
    {
        get => new(_window.Position.X, _window.Position.Y);
        set => _window.Position = new Vector2D<int>(value.X, value.Y);
    }

    /// <inheritdoc />
    public Int2 Size
    {
        get => new(_window.Size.X, _window.Size.Y);
        set => _window.Size = new Vector2D<int>(value.X, value.Y);
    }

    /// <inheritdoc />
    public Int2 FramebufferSize => new(_window.FramebufferSize.X, _window.FramebufferSize.Y);

    /// <remarks>
    /// On Windows this resolves <c>glfwGetWindowContentScale</c> via the native GLFW context to capture the system
    /// DPI factor, because <c>FramebufferSize / Size</c> only reflects the ratio when the process is per-monitor
    /// DPI-aware. On macOS and Linux the GLFW proc address is not reachable via this path, so it falls back to
    /// <c>FramebufferSize / Size</c>, which is always correct on those platforms (Retina: 3024 fb / 1512 points = 2).
    /// </remarks>
    public unsafe float ContentScale
    {
        get
        {
            if (!IsInitialized) return 1f;

            if (OperatingSystem.IsWindows())
            {
                nint? nativeGlfw = _window.Native?.Glfw;
                if (nativeGlfw.HasValue && nativeGlfw.Value != 0 && TryGetContentScaleViaProc(nativeGlfw.Value, out float scale))
                    return scale;
            }

            Vector2D<int> fb = _window.FramebufferSize;
            Vector2D<int> win = _window.Size;
            return win.X > 0 ? (float)fb.X / win.X : 1f;
        }
    }

    /// <inheritdoc />
    public WindowState WindowState
    {
        get => FromSilk(_window.WindowState);
        set => _window.WindowState = ToSilk(value);
    }

    /// <inheritdoc />
    public WindowBorder WindowBorder
    {
        get => _window.WindowBorder switch
        {
            SilkWindowBorder.Fixed => WindowBorder.Fixed,
            SilkWindowBorder.Hidden => WindowBorder.Hidden,
            _ => WindowBorder.Resizable,
        };
        set => _window.WindowBorder = ToSilk(value);
    }

    /// <inheritdoc />
    public bool IsVisible
    {
        get => _window.IsVisible;
        set => _window.IsVisible = value;
    }

    /// <inheritdoc />
    public bool IsClosing
    {
        get => _window.IsClosing;
        set => _window.IsClosing = value;
    }

    /// <inheritdoc />
    public PlatformMonitor? Monitor
    {
        get
        {
            if (_window.Monitor is not { } monitor) return null;
            Vector2D<int> resolution = monitor.VideoMode.Resolution ?? monitor.Bounds.Size;
            return new PlatformMonitor(GetMonitorOrigin(monitor), new Int2(resolution.X, resolution.Y));
        }
    }

    /// <inheritdoc />
    public nint Win32Handle => _window.Native?.Win32?.Hwnd ?? 0;

    /// <inheritdoc />
    public IVkSurface VkSurface => _window.VkSurface ?? throw new InvalidOperationException("The window has no Vulkan surface.");

    /// <inheritdoc />
    public IPlatformInput Input => _input ?? throw new InvalidOperationException("The window is not initialized.");

    /// <inheritdoc />
    public event Action<Int2>? Resize;
    /// <inheritdoc />
    public event Action<Int2>? FramebufferResize;
    /// <inheritdoc />
    public event Action<Int2>? Move;
    /// <inheritdoc />
    public event Action<WindowState>? StateChanged;
    /// <inheritdoc />
    public event Action<bool>? FocusChanged;
    /// <inheritdoc />
    public event Action<string[]>? FileDrop;
    /// <inheritdoc />
    public event Action? Closing;

    /// <inheritdoc />
    public void Initialize()
    {
        _window.Initialize();
        IsInitialized = true;
        _input = new GlfwPlatformInput(Silk.NET.Input.InputWindowExtensions.CreateInput(_window));
    }

    /// <inheritdoc />
    public void DoEvents()
    {
        _window.DoEvents();
        _input?.AfterEvents();
    }

    /// <inheritdoc />
    public void Close() => _window.Close();

    /// <inheritdoc />
    public void SetWindowIcon(ReadOnlySpan<WindowIcon> icons)
    {
        var images = new Silk.NET.Core.RawImage[icons.Length];
        for (int i = 0; i < icons.Length; i++)
            images[i] = new Silk.NET.Core.RawImage(icons[i].Width, icons[i].Height, icons[i].Pixels.ToArray());
        _window.SetWindowIcon(images);

        if (OperatingSystem.IsWindows() && icons.Length > 0)
            Win32WindowIcon.CopyToClass(Win32Handle);
    }

    /// <inheritdoc />
    public void Reset()
    {
        _input?.Dispose();
        _input = null;
        _window.Reset();
        IsInitialized = false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Reset();
        _window.Dispose();
    }

    /// <summary>Calls <c>glfwGetWindowContentScale</c>, which Silk.NET does not bind.</summary>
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

    // Silk's IMonitor hides its GLFW handle, but its Index is the monitor's slot in GLFW's monitor list
    /// <summary>The monitor's top left corner, which Silk's monitor bounds (the work area) do not give.</summary>
    private static unsafe Int2 GetMonitorOrigin(IMonitor monitor)
    {
        Silk.NET.GLFW.Glfw glfw = Silk.NET.GLFW.GlfwProvider.GLFW.Value;
        Silk.NET.GLFW.Monitor** monitors = glfw.GetMonitors(out int count);
        if (monitor.Index < 0 || monitor.Index >= count) return new Int2(monitor.Bounds.Origin.X, monitor.Bounds.Origin.Y);

        glfw.GetMonitorPos(monitors[monitor.Index], out int x, out int y);
        return new Int2(x, y);
    }

    private delegate void GlfwInitVulkanLoader(nint vkGetInstanceProcAddr);

    /// <summary>Hands GLFW MoltenVK's entry point on macOS, where GLFW only looks for the Vulkan SDK's loader.</summary>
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

    private static SilkWindowState ToSilk(WindowState state) => state switch
    {
        WindowState.Minimized => SilkWindowState.Minimized,
        WindowState.Maximized => SilkWindowState.Maximized,
        WindowState.Fullscreen => SilkWindowState.Fullscreen,
        _ => SilkWindowState.Normal,
    };

    private static WindowState FromSilk(SilkWindowState state) => state switch
    {
        SilkWindowState.Minimized => WindowState.Minimized,
        SilkWindowState.Maximized => WindowState.Maximized,
        SilkWindowState.Fullscreen => WindowState.Fullscreen,
        _ => WindowState.Normal,
    };

    private static SilkWindowBorder ToSilk(WindowBorder border) => border switch
    {
        WindowBorder.Fixed => SilkWindowBorder.Fixed,
        WindowBorder.Hidden => SilkWindowBorder.Hidden,
        _ => SilkWindowBorder.Resizable,
    };
}
