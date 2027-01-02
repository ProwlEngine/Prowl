// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.PaperUI;
using Prowl.Runtime.Diagnostics;
using Prowl.Vector;

namespace Prowl.Runtime.GUI;

/// <summary>
/// Feeds engine <see cref="Input"/> state into a <see cref="Paper"/> instance. Call once per frame
/// per Paper, before <c>BeginFrame</c>. Multiple Paper instances can be fed in the same frame (the
/// editor's own UI and the game's UI rendered into the Game View render target, for example).
/// </summary>
public static class PaperInputBridge
{
    private static readonly (KeyCode Key, PaperKey Mapped)[] s_keyMap = BuildKeyMap();
    private static readonly Dictionary<KeyCode, PaperKey> s_toPaper = s_keyMap.ToDictionary(p => p.Key, p => p.Mapped);
    private static readonly Dictionary<PaperKey, KeyCode> s_fromPaper = s_keyMap.GroupBy(p => p.Mapped).ToDictionary(g => g.Key, g => g.First().Key);

    /// <summary>The Paper key for an engine key.</summary>
    public static bool TryGetPaperKey(KeyCode key, out PaperKey paperKey) => s_toPaper.TryGetValue(key, out paperKey);

    /// <summary>The engine key for a Paper key.</summary>
    public static bool TryGetKeyCode(PaperKey paperKey, out KeyCode key) => s_fromPaper.TryGetValue(paperKey, out key);

    /// <summary>Feeds this frame's pointer, fingers, wheel and keys into a Paper.</summary>
    /// <param name="paper">The Paper to feed.</param>
    /// <param name="pointerPos">The mouse, in the Paper's canvas units.</param>
    /// <param name="receivesInput">Whether the Paper can be reached at all. When not, whatever it held is let go.</param>
    /// <param name="touchScale">Canvas units per unit of <see cref="Input.GetTouch"/> and <see cref="Input.MousePosition"/> positions.</param>
    public static void Pump(Paper paper, Float2 pointerPos, bool receivesInput = true, float touchScale = 1f)
    {
        using FrameStatScope stats = FrameStats.Input.Scope();

        if (!receivesInput)
        {
            paper.CancelTouches();
            paper.SetPointerState(PaperMouseBtn.Unknown, -1f, -1f, false, true);
            paper.SetPointerState(PaperMouseBtn.Left, -1f, -1f, false, false);
            paper.SetPointerState(PaperMouseBtn.Right, -1f, -1f, false, false);
            paper.SetPointerState(PaperMouseBtn.Middle, -1f, -1f, false, false);
            return;
        }

        PumpTouches(paper, touchScale);
        if (!Input.IsMouseFromTouch && Input.TouchCount == 0)
            PumpMouse(paper, pointerPos, touchScale);

        float wheelDelta = Input.MouseWheelDelta;
        if (wheelDelta != 0)
            paper.SetPointerWheel(wheelDelta);
        float wheelDeltaX = Input.MouseWheelDeltaX;
        if (wheelDeltaX != 0)
            paper.SetPointerWheelX(wheelDeltaX);

        PumpKeys(paper);
    }

    private static void PumpMouse(Paper paper, Float2 pointerPos, float scale)
    {
        pointerPos = ApplyPointerWrap(paper, pointerPos, scale);
        float x = pointerPos.X;
        float y = pointerPos.Y;
        paper.SetPointerState(PaperMouseBtn.Unknown, x, y, false, true);

        PumpButton(paper, 0, PaperMouseBtn.Left, x, y);
        PumpButton(paper, 1, PaperMouseBtn.Right, x, y);
        PumpButton(paper, 2, PaperMouseBtn.Middle, x, y);
    }

    private static void PumpTouches(Paper paper, float scale)
    {
        for (int i = 0; i < Input.TouchCount; i++)
        {
            Touch touch = Input.GetTouch(i);
            FeedTouch(paper, touch, touch.Position * scale);
        }
        CancelLostTouches(paper);
    }

    /// <summary>Feeds what a finger did this frame into a Paper.</summary>
    /// <param name="paper">The Paper to feed.</param>
    /// <param name="touch">The finger.</param>
    /// <param name="position">Where it is, in the Paper's canvas units.</param>
    public static void FeedTouch(Paper paper, in Touch touch, Float2 position)
    {
        if (touch.Phase == TouchPhase.Began) paper.TouchDown(touch.Id, position);
        else if (touch.Phase == TouchPhase.Ended) paper.TouchUp(touch.Id, position);
        else paper.TouchMove(touch.Id, position);
    }

