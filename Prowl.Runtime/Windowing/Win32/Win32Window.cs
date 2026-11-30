// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Prowl.Vector;

using Silk.NET.Core.Contexts;
using Silk.NET.Core.Native;

using static Prowl.Runtime.Windowing.Win32.Win32Native;

namespace Prowl.Runtime.Windowing.Win32;

// Disable Ember warnings; this is native interop code.
#pragma warning disable EMBA002

/// <summary>
/// A native Win32 <see cref="IPlatformWindow"/>. It reproduces what GLFW 3.4's Win32 back-end, driven by
/// Silk.NET 2.23, does for the features Prowl uses, so moving off GLFW changes nothing a user can see. Where it
/// copies a GLFW workaround, the comment says so.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class Win32Window : IPlatformWindow, IVkSurface
{
    // Window class state shared by every window, as GLFW keeps it in its library state.
    private static ushort s_windowClass;
    private static nint s_instance;
    private static nint s_blankCursor;
    private static int s_acquiredMonitorCount;
    private static readonly Dictionary<nint, Win32Window> s_windows = [];

    private const int ApplicationIconId = 32512; // the resource ID that the .NET SDK gives <ApplicationIcon>

    private readonly PlatformWindowOptions _options;
    private nint _hwnd;
    private nint _deviceNotification;
    private bool _eventsEnabled; // Silk registers its GLFW callbacks only once the window is set up
    private ExceptionDispatchInfo? _pendingException;

    // GLFW's per-window state
    private bool _decorated;
    private bool _resizable;
    private nint _monitor; // the HMONITOR of a fullscreen window, else zero
    private bool _shouldClose;
    private int _width, _height;
    private bool _iconified, _maximized;
    private bool _frameAction;
    private bool _cursorTracked;
    private char _highSurrogate;
    private nint _bigIcon, _smallIcon;

    // Silk's cached window state, and where it puts the window back after fullscreen
    private WindowState _cachedState;
    private Int2 _nonFullscreenPosition, _nonFullscreenSize;
    private bool _maximizedBeforeFullscreen;
    private WINDOWPLACEMENT _placementBeforeFullscreen; // with its restored rect, when maximized before fullscreen

    // Input state, as GLFW tracks it per window
    internal readonly bool[] Keys = new bool[Win32Keys.Last + 1];
    internal readonly bool[] MouseButtons = new bool[8];
    internal CursorMode CursorModeValue = CursorMode.Normal;
    internal double VirtualCursorX, VirtualCursorY;
    private int _lastCursorX, _lastCursorY;
    private double _restoreCursorX, _restoreCursorY;
    private bool _disabledCursorActive; // GLFW's _glfw.win32.disabledCursorWindow == window
    private bool _rawMouseMotion; // registered for raw mouse input, while the cursor is disabled
    private bool _cursorCaptured; // GLFW's _glfw.win32.capturedCursorWindow == window
    internal nint CursorHandle;
    private Win32Input? _input;

    /// <summary>Creates an uninitialized window that will be created from the given options.</summary>
    /// <param name="options">How the window starts out.</param>
    public Win32Window(PlatformWindowOptions options)
    {
        _options = options;
        _decorated = options.WindowBorder != WindowBorder.Hidden;
        _resizable = options.WindowBorder == WindowBorder.Resizable;
        _cachedState = options.WindowState;
        InitializePlatform();
    }

    /// <inheritdoc />
    public bool IsInitialized { get; private set; }

    /// <inheritdoc />
    public nint Win32Handle => _hwnd;

    /// <inheritdoc />
    public IVkSurface VkSurface => IsInitialized ? this : throw new InvalidOperationException("Vulkan functions can only be used after initialization.");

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
    public string Title
    {
        get => _options.Title;
        set
        {
            _options.Title = value;
            if (!IsInitialized) return;
            fixed (char* text = value)
                SetWindowTextW(_hwnd, text);
        }
    }

    /// <inheritdoc />
    public Int2 Position
    {
        get
        {
            if (!IsInitialized) return _options.Position;
            POINT pos = default;
            ClientToScreen(_hwnd, &pos);
            return _options.Position = new Int2(pos.X, pos.Y);
        }
        set
        {
            _options.Position = value;
            if (!IsInitialized) return;
            SetWindowPosition(value);
            ThrowPendingException();
        }
    }

    /// <inheritdoc />
    public Int2 Size
    {
        get
        {
            if (!IsInitialized) return _options.Size;
            return _options.Size = GetClientSize();
        }
        set
        {
            _options.Size = value;
            if (!IsInitialized) return;
            SetWindowSize(value);
            ThrowPendingException();
        }
    }

    /// <inheritdoc />
    public Int2 FramebufferSize => IsInitialized ? GetClientSize() : default;

    /// <inheritdoc />
    public float ContentScale => IsInitialized ? GetMonitorContentScale(MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST)) : 1f;

    /// <inheritdoc />
    public bool IsVisible
    {
        get => !IsInitialized || IsWindowVisible(_hwnd);
        set
        {
            if (!IsInitialized || _monitor != 0) return;
            if (value) ShowAndFocus();
            else ShowWindow(_hwnd, SW_HIDE);
            ThrowPendingException();
        }
    }

    /// <inheritdoc />
    public bool IsClosing
    {
        get => !IsInitialized || _shouldClose;
        set => _shouldClose = value;
    }

    /// <inheritdoc />
    public WindowBorder WindowBorder
    {
        get
        {
            WindowBorder border = _resizable ? WindowBorder.Resizable : _decorated ? WindowBorder.Fixed : WindowBorder.Hidden;
            return _options.WindowBorder = border;
        }
        set
        {
            _options.WindowBorder = value;
            bool decorated = value != WindowBorder.Hidden;
            bool resizable = value == WindowBorder.Resizable;

            if (decorated == _decorated && resizable == _resizable) return;
            _decorated = decorated;
            _resizable = resizable;
            if (IsInitialized && _monitor == 0) UpdateWindowStyles();
            ThrowPendingException();
        }
    }

    /// <inheritdoc />
    public WindowState WindowState
    {
        get
        {
            if (!IsInitialized) return _cachedState;
            WindowState state = IsIconic(_hwnd) ? WindowState.Minimized
                : IsZoomed(_hwnd) ? WindowState.Maximized
                : _monitor != 0 ? WindowState.Fullscreen
                : WindowState.Normal;
            return _cachedState = state;
        }
        set
        {
            if (IsInitialized)
            {
                SetWindowStateCore(value);
                ThrowPendingException();
            }

            _cachedState = value;
        }
    }

    /// <inheritdoc />
    public PlatformMonitor? Monitor
    {
        get
        {
            if (!IsInitialized) return null;

            // A fullscreen window's own monitor, else the one the window overlaps most
            nint monitor = _monitor != 0 ? _monitor : MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST);

            MONITORINFOEXW info = GetMonitorInfo(monitor);
            GetVideoMode(monitor, out int width, out int height, out _);
            return new PlatformMonitor(new Int2(info.RcMonitor.Left, info.RcMonitor.Top), new Int2(width, height));
        }
    }

    /// <inheritdoc />
    public void Initialize()
    {
        if (IsInitialized) return;

        _nonFullscreenSize = _options.Size;
        _nonFullscreenPosition = _options.Position;

        // The window is created hidden at its final position and size, and shown once in its starting state, so
        // it never appears anywhere else first.
        CreateNativeWindow();
        IsInitialized = true;

        WindowState state = _options.WindowState;
        switch (state)
        {
            case WindowState.Fullscreen:
                SetWindowStateCore(WindowState.Fullscreen); // shows the window on its monitor
                Focus();
                break;
            case WindowState.Maximized:
                ShowWindow(_hwnd, SW_MAXIMIZE);
                Focus();
                break;
            case WindowState.Minimized:
                ShowWindow(_hwnd, SW_SHOWMINIMIZED);
                break;
            default:
                ShowAndFocus();
                break;
        }
        _cachedState = state;

        _input = new Win32Input(this);
        _eventsEnabled = true;
        ThrowPendingException();
    }

    /// <inheritdoc />
    public void DoEvents()
    {
        MSG msg;
        while (PeekMessageW(&msg, 0, 0, 0, PM_REMOVE))
        {
            if (msg.Message == WM_QUIT)
            {
                // GLFW treats WM_QUIT (from Task Manager, say) as a close request on every window.
                InputCloseRequest();
            }
            else
            {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }

        // GLFW: release modifier keys that the system did not send a key-up for. Shift keys stick when both are
        // pressed, as the first release sends nothing, and Win+V does not report the Windows key's release.
        if (GetActiveWindow() == _hwnd)
        {
            ReleaseIfUp(VK_LSHIFT, KeyCode.ShiftLeft);
            ReleaseIfUp(VK_RSHIFT, KeyCode.ShiftRight);
            ReleaseIfUp(VK_LWIN, KeyCode.SuperLeft);
            ReleaseIfUp(VK_RWIN, KeyCode.SuperRight);
        }

        // Raw mouse motion does not need the cursor kept in the middle. Without it, the cursor's own movement is
        // used, so it is moved back to the middle before it reaches an edge of the client area.
        if (_disabledCursorActive && !_rawMouseMotion)
        {
            Int2 size = GetClientSize();
            // Re-centered only if it moved, to avoid breaking a wait for events with WM_MOUSEMOVE
            if (_lastCursorX != size.X / 2 || _lastCursorY != size.Y / 2)
                SetCursorPosition(size.X / 2, size.Y / 2);
        }

        // Silk.NET's input context updates after GLFW's poll.
        _input?.AfterEvents();
        ThrowPendingException();
    }

    /// <inheritdoc />
    public void Close()
    {
        Closing?.Invoke();
        _shouldClose = true;
    }

    /// <inheritdoc />
    public void SetWindowIcon(ReadOnlySpan<WindowIcon> icons)
    {
        if (!IsInitialized) throw new InvalidOperationException("Window should be initialized.");

        nint bigIcon, smallIcon;
        if (icons.Length > 0)
        {
            bigIcon = CreateIcon(ChooseImage(icons, GetSystemMetrics(SM_CXICON), GetSystemMetrics(SM_CYICON)), 0, 0, true);
            smallIcon = CreateIcon(ChooseImage(icons, GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON)), 0, 0, true);
        }
        else
        {
            bigIcon = GetClassLongPtrW(_hwnd, GCLP_HICON);
            smallIcon = GetClassLongPtrW(_hwnd, GCLP_HICONSM);
        }

        SendMessageW(_hwnd, WM_SETICON, ICON_BIG, bigIcon);
        SendMessageW(_hwnd, WM_SETICON, ICON_SMALL, smallIcon);

        if (_bigIcon != 0) DestroyIcon(_bigIcon);
        if (_smallIcon != 0) DestroyIcon(_smallIcon);

        if (icons.Length > 0)
        {
            _bigIcon = bigIcon;
            _smallIcon = smallIcon;
        }
        else
        {
            _bigIcon = _smallIcon = 0;
        }
    }

    /// <inheritdoc />
    public void Reset()
    {
        if (!IsInitialized) return;
        IsInitialized = false;
        _eventsEnabled = false;
        _input?.Dispose();
        _input = null;

        if (_monitor != 0) ReleaseMonitor();
        if (_disabledCursorActive) EnableCursor();
        if (_cursorCaptured) ReleaseCursor();

        if (_deviceNotification != 0)
        {
            UnregisterDeviceNotification(_deviceNotification);
            _deviceNotification = 0;
        }

        if (_hwnd != 0)
        {
            s_windows.Remove(_hwnd);
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        if (_bigIcon != 0) DestroyIcon(_bigIcon);
        if (_smallIcon != 0) DestroyIcon(_smallIcon);
        _bigIcon = _smallIcon = 0;
    }

    /// <inheritdoc />
    public void Dispose() => Reset();

    // ---------------------------------------------------------------- Vulkan

    private static nint s_vulkanLibrary;
    private static delegate* unmanaged<nint, byte*, nint> s_vkGetInstanceProcAddr;
    private static byte** s_requiredExtensions;

    [StructLayout(LayoutKind.Sequential)]
    private struct VkWin32SurfaceCreateInfoKHR
    {
        public int SType;
        public void* PNext;
        public uint Flags;
        public nint HInstance;
        public nint Hwnd;
    }

    private const int VK_STRUCTURE_TYPE_WIN32_SURFACE_CREATE_INFO_KHR = 1000009000;

    /// <summary>Creates a Vulkan surface for the window with vkCreateWin32SurfaceKHR.</summary>
    public VkNonDispatchableHandle Create<T>(VkHandle instance, T* allocator) where T : unmanaged
    {
        LoadVulkan();
        nint proc;
        fixed (byte* name = "vkCreateWin32SurfaceKHR"u8)
            proc = s_vkGetInstanceProcAddr(instance.Handle, name);
        if (proc == 0)
            throw new InvalidOperationException("Win32: Vulkan instance missing VK_KHR_win32_surface extension");

        VkWin32SurfaceCreateInfoKHR info = new()
        {
            SType = VK_STRUCTURE_TYPE_WIN32_SURFACE_CREATE_INFO_KHR,
            HInstance = s_instance,
            Hwnd = _hwnd,
        };

        ulong surface;
        int result = ((delegate* unmanaged<nint, VkWin32SurfaceCreateInfoKHR*, void*, ulong*, int>)proc)(instance.Handle, &info, allocator, &surface);
        if (result != 0)
            throw new InvalidOperationException($"Failed to create surface, error code {result}");

        return new VkNonDispatchableHandle(surface);
    }

    /// <summary>The instance extensions a Win32 surface needs.</summary>
    public byte** GetRequiredExtensions(out uint count)
    {
        if (s_requiredExtensions == null)
        {
            byte** extensions = (byte**)NativeMemory.Alloc(2, (nuint)sizeof(byte*));
            extensions[0] = (byte*)SilkMarshal.StringToPtr("VK_KHR_surface");
            extensions[1] = (byte*)SilkMarshal.StringToPtr("VK_KHR_win32_surface");
            s_requiredExtensions = extensions;
        }

        count = 2;
        return s_requiredExtensions;
    }

    /// <summary>Loads the Vulkan loader and its vkGetInstanceProcAddr, once.</summary>
    private static void LoadVulkan()
    {
        if (s_vulkanLibrary != 0) return;
        s_vulkanLibrary = NativeLibrary.Load("vulkan-1.dll");
        s_vkGetInstanceProcAddr = (delegate* unmanaged<nint, byte*, nint>)NativeLibrary.GetExport(s_vulkanLibrary, "vkGetInstanceProcAddr");
    }

    // ---------------------------------------------------------------- creation

    /// <summary>GLFW's _glfwInitWin32 and window class registration, done once per process.</summary>
    private static void InitializePlatform()
    {
        if (s_windowClass != 0) return;

        // Per-monitor DPI awareness, which GLFW sets at glfwInit
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
            SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        else if (OperatingSystem.IsWindowsVersionAtLeast(6, 3))
            SetProcessDpiAwareness(PROCESS_PER_MONITOR_DPI_AWARE);
        else
            SetProcessDPIAware();

        s_instance = GetModuleHandleW(null);

        WNDCLASSEXW wc = default;
        wc.CbSize = (uint)sizeof(WNDCLASSEXW);
        wc.Style = CS_HREDRAW | CS_VREDRAW | CS_OWNDC;
        wc.LpfnWndProc = &WindowProc;
        wc.HInstance = s_instance;
        wc.HCursor = LoadCursorW(0, IDC_ARROW);
        // Until the first frame is presented, the window is painted black rather than left for Windows to fill
        // white. The prevents any possible white flash that can happen prior to device initialization.
        wc.HbrBackground = GetStockObject(BLACK_BRUSH);

        // The executable's own icon, which the .NET SDK embeds from <ApplicationIcon> with the resource ID 32512,
        // at both the large and small sizes. Without one, Windows' default application icon is used.
        wc.HIcon = LoadClassIcon(SM_CXICON, SM_CYICON);
        wc.HIconSm = LoadClassIcon(SM_CXSMICON, SM_CYSMICON);

        fixed (char* className = "Prowl")
        {
            wc.LpszClassName = className;
            s_windowClass = RegisterClassExW(&wc);
        }
        if (s_windowClass == 0)
            throw new InvalidOperationException($"Win32: Failed to register window class (error {Marshal.GetLastPInvokeError()})");

        if (GetSystemMetrics(SM_REMOTESESSION) != 0)
        {
            // GLFW: on Remote Desktop a null cursor does not hide it, so a transparent one is used. Windows makes a
            // fully transparent cursor opaque, so one pixel is slightly less transparent.
            int width = GetSystemMetrics(SM_CXCURSOR), height = GetSystemMetrics(SM_CYCURSOR);
            byte[] pixels = new byte[width * height * 4];
            pixels[3] = 1;
            s_blankCursor = CreateIcon(new WindowIcon(width, height, pixels), 0, 0, false);
        }
    }

    /// <summary>Loads the executable's icon at a system icon size, falling back to the default application icon.</summary>
    private static nint LoadClassIcon(int widthMetric, int heightMetric)
    {
        int width = GetSystemMetrics(widthMetric), height = GetSystemMetrics(heightMetric);
        nint icon = LoadImageW(s_instance, ApplicationIconId, IMAGE_ICON, width, height, LR_SHARED);
        if (icon == 0)
            icon = LoadImageW(0, IDI_APPLICATION, IMAGE_ICON, width, height, LR_SHARED);
        return icon;
    }

    /// <summary>GLFW's createNativeWindow, for a windowed window.</summary>
    private void CreateNativeWindow()
    {
        uint style = GetWindowStyle();
        uint exStyle = GetWindowExStyle();

        // The position and size are of the client area, so the frame is added for the DPI of the monitor that the
        // window will be on.
        Int2 pos = _options.Position, size = _options.Size;
        RECT rect = new() { Left = pos.X, Top = pos.Y, Right = pos.X + size.X, Bottom = pos.Y + size.Y };
        uint dpi = GetMonitorDpi(MonitorFromPoint(new POINT { X = pos.X, Y = pos.Y }, MONITOR_DEFAULTTONEAREST));
        AdjustWindowRectExForDpi(&rect, style, false, exStyle, dpi);

        fixed (char* title = _options.Title)
        {
            _hwnd = CreateWindowExW(exStyle, s_windowClass, title, style,
                rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
                0, 0, s_instance, 0);
        }
        if (_hwnd == 0)
            throw new InvalidOperationException($"Win32: Failed to create window (error {Marshal.GetLastPInvokeError()})");

        s_windows[_hwnd] = this;

        ChangeWindowMessageFilterEx(_hwnd, WM_DROPFILES, MSGFLT_ALLOW, 0);
        ChangeWindowMessageFilterEx(_hwnd, WM_COPYDATA, MSGFLT_ALLOW, 0);
        ChangeWindowMessageFilterEx(_hwnd, WM_COPYGLOBALDATA, MSGFLT_ALLOW, 0);

        // If the window landed on a monitor with a different DPI than expected (its corner on one monitor and most
        // of it on another, say), the frame is sized again for the window's own DPI while it is still hidden.
        uint windowDpi = GetDpiForWindow(_hwnd);
        if (windowDpi != dpi)
        {
            rect = new RECT { Left = pos.X, Top = pos.Y, Right = pos.X + size.X, Bottom = pos.Y + size.Y };
            AdjustWindowRectExForDpi(&rect, style, false, exStyle, windowDpi);
            SetWindowPos(_hwnd, 0, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
                SWP_NOACTIVATE | SWP_NOZORDER);
        }

        // Editor only: set the title bar to use the dark theme.
        if (Application.IsEditor)
        {
            int darkMode = 1;
            DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, &darkMode, sizeof(int));
        }

        DragAcceptFiles(_hwnd, true);

        Int2 clientSize = GetClientSize();
        _width = clientSize.X;
        _height = clientSize.Y;

        // GLFW registers for HID arrivals on its helper window, to find new joysticks.
        DEV_BROADCAST_DEVICEINTERFACE_W filter = default;
        filter.DbccSize = (uint)sizeof(DEV_BROADCAST_DEVICEINTERFACE_W);
        filter.DbccDeviceType = DBT_DEVTYP_DEVICEINTERFACE;
        filter.DbccClassGuid = GUID_DEVINTERFACE_HID;
        _deviceNotification = RegisterDeviceNotificationW(_hwnd, &filter, DEVICE_NOTIFY_WINDOW_HANDLE);
    }

    // ---------------------------------------------------------------- window management

    /// <summary>The window style for the current fullscreen, decorated and resizable state.</summary>
    private uint GetWindowStyle()
    {
        uint style = WS_CLIPSIBLINGS | WS_CLIPCHILDREN;

        if (_monitor != 0)
        {
            style |= WS_POPUP;
        }
        else
        {
            style |= WS_SYSMENU | WS_MINIMIZEBOX;

            if (_decorated)
            {
                style |= WS_CAPTION;
                if (_resizable)
                    style |= WS_MAXIMIZEBOX | WS_THICKFRAME;
            }
            else
            {
                style |= WS_POPUP;
            }
        }

        return style;
    }

    /// <summary>The extended window style for the current fullscreen state.</summary>
    private uint GetWindowExStyle() => WS_EX_APPWINDOW | (_monitor != 0 ? WS_EX_TOPMOST : 0);

    /// <summary>The window rect that has the given client rect, at the window's DPI.</summary>
    private void AdjustForFrame(RECT* rect) => AdjustWindowRectExForDpi(rect, GetWindowStyle(), false, GetWindowExStyle(), GetDpiForWindow(_hwnd));

    /// <summary>The client area size.</summary>
    private Int2 GetClientSize()
    {
        RECT area;
        GetClientRect(_hwnd, &area);
        return new Int2(area.Right, area.Bottom);
    }

    /// <summary>Applies the window styles for the current attributes, keeping the client area where it is.</summary>
    private void UpdateWindowStyles()
    {
        uint style = (uint)GetWindowLongW(_hwnd, GWL_STYLE);
        style &= ~(WS_OVERLAPPEDWINDOW | WS_POPUP);
        style |= GetWindowStyle();

        RECT rect;
        GetClientRect(_hwnd, &rect);
        AdjustWindowRectExForDpi(&rect, style, false, GetWindowExStyle(), GetDpiForWindow(_hwnd));
        ClientToScreen(_hwnd, (POINT*)&rect.Left);
        ClientToScreen(_hwnd, (POINT*)&rect.Right);
        SetWindowLongW(_hwnd, GWL_STYLE, (int)style);
        SetWindowPos(_hwnd, HWND_TOP, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
            SWP_FRAMECHANGED | SWP_NOACTIVATE | SWP_NOZORDER);
    }

    /// <summary>glfwShowWindow: shows the window without activating it, then focuses it.</summary>
    private void ShowAndFocus()
    {
        if (_monitor != 0) return;
        ShowWindow(_hwnd, SW_SHOWNA);
        Focus();
    }

    /// <summary>glfwFocusWindow: brings the window to the front and gives it the keyboard focus.</summary>
    private void Focus()
    {
        BringWindowToTop(_hwnd);
        SetForegroundWindow(_hwnd);
        SetFocus(_hwnd);
    }

    /// <summary>glfwSetWindowPos, which moves the client area's corner. Ignored while fullscreen.</summary>
    private void SetWindowPosition(Int2 position)
    {
        if (_monitor != 0) return;
        RECT rect = new() { Left = position.X, Top = position.Y, Right = position.X, Bottom = position.Y };
        AdjustForFrame(&rect);
        SetWindowPos(_hwnd, 0, rect.Left, rect.Top, 0, 0, SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOSIZE);
    }

    /// <summary>glfwSetWindowSize, which sizes the client area, or refits a fullscreen window to its monitor.</summary>
    private void SetWindowSize(Int2 size)
    {
        if (_monitor != 0)
        {
            AcquireMonitor();
            FitToMonitor();
            return;
        }

        RECT rect = new() { Right = size.X, Bottom = size.Y };
        AdjustForFrame(&rect);
        SetWindowPos(_hwnd, HWND_TOP, 0, 0, rect.Right - rect.Left, rect.Bottom - rect.Top,
            SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOMOVE | SWP_NOZORDER);
    }

    /// <summary>Silk.NET's WindowState setter, over GLFW's iconify, restore, maximize and set-monitor calls.</summary>
    private void SetWindowStateCore(WindowState value)
    {
        // Whether the window is fullscreen comes from its monitor rather than the cached state, which says
        // Minimized for a minimized fullscreen window.
        bool fullscreen = _monitor != 0;
        bool iconic = IsIconic(_hwnd);

        if (!fullscreen)
        {
            WINDOWPLACEMENT placement = GetPlacement();
            if (iconic)
            {
                // A minimized window's own position and size are its icon's, so the rect it restores to is kept.
                RECT rect = placement.RcNormalPosition;
                Int2 offset = GetWorkspaceOffset(rect);
                RECT frame = default;
                AdjustForFrame(&frame);
                int left = rect.Left + offset.X - frame.Left, top = rect.Top + offset.Y - frame.Top;
                int right = rect.Right + offset.X - frame.Right, bottom = rect.Bottom + offset.Y - frame.Bottom;
                _nonFullscreenPosition = new Int2(left, top);
                _nonFullscreenSize = new Int2(right - left, bottom - top);
            }
            else
            {
                _nonFullscreenPosition = Position;
                _nonFullscreenSize = Size;
            }

            // A maximized window's size is the monitor's, so its restored rect is kept to go back to.
            bool maximized = iconic ? (placement.Flags & WPF_RESTORETOMAXIMIZED) != 0 : IsZoomed(_hwnd);
            _maximizedBeforeFullscreen = value == WindowState.Fullscreen && maximized;
            if (_maximizedBeforeFullscreen)
                _placementBeforeFullscreen = placement;
        }
        else if (value != WindowState.Fullscreen)
        {
            if (value == WindowState.Maximized && !iconic)
            {
                LeaveFullscreenMaximized();
                return;
            }

            SetWindowMonitor(0, _nonFullscreenPosition.X, _nonFullscreenPosition.Y, _nonFullscreenSize.X, _nonFullscreenSize.Y);

            if (_maximizedBeforeFullscreen)
            {
                // Back to maximized, or to the size it had before it was maximized. Minimized, it is maximized
                // again when it is restored.
                _maximizedBeforeFullscreen = false;
                WINDOWPLACEMENT wp = _placementBeforeFullscreen;
                wp.Flags &= ~WPF_RESTORETOMAXIMIZED;
                switch (value)
                {
                    case WindowState.Maximized:
                        wp.ShowCmd = SW_MAXIMIZE;
                        break;
                    case WindowState.Minimized:
                        wp.ShowCmd = SW_MINIMIZE;
                        wp.Flags |= WPF_RESTORETOMAXIMIZED;
                        break;
                    default:
                        wp.ShowCmd = SW_SHOWNORMAL;
                        break;
                }
                SetWindowPlacement(_hwnd, &wp);
                return;
            }
        }

        switch (value)
        {
            case WindowState.Normal:
                ShowWindow(_hwnd, SW_RESTORE);
                break;
            case WindowState.Minimized:
                ShowWindow(_hwnd, SW_MINIMIZE);
                break;
            case WindowState.Maximized:
                if (_monitor != 0) break;
                if (IsWindowVisible(_hwnd)) ShowWindow(_hwnd, SW_MAXIMIZE);
                else MaximizeWindowManually();
                break;
            case WindowState.Fullscreen:
                // Fullscreen on the monitor the window overlaps most (for a minimized window, the one it was on
                // before), at the monitor's current video mode, so the display mode never changes.
                nint monitor = MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST);
                if (iconic)
                {
                    // A window minimized from maximized would be maximized again as it is restored below
                    WINDOWPLACEMENT wp = GetPlacement();
                    wp.Flags &= ~WPF_RESTORETOMAXIMIZED;
                    wp.ShowCmd = SW_SHOWMINNOACTIVE;
                    SetWindowPlacement(_hwnd, &wp);
                }

                GetVideoMode(monitor, out int width, out int height, out _);
                SetWindowMonitor(monitor, 0, 0, width, height);

                // A minimized window is shown, and HandleSize fits it to the monitor as it is restored.
                if (iconic)
                    ShowWindow(_hwnd, SW_RESTORE);
                break;
        }
    }

    /// <summary>
    /// Takes a fullscreen window straight to maximized. Going through the windowed rect and then ShowWindow would
    /// make Windows play its maximize animation, growing the window from the windowed rect.
    /// </summary>
    private void LeaveFullscreenMaximized()
    {
        ReleaseMonitor();
        _monitor = 0;

        uint style = (uint)GetWindowLongW(_hwnd, GWL_STYLE);
        style &= ~(WS_OVERLAPPEDWINDOW | WS_POPUP);
        style |= GetWindowStyle();
        SetWindowLongW(_hwnd, GWL_STYLE, (int)style);

        // The rect it restores to: the one it had before it was maximized, or the windowed rect it had before
        // fullscreen, in workspace coordinates.
        RECT normal;
        if (_maximizedBeforeFullscreen)
        {
            normal = _placementBeforeFullscreen.RcNormalPosition;
            _maximizedBeforeFullscreen = false;
        }
        else
        {
            Int2 pos = _nonFullscreenPosition, size = _nonFullscreenSize;
            normal = new RECT { Left = pos.X, Top = pos.Y, Right = pos.X + size.X, Bottom = pos.Y + size.Y };
            AdjustForFrame(&normal);
            Int2 offset = GetWorkspaceOffset(normal);
            normal.Left -= offset.X;
            normal.Top -= offset.Y;
            normal.Right -= offset.X;
            normal.Bottom -= offset.Y;
        }

        MaximizeWindowManually(leaveTopmost: true);

        // Already maximized, so SW_SHOWNA keeps it so and only the restored rect changes
        WINDOWPLACEMENT wp = GetPlacement();
        wp.RcNormalPosition = normal;
        wp.Flags &= ~WPF_RESTORETOMAXIMIZED;
        wp.ShowCmd = SW_SHOWNA;
        SetWindowPlacement(_hwnd, &wp);
    }

    /// <summary>The window's placement: its show state, and the rect it restores to in workspace coordinates.</summary>
    private WINDOWPLACEMENT GetPlacement()
    {
        WINDOWPLACEMENT wp = default;
        wp.Length = (uint)sizeof(WINDOWPLACEMENT);
        GetWindowPlacement(_hwnd, &wp);
        return wp;
    }

    /// <summary>
    /// How far the workspace coordinates of <see cref="WINDOWPLACEMENT"/> are from screen coordinates, on the monitor
    /// nearest the given rect: workspace coordinates start at the corner of the monitor's work area.
    /// </summary>
    private static Int2 GetWorkspaceOffset(RECT rect)
    {
        MONITORINFOEXW mi = GetMonitorInfo(MonitorFromRect(&rect, MONITOR_DEFAULTTONEAREST));
        return new Int2(mi.RcWork.Left - mi.RcMonitor.Left, mi.RcWork.Top - mi.RcMonitor.Top);
    }

    /// <summary>
    /// GLFW's maximizeWindowManually, for maximizing a hidden window, or a fullscreen one without the animation.
    /// With <paramref name="leaveTopmost"/>, the window also stops being topmost.
    /// </summary>
    private void MaximizeWindowManually(bool leaveTopmost = false)
    {
        MONITORINFOEXW mi = GetMonitorInfo(MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST));
        RECT rect = mi.RcWork;

        uint style = (uint)GetWindowLongW(_hwnd, GWL_STYLE);
        style |= WS_MAXIMIZE;
        SetWindowLongW(_hwnd, GWL_STYLE, (int)style);

        if (_decorated)
        {
            uint exStyle = (uint)GetWindowLongW(_hwnd, GWL_EXSTYLE);
            uint dpi = GetDpiForWindow(_hwnd);
            AdjustWindowRectExForDpi(&rect, style, false, exStyle, dpi);
            int caption = GetSystemMetricsForDpi(SM_CYCAPTION, dpi);
            rect.Top += caption;
            rect.Bottom += caption;
            rect.Bottom = Math.Min(rect.Bottom, mi.RcWork.Bottom);
        }

        SetWindowPos(_hwnd, leaveTopmost ? HWND_NOTOPMOST : HWND_TOP, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
            SWP_NOACTIVATE | SWP_FRAMECHANGED | (leaveTopmost ? SWP_NOCOPYBITS : SWP_NOZORDER));
    }

    /// <summary>GLFW's _glfwSetWindowMonitorWin32: makes the window fullscreen on a monitor, or windowed at a rect.</summary>
    private void SetWindowMonitor(nint monitor, int x, int y, int width, int height)
    {
        if (_monitor == monitor)
        {
            if (monitor != 0)
            {
                AcquireMonitor();
                FitToMonitor();
            }
            else
            {
                RECT rect = new() { Left = x, Top = y, Right = x + width, Bottom = y + height };
                AdjustForFrame(&rect);
                SetWindowPos(_hwnd, HWND_TOP, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
                    SWP_NOCOPYBITS | SWP_NOACTIVATE | SWP_NOZORDER);
            }
            return;
        }

        if (_monitor != 0)
            ReleaseMonitor();

        _monitor = monitor;

        if (_monitor != 0)
        {
            uint flags = SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOCOPYBITS;

            // A maximized window stops being maximized, or it would still report itself as maximized
            uint maximizedStyle = (uint)GetWindowLongW(_hwnd, GWL_STYLE);
            if ((maximizedStyle & WS_MAXIMIZE) != 0)
            {
                SetWindowLongW(_hwnd, GWL_STYLE, (int)(maximizedStyle & ~WS_MAXIMIZE));
                flags |= SWP_FRAMECHANGED;
            }

            if (_decorated)
            {
                uint style = (uint)GetWindowLongW(_hwnd, GWL_STYLE);
                style &= ~WS_OVERLAPPEDWINDOW;
                style |= GetWindowStyle();
                SetWindowLongW(_hwnd, GWL_STYLE, (int)style);
                flags |= SWP_FRAMECHANGED;
            }

            AcquireMonitor();

            MONITORINFOEXW mi = GetMonitorInfo(_monitor);
            SetWindowPos(_hwnd, HWND_TOPMOST, mi.RcMonitor.Left, mi.RcMonitor.Top,
                mi.RcMonitor.Right - mi.RcMonitor.Left, mi.RcMonitor.Bottom - mi.RcMonitor.Top, flags);
        }
        else
        {
            // The windowed style is rebuilt whether or not the window is decorated, as the border may have been
            // changed while it was fullscreen. (GLFW only does this for a decorated window, so a window made
            // undecorated while fullscreen came back without its system menu and minimize box.)
            uint style = (uint)GetWindowLongW(_hwnd, GWL_STYLE);
            style &= ~(WS_OVERLAPPEDWINDOW | WS_POPUP);
            style |= GetWindowStyle();
            SetWindowLongW(_hwnd, GWL_STYLE, (int)style);
            uint flags = SWP_NOACTIVATE | SWP_NOCOPYBITS | SWP_FRAMECHANGED;

            RECT rect = new() { Left = x, Top = y, Right = x + width, Bottom = y + height };
            AdjustForFrame(&rect);

            if (IsIconic(_hwnd))
            {
                // A minimized window restores to its placement's rect, not to where SetWindowPos would move it
                SetWindowPos(_hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, flags | SWP_NOMOVE | SWP_NOSIZE);
                SetRestoredRect(rect);
            }
            else
            {
                SetWindowPos(_hwnd, HWND_NOTOPMOST, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, flags);
            }
        }
    }

    /// <summary>Sets the window rect, in screen coordinates, that a minimized window restores to.</summary>
    private void SetRestoredRect(RECT rect)
    {
        Int2 offset = GetWorkspaceOffset(rect);
        WINDOWPLACEMENT wp = GetPlacement();
        wp.RcNormalPosition = new RECT
        {
            Left = rect.Left - offset.X,
            Top = rect.Top - offset.Y,
            Right = rect.Right - offset.X,
            Bottom = rect.Bottom - offset.Y,
        };
        wp.Flags &= ~WPF_RESTORETOMAXIMIZED;
        wp.ShowCmd = SW_SHOWMINNOACTIVE;
        SetWindowPlacement(_hwnd, &wp);
    }

    /// <summary>
    /// Makes a fullscreen window topmost, or not. A window that stops being topmost goes just behind the
    /// foreground window, which is above it.
    /// </summary>
    private void SetTopmost(bool topmost)
    {
        nint insertAfter = HWND_TOPMOST;
        if (!topmost)
        {
            // Placing a topmost window behind a window that is not topmost takes away its topmost status
            nint foreground = GetForegroundWindow();
            insertAfter = foreground != 0 && foreground != _hwnd ? foreground : HWND_NOTOPMOST;
        }

        SetWindowPos(_hwnd, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>Fits a fullscreen window to its monitor.</summary>
    private void FitToMonitor()
    {
        MONITORINFOEXW mi = GetMonitorInfo(_monitor);
        SetWindowPos(_hwnd, HWND_TOPMOST, mi.RcMonitor.Left, mi.RcMonitor.Top,
            mi.RcMonitor.Right - mi.RcMonitor.Left, mi.RcMonitor.Bottom - mi.RcMonitor.Top,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOCOPYBITS);
    }

    /// <summary>GLFW's acquireMonitor: keeps the display on while a window is fullscreen.</summary>
    private void AcquireMonitor()
    {
        if (s_acquiredMonitorCount == 0)
        {
            SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED);
        }

        if (!_monitorAcquired)
        {
            s_acquiredMonitorCount++;
            _monitorAcquired = true;
        }
    }

    private bool _monitorAcquired;

    /// <summary>GLFW's releaseMonitor: lets the display sleep again once no window is fullscreen.</summary>
    private void ReleaseMonitor()
    {
        if (!_monitorAcquired) return;
        _monitorAcquired = false;

        s_acquiredMonitorCount--;
        if (s_acquiredMonitorCount == 0)
        {
            SetThreadExecutionState(ES_CONTINUOUS);
        }
    }

    // ---------------------------------------------------------------- monitors

    /// <summary>The monitor's bounds, work area and device name.</summary>
    private static MONITORINFOEXW GetMonitorInfo(nint monitor)
    {
        MONITORINFOEXW info = default;
        info.CbSize = (uint)sizeof(MONITORINFOEXW);
        GetMonitorInfoW(monitor, &info);
        return info;
    }

    /// <summary>The monitor's current display mode.</summary>
    private static void GetVideoMode(nint monitor, out int width, out int height, out int refreshRate)
    {
        MONITORINFOEXW info = GetMonitorInfo(monitor);
        DEVMODEW mode = default;
        mode.DmSize = (ushort)sizeof(DEVMODEW);
        if (EnumDisplaySettingsW(info.SzDevice, ENUM_CURRENT_SETTINGS, &mode))
        {
            width = (int)mode.DmPelsWidth;
            height = (int)mode.DmPelsHeight;
            refreshRate = (int)mode.DmDisplayFrequency;
        }
        else
        {
            width = info.RcMonitor.Right - info.RcMonitor.Left;
            height = info.RcMonitor.Bottom - info.RcMonitor.Top;
            refreshRate = 0;
        }
    }

    /// <summary>The DPI of a monitor, or the default DPI if it can not be read.</summary>
    private static uint GetMonitorDpi(nint monitor)
    {
        uint xdpi, ydpi;
        if (monitor == 0 || GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &xdpi, &ydpi) != 0)
            return USER_DEFAULT_SCREEN_DPI;
        return xdpi;
    }

    /// <summary>
    /// GLFW's _glfwGetHMONITORContentScaleWin32, except that it gives 1 rather than 0 when the DPI can not be read,
    /// so callers can divide by it.
    /// </summary>
    private static float GetMonitorContentScale(nint monitor)
    {
        uint xdpi, ydpi;
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 3))
        {
            if (monitor == 0 || GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &xdpi, &ydpi) != 0)
                return 1f;
        }
        else
        {
            nint dc = GetDC(0);
            xdpi = (uint)GetDeviceCaps(dc, LOGPIXELSX);
            ReleaseDC(0, dc);
        }

        return xdpi / (float)USER_DEFAULT_SCREEN_DPI;
    }

    // ---------------------------------------------------------------- icons

    /// <summary>The image whose area is closest to the given size.</summary>
    private static WindowIcon ChooseImage(ReadOnlySpan<WindowIcon> images, int width, int height)
    {
        int leastDiff = int.MaxValue;
        WindowIcon closest = images[0];
        foreach (WindowIcon image in images)
        {
            int diff = Math.Abs(image.Width * image.Height - width * height);
            if (diff < leastDiff)
            {
                closest = image;
                leastDiff = diff;
            }
        }
        return closest;
    }

    /// <summary>GLFW's createIcon: an icon or cursor from straight-alpha RGBA pixels.</summary>
    internal static nint CreateIcon(WindowIcon image, int xHot, int yHot, bool icon)
    {
        BITMAPV5HEADER bi = default;
        bi.BV5Size = (uint)sizeof(BITMAPV5HEADER);
        bi.BV5Width = image.Width;
        bi.BV5Height = -image.Height;
        bi.BV5Planes = 1;
        bi.BV5BitCount = 32;
        bi.BV5Compression = BI_BITFIELDS;
        bi.BV5RedMask = 0x00ff0000;
        bi.BV5GreenMask = 0x0000ff00;
        bi.BV5BlueMask = 0x000000ff;
        bi.BV5AlphaMask = 0xff000000;

        byte* target;
        nint dc = GetDC(0);
        nint color = CreateDIBSection(dc, &bi, DIB_RGB_COLORS, (void**)&target, 0, 0);
        ReleaseDC(0, dc);
        if (color == 0) return 0;

        nint mask = CreateBitmap(image.Width, image.Height, 1, 1, null);
        if (mask == 0)
        {
            DeleteObject(color);
            return 0;
        }

        ReadOnlySpan<byte> source = image.Pixels.Span;
        int count = Math.Min(image.Width * image.Height, source.Length / 4);
        for (int i = 0; i < count; i++)
        {
            target[i * 4 + 0] = source[i * 4 + 2];
            target[i * 4 + 1] = source[i * 4 + 1];
            target[i * 4 + 2] = source[i * 4 + 0];
            target[i * 4 + 3] = source[i * 4 + 3];
        }

        ICONINFO ii = new()
        {
            FIcon = icon ? 1 : 0,
            XHotspot = (uint)xHot,
            YHotspot = (uint)yHot,
            HbmMask = mask,
            HbmColor = color,
        };
        nint handle = CreateIconIndirect(&ii);

        DeleteObject(color);
        DeleteObject(mask);
        return handle;
    }

    // ---------------------------------------------------------------- cursor

    /// <summary>Shows the window's cursor, or hides it, according to the cursor mode.</summary>
    internal void UpdateCursorImage()
    {
        if (CursorModeValue == CursorMode.Normal)
            SetCursor(CursorHandle != 0 ? CursorHandle : LoadCursorW(0, IDC_ARROW));
        else
            SetCursor(s_blankCursor);
    }

    /// <summary>Clips the cursor to the client area.</summary>
    private void CaptureCursor()
    {
        RECT clipRect;
        GetClientRect(_hwnd, &clipRect);
        ClientToScreen(_hwnd, (POINT*)&clipRect.Left);
        ClientToScreen(_hwnd, (POINT*)&clipRect.Right);
        ClipCursor(&clipRect);
        _cursorCaptured = true;
    }

    /// <summary>Removes the cursor clip.</summary>
    private void ReleaseCursor()
    {
        ClipCursor(null);
        _cursorCaptured = false;
    }

    /// <summary>Applies disabled cursor mode to the focused window.</summary>
    private void DisableCursor()
    {
        _disabledCursorActive = true;
        GetCursorPosition(out _restoreCursorX, out _restoreCursorY);
        UpdateCursorImage();
        CenterCursorInContentArea();
        CaptureCursor();
        EnableRawMouseMotion();
    }

    /// <summary>Leaves disabled cursor mode, putting the cursor back where it was.</summary>
    private void EnableCursor()
    {
        _disabledCursorActive = false;
        DisableRawMouseMotion();
        ReleaseCursor();
        SetCursorPosition(_restoreCursorX, _restoreCursorY);
        UpdateCursorImage();
    }

    /// <summary>
    /// Registers for raw mouse input, so a disabled cursor moves by the mouse's own motion rather than the
    /// accelerated cursor's, as GLFW does with GLFW_RAW_MOUSE_MOTION.
    /// </summary>
    private void EnableRawMouseMotion()
    {
        if (_rawMouseMotion) return;
        RAWINPUTDEVICE device = new() { UsagePage = HID_USAGE_PAGE_GENERIC, Usage = HID_USAGE_GENERIC_MOUSE, Target = _hwnd };
        _rawMouseMotion = RegisterRawInputDevices(&device, 1, (uint)sizeof(RAWINPUTDEVICE));
        if (!_rawMouseMotion)
            Debug.LogWarning("Registering for raw input failed.");
    }

    /// <summary>Stops the raw mouse input that <see cref="EnableRawMouseMotion"/> asked for.</summary>
    private void DisableRawMouseMotion()
    {
        if (!_rawMouseMotion) return;
        RAWINPUTDEVICE device = new() { UsagePage = HID_USAGE_PAGE_GENERIC, Usage = HID_USAGE_GENERIC_MOUSE, Flags = RIDEV_REMOVE };
        RegisterRawInputDevices(&device, 1, (uint)sizeof(RAWINPUTDEVICE));
        _rawMouseMotion = false;
    }

    /// <summary>Whether the cursor is over the client area of this window.</summary>
    internal bool CursorInContentArea()
    {
        POINT pos;
        if (!GetCursorPos(&pos)) return false;
        if (WindowFromPoint(pos) != _hwnd) return false;

        RECT area;
        GetClientRect(_hwnd, &area);
        ClientToScreen(_hwnd, (POINT*)&area.Left);
        ClientToScreen(_hwnd, (POINT*)&area.Right);
        return PtInRect(&area, pos);
    }

    /// <summary>Moves the cursor to the middle of the client area.</summary>
    private void CenterCursorInContentArea()
    {
        Int2 size = GetClientSize();
        SetCursorPosition(size.X / 2.0, size.Y / 2.0);
    }

    /// <summary>The system cursor position relative to the client area.</summary>
    internal void GetCursorPosition(out double x, out double y)
    {
        x = y = 0;
        POINT pos;
        if (GetCursorPos(&pos))
        {
            ScreenToClient(_hwnd, &pos);
            x = pos.X;
            y = pos.Y;
        }
    }

    /// <summary>Moves the system cursor to a position relative to the client area.</summary>
    internal void SetCursorPosition(double x, double y)
    {
        POINT pos = new() { X = (int)x, Y = (int)y };
        _lastCursorX = pos.X;
        _lastCursorY = pos.Y;
        ClientToScreen(_hwnd, &pos);
        SetCursorPos(pos.X, pos.Y);
    }

    /// <summary>Whether this window is the active window.</summary>
    internal bool IsFocused => GetActiveWindow() == _hwnd;

    /// <summary>GLFW's _glfwSetCursorModeWin32, after glfwSetInputMode has stored the mode.</summary>
    internal void ApplyCursorMode(CursorMode mode)
    {
        if (IsFocused)
        {
            if (mode == CursorMode.Disabled)
            {
                GetCursorPosition(out _restoreCursorX, out _restoreCursorY);
                CenterCursorInContentArea();
            }

            if (mode == CursorMode.Disabled)
                CaptureCursor();
            else
                ReleaseCursor();

            if (mode == CursorMode.Disabled)
            {
                _disabledCursorActive = true;
                EnableRawMouseMotion();
            }
            else if (_disabledCursorActive)
            {
                _disabledCursorActive = false;
                DisableRawMouseMotion();
                SetCursorPosition(_restoreCursorX, _restoreCursorY);
            }
        }

        if (CursorInContentArea())
            UpdateCursorImage();
    }

    // ---------------------------------------------------------------- input events

    /// <summary>GLFW's _glfwInputKey, for the key state glfwGetKey reads.</summary>
    private void InputKey(KeyCode key, bool pressed)
    {
        int index = (int)key;
        if (index < 0 || index > Win32Keys.Last) return;
        Keys[index] = pressed;
    }

    /// <summary>Releases a modifier key that is down in GLFW's state but up in the system's.</summary>
    private void ReleaseIfUp(int vk, KeyCode key)
    {
        if ((GetKeyState(vk) & 0x8000) != 0) return;
        if (!Keys[(int)key]) return;
        InputKey(key, false);
    }

    /// <summary>GLFW's _glfwInputChar, which drops control characters, raised as UTF-16 characters.</summary>
    private void InputChar(uint codepoint, bool plain)
    {
        if (codepoint < 32 || (codepoint > 126 && codepoint < 160)) return;
        if (!plain || _input == null) return;

        if (codepoint >= 0x10000)
        {
            codepoint -= 0x10000;
            _input.RaiseKeyChar((char)(0xD800 + (codepoint >> 10)));
            _input.RaiseKeyChar((char)(0xDC00 + (codepoint & 0x3FF)));
        }
        else
        {
            _input.RaiseKeyChar((char)codepoint);
        }
    }

    /// <summary>GLFW's _glfwInputCursorPos.</summary>
    private void InputCursorPos(double x, double y)
    {
        VirtualCursorX = x;
        VirtualCursorY = y;
    }

    /// <summary>GLFW's _glfwInputWindowFocus, which releases every key and button when focus is lost.</summary>
    private void InputFocus(bool focused)
    {
        if (_eventsEnabled) FocusChanged?.Invoke(focused);

        if (!focused)
        {
            Array.Clear(Keys);
            Array.Clear(MouseButtons);
        }
    }

    /// <summary>GLFW's _glfwInputWindowCloseRequest, which Silk.NET answers by raising Closing.</summary>
    private void InputCloseRequest()
    {
        _shouldClose = true;
        if (_eventsEnabled) Closing?.Invoke();
    }

    /// <summary>Silk.NET's iconify and maximize callbacks, which work out the new state and report it.</summary>
    private void InputStateChange()
    {
        if (!_eventsEnabled) return;
        WindowState state = IsIconic(_hwnd) ? WindowState.Minimized
            : IsZoomed(_hwnd) ? WindowState.Maximized
            : _monitor != 0 ? WindowState.Fullscreen
            : WindowState.Normal;
        _cachedState = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>Whether any mouse button is held down.</summary>
    private static bool AnyMouseButtonDown(bool[] buttons)
    {
        foreach (bool down in buttons)
            if (down) return true;
        return false;
    }

    /// <summary>Rethrows an exception that an event handler threw while a message was being handled.</summary>
    private void ThrowPendingException()
    {
        ExceptionDispatchInfo? pending = _pendingException;
        _pendingException = null;
        pending?.Throw();
    }

    // ---------------------------------------------------------------- window procedure

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (!s_windows.TryGetValue(hwnd, out Win32Window? window))
            return DefWindowProcW(hwnd, msg, wParam, lParam);

        try
        {
            if (window.HandleMessage(msg, wParam, lParam, out nint result))
                return result;
        }
        catch (Exception e)
        {
            // An exception can not unwind through the native frames of the message loop, so it is rethrown once
            // control is back in managed code.
            window._pendingException ??= ExceptionDispatchInfo.Capture(e);
            return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    /// <summary>GLFW's windowProc. Returns <c>true</c> with a result when the message is handled.</summary>
    private bool HandleMessage(uint msg, nint wParam, nint lParam, out nint result)
    {
        result = 0;

        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                // GLFW: postpone cursor disabling when the window was activated by clicking a caption button
                if (HiWord(lParam) == WM_LBUTTONDOWN && LoWord(lParam) != HTCLIENT)
                    _frameAction = true;
                break;

            case WM_CAPTURECHANGED:
                // GLFW: disable the cursor once the caption button action has been completed or cancelled
                if (lParam == 0 && _frameAction)
                {
                    if (CursorModeValue == CursorMode.Disabled)
                        DisableCursor();
                    _frameAction = false;
                }
                break;

            case WM_SETFOCUS:
                if (_monitor != 0)
                    SetTopmost(true);
                InputFocus(true);
                // GLFW: do not disable the cursor while the user is interacting with a caption button
                if (_frameAction)
                    break;
                if (CursorModeValue == CursorMode.Disabled)
                    DisableCursor();
                return true;

            case WM_KILLFOCUS:
                if (CursorModeValue == CursorMode.Disabled)
                    EnableCursor();
                // A fullscreen window stays where it is when it loses focus, rather than minimizing as GLFW's
                // GLFW_AUTO_ICONIFY does, but it stops being topmost so the window that took focus can be seen.
                if (_monitor != 0)
                    SetTopmost(false);
                InputFocus(false);
                return true;

            case WM_SYSCOMMAND:
                switch ((int)wParam & 0xfff0)
                {
                    case SC_SCREENSAVE:
                    case SC_MONITORPOWER:
                        // Fullscreen, so no screen saver or screen blanking
                        if (_monitor != 0)
                            return true;
                        break;

                    case SC_KEYMENU:
                        // Alt does not open the window menu.
                        return true;
                }
                break;

            case WM_CLOSE:
                InputCloseRequest();
                return true;

            case WM_CHAR:
            case WM_SYSCHAR:
            {
                int unit = (int)wParam;
                if (unit >= 0xD800 && unit <= 0xDBFF)
                {
                    _highSurrogate = (char)unit;
                }
                else
                {
                    uint codepoint = 0;
                    if (unit >= 0xDC00 && unit <= 0xDFFF)
                    {
                        if (_highSurrogate != 0)
                            codepoint = (uint)(((_highSurrogate - 0xD800) << 10) + (unit - 0xDC00) + 0x10000);
                    }
                    else
                    {
                        codepoint = (ushort)unit;
                    }

                    _highSurrogate = '\0';
                    InputChar(codepoint, msg != WM_SYSCHAR);
                }
                return true;
            }

            case WM_UNICHAR:
                // WM_UNICHAR is not sent by Windows, but by some third-party input method engines. Returning TRUE
                // for UNICODE_NOCHAR announces support for it.
                if (wParam == UNICODE_NOCHAR)
                {
                    result = 1;
                    return true;
                }
                InputChar((uint)wParam, true);
                return true;

            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
            case WM_KEYUP:
            case WM_SYSKEYUP:
                HandleKey(wParam, lParam);
                break;

            case WM_LBUTTONDOWN:
            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
            case WM_XBUTTONDOWN:
            case WM_LBUTTONUP:
            case WM_RBUTTONUP:
            case WM_MBUTTONUP:
            case WM_XBUTTONUP:
            {
                int button = msg switch
                {
                    WM_LBUTTONDOWN or WM_LBUTTONUP => 0,
                    WM_RBUTTONDOWN or WM_RBUTTONUP => 1,
                    WM_MBUTTONDOWN or WM_MBUTTONUP => 2,
                    _ => HiWord(wParam) == XBUTTON1 ? 3 : 4,
                };
                bool pressed = msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN;

                if (!AnyMouseButtonDown(MouseButtons))
                    SetCapture(_hwnd);

                MouseButtons[button] = pressed;

                if (!AnyMouseButtonDown(MouseButtons))
                    ReleaseCapture();

                if (msg is WM_XBUTTONDOWN or WM_XBUTTONUP)
                    result = 1;
                return true;
            }

            case WM_MOUSEMOVE:
            {
                int x = GetXLParam(lParam);
                int y = GetYLParam(lParam);

                if (!_cursorTracked)
                {
                    TRACKMOUSEEVENT tme = new() { CbSize = (uint)sizeof(TRACKMOUSEEVENT), DwFlags = TME_LEAVE, HwndTrack = _hwnd };
                    TrackMouseEvent(&tme);
                    _cursorTracked = true;
                }

                if (CursorModeValue == CursorMode.Disabled)
                {
                    int dx = x - _lastCursorX;
                    int dy = y - _lastCursorY;

                    if (!_disabledCursorActive || _rawMouseMotion)
                        break;

                    InputCursorPos(VirtualCursorX + dx, VirtualCursorY + dy);
                }
                else
                {
                    InputCursorPos(x, y);
                }

                _lastCursorX = x;
                _lastCursorY = y;
                return true;
            }

            case WM_MOUSELEAVE:
                _cursorTracked = false;
                return true;

            case WM_INPUT:
                if (_disabledCursorActive && _rawMouseMotion)
                    HandleRawInput(lParam);
                break; // DefWindowProc frees the input

            case WM_MOUSEWHEEL:
                _input?.InputScroll(0, (short)HiWord(wParam) / (float)WHEEL_DELTA);
                return true;

            case WM_MOUSEHWHEEL:
                // GLFW inverts the X axis for consistency with macOS and X11
                _input?.InputScroll(-((short)HiWord(wParam) / (float)WHEEL_DELTA), 0);
                return true;

            case WM_ENTERSIZEMOVE:
            case WM_ENTERMENULOOP:
                if (_frameAction)
                    break;
                // GLFW: enable the cursor while the user is moving or resizing the window or using the window menu
                if (CursorModeValue == CursorMode.Disabled)
                    EnableCursor();
                break;

            case WM_EXITSIZEMOVE:
            case WM_EXITMENULOOP:
                if (_frameAction)
                    break;
                if (CursorModeValue == CursorMode.Disabled)
                    DisableCursor();
                break;

            case WM_SIZE:
                HandleSize(wParam, lParam);
                return true;

            case WM_MOVE:
                if (_cursorCaptured)
                    CaptureCursor();
                // GET_X_LPARAM rather than LOWORD, which mishandles negative positions
                if (_eventsEnabled)
                    Move?.Invoke(new Int2(GetXLParam(lParam), GetYLParam(lParam)));
                return true;

            case WM_GETMINMAXINFO:
            {
                if (_monitor != 0)
                    break;

                if (!_decorated)
                {
                    // Windows makes a maximized undecorated window cover the whole monitor, not its work area.
                    MINMAXINFO* mmi = (MINMAXINFO*)lParam;
                    MONITORINFOEXW mi = GetMonitorInfo(MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST));
                    mmi->PtMaxPosition.X = mi.RcWork.Left - mi.RcMonitor.Left;
                    mmi->PtMaxPosition.Y = mi.RcWork.Top - mi.RcMonitor.Top;
                    mmi->PtMaxSize.X = mi.RcWork.Right - mi.RcWork.Left;
                    mmi->PtMaxSize.Y = mi.RcWork.Bottom - mi.RcWork.Top;
                }
                return true;
            }

            case WM_NCACTIVATE:
            case WM_NCPAINT:
                // Prevent the title bar from being drawn after restoring a minimized undecorated window
                if (!_decorated)
                {
                    result = 1;
                    return true;
                }
                break;

            case WM_GETDPISCALEDSIZE:
            {
                // Adjust the window size to keep the content area size constant
                RECT source = default, target = default;
                SIZE* size = (SIZE*)lParam;
                AdjustWindowRectExForDpi(&source, GetWindowStyle(), false, GetWindowExStyle(), GetDpiForWindow(_hwnd));
                AdjustWindowRectExForDpi(&target, GetWindowStyle(), false, GetWindowExStyle(), (uint)LoWord(wParam));
                size->Cx += (target.Right - target.Left) - (source.Right - source.Left);
                size->Cy += (target.Bottom - target.Top) - (source.Bottom - source.Top);
                result = 1;
                return true;
            }

            case WM_DPICHANGED:
                // Resize windowed windows to compensate for the non-client area's scaling
                if (_monitor == 0)
                {
                    RECT* suggested = (RECT*)lParam;
                    SetWindowPos(_hwnd, HWND_TOP, suggested->Left, suggested->Top,
                        suggested->Right - suggested->Left, suggested->Bottom - suggested->Top,
                        SWP_NOACTIVATE | SWP_NOZORDER);
                }
                break;

            case WM_SETCURSOR:
                if (LoWord(lParam) == HTCLIENT)
                {
                    UpdateCursorImage();
                    result = 1;
                    return true;
                }
                break;

            case WM_DROPFILES:
                HandleDrop(wParam);
                return true;

            case WM_DEVICECHANGE:
            {
                DEV_BROADCAST_HDR* dbh = (DEV_BROADCAST_HDR*)lParam;
                if (dbh != null && dbh->DbchDeviceType == DBT_DEVTYP_DEVICEINTERFACE)
                {
                    if (wParam == DBT_DEVICEARRIVAL)
                        _input?.XInput.DetectConnections();
                    else if (wParam == DBT_DEVICEREMOVECOMPLETE)
                        _input?.XInput.Poll();
                }
                break;
            }
        }

        return false;
    }

    /// <summary>GLFW's key message handling, with its workarounds for scancodes and modifier keys.</summary>
    private void HandleKey(nint wParam, nint lParam)
    {
        int flags = HiWord(lParam);
        bool pressed = (flags & KF_UP) == 0;
        int vk = (int)wParam;

        int scancode = flags & (KF_EXTENDED | 0xff);
        if (scancode == 0)
        {
            // Some synthetic key messages have a scancode of zero, so map the virtual key back to one
            scancode = (int)MapVirtualKeyW((uint)vk, MAPVK_VK_TO_VSC);
        }

        // Alt+PrtSc has a different scancode than just PrtSc
        if (scancode == 0x54) scancode = 0x137;
        // Ctrl+Pause has a different scancode than just Pause
        if (scancode == 0x146) scancode = 0x45;
        // A CJK IME sets the extended bit for right Shift
        if (scancode == 0x136) scancode = 0x36;

        KeyCode key = Win32Keys.FromScancode(scancode);

        if (vk == VK_CONTROL)
        {
            if ((flags & KF_EXTENDED) != 0)
            {
                key = KeyCode.ControlRight;
            }
            else
            {
                // AltGr sends Left Ctrl followed by Right Alt. Only one event is wanted, so if this is that
                // sequence the Left Ctrl is dropped and the Right Alt reported normally.
                MSG next;
                int time = GetMessageTime();
                if (PeekMessageW(&next, 0, 0, 0, PM_NOREMOVE) &&
                    next.Message is WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP &&
                    next.WParam == VK_MENU && (HiWord(next.LParam) & KF_EXTENDED) != 0 && next.Time == (uint)time)
                {
                    return;
                }

                key = KeyCode.ControlLeft;
            }
        }
        else if (vk == VK_PROCESSKEY)
        {
            // The IME has filtered the key
            return;
        }

        if (!pressed && vk == VK_SHIFT)
        {
            // Release both Shift keys, as when both are pressed the first release does not emit any event
            InputKey(KeyCode.ShiftLeft, false);
            InputKey(KeyCode.ShiftRight, false);
        }
        else if (vk == VK_SNAPSHOT)
        {
            // Key down is not reported for the Print Screen key
            InputKey(key, true);
            InputKey(key, false);
        }
        else
        {
            InputKey(key, pressed);
        }
    }

    /// <summary>GLFW's WM_INPUT handling: moves the disabled cursor by the mouse's raw motion.</summary>
    private void HandleRawInput(nint input)
    {
        const int MaxSize = 256; // a mouse's RAWINPUT is 48 bytes
        uint headerSize = (uint)sizeof(RAWINPUTHEADER);
        uint size = 0;
        GetRawInputData(input, RID_INPUT, null, &size, headerSize);
        if (size < headerSize + sizeof(RAWMOUSE) || size > MaxSize)
            return;

        byte* buffer = stackalloc byte[MaxSize];
        if (GetRawInputData(input, RID_INPUT, buffer, &size, headerSize) == uint.MaxValue)
            return;
        if (((RAWINPUTHEADER*)buffer)->Type != RIM_TYPEMOUSE)
            return;

        RAWMOUSE* mouse = (RAWMOUSE*)(buffer + headerSize);
        int dx, dy;
        if ((mouse->Flags & MOUSE_MOVE_ABSOLUTE) != 0)
        {
            // Remote Desktop, virtual machines and pen tablets report where the cursor is, not how far it moved
            POINT pos = default;
            int width, height;
            if ((mouse->Flags & MOUSE_VIRTUAL_DESKTOP) != 0)
            {
                pos.X = GetSystemMetrics(SM_XVIRTUALSCREEN);
                pos.Y = GetSystemMetrics(SM_YVIRTUALSCREEN);
                width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
                height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            }
            else
            {
                width = GetSystemMetrics(SM_CXSCREEN);
                height = GetSystemMetrics(SM_CYSCREEN);
            }

            pos.X += (int)(mouse->LastX / 65535f * width);
            pos.Y += (int)(mouse->LastY / 65535f * height);
            ScreenToClient(_hwnd, &pos);

            dx = pos.X - _lastCursorX;
            dy = pos.Y - _lastCursorY;
        }
        else
        {
            dx = mouse->LastX;
            dy = mouse->LastY;
        }

        InputCursorPos(VirtualCursorX + dx, VirtualCursorY + dy);
        _lastCursorX += dx;
        _lastCursorY += dy;
    }

    /// <summary>GLFW's WM_SIZE handling: state changes, then the framebuffer and window size.</summary>
    private void HandleSize(nint wParam, nint lParam)
    {
        int width = LoWord(lParam);
        int height = HiWord(lParam);
        bool iconified = wParam == SIZE_MINIMIZED;
        bool maximized = wParam == SIZE_MAXIMIZED || (_maximized && wParam != SIZE_RESTORED);

        if (_cursorCaptured)
            CaptureCursor();

        if (_iconified != iconified)
            InputStateChange();

        if (_maximized != maximized)
            InputStateChange();

        if (width != _width || height != _height)
        {
            _width = width;
            _height = height;

            if (_eventsEnabled)
            {
                FramebufferResize?.Invoke(new Int2(width, height));
                _options.Size = new Int2(width, height);
                Resize?.Invoke(new Int2(width, height));
            }
        }

        if (_monitor != 0 && _iconified != iconified)
        {
            if (iconified)
            {
                ReleaseMonitor();
            }
            else
            {
                AcquireMonitor();
                FitToMonitor();
            }
        }

        _iconified = iconified;
        _maximized = maximized;
    }

    /// <summary>GLFW's WM_DROPFILES handling: moves the cursor to the drop point and reports the paths.</summary>
    private void HandleDrop(nint drop)
    {
        uint count = DragQueryFileW(drop, 0xffffffff, null, 0);

        POINT pt;
        DragQueryPoint(drop, &pt);
        InputCursorPos(pt.X, pt.Y);

        string[] paths = new string[count];
        for (uint i = 0; i < count; i++)
        {
            uint length = DragQueryFileW(drop, i, null, 0);
            char[] buffer = new char[length + 1];
            fixed (char* p = buffer)
                DragQueryFileW(drop, i, p, length + 1);
            paths[i] = new string(buffer, 0, (int)length);
        }

        DragFinish(drop);

        // Silk.NET ignores a drop with no paths
        if (count > 0 && _eventsEnabled)
            FileDrop?.Invoke(paths);
    }
}
