// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Prowl.Editor.Core;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>The terrain path tool's choices, kept between editor sessions.</summary>
public sealed class TerrainSplineToolSettings
{
    /// <summary>Whether a dragged point follows the ground rather than keeping its height.</summary>
    public bool SnapToGround { get; set; } = true;
}

/// <summary>
/// Draws the selected terrain paths on the ground and edits their points: click one to pick it, drag it to move it,
/// Shift+click the ground to add one, press Delete to remove the one picked and Escape to let go of it. The one picked has
/// move arrows of its own, in place of the object's. <see cref="TerrainSceneEditor"/> edits the path picked in a terrain's
/// stack the same way.
/// </summary>
[ComponentSceneTool(typeof(TerrainSplineStamp))]
public class TerrainSplineSceneEditor : SceneTool
{
    private const string PointControl = nameof(TerrainSplineSceneEditor) + "/Point";
    private const string AddControl = nameof(TerrainSplineSceneEditor) + "/Add";
    private const string MoveControl = nameof(TerrainSplineSceneEditor) + "/Move";
    private const float GrabPixels = 14f;

    // How far from a point the cursor is still on its dot, in pixels
    private const float DotPixels = 7f;

    // How far off the ground a point is before a line leads down to the spot beneath it, in metres
    private const float DropLineFrom = 0.25f;

    // How far a press moves before it drags the point rather than only picking it
    private const float ClickPixels = 3f;

    // The stamp whose point is picked and which, by identifier and index as an undo gives a stamp other points
    private static (Guid Stamp, int Point) s_picked;

    // The point the move arrows stood at last, as a pick, shared as the arrows are
    private static (Guid Stamp, int Point) s_moved;

    // The points of the path being drawn and the ground beneath them, kept as they are looked up every frame
    private static Float3[] s_places = [];
    private static bool[] s_onTerrain = [];
    private static float[] s_ground = [];
    private static Float3?[] s_feet = [];

    private readonly List<TerrainSplineStamp> _paths = [];

    private static TerrainSplineToolSettings Tool => SceneToolManager.Settings<TerrainSplineToolSettings>();

    public override string Name => "Terrain Path";

    public override string Icon => EditorIcons.Road;

    /// <summary>The point of a path that is picked, -1 for none.</summary>
    internal static int PickedPoint(TerrainSplineStamp path) => s_picked.Stamp == path.Identifier && s_picked.Point < path.Points.Count ? s_picked.Point : -1;

    /// <summary>Picks a point of a path in the inspector and the scene view.</summary>
    internal static void Pick(TerrainSplineStamp path, int point) => s_picked = (path.Identifier, point);

    /// <summary>Lets go of the picked point unless it is one of a path that goes on being edited, empty for none.</summary>
    internal static void LetGo(Guid except)
    {
        if (s_picked.Stamp != except)
            s_picked = default;
    }

    /// <summary>Sits out while the terrain's Stamps tab edits the paths of the terrain's own object.</summary>
    public override bool IsAvailable(SceneToolContext ctx)
    {
        GameObject? active = ctx.ActiveObject;
        return TerrainEditor.ActiveTab != TerrainTab.Stamps || active.IsNotValid() || active.GetComponent<TerrainComponent>().IsNotValid();
    }

    /// <summary>Hides the object's arrows while a point of a spline on the active object is picked.</summary>
    public override bool SuppressTransformGizmo
    {
        get
        {
            if (s_picked.Stamp == Guid.Empty || Selection.ActiveObject is not GameObject go || go.IsNotValid())
                return false;
            if (go.GetComponents() is IReadOnlyList<Component> components)
                for (int i = 0; i < components.Count; i++)
                    if (components[i] is TerrainSplineStamp path && PickedPoint(path) >= 0)
                        return true;
            return false;
        }
    }

    /// <summary>Lets go of the picked point, so Delete goes back to deleting the object.</summary>
    public override void OnDeactivated()
    {
        LetGo(except: Guid.Empty);
        TransformHandles.Forget(MoveControl);
    }

    /// <summary>Adds the ground snapping toggle after the transform tools.</summary>
    public override void OnToolStripGUI(SceneToolContext ctx, Paper paper, string id) => DrawSnapToolStripButton(paper, id);

    /// <summary>Draws the toggle for whether dragged points follow the ground.</summary>
    internal static void DrawSnapToolStripButton(Paper paper, string id)
    {
        using (EditorGUI.ToolStripGroup(paper, $"{id}_snap_grp"))
            EditorGUI.ToolStripButton(paper, $"{id}_snap", EditorIcons.Magnet_I, "Follow Ground While Dragging", Tool.SnapToGround, () => Tool.SnapToGround = !Tool.SnapToGround);
    }

