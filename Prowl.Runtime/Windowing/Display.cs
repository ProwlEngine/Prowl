// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Threading;

using Prowl.Vector;

using Silk.NET.Maths;

using SdlDisplayMode = Silk.NET.SDL.DisplayMode;
using SdlDisplayOrientation = Silk.NET.SDL.DisplayOrientation;

namespace Prowl.Runtime;

/// <summary>
/// A monitor connected to the computer. Its properties are read from the system each time, so they follow changes
/// such as the user picking a new resolution. Displays can be read before the window is created, so a game can
/// choose a resolution or monitor first, but none are available when running headless.
/// </summary>
/// <remarks>
/// A <see cref="Display"/> refers to a monitor by its position in the system's list of displays, and that list is
/// renumbered when a monitor is connected or removed. After that, a <see cref="Display"/> you kept may refer to a
/// different monitor, or to none (its properties then return empty values). Don't hold on to one for long: get it
/// again from <see cref="Current"/>, <see cref="Primary"/> or <see cref="GetAll"/> when you need it.
/// </remarks>
public sealed class Display
{
    // The one Display for each index, created when first asked for. Only grows, as SDL rarely has more than a few.
    private static readonly List<Display> s_displays = [];

    // Set when SDL reports a display change, until ConfigurationChanged is raised for it. 1 when set.
    private static int s_configurationChangePending;

    private Display(int index) => Index = index;

    /// <summary>
    /// Gets the display's position in the system's list of displays, counting from 0 with the primary display first.
    /// The list is renumbered when a monitor is connected or removed (as indicated by <see cref="ConfigurationChanged"/>),
    /// so the same index may then mean a different monitor.
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// Occurs when a display is connected or removed, turned to a new orientation, or moved on the desktop, which
    /// on some platforms includes switching to a new resolution. Displays may have been renumbered, so get them again
    /// from <see cref="Current"/>, <see cref="Primary"/> or <see cref="GetAll"/>. Raised on the main thread once per
    /// frame at most, and only while the window's main loop runs.
    /// </summary>
    /// <remarks>
    /// SDL doesn't report every change: on some platforms, a new desktop resolution or refresh rate raises no event.
    /// </remarks>
    public static event Action? ConfigurationChanged;

    /// <summary>Notes that SDL reported a display change, to raise <see cref="ConfigurationChanged"/> after the events are processed.</summary>
    internal static void OnSdlDisplayEvent() => Interlocked.Exchange(ref s_configurationChangePending, 1);

    /// <summary>Raises <see cref="ConfigurationChanged"/> if SDL reported a display change since the last call.</summary>
    internal static void RaisePendingConfigurationChanged()
    {
        if (Interlocked.Exchange(ref s_configurationChangePending, 0) != 0)
            ConfigurationChanged?.Invoke();
    }

    /// <summary>Returns the <see cref="Display"/> for an SDL display index, creating it the first time.</summary>
    private static Display FromIndex(int index)
    {
        lock (s_displays)
        {
            while (s_displays.Count <= index)
                s_displays.Add(new Display(s_displays.Count));
            return s_displays[index];
        }
    }

    /// <summary>
    /// Gets the display the main window is on, the one containing the window's centre if it spans several. Null unless
    /// <see cref="Window.IsCreated"/>.
    /// </summary>
    public static unsafe Display? Current
    {
        get
        {
            if (!Window.IsCreated) return null;
            int index = Window.Sdl.GetWindowDisplayIndex(Window.SdlHandle);
            return index < 0 ? null : FromIndex(index);
        }
    }

    /// <summary>
    /// Gets the primary display, the one the desktop's taskbar or menu bar is on by default. Null when running
    /// headless or if no display can be found.
    /// </summary>
    public static Display? Primary => Window.TryGetSdl()?.GetNumVideoDisplays() > 0 ? FromIndex(0) : null;

    /// <summary>Returns every display connected to the computer, the primary display first.</summary>
    /// <returns>The connected displays, or none when running headless or if they can't be read.</returns>
    public static IReadOnlyList<Display> GetAll()
    {
        if (Window.TryGetSdl() is not { } sdl) return [];

        int count = Math.Max(sdl.GetNumVideoDisplays(), 0);
        var displays = new Display[count];
        for (int i = 0; i < count; i++)
            displays[i] = FromIndex(i);
        return displays;
    }

    /// <summary>Gets the display's name, such as the monitor's model, or an empty string if the platform doesn't give one.</summary>
    public string Name => Window.Sdl.GetDisplayNameS(Index) ?? string.Empty;

