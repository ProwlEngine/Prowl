// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Editor.GUI.Panels;
using Prowl.OrigamiUI.Gizmo;
using Prowl.Quill;
using Prowl.Runtime;
using Prowl.Vector;

using Gizmo = Prowl.OrigamiUI.Gizmo;

namespace Prowl.Editor.GUI.SceneView;

/// <summary>
/// Immediate-mode transform handles for scene tools. Wraps Origami's
/// <see cref="Gizmo.TransformGizmo"/> so an editor can manipulate an arbitrary world point/transform
/// (not just a GameObject): e.g. a light probe, a spline knot, a bounds corner.
///
/// Each handle owns a <see cref="ControlID"/>, so it arbitrates against every other handle in the
/// viewport instead of unilaterally consuming input. Call a handle method from
/// <see cref="ISceneViewEditor.OnSceneInput"/> each frame (it applies the drag to the <c>ref</c>
/// values), then call <see cref="Draw"/> from <see cref="ISceneViewEditor.DrawOverlay"/> to render
/// the handles touched this frame. Each distinct <paramref name="id"/> keeps its own drag state
/// across frames.
///
/// Drags snap by the scene view header's toggles and increments, and holding Ctrl inverts the toggles.
/// </summary>
public static class TransformHandles
{
    private sealed class HandleState(TransformGizmoMode mode)
    {
        public readonly TransformGizmo Gizmo = new(mode);
        public TransformGizmoMode Mode = mode;

        // What the current drag turned out to be, zero until it gives its first result.
        public TransformGizmoMode DragMode;

        // Where the current move started, what the gizmo gave for it on the press, and how far it has gone after snapping.
        public Float3 MoveStart, MoveGrab, MoveApplied;
    }

    private static readonly Dictionary<string, HandleState> s_handles = [];
    private static readonly List<Gizmo.TransformGizmo> s_pending = [];

    private const Gizmo.TransformGizmoMode MoveModes = Gizmo.TransformGizmoMode.Translate | Gizmo.TransformGizmoMode.TranslateView;
    private const Gizmo.TransformGizmoMode RotateModes = Gizmo.TransformGizmoMode.Rotate | Gizmo.TransformGizmoMode.RotateView | Gizmo.TransformGizmoMode.Arcball;

    /// <summary>A 3-axis translation handle at <paramref name="position"/>. Returns true if it moved the
    /// point this frame; <paramref name="hot"/> is true while the handle is hovered or being dragged
    /// (callers should treat input as consumed and skip their own picking when hot).</summary>
    public static bool PositionHandle(HandleContext ctx, string id, ref Float3 position, out bool hot)
        => PositionHandle(ctx, id, ref position, Quaternion.Identity, true, out hot);

    /// <summary>As the other overload, with the handle's axes turned by <paramref name="axes"/>. A false
    /// <paramref name="snap"/> always gives the raw drag, for callers that snap it themselves, and returns true for as
    /// long as the drag lasts so they can snap again when Ctrl changes under a resting mouse.</summary>
    public static bool PositionHandle(HandleContext ctx, string id, ref Float3 position, Quaternion axes, bool snap, out bool hot)
    {
        Float3 scale = Float3.One;
        return DoTransform(ctx, id, Gizmo.TransformGizmoMode.Translate, Gizmo.TransformGizmo.GizmoOrientation.Local, ref position, ref axes, ref scale, snap, out hot);
    }

    /// A rotation handle pivoted at <paramref name="pivot"/>. Returns true if it rotated this frame; <paramref name="hot"/> is true while the handle is hovered or being dragged (callers should treat input as consumed and skip their own picking when hot).
    public static bool RotationHandle(HandleContext ctx, string id, Float3 pivot, ref Quaternion rotation, out bool hot)
    {
        Float3 scale = Float3.One;
        return DoTransform(ctx, id, Gizmo.TransformGizmoMode.Rotate, Gizmo.TransformGizmo.GizmoOrientation.Local, ref pivot, ref rotation, ref scale, true, out hot);
    }

    /// <summary>A full translate/rotate/scale handle. <paramref name="mode"/> selects which axes/planes show. Moving and
    /// rotating are along the world's axes or those of <paramref name="rotation"/> by <paramref name="orientation"/>, and
    /// scaling is along those of <paramref name="rotation"/> either way. Returns true
    /// if it changed this frame; <paramref name="hot"/> is true while the handle is hovered or being dragged (callers
    /// should treat input as consumed and skip their own picking when hot). A false <paramref name="snapMove"/> always
    /// gives the raw drag for moves, for callers that snap them themselves, and returns true for as long as a move lasts.
    /// Rotating and scaling still snap.</summary>
    public static bool TransformHandle(HandleContext ctx, string id, Gizmo.TransformGizmoMode mode, Gizmo.TransformGizmo.GizmoOrientation orientation,
                                       ref Float3 position, ref Quaternion rotation, ref Float3 scale, bool snapMove, out bool hot)
        => DoTransform(ctx, id, mode, orientation, ref position, ref rotation, ref scale, snapMove, out hot);

    /// <summary>Draw every handle driven this frame, then clear the pending set. Call from <c>DrawOverlay</c>.</summary>
    public static void Draw(Canvas canvas)
    {
        foreach (TransformGizmo g in s_pending) g.Draw(canvas);
        s_pending.Clear();
    }