    /// <summary>Edits the active object's paths and draws those of every selected one.</summary>
    public override void OnSceneInput(SceneToolContext ctx)
    {
        TerrainStampPreview preview = ctx.State<TerrainStampPreview>();
        preview.Begin();
        GameObject? active = ctx.ActiveObject;
        foreach (GameObject go in ctx.SelectedObjects)
        {
            if (go.IsNotValid()) continue;
            _paths.Clear();
            if (go.GetComponents() is IReadOnlyList<Component> components)
                for (int i = 0; i < components.Count; i++)
                    if (components[i] is TerrainSplineStamp found)
                        _paths.Add(found);
            if (_paths.Count == 0) continue;
            TerrainComponent? terrain = TerrainStampCommands.FindTerrain(go);
            bool editing = ReferenceEquals(go, active);
            if (editing)
            {
                foreach (TerrainSplineStamp path in _paths)
                    HandlePointKeys(ctx.Handles, path);
                EditPoints(ctx.Handles, terrain, CollectionsMarshal.AsSpan(_paths));
            }
            foreach (TerrainSplineStamp path in _paths)
            {
                int picked = editing ? PickedPoint(path) : -1;
                preview.Draw(ctx.Draw, terrain, path, picked >= 0 ? TerrainStampCommands.PointOf(path, picked) : path.Transform.Position);
                if (editing)
                    DrawPointHandles(ctx.Handles, terrain, path, preview);
            }
        }
    }

    /// <summary>Draws the picked point's arrows, labels the paths and numbers their points.</summary>
    public override void OnDrawOverlay(SceneToolContext ctx, Quill.Canvas canvas)
    {
        ctx.Draw.Replay(canvas);
        TransformHandles.Draw(canvas);
        ctx.State<TerrainStampPreview>().DrawLabels(ctx, canvas);
    }

    /// <summary>Has Delete remove a path's picked point and Escape let go of it. True where one is picked and took a key.</summary>
    internal static bool HandlePointKeys(HandleContext ctx, TerrainSplineStamp path)
    {
        int picked = PickedPoint(path);
        if (picked < 0 || ctx.Hot.IsValid)
            return false;
        if (ctx.KeyDown(KeyCode.Escape))
        {
            s_picked = default;
            return true;
        }
        if (!ctx.KeyDown(KeyCode.Delete) && !ctx.KeyDown(KeyCode.Backspace) && !ctx.IsPressed("Edit/Delete"))
            return false;
        // Taken even when the path has no point to spare, or the key would go on to delete the whole object
        if (TerrainStampCommands.RemovePoint(path, picked))
            Pick(path, Math.Min(picked, path.Points.Count - 1));
        return true;
    }

    /// <summary>
    /// Picks, drags and adds points of some paths over a terrain, at least one path. True while a point is picked, which has
    /// the move arrows.
    /// </summary>
    internal static bool EditPoints(HandleContext ctx, TerrainComponent? terrain, ReadOnlySpan<TerrainSplineStamp> paths)
    {
        TerrainSplineStamp target = paths[0];
        foreach (TerrainSplineStamp path in paths)
            if (PickedPoint(path) >= 0)
                target = path;
        int picked = PickedPoint(target);
        if (s_moved != (target.Identifier, picked))
        {
            s_moved = (target.Identifier, picked);
            TransformHandles.Forget(MoveControl);
        }
        if (picked >= 0)
        {
            Float3 at = TerrainStampCommands.PointOf(target, picked);
            if (TransformHandles.PositionHandle(ctx, MoveControl, ref at, out _))
                TerrainStampCommands.MovePoint(target, picked, at);
        }

        foreach (TerrainSplineStamp path in paths)
        {
            for (int i = 0; i < path.Points.Count; i++)
            {
                ControlID id = ControlOf(ctx, path, i);
                Float3 place = TerrainStampCommands.PointOf(path, i);
                float distance = ctx.DistanceToPoint(place, GrabPixels);
                // Dots stay below depth 0 so they win over the 0-depth move arrows while nearer dots still beat farther ones. Arrows
                // start at the picked point, which goes on following the ground where it is dragged itself.
                bool onDot = distance <= DotPixels || i == PickedPoint(path) && distance < float.MaxValue;
                ctx.AddControl(id, onDot ? 0f : distance, -1f / (1f + MathF.Max(ctx.DepthOf(place), 0f)));
                ctx.RequestCursor(id, PaperCursor.Grab);
                if (ctx.TryBeginDrag(id))
                    Pick(path, i);
                Drag(ctx, id, terrain, path, i);
                ctx.TryEndDrag(id);
            }
        }

        // The press that adds a point also drags it
        ControlID add = ctx.GetControlID(AddControl);
        if (ctx.IsHot(add))
        {
            Drag(ctx, add, terrain, target, PickedPoint(target));
            ctx.TryEndDrag(add);
        }
        else if (ctx.Shift && !ctx.Blocked && FindUnder(ctx, terrain, target, target.Transform.Position.Y, onGround: true) is { } spot)
        {
            ctx.AddControl(add, HandleContext.BodyDistance, ctx.DepthOf(spot));
            if (ctx.IsActive(add))
                ctx.Draw.Dot(spot, EditorTheme.WithAlpha(TerrainStampGUI.ColorOf(target), 160), 8f, HandleCap.Circle);
            if (ctx.TryBeginDrag(add) && TerrainStampCommands.InsertPoint(target, spot) is >= 0 and int added)
                Pick(target, added);
        }
        return PickedPoint(target) >= 0;
    }

