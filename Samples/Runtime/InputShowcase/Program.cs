// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

//
// Input Showcase
//
// A test bench for raw input. It shows every value the Input class reports, read straight from
// the input handler each frame with no action maps in between: held keys, typed text, the mouse
// position, delta and wheel, cursor lock state, and every connected gamepad's sticks, triggers
// and buttons. Bars turn red when a value falls outside its documented range. The event log lists
// every down/up edge seen by polling, next to the OnKeyEvent and OnMouseEvent callbacks.
//
// Controls:
//   F1       Cycle the cursor lock mode (None, Locked, Confined)
//   F2       Toggle cursor visibility
//   F3       Toggle rumble that follows each gamepad's triggers
//   F4       Clear the event log
//   Escape   Unlock the cursor, or quit when it is not locked
//

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Scribe;
using Prowl.Vector;
using System.Globalization;

using MouseButton = Prowl.Runtime.MouseButton;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace InputShowcase;

internal class Program
{
    static void Main(string[] args)
    {
        new InputShowcaseGame().Run("Input Showcase", 1280, 720);
    }
}

/// <summary>A scene with just a camera and the <see cref="InputMonitor"/> that draws the raw input values.</summary>
public sealed class InputShowcaseGame : Game
{
    /// <summary>Creates the camera and the input monitor.</summary>
    public override void Initialize()
    {
        Scene scene = Scene.Main;

        var cameraObject = new GameObject("Main Camera") { Tag = "Main Camera" };
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.Profile = VolumeProfile.CreateCameraDefault("Main Camera Profile");
        cameraObject.MoveTo(scene);

        var monitor = new GameObject("Input Monitor");
        monitor.AddComponent<InputMonitor>();
        monitor.MoveTo(scene);
    }
}

/// <summary>Reads every raw value the <see cref="Input"/> class exposes each frame and draws them with Paper.</summary>
public sealed class InputMonitor : Component
{
    private const int LogLength = 26;
    private const int TypedLength = 40;

    private static readonly Color s_panel = new(0.07f, 0.08f, 0.1f, 0.92f);
    private static readonly Color s_track = new(0.2f, 0.22f, 0.26f, 1f);
    private static readonly Color s_accent = new(1f, 0.55f, 0.15f, 1f);
    private static readonly Color s_bright = new(0.92f, 0.93f, 0.95f, 1f);
    private static readonly Color s_dim = new(0.55f, 0.58f, 0.63f, 1f);
    private static readonly Color s_good = new(0.35f, 0.85f, 0.4f, 1f);
    private static readonly Color s_bad = new(1f, 0.3f, 0.25f, 1f);

    private static readonly KeyCode[] s_keys = [.. Enum.GetValues<KeyCode>().Distinct().Where(k => k != KeyCode.Unknown)];
    private static readonly MouseButton[] s_mouseButtons = [.. Enum.GetValues<MouseButton>().Where(b => b != MouseButton.Unknown)];
    private static readonly GamepadButton[] s_padButtons = [.. Enum.GetValues<GamepadButton>().Where(b => b != GamepadButton.Unknown)];

    private readonly List<string> _log = [];
    private string _typed = string.Empty;
    private int _frame;
    private int _lastAnyKeyDownFrame = -1;
    private int _lastAnyButtonDownFrame = -1;
    private float _lastWheel;
    private float _lastWheelX;
    private bool _rumble;

    /// <summary>Subscribes to the input handler's key and mouse events.</summary>
    public override void OnEnable()
    {
        Input.OnKeyEvent += HandleKeyEvent;
        Input.OnMouseEvent += HandleMouseEvent;
    }

    /// <summary>Unsubscribes from the input events and stops any rumble.</summary>
    public override void OnDisable()
    {
        Input.OnKeyEvent -= HandleKeyEvent;
        Input.OnMouseEvent -= HandleMouseEvent;
        if (_rumble) StopRumble();
    }

