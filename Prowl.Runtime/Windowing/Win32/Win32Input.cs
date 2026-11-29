// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Prowl.Vector;

using static Prowl.Runtime.Windowing.Win32.Win32Native;

namespace Prowl.Runtime.Windowing.Win32;

/// <summary>
/// The keyboard, mouse and gamepads of a <see cref="Win32Window"/>, behaving as Silk.NET's GLFW input back-end does.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class Win32Input : IPlatformInput
{
    private readonly Win32Window _window;
    private readonly IPlatformGamepad[] _gamepads;
    private StandardCursor _standardCursor;
    private Float2 _scroll;
    private bool _scrollModified;

    /// <summary>Creates the input of a window that has been created.</summary>
    /// <param name="window">The window.</param>
    public Win32Input(Win32Window window)
    {
        _window = window;
        XInput = new XInputGamepads();
        _gamepads = new IPlatformGamepad[XInputGamepads.SlotCount];
        for (int i = 0; i < _gamepads.Length; i++)
            _gamepads[i] = XInput[i];
    }

    /// <summary>The XInput controllers behind <see cref="Gamepads"/>.</summary>
    public XInputGamepads XInput { get; }

    /// <inheritdoc />
    public IReadOnlyList<IPlatformGamepad> Gamepads => _gamepads;

    /// <inheritdoc />
    public event Action<char>? KeyChar;

    /// <inheritdoc />
    public Float2 ScrollWheel => _scroll;

    /// <inheritdoc />
    public Float2 MousePosition
    {
        get
        {
            if (_window.CursorModeValue == CursorMode.Disabled)
                return new Float2((float)_window.VirtualCursorX, (float)_window.VirtualCursorY);

            _window.GetCursorPosition(out double x, out double y);
            return new Float2((float)x, (float)y);
        }
        set
        {
            // glfwSetCursorPos does nothing unless the window has focus
            if (!_window.IsFocused) return;

            if (_window.CursorModeValue == CursorMode.Disabled)
            {
                _window.VirtualCursorX = value.X;
                _window.VirtualCursorY = value.Y;
            }
            else
            {
                _window.SetCursorPosition(value.X, value.Y);
            }
        }
    }

    /// <inheritdoc />
    public CursorMode CursorMode
    {
        get => _window.CursorModeValue;
        set
        {
            if (_window.CursorModeValue == value) return;
            _window.CursorModeValue = value;
            _window.GetCursorPosition(out _window.VirtualCursorX, out _window.VirtualCursorY);
            _window.ApplyCursorMode(value);
        }
    }

    /// <inheritdoc />
    public StandardCursor StandardCursor
    {
        get => _standardCursor;
        set
        {
            if (_standardCursor == value) return;
            _standardCursor = value;

            int id = value switch
            {
                StandardCursor.IBeam => OCR_IBEAM,
                StandardCursor.Crosshair => OCR_CROSS,
                StandardCursor.Hand => OCR_HAND,
                StandardCursor.HResize => OCR_SIZEWE,
                StandardCursor.VResize => OCR_SIZENS,
                StandardCursor.NwseResize => OCR_SIZENWSE,
                StandardCursor.NeswResize => OCR_SIZENESW,
                StandardCursor.ResizeAll => OCR_SIZEALL,
                StandardCursor.NotAllowed => OCR_NO,
                StandardCursor.Wait => OCR_WAIT,
                _ => 0,
            };
            _window.CursorHandle = id == 0 ? 0 : LoadImageW(0, id, IMAGE_CURSOR, 0, 0, LR_DEFAULTSIZE | LR_SHARED);

            if (_window.CursorInContentArea())
                _window.UpdateCursorImage();
        }
    }

    /// <inheritdoc />
    public string ClipboardText
    {
        get
        {
            if (!OpenClipboardWithRetries()) return "";
            try
            {
                nint handle = GetClipboardData(CF_UNICODETEXT);
                if (handle == 0) return "";

                void* text = GlobalLock(handle);
                if (text == null) return "";
                try { return Marshal.PtrToStringUni((nint)text) ?? ""; }
                finally { GlobalUnlock(handle); }
            }
            finally { CloseClipboard(); }
        }
        set
        {
            value ??= "";
            nuint bytes = (nuint)((value.Length + 1) * sizeof(char));
            nint handle = GlobalAlloc(GMEM_MOVEABLE, bytes);
            if (handle == 0) return;

            char* buffer = (char*)GlobalLock(handle);
            if (buffer == null)
            {
                GlobalFree(handle);
                return;
            }
            value.AsSpan().CopyTo(new Span<char>(buffer, value.Length));
            buffer[value.Length] = '\0';
            GlobalUnlock(handle);

            if (!OpenClipboardWithRetries())
            {
                GlobalFree(handle);
                return;
            }

            EmptyClipboard();
            SetClipboardData(CF_UNICODETEXT, handle);
            CloseClipboard();
        }
    }

    /// <inheritdoc />
    public bool IsKeyPressed(KeyCode key)
    {
        int index = (int)key;
        return index >= (int)KeyCode.Space && index <= Win32Keys.Last && _window.Keys[index];
    }

    /// <inheritdoc />
    public bool IsButtonPressed(MouseButton button)
    {
        // Silk maps the first eight buttons to GLFW's, and reports the rest as never pressed.
        int index = (int)button;
        return index >= 0 && index < _window.MouseButtons.Length && _window.MouseButtons[index];
    }

    /// <inheritdoc />
    public void Dispose()
    {
        for (int i = 0; i < _gamepads.Length; i++)
            if (_gamepads[i].IsConnected && _gamepads[i].VibrationMotorCount > 0)
                _gamepads[i].SetVibration(0f, 0f);
    }

    /// <summary>Raises <see cref="KeyChar"/> for a typed character.</summary>
    internal void RaiseKeyChar(char c) => KeyChar?.Invoke(c);

    /// <summary>Silk.NET's scroll callback, which keeps only the last scroll of a frame.</summary>
    internal void InputScroll(float x, float y)
    {
        Float2 value = new(x, y);
        if (_scroll.X != value.X || _scroll.Y != value.Y)
            _scrollModified = true;
        _scroll = value;
    }

    /// <summary>Silk.NET's per-frame input update: clears an unchanged scroll and reads the gamepads.</summary>
    internal void AfterEvents()
    {
        // Silk clears the scroll only when no scroll event changed it, so an identical scroll in two frames in
        // a row reads as zero the second time.
        if (!_scrollModified)
            _scroll = default;
        _scrollModified = false;

        XInput.Poll();
    }

    /// <summary>Opens the clipboard, retrying as GLFW does since another application may briefly hold it.</summary>
    private bool OpenClipboardWithRetries()
    {
        int tries = 0;
        while (!OpenClipboard(_window.Win32Handle))
        {
            Sleep(1);
            if (++tries == 3) return false;
        }
        return true;
    }
}