    // The same however many paths are edited along with it, so drawing finds the control editing registered
    private static ControlID ControlOf(HandleContext ctx, TerrainSplineStamp path, int point) => ctx.GetControlID(PointControl, HashCode.Combine(path.Identifier, point));

    // Records only on frames that move the point, which the held mouse makes one undo step of
    private static void Drag(HandleContext ctx, ControlID id, TerrainComponent? terrain, TerrainSplineStamp path, int point)
    {
        if (point >= 0 && ctx.IsHot(id) && ctx.PrimaryHeld && ctx.DragExceededThreshold(id, ClickPixels)
            && FindUnder(ctx, terrain, path, TerrainStampCommands.PointOf(path, point).Y, Tool.SnapToGround) is { } at)
            TerrainStampCommands.MovePoint(path, point, at);
    }

    // The place under the cursor on the ground a path runs over, or level with a height away from the ground. The path's own
    // height is left out of that ground, or it would lead the points it follows.
    private static Float3? FindUnder(HandleContext ctx, TerrainComponent? terrain, TerrainSplineStamp path, float height, bool onGround)
    {
        if (onGround && terrain.IsValid() && terrain.RaycastBeneath(path, ctx.MouseRay, out Float3 hit))
            return hit;
        Plane level = Plane.FromNormalAndPoint(Float3.UnitY, new Float3(0f, height, 0f));
        // Toward the horizon the smallest move of the cursor would throw the point far away
        float furthest = terrain.IsValid() ? MathF.Max(terrain.TerrainSize * 2f, 100f) : 1000f;
        return ctx.MouseRay.Intersects(level, out float distance) && distance > 0f && distance < furthest ? ctx.MouseRay.GetPoint(distance) : null;
    }

    /// <summary>
    /// The spot straight below or above each point of a path on the ground it runs over, null for a point on that ground or off
    /// the terrain. The path's own shaping is left out, or a river's points would stand over its bed. Good until the next call.
    /// </summary>
    internal static ReadOnlySpan<Float3?> FindFeet(TerrainComponent? terrain, TerrainSplineStamp path)
    {
        int count = path.Points.Count;
        if (s_places.Length < count)
            (s_places, s_onTerrain, s_ground, s_feet) = (new Float3[count], new bool[count], new float[count], new Float3?[count]);
        for (int i = 0; i < count; i++)
            s_places[i] = TerrainStampCommands.PointOf(path, i);
        bool any = terrain.IsValid() && terrain.TryGetHeightsBeneath(path, s_places.AsSpan(0, count), s_onTerrain, s_ground);
        for (int i = 0; i < count; i++)
            s_feet[i] = any && s_onTerrain[i] && MathF.Abs(s_places[i].Y - s_ground[i]) > DropLineFrom ? s_places[i] with { Y = s_ground[i] } : null;
        return s_feet.AsSpan(0, count);
    }

    /// <summary>Draws a path's points where they can be dragged, the one picked and the one under the cursor larger, with their numbers in a preview's overlay.</summary>
    internal static void DrawPointHandles(HandleContext ctx, TerrainComponent? terrain, TerrainSplineStamp path, TerrainStampPreview preview)
    {
        Color32 color = TerrainStampPreview.ColorOf(path);
        Color32 white = EditorTheme.WithAlpha(System.Drawing.Color.White, 235);
        int picked = PickedPoint(path);
        ReadOnlySpan<Float3?> feet = FindFeet(terrain, path);
        for (int i = 0; i < path.Points.Count; i++)
        {
            Float3 at = TerrainStampCommands.PointOf(path, i);
            if (feet[i] is { } foot)
            {
                TerrainStampPreview.DrawLine(ctx.Draw, [at, foot], color, 1.5f, closed: false);
                ctx.Draw.Dot(foot, color, 6f, HandleCap.Circle);
            }
            bool lit = i == picked || ctx.IsActive(ControlOf(ctx, path, i));
            (float halo, float ring) = i == picked ? (18f, 14f) : lit ? (17f, 13f) : (15f, 11f);
            ctx.Draw.Dot(at, TerrainStampPreview.LabelBackdrop, halo, HandleCap.Circle);
            ctx.Draw.Dot(at, lit ? EditorTheme.Accent : white, ring, HandleCap.Circle);
            ctx.Draw.Dot(at, color, 7f, HandleCap.Circle);
            preview.AddBadge(at, i + 1);
        }
    }
}