    /// <summary>Cancels the fingers a Paper still holds that are no longer on the screen, for one that missed them lifting.</summary>
    public static void CancelLostTouches(Paper paper)
    {
        for (int i = paper.TouchCount - 1; i >= 0; i--)
        {
            long id = paper.GetTouch(i).Id;
            if (!IsOnScreen(id)) paper.TouchCancel(id);
        }
    }

    private static bool IsOnScreen(long id)
    {
        for (int i = 0; i < Input.TouchCount; i++)
            if (Input.GetTouch(i).Id == id) return true;
        return false;
    }

    /// <summary>Feeds this frame's key presses, releases and typed characters into a Paper.</summary>
    public static void PumpKeys(Paper paper)
    {
        // InputString is read non-destructively, so every Paper and any user UI sees the same characters.
        foreach (char ch in Input.InputString)
            paper.AddInputCharacter(ch.ToString());

        foreach ((KeyCode key, PaperKey mapped) in s_keyMap)
        {
            if (Input.GetKeyDown(key))
                paper.SetKeyState(mapped, true);
            else if (Input.GetKeyUp(key))
                paper.SetKeyState(mapped, false);
        }
    }

    /// <summary>Releases every key a Paper still holds, for one losing the keyboard mid press so it stops repeating.</summary>
    public static void ReleaseKeys(Paper paper)
    {
        foreach ((KeyCode _, PaperKey mapped) in s_keyMap)
            if (paper.IsKeyDown(mapped))
                paper.SetKeyState(mapped, false);
    }

    /// <summary>
    /// Honour <see cref="Paper.WantsPointerWrap"/>: while a widget is mid-drag, teleport the OS cursor
    /// to the opposite window edge instead of letting it run out of screen. Paper is told the jump so
    /// <see cref="Paper.PointerDelta"/> stays continuous, and the widget never learns it happened.
    /// </summary>
    private static Float2 ApplyPointerWrap(Paper paper, Float2 pointerPos, float scale)
    {
        if (!paper.TryWrapPointer(pointerPos, paper.Width, paper.Height, out Float2 wrapped))
            return pointerPos;

        Input.MousePosition = new Int2((int)(wrapped.X / scale), (int)(wrapped.Y / scale));
        return wrapped;
    }

    private static void PumpButton(Paper paper, int button, PaperMouseBtn btn, float x, float y)
    {
        if (Input.GetMouseButtonDown(button))
            paper.SetPointerState(btn, x, y, true, false);
        if (Input.GetMouseButtonUp(button))
            paper.SetPointerState(btn, x, y, false, false);
    }

    // Nearly every KeyCode name matches a PaperKey name, so the map is built by name once and the
    // handful of names that differ are overridden afterwards.
    private static (KeyCode, PaperKey)[] BuildKeyMap()
    {
        var map = new Dictionary<KeyCode, PaperKey>();

        foreach (KeyCode k in Enum.GetValues<KeyCode>())
            if (k != KeyCode.Unknown && Enum.TryParse(k.ToString(), out PaperKey mapped))
                map[k] = mapped;

        map[KeyCode.Equal] = PaperKey.Equals;
        map[KeyCode.BackSlash] = PaperKey.Backslash;
        map[KeyCode.GraveAccent] = PaperKey.Grave;
        map[KeyCode.KeypadEqual] = PaperKey.KeypadEquals;

        map[KeyCode.Number0] = PaperKey.Num0;
        map[KeyCode.Number1] = PaperKey.Num1;
        map[KeyCode.Number2] = PaperKey.Num2;
        map[KeyCode.Number3] = PaperKey.Num3;
        map[KeyCode.Number4] = PaperKey.Num4;
        map[KeyCode.Number5] = PaperKey.Num5;
        map[KeyCode.Number6] = PaperKey.Num6;
        map[KeyCode.Number7] = PaperKey.Num7;
        map[KeyCode.Number8] = PaperKey.Num8;
        map[KeyCode.Number9] = PaperKey.Num9;

        map[KeyCode.KeypadSubtract] = PaperKey.KeypadMinus;
        map[KeyCode.KeypadAdd] = PaperKey.KeypadPlus;

        map[KeyCode.ShiftLeft] = PaperKey.LeftShift;
        map[KeyCode.ShiftRight] = PaperKey.RightShift;
        map[KeyCode.AltLeft] = PaperKey.LeftAlt;
        map[KeyCode.AltRight] = PaperKey.RightAlt;
        map[KeyCode.ControlLeft] = PaperKey.LeftControl;
        map[KeyCode.ControlRight] = PaperKey.RightControl;
        map[KeyCode.SuperLeft] = PaperKey.LeftSuper;
        map[KeyCode.SuperRight] = PaperKey.RightSuper;

        return [.. map.Select(kv => (kv.Key, kv.Value))];
    }
}