    /// <summary>Gets which way the display is turned, or <see cref="DisplayOrientation.Unknown"/> if the platform doesn't report it.</summary>
    public DisplayOrientation Orientation => Window.Sdl.GetDisplayOrientation(Index) switch
    {
        SdlDisplayOrientation.Landscape => DisplayOrientation.Landscape,
        SdlDisplayOrientation.LandscapeFlipped => DisplayOrientation.LandscapeFlipped,
        SdlDisplayOrientation.Portrait => DisplayOrientation.Portrait,
        SdlDisplayOrientation.PortraitFlipped => DisplayOrientation.PortraitFlipped,
        _ => DisplayOrientation.Unknown
    };

    /// <summary>
    /// Gets the resolution and refresh rate the display is running at now. This differs from
    /// <see cref="DesktopMode"/> while a window in exclusive fullscreen has switched the display to another mode.
    /// </summary>
    public unsafe DisplayMode CurrentMode
    {
        get
        {
            SdlDisplayMode mode;
            return Window.Sdl.GetCurrentDisplayMode(Index, &mode) == 0 ? ToDisplayMode(mode) : default;
        }
    }

    /// <summary>
    /// Gets the resolution and refresh rate the desktop uses on this display, which exclusive fullscreen returns to.
    /// </summary>
    public unsafe DisplayMode DesktopMode
    {
        get
        {
            SdlDisplayMode mode;
            return Window.Sdl.GetDesktopDisplayMode(Index, &mode) == 0 ? ToDisplayMode(mode) : default;
        }
    }

    /// <summary>
    /// Gets the area the display covers on the desktop, in screen coordinates: the space <see cref="Window.Position"/>
    /// and <see cref="Window.Size"/> use, shared by all displays.
    /// </summary>
    /// <remarks>
    /// The origin is the top-left corner of the primary display, and y increases downwards. Other displays sit where
    /// the user arranged them, so a display to the left of or above the primary one has negative coordinates. Some
    /// platforms use physical pixels for these coordinates, others use logical pixels that scale with DPI.
    /// </remarks>
    public unsafe IntRect Bounds
    {
        get
        {
            Rectangle<int> rect;
            return Window.Sdl.GetDisplayBounds(Index, &rect) == 0 ? ToIntRect(rect) : default;
        }
    }

    /// <summary>
    /// Gets the part of <see cref="Bounds"/> that windows can use, leaving out areas such as the taskbar, the macOS menu
    /// bar and Dock, or desktop panels on Linux. It is in the same screen coordinates as <see cref="Bounds"/>, so its
    /// corner is only the display's corner when nothing is docked at the top-left.
    /// </summary>
    public unsafe IntRect UsableBounds
    {
        get
        {
            Rectangle<int> rect;
            return Window.Sdl.GetDisplayUsableBounds(Index, &rect) == 0 ? ToIntRect(rect) : default;
        }
    }

    /// <summary>
    /// Gets the resolutions the display supports in exclusive fullscreen, largest first, each listed once. Set
    /// <see cref="Window.Size"/> to one's resolution while the window is fullscreen to switch to it.
    /// </summary>
    /// <returns>The supported modes, or none if they can't be read.</returns>
    public unsafe IReadOnlyList<DisplayMode> GetModes()
    {
        // SDL lists each resolution once per refresh rate and pixel format; fullscreen picks one of them per resolution.
        var modes = new List<DisplayMode>();
        var seen = new HashSet<(int Width, int Height)>();
        int count = Window.Sdl.GetNumDisplayModes(Index);
        for (int i = 0; i < count; i++)
        {
            SdlDisplayMode listed;
            if (Window.Sdl.GetDisplayMode(Index, i, &listed) != 0 || !seen.Add((listed.W, listed.H))) continue;
            if (Window.TryGetFullscreenMode(Index, new Int2(listed.W, listed.H), out SdlDisplayMode used))
                modes.Add(ToDisplayMode(used));
        }
        return modes;
    }

    /// <summary>Returns the display's name.</summary>
    /// <returns>The value of <see cref="Name"/>.</returns>
    public override string ToString() => Name;

    private static DisplayMode ToDisplayMode(SdlDisplayMode mode) => new(mode.W, mode.H, mode.RefreshRate);

    private static IntRect ToIntRect(Rectangle<int> rect) => new(rect.Origin.X, rect.Origin.Y, rect.Origin.X + rect.Size.X, rect.Origin.Y + rect.Size.Y);
}
