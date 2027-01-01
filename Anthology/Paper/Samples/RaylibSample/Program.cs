// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.
using System.Numerics;

using Prowl.PaperUI;
using Raylib_cs;
using Shared;
using static Raylib_cs.Raylib;

namespace RaylibSample;

internal class Program
{
    static RaylibCanvasRenderer _renderer = null!;

    static Paper P = null!;

    static void Main(string[] args)
    {
        Console.WriteLine("Hello, World!");

        int width = 1080;
        int height = 850;

        // Initialize the window
        SetConfigFlags(ConfigFlags.ResizableWindow);
        InitWindow(width, height, "Raylib Sample");
        SetTargetFPS(60);

        _renderer = new RaylibCanvasRenderer();
        P = new Paper(_renderer, width, height, new Prowl.Quill.FontAtlasSettings());
        P.SetClipboardHandler(new RaylibClipboardHandler());
        P.OnCursorChange += c => SetMouseCursor(MapCursor(c));

        // Initialize the Demo, this loads the Demo fonts and other resources
        PaperDemo.Initialize(P);

        // Main game loop
        while (!WindowShouldClose())
        {
            if (width != GetScreenWidth() || height != GetScreenHeight())
            {
                width = GetScreenWidth();
                height = GetScreenHeight();
                P.SetResolution(width, height);
            }

            UpdateInput();

            BeginDrawing();
            ClearBackground(Color.RayWhite);

            float dpiScale = GetScreenWidth() > 0 ? (float)GetRenderWidth() / GetScreenWidth() : 1.0f;
            P.BeginFrame(GetFrameTime(), dpiScale);

            PaperDemo.RenderUI();

            P.EndFrame();

            EndDrawing();
        }

        _renderer.Dispose();

        // Close the window
        CloseWindow();
    }

