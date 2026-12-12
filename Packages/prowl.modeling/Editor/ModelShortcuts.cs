// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Runtime;

namespace Prowl.Editor.Modeling;

internal static class ModelShortcuts
{
    [InitializeOnLoad]
    public static void Register()
    {
        ShortcutManager.RegisterGroup("MeshEdit", "Mesh Editor", 31);
        ShortcutManager.RegisterGroup("ModelEdit", "Model Editor", 32);

        ShortcutManager.Register("MeshEdit/VertexMode", "Vertex Mode", KeyCode.Number1);
        ShortcutManager.Register("MeshEdit/EdgeMode", "Edge Mode", KeyCode.Number2);
        ShortcutManager.Register("MeshEdit/FaceMode", "Face Mode", KeyCode.Number3);
        ShortcutManager.Register("MeshEdit/SelectAll", "Select All Elements", KeyCode.A);
        ShortcutManager.Register("MeshEdit/SelectNone", "Select No Elements", KeyCode.A, alt: true);
        ShortcutManager.Register("MeshEdit/Invert", "Invert Element Selection", KeyCode.I, ctrl: true);
        ShortcutManager.Register("MeshEdit/More", "Select More", KeyCode.Equal, ctrl: true);
        ShortcutManager.Register("MeshEdit/Less", "Select Less", KeyCode.Minus, ctrl: true);
        ShortcutManager.Register("MeshEdit/Linked", "Select Linked", KeyCode.L, ctrl: true);
        ShortcutManager.Register("MeshEdit/Similar", "Select Similar", KeyCode.G, shift: true);
        ShortcutManager.Register("MeshEdit/XRay", "X Ray", KeyCode.Z, alt: true);
        ShortcutManager.Register("MeshEdit/Hide", "Hide Elements", KeyCode.H);
        ShortcutManager.Register("MeshEdit/HideUnselected", "Hide Unselected Elements", KeyCode.H, shift: true);
        ShortcutManager.Register("MeshEdit/Reveal", "Reveal Elements", KeyCode.H, alt: true);
        ShortcutManager.Register("MeshEdit/Frame", "Frame Selected Elements", KeyCode.Home);
        ShortcutManager.Register("MeshEdit/Fill", "Fill", KeyCode.F);
        ShortcutManager.Register("MeshEdit/Grab", "Grab", KeyCode.G);
        ShortcutManager.Register("MeshEdit/Extrude", "Extrude Region", KeyCode.E);
        ShortcutManager.Register("MeshEdit/Bevel", "Bevel", KeyCode.B, ctrl: true);
        ShortcutManager.Register("MeshEdit/BevelPoints", "Bevel Points", KeyCode.B, ctrl: true, shift: true);
        ShortcutManager.Register("MeshEdit/ExtrudeMenu", "Extrude Menu", KeyCode.E, alt: true);
        ShortcutManager.Register("MeshEdit/ShrinkFatten", "Shrink Fatten", KeyCode.S, alt: true);
        ShortcutManager.Register("MeshEdit/ToSphere", "To Sphere", KeyCode.S, shift: true, alt: true);
        ShortcutManager.Register("MeshEdit/Split", "Split", KeyCode.Y);
        ShortcutManager.Register("MeshEdit/LoopCut", "Loop Cut", KeyCode.R, ctrl: true);
        ShortcutManager.Register("MeshEdit/Knife", "Knife", KeyCode.K);
        ShortcutManager.Register("MeshEdit/SnapToBrushes", "Snap To Brushes", KeyCode.Tab, shift: true);
        ShortcutManager.Register("MeshEdit/Proportional", "Proportional Editing", KeyCode.O);
        ShortcutManager.Register("ModelEdit/Toggle", "Model Edit Mode", KeyCode.Tab);
        ShortcutManager.Register("ModelEdit/Join", "Join Model Objects", KeyCode.J, ctrl: true);
        ShortcutManager.Register("ModelEdit/Add", "Add Model Object", KeyCode.A, shift: true);
        ShortcutManager.Register("ModelEdit/Apply", "Apply Transform", KeyCode.A, ctrl: true);
        ShortcutManager.Register("ModelEdit/ClearLocation", "Clear Location", KeyCode.G, alt: true);
        ShortcutManager.Register("ModelEdit/ClearRotation", "Clear Rotation", KeyCode.R, alt: true);
        ShortcutManager.Register("ModelEdit/ClearScale", "Clear Scale", KeyCode.S, alt: true);
        ShortcutManager.Register("MeshEdit/Inset", "Inset Faces", KeyCode.I);
        ShortcutManager.Register("MeshEdit/Triangulate", "Triangulate Faces", KeyCode.T, ctrl: true);
        ShortcutManager.Register("MeshEdit/TrisToQuads", "Triangles To Quads", KeyCode.J, alt: true);
        ShortcutManager.Register("MeshEdit/Bridge", "Bridge Faces", KeyCode.Unknown);
        ShortcutManager.Register("MeshEdit/EdgeMenu", "Edge Menu", KeyCode.E, ctrl: true);
        ShortcutManager.Register("MeshEdit/Symmetrize", "Symmetrize", KeyCode.M, ctrl: true, shift: true);
        ShortcutManager.Register("MeshEdit/MergeByDistance", "Merge By Distance", KeyCode.M, shift: true);
        ShortcutManager.Register("MeshEdit/Separate", "Separate", KeyCode.P);
        ShortcutManager.Register("MeshEdit/Smooth", "Smooth", KeyCode.Unknown);
        ShortcutManager.Register("MeshEdit/SnapMenu", "Snap Menu", KeyCode.S, shift: true);
        ShortcutManager.Register("MeshEdit/Dissolve", "Dissolve", KeyCode.X, ctrl: true);
        ShortcutManager.Register("MeshEdit/LimitedDissolve", "Limited Dissolve", KeyCode.X, ctrl: true, shift: true);
        ShortcutManager.Register("MeshEdit/DeleteMenu", "Delete", KeyCode.X);
        ShortcutManager.Register("MeshEdit/Rip", "Rip", KeyCode.V);
        ShortcutManager.Register("MeshEdit/Slide", "Slide", KeyCode.V, shift: true);
        ShortcutManager.Register("MeshEdit/Crease", "Crease", KeyCode.E, shift: true);
        ShortcutManager.Register("MeshEdit/Duplicate", "Duplicate", KeyCode.D, shift: true);
        ShortcutManager.Register("MeshEdit/Unwrap", "Unwrap", KeyCode.U);
        ShortcutManager.Register("MeshEdit/DrawLine", "Draw Lines", KeyCode.L, alt: true);
        ShortcutManager.Register("MeshEdit/DrawQuads", "Draw Quads", KeyCode.Q, alt: true);
        ShortcutManager.Register("MeshEdit/PickLinked", "Select Linked Under Mouse", KeyCode.L);
        ShortcutManager.Register("MeshEdit/UnpickLinked", "Deselect Linked Under Mouse", KeyCode.L, shift: true);
        ShortcutManager.Register("MeshEdit/DeleteFace", "Delete Face", KeyCode.Delete, ctrl: true);
        ShortcutManager.Register("MeshEdit/Merge", "Merge", KeyCode.M);
        ShortcutManager.Register("MeshEdit/Connect", "Connect Points", KeyCode.J);
        ShortcutManager.Register("MeshEdit/Flatten", "Flatten", KeyCode.F, shift: true);
        ShortcutManager.Register("MeshEdit/Rotate", "Rotate", KeyCode.R);
        ShortcutManager.Register("MeshEdit/Scale", "Scale", KeyCode.S);
    }
}
