// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Runtime;

namespace Prowl.Editor.GUI.SceneView.Editors;

internal static class CSGShortcuts
{
    [InitializeOnLoad]
    public static void Register()
    {
        ShortcutManager.RegisterGroup("CSG", "CSG", 30);

        ShortcutManager.Register("CSG/ModeSelect", "Select Tool", KeyCode.Number1, alt: true);
        ShortcutManager.Register("CSG/ModeCreate", "Create Tool", KeyCode.Number2, alt: true);
        ShortcutManager.Register("CSG/ModeEdit", "Edit Tool", KeyCode.Number3, alt: true);
        ShortcutManager.Register("CSG/ModeSurface", "Surface Tool", KeyCode.Number4, alt: true);
        ShortcutManager.Register("CSG/SetAdditive", "Set Additive", KeyCode.Equal);
        ShortcutManager.Register("CSG/SetSubtractive", "Set Subtractive", KeyCode.Minus);
        ShortcutManager.Register("CSG/SetIntersecting", "Set Intersecting", KeyCode.BackSlash);
        ShortcutManager.Register("CSG/SetPassThrough", "Set Pass Through", KeyCode.Slash);
        ShortcutManager.Register("CSG/SnapToGrid", "Snap Selection To Grid", KeyCode.End, ctrl: true);
        ShortcutManager.Register("CSG/FlipX", "Flip On X", KeyCode.X, ctrl: true, alt: true);
        ShortcutManager.Register("CSG/FlipY", "Flip On Y", KeyCode.Y, ctrl: true, alt: true);
        ShortcutManager.Register("CSG/FlipZ", "Flip On Z", KeyCode.Z, ctrl: true, alt: true);
        ShortcutManager.Register("CSG/RotateLeft", "Rotate Anticlockwise", KeyCode.Comma, ctrl: true);
        ShortcutManager.Register("CSG/RotateRight", "Rotate Clockwise", KeyCode.Period, ctrl: true);
        ShortcutManager.Register("CSG/Hide", "Hide Selected", KeyCode.H);
        ShortcutManager.Register("CSG/HideUnselected", "Hide Unselected", KeyCode.H, ctrl: true);
        ShortcutManager.Register("CSG/ToggleVisibility", "Toggle Visibility", KeyCode.H, shift: true);
        ShortcutManager.Register("CSG/UnhideAll", "Unhide All", KeyCode.U);
        ShortcutManager.Register("CSG/HalveGrid", "Halve Grid", KeyCode.LeftBracket);
        ShortcutManager.Register("CSG/DoubleGrid", "Double Grid", KeyCode.RightBracket);
        ShortcutManager.Register("CSG/NudgeLeft", "Nudge Left", KeyCode.Left, ctrl: true, shift: true);
        ShortcutManager.Register("CSG/NudgeRight", "Nudge Right", KeyCode.Right, ctrl: true, shift: true);
        ShortcutManager.Register("CSG/NudgeBack", "Nudge Back", KeyCode.Down, ctrl: true, shift: true);
        ShortcutManager.Register("CSG/NudgeForward", "Nudge Forward", KeyCode.Up, ctrl: true, shift: true);
        ShortcutManager.Register("CSG/NudgeDown", "Nudge Down", KeyCode.PageDown, ctrl: true, shift: true);
        ShortcutManager.Register("CSG/NudgeUp", "Nudge Up", KeyCode.PageUp, ctrl: true, shift: true);
        ShortcutManager.Register("CSG/Smear", "Paint Surface Look (hold)", KeyCode.G);
        ShortcutManager.Register("CSG/ClipSwapSide", "Swap Kept Side", KeyCode.Tab);
        ShortcutManager.Register("CSG/Confirm", "Confirm Cut or Shape", KeyCode.Enter);
        ShortcutManager.Register("CSG/RepeatClone", "Repeat Last Clone", KeyCode.D, ctrl: true, shift: true);
        ShortcutManager.Register("CSG/GroupSelection", "Group Selection", KeyCode.G, ctrl: true);
        ShortcutManager.Register("CSG/Earlier", "Move Earlier in CSG Order", KeyCode.LeftBracket, ctrl: true);
        ShortcutManager.Register("CSG/Later", "Move Later in CSG Order", KeyCode.RightBracket, ctrl: true);
        ShortcutManager.Register("CSG/ShapeBox", "Draw Box", KeyCode.B);
        ShortcutManager.Register("CSG/ShapeCylinder", "Draw Cylinder", KeyCode.C);
        ShortcutManager.Register("CSG/ShapeSphere", "Draw Sphere", KeyCode.K);
        ShortcutManager.Register("CSG/ShapeLinearStairs", "Draw Stairs", KeyCode.L);
        ShortcutManager.Register("CSG/ShapeSpiralStairs", "Draw Spiral Stairs", KeyCode.P);
        ShortcutManager.Register("CSG/ShapeRoom", "Draw Room", KeyCode.O);
        ShortcutManager.Register("CSG/ShapePolygon", "Draw Polygon", KeyCode.N);
    }
}