    static void UpdateInput()
    {
        // Handle mouse position and movement
        Vector2 mousePos = GetMousePosition();

        // Infinite drag: a widget calling WrapPointer wants motion that never stops at an edge,
        // so teleport the cursor to the opposite side and let Paper discount the jump.
        if (P.TryWrapPointer(new Prowl.Vector.Float2(mousePos.X, mousePos.Y), GetScreenWidth(), GetScreenHeight(), out var wrapped))
        {
            SetMousePosition((int)wrapped.X, (int)wrapped.Y);
            mousePos = new Vector2((float)wrapped.X, (float)wrapped.Y);
        }

        P.SetPointerState(PaperMouseBtn.Unknown, mousePos.X, mousePos.Y, false, true);

        if (IsMouseButtonPressed(MouseButton.Left))
            P.SetPointerState(PaperMouseBtn.Left, mousePos.X, mousePos.Y, true, false);
        if (IsMouseButtonReleased(MouseButton.Left))
            P.SetPointerState(PaperMouseBtn.Left, mousePos.X, mousePos.Y, false, false);

        if (IsMouseButtonPressed(MouseButton.Right))
            P.SetPointerState(PaperMouseBtn.Right, mousePos.X, mousePos.Y, true, false);
        if (IsMouseButtonReleased(MouseButton.Right))
            P.SetPointerState(PaperMouseBtn.Right, mousePos.X, mousePos.Y, false, false);

        if (IsMouseButtonPressed(MouseButton.Middle))
            P.SetPointerState(PaperMouseBtn.Middle, mousePos.X, mousePos.Y, true, false);
        if (IsMouseButtonReleased(MouseButton.Middle))
            P.SetPointerState(PaperMouseBtn.Middle, mousePos.X, mousePos.Y, false, false);

        // Handle mouse wheel
        float wheelDelta = GetMouseWheelMove();
        if (wheelDelta != 0)
            P.SetPointerWheel(wheelDelta);

        // Handle keyboard input
        int key = GetCharPressed();
        while (key > 0)
        {
            P.AddInputCharacter(((char)key).ToString());
            key = GetCharPressed();
        }

        // Handle key states for keys
        // Fortunately Papers key enums have almost all the same names
        // So we only need to map a few keys manually, the rest we can use reflection
        foreach (KeyboardKey k in Enum.GetValues(typeof(KeyboardKey)))
            if (Enum.TryParse(k.ToString(), out PaperKey paperKey))
                HandleKey(k, paperKey);

        // Handle the few keys that are not the same
        HandleKey(KeyboardKey.Zero, PaperKey.Num0);
        HandleKey(KeyboardKey.One, PaperKey.Num1);
        HandleKey(KeyboardKey.Two, PaperKey.Num2);
        HandleKey(KeyboardKey.Three, PaperKey.Num3);
        HandleKey(KeyboardKey.Four, PaperKey.Num4);
        HandleKey(KeyboardKey.Five, PaperKey.Num5);
        HandleKey(KeyboardKey.Six, PaperKey.Num6);
        HandleKey(KeyboardKey.Seven, PaperKey.Num7);
        HandleKey(KeyboardKey.Eight, PaperKey.Num8);
        HandleKey(KeyboardKey.Nine, PaperKey.Num9);

        HandleKey(KeyboardKey.Kp0, PaperKey.Keypad0);
        HandleKey(KeyboardKey.Kp1, PaperKey.Keypad1);
        HandleKey(KeyboardKey.Kp2, PaperKey.Keypad2);
        HandleKey(KeyboardKey.Kp3, PaperKey.Keypad3);
        HandleKey(KeyboardKey.Kp4, PaperKey.Keypad4);
        HandleKey(KeyboardKey.Kp5, PaperKey.Keypad5);
        HandleKey(KeyboardKey.Kp6, PaperKey.Keypad6);
        HandleKey(KeyboardKey.Kp7, PaperKey.Keypad7);
        HandleKey(KeyboardKey.Kp8, PaperKey.Keypad8);
        HandleKey(KeyboardKey.Kp9, PaperKey.Keypad9);
        HandleKey(KeyboardKey.KpDecimal, PaperKey.KeypadDecimal);
        HandleKey(KeyboardKey.KpDivide, PaperKey.KeypadDivide);
        HandleKey(KeyboardKey.KpMultiply, PaperKey.KeypadMultiply);
        HandleKey(KeyboardKey.KpSubtract, PaperKey.KeypadMinus);
        HandleKey(KeyboardKey.KpAdd, PaperKey.KeypadPlus);
        HandleKey(KeyboardKey.KpEnter, PaperKey.KeypadEnter);
        HandleKey(KeyboardKey.KpEqual, PaperKey.KeypadEquals);
    }

    class RaylibClipboardHandler : IClipboardHandler
    {
        public string GetClipboardText() => Raylib.GetClipboardText_();
        public void SetClipboardText(string text) => Raylib.SetClipboardText(text);
    }

    static void HandleKey(KeyboardKey rayKey, PaperKey paperKey)
    {
        if (IsKeyPressed(rayKey))
            P.SetKeyState(paperKey, true);
        else if (IsKeyReleased(rayKey))
            P.SetKeyState(paperKey, false);
    }

    // Raylib has no grab/wait/help shapes, so those fall back to the pointing hand or the arrow.
    static MouseCursor MapCursor(PaperCursor c) => c switch
    {
        PaperCursor.Pointer or PaperCursor.Grab or PaperCursor.Grabbing => MouseCursor.PointingHand,
        PaperCursor.Text => MouseCursor.IBeam,
        PaperCursor.Crosshair => MouseCursor.Crosshair,
        PaperCursor.ResizeHorizontal => MouseCursor.ResizeEw,
        PaperCursor.ResizeVertical => MouseCursor.ResizeNs,
        PaperCursor.ResizeNWSE => MouseCursor.ResizeNwse,
        PaperCursor.ResizeNESW => MouseCursor.ResizeNesw,
        PaperCursor.ResizeAll => MouseCursor.ResizeAll,
        PaperCursor.NotAllowed => MouseCursor.NotAllowed,
        _ => MouseCursor.Default,
    };
}