    /// <summary>Forget a handle's cached gizmo + drag state (e.g. when its target is deleted).</summary>
    public static void Forget(string id)
    {
        s_handles.Remove(id);
    }

    private static bool DoTransform(HandleContext ctx, string id, Gizmo.TransformGizmoMode mode, Gizmo.TransformGizmo.GizmoOrientation orientation,
                                    ref Float3 position, ref Quaternion rotation, ref Float3 scale, bool snapMove, out bool hot)
    {
        hot = false;
        Camera camera = ctx.Camera;
        GameObject? camGo = camera.IsValid() ? camera.GameObject : null;
        if (camGo.IsNotValid()) return false;

        if (!s_handles.TryGetValue(id, out HandleState? state))
        {
            state = new HandleState(mode);
            s_handles[id] = state;
        }

        TransformGizmo g = state.Gizmo;
        if (state.Mode != mode)
        {
            // SetMode rebuilds the sub-gizmos (dropping drag state), so only call it on a real change.
            g.SetMode(mode);
            state.Mode = mode;
        }

        g.UpdateCamera(ctx.Viewport, camera.ViewMatrix, camera.ProjectionMatrix,
            camGo.Transform.Up, camGo.Transform.Forward, camGo.Transform.Right, camGo.Transform.Position);
        g.Orientation = orientation;
        g.SetTransform(position, rotation, scale);

        ControlID control = ctx.GetControlID(id);

        // Before the grab below, so a new drag never starts with the kind of the last one.
        if (!ctx.IsHot(control)) state.DragMode = 0;

        // The gizmo has one snapping switch for every kind of drag, so pick the toggle that matches the drag. A handle
        // with several kinds snaps by either toggle until its drag shows which it is. Moves never snap in the gizmo,
        // which rounds how far they went, but onto the world grid below.
        Gizmo.TransformGizmoMode active = state.DragMode != 0 ? state.DragMode : mode;
        bool rotates = (active & RotateModes) != 0 && SceneTools.RotationSnap != ctx.Ctrl;
        bool scales = (active & ~(MoveModes | RotateModes)) != 0 && SceneTools.GridSnap != ctx.Ctrl;
        g.Snapping = rotates || scales;
        g.SnapDistance = SceneTools.MoveSnap;
        g.SnapAngle = SceneTools.RotateSnap;
        g.SnapScale = SceneTools.ScaleSnap;
        g.IsShiftDown = ctx.Shift;
        // The grab decision comes from arbitration, never from the gizmo's own hover.
        g.IsMouseDown = ctx.TryBeginDrag(control);
        g.IsMouseUp = ctx.PrimaryUp;
        if (g.IsMouseDown)
        {
            state.MoveStart = position;
            state.MoveGrab = state.MoveApplied = Float3.Zero;
            // Nothing has dragged yet, and rounding here would hide the offset MoveGrab takes from this frame.
            g.Snapping = false;
        }

        GizmoResult? result = g.Update(ctx.MouseRay, ctx.MousePosition, ctx.Blocked);
        s_pending.Add(g);

        // The gizmo works out a drag from where it started every frame, so if a frame before this is known snapped by the
        // wrong toggle, the next one puts it right.
        if (result is { } first && ctx.IsHot(control) && state.DragMode == 0)
        {
            if (first.RotationDelta.HasValue) state.DragMode = Gizmo.TransformGizmoMode.Rotate;
            else if (first.ScaleDelta.HasValue) state.DragMode = Gizmo.TransformGizmoMode.ScaleAll;
            else if (first.TranslationDelta.HasValue) state.DragMode = Gizmo.TransformGizmoMode.Translate;
        }

        // IsOver is fresh from the Update above. Guarded on Blocked because TransformGizmo only clears
        // its hover inside the un-blocked branch, so a blocked frame leaves IsOver latched.
        // Depth 0: handles render over scene geometry, so they win overlaps instead of competing on centre depth.
        ctx.AddControl(control, g.IsOver && !ctx.Blocked ? 0f : float.MaxValue, 0f);
        ctx.TryEndDrag(control);

        hot = ctx.IsActive(control);

        if (!result.HasValue || !ctx.IsHot(control)) return false;
        GizmoResult r = result.Value;
        bool changed = false;
        if (r.TotalTranslation is { } total)
        {
            // A grab just past an arrow's tip counts from the tip, so the press already gives a small move.
            if (g.IsMouseDown) state.MoveGrab = total;
            total -= state.MoveGrab;
            Quaternion axes = orientation == Gizmo.TransformGizmo.GizmoOrientation.Global ? Quaternion.Identity : rotation;
            Float3 target = snapMove && SceneTools.GridSnap != ctx.Ctrl
                ? SceneViewPanel.SnapToGrid(state.MoveStart, total, SceneTools.MoveSnap, axes) - state.MoveStart
                : total;
            Float3 step = target - state.MoveApplied;
            position += step;
            state.MoveApplied = target;
            changed = !snapMove || !step.Equals(Float3.Zero);
        }
        if (r.RotationDelta is { } angle && r.RotationAxis is { } axis && angle != 0f)
        {
            rotation = Quaternion.AxisAngle(axis, angle) * rotation;
            changed = true;
        }
        if (r.ScaleDelta is { } scaleBy && !scaleBy.Equals(Float3.One)) { scale *= scaleBy; changed = true; }
        return changed;
    }
}
