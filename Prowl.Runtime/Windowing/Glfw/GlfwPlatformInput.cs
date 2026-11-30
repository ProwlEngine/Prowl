// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Vector;

using Silk.NET.GLFW;
using Silk.NET.Input;

using SilkCursorMode = Silk.NET.Input.CursorMode;
using SilkStandardCursor = Silk.NET.Input.StandardCursor;

namespace Prowl.Runtime.Windowing.Glfw;

/// <summary>An <see cref="IPlatformInput"/> on Silk.NET's GLFW input back-end.</summary>
internal sealed class GlfwPlatformInput : IPlatformInput
{
    private readonly IInputContext _context;
    private readonly IKeyboard _keyboard;
    private readonly IMouse _mouse;
    private readonly GlfwPlatformGamepad[] _gamepads;
    private Float2 _scroll; // the total of the last DoEvents
    private Float2 _pendingScroll; // the total so far of the DoEvents in progress

    /// <summary>Wraps a Silk.NET input context.</summary>
    /// <param name="context">The GLFW window's input context.</param>
    public GlfwPlatformInput(IInputContext context)
    {
        _context = context;
        _keyboard = context.Keyboards[0];
        _mouse = context.Mice[0];
        _keyboard.KeyChar += (_, c) => KeyChar?.Invoke(c);
        // Silk's ScrollWheels keeps only a frame's last scroll, and clears it only when no scroll changed it, so
        // the scroll is added up from the events instead.
        _mouse.Scroll += (_, wheel) => _pendingScroll += new Float2(wheel.X, wheel.Y);

        _gamepads = new GlfwPlatformGamepad[context.Gamepads.Count];
        for (int i = 0; i < _gamepads.Length; i++)
            _gamepads[i] = new GlfwPlatformGamepad(context.Gamepads[i]);
    }

    /// <inheritdoc />
    public string ClipboardText
    {
        get
        {
            // Silk raises GLFW's clipboard errors as exceptions from inside the native call, which on Windows
            // skips its CloseClipboard and leaves the clipboard locked to this process, so it is read directly.
            if (OperatingSystem.IsWindows()) return Win32Clipboard.ReadText() ?? "";

            try { return _keyboard.ClipboardText ?? ""; }
            catch (GlfwException) { return ""; }
        }
        set
        {
            // Another application holding the clipboard fails the open, which GLFW reports the same
            // way it reports everything else.
            try { _keyboard.ClipboardText = value ?? ""; }
            catch (GlfwException) { }
        }
    }

    /// <inheritdoc />
    public Float2 MousePosition
    {
        get => new(_mouse.Position.X, _mouse.Position.Y);
        set => _mouse.Position = new System.Numerics.Vector2(value.X, value.Y);
    }

    /// <inheritdoc />
    public Float2 ScrollWheel => _scroll;

    /// <inheritdoc />
    public CursorMode CursorMode
    {
        get => _mouse.Cursor.CursorMode switch
        {
            SilkCursorMode.Hidden => CursorMode.Hidden,
            SilkCursorMode.Disabled or SilkCursorMode.Raw => CursorMode.Disabled,
            _ => CursorMode.Normal,
        };
        set => _mouse.Cursor.CursorMode = value switch
        {
            CursorMode.Hidden => SilkCursorMode.Hidden,
            CursorMode.Disabled => SilkCursorMode.Disabled,
            _ => SilkCursorMode.Normal,
        };
    }

    /// <inheritdoc />
    public StandardCursor StandardCursor
    {
        get => _standardCursor;
        set
        {
            _standardCursor = value;
            // GLFW has no busy cursor, and Silk throws for one, so it shows the arrow instead.
            _mouse.Cursor.StandardCursor = value switch
            {
                StandardCursor.IBeam => SilkStandardCursor.IBeam,
                StandardCursor.Crosshair => SilkStandardCursor.Crosshair,
                StandardCursor.Hand => SilkStandardCursor.Hand,
                StandardCursor.HResize => SilkStandardCursor.HResize,
                StandardCursor.VResize => SilkStandardCursor.VResize,
                StandardCursor.NwseResize => SilkStandardCursor.NwseResize,
                StandardCursor.NeswResize => SilkStandardCursor.NeswResize,
                StandardCursor.ResizeAll => SilkStandardCursor.ResizeAll,
                StandardCursor.NotAllowed => SilkStandardCursor.NotAllowed,
                _ => SilkStandardCursor.Default,
            };
        }
    }

    private StandardCursor _standardCursor;

    /// <inheritdoc />
    public IReadOnlyList<IPlatformGamepad> Gamepads => _gamepads;

    /// <inheritdoc />
    public event Action<char>? KeyChar;

    /// <inheritdoc />
    public bool IsKeyPressed(KeyCode key) => _keyboard.IsKeyPressed((Key)key);

    /// <inheritdoc />
    public bool IsButtonPressed(MouseButton button) => _mouse.IsButtonPressed((Silk.NET.Input.MouseButton)button);

    /// <inheritdoc />
    public void Dispose() => _context.Dispose();

    /// <summary>Publishes the scroll that the events of a <see cref="IPlatformWindow.DoEvents"/> added up.</summary>
    internal void AfterEvents()
    {
        _scroll = _pendingScroll;
        _pendingScroll = default;
    }

    /// <summary>A Silk.NET gamepad seen through <see cref="IPlatformGamepad"/>.</summary>
    private sealed class GlfwPlatformGamepad(IGamepad gamepad) : IPlatformGamepad
    {
        /// <inheritdoc />
        public bool IsConnected => gamepad.IsConnected;

        /// <inheritdoc />
        public int ThumbstickCount => gamepad.Thumbsticks.Count;

        /// <inheritdoc />
        public int TriggerCount => gamepad.Triggers.Count;

        /// <inheritdoc />
        public int VibrationMotorCount => gamepad.VibrationMotors.Count;

        /// <inheritdoc />
        public bool IsButtonPressed(GamepadButton button)
        {
            int index = (int)button;
            return index >= 0 && index < gamepad.Buttons.Count && gamepad.Buttons[index].Pressed;
        }

        /// <inheritdoc />
        public Float2 GetThumbstick(int index)
        {
            if (index < 0 || index >= gamepad.Thumbsticks.Count) return Float2.Zero;
            Thumbstick thumbstick = gamepad.Thumbsticks[index];
            return new Float2(thumbstick.X, thumbstick.Y);
        }

        /// <inheritdoc />
        // GLFW's gamepad mapping reports triggers from -1 when released to 1 when fully pressed.
        public float GetTrigger(int index) =>
            index >= 0 && index < gamepad.Triggers.Count ? Math.Clamp((gamepad.Triggers[index].Position + 1f) / 2f, 0f, 1f) : 0f;

        /// <inheritdoc />
        public void SetVibration(float left, float right)
        {
            if (gamepad.VibrationMotors.Count < 2) return;
            gamepad.VibrationMotors[0].Speed = left;
            gamepad.VibrationMotors[1].Speed = right;
        }
    }
}
