// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Runtime.Windowing.Win32;

/// <summary>Maps Win32 scancodes to <see cref="KeyCode"/>s, using the table GLFW builds in createKeyTables.</summary>
internal static class Win32Keys
{
    public const int Last = (int)KeyCode.Menu;

    private static readonly KeyCode[] s_keycodes = CreateTable();

    /// <summary>The key with the given scancode (the low byte plus the extended-key bit), or Unknown.</summary>
    public static KeyCode FromScancode(int scancode) =>
        scancode >= 0 && scancode < s_keycodes.Length ? s_keycodes[scancode] : KeyCode.Unknown;

    /// <summary>Builds the scancode table.</summary>
    private static KeyCode[] CreateTable()
    {
        var k = new KeyCode[512];
        Array.Fill(k, KeyCode.Unknown);

        k[0x00B] = KeyCode.Number0;
        k[0x002] = KeyCode.Number1;
        k[0x003] = KeyCode.Number2;
        k[0x004] = KeyCode.Number3;
        k[0x005] = KeyCode.Number4;
        k[0x006] = KeyCode.Number5;
        k[0x007] = KeyCode.Number6;
        k[0x008] = KeyCode.Number7;
        k[0x009] = KeyCode.Number8;
        k[0x00A] = KeyCode.Number9;
        k[0x01E] = KeyCode.A;
        k[0x030] = KeyCode.B;
        k[0x02E] = KeyCode.C;
        k[0x020] = KeyCode.D;
        k[0x012] = KeyCode.E;
        k[0x021] = KeyCode.F;
        k[0x022] = KeyCode.G;
        k[0x023] = KeyCode.H;
        k[0x017] = KeyCode.I;
        k[0x024] = KeyCode.J;
        k[0x025] = KeyCode.K;
        k[0x026] = KeyCode.L;
        k[0x032] = KeyCode.M;
        k[0x031] = KeyCode.N;
        k[0x018] = KeyCode.O;
        k[0x019] = KeyCode.P;
        k[0x010] = KeyCode.Q;
        k[0x013] = KeyCode.R;
        k[0x01F] = KeyCode.S;
        k[0x014] = KeyCode.T;
        k[0x016] = KeyCode.U;
        k[0x02F] = KeyCode.V;
        k[0x011] = KeyCode.W;
        k[0x02D] = KeyCode.X;
        k[0x015] = KeyCode.Y;
        k[0x02C] = KeyCode.Z;

        k[0x028] = KeyCode.Apostrophe;
        k[0x02B] = KeyCode.BackSlash;
        k[0x033] = KeyCode.Comma;
        k[0x00D] = KeyCode.Equal;
        k[0x029] = KeyCode.GraveAccent;
        k[0x01A] = KeyCode.LeftBracket;
        k[0x00C] = KeyCode.Minus;
        k[0x034] = KeyCode.Period;
        k[0x01B] = KeyCode.RightBracket;
        k[0x027] = KeyCode.Semicolon;
        k[0x035] = KeyCode.Slash;
        k[0x056] = KeyCode.World2;

        k[0x00E] = KeyCode.Backspace;
        k[0x153] = KeyCode.Delete;
        k[0x14F] = KeyCode.End;
        k[0x01C] = KeyCode.Enter;
        k[0x001] = KeyCode.Escape;
        k[0x147] = KeyCode.Home;
        k[0x152] = KeyCode.Insert;
        k[0x15D] = KeyCode.Menu;
        k[0x151] = KeyCode.PageDown;
        k[0x149] = KeyCode.PageUp;
        k[0x045] = KeyCode.Pause;
        k[0x039] = KeyCode.Space;
        k[0x00F] = KeyCode.Tab;
        k[0x03A] = KeyCode.CapsLock;
        k[0x145] = KeyCode.NumLock;
        k[0x046] = KeyCode.ScrollLock;
        k[0x03B] = KeyCode.F1;
        k[0x03C] = KeyCode.F2;
        k[0x03D] = KeyCode.F3;
        k[0x03E] = KeyCode.F4;
        k[0x03F] = KeyCode.F5;
        k[0x040] = KeyCode.F6;
        k[0x041] = KeyCode.F7;
        k[0x042] = KeyCode.F8;
        k[0x043] = KeyCode.F9;
        k[0x044] = KeyCode.F10;
        k[0x057] = KeyCode.F11;
        k[0x058] = KeyCode.F12;
        k[0x064] = KeyCode.F13;
        k[0x065] = KeyCode.F14;
        k[0x066] = KeyCode.F15;
        k[0x067] = KeyCode.F16;
        k[0x068] = KeyCode.F17;
        k[0x069] = KeyCode.F18;
        k[0x06A] = KeyCode.F19;
        k[0x06B] = KeyCode.F20;
        k[0x06C] = KeyCode.F21;
        k[0x06D] = KeyCode.F22;
        k[0x06E] = KeyCode.F23;
        k[0x076] = KeyCode.F24;
        k[0x038] = KeyCode.AltLeft;
        k[0x01D] = KeyCode.ControlLeft;
        k[0x02A] = KeyCode.ShiftLeft;
        k[0x15B] = KeyCode.SuperLeft;
        k[0x137] = KeyCode.PrintScreen;
        k[0x138] = KeyCode.AltRight;
        k[0x11D] = KeyCode.ControlRight;
        k[0x036] = KeyCode.ShiftRight;
        k[0x15C] = KeyCode.SuperRight;
        k[0x150] = KeyCode.Down;
        k[0x14B] = KeyCode.Left;
        k[0x14D] = KeyCode.Right;
        k[0x148] = KeyCode.Up;

        k[0x052] = KeyCode.Keypad0;
        k[0x04F] = KeyCode.Keypad1;
        k[0x050] = KeyCode.Keypad2;
        k[0x051] = KeyCode.Keypad3;
        k[0x04B] = KeyCode.Keypad4;
        k[0x04C] = KeyCode.Keypad5;
        k[0x04D] = KeyCode.Keypad6;
        k[0x047] = KeyCode.Keypad7;
        k[0x048] = KeyCode.Keypad8;
        k[0x049] = KeyCode.Keypad9;
        k[0x04E] = KeyCode.KeypadAdd;
        k[0x053] = KeyCode.KeypadDecimal;
        k[0x135] = KeyCode.KeypadDivide;
        k[0x11C] = KeyCode.KeypadEnter;
        k[0x059] = KeyCode.KeypadEqual;
        k[0x037] = KeyCode.KeypadMultiply;
        k[0x04A] = KeyCode.KeypadSubtract;
        return k;
    }
}