    /// <summary>Records this frame's input edges and handles the showcase's own keys.</summary>
    public override void Update()
    {
        _frame++;

        foreach (KeyCode key in s_keys)
        {
            if (Input.GetKeyDown(key)) Log($"GetKeyDown {key}");
            if (Input.GetKeyUp(key)) Log($"GetKeyUp {key}");
        }

        foreach (MouseButton button in s_mouseButtons)
        {
            if (Input.GetMouseButtonDown((int)button)) Log($"GetMouseButtonDown {button}");
            if (Input.GetMouseButtonUp((int)button)) Log($"GetMouseButtonUp {button}");
        }

        for (int pad = 0; pad < Input.GetGamepadSlotCount(); pad++)
        {
            if (!Input.IsGamepadConnected(pad)) continue;
            foreach (GamepadButton button in s_padButtons)
            {
                if (Input.GetGamepadButtonDown(button, pad)) Log($"Pad {pad} GetGamepadButtonDown {button}");
                if (Input.GetGamepadButtonUp(button, pad)) Log($"Pad {pad} GetGamepadButtonUp {button}");
            }
        }

        if (Input.AnyKeyDown) _lastAnyKeyDownFrame = _frame;
        if (Input.AnyButtonDown) _lastAnyButtonDownFrame = _frame;

        string typed = Input.InputString;
        if (typed.Length > 0)
        {
            _typed += typed;
            if (_typed.Length > TypedLength) _typed = _typed[^TypedLength..];
        }

        if (Input.MouseWheelDelta != 0f) _lastWheel = Input.MouseWheelDelta;
        if (Input.MouseWheelDeltaX != 0f) _lastWheelX = Input.MouseWheelDeltaX;

        HandleControls();
    }

