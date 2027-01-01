// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

//
// Display Showcase
//
// A test bench for the Display class. It lists every connected display with each value it
// reports (name, orientation, current and desktop modes, bounds and usable bounds), draws them on
// a map of the desktop with the window on top, and lists the selected display's fullscreen modes.
// The window panel shows where the window is and which display it's on. The event log records
// Display.ConfigurationChanged and the window moving between displays, so plugging in, removing
// or rotating a monitor, or changing its resolution, can be watched as it happens.
//
// Controls:
//   Left / Right   Select a display
//   Up / Down      Select one of the selected display's fullscreen modes
//   Enter          Go exclusive fullscreen on the selected display at the selected mode
//   F1             Windowed
//   F2             Borderless on the selected display
//   F3             Exclusive fullscreen on the selected display at its desktop resolution
//   M              Move the window to the centre of the selected display (windowed)
//   F4             Clear the event log
//   Escape         Back to windowed, or quit when already windowed
//

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Scribe;
using Prowl.Vector;
using System.Globalization;

using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace DisplayShowcase;

internal class Program
{
    static void Main(string[] args)
    {
        new DisplayShowcaseGame().Run("Display Showcase", 1280, 720);
    }
}

/// <summary>A scene with just a camera and the <see cref="DisplayMonitor"/> that draws the display values.</summary>
public sealed class DisplayShowcaseGame : Game
{
    /// <summary>Creates the camera and the display monitor.</summary>
    public override void Initialize()
    {
        Scene scene = Scene.Main;

        var cameraObject = new GameObject("Main Camera") { Tag = "Main Camera" };
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.Profile = VolumeProfile.CreateCameraDefault("Main Camera Profile");
        cameraObject.MoveTo(scene);

        var monitor = new GameObject("Display Monitor");
        monitor.AddComponent<DisplayMonitor>();
        monitor.MoveTo(scene);
    }
}

/// <summary>Reads every value the <see cref="Display"/> class exposes each frame and draws them with Paper.</summary>
public sealed class DisplayMonitor : Component
{
    private const int LogLength = 24;
    private const int VisibleModes = 18;

    private static readonly Color s_panel = new(0.07f, 0.08f, 0.1f, 0.92f);
    private static readonly Color s_track = new(0.2f, 0.22f, 0.26f, 1f);
    private static readonly Color s_accent = new(1f, 0.55f, 0.15f, 1f);
    private static readonly Color s_bright = new(0.92f, 0.93f, 0.95f, 1f);
    private static readonly Color s_dim = new(0.55f, 0.58f, 0.63f, 1f);
    private static readonly Color s_good = new(0.35f, 0.85f, 0.4f, 1f);
    private static readonly Color s_window = new(0.3f, 0.65f, 1f, 1f);

    private readonly List<string> _log = [];
    private IReadOnlyList<Display> _displays = [];
    private IReadOnlyList<DisplayMode> _modes = [];
    private int _selectedDisplay;
    private int _selectedMode;
    private int _frame;
    private int _configurationChanges;
    private Display? _lastCurrent;

    /// <summary>Subscribes to <see cref="Display.ConfigurationChanged"/> and reads the displays.</summary>
    public override void OnEnable()
    {
        Display.ConfigurationChanged += HandleConfigurationChanged;
        Refresh();
        _selectedDisplay = Math.Max(IndexOf(Display.Current), 0);
        RefreshModes();
        Log($"Started with {_displays.Count} display(s)");
    }

    /// <summary>Unsubscribes from <see cref="Display.ConfigurationChanged"/>.</summary>
    public override void OnDisable()
    {
        Display.ConfigurationChanged -= HandleConfigurationChanged;
    }

    /// <summary>Notes the window moving between displays and handles the showcase's keys.</summary>
    public override void Update()
    {
        _frame++;

        // Display.Current has no event of its own, so a change is spotted by polling. There is one Display object per
        // display index, so comparing them compares indices.
        Display? current = Display.Current;
        if (_frame > 1 && current != _lastCurrent)
            Log($"Window moved to {Describe(current)}");
        _lastCurrent = current;

        HandleControls();
    }