    /// <summary>Applies the F1-F4 and Escape controls, and feeds the triggers to the rumble motors.</summary>
    private void HandleControls()
    {
        if (Input.GetKeyDown(KeyCode.F1))
        {
            Input.CursorLockState = Input.CursorLockState switch
            {
                CursorLockMode.None => CursorLockMode.Locked,
                CursorLockMode.Locked => CursorLockMode.Confined,
                _ => CursorLockMode.None,
            };
        }

        if (Input.GetKeyDown(KeyCode.F2))
            Input.CursorVisible = !Input.CursorVisible;

        if (Input.GetKeyDown(KeyCode.F3))
        {
            _rumble = !_rumble;
            if (!_rumble) StopRumble();
        }

        if (Input.GetKeyDown(KeyCode.F4))
            _log.Clear();

        if (_rumble)
        {
            for (int pad = 0; pad < Input.GetGamepadSlotCount(); pad++)
                if (Input.IsGamepadConnected(pad))
                    Input.SetGamepadVibration(Input.GetGamepadLeftTrigger(pad), Input.GetGamepadRightTrigger(pad), pad);
        }

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            if (Input.CursorLockState != CursorLockMode.None) Input.UnlockCursor();
            else Game.Quit();
        }
    }

    /// <summary>Turns off the rumble motors on every connected gamepad.</summary>
    private static void StopRumble()
    {
        for (int pad = 0; pad < Input.GetGamepadSlotCount(); pad++)
            if (Input.IsGamepadConnected(pad))
                Input.SetGamepadVibration(0f, 0f, pad);
    }

    private void HandleKeyEvent(KeyCode key, bool down) => Log($"OnKeyEvent {key} {(down ? "down" : "up")}");

    // Pointer moves arrive every frame the mouse moves, so only presses and releases are logged.
    private void HandleMouseEvent(MouseButton button, float x, float y, bool down, bool moved)
    {
        if (moved) return;
        Log($"OnMouseEvent {button} {(down ? "down" : "up")} at ({x:0}, {y:0})");
    }

    private void Log(string text)
    {
        _log.Insert(0, $"{_frame,6}  {text}");
        if (_log.Count > LogLength) _log.RemoveAt(_log.Count - 1);
    }

    /// <summary>Draws the keyboard, mouse, gamepad and event log panels and the key help.</summary>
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
                    KeyboardPanel(paper, font);
                    MousePanel(paper, font);
                }

                using (paper.Column("middle").Width(UnitValue.Stretch()).Gap(12).Enter())
                    GamepadPanels(paper, font);

                using (paper.Column("right").Width(UnitValue.Stretch()).Enter())
                    LogPanel(paper, font);
            }

            paper.Box("help").Height(24)
                .Text($"F1  cursor lock mode     F2  cursor visible     F3  rumble from triggers ({(_rumble ? "on" : "off")})     F4  clear log     Escape  unlock / quit", font)
                .FontSize(16).TextColor(s_bright).Alignment(TextAlignment.MiddleLeft);
        }
    }

    /// <summary>Held keys, typed text, the any-key flags, modifiers and the direction helpers.</summary>
    private void KeyboardPanel(Paper paper, FontFile font)
    {
        using (paper.Column("keyboard").Height(UnitValue.Auto).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(4).Enter())
        {
            Heading(paper, font, "Keyboard");

            string held = string.Join(" ", s_keys.Where(Input.GetKey));
            Line(paper, font, "GetKey (held)", held.Length > 0 ? held : "-");
            Line(paper, font, "InputString", _typed + "_");
            Line(paper, font, "AnyKey", Input.AnyKey.ToString(), Input.AnyKey ? s_good : s_bright);
            Line(paper, font, "AnyKeyDown", $"last on frame {_lastAnyKeyDownFrame}");
            Line(paper, font, "AnyButtonDown", $"last on frame {_lastAnyButtonDownFrame}");
            Line(paper, font, "Ctrl / Shift / Alt", $"{Input.IsCtrlPressed} / {Input.IsShiftPressed} / {Input.IsAltPressed}");
            Line(paper, font, "GetWASD", Format(Input.GetWASD()));
            Line(paper, font, "GetArrowKeys", Format(Input.GetArrowKeys()));
        }
    }

    /// <summary>Mouse position, delta, wheel, held buttons and the cursor state.</summary>
    private void MousePanel(Paper paper, FontFile font)
    {
        using (paper.Column("mouse").Height(UnitValue.Auto).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(4).Enter())
        {
            Heading(paper, font, "Mouse");

            Line(paper, font, "MousePosition", Format(Input.MousePosition));
            Line(paper, font, "PrevMousePosition", Format(Input.PrevMousePosition));
            Line(paper, font, "MouseDelta", Format(Input.MouseDelta));
            Line(paper, font, "MouseWheelDelta", $"{Input.MouseWheelDelta:0.###}   (last {_lastWheel:0.###})");
            Line(paper, font, "MouseWheelDeltaX", $"{Input.MouseWheelDeltaX:0.###}   (last {_lastWheelX:0.###})");

            string held = string.Join(" ", s_mouseButtons.Where(b => Input.GetMouseButton((int)b)));
            Line(paper, font, "GetMouseButton", held.Length > 0 ? held : "-");
            Line(paper, font, "CursorLockState", $"{Input.CursorLockState}   (CursorLocked {Input.CursorLocked})");
            Line(paper, font, "CursorVisible", Input.CursorVisible.ToString());
        }
    }

    /// <summary>One panel per connected gamepad with its sticks, triggers and held buttons.</summary>
    private static void GamepadPanels(Paper paper, FontFile font)
    {
        using (paper.Column("gamepads").Height(UnitValue.Auto).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(4).Enter())
        {
            Heading(paper, font, "Gamepads");
            Line(paper, font, "GetGamepadCount", Input.GetGamepadCount().ToString(CultureInfo.CurrentCulture));
            Line(paper, font, "GetGamepadSlotCount", Input.GetGamepadSlotCount().ToString(CultureInfo.CurrentCulture));
        }

        for (int pad = 0; pad < Input.GetGamepadSlotCount(); pad++)
        {
            if (!Input.IsGamepadConnected(pad)) continue;

            using (paper.Column("pad", pad).Height(UnitValue.Auto).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(4).Enter())
            {
                Heading(paper, font, $"Gamepad {pad}");

                Float2 left = Input.GetGamepadLeftStick(pad);
                Float2 right = Input.GetGamepadRightStick(pad);

                using (paper.Row("sticks").Height(96).Gap(12).Enter())
                {
                    using (paper.Box("left stick").Width(96).Height(96).Enter())
                        paper.Draw((canvas, rect) => DrawStick(canvas, rect, left));
                    using (paper.Box("right stick").Width(96).Height(96).Enter())
                        paper.Draw((canvas, rect) => DrawStick(canvas, rect, right));
                }

                Bar(paper, font, "Left stick X", left.X, -1f, 1f);
                Bar(paper, font, "Left stick Y", left.Y, -1f, 1f);
                Bar(paper, font, "Right stick X", right.X, -1f, 1f);
                Bar(paper, font, "Right stick Y", right.Y, -1f, 1f);
                Bar(paper, font, "Left trigger", Input.GetGamepadLeftTrigger(pad), 0f, 1f);
                Bar(paper, font, "Right trigger", Input.GetGamepadRightTrigger(pad), 0f, 1f);

                string held = string.Join(" ", s_padButtons.Where(b => Input.GetGamepadButton(b, pad)));
                Line(paper, font, "GetGamepadButton", held.Length > 0 ? held : "-");
            }
        }
    }

    /// <summary>The most recent input edges and events, newest first.</summary>
    private void LogPanel(Paper paper, FontFile font)
    {
        using (paper.Column("log").Height(UnitValue.Stretch()).BackgroundColor(s_panel).Rounded(10).Padding(14).Gap(2).Enter())
        {
            Heading(paper, font, "Events (frame, source)");
            for (int i = 0; i < _log.Count; i++)
                paper.Box("entry", i).Height(18)
                    .Text(_log[i], font).FontSize(14).TextColor(i == 0 ? s_bright : s_dim)
                    .Alignment(TextAlignment.MiddleLeft);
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
            paper.Box("label").Width(160).Height(20)
                .Text(label, font).FontSize(15).TextColor(s_dim)
                .Alignment(TextAlignment.MiddleLeft);
            paper.Box("value").Width(UnitValue.Stretch()).Height(UnitValue.Auto)
                .Text(value, font).FontSize(15).TextColor(color ?? s_bright)
                .Wrap(TextWrapMode.Wrap)
                .Alignment(TextAlignment.Left);
        }
    }

    /// <summary>A labeled bar for a value with its expected range; the bar turns red when the value is outside it.</summary>
    private static void Bar(Paper paper, FontFile font, string label, float value, float min, float max)
    {
        using (paper.Row("bar " + label).Height(20).Gap(8).Enter())
        {
            paper.Box("label").Width(160)
                .Text(label, font).FontSize(15).TextColor(s_dim)
                .Alignment(TextAlignment.MiddleLeft);

            using (paper.Box("track").Width(UnitValue.Stretch()).Enter())
                paper.Draw((canvas, rect) => DrawBar(canvas, rect, value, min, max));

            bool inRange = value >= min && value <= max;
            paper.Box("value").Width(70)
                .Text(value.ToString("+0.000;-0.000; 0.000", CultureInfo.CurrentCulture), font).FontSize(15).TextColor(inRange ? s_bright : s_bad)
                .Alignment(TextAlignment.MiddleRight);
        }
    }

    /// <summary>Fills a track from zero (or the range's low end) to the value.</summary>
    private static void DrawBar(Prowl.Quill.Canvas canvas, Rect rect, float value, float min, float max)
    {
        float x = rect.Min.X, w = rect.Size.X;
        float h = 10f, y = rect.Min.Y + (rect.Size.Y - h) * 0.5f;
        float Px(float v) => x + (Math.Clamp(v, min, max) - min) / (max - min) * w;

        bool inRange = value >= min && value <= max;
        float zero = Px(0f), end = Px(value);

        canvas.RoundedRectFilled(x, y, w, h, 5f, s_track);
        canvas.RoundedRectFilled(MathF.Min(zero, end), y, MathF.Max(MathF.Abs(end - zero), 2f), h, 3f, inRange ? s_accent : s_bad);
        if (min < 0f) canvas.RoundedRectFilled(zero - 1f, y - 3f, 2f, h + 6f, 0f, s_dim);
    }

    /// <summary>Draws a stick's position as a dot inside its unit circle; the dot turns red past the circle.</summary>
    private static void DrawStick(Prowl.Quill.Canvas canvas, Rect rect, Float2 stick)
    {
        float cx = rect.Min.X + rect.Size.X * 0.5f, cy = rect.Min.Y + rect.Size.Y * 0.5f;
        float radius = MathF.Min(rect.Size.X, rect.Size.Y) * 0.5f;
        float length = MathF.Sqrt(stick.X * stick.X + stick.Y * stick.Y);

        canvas.CircleFilled(cx, cy, radius, s_track);
        canvas.RoundedRectFilled(cx - radius, cy - 0.5f, radius * 2f, 1f, 0f, s_dim);
        canvas.RoundedRectFilled(cx - 0.5f, cy - radius, 1f, radius * 2f, 0f, s_dim);

        // Up on the stick is positive Y, which is up on screen.
        float scale = (radius - 6f) / MathF.Max(length, 1f);
        canvas.CircleFilled(cx + stick.X * scale, cy - stick.Y * scale, 6f, length > 1.01f ? s_bad : s_accent);
    }

    private static string Format(Float2 v) => $"({v.X:+0.000;-0.000; 0.000}, {v.Y:+0.000;-0.000; 0.000})";

    private static string Format(Int2 v) => $"({v.X}, {v.Y})";
}