    /// <summary>Applies the arrow keys, Enter, F1-F4, M and Escape.</summary>
    private void HandleControls()
    {
        if (_displays.Count > 0)
        {
            int display = _selectedDisplay;
            if (Input.GetKeyDown(KeyCode.Left)) display--;
            if (Input.GetKeyDown(KeyCode.Right)) display++;
            display = (display + _displays.Count) % _displays.Count;
            if (display != _selectedDisplay)
            {
                _selectedDisplay = display;
                RefreshModes();
            }
        }

        if (_modes.Count > 0)
        {
            if (Input.GetKeyDown(KeyCode.Up)) _selectedMode = Math.Max(_selectedMode - 1, 0);
            if (Input.GetKeyDown(KeyCode.Down)) _selectedMode = Math.Min(_selectedMode + 1, _modes.Count - 1);
        }

        Display? selected = SelectedDisplay;

        if ((Input.GetKeyDown(KeyCode.Enter) || Input.GetKeyDown(KeyCode.KeypadEnter)) && selected != null && _modes.Count > 0)
        {
            DisplayMode mode = _modes[_selectedMode];
            GoFullscreen(selected, WindowMode.Fullscreen, new Int2(mode.Width, mode.Height));
            Log($"Fullscreen {mode} on {Describe(selected)}");
        }

        if (Input.GetKeyDown(KeyCode.F1))
        {
            Window.Mode = WindowMode.Windowed;
            Log("Windowed");
        }

        if (Input.GetKeyDown(KeyCode.F2) && selected != null)
        {
            GoFullscreen(selected, WindowMode.Borderless, null);
            Log($"Borderless on {Describe(selected)}");
        }

        if (Input.GetKeyDown(KeyCode.F3) && selected != null)
        {
            DisplayMode desktop = selected.DesktopMode;
            GoFullscreen(selected, WindowMode.Fullscreen, new Int2(desktop.Width, desktop.Height));
            Log($"Fullscreen at desktop resolution on {Describe(selected)}");
        }

        if (Input.GetKeyDown(KeyCode.M) && selected != null)
        {
            Window.Mode = WindowMode.Windowed;
            CentreWindowOn(selected);
            Log($"Moved window to {Describe(selected)}");
        }

        if (Input.GetKeyDown(KeyCode.F4))
            _log.Clear();

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            if (Window.Mode != WindowMode.Windowed) Window.Mode = WindowMode.Windowed;
            else Game.Quit();
        }
    }

    /// <summary>
    /// Switches the window to fullscreen or borderless on a display. Both use the display the window is on, so the
    /// window is first moved there while windowed.
    /// </summary>
    private static void GoFullscreen(Display display, WindowMode mode, Int2? resolution)
    {
        if (Display.Current != display)
        {
            Window.Mode = WindowMode.Windowed;
            CentreWindowOn(display);
        }

        Window.Mode = mode;
        // Setting Size in exclusive fullscreen switches the display to the closest mode it supports.
        if (mode == WindowMode.Fullscreen && resolution is Int2 size)
            Window.Size = size;
    }

    /// <summary>Moves the windowed window to the centre of a display's usable area.</summary>
    private static void CentreWindowOn(Display display)
    {
        IntRect usable = display.UsableBounds;
        Int2 size = Window.Size;
        Window.Position = new Int2(
            usable.Min.X + (usable.Max.X - usable.Min.X - size.X) / 2,
            usable.Min.Y + (usable.Max.Y - usable.Min.Y - size.Y) / 2);
    }

    /// <summary>Logs the change and reads the displays again, since they may have been renumbered.</summary>
    private void HandleConfigurationChanged()
    {
        _configurationChanges++;
        Refresh();
        _selectedDisplay = Math.Clamp(_selectedDisplay, 0, Math.Max(_displays.Count - 1, 0));
        RefreshModes();
        Log($"ConfigurationChanged: {_displays.Count} display(s): {string.Join(", ", _displays.Select(d => $"{d.Name} {d.CurrentMode}"))}");
    }

    private void Refresh() => _displays = Display.GetAll();

    // GetModes asks SDL for every mode, so it is read only when the selection or the displays change.
    private void RefreshModes()
    {
        _modes = SelectedDisplay?.GetModes() ?? [];
        DisplayMode desktop = SelectedDisplay?.DesktopMode ?? default;
        int index = _modes.ToList().FindIndex(m => m.Width == desktop.Width && m.Height == desktop.Height);
        _selectedMode = Math.Max(index, 0);
    }

    private Display? SelectedDisplay => _selectedDisplay < _displays.Count ? _displays[_selectedDisplay] : null;

    private int IndexOf(Display? display) => display == null ? -1 : _displays.ToList().IndexOf(display);

    private string Describe(Display? display) => display == null ? "no display" : $"{IndexOf(display)}: {display.Name}";

    private void Log(string text)
    {
        _log.Insert(0, $"{_frame,6}  {text}");
        if (_log.Count > LogLength) _log.RemoveAt(_log.Count - 1);
    }

    /// <summary>Draws the desktop map, display, window, mode and event log panels and the key help.</summary>
    /// <param name="paper">The Paper instance to draw with.</param>
    public override void OnGui(Paper paper)
    {
        FontFile font = FontAsset.LoadDefault().FontFile;
        if (font == null) return;

        using (paper.Column("root").Width(UnitValue.Stretch()).Height(UnitValue.Stretch()).Padding(20, 20, 20, 0).Gap(12).Enter())
        {
            using (paper.Row("panels").Height(UnitValue.Stretch()).Gap(12).Enter())
            {
                using (paper.Column("left").Width(UnitValue.Stretch()).Gap(12).Enter())
                {
                    MapPanel(paper, font);
                    DisplaysPanel(paper, font);
                }

                using (paper.Column("middle").Width(UnitValue.Stretch()).Gap(12).Enter())
                {
                    WindowPanel(paper, font);
                    ModesPanel(paper, font);
                }

                using (paper.Column("right").Width(UnitValue.Stretch()).Enter())
                    LogPanel(paper, font);
            }

            paper.Box("help").Height(24)
                .Text("Left/Right  display     Up/Down  mode     Enter  fullscreen at mode     F1  windowed     F2  borderless     F3  fullscreen     M  move window     F4  clear log     Escape  windowed / quit", font)
                .FontSize(15).TextColor(s_bright).Alignment(TextAlignment.MiddleLeft);
        }
    }

    /// <summary>Every display's bounds and usable bounds drawn to scale, with the window on top.</summary>
    private void MapPanel(Paper paper, FontFile font)
    {
        using (paper.Column("map").Height(260).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(4).Enter())
        {
            Heading(paper, font, "Desktop (Bounds, UsableBounds, window)");

            var displays = _displays.Select(d => (d.Bounds, d.UsableBounds)).ToArray();
            var window = new IntRect(Window.Position, Window.Position + Window.Size);
            int selected = _selectedDisplay;
            int current = IndexOf(Display.Current);

            using (paper.Box("canvas").Width(UnitValue.Stretch()).Height(UnitValue.Stretch()).Enter())
                paper.Draw((canvas, rect) => DrawMap(canvas, rect, font, displays, window, selected, current));
        }
    }

    /// <summary>Scales the desktop to fit the rect and draws each display, its usable area and the window.</summary>
    private static void DrawMap(Prowl.Quill.Canvas canvas, Rect rect, FontFile font, (IntRect Bounds, IntRect Usable)[] displays,
        IntRect window, int selected, int current)
    {
        if (displays.Length == 0)
        {
            canvas.DrawText("No displays (headless?)", rect.Min.X, rect.Min.Y, s_dim, 15, font);
            return;
        }

        // The area covering every display and the window, which may lie partly off every display.
        int minX = Math.Min(displays.Min(d => d.Bounds.Min.X), window.Min.X);
        int minY = Math.Min(displays.Min(d => d.Bounds.Min.Y), window.Min.Y);
        int maxX = Math.Max(displays.Max(d => d.Bounds.Max.X), window.Max.X);
        int maxY = Math.Max(displays.Max(d => d.Bounds.Max.Y), window.Max.Y);
        float scale = MathF.Min(rect.Size.X / Math.Max(maxX - minX, 1), rect.Size.Y / Math.Max(maxY - minY, 1));
        float offsetX = rect.Min.X + (rect.Size.X - (maxX - minX) * scale) * 0.5f;
        float offsetY = rect.Min.Y + (rect.Size.Y - (maxY - minY) * scale) * 0.5f;

        float X(int x) => offsetX + (x - minX) * scale;
        float Y(int y) => offsetY + (y - minY) * scale;
        float W(IntRect r) => (r.Max.X - r.Min.X) * scale;
        float H(IntRect r) => (r.Max.Y - r.Min.Y) * scale;

        for (int i = 0; i < displays.Length; i++)
        {
            (IntRect bounds, IntRect usable) = displays[i];
            canvas.RectFilled(X(bounds.Min.X), Y(bounds.Min.Y), W(bounds), H(bounds), s_track);
            canvas.RectFilled(X(usable.Min.X), Y(usable.Min.Y), W(usable), H(usable), new Color(0.26f, 0.29f, 0.34f, 1f));
            canvas.RectBorder(X(bounds.Min.X), Y(bounds.Min.Y), W(bounds), H(bounds), i == selected ? 3f : 1f, i == selected ? s_accent : s_dim);

            string label = i == current ? $"{i} (window)" : i.ToString(CultureInfo.CurrentCulture);
            canvas.DrawText(label, X(bounds.Min.X) + 6, Y(bounds.Min.Y) + 4, i == selected ? s_accent : s_bright, 15, font);
        }

        canvas.RectBorder(X(window.Min.X), Y(window.Min.Y), W(window), H(window), 2f, s_window);
    }

    /// <summary>One block per display with every value it reports.</summary>
    private void DisplaysPanel(Paper paper, FontFile font)
    {
        using (paper.Column("displays").Height(UnitValue.Stretch()).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(4).Enter())
        {
            Heading(paper, font, $"Displays (GetAll: {_displays.Count})");

            Display? primary = Display.Primary;
            Display? current = Display.Current;

            for (int i = 0; i < _displays.Count; i++)
            {
                Display display = _displays[i];
                bool isSelected = i == _selectedDisplay;
                string tags = (display == primary ? "  primary" : "") + (display == current ? "  current" : "");

                paper.Box("name", i).Height(22)
                    .Text($"{(isSelected ? "> " : "  ")}{i}: {display.Name}{tags}", font).FontSize(16)
                    .TextColor(isSelected ? s_accent : s_bright).Alignment(TextAlignment.MiddleLeft);

                // Only the selected display's details are shown, to leave room when there are several.
                if (!isSelected) continue;
                Line(paper, font, "Orientation", display.Orientation.ToString());
                Line(paper, font, "CurrentMode", display.CurrentMode.ToString(),
                    display.CurrentMode == display.DesktopMode ? s_bright : s_good);
                Line(paper, font, "DesktopMode", display.DesktopMode.ToString());
                Line(paper, font, "Bounds", Format(display.Bounds));
                Line(paper, font, "UsableBounds", Format(display.UsableBounds));
            }
        }
    }

    /// <summary>The window's mode, state, position and size, and the display it is on.</summary>
    private void WindowPanel(Paper paper, FontFile font)
    {
        using (paper.Column("window").Height(UnitValue.Auto).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(4).Enter())
        {
            Heading(paper, font, "Window");

            Line(paper, font, "Display.Current", Describe(Display.Current));
            Line(paper, font, "Display.Primary", Describe(Display.Primary));
            Line(paper, font, "Mode / State", $"{Window.Mode} / {Window.State}");
            Line(paper, font, "Position", $"({Window.Position.X}, {Window.Position.Y})", s_window);
            Line(paper, font, "Size", $"{Window.Size.X}x{Window.Size.Y}", s_window);
            Line(paper, font, "FramebufferSize", $"{Window.FramebufferSize.X}x{Window.FramebufferSize.Y}");
            Line(paper, font, "ContentScale", Window.ContentScale.ToString("0.###", CultureInfo.CurrentCulture));
            Line(paper, font, "ConfigurationChanged", $"raised {_configurationChanges} time(s)");
        }
    }

    /// <summary>The selected display's fullscreen modes, scrolled to keep the selected one in view.</summary>
    private void ModesPanel(Paper paper, FontFile font)
    {
        using (paper.Column("modes").Height(UnitValue.Stretch()).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(2).Enter())
        {
            Display? display = SelectedDisplay;
            Heading(paper, font, $"GetModes ({_modes.Count})");
            if (display == null) return;

            DisplayMode current = display.CurrentMode;
            DisplayMode desktop = display.DesktopMode;
            int first = Math.Clamp(_selectedMode - VisibleModes / 2, 0, Math.Max(_modes.Count - VisibleModes, 0));

            for (int i = first; i < Math.Min(first + VisibleModes, _modes.Count); i++)
            {
                DisplayMode mode = _modes[i];
                bool isSelected = i == _selectedMode;
                string tags = (mode == desktop ? "  desktop" : "") + (mode == current ? "  current" : "");

                paper.Box("mode", i).Height(18)
                    .Text($"{(isSelected ? "> " : "  ")}{mode}{tags}", font).FontSize(14)
                    .TextColor(isSelected ? s_accent : mode == current ? s_good : s_dim)
                    .Alignment(TextAlignment.MiddleLeft);
            }
        }
    }

    /// <summary>The most recent display events, newest first.</summary>
    private void LogPanel(Paper paper, FontFile font)
    {
        using (paper.Column("log").Height(UnitValue.Stretch()).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(2).Enter())
        {
            Heading(paper, font, "Events (frame, event)");
            for (int i = 0; i < _log.Count; i++)
                paper.Box("entry", i).Height(UnitValue.Auto)
                    .Text(_log[i], font).FontSize(14).TextColor(i == 0 ? s_bright : s_dim)
                    .Wrap(TextWrapMode.Wrap)
                    .Alignment(TextAlignment.Left);
        }
    }

    private static void Heading(Paper paper, FontFile font, string text)
    {
        paper.Box("heading").Height(28)
            .Text(text, font).FontSize(20).TextColor(s_accent)
            .Alignment(TextAlignment.MiddleLeft);
    }

    /// <summary>A label with a value beside it that wraps onto more lines when long.</summary>
    private static void Line(Paper paper, FontFile font, string label, string value, Color? color = null)
    {
        using (paper.Row("line " + label).Height(UnitValue.Auto).Gap(8).Enter())
        {
            paper.Box("label").Width(170).Height(20)
                .Text(label, font).FontSize(15).TextColor(s_dim)
                .Alignment(TextAlignment.MiddleLeft);
            paper.Box("value").Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                .Text(value, font).FontSize(15).TextColor(color ?? s_bright)
                .Wrap(TextWrapMode.Wrap)
                .Alignment(TextAlignment.Left);
        }
    }

    private static string Format(IntRect r) => $"({r.Min.X}, {r.Min.Y}) to ({r.Max.X}, {r.Max.Y})   {r.Max.X - r.Min.X}x{r.Max.Y - r.Min.Y}";
}
